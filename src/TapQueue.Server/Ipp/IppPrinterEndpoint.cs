using TapQueue.Server.Data;
using TapQueue.Server.Jobs;

namespace TapQueue.Server.Ipp;

/// <summary>
/// Makes each configured queue look like an IPP printer. Jobs sent to it are spooled and held
/// until their owner releases them at a physical printer.
/// </summary>
public sealed class IppPrinterEndpoint(
    ServerSettings settings,
    QueueStore queues,
    JobStore jobs,
    Spool spool,
    JobOwnerResolver owners,
    WorkstationStore workstations,
    UserStore users,
    AccessPolicy access,
    EventLog events,
    Printers.PrinterRegistry printers,
    ReleaseService release,
    Api.UserNotices notices,
    ILogger<IppPrinterEndpoint> logger)
{
    private readonly RecentSources _unownedRefusals = new(TimeSpan.FromMinutes(1));

    /// <param name="printKey">
    /// From printers a TapQueue service (0.8 on) added: the PC's print key (<c>/ipp/{queue}/pc/{printKey}</c>,
    /// <see cref="Tokens.PrintKey"/>), which says the job comes from that PC whatever its address.
    /// </param>
    public async Task HandleAsync(HttpContext http, string queueId, string? printKey = null)
    {
        var queue = queues.Get(queueId);
        if (queue is null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        string? workstation = null;
        if (printKey is not null)
        {
            if (workstations.FindByPrintKey(Tokens.Hash(printKey)) is not { } pc)
            {
                // The PC was forgotten under Workstations (or the key is made up). Its service gets a new
                // key and re-adds its printers at its next check-in.
                logger.LogWarning("Turned away an IPP request from {Ip} with an unknown PC key", http.ClientIp());
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            workstation = pc.Hostname;
        }
        if (!string.Equals(http.Request.ContentType, "application/ipp", StringComparison.OrdinalIgnoreCase))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync("Expected Content-Type: application/ipp");
            return;
        }

        var body = new BufferedStream(http.Request.Body, 64 * 1024);
        IppMessage request;
        try
        {
            request = await IppReader.ReadAsync(body, http.RequestAborted);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            logger.LogWarning("Malformed IPP request from {Ip}: {Message}", http.ClientIp(), ex.Message);
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var path = printKey is null ? $"/ipp/{queue.Id}" : $"/ipp/{queue.Id}/pc/{printKey}";
        var context = new RequestContext(http, queue, request, body, $"{(http.Request.IsHttps ? "ipps" : "ipp")}://{http.Request.Host}{path}", workstation);
        IppMessage response;
        try
        {
            response = request.VersionMajor is < 1 or > 2
                ? IppMessage.CreateResponse(request, IppStatus.ServerErrorVersionNotSupported)
                : Validate(request) ?? await DispatchAsync(context);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "IPP operation 0x{Op:X4} failed", request.Code);
            response = IppMessage.CreateResponse(request, IppStatus.ServerErrorInternal, "Internal server error");
        }

        logger.LogDebug("IPP op 0x{Op:X4} from {Ip} -> 0x{Status:X4}", request.Code, context.ClientIp, response.Code);
        http.Response.ContentType = "application/ipp";
        await http.Response.Body.WriteAsync(IppWriter.Encode(response), http.RequestAborted);
    }

    /// <summary>The checks RFC 8011 section 4.1 requires of every request.</summary>
    private static IppMessage? Validate(IppMessage request)
    {
        var operation = request.Groups.FirstOrDefault(g => g.Tag == IppTag.OperationAttributes);
        string? error = null;
        if (request.RequestId < 1)
            error = "request-id must be positive";
        else if (operation is null || operation.Attributes.Count < 2)
            error = "Missing operation attributes";
        else if (operation.Attributes[0].Name != "attributes-charset" || operation.Attributes[1].Name != "attributes-natural-language")
            error = "attributes-charset and attributes-natural-language must come first";
        else if (operation.Find("printer-uri") is null && operation.Find("job-uri") is null)
            error = "Missing printer-uri";
        return error is null ? null : IppMessage.CreateResponse(request, IppStatus.ClientErrorBadRequest, error);
    }

    private Task<IppMessage> DispatchAsync(RequestContext c) => c.Request.Code switch
    {
        IppOperation.GetPrinterAttributes => Task.FromResult(GetPrinterAttributes(c)),
        IppOperation.ValidateJob => Task.FromResult(ValidateJob(c)),
        IppOperation.PrintJob => PrintJobAsync(c),
        IppOperation.CreateJob => Task.FromResult(CreateJob(c)),
        IppOperation.SendDocument => SendDocumentAsync(c),
        IppOperation.CloseJob => CloseJobAsync(c),
        IppOperation.CancelJob => Task.FromResult(CancelJob(c)),
        IppOperation.GetJobAttributes => Task.FromResult(GetJobAttributes(c)),
        IppOperation.GetJobs => Task.FromResult(GetJobs(c)),
        IppOperation.CancelMyJobs => Task.FromResult(CancelMyJobs(c)),
        IppOperation.IdentifyPrinter => Task.FromResult(IppMessage.CreateResponse(c.Request, IppStatus.Ok)),
        _ => Task.FromResult(IppMessage.CreateResponse(c.Request, IppStatus.ServerErrorOperationNotSupported)),
    };

    private IppMessage GetPrinterAttributes(RequestContext c)
    {
        var requested = RequestedAttributes(c.Request);
        var response = IppMessage.CreateResponse(c.Request, IppStatus.Ok);
        response.Groups.Add(QueueAttributes.Build(
            c.Queue, c.PrinterUri, $"{c.Http.Request.Scheme}://{c.Http.Request.Host}", ServerClock.UpTimeSeconds, jobs.CountHeld(), requested,
            printers.CapabilitiesFor(c.Queue)));
        return response;
    }

    private IppMessage ValidateJob(RequestContext c) =>
        UnsupportedFormat(c) ?? Refused(c) ?? IppMessage.CreateResponse(c.Request, IppStatus.Ok);

    private async Task<IppMessage> PrintJobAsync(RequestContext c)
    {
        if ((UnsupportedFormat(c) ?? Refused(c)) is { } error)
            return error;

        var job = NewJob(c);
        var size = await ReceiveDocumentAsync(c, job.Id, append: false);
        return await HoldAsync(c, job.Id, size) ?? JobResponse(c, jobs.Get(job.Id)!);
    }

    private IppMessage CreateJob(RequestContext c)
    {
        if ((UnsupportedFormat(c) ?? Refused(c)) is { } error)
            return error;
        return JobResponse(c, NewJob(c));
    }

    private async Task<IppMessage> SendDocumentAsync(RequestContext c)
    {
        var lastDocument = c.Request.Find(IppTag.OperationAttributes, "last-document")?.First?.AsBool();
        if (lastDocument is null)
            return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorBadRequest, "Missing last-document");
        if (FindOwnJob(c) is not { } job)
            return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotFound, "No such job");
        if (job.Status != JobStatus.Receiving)
            return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotPossible, "Job is not accepting documents");
        if (UnsupportedFormat(c) is { } error)
            return error;

        if (c.Request.OperationString("document-format") is { } format)
            jobs.SetDocumentFormat(job.Id, format);

        var size = await ReceiveDocumentAsync(c, job.Id, append: true);
        // One request can't be bigger than this (Kestrel's limit), but a job sent in pieces could grow without end.
        if (size > ServerApp.MaxJobBytes)
        {
            if (jobs.TryTransition(job.Id, JobStatus.Receiving, JobStatus.Canceled, "The document is too big."))
                spool.Delete(job.Id);
            logger.LogWarning("Job {JobId} from {Source} canceled: it grew past {Limit} MB", job.Id, c.Source, ServerApp.MaxJobBytes / 1024 / 1024);
            return Refused(c, "The document is too big");
        }
        if (lastDocument.Value && await HoldAsync(c, job.Id, size) is { } tooMuch)
            return tooMuch;
        return JobResponse(c, jobs.Get(job.Id)!);
    }

    private async Task<IppMessage> CloseJobAsync(RequestContext c)
    {
        if (FindOwnJob(c) is not { } job)
            return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotFound, "No such job");
        if (job.Status == JobStatus.Receiving)
        {
            var path = spool.PathFor(job.Id);
            var size = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (await HoldAsync(c, job.Id, size) is { } tooMuch)
                return tooMuch;
        }
        return JobResponse(c, jobs.Get(job.Id)!);
    }

    private IppMessage CancelJob(RequestContext c)
    {
        if (FindOwnJob(c) is not { } job)
            return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotFound, "No such job");
        // Held jobs look "completed" over IPP, so only a job still arriving can be canceled here.
        // Users delete held jobs from the TapQueue client instead.
        if (jobs.TryTransition(job.Id, JobStatus.Receiving, JobStatus.Canceled))
        {
            spool.Delete(job.Id);
            logger.LogInformation("Job {JobId} canceled by IPP client {Ip}", job.Id, c.ClientIp);
            return IppMessage.CreateResponse(c.Request, IppStatus.Ok);
        }
        return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotPossible, "Job is already complete");
    }

    private IppMessage GetJobAttributes(RequestContext c)
    {
        if (FindOwnJob(c) is not { } job)
            return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotFound, "No such job");
        var response = IppMessage.CreateResponse(c.Request, IppStatus.Ok);
        response.Groups.Add(Filter(JobGroup(c, job), RequestedAttributes(c.Request)));
        return response;
    }

    private static HashSet<string>? RequestedAttributes(IppMessage request) =>
        request.Find(IppTag.OperationAttributes, "requested-attributes")?.Values
            .Select(v => v.AsString()).OfType<string>().ToHashSet();

    private static IppGroup Filter(IppGroup group, IReadOnlySet<string>? requested)
    {
        if (requested is null || requested.Overlaps(["all", "job-description", "job-template"]))
            return group;
        var filtered = new IppGroup(group.Tag);
        filtered.Attributes.AddRange(group.Attributes.Where(a => requested.Contains(a.Name)));
        return filtered;
    }

    private IppMessage GetJobs(RequestContext c)
    {
        var whichJobs = c.Request.OperationString("which-jobs") ?? "not-completed";
        var limit = Math.Clamp(c.Request.OperationInt("limit") ?? 50, 1, 200);
        var jobIds = c.Request.Find(IppTag.OperationAttributes, "job-ids")?.Values.Select(v => v.AsInt()).OfType<int>().ToHashSet();
        var requested = RequestedAttributes(c.Request) ?? ["job-id", "job-uri"]; // RFC 8011 4.2.6.1 default

        var response = IppMessage.CreateResponse(c.Request, IppStatus.Ok);
        foreach (var job in jobs.ListFrom(c.Workstation, c.ClientIp, 200)
                     .Where(j => j.QueueId == c.Queue.Id)
                     .Where(j => jobIds is not null ? jobIds.Contains((int)j.Id) : whichJobs == "all" || (whichJobs == "completed") == IsTerminal(j))
                     .Take(limit))
        {
            response.Groups.Add(Filter(JobGroup(c, job), requested));
        }
        return response;
    }

    /// <summary>Cancels this machine's jobs that are still arriving (held jobs count as completed over IPP).</summary>
    private IppMessage CancelMyJobs(RequestContext c)
    {
        foreach (var job in jobs.ListFrom(c.Workstation, c.ClientIp, 200).Where(j => j.QueueId == c.Queue.Id))
        {
            if (jobs.TryTransition(job.Id, JobStatus.Receiving, JobStatus.Canceled))
                spool.Delete(job.Id);
        }
        return IppMessage.CreateResponse(c.Request, IppStatus.Ok);
    }

    private JobRecord NewJob(RequestContext c)
    {
        var requestingUser = RequestingUser(c);
        var (userId, ownerHint) = owners.Resolve(c.ClientIp, requestingUser, c.Workstation);
        var name = Cut(c.Request.OperationString("job-name") ?? c.Request.OperationString("document-name") ?? "Untitled");
        var copies = c.Request.Find(IppTag.JobAttributes, "copies")?.First?.AsInt() ?? 1;
        var jobGroup = c.Request.Groups.FirstOrDefault(g => g.Tag == IppTag.JobAttributes);

        var job = jobs.Create(new NewJob(
            UserId: userId,
            OwnerHint: ownerHint,
            QueueId: c.Queue.Id,
            Name: name,
            DocumentFormat: c.Request.OperationString("document-format") ?? "application/octet-stream",
            Copies: Math.Clamp(copies, 1, 999),
            SourceIp: c.ClientIp,
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(settings.HoldHours),
            JobAttributes: jobGroup is { Attributes.Count: > 0 } ? JobTemplate.Encode(jobGroup) : null,
            Workstation: c.Workstation));

        if (userId is null)
            logger.LogWarning(
                "Job {JobId} from {Source} (\"{User}\") has no owner: {Why}",
                job.Id, c.Source, requestingUser,
                c.Workstation is not null ? "that PC user isn't signed in to the TapQueue tray app there"
                : settings.AddressMatching == Shared.Api.AddressMatching.On ? "no signed-in TapQueue client on that machine"
                : "it came without a PC key, and matching by address is off");
        return job;
    }

    /// <summary>
    /// IPP names are at most 255 bytes, but nothing stops a client sending 64 KB of one, and job and
    /// user names are stored, logged and shown for as long as the job's history is kept.
    /// </summary>
    private const int MaxNameLength = 255;

    private static string Cut(string text) => text.Length <= MaxNameLength ? text : text[..MaxNameLength];

    private static string? RequestingUser(RequestContext c) =>
        c.Request.OperationString("requesting-user-name") is { } name ? Cut(name) : null;

    private async Task<long> ReceiveDocumentAsync(RequestContext c, long jobId, bool append)
    {
        await using (var file = append ? spool.OpenAppend(jobId) : spool.Create(jobId))
        {
            await c.Body.CopyToAsync(file, c.Http.RequestAborted);
        }
        return new FileInfo(spool.PathFor(jobId)).Length;
    }

    private readonly SemaphoreSlim _holding = new(1, 1);

    private const string TooMuchWaiting = "You have too much waiting to print. Release or delete some jobs (the TapQueue icon near the clock), then print again.";

    /// <summary>True if <paramref name="more"/> bytes on top of what the user has waiting would pass the limit for one person.</summary>
    private bool OverHeldLimit(long userId, long more) =>
        settings.HeldMegabytesPerUser is > 0 and var limit && jobs.HeldBytes(userId) + more > limit * 1024L * 1024L;

    /// <summary>
    /// Holds a job whose whole document is here, unless it takes its owner past what one person may
    /// have waiting; then the job is canceled and the answer to send comes back. One at a time, so two
    /// jobs arriving together can't both fit in the same space.
    /// </summary>
    private async Task<IppMessage?> HoldAsync(RequestContext c, long jobId, long size)
    {
        await _holding.WaitAsync(c.Http.RequestAborted);
        try
        {
            if (jobs.Get(jobId) is { UserId: { } userId } job && OverHeldLimit(userId, size))
            {
                if (jobs.TryTransition(jobId, JobStatus.Receiving, JobStatus.Canceled, "Its owner had too much waiting to print."))
                    spool.Delete(jobId);
                RefuseForHeldLimit(c, job.Username ?? "?", userId, job.Name);
                return Refused(c, TooMuchWaiting);
            }
            if (await HoldAsync(jobId, size, c.Queue, c.Http.RequestAborted) is { } tooLong)
            {
                logger.LogInformation("Refused job {JobId} from {Source}: {Why}", jobId, c.Source, tooLong);
                return Refused(c, tooLong);
            }
        }
        finally
        {
            _holding.Release();
        }
        PrintDirectly(c.Queue, jobId);
        return null;
    }

    /// <summary>
    /// A queue that prints straight to a printer: the job is released there now, as its owner would
    /// have, so it's counted, limited and charged like any other. Not waited for (the PC has delivered
    /// its job and shouldn't hang on a busy printer). If it can't print there, it stays held, and the
    /// person is told so they can release it somewhere else.
    /// </summary>
    private void PrintDirectly(QueueRecord queue, long jobId)
    {
        if (queue.DirectPrinterId is not { } printerId || jobs.Get(jobId) is not { Status: JobStatus.Held, UserId: { } userId } job
            || users.FindById(userId) is not { } user)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (printers.Find(printerId) is not { } printer)
                {
                    notices.Add(user.Id, $"\"{job.Name}\" is waiting: the printer {queue.Name} prints to has been removed. Release it at another printer.");
                    return;
                }
                var result = await release.ReleaseAsync(user, printer, [job.Id], user.Username, $"directly, through {queue.Name}", CancellationToken.None);
                if (result.Results.FirstOrDefault(r => !r.Success) is { } failed)
                    notices.Add(user.Id, $"\"{job.Name}\" didn't print at {printer.Name}: {failed.Error} It's waiting; you can release it at another printer.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Couldn't print job {JobId} directly to {Printer}", jobId, printerId);
            }
        });
    }

    private void RefuseForHeldLimit(RequestContext c, string username, long? userId = null, string? jobName = null)
    {
        logger.LogInformation("Refused a job from {User} at {Source}: they have more than {Limit} MB waiting", username, c.Source, settings.HeldMegabytesPerUser);
        // A PC retrying a refused job shouldn't fill the activity log: one line a minute per person.
        if (_unownedRefusals.ShouldRecord($"held-limit:{username}"))
        {
            events.Record(EventCategory.Job, username, EventLog.User(username),
                $"Refused a job from {username}: it would take them past the {settings.HeldMegabytesPerUser} MB one person may have waiting.");
            // The whole document came and was thrown away: tell them, or the print just vanishes.
            if (userId is { } owner)
                notices.Add(owner, TooMuchWaiting, c.Queue.Name, jobName);
        }
    }

    /// <summary>
    /// A job canceled once its document arrived, for a reason sending it again won't change (too many
    /// pages, too big, too much waiting). Not client-error-not-possible: after Send-Document, CUPS's ipp
    /// backend answers that by sending the whole job again at once, and goes on doing so for ever.
    /// client-error-attributes-or-values-not-supported makes CUPS cancel the job, and Windows fail it.
    /// </summary>
    private static IppMessage Refused(RequestContext c, string why) =>
        IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorAttributesOrValuesNotSupported, why);

    /// <summary>
    /// The whole document is here: count its pages, note how it's to print, and hold it for its owner.
    /// Unless it's longer than the queue takes: then it's canceled, and what to tell the PC comes back.
    /// </summary>
    private async Task<string?> HoldAsync(long jobId, long size, QueueRecord queue, CancellationToken ct)
    {
        var pages = PageCounter.Count(spool.PathFor(jobId));
        var template = jobs.GetJobAttributes(jobId) is { } attributes ? await JobTemplate.DecodeAsync(attributes, ct) : null;
        if (pages is not null && template is not null)
        {
            var ranges = template.Attributes
                .FirstOrDefault(a => a.Name == "page-ranges")?.Values.Select(v => v.Value).OfType<IppRange>().ToList();
            pages = PageCounter.ApplyPageRanges(pages.Value, ranges);
        }
        if (queue.MaxPages > 0 && pages is { } counted && jobs.Get(jobId) is { } arriving && (long)counted * arriving.Copies > queue.MaxPages)
        {
            var total = counted * arriving.Copies;
            if (jobs.TryTransition(jobId, JobStatus.Receiving, JobStatus.Canceled, $"It has {total} pages; {queue.Name} takes at most {queue.MaxPages} a job."))
                spool.Delete(jobId);
            var who = arriving.Username ?? arriving.OwnerHint ?? arriving.SourceIp;
            events.Record(EventCategory.Job, who, arriving.Username is null ? EventLog.Job(jobId) : EventLog.User(arriving.Username),
                $"Refused \"{arriving.Name}\" from {who}: it has {total} pages, and {queue.Name} takes at most {queue.MaxPages} a job.");
            var message = $"\"{arriving.Name}\" has {total} pages, and {queue.Name} takes at most {queue.MaxPages} in one job. Print it in parts, or fewer copies.";
            if (arriving.UserId is { } owner)
                notices.Add(owner, message, queue.Name, arriving.Name);
            return message;
        }
        var (color, duplex) = PrintMode.Of(template, spool.PathFor(jobId), queue.Color, queue.DefaultsToTwoSided);
        // The queue's rules win over what the job asked for; ReleaseService sends the printer the same.
        jobs.MarkReceived(jobId, size, pages, queue.Color ? color : false, duplex || queue.ForcesTwoSided);
        LogHeld(jobId);
        return null;
    }

    private void LogHeld(long jobId)
    {
        if (jobs.Get(jobId) is not { } job) return;
        logger.LogInformation("Holding job {JobId} \"{Name}\" ({Size:N0} bytes, {Format}, {Pages} pages) for {Owner}",
            job.Id, job.Name, job.SizeBytes, job.DocumentFormat, job.Pages?.ToString() ?? "unknown",
            job.Username ?? $"nobody yet (client said \"{job.OwnerHint}\")");
        events.Record(EventCategory.Job, job.Username ?? job.OwnerHint ?? job.SourceIp,
            job.Username is null ? EventLog.Job(job.Id) : EventLog.User(job.Username),
            job.Username is null && job.Workstation is not null
                ? $"\"{job.Name}\" (job #{job.Id}) arrived from {job.Workstation} as PC user {job.OwnerHint ?? "?"}, who isn't signed in to TapQueue there, so it isn't matched to anyone."
            : job.Username is null
                ? $"\"{job.Name}\" (job #{job.Id}) arrived from {job.SourceIp} with no signed-in client there, so it isn't matched to anyone."
                : $"{job.Username} printed \"{job.Name}\" (job #{job.Id}) to {job.QueueId}; it's held until they release it.");
    }

    /// <summary>
    /// Clients may only see and change jobs sent from their own machine: through the same PC's keyed
    /// printer, or for keyless jobs, from the same address.
    /// </summary>
    private JobRecord? FindOwnJob(RequestContext c) =>
        JobId(c.Request) is { } id && jobs.Get(id) is { } job && job.QueueId == c.Queue.Id &&
        (c.Workstation is null ? job.Workstation is null && job.SourceIp == c.ClientIp
            : string.Equals(job.Workstation, c.Workstation, StringComparison.OrdinalIgnoreCase))
            ? job
            : null;

    /// <summary>A job is addressed by printer-uri + job-id, or by job-uri (".../ipp/secure/123").</summary>
    private static long? JobId(IppMessage request)
    {
        if (request.OperationInt("job-id") is { } id)
            return id;
        var uri = request.OperationString("job-uri");
        var slash = uri?.LastIndexOf('/') ?? -1;
        return slash >= 0 && long.TryParse(uri![(slash + 1)..], out var fromUri) ? fromUri : null;
    }

    /// <summary>
    /// Jobs nobody could ever release are turned away up front, so the PC tells the person instead of
    /// the server holding them: jobs that can't be matched to anyone (nobody signed in to TapQueue
    /// where they came from; anyone who can reach the server could otherwise fill its disk with them),
    /// and jobs from disabled users or users whose groups don't allow this queue.
    /// </summary>
    private IppMessage? Refused(RequestContext c)
    {
        var requestingUser = RequestingUser(c);
        var (userId, ownerHint) = owners.Resolve(c.ClientIp, requestingUser, c.Workstation);
        if (userId is null || users.FindById(userId.Value) is not { } user)
        {
            var why = c.Workstation is not null ? $"PC user {ownerHint ?? "?"} isn't signed in to the TapQueue tray app there"
                : settings.AddressMatching == Shared.Api.AddressMatching.On ? "no TapQueue client is signed in on that machine"
                : "it came without a PC key, and matching by address is off";
            logger.LogWarning("Refused a job from {Source} (\"{User}\"): {Why}", c.Source, requestingUser, why);
            // Anyone can send these, so the activity log gets one line a minute per source, not one per try.
            if (_unownedRefusals.ShouldRecord(c.Source))
                events.Record(EventCategory.Job, ownerHint ?? c.ClientIp, null, $"Refused a job from {c.Source}: {why}, so it couldn't be matched to anyone.");
            return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotAuthorized,
                "Sign in to TapQueue on this computer (the TapQueue icon near the clock), then print again.");
        }
        var reason = user.Disabled ? "their account is disabled"
            : !access.CanPrintTo(user.Id, c.Queue.Id) ? $"their groups don't allow printing to {c.Queue.Name}"
            : null;
        if (reason is null)
        {
            // Already full: say so before the PC sends the document.
            if (!OverHeldLimit(user.Id, 1))
                return null;
            RefuseForHeldLimit(c, user.Username);
            return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotPossible, TooMuchWaiting);
        }
        logger.LogInformation("Refused a job from {User} at {Source}: {Reason}", user.Username, c.Source, reason);
        events.Record(EventCategory.Job, user.Username, EventLog.User(user.Username), $"Refused a job from {user.Username}: {reason}.");
        return IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorNotAuthorized,
            user.Disabled ? "Your TapQueue account is disabled." : $"You aren't allowed to print to {c.Queue.Name}.");
    }

    private static IppMessage? UnsupportedFormat(RequestContext c)
    {
        var format = c.Request.OperationString("document-format");
        if (format is null || QueueAttributes.DocumentFormats.Contains(format, StringComparer.OrdinalIgnoreCase))
            return null;
        var response = IppMessage.CreateResponse(c.Request, IppStatus.ClientErrorDocumentFormatNotSupported, $"{format} is not supported");
        response.Group(IppTag.UnsupportedAttributes).Add("document-format", IppValue.MimeType(format));
        return response;
    }

    private static IppMessage JobResponse(RequestContext c, JobRecord job)
    {
        var response = IppMessage.CreateResponse(c.Request, IppStatus.Ok);
        response.Groups.Add(JobGroup(c, job));
        return response;
    }

    /// <summary>
    /// Once a job has fully arrived we report it to the client as completed: from Windows'
    /// point of view it has been delivered. Holding it until release is TapQueue's business, and
    /// reporting it as held would leave it sitting in the user's Windows print queue for hours.
    /// </summary>
    private static IppGroup JobGroup(RequestContext c, JobRecord job)
    {
        var (state, reason) = job.Status switch
        {
            JobStatus.Receiving => (IppJobState.Pending, "job-incoming"),
            JobStatus.Canceled => (IppJobState.Canceled, "job-canceled-by-user"),
            _ => (IppJobState.Completed, "job-completed"),
        };
        // From the client's point of view the job finished when its data arrived; we don't track that
        // moment separately, so the submit time is the closest honest answer.
        DateTimeOffset? completedAt = state == IppJobState.Pending ? null : job.SubmittedAt;
        return new IppGroup(IppTag.JobAttributes)
            .Add("job-id", IppValue.Integer((int)job.Id))
            .Add("job-uri", IppValue.Uri($"{c.PrinterUri}/{job.Id}"))
            .Add("job-printer-uri", IppValue.Uri(c.PrinterUri))
            .Add("job-name", IppValue.Name(job.Name))
            .Add("job-originating-user-name", IppValue.Name(job.Username ?? job.OwnerHint ?? "unknown"))
            .Add("job-state", IppValue.Enum(state))
            .Add("job-state-reasons", IppValue.Keyword(reason))
            .Add("job-state-message", IppValue.Text(state == IppJobState.Completed ? "Held for release" : ""))
            .Add("job-printer-up-time", IppValue.Integer(ServerClock.UpTimeSeconds))
            .Add("time-at-creation", IppValue.Integer(ServerClock.ToUpTime(job.SubmittedAt)))
            .Add("time-at-processing", completedAt is null ? IppValue.NoValue() : IppValue.Integer(ServerClock.ToUpTime(completedAt.Value)))
            .Add("time-at-completed", completedAt is null ? IppValue.NoValue() : IppValue.Integer(ServerClock.ToUpTime(completedAt.Value)))
            .Add("date-time-at-creation", IppValue.DateTime(job.SubmittedAt))
            .Add("date-time-at-processing", completedAt is null ? IppValue.NoValue() : IppValue.DateTime(completedAt.Value))
            .Add("date-time-at-completed", completedAt is null ? IppValue.NoValue() : IppValue.DateTime(completedAt.Value))
            .Add("copies", IppValue.Integer(job.Copies))
            .Add("document-format", IppValue.MimeType(job.DocumentFormat))
            .Add("job-k-octets", IppValue.Integer((int)Math.Min(int.MaxValue, (job.SizeBytes + 1023) / 1024)));
    }

    private static bool IsTerminal(JobRecord job) => job.Status != JobStatus.Receiving;

    /// <param name="Workstation">The PC whose keyed printer this came through, or null for a keyless request.</param>
    private sealed record RequestContext(HttpContext Http, QueueRecord Queue, IppMessage Request, Stream Body, string PrinterUri, string? Workstation)
    {
        public string ClientIp { get; } = Http.ClientIp();

        /// <summary>For the log: the PC, or the address of a keyless request.</summary>
        public string Source => Workstation is null ? ClientIp : $"{Workstation} ({ClientIp})";
    }
}
