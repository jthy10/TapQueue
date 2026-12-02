using TapQueue.Server.Data;
using TapQueue.Server.Jobs;
using TapQueue.Server.Printers;
using TapQueue.Shared.Api;

namespace TapQueue.Server.Api;

/// <summary>Endpoints used by release stations. Authenticated with the station's own token.</summary>
public static class StationApi
{
    public static void MapStationApi(this IEndpointRouteBuilder app)
    {
        var station = app.MapGroup("/api/v1/station").AddEndpointFilter(RequireStation);

        station.MapGet("/", (HttpContext http, PrinterRegistry printers) =>
        {
            var current = CurrentStation(http);
            return printers.Find(current.PrinterId) is { } printer
                ? Results.Ok(new StationInfoResponse(current.Id, printers.ToDto(printer)))
                : Results.Conflict(new ErrorResponse($"Station \"{current.Id}\" is assigned to printer \"{current.PrinterId}\", which doesn't exist."));
        });
        station.MapPost("/tap", Tap);
        station.MapPost("/heartbeat", (StationHeartbeatRequest beat, HttpContext http, StationStore stations, StationBuildStore builds) =>
        {
            var current = CurrentStation(http);
            var command = stations.Heartbeat(current.Id, beat);
            return new StationHeartbeatResponse(current.Settings.ToDto(), command, builds.Latest()?.ToStationDto());
        });
        station.MapGet("/builds/{sha256}", (string sha256, StationBuildStore builds) =>
            builds.Find(sha256) is { } build && builds.FileFor(build.Sha256) is { } path
                ? Results.File(path, "application/octet-stream", "tapqueue-station")
                : Results.NotFound(new ErrorResponse("No such station build.")));
    }

    private static async Task<IResult> Tap(StationTapRequest request, HttpContext http, BadgeStore badges, UserStore users,
        PrinterRegistry printers, ReleaseService release, UnknownTaps unknownTaps, AccessPolicy access, EventLog events, ServerSettings settings,
        StationScreens screens, UserNotices notices, BadgeEnrollments enrollments, Accounts accounts, ILoggerFactory loggers)
    {
        // Whatever the tap comes to is also what the station's screen shows, if it has one.
        IResult Answer(StationTapResponse response)
        {
            screens.Show(CurrentStation(http).Id, response.Outcome, response.Message);
            return Results.Ok(response);
        }

        var logger = loggers.CreateLogger("TapQueue.Server.Api.StationApi");
        var station = CurrentStation(http);
        var card = BadgeStore.Normalize(request.Card ?? "");
        if (card.Length == 0)
            return Results.BadRequest(new ErrorResponse("card is required"));
        if (card.Length > BadgeStore.MaxCardLength)
            return Results.BadRequest(new ErrorResponse($"card is longer than {BadgeStore.MaxCardLength} characters"));

        var printer = printers.Find(station.PrinterId);
        if (printer is null)
            return Results.Conflict(new ErrorResponse($"Station \"{station.Id}\" is assigned to printer \"{station.PrinterId}\", which doesn't exist."));

        if (!station.Settings.Enabled)
        {
            logger.LogInformation("Tap at disabled station {Station} ignored", station.Id);
            return Answer(new StationTapResponse(TapOutcome.StationDisabled,
                station.Settings.MaintenanceMessage.Length > 0 ? station.Settings.MaintenanceMessage : "This station is out of service. Use another printer.", null, []));
        }

        var badge = badges.Use(card);
        var user = badge is null ? null : users.FindById(badge.UserId);
        // Someone signed in said they'd tap their new card here about now: it's theirs.
        if (user is null && settings.BadgeSelfEnroll && enrollments.Claim(station.Id) is { } waitingId && users.FindById(waitingId) is { Disabled: false } owner)
        {
            badges.Add(owner.Id, card);
            unknownTaps.Remove(card);
            enrollments.Linked(owner.Id, BadgeStore.Hint(card));
            logger.LogInformation("{User} linked card {Hint} to their account at station {Station}", owner.Username, BadgeStore.Hint(card), station.Id);
            events.Record(EventCategory.Tap, owner.Username, EventLog.User(owner.Username),
                $"{owner.Username} linked card {BadgeStore.Hint(card)} to their own account by tapping it at station {station.Id}.");
            return Answer(new StationTapResponse(TapOutcome.Enrolled, $"Hi {owner.DisplayName}, this card is now yours. Tap it again to print.", owner.ToDto(), []));
        }
        if (user is null)
        {
            unknownTaps.Add(card, station.Id);
            logger.LogInformation("Unknown badge {Hint} tapped at station {Station}", BadgeStore.Hint(card), station.Id);
            events.Record(EventCategory.Tap, EventLog.Station(station.Id), EventLog.Station(station.Id),
                $"Unknown card {BadgeStore.Hint(card)} tapped at station {station.Id}.");
            // Where people may link their own card, say how: "ask an admin" sends them to someone they don't need.
            return Answer(new StationTapResponse(TapOutcome.UnknownBadge, settings.BadgeSelfEnroll
                ? "Badge not recognized. To make it yours, choose Link my badge in TapQueue on your PC or the web page, then tap it again."
                : "Badge not recognized. Ask an admin to link it to your account.", null, []));
        }

        if (user.Disabled)
        {
            logger.LogInformation("Disabled user {User} tapped at station {Station}", user.Username, station.Id);
            events.Record(EventCategory.Tap, EventLog.Station(station.Id), EventLog.User(user.Username),
                $"{user.Username} tapped at station {station.Id}, but their account is disabled.");
            return Answer(new StationTapResponse(TapOutcome.Disabled, $"Sorry {user.DisplayName}, your account is disabled. Ask an admin.", user.ToDto(), []));
        }

        if (!access.CanReleaseAt(user.Id, printer.Id))
        {
            events.Record(EventCategory.Tap, EventLog.Station(station.Id), EventLog.User(user.Username),
                $"{user.Username} tapped at station {station.Id}, but their groups don't allow printing at {printer.Name}.");
            notices.Add(user.Id, $"You tapped at {printer.Name}, but you aren't allowed to print there.");
            return Answer(new StationTapResponse(TapOutcome.NotAllowed, $"Sorry {user.DisplayName}, you can't print at {printer.Name}.", user.ToDto(), []));
        }

        // Not tied to the request: the station giving up on a slow printer shouldn't leave a job half-sent.
        var releasing = release.ReleaseAsync(user, printer, jobIds: null, EventLog.Station(station.Id), $"at station {station.Id}", CancellationToken.None);
        // A big job, or a printer that's busy, can take minutes. The station reads the next card
        // meanwhile: past the wait, the tap is answered and the release carries on here. What comes
        // of it is in the activity log, and anything that fails goes back on hold.
        if (await Task.WhenAny(releasing, Task.Delay(settings.TapWait)) != releasing)
        {
            _ = releasing.ContinueWith(t =>
            {
                if (t.IsFaulted)
                    logger.LogError(t.Exception, "Releasing {User}'s jobs at station {Station} failed", user.Username, station.Id);
                // The tap was answered "on their way"; if some didn't get there, the screen says so after all.
                else if (t.Result.Results.FirstOrDefault(r => !r.Success) is { } failure)
                {
                    screens.Show(station.Id, TapOutcome.Failed, $"Couldn't print: {failure.Error}");
                    notices.Add(user.Id, $"Your tap at {printer.Name} didn't print everything: {failure.Error}");
                }
            }, TaskScheduler.Default);
            logger.LogInformation("{User} tapped at station {Station}: still sending to {Printer}", user.Username, station.Id, printer.Id);
            return Answer(new StationTapResponse(TapOutcome.Releasing, $"Hi {user.DisplayName}, your jobs are on their way to {printer.Name}.", user.ToDto(), []));
        }
        var result = await releasing;
        var sent = result.Results.Count(r => r.Success);
        var failed = result.Results.Count - sent;
        logger.LogInformation("{User} tapped at station {Station}: {Sent} released, {Failed} failed", user.Username, station.Id, sent, failed);
        if (sent + failed == 0)
            events.Record(EventCategory.Tap, EventLog.Station(station.Id), EventLog.User(user.Username),
                $"{user.Username} tapped at station {station.Id} with nothing waiting.");

        var (outcome, message) = (sent, failed) switch
        {
            (0, 0) => (TapOutcome.NoJobs, $"Hi {user.DisplayName}, you have nothing waiting to print."),
            (_, 0) => (TapOutcome.Released, $"Hi {user.DisplayName}, printing {Plural(sent, "job")}.{Paid()}"),
            (0, _) => (TapOutcome.Failed, $"Couldn't print: {result.Results.First(r => !r.Success).Error}"),
            _ => (TapOutcome.Failed, $"Printing {Plural(sent, "job")}; {failed} couldn't be sent and are still held."),
        };
        // Where people pay from a balance: what that tap cost, and what they have left.
        string Paid() => accounts.Settings().Mode == AccountingMode.Enforce && result.Results.Sum(r => r.Success ? r.Cost ?? 0 : 0) is > 0 and var spent
            ? $" That's {accounts.Format(spent)}; you have {accounts.Format(accounts.Balance(user.Id))} left."
            : "";
        // They're standing at a printer with nothing coming out; their PC is where they'll look next.
        if (sent + failed == 0)
            notices.Add(user.Id, $"You tapped at {printer.Name}, but nothing was waiting to print.");
        else if (failed > 0)
            notices.Add(user.Id, $"Your tap at {printer.Name} didn't print{(sent == 0 ? "" : " everything")}: {result.Results.First(r => !r.Success).Error}");
        return Answer(new StationTapResponse(outcome, message, user.ToDto(), result.Results));
    }

    private static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static StationRecord CurrentStation(HttpContext http) => (StationRecord)http.Items[nameof(StationRecord)]!;

    private static async ValueTask<object?> RequireStation(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var token = ClientApi.BearerToken(http);
        var station = token is null ? null : http.RequestServices.GetRequiredService<StationStore>().Touch(Tokens.Hash(token), http.ClientIp());
        if (station is null)
            return Results.Json(new ErrorResponse("Unknown station token."), statusCode: StatusCodes.Status401Unauthorized);

        http.Items[nameof(StationRecord)] = station;
        return await next(context);
    }
}
