using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using WindowsGSM.Agent.Api;
using WindowsGSM.Agent.Notifications;
using WindowsGSM.Agent.Realtime;

namespace WindowsGSM.Agent.Hosting;

/// <summary>
/// Updates WindowsGSM itself. Releases come from the GitHub repository in the agent's settings (assets named
/// WindowsGSM-&lt;version&gt;.zip, with a .sha256 beside them). An update downloads and verifies the zip, unpacks
/// its versions\&lt;version&gt;\ next to the running one, and asks the launcher to switch once this agent has
/// stopped — game servers keep running and are picked up again by the new agent. The previous version stays
/// on disk for an instant rollback. Only available when installed with setup (the launcher tells us where).
/// </summary>
public sealed class SelfUpdate : IDisposable
{
    public enum UpdateState { Idle, Checking, Downloading, Installing, Restarting, Error }

    private readonly AgentContext _ctx;
    private readonly NotificationCentre _notifications;
    private readonly HttpClient _http;
    private readonly Action<string> _log;
    private readonly Timer _timer;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private string? _announced;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _announcedFor = new(StringComparer.OrdinalIgnoreCase);

    public SelfUpdate(AgentContext ctx, NotificationCentre notifications, Action<string> log, HttpClient? http = null)
    {
        _ctx = ctx;
        _notifications = notifications;
        _log = log;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        if (!_http.DefaultRequestHeaders.UserAgent.Any()) { _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("WindowsGSM", "2")); }
        (InstallRoot, Launcher) = InstallFromEnvironment();
        _timer = new Timer(_ => _ = CheckAsync(quiet: true), null, TimeSpan.FromMinutes(3), TimeSpan.FromHours(6));
    }

    /// <summary>
    /// The install the launcher told us about (WGSM_INSTALL_ROOT / WGSM_LAUNCHER) — only if it really is one: a
    /// folder with install.json and versions\, and WindowsGSM.exe directly in it. Anything else is ignored, so this
    /// agent never starts some other program.
    /// </summary>
    public static (string? Root, string? Launcher) InstallFromEnvironment()
    {
        string? root = Environment.GetEnvironmentVariable("WGSM_INSTALL_ROOT"), launcher = Environment.GetEnvironmentVariable("WGSM_LAUNCHER");
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(launcher)) { return (null, null); }
        try
        {
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            launcher = Path.GetFullPath(launcher);
            bool ok = Directory.Exists(Path.Combine(root, "versions")) && File.Exists(Path.Combine(root, "install.json"))
                && string.Equals(launcher, Path.Combine(root, "WindowsGSM.exe"), StringComparison.OrdinalIgnoreCase) && File.Exists(launcher);
            return ok ? (root, launcher) : (null, null);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return (null, null); }
    }

    public string? InstallRoot { get; set; }
    public string? Launcher { get; set; }
    public bool Installed => InstallRoot != null && Launcher != null;
    public string Current { get; set; } = global::WindowsGSM.Hosting.WgsmEnvironment.Version.TrimStart('v');

    public UpdateState State { get; private set; } = UpdateState.Idle;
    public int? Percent { get; private set; }
    public string? Error { get; private set; }
    public AppRelease? Latest { get; private set; }
    public DateTimeOffset? CheckedAt { get; private set; }
    public bool Available => Latest != null && Compare(Latest.Version, Current) > 0;

    /// <summary>The version to go back to, if the launcher kept one.</summary>
    public string? Previous
    {
        get
        {
            if (!Installed) { return null; }
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(InstallRoot!, "install.json")));
                return doc.RootElement.TryGetProperty("previous", out var p) && p.ValueKind == JsonValueKind.String && Directory.Exists(Path.Combine(InstallRoot!, "versions", p.GetString()!)) ? p.GetString() : null;
            }
            catch { return null; }
        }
    }

    /// <summary>On a hub: its other machines that are connected now (id, name, the version they run).</summary>
    public Func<IEnumerable<(string Id, string Name, string? Version)>>? OtherMachines { get; set; }

    /// <summary>
    /// On a hub: a notification for each connected machine that can update to the newest release this hub knows of
    /// (once per machine and release) — so a PC that's behind shows up here, not only on its own panel.
    /// </summary>
    public void AnnounceOthers()
    {
        var latest = Latest;
        if (latest == null || OtherMachines == null) { return; }
        foreach (var (id, name, version) in OtherMachines())
        {
            if (WindowsGSM.Agent.Hub.Versions.UpdateFor(version, latest) is not { } to) { continue; }
            if (_announcedFor.TryGetValue(id, out var done) && done == to) { continue; }
            _announcedFor[id] = to;
            _notifications.Record("appUpdate", $"{name} can update to WindowsGSM {to}",
                $"It runs {WindowsGSM.Agent.Hub.Versions.Bare(version!)}. Update it from Machines → Update all (its game servers keep running).",
                id, null, null, Visibility.Admin);
        }
    }

    /// <summary>Swappable for tests: the feed's releases.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<AppRelease>>>? FeedOverride { get; set; }
    /// <summary>Swappable for tests: how the switch is started once files are in place.</summary>
    public Action<string, bool>? HandOverOverride { get; set; }

    // ───────────────────────────── Checking ─────────────────────────────

    /// <param name="prerelease">For this check only, instead of the setting (the hub's Update all uses its own).</param>
    public async Task CheckAsync(bool quiet = false, bool? prerelease = null)
    {
        if (!await _busy.WaitAsync(0)) { return; }
        try
        {
            State = UpdateState.Checking;
            Error = null;
            var releases = FeedOverride != null ? await FeedOverride(CancellationToken.None) : await FetchAsync();
            bool pre = prerelease ?? _ctx.Settings.UpdatePrerelease;
            Latest = releases.Where(r => pre || !r.Prerelease).OrderByDescending(r => r.Version, Comparer<string>.Create(Compare)).FirstOrDefault();
            CheckedAt = DateTimeOffset.UtcNow;
            State = UpdateState.Idle;
            AnnounceOthers();
            if (Available && _announced != Latest!.Version)
            {
                _announced = Latest.Version;
                _notifications.Record("appUpdate", $"WindowsGSM {Latest.Version} is available",
                    $"This machine runs {Current}. {(Installed ? "Update from Agent settings → Updates." : "Download it from the releases page.")}",
                    _ctx.MachineId, null, null, Visibility.Admin);
            }
        }
        catch (Exception ex)
        {
            State = quiet ? UpdateState.Idle : UpdateState.Error;
            Error = ex is HttpRequestException or TaskCanceledException ? $"Couldn't reach the update feed: {ex.Message}" : ex.Message;
            CheckedAt = DateTimeOffset.UtcNow;
        }
        finally { _busy.Release(); }
    }

    private Task<IReadOnlyList<AppRelease>> FetchAsync() => AppReleases.FetchAsync(_http, _ctx.Settings.UpdateRepo);

    // ───────────────────────────── Installing ─────────────────────────────

    /// <summary>
    /// Why the agent can't restart right now (a restore, backup, install or update would be cut off half-way), or null.
    /// </summary>
    public string? BusyWith()
    {
        var running = RunningJobs();
        return running.Count == 0 ? null
            : $"Wait for {(running.Count == 1 ? "this" : "these")} to finish first — restarting WindowsGSM now would cut {(running.Count == 1 ? "it" : "them")} off: {List(running)}.";
    }

    private List<string> RunningJobs() =>
        _ctx.Engine.Jobs.Snapshot().Where(j => j.Status == WindowsGSM.Engine.Operations.JobStatus.Running).Select(j => j.Title).ToList();

    private static string List(List<string> jobs) => $"{string.Join(", ", jobs.Take(5))}{(jobs.Count > 5 ? "…" : "")}";

    /// <summary>What an update that's ready waits for before it restarts the agent, or null.</summary>
    public string? WaitingFor { get; private set; }
    /// <summary>How long it waits for running jobs, and how often it looks (tests shorten them).</summary>
    public TimeSpan JobWait { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan JobWaitStep { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Downloads, verifies and unpacks the latest release, then hands over to the launcher. Returns an error or null.</summary>
    public async Task<string?> ApplyAsync(Func<Task> stopAgent)
    {
        if (!Installed) { return "This copy wasn't installed with setup, so it can't update itself."; }
        if (Latest == null || !Available) { return "There's no newer version to install."; }
        if (!await _busy.WaitAsync(0)) { return "An update is already in progress."; }
        if (BusyWith() is string busy) { _busy.Release(); return busy; }
        var release = Latest;
        try
        {
            Error = null;
            State = UpdateState.Downloading;
            Percent = 0;
            // Refuses anything that doesn't match its published checksum.
            string zip = await AppReleases.DownloadAsync(_http, release, Path.Combine(InstallRoot!, "downloads"), p => Percent = p);

            State = UpdateState.Installing;
            Percent = null;
            await Task.Run(() => Unpack(zip, release.Version));
            try { File.Delete(zip); } catch { /* next time */ }

            // NEXT: a job that started during the download (a scheduled game update or backup) was cut off by the restart,
            // which left its server stopped. It gets to finish first.
            var giveUp = DateTime.UtcNow + JobWait;
            while (RunningJobs() is { Count: > 0 } running)
            {
                if (DateTime.UtcNow > giveUp) { throw new InvalidOperationException($"WindowsGSM {release.Version} wasn't installed: other jobs kept running ({List(running)}), and the restart would have cut them off. Update again once they're done."); }
                WaitingFor = List(running);
                await Task.Delay(JobWaitStep);
            }
            WaitingFor = null;

            State = UpdateState.Restarting;
            _log($"Updating to {release.Version}: restarting the agent (game servers keep running).");
            HandOver(new[] { "--switch", release.Version }, stopAgent);
            return null;
        }
        catch (Exception ex)
        {
            State = UpdateState.Error;
            Error = ex.Message;
            _log($"Update failed: {ex.Message}");
            return ex.Message;
        }
        finally { WaitingFor = null; _busy.Release(); }
    }

    public string? Rollback(Func<Task> stopAgent)
    {
        if (!Installed) { return "This copy wasn't installed with setup."; }
        if (Previous == null) { return "There's no previous version to go back to."; }
        if (BusyWith() is string busy) { return busy; }
        State = UpdateState.Restarting;
        _log($"Going back to {Previous}: restarting the agent (game servers keep running).");
        HandOver(new[] { "--rollback" }, stopAgent);
        return null;
    }

    private void HandOver(string[] what, Func<Task> stopAgent)
    {
        if (HandOverOverride != null) { HandOverOverride(string.Join(" ", what.Select(a => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a)), true); return; }
        var psi = new ProcessStartInfo(Launcher!) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = InstallRoot! };
        foreach (string a in what) { psi.ArgumentList.Add(a); }
        foreach (string a in new[] { "--wait-pid", Environment.ProcessId.ToString(), "--start-agent" }) { psi.ArgumentList.Add(a); }
        Process.Start(psi);
        _ = Task.Run(async () => { await Task.Delay(1000); await stopAgent(); });
    }

    /// <summary>
    /// Puts versions\&lt;version&gt;\ from the zip next to the running version (staged, then renamed into place) and
    /// refreshes the launcher if the release carries a newer one.
    /// </summary>
    public void Unpack(string zipFile, string version) => AppReleases.Unpack(InstallRoot!, Launcher, zipFile, version);

    /// <summary>Semantic-ish order: "2.0.10" &gt; "2.0.9"; a release beats its pre-releases.</summary>
    public static int Compare(string a, string b) => AppReleases.Compare(a, b);

    public void Dispose() => _timer.Dispose();
}
