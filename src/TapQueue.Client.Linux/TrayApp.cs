using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using System.Diagnostics;
using TapQueue.Shared;
using TapQueue.Shared.Api;

namespace TapQueue.Client.Linux;

/// <summary>
/// The tray app, one per signed-in desktop user: keeps a session open with the server (which is
/// how the server knows whose print jobs come from this PC) and shows their printers and jobs. Printers and
/// updates are handled for the whole PC by the TapQueue service (<see cref="LinuxService"/>).
/// The tray icon needs a desktop that shows StatusNotifierItem/AppIndicator icons (Ubuntu's
/// GNOME does out of the box, as do KDE and most others).
/// </summary>
public sealed class TrayApp : Application
{
    /// <param name="Start">The command line, and what the tray app this one replaced had to say.</param>
    public sealed record Options(ClientConfig Config, RestartArgs Start);

    /// <summary>Set by <see cref="Program"/> before Avalonia creates the app.</summary>
    public static Options Start { get; set; } = null!;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    /// <summary>After the server said this PC user can't print with TapQueue: only an admin can change that, so there's no hurry to ask again.</summary>
    private static readonly TimeSpan RefusedRetryDelay = TimeSpan.FromMinutes(5);

    private TapQueueApi _api = null!;
    private TapNotices _notices = null!;
    private TrayIcon _tray = null!;
    private WindowIcon _connectedIcon = null!;
    private WindowIcon _disconnectedIcon = null!;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _heartbeatTimer = new();
    private readonly DispatcherTimer _retryTimer = new() { Interval = RetryDelay };
    private readonly DateTime _exeWrittenAt = File.GetLastWriteTimeUtc(Environment.ProcessPath!);
    private readonly string? _launcher = LinuxBuilds.LauncherFor(Environment.ProcessPath!);

    private List<JobDto> _jobs = [];
    private List<JobDto> _heldJobs = [];
    private List<PrinterDto>? _printers;
    private List<QueueDto>? _queues;
    private HashSet<long>? _knownJobIds;
    private bool _connected;
    private bool _signedOut;
    private bool _needsSignIn;
    private bool _polling;
    private bool _checkingForUpdates;
    private bool _refreshing;
    private bool _linkingBadge;
    private MyAccountDto? _account;
    private string? _lastError;
    private PrintersAndQueueWindow? _window;
    private SignInWindow? _signInWindow;

    public TapQueueApi Api => _api;
    public bool Connected => _connected;

    /// <summary>The printers this person can pick up at, as of the last look (<see cref="RefreshAsync"/>) or sign-in.</summary>
    public IReadOnlyList<PrinterDto> Printers => !_connected ? [] : _printers ?? _api.Session?.Printers ?? [];

    /// <summary>The queues this person can print to, likewise.</summary>
    public IReadOnlyList<QueueDto> Queues => !_connected ? [] : _queues ?? _api.Session?.Queues ?? [];

    /// <summary>The jobs "My print queue" lists (<see cref="PrintQueue.Visible"/>).</summary>
    public IReadOnlyList<JobDto> Jobs => _jobs;
    public IReadOnlyList<JobDto> HeldJobs => _heldJobs;
    public WindowIcon AppIcon => _connectedIcon;

    public override void Initialize()
    {
        Name = "TapQueue";
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Default; // follow the desktop's light/dark setting
    }

    public override void OnFrameworkInitializationCompleted()
    {
        _api = new TapQueueApi(Start.Config) { VerifySession = UpdateCheckSocket.VerifySessionAsync, ServiceSignIn = UpdateCheckSocket.SignInAsync };
        _notices = new TapNotices(_api.GetNoticesAsync);
        _connectedIcon = TrayIconImage.Create(connected: true);
        _disconnectedIcon = TrayIconImage.Create(connected: false);
        _tray = new TrayIcon
        {
            Icon = _disconnectedIcon,
            ToolTipText = "TapQueue — connecting…",
            Menu = [],
            IsVisible = true,
        };
        _tray.Clicked += (_, _) =>
        {
            if (_needsSignIn) ShowSignInWindow();
            else ShowWindow(queue: true);
        };
        TrayIcon.SetIcons(this, [_tray]);

        _pollTimer.Tick += async (_, _) => await PollAsync();
        _heartbeatTimer.Tick += async (_, _) => await HeartbeatAsync();
        _retryTimer.Tick += async (_, _) => await ConnectAsync();

        BuildMenu();
        if (Start.Start.UpdatedFrom is { } updatedFrom)
            Notify("TapQueue updated", $"Now running {TapQueueVersion.Current} (was {updatedFrom}).");
        if (Start.Start.Refreshed is { } refreshed)
            Notify("TapQueue refreshed", refreshed, urgent: Start.Start.RefreshFailed);
        _ = ConnectAsync();
        base.OnFrameworkInitializationCompleted();
    }

    private async Task ConnectAsync()
    {
        // Also checked here, not only on heartbeats, so a tray app that can't reach the server
        // (or was signed out) still restarts into a newly installed build.
        if (RestartIfUpdated())
            return;
        _retryTimer.Stop();
        _signedOut = false;
        try
        {
            await OnSignedInAsync(await _api.SignInAsync());
        }
        catch (SignInRequiredException ex)
        {
            if (!_connected) // unless "Sign in as…" finished first
                NeedSignIn(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TapQueueApiException or TaskCanceledException)
        {
            SetConnected(false, ex.Message);
            _retryTimer.Interval = ex is TapQueueApiException { Status: System.Net.HttpStatusCode.Conflict } ? RefusedRetryDelay : RetryDelay;
            _retryTimer.Start();
        }
    }

    private async Task OnSignedInAsync(ClientSessionResponse session)
    {
        _needsSignIn = false;
        _knownJobIds = null;
        (_printers, _queues) = (null, null);
        SetConnected(true, null);
        _heartbeatTimer.Interval = TimeSpan.FromSeconds(Math.Max(10, session.HeartbeatSeconds));
        _heartbeatTimer.Start();
        _pollTimer.Start();
        await PollAsync();
        await RefreshAccountAsync();
    }

    /// <summary>What this person has left to print with, where printing is paid for from a balance; otherwise forgotten.</summary>
    private async Task RefreshAccountAsync()
    {
        try
        {
            _account = await _api.GetAccountAsync() is { Mode: AccountingMode.Enforce } account ? account : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TapQueueApiException or TaskCanceledException)
        {
            // The next heartbeat asks again.
        }
    }

    /// <summary>
    /// The server wants a domain account and none is remembered. Keep checking now and then, in case
    /// an admin switches back to signing in as the PC's user.
    /// </summary>
    private void NeedSignIn(string message)
    {
        _pollTimer.Stop();
        _heartbeatTimer.Stop();
        (_jobs, _heldJobs) = ([], []);
        if (!_needsSignIn)
            Notify("Sign in to TapQueue", "Click the TapQueue icon, or choose Sign in as… from its menu, to print with your domain account.");
        _needsSignIn = true;
        SetConnected(false, message);
        _retryTimer.Start();
    }

    /// <summary>"Sign in as…". Returns why it didn't work, or null if it did.</summary>
    private async Task<string?> SignInAsAsync(string username, string password)
    {
        _retryTimer.Stop();
        try
        {
            var session = await _api.SignInWithPasswordAsync(username, password);
            _signedOut = false;
            await OnSignedInAsync(session);
            Notify("Signed in", $"Print jobs from this PC now go to {session.User.DisplayName}.");
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TapQueueApiException or TaskCanceledException)
        {
            if (!_connected)
                _retryTimer.Start();
            return ex is HttpRequestException or TaskCanceledException ? $"Can't reach the TapQueue server: {ex.Message}" : ex.Message;
        }
    }

    private async Task SignOutAsync()
    {
        _pollTimer.Stop();
        _heartbeatTimer.Stop();
        _retryTimer.Stop();
        await _api.SignOutAsync();
        _needsSignIn = true; // no notification: they just did this
        (_jobs, _heldJobs) = ([], []);
        SetConnected(false, null);
        _retryTimer.Start();
    }

    private async Task PollAsync()
    {
        if (_polling || !_connected) return;
        _polling = true;
        try
        {
            _jobs = PrintQueue.Visible(await _api.GetJobsAsync(), DateTimeOffset.UtcNow);
            _heldJobs = _jobs.Where(PrintQueue.IsHeld).ToList();
            var ids = _heldJobs.Select(j => j.Id).ToHashSet();
            if (_knownJobIds is not null)
            {
                var added = _heldJobs.Where(j => !_knownJobIds.Contains(j.Id)).ToList();
                if (added.Count == 1)
                    Notify("Print job held", $"\"{added[0].Name}\" is waiting. Release it at any TapQueue printer.");
                else if (added.Count > 1)
                    Notify("Print jobs held", $"{added.Count} jobs are waiting. Release them at any TapQueue printer.");
            }
            var changed = _knownJobIds is null || !ids.SetEquals(_knownJobIds);
            _knownJobIds = ids;
            if (changed)
            {
                UpdateTooltip();
                BuildMenu();
            }
            _window?.RefreshView();
            // Something that didn't print, and why: a tap that printed nothing, a job the printer gave up on, a job the queue refused.
            foreach (var notice in await _notices.NewAsync())
                Notify("Didn't print", notice, urgent: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TapQueueApiException or TaskCanceledException)
        {
            OnConnectionLost(ex);
        }
        finally
        {
            _polling = false;
        }
    }

    private async Task HeartbeatAsync()
    {
        if (RestartIfUpdated())
            return;
        try
        {
            await _api.HeartbeatAsync();
            await RefreshAccountAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TapQueueApiException or TaskCanceledException)
        {
            OnConnectionLost(ex);
        }
    }

    /// <summary>Asks the server again for this person's printers, queues and jobs.</summary>
    public async Task RefreshAsync()
    {
        if (!_connected) return;
        try
        {
            _printers = await _api.GetPrintersAsync();
            _queues = await _api.GetQueuesAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TapQueueApiException or TaskCanceledException)
        {
            // The poll below finds out the same way, and deals with it.
        }
        await PollAsync();
    }

    public async Task<ReleaseResponse?> ReleaseAsync(string printerId, IReadOnlyList<long>? jobIds)
    {
        try
        {
            var response = await _api.ReleaseAsync(printerId, jobIds);
            var ok = response.Results.Count(r => r.Success);
            var failed = response.Results.Where(r => !r.Success).ToList();
            var printer = Printers.FirstOrDefault(p => p.Id == printerId)?.Name ?? printerId;
            if (response.Results.Count == 0)
                Notify("Nothing to release", "You have no held print jobs.");
            else if (failed.Count == 0)
                Notify("Released", $"{ok} job{(ok == 1 ? "" : "s")} sent to {printer}{Spent(response)}."
                    + string.Concat(response.Results.Select(r => r.Note).OfType<string>().Distinct().Select(note => "\n" + note)));
            else
                Notify("Some jobs didn't print", string.Join("\n", failed.Select(f => $"{f.JobName}: {f.Error}")), urgent: true);
            await PollAsync();
            await RefreshAccountAsync();
            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException or TapQueueApiException or TaskCanceledException)
        {
            Notify("Release failed", ex.Message, urgent: true);
            return null;
        }
    }

    /// <summary>
    /// Deletes jobs that are waiting and stops ones already sent to a printer. Returns what's worth
    /// telling the person: what was stopped and given back, and anything that couldn't be done.
    /// </summary>
    public async Task<List<string>> DeleteAsync(IReadOnlyList<JobDto> jobs)
    {
        var notes = await PrintQueue.DeleteAsync(_api, jobs);
        await PollAsync();
        return notes;
    }

    /// <summary>
    /// Asks the TapQueue service to check the server for a new client and install it
    /// (<see cref="UpdateCheckSocket"/>); once it has, restarts into it.
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        if (_checkingForUpdates) return;
        _checkingForUpdates = true;
        BuildMenu();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15)); // a slow download
            var reply = await UpdateCheckSocket.CheckAsync(timeout.Token);
            switch (reply.Outcome)
            {
                case UpdateOutcome.UpToDate:
                    Notify("TapQueue is up to date", $"You have {TapQueueVersion.Current}, the version your TapQueue server provides.");
                    break;
                case UpdateOutcome.NoBuild:
                    Notify("No updates", "Your TapQueue server doesn't provide Linux client updates.");
                    break;
                case UpdateOutcome.Installed:
                    if (!RestartIfUpdated())
                        Notify("TapQueue updated", $"Installed {reply.Version}. It starts next time you sign in.");
                    break;
                default:
                    Notify("Update failed", reply.Error ?? "The TapQueue service couldn't install the update.", urgent: true);
                    break;
            }
        }
        catch (TimeoutException)
        {
            Notify("Can't check for updates", "The TapQueue service isn't running on this PC. Ask your IT team to reinstall TapQueue.", urgent: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or OperationCanceledException)
        {
            Notify("Can't check for updates", ex.Message, urgent: true);
        }
        finally
        {
            _checkingForUpdates = false;
            BuildMenu();
        }
    }

    /// <summary>
    /// "Refresh TapQueue": asks the TapQueue service to remove and add this PC's TapQueue printers in
    /// CUPS again (<see cref="UpdateCheckSocket"/>), for when one has gone missing or stopped working,
    /// then starts the tray app afresh, which signs in again and says how the printers went.
    /// </summary>
    private async Task RefreshTapQueueAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        BuildMenu();
        (string Text, bool Failed) result;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10)); // each printer can take a while
            result = RestartArgs.Describe(await UpdateCheckSocket.RefreshPrintersAsync(timeout.Token));
        }
        catch (TimeoutException)
        {
            result = RestartArgs.DescribeFailure(RestartArgs.ServiceNotRunning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or OperationCanceledException)
        {
            result = RestartArgs.DescribeFailure(ex.Message);
        }
        if (StartNext(_launcher ?? Environment.ProcessPath!, RestartArgs.AfterRefresh(Start.Start.AppArgs, Environment.ProcessId, result.Text, result.Failed)))
            return;
        // Couldn't start again: sign in again instead.
        _refreshing = false;
        Notify("TapQueue refreshed", result.Text, urgent: result.Failed);
        await ConnectAsync();
    }

    /// <summary>
    /// The TapQueue service installs a new build when one is published, pointing the tapqueue-client
    /// launcher at it (<see cref="LinuxBuilds"/>). Start the new program (it waits for this one to
    /// exit) and exit. A development build run from elsewhere restarts when its file is rebuilt.
    /// </summary>
    private bool RestartIfUpdated()
    {
        string exe;
        if (_launcher is not null)
        {
            if (LinuxBuilds.CurrentBuild(_launcher) is not { } current || current == Environment.ProcessPath)
                return false;
            exe = _launcher;
        }
        else
        {
            exe = Environment.ProcessPath!;
            if (!File.Exists(exe) || File.GetLastWriteTimeUtc(exe) == _exeWrittenAt)
                return false;
        }
        return StartNext(exe, RestartArgs.AfterUpdate(Start.Start.AppArgs, Environment.ProcessId, TapQueueVersion.Current));
    }

    /// <summary>Starts <paramref name="exe"/> with <paramref name="args"/> and exits. False if it couldn't be started.</summary>
    private bool StartNext(string exe, IEnumerable<string> args)
    {
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // mid-swap; an update tries again next heartbeat
        }
        Exit();
        return true;
    }

    private void OnConnectionLost(Exception ex)
    {
        _pollTimer.Stop();
        _heartbeatTimer.Stop();
        if (ex is SignInRequiredException)
        {
            // The session lapsed and the server no longer knows the remembered domain sign-in.
            NeedSignIn(ex.Message);
            return;
        }
        if (ex is TapQueueApiException { Status: System.Net.HttpStatusCode.Forbidden })
        {
            // An admin signed this session out. Stay out (jobs printed here no longer go to this
            // user) until the user signs in again from the menu or signs in to the desktop again.
            _signedOut = true;
            SetConnected(false, ex.Message);
            Notify("Signed out of TapQueue", ex.Message, urgent: true);
            return;
        }
        SetConnected(false, ex.Message);
        _retryTimer.Start();
    }

    private void SetConnected(bool connected, string? error)
    {
        _connected = connected;
        _lastError = error;
        _tray.Icon = connected ? _connectedIcon : _disconnectedIcon;
        UpdateTooltip();
        BuildMenu();
        _window?.RefreshView();
    }

    private void UpdateTooltip() =>
        _tray.ToolTipText = _connected ? $"TapQueue — {_heldJobs.Count} held job{(_heldJobs.Count == 1 ? "" : "s")}"
            : _needsSignIn ? "TapQueue — not signed in"
            : _signedOut ? "TapQueue — signed out"
            : "TapQueue — can't reach server";

    /// <summary>The menu is rebuilt whenever what it shows changes, since tray menus are exported to the desktop.</summary>
    private void BuildMenu()
    {
        var menu = new NativeMenu();

        var status = _connected ? $"Signed in as {_api.Session?.User.DisplayName}"
            : _needsSignIn ? "Not signed in"
            : _signedOut ? "Signed out by an admin"
            : $"Not connected{(_lastError is null ? "" : $": {Shorten(_lastError, 60)}")}";
        menu.Add(new NativeMenuItem(status) { IsEnabled = false });
        menu.Add(new NativeMenuItem($"{_heldJobs.Count} held job{(_heldJobs.Count == 1 ? "" : "s")}") { IsEnabled = false });
        if (_connected && _account is not null)
            menu.Add(new NativeMenuItem($"Balance: {Money.Format(_account.Balance, _account.Currency)}") { IsEnabled = false });
        menu.Add(new NativeMenuItemSeparator());

        var releaseAll = new NativeMenuItem("Release all to") { IsEnabled = _connected && _heldJobs.Count > 0, Menu = [] };
        foreach (var printer in Printers)
        {
            var item = new NativeMenuItem(printer.Online ? printer.Name : $"{printer.Name} (offline)");
            item.Click += async (_, _) => await ReleaseAsync(printer.Id, null);
            releaseAll.Menu.Add(item);
        }
        menu.Add(releaseAll);
        var linkBadge = new NativeMenuItem("Link my badge at") { IsEnabled = _connected && !_linkingBadge && Printers.Count > 0, Menu = [] };
        foreach (var printer in Printers)
        {
            var item = new NativeMenuItem(printer.Name);
            item.Click += async (_, _) => await LinkBadgeAsync(printer);
            linkBadge.Menu.Add(item);
        }
        menu.Add(linkBadge);
        menu.Add(Item("View printers and queue…", () => ShowWindow(queue: false)));
        if (!_connected && !_needsSignIn)
            menu.Add(Item(_signedOut ? "Sign in again" : "Retry connection", () => _ = ConnectAsync()));
        menu.Add(new NativeMenuItemSeparator());
        // Only when the server asks for a name and password; otherwise TapQueue signs in as the PC's user.
        var domain = _api.SignInMode == ClientSignIn.Domain;
        menu.Add(new NativeMenuItem("Sign in as…") { IsEnabled = domain }.WithClick(ShowSignInWindow));
        if (domain && _api.Remembered is not null)
            menu.Add(Item("Sign out", () => _ = SignOutAsync()));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(new NativeMenuItem($"TapQueue {TapQueueVersion.Current}") { IsEnabled = false });
        // Reinstalls this PC's TapQueue printers and reloads the tray app.
        menu.Add(new NativeMenuItem(_refreshing ? "Refreshing TapQueue…" : "Refresh TapQueue") { IsEnabled = !_refreshing }
            .WithClick(() => _ = RefreshTapQueueAsync()));
        menu.Add(new NativeMenuItem(_checkingForUpdates ? "Checking for updates…" : "Check for updates") { IsEnabled = !_checkingForUpdates }
            .WithClick(() => _ = CheckForUpdatesAsync()));
        menu.Add(Item("Exit", Exit));
        _tray.Menu = menu;

        static NativeMenuItem Item(string header, Action onClick) => new NativeMenuItem(header).WithClick(onClick);
    }

    private void ShowSignInWindow()
    {
        if (_signInWindow is not null)
        {
            _signInWindow.Activate();
            return;
        }
        _signInWindow = new SignInWindow(this, SignInAsAsync, _api.Remembered?.Username);
        _signInWindow.Closed += (_, _) => _signInWindow = null;
        _signInWindow.Show();
        _signInWindow.Activate();
    }

    /// <param name="queue">Open on "My print queue" rather than "Printers".</param>
    private void ShowWindow(bool queue)
    {
        if (_window is not null)
        {
            if (queue) _window.ShowQueue();
            _window.Activate();
            return;
        }
        _window = new PrintersAndQueueWindow(this, queue);
        _window.Closed += (_, _) => _window = null;
        _window.Show();
    }

    /// <summary>", for $0.35" when the released jobs cost something.</summary>
    private string Spent(ReleaseResponse response) =>
        response.Results.Sum(r => r.Success ? r.Cost ?? 0 : 0) is > 0 and var spent ? $", for {Money.Format(spent, _account?.Currency)}" : "";

    public void Notify(string title, string text, bool urgent = false) => _ = Notifications.ShowAsync(title, text, urgent);

    /// <summary>
    /// "Link my badge at": for the next minute a card nobody owns, tapped on that printer's reader,
    /// becomes this person's. Says what to do, then how it went.
    /// </summary>
    private async Task LinkBadgeAsync(PrinterDto printer)
    {
        if (_linkingBadge) return;
        _linkingBadge = true;
        try
        {
            var status = await _api.StartBadgeEnrollmentAsync(printer.Id);
            Notify("Link your badge", $"Tap your badge on the reader at {printer.Name} within {status.SecondsLeft} seconds.");
            while (status.State == BadgeEnrollmentState.Waiting)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                status = await _api.GetBadgeEnrollmentAsync();
            }
            if (status.State == BadgeEnrollmentState.Linked)
                Notify("Badge linked", status.Message);
            else
                Notify("Badge not linked", status.Message.Length > 0 ? status.Message : "No card was linked.", urgent: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TapQueueApiException or TaskCanceledException)
        {
            Notify("Can't link a badge", ex is TapQueueApiException { Status: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed }
                ? "Your TapQueue server is too old for this. Ask an admin to link your badge."
                : ex.Message, urgent: true);
        }
        finally
        {
            _linkingBadge = false;
        }
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private void Exit()
    {
        _tray.IsVisible = false;
        _tray.Dispose();
        _pollTimer.Stop();
        _heartbeatTimer.Stop();
        _retryTimer.Stop();
        _api.Dispose();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}

internal static class NativeMenuItemExtensions
{
    public static NativeMenuItem WithClick(this NativeMenuItem item, Action onClick)
    {
        item.Click += (_, _) => onClick();
        return item;
    }
}
