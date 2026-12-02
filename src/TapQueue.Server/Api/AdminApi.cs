using Microsoft.AspNetCore.Hosting.Server;
using TapQueue.Server.Admins;
using TapQueue.Server.Config;
using TapQueue.Server.Data;
using TapQueue.Server.Jobs;
using TapQueue.Server.Ipp;
using TapQueue.Server.Printers;
using TapQueue.Server.Tls;
using TapQueue.Server.Users;
using TapQueue.Shared;
using TapQueue.Shared.Api;

namespace TapQueue.Server.Api;

/// <summary>
/// Endpoints used by tapqueue-admin and the admin console. tapqueue-admin authenticates with admin.token
/// from server.toml, the console with a signed-in admin's cookie; <see cref="AdminAccess"/> checks both
/// and which role each endpoint needs.
/// </summary>
public static class AdminApi
{
    public static void MapAdminApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin").AddEndpointFilter(AdminAccess.Require);

        admin.MapGet("/server", ServerInfo);
        admin.MapPatch("/server/settings", UpdateServerSettings);
        admin.MapServerApi();
        admin.MapStartupSettingsApi();
        admin.MapBackupsApi();
        admin.MapNotificationsApi();
        admin.MapReportsApi();
        admin.MapBuildReleasesApi();
        admin.MapGet("/users", (UserStore users, GroupStore groups) =>
        {
            var memberships = groups.Memberships();
            return users.List().Select(u => u.ToAdminDto(memberships.GetValueOrDefault(u.Id) ?? []));
        });
        admin.MapPost("/users", CreateUser);
        admin.MapPatch("/users/{username}", UpdateUser);
        admin.MapDelete("/users/{username}", DeleteUser);
        admin.MapPost("/users/{username}/token", ResetToken);
        admin.MapGet("/jobs", (JobStore jobs, string? status) => jobs.List(status).Select(j => j.ToDto()));
        admin.MapGet("/jobs/{id:long}", (long id, JobStore jobs) =>
            jobs.Get(id) is { } job ? Results.Ok(job.ToDto()) : Results.NotFound(new ErrorResponse($"No job {id}.")));
        admin.MapDelete("/jobs/{id:long}", CancelJob);
        admin.MapGet("/printers", async (PrinterRegistry printers, bool? refresh, CancellationToken ct) =>
        {
            var all = printers.All;
            if (refresh == true)
                await Task.WhenAll(all.Select(p => printers.ProbeAsync(p, ct)));
            return all.Select(printers.ToAdminDto);
        });
        admin.MapPost("/printers", CreatePrinter);
        admin.MapPatch("/printers/{id}", UpdatePrinter);
        admin.MapDelete("/printers/{id}", DeletePrinter);

        admin.MapGet("/queues", (QueueStore queues) => queues.List().Select(ToAdminDto));
        admin.MapPost("/queues", CreateQueue);
        admin.MapPatch("/queues/{id}", UpdateQueue);
        admin.MapDelete("/queues/{id}", (string id, QueueStore queues, EventLog events) =>
        {
            if (!queues.Delete(id))
                return Results.NotFound(new ErrorResponse($"No queue \"{id}\"."));
            events.Admin(EventLog.Queue(id), $"Removed queue {id}.");
            return Results.NoContent();
        });
        admin.MapPost("/release", Release);

        admin.MapGet("/badges", (BadgeStore badges, UserStore users, string? username) =>
        {
            if (username is null)
                return Results.Ok(badges.List().Select(b => b.ToDto()));
            return users.FindByUsername(username) is { } user
                ? Results.Ok(badges.List(user.Id).Select(b => b.ToDto()))
                : Results.NotFound(new ErrorResponse($"No user \"{username}\"."));
        });
        admin.MapPost("/badges", CreateBadge);
        admin.MapPatch("/badges/{id:long}", UpdateBadge);
        admin.MapDelete("/badges/{id:long}", (long id, BadgeStore badges, EventLog events) =>
        {
            if (badges.Get(id) is not { } badge || !badges.Delete(id))
                return Results.NotFound(new ErrorResponse($"No badge {id}."));
            events.Admin(EventLog.User(badge.Username), $"Removed card {badge.CardHint} from {badge.Username}.");
            return Results.NoContent();
        });
        // ?station=<id>: only the cards tapped at that station, for enrolling at one reader among several.
        admin.MapGet("/badges/unknown", (UnknownTaps taps, StationStore stations, string? station) =>
        {
            if (string.IsNullOrWhiteSpace(station))
                return Results.Ok(taps.Recent());
            return stations.Get(station.Trim()) is { } at
                ? Results.Ok(taps.Recent(at.Id))
                : Results.NotFound(new ErrorResponse($"No station \"{station}\". See `tapqueue-admin stations`."));
        });
        // The readers a card can be tapped at, for whoever enrolls cards (who may have no role in Fleet).
        admin.MapGet("/badges/stations", (StationStore stations) =>
            stations.List().Select(s => new BadgeStationDto(s.Id, s.Name, s.Location, s.Online, s.Settings.Enabled)));
        admin.MapGet("/events", (EventLog events, string? category, string? subject, long? before, int? limit) =>
            events.List(category, subject, before, limit ?? 100));

        admin.MapStationsApi();
        admin.MapWorkstationsApi();

        admin.MapGroupsApi();
        admin.MapQuotasApi();
        admin.MapAccountingApi();
        admin.MapSsoAdminApi();
        admin.MapUsersBulkApi();
        admin.MapDirectoryApi();
        admin.MapAdminsApi();

        admin.MapGet("/client-builds", (ClientBuildStore builds) => builds.List().Select(b => b.ToDto()));
        admin.MapGet("/clients", (SessionStore sessions, ServerSettings settings) => sessions.ListActive(settings.SessionTimeout));
    }

    private static ServerInfoDto ServerInfo(ServerConfig config, ServerSettings settings, Database database, JobStore jobs, IServiceProvider services) => new(
        TapQueueVersion.Current, ServerClock.StartedAt, config.Auth.Mode, config.Server.Listen, config.Server.DataDir,
        database.SchemaVersion(), settings.HoldHours, settings.SessionTimeoutMinutes, jobs.CountHeld(),
        ServerSettings.Keys.Where(settings.IsSaved).ToList(), AdminServerApi.CanRestart, settings.QuotaOverrun,
        TlsInfo(config, services), settings.AddressMatching, settings.EnrollmentCodeHash is not null, settings.HeldMegabytesPerUser,
        settings.Get(ServerSettings.TapWaitKey), settings.Get(ServerSettings.PrinterBusyKey), settings.Get(ServerSettings.PrinterSendKey),
        settings.JobHistoryDays, settings.ActivityDays, settings.TimeZone.Id, settings.SignInAttempts, settings.Get(ServerSettings.SignInLockoutKey),
        config.Server.TrustedProxies, settings.Options());

    private static ServerTlsDto? TlsInfo(ServerConfig config, IServiceProvider services)
    {
        if (services.GetService<ServerCertificate>() is not { } certificate)
            return null;
        var current = certificate.Current;
        return new ServerTlsDto(config.Tls.Listen, ServerApp.BoundPort(services.GetRequiredService<IServer>(), "https") ?? 0,
            certificate.Fingerprint, certificate.SelfSigned, certificate.CertPath, current.Subject, certificate.Names,
            new DateTimeOffset(current.NotAfter.ToUniversalTime()), config.Tls.Require);
    }

    private static IResult UpdateServerSettings(UpdateServerSettingsRequest request, ServerConfig config, ServerSettings settings,
        Database database, JobStore jobs, EventLog events, IServiceProvider services)
    {
        if (request.HoldHours is < 1 or > 720)
            return Results.BadRequest(new ErrorResponse("holdHours must be 1 to 720 (30 days)."));
        // Clients check in every minute, so anything shorter would sign everyone out between heartbeats.
        if (request.SessionTimeoutMinutes is < 2 or > 1440)
            return Results.BadRequest(new ErrorResponse("sessionTimeoutMinutes must be 2 to 1440 (a day)."));
        if (request.QuotaOverrun is { } overrun && !QuotaOverrun.All.Contains(overrun))
            return Results.BadRequest(new ErrorResponse($"quotaOverrun must be {string.Join(" or ", QuotaOverrun.All)}."));
        if (request.AddressMatching is { } matching && !AddressMatching.All.Contains(matching))
            return Results.BadRequest(new ErrorResponse($"addressMatching must be {string.Join(" or ", AddressMatching.All)}."));
        if (request.HeldMegabytesPerUser is < 0 or > 1_000_000)
            return Results.BadRequest(new ErrorResponse("heldMegabytesPerUser must be 0 (no limit) to 1000000."));
        var numbers = new (string Key, int? Value)[]
        {
            (ServerSettings.TapWaitKey, request.TapWaitSeconds), (ServerSettings.PrinterBusyKey, request.PrinterBusySeconds),
            (ServerSettings.PrinterSendKey, request.PrinterSendSeconds), (ServerSettings.JobHistoryDaysKey, request.JobHistoryDays),
            (ServerSettings.ActivityDaysKey, request.ActivityDays), (ServerSettings.SignInAttemptsKey, request.SignInAttempts),
            (ServerSettings.SignInLockoutKey, request.SignInLockoutMinutes),
        }.Select(n => (Number: ServerSettings.Numbers.First(x => x.Key == n.Key), n.Value)).ToList();
        foreach (var (number, value) in numbers)
            if (value is { } v && !ServerSettings.Allows(number, v))
                return Results.BadRequest(new ErrorResponse($"{number.Key} must be {number.Allowed}."));
        TimeZoneInfo? zone = null;
        if (request.TimeZone is { } zoneId && (zoneId.Trim().Length == 0 || !TimeZoneInfo.TryFindSystemTimeZoneById(zoneId.Trim(), out zone)))
            return Results.BadRequest(new ErrorResponse($"\"{zoneId}\" isn't a time zone this server knows. Use a name like Europe/Oslo or America/Chicago."));
        foreach (var key in request.Reset ?? [])
            if (!ServerSettings.Keys.Contains(key))
                return Results.BadRequest(new ErrorResponse($"Can't reset \"{key}\"; only {string.Join(", ", ServerSettings.Keys)}."));
        foreach (var (key, value) in request.Options ?? new Dictionary<string, string>())
        {
            if (ServerSettings.Choices.FirstOrDefault(c => c.Key == key) is not { } choice)
                return Results.BadRequest(new ErrorResponse($"There's no option \"{key}\"; only {string.Join(", ", ServerSettings.Choices.Select(c => c.Key))}."));
            if (!choice.Allowed.Contains(value))
                return Results.BadRequest(new ErrorResponse($"{key} must be {string.Join(" or ", choice.Allowed)}."));
        }

        var changes = new List<string>();
        void Apply(string key, int? value, Func<int> current, string name, string unit)
        {
            if (request.Reset?.Contains(key) == true)
            {
                settings.Reset(key);
                changes.Add($"{name} back to server.toml's ({Plural(current(), unit)})");
            }
            else if (value is { } v && (v != current() || !settings.IsSaved(key)))
            {
                settings.Set(key, v);
                changes.Add($"{name} {Plural(v, unit)}");
            }
        }
        Apply(ServerSettings.HoldHoursKey, request.HoldHours, () => settings.HoldHours, "held jobs kept for", "hour");
        Apply(ServerSettings.SessionTimeoutKey, request.SessionTimeoutMinutes, () => settings.SessionTimeoutMinutes, "session timeout", "minute");

        if (request.Reset?.Contains(ServerSettings.QuotaOverrunKey) == true)
        {
            settings.Reset(ServerSettings.QuotaOverrunKey);
            changes.Add($"over page limits back to the default ({DescribeOverrun(settings.QuotaOverrun)})");
        }
        else if (request.QuotaOverrun is { } o && (o != settings.QuotaOverrun || !settings.IsSaved(ServerSettings.QuotaOverrunKey)))
        {
            settings.Set(ServerSettings.QuotaOverrunKey, o);
            changes.Add($"over page limits: {DescribeOverrun(o)}");
        }

        if (request.Reset?.Contains(ServerSettings.HeldMegabytesKey) == true)
        {
            settings.Reset(ServerSettings.HeldMegabytesKey);
            changes.Add($"held documents per person back to the default ({settings.HeldMegabytesPerUser} MB)");
        }
        else if (request.HeldMegabytesPerUser is { } mb && (mb != settings.HeldMegabytesPerUser || !settings.IsSaved(ServerSettings.HeldMegabytesKey)))
        {
            settings.Set(ServerSettings.HeldMegabytesKey, mb);
            changes.Add(mb == 0 ? "no limit on held documents per person" : $"held documents per person limited to {mb} MB");
        }

        if (request.Reset?.Contains(ServerSettings.AddressMatchingKey) == true)
        {
            settings.Reset(ServerSettings.AddressMatchingKey);
            changes.Add($"jobs without a PC key back to the default ({DescribeMatching(settings.AddressMatching)})");
        }
        else if (request.AddressMatching is { } m && (m != settings.AddressMatching || !settings.IsSaved(ServerSettings.AddressMatchingKey)))
        {
            settings.Set(ServerSettings.AddressMatchingKey, m);
            changes.Add($"jobs without a PC key: {DescribeMatching(m)}");
        }

        foreach (var (number, value) in numbers)
        {
            string Describe(int n) => n == 0 && number.Key is ServerSettings.JobHistoryDaysKey or ServerSettings.ActivityDaysKey
                ? $"{number.Name} ever"
                : $"{number.Name} {Plural(n, number.Unit)}";
            if (request.Reset?.Contains(number.Key) == true)
            {
                settings.Reset(number.Key);
                changes.Add($"{Describe(settings.Get(number.Key))} again (the default)");
            }
            else if (value is { } v && (v != settings.Get(number.Key) || !settings.IsSaved(number.Key)))
            {
                settings.Set(number.Key, v);
                changes.Add(Describe(v));
            }
        }

        foreach (var choice in ServerSettings.Choices)
        {
            if (request.Reset?.Contains(choice.Key) == true)
            {
                settings.Reset(choice.Key);
                changes.Add($"{choice.Label}: {choice.Default} again (the default)");
            }
            else if (request.Options?.GetValueOrDefault(choice.Key) is { } chosen && (chosen != settings.Option(choice.Key) || !settings.IsSaved(choice.Key)))
            {
                settings.Set(choice.Key, chosen);
                changes.Add($"{choice.Label}: {chosen}");
            }
        }

        var zoneBefore = settings.TimeZone.Id;
        if (request.Reset?.Contains(ServerSettings.TimeZoneKey) == true)
        {
            settings.Reset(ServerSettings.TimeZoneKey);
            changes.Add($"time zone back to this machine's ({settings.TimeZone.Id})");
        }
        else if (zone is not null && (zone.Id != zoneBefore || !settings.IsSaved(ServerSettings.TimeZoneKey)))
        {
            settings.Set(ServerSettings.TimeZoneKey, zone.Id);
            changes.Add($"time zone {zone.Id}");
        }
        if (settings.TimeZone.Id != zoneBefore)
        {
            // The daily backup and directory sync are at a time of day; work out when that is now.
            services.GetRequiredService<Backups.BackupService>().Reschedule();
            services.GetRequiredService<ActiveDirectory.DirectorySyncService>().Reschedule();
        }

        if (changes.Count > 0)
            events.Admin(null, $"Server settings: {string.Join("; ", changes)}.");
        return Results.Ok(ServerInfo(config, settings, database, jobs, services));

        static string DescribeOverrun(string overrun) => overrun == QuotaOverrun.Deny
            ? "only jobs that fit in what's left print"
            : "a job prints in full if they're under the limit when it starts";
        static string DescribeMatching(string matching) => matching == AddressMatching.Off
            ? "not matched to anyone"
            : "matched to whoever is signed in at the address they came from";
        static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
    }

    private static IResult CancelJob(long id, JobStore jobs, Spool spool, EventLog events, ILoggerFactory loggers)
    {
        if (jobs.Get(id) is not { } job)
            return Results.NotFound(new ErrorResponse($"No job {id}."));
        if (!jobs.TryTransition(id, JobStatus.Held, JobStatus.Canceled))
            return Results.Conflict(new ErrorResponse($"Job {id} is {job.Status}, not held, so it can't be canceled."));
        spool.Delete(id);
        loggers.CreateLogger("TapQueue.Server.Api.AdminApi").LogInformation("Admin canceled job {Id} ({Name}) of {User}", id, job.Name, job.Username ?? "nobody");
        events.Admin(job.Username is null ? EventLog.Job(id) : EventLog.User(job.Username), $"Canceled \"{job.Name}\" (job #{id}) of {job.Username ?? "nobody"}.");
        return Results.NoContent();
    }

    private static async Task<IResult> CreatePrinter(CreatePrinterRequest request, PrinterStore store, PrinterRegistry printers, EventLog events, CancellationToken ct)
    {
        var id = request.Id?.Trim();
        if (!Ids.IsValid(id))
            return Results.BadRequest(new ErrorResponse($"Printer id must be {Ids.Rule}."));
        if (!PrinterRecord.IsValidUri(request.Uri))
            return Results.BadRequest(new ErrorResponse("Printer uri must be ipp://, ipps://, http:// or https://, e.g. ipp://192.0.2.10/ipp/print."));
        if (store.Get(id!) is not null)
            return Results.Conflict(new ErrorResponse($"Printer \"{id}\" already exists."));

        if ((AdminAccountingApi.PriceProblem(request.PriceMono, allowDefault: false) ?? AdminAccountingApi.PriceProblem(request.PriceColor, allowDefault: false)) is { } price)
            return Results.BadRequest(new ErrorResponse(price));
        var printer = store.Create(new PrinterRecord(id!, Clean(request.Name) ?? id!, Clean(request.Location) ?? "",
            request.Uri.Trim(), request.TlsSkipVerify ?? false, request.PriceMono, request.PriceColor));
        events.Admin(EventLog.Printer(printer.Id), $"Added printer {printer.Name} ({printer.Id}) at {printer.Uri}.");
        await printers.ProbeAsync(printer, ct);
        return Results.Ok(printers.ToAdminDto(printer));
    }

    private static async Task<IResult> UpdatePrinter(string id, UpdatePrinterRequest request, PrinterStore store, PrinterRegistry printers, EventLog events, CancellationToken ct)
    {
        if (store.Get(id) is not { } printer)
            return Results.NotFound(new ErrorResponse($"No printer \"{id}\"."));
        if (request.Uri is not null && !PrinterRecord.IsValidUri(request.Uri))
            return Results.BadRequest(new ErrorResponse("Printer uri must be ipp://, ipps://, http:// or https://, e.g. ipp://192.0.2.10/ipp/print."));

        if ((AdminAccountingApi.PriceProblem(request.PriceMono, allowDefault: true) ?? AdminAccountingApi.PriceProblem(request.PriceColor, allowDefault: true)) is { } price)
            return Results.BadRequest(new ErrorResponse(price));

        printer = store.Update(printer with
        {
            Uri = request.Uri?.Trim() ?? printer.Uri,
            Name = Clean(request.Name) ?? printer.Name,
            Location = request.Location?.Trim() ?? printer.Location,
            TlsSkipVerify = request.TlsSkipVerify ?? printer.TlsSkipVerify,
            // -1 hands the price back to the server's.
            PriceMono = request.PriceMono is null ? printer.PriceMono : request.PriceMono < 0 ? null : request.PriceMono,
            PriceColor = request.PriceColor is null ? printer.PriceColor : request.PriceColor < 0 ? null : request.PriceColor,
        })!;
        printers.Forget(printer.Id);
        events.Admin(EventLog.Printer(printer.Id), $"Changed printer {printer.Name} ({printer.Id}).");
        await printers.ProbeAsync(printer, ct);
        return Results.Ok(printers.ToAdminDto(printer));
    }

    private static IResult DeletePrinter(string id, PrinterStore store, PrinterRegistry printers, QueueStore queues, EventLog events)
    {
        if (queues.PrintingDirectlyTo(id) is { Count: > 0 } direct)
            return Results.Conflict(new ErrorResponse(
                $"{(direct.Count == 1 ? "Queue" : "Queues")} {string.Join(", ", direct.Select(q => q.Id))} {(direct.Count == 1 ? "prints" : "print")} straight to printer \"{id}\". " +
                "Point them at another printer, or make them hold queues, first."));
        var stations = store.StationsUsing(id);
        if (stations.Count > 0)
            return Results.Conflict(new ErrorResponse(
                $"{(stations.Count == 1 ? "Station" : "Stations")} {string.Join(", ", stations)} {(stations.Count == 1 ? "releases" : "release")} to printer \"{id}\". " +
                "Move them with `tapqueue-admin stations move` or remove them first."));
        if (!store.Delete(id))
            return Results.NotFound(new ErrorResponse($"No printer \"{id}\"."));
        printers.Forget(id);
        events.Admin(EventLog.Printer(id), $"Removed printer {id}.");
        return Results.NoContent();
    }

    /// <summary>Why a queue's rules can't be what was asked, or null. Also gives the printer a direct queue names, as it's stored.</summary>
    private static IResult? QueueRulesProblem(string? sidesPolicy, int? maxPages, string? directPrinterId, PrinterStore printers, out string? directPrinter)
    {
        directPrinter = null;
        if (sidesPolicy is not null && !SidesPolicy.All.Contains(sidesPolicy))
            return Results.BadRequest(new ErrorResponse($"sidesPolicy must be one of: {string.Join(", ", SidesPolicy.All)}."));
        if (maxPages is < 0 or > 1_000_000)
            return Results.BadRequest(new ErrorResponse("maxPages must be 0 (no limit) to 1000000."));
        if (Clean(directPrinterId) is { } wanted)
        {
            if (printers.Get(wanted) is not { } printer)
                return Results.BadRequest(new ErrorResponse($"No printer \"{wanted}\" for the queue to print straight to. Add it first."));
            directPrinter = printer.Id;
        }
        return null;
    }

    private static IResult CreateQueue(CreateQueueRequest request, QueueStore queues, PrinterStore printerStore, EventLog events)
    {
        var id = request.Id?.Trim();
        if (!Ids.IsValid(id))
            return Results.BadRequest(new ErrorResponse($"Queue id must be {Ids.Rule}. It becomes part of the URL clients print to."));
        if (Clean(request.Name) is not { } name)
            return Results.BadRequest(new ErrorResponse("Queue name is required. It's the printer name users see in Windows."));
        if (QueueNameProblem(name, id!, queues) is { } problem)
            return problem;
        if (queues.Get(id!) is not null)
            return Results.Conflict(new ErrorResponse($"Queue \"{id}\" already exists."));

        if (QueueRulesProblem(request.SidesPolicy, request.MaxPages, request.DirectPrinterId, printerStore, out var direct) is { } rules)
            return rules;
        // Asking for two-sided printing means the queue offers it; saying both is a mistake to point out.
        var twoSided = request.SidesPolicy is { } sides && sides != SidesPolicy.Any;
        if (twoSided && request.Duplex == false)
            return Results.BadRequest(new ErrorResponse(TwoSidedNeedsDuplex));

        var queue = queues.Create(new QueueRecord(id!, name, Clean(request.Description) ?? QueueRecord.DefaultDescription,
            Clean(request.Location) ?? "", request.Color ?? false, request.Duplex ?? twoSided, Clean(request.DefaultMedia) ?? QueueRecord.Letter,
            request.SidesPolicy ?? SidesPolicy.Any, request.MaxPages ?? 0, direct));
        events.Admin(EventLog.Queue(queue.Id), $"Added queue \"{queue.Name}\" ({queue.Id}){(direct is null ? "" : $", printing straight to {direct}")}.");
        return Results.Ok(ToAdminDto(queue));
    }

    private static IResult UpdateQueue(string id, UpdateQueueRequest request, QueueStore queues, PrinterStore printerStore, EventLog events)
    {
        if (queues.Get(id) is not { } queue)
            return Results.NotFound(new ErrorResponse($"No queue \"{id}\"."));
        if (Clean(request.Name) is { } newName && newName != queue.Name && QueueNameProblem(newName, queue.Id, queues) is { } problem)
            return problem;
        if (QueueRulesProblem(request.SidesPolicy, request.MaxPages, request.DirectPrinterId, printerStore, out var direct) is { } rules)
            return rules;
        // A two-sided rule only means anything on a queue that offers two-sided: asking for one turns that
        // on, unless the same request turns it off. Turning it off under a rule that's staying is refused,
        // rather than leaving a rule that silently does nothing.
        var sidesAfter = request.SidesPolicy ?? queue.SidesPolicy;
        var duplexAfter = request.Duplex ?? (request.SidesPolicy is { } asked && asked != SidesPolicy.Any || queue.Duplex);
        if (sidesAfter != SidesPolicy.Any && !duplexAfter)
            return Results.BadRequest(new ErrorResponse(TwoSidedNeedsDuplex));
        var before = queue;
        queue = queues.Update(queue with
        {
            Name = Clean(request.Name) ?? queue.Name,
            Description = request.Description?.Trim() ?? queue.Description,
            Location = request.Location?.Trim() ?? queue.Location,
            Color = request.Color ?? queue.Color,
            Duplex = duplexAfter,
            DefaultMedia = Clean(request.DefaultMedia) ?? queue.DefaultMedia,
            SidesPolicy = request.SidesPolicy ?? queue.SidesPolicy,
            MaxPages = request.MaxPages ?? queue.MaxPages,
            // Null leaves it; empty makes it a hold queue again.
            DirectPrinterId = request.DirectPrinterId is null ? queue.DirectPrinterId : direct,
        })!;
        var changes = new List<string>();
        if (queue.Duplex != before.Duplex)
            changes.Add(queue.Duplex ? "offers two-sided" : "one-sided only");
        if (queue.SidesPolicy != before.SidesPolicy)
            changes.Add(queue.SidesPolicy switch
            {
                SidesPolicy.ForceTwoSided => "always prints on both sides",
                SidesPolicy.DefaultTwoSided => "prints on both sides unless someone chooses one",
                _ => "prints on one side unless someone chooses two",
            });
        if (queue.MaxPages != before.MaxPages)
            changes.Add(queue.MaxPages == 0 ? "no limit on a job's pages" : $"at most {queue.MaxPages} pages a job");
        if (!string.Equals(queue.DirectPrinterId, before.DirectPrinterId, StringComparison.OrdinalIgnoreCase))
            changes.Add(queue.DirectPrinterId is null ? "holds its jobs for release" : $"prints straight to {queue.DirectPrinterId}");
        events.Admin(EventLog.Queue(queue.Id), $"Changed queue \"{queue.Name}\" ({queue.Id}){(changes.Count > 0 ? ": " + string.Join("; ", changes) : "")}.");
        return Results.Ok(ToAdminDto(queue));
    }

    private const string TwoSidedNeedsDuplex =
        "A queue that prints on both sides has to offer two-sided: turn duplex on, or set the sides rule to any to make it one-sided.";

    /// <summary>The most a queue name may be: CUPS takes printer names up to 127 characters.</summary>
    private const int MaxQueueNameLength = 127;

    /// <summary>
    /// A queue's name becomes a printer's name on every PC, where it's also how the TapQueue service
    /// tells its printers apart. So it has to be one a PC can use, and no other queue's.
    /// </summary>
    private static IResult? QueueNameProblem(string name, string id, QueueStore queues)
    {
        if (name.Length > MaxQueueNameLength)
            return Results.BadRequest(new ErrorResponse($"Queue name can be at most {MaxQueueNameLength} characters."));
        if (name.Any(char.IsControl))
            return Results.BadRequest(new ErrorResponse("Queue name can't have tabs, line breaks or other control characters."));
        if (queues.List().FirstOrDefault(q => !string.Equals(q.Id, id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase)) is { } other)
            return Results.Conflict(new ErrorResponse(
                $"Queue \"{other.Id}\" is already named \"{other.Name}\". PCs know their printers by name, so each queue needs its own."));
        return null;
    }

    private static QueueAdminDto ToAdminDto(QueueRecord q) =>
        new(q.Id, q.Name, q.Description, q.Location, q.Color, q.Duplex, q.DefaultMedia, $"/ipp/{q.Id}", q.SidesPolicy, q.MaxPages, q.DirectPrinterId);

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IResult CreateBadge(CreateBadgeRequest request, UserStore users, BadgeStore badges, UnknownTaps unknownTaps, EventLog events)
    {
        var card = BadgeStore.Normalize(request.Card ?? "");
        if (card.Length == 0)
            return Results.BadRequest(new ErrorResponse("card is required"));
        if (card.Length > BadgeStore.MaxCardLength)
            return Results.BadRequest(new ErrorResponse($"card is longer than {BadgeStore.MaxCardLength} characters"));
        var user = users.FindByUsername(request.Username ?? "");
        if (user is null)
            return Results.NotFound(new ErrorResponse($"No user \"{request.Username}\"."));
        if (badges.FindByCard(card) is { } existing)
            return Results.Conflict(new ErrorResponse($"That card is already linked to {existing.Username} (badge {existing.Id})."));

        var badge = badges.Add(user.Id, card, request.Label?.Trim() ?? "");
        unknownTaps.Remove(card);
        events.Admin(EventLog.User(user.Username), $"Linked card {badge.CardHint} to {user.Username}.");
        return Results.Ok(badge.ToDto());
    }

    private static IResult UpdateBadge(long id, UpdateBadgeRequest request, BadgeStore badges, UserStore users, EventLog events)
    {
        if (badges.Get(id) is not { } badge)
            return Results.NotFound(new ErrorResponse($"No badge {id}."));
        var userId = badge.UserId;
        if (request.Username is not null)
        {
            if (users.FindByUsername(request.Username) is not { } user)
                return Results.NotFound(new ErrorResponse($"No user \"{request.Username}\"."));
            userId = user.Id;
        }
        var updated = badges.Update(id, userId, request.Label?.Trim() ?? badge.Label)!;
        events.Admin(EventLog.User(updated.Username), updated.UserId == badge.UserId
            ? $"Changed card {badge.CardHint} of {badge.Username}."
            : $"Moved card {badge.CardHint} from {badge.Username} to {updated.Username}.");
        return Results.Ok(updated.ToDto());
    }

    private static IResult CreateUser(CreateUserRequest request, UserStore users, UserLifecycle lifecycle)
    {
        var username = request.Username?.Trim();
        if (string.IsNullOrEmpty(username))
            return Results.BadRequest(new ErrorResponse("username is required"));
        if (users.FindByUsername(username) is not null)
            return Results.Conflict(new ErrorResponse($"User \"{username}\" already exists."));

        var (user, token) = lifecycle.Create(username, request.DisplayName);
        return Results.Ok(new UserTokenResponse(user.ToDto(), token));
    }

    private static IResult UpdateUser(string username, UpdateUserRequest request, UserStore users, GroupStore groups, UserLifecycle lifecycle)
    {
        if (users.FindByUsername(username) is not { } user)
            return Results.NotFound(new ErrorResponse($"No user \"{username}\"."));
        try
        {
            if (Clean(request.DisplayName) is { } displayName)
                user = lifecycle.Rename(user, displayName);
            if (request.Disabled is { } disabled)
                user = lifecycle.SetDisabled(user, disabled);
        }
        catch (UserChangeRefusedException ex)
        {
            return AdminApi.Refused(ex);
        }
        return Results.Ok(user.ToAdminDto(groups.Memberships().GetValueOrDefault(user.Id) ?? []));
    }

    private static IResult DeleteUser(string username, UserStore users, UserLifecycle lifecycle)
    {
        if (users.FindByUsername(username) is not { } user)
            return Results.NotFound(new ErrorResponse($"No user \"{username}\"."));
        try
        {
            lifecycle.Delete(user);
        }
        catch (UserChangeRefusedException ex)
        {
            return AdminApi.Refused(ex);
        }
        return Results.NoContent();
    }

    private static IResult ResetToken(string username, UserStore users, EventLog events)
    {
        var user = users.FindByUsername(username);
        if (user is null)
            return Results.NotFound(new ErrorResponse($"No user \"{username}\"."));
        var token = Tokens.New();
        users.SetTokenHash(user.Id, Tokens.Hash(token));
        events.Admin(EventLog.User(user.Username), $"Reset {user.Username}'s client token; the old one stopped working.");
        return Results.Ok(new UserTokenResponse(user.ToDto(), token));
    }

    private static async Task<IResult> Release(AdminReleaseRequest request, UserStore users, PrinterRegistry printers,
        ReleaseService release, CancellationToken ct)
    {
        var user = users.FindByUsername(request.Username ?? "");
        if (user is null)
            return Results.NotFound(new ErrorResponse($"No user \"{request.Username}\"."));
        var printer = printers.Find(request.PrinterId ?? "");
        if (printer is null)
            return Results.NotFound(new ErrorResponse($"Unknown printer \"{request.PrinterId}\"."));
        return Results.Ok(await release.ReleaseAsync(user, printer, request.JobIds, EventLog.CurrentAdmin, "from the admin console", ct));
    }

    /// <summary>409 when Active Directory owns what was about to change, 403 when the admin's role doesn't reach it.</summary>
    internal static IResult Refused(UserChangeRefusedException ex) => ex is AdminRightsException
        ? AdminAccess.Forbidden(ex.Message)
        : Results.Conflict(new ErrorResponse(ex.Message));
}
