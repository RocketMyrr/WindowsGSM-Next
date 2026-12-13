#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WindowsGSM.Engine.Events;
using WindowsGSM.Engine.Operations;
using WindowsGSM.Engine.Servers;
using WindowsGSM.Engine.Watchdog;
using WindowsGSM.Functions;
using WindowsGSM.Hosting;

namespace WindowsGSM.Engine.Services
{
    /// <summary>Why a server is being started — pre-start steps use it (e.g. backup-on-start skips plain restarts).</summary>
    public enum StartReason { Manual, AutoStart, Restart, AutoRestart }

    /// <summary>Work that runs just before a server starts: backup/update/add-ons-on-start, etc.</summary>
    public interface IPreStartStep
    {
        string Name { get; }
        Task RunAsync(ServerInstance server, StartReason reason, JobContext job);
    }

    /// <summary>The answer to "please start/stop/… this server": either a job doing it, or why not.</summary>
    public sealed record OperationRequest(bool Accepted, string? Error, Job? Job)
    {
        public static OperationRequest Rejected(string error) => new OperationRequest(false, error, null);
        public static OperationRequest Running(Job job) => new OperationRequest(true, null, job);
    }

    /// <summary>
    /// Starting, stopping, restarting and killing game servers, plus crash handling and auto-restart.
    /// Ported from the legacy MainWindow (GameServer_Start/Stop/Kill/Restart, Server_BeginStart/Stop,
    /// OnGameServerExited) with the behaviour kept and the differences marked NEXT.
    ///
    /// Every operation runs as a job (visible progress, stage and outcome) behind the per-server
    /// <see cref="OperationGate"/>, so conflicting operations can't overlap.
    /// </summary>
    public sealed class LifecycleService
    {
        private readonly ServerRegistry _servers;
        private readonly OperationGate _gate;
        private readonly JobManager _jobs;
        private readonly PluginCatalog _plugins;
        private readonly ServerLog _log;
        private readonly EventBus _events;

        public LifecycleService(ServerRegistry servers, OperationGate gate, JobManager jobs, PluginCatalog plugins,
                                ServerLog log, EventBus events, CrashLoopOptions? crashLoop = null)
        {
            _servers = servers;
            _gate = gate;
            _jobs = jobs;
            _plugins = plugins;
            _log = log;
            _events = events;
            CrashLoop = crashLoop ?? new CrashLoopOptions();
            // NEXT: "Show the console window" takes effect straight away on a running server, not at its next start.
            _events.Subscribe<ServerConfigChanged>(c =>
            {
                if (!c.Keys.Any(k => string.Equals(k, ServerConfig.SettingName.ShowConsole, StringComparison.OrdinalIgnoreCase))) { return; }
                var s = _servers.Get(c.ServerId);
                if (s?.Process != null && s.State == ServerState.Running && s.ConsoleWindow != IntPtr.Zero)
                {
                    SetConsoleWindowVisible(s.Id, s.Config.ShowConsole);
                }
            });
        }

        public CrashLoopOptions CrashLoop { get; }

        /// <summary>Run in order before every start (backup/update/add-ons-on-start register here).</summary>
        public IList<IPreStartStep> PreStartSteps { get; } = new List<IPreStartStep>();

        /// <summary>Pause between stopping and starting again during a restart (legacy: 500 ms twice).</summary>
        public TimeSpan RestartPause { get; set; } = TimeSpan.FromMilliseconds(500);

        /// <summary>How long a killed game gets to actually go (and let go of its port and files) before carrying on.</summary>
        private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(30);

        // ─────────────────────────────── Requests ───────────────────────────────

        public OperationRequest Start(string id, StartReason reason = StartReason.Manual)
        {
            var s = _servers.Get(id);
            if (s == null) { return OperationRequest.Rejected($"Server {id} doesn't exist."); }
            if (s.State != ServerState.Stopped) { return OperationRequest.Rejected($"{s.Name} is {Describe(s.State)}."); }
            if (!_gate.TryBegin(id, OperationKind.Start, "Start", out var lease, out var blockedBy))
            {
                return OperationRequest.Rejected($"{s.Name} is busy: {blockedBy}.");
            }

            return OperationRequest.Running(_jobs.Start("start", id, $"Start {s.Name}", async ctx =>
            {
                using (lease) { return await StartCoreAsync(s, reason, ctx).ConfigureAwait(false); }
            }));
        }

        public OperationRequest Stop(string id)
        {
            var s = _servers.Get(id);
            if (s == null) { return OperationRequest.Rejected($"Server {id} doesn't exist."); }
            if (s.State != ServerState.Running) { return OperationRequest.Rejected($"{s.Name} isn't running."); }
            if (!_gate.TryBegin(id, OperationKind.Stop, "Stop", out var lease, out var blockedBy))
            {
                return OperationRequest.Rejected($"{s.Name} is busy: {blockedBy}.");
            }

            return OperationRequest.Running(_jobs.Start("stop", id, $"Stop {s.Name}", async ctx =>
            {
                using (lease) { return await StopCoreAsync(s, ctx).ConfigureAwait(false); }
            }));
        }

        public OperationRequest Restart(string id)
        {
            var s = _servers.Get(id);
            if (s == null) { return OperationRequest.Rejected($"Server {id} doesn't exist."); }
            if (s.State != ServerState.Running) { return OperationRequest.Rejected($"{s.Name} isn't running."); }
            if (!_gate.TryBegin(id, OperationKind.Restart, "Restart", out var lease, out var blockedBy))
            {
                return OperationRequest.Rejected($"{s.Name} is busy: {blockedBy}.");
            }

            return OperationRequest.Running(_jobs.Start("restart", id, $"Restart {s.Name}", async ctx =>
            {
                using (lease) { return await RestartCoreAsync(s, ctx).ConfigureAwait(false); }
            }));
        }

        /// <summary>
        /// Force-terminates the server: it interrupts a start, stop or restart, and it's the way out of a server stuck in
        /// one. NEXT: not while its files are being changed (an update, a backup, a restore…) with no game running —
        /// there's nothing to end, and letting the next start in half-way through would ruin the files.
        /// </summary>
        public OperationRequest Kill(string id)
        {
            var s = _servers.Get(id);
            if (s == null) { return OperationRequest.Rejected($"Server {id} doesn't exist."); }
            if (s.Process == null && s.StoppingProcess == null && s.State is not (ServerState.Starting or ServerState.Stopping or ServerState.Restarting))
            {
                return OperationRequest.Rejected(s.State == ServerState.Stopped ? $"{s.Name} isn't running."
                    : $"{s.Name} is {Describe(s.State)}: there's no game running to force stop. Cancel that under Activity instead.");
            }
            _gate.TryBegin(id, OperationKind.Kill, "Kill", out var lease, out _); // Kill always gets the gate

            return OperationRequest.Running(_jobs.Start("kill", id, $"Kill {s.Name}", ctx =>
            {
                using (lease) { return Task.FromResult(KillCore(s)); }
            }));
        }

        /// <summary>
        /// Adopts game servers that are still running from before this process started (the agent restarted,
        /// or took over from a previous instance), using the PID cache every start writes.
        /// </summary>
        public void ReattachRunningServers()
        {
            List<(int Pid, string Path)>? running = null; // every process's program file, looked up once if needed
            foreach (var s in _servers.All)
            {
                if (s.Process != null) { continue; }
                int pid = ServerCache.GetPID(s.Id);
                Process? p = pid > 0 ? Cached(s, pid) : null;
                if (p == null && pid > 0) { Interrupted.Add(s.Id); }
                // NEXT: no record of it (started by hand from its folder, or the record's gone): a game running from
                // the server's own folder is taken over too — Java (Minecraft) runs from elsewhere, so not that one.
                if (p == null)
                {
                    running ??= ProgramFiles();
                    p = FromServerFolder(s, running);
                    if (p == null) { continue; }
                    Interrupted.Remove(s.Id);
                    try { ServerCache.SavePID(s.Id, p.Id); ServerCache.SaveProcessName(s.Id, p.ProcessName); } catch { /* best effort */ }
                    _log.Write(s.Id, $"Found the game running from this server's folder (PID {p.Id}), started outside WindowsGSM — taking it over.");
                }
                pid = p.Id;
                // NEXT: one running as administrator while WindowsGSM isn't (the old WindowsGSM always did) can only be
                // looked at: adopted, every check on it would read as a crash, and Stop couldn't end it.
                if (!global::WindowsGSM.Hosting.DataRootLock.CanControl(pid))
                {
                    AdminOwned[s.Id] = pid;
                    _log.Write(s.Id, $"[NOTICE] {s.Name} is running (PID {pid}) as administrator — started by the old WindowsGSM, or from an administrator window — " +
                        "and WindowsGSM isn't, so Windows won't let it control it. Stop it there (or close its window), then start it from here; or run WindowsGSM as administrator.");
                    continue;
                }

                // NEXT: legacy re-adopted the process but never enabled Exited events on it (they're off for
                // processes obtained by PID), so after a WindowsGSM restart crash detection and auto-restart
                // silently stopped working for every server that was already running.
                if (!Watch(s, p)) { continue; }
                // Its console window: asked of the console itself when we can (a cached handle can be stale, and
                // after a reboot could even name some other window).
                IntPtr window = ConsoleHost.Active ? ConsoleHost.WindowOf(pid) : ServerCache.GetWindowsIntPtr(s.Id);
                s.ConsoleWindow = ConsoleHost.IsConsoleWindow(window) ? window : IntPtr.Zero;
                s.ConsoleWindowVisible = ConsoleWindows.IsVisible(s.ConsoleWindow);
                ConsoleWindows.Adopt(p, s.ConsoleWindow);
                ConsoleWindows.Register(s.ConsoleWindow, p);
                if (s.ConsoleWindow != IntPtr.Zero) { ConsoleWindows.AdoptStartInfo(p); } // a window: it wasn't captured
                try { s.StartedAt = p.StartTime; } catch { s.StartedAt = DateTimeOffset.Now; }
                s.Reattached = true;
                s.SetState(ServerState.Running);
                _log.Write(s.Id, $"Server: Reattached (PID {pid})");
                // Its console output went to the previous agent; when the game also writes it to a log file, follow that.
                if (ConsoleLogTail.LogFileFor(s) is string logFile) { ConsoleLogTail.Follow(s, p, logFile); }
            }
        }

        // ─────────────────────────────── Operations ───────────────────────────────

        internal async Task<string?> StartCoreAsync(ServerInstance s, StartReason reason, JobContext job)
        {
            // An explicit start gets a clean slate (crash-loop and memory-guard history).
            if (reason == StartReason.Manual || reason == StartReason.AutoStart) { s.ResetWatchdogState(); }
            s.ReloadConfig();

            string? invalid = ValidateAddress(s.Config);
            if (invalid != null)
            {
                _log.Write(s.Id, "Server: Fail to start");
                _log.Write(s.Id, "[ERROR]" + invalid);
                return invalid.Trim();
            }

            int kills = s.Kills;
            await RunPreStartStepsAsync(s, reason, job).ConfigureAwait(false);
            GiveUpIfKilled(s, kills, job);

            s.SetState(ServerState.Starting);
            _log.Write(s.Id, "Action: Start" + Notes(reason));
            job.Report(stage: "Starting server");

            string? error = await BeginStartAsync(s, job).ConfigureAwait(false);
            GiveUpIfKilled(s, kills, job);
            if (error != null)
            {
                s.SetState(ServerState.Stopped);
                _log.Write(s.Id, "Server: Fail to start");
                _log.Write(s.Id, "[ERROR] " + error);
                return error;
            }

            s.SetState(ServerState.Running);
            _log.Write(s.Id, "Server: Started" + Notes(reason));
            if (reason == StartReason.AutoStart)
            {
                _events.Publish(new ServerAlert(s.Id, AlertKind.AutoStarted, $"{s.Name} started", "Auto start brought the server up."));
            }
            // NEXT: someone started (or restarted) it by hand — automatic starts and restarts have alerts of their own.
            else if (reason is StartReason.Manual or StartReason.Restart)
            {
                _events.Publish(new ServerAlert(s.Id, AlertKind.Started, $"{s.Name} started", "The server was started."));
            }
            return null;
        }

        internal async Task<string?> StopCoreAsync(ServerInstance s, JobContext job)
        {
            var p = s.Process;
            if (p == null) { s.SetState(ServerState.Stopped); return null; }

            s.SetState(ServerState.Stopping);
            _log.Write(s.Id, "Action: Stop");
            job.Report(stage: "Stopping server");

            int kills = s.Kills;
            bool graceful = await BeginStopAsync(s, p).ConfigureAwait(false);
            GiveUpIfKilled(s, kills, job);
            _log.Write(s.Id, "Server: Stopped");
            if (!graceful) { _log.Write(s.Id, "[NOTICE] Server fail to stop gracefully"); }
            await RunAfterStopScriptAsync(s, job).ConfigureAwait(false);
            s.SetState(ServerState.Stopped);
            return null;
        }

        private async Task<string?> RestartCoreAsync(ServerInstance s, JobContext job)
        {
            var p = s.Process;
            if (p == null) { s.SetState(ServerState.Stopped); return $"{s.Name} isn't running."; }

            s.SetState(ServerState.Restarting);
            _log.Write(s.Id, "Action: Restart");
            job.Report(stage: "Stopping server");
            int kills = s.Kills;
            await BeginStopAsync(s, p).ConfigureAwait(false);
            GiveUpIfKilled(s, kills, job);
            await RunAfterStopScriptAsync(s, job).ConfigureAwait(false);
            await Task.Delay(RestartPause).ConfigureAwait(false);

            s.ReloadConfig();
            await RunPreStartStepsAsync(s, StartReason.Restart, job).ConfigureAwait(false);
            await Task.Delay(RestartPause).ConfigureAwait(false);
            GiveUpIfKilled(s, kills, job);

            job.Report(stage: "Starting server");
            string? error = await BeginStartAsync(s, job).ConfigureAwait(false);
            GiveUpIfKilled(s, kills, job);
            if (error != null)
            {
                s.SetState(ServerState.Stopped);
                _log.Write(s.Id, "Server: Fail to start");
                _log.Write(s.Id, "[ERROR] " + error);
                return error;
            }

            s.SetState(ServerState.Running);
            _log.Write(s.Id, "Server: Restarted");
            return null;
        }

        /// <summary>
        /// Shows or hides a running server's own console window on this machine's screen (servers whose output
        /// isn't captured into the panel). Returns a problem, or null.
        /// </summary>
        public string? SetConsoleWindowVisible(string id, bool visible)
        {
            var s = _servers.Get(id);
            if (s == null) { return "No such server."; }
            if (s.Process == null || s.State != ServerState.Running) { return $"{s.Name} isn't running."; }
            if (!ConsoleWindows.Exists(s.ConsoleWindow))
            {
                bool captured;
                try { captured = s.Process.StartInfo.RedirectStandardOutput; } catch { captured = s.Config.EmbedConsole; } // re-adopted: not ours to ask
                return captured
                    ? "This server's console is captured into the panel, so it has no window. Turn off \"Capture the console here\" and restart the server to get one."
                    : "This server has no console window it can show. Restart the server to give it one.";
            }
            ConsoleWindows.SetVisible(s.ConsoleWindow, visible);
            s.ConsoleWindowVisible = visible;
            _log.Write(id, visible ? "Console window shown" : "Console window hidden");
            return null;
        }

        private string? KillCore(ServerInstance s)
        {
            Interlocked.Increment(ref s.Kills); // a start, stop or restart under way gives up (it would bring the server back)
            var p = s.Process ?? s.StoppingProcess;
            _log.Write(s.Id, "Actions: Kill");
            if (p != null)
            {
                s.ClearProcessIf(p); // so the exit isn't treated as a crash
                // NEXT: kill the whole process tree. Legacy killed only the top process, so a server launched
                // through a batch file or wrapper left the actual game running.
                try { if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit((int)KillWait.TotalMilliseconds); } } catch (Exception ex) { _log.Write(s.Id, $"[NOTICE] Kill: {ex.Message}"); }
            }
            ClearPidCache(s.Id);
            s.StartedAt = null;
            s.SetState(ServerState.Stopped);
            _log.Write(s.Id, "Server: Killed");
            return null;
        }

        /// <summary>Ends an operation that a force stop interrupted; the force stop has set the server's state itself.</summary>
        private static void GiveUpIfKilled(ServerInstance s, int kills, JobContext job)
        {
            if (s.Kills != kills) { job.Abandon("The server was force stopped."); }
        }

        // ─────────────────────────────── Start / stop mechanics ───────────────────────────────

        /// <summary>Per-server switch (absent = on): use this PC's current address when the saved IP isn't one of its addresses.</summary>
        public const string AutoServerIpKey = "autoserverip";

        /// <summary>
        /// NEXT: the server's IP isn't an address of this PC any more — at home the router gave the PC a new one, or a
        /// VPN's address was picked up — so the game couldn't open its socket and would quit. With the server's
        /// "update the IP" switch on (the default), it moves to this PC's current address, saved and said so in its
        /// log and as an "IP changes" alert. An address the PC has, or "every address" (0.0.0.0), is never changed.
        /// </summary>
        private void FixServerIp(ServerInstance s)
        {
            string? ip = s.Config.ServerIP?.Trim();
            if (LocalAddresses.IsUsable(ip)) { return; }
            if (s.Config.GetCustomSetting(AutoServerIpKey, "1") == "0")
            {
                _log.Write(s.Id, $"[NOTICE] The server IP {ip} isn't an address of this PC, so the game may not be able to start. Set Server IP in Settings, or turn on \"Update the IP when this PC's address changes\".");
                return;
            }
            string? now = LocalAddresses.Best(ip);
            if (now == null || now == ip) { return; }
            ServerConfig.SetSetting(s.Id, ServerConfig.SettingName.ServerIP, now);
            s.Config.ServerIP = now;
            string text = $"Server IP changed from {ip} to {now}: {ip} isn't an address of this PC any more.";
            _log.Write(s.Id, "[NOTICE] " + text);
            _events.Publish(new Events.ServerConfigChanged(s.Id, new[] { ServerConfig.SettingName.ServerIP }));
            _events.Publish(new Events.ServerAlert(s.Id, Events.AlertKind.ServerIpChanged, $"{s.Name}: IP updated to {now}", text));
        }

        /// <summary>Launches the game process. Returns an error message, or null once it's up.</summary>
        private async Task<string?> BeginStartAsync(ServerInstance s, JobContext job)
        {
            int kills = s.Kills;
            // NEXT: game files on a drive that isn't connected: say so, rather than let the game fail oddly.
            if (ServerLocation.Problem(s.Id) is string missing) { return missing; }
            FixServerIp(s);
            // The plugin gets the settings without the before-start script: the engine runs it (below), for every
            // game. Legacy left it to the plugin, and only Rust's ran it — it would run twice.
            var startConfig = new ServerConfig(s.Id) { BatchFile = string.Empty };
            dynamic? game = _plugins.Create(s.Game, startConfig);
            if (game == null) { return $"Unknown game \"{s.Game}\" — is its plugin installed and loading?"; }

            // Anything left over from a previous run of this server (a crashed wrapper, an orphaned child).
            await EndLeftoverProcessesAsync(s.Id).ConfigureAwait(false);
            if (FromServerFolder(s, ProgramFiles()) is Process still)
            {
                int pid = still.Id;
                still.Dispose();
                return $"The game is already running from this server's folder (PID {pid}), as administrator — started by the old WindowsGSM, or from an " +
                    "administrator window — so WindowsGSM can't end it. Stop it there (or close its window) and start again; or run WindowsGSM as administrator.";
            }
            AdminOwned.TryRemove(s.Id, out _);
            await Task.Delay(500).ConfigureAwait(false);

            // NEXT: a taken port stops the start with a clear reason, instead of the game failing vaguely.
            var ports = PortCheck.Check(s, _servers);
            foreach (string warning in ports.Warnings) { _log.Write(s.Id, "[NOTICE] " + warning); }
            if (ports.Error != null) { return ports.Error; }

            // NEXT: the game's own config binding an address this PC doesn't have (WindowsGSM doesn't change that file).
            if (ReadinessService.BoundInGameConfig(s.Id) is string bound && !LocalAddresses.IsUsable(bound))
            {
                _log.Write(s.Id, $"[NOTICE] server.properties has server-ip={bound}, which isn't an address of this PC — the game won't be able to open its port. Change it under Configs to {LocalAddresses.Best(bound) ?? "this PC's address"}, or leave it empty.");
            }

            // NEXT: a Visual C++ or DirectX runtime the program needs and Windows lacks. Started anyway, Windows shows
            // "The code execution cannot proceed…" on the server PC's screen and the program waits there, so the
            // start would hang. (.NET isn't checked here: a .NET game gets its runtime itself, or exits with a code
            // the crash report explains.)
            try
            {
                string startPath = Dyn.Get((object)game, "StartPath")?.ToString() ?? string.Empty;
                if (startPath.Length > 0)
                {
                    var lacking = Runtimes.For(ServerPath.GetServersServerFiles(s.Id, startPath))
                        .Where(n => !n.Installed && !n.Key.StartsWith("dotnet-", StringComparison.Ordinal)).ToList();
                    if (lacking.Count > 0) { return $"{string.Join(" ", lacking.Select(n => n.Detail))} Install it from the server's Overview → Health check, then start again."; }
                }
            }
            catch (Exception ex) { _log.Write(s.Id, $"[NOTICE] Couldn't check the runtimes the server needs: {ex.Message}"); }

            // NEXT: Windows Firewall. Legacy added a rule on every start, which only works as administrator (it
            // always ran elevated) and failed silently otherwise. Now: added when the agent is elevated; if not,
            // the log and the server's overview say so, with a button that asks Windows once (GameFirewall).
            try
            {
                var firewall = GameFirewall.Status(s, _plugins);
                if (firewall.Program != null && firewall.State is "missing" or "blocked")
                {
                    if (GameFirewall.TryAdd(s, firewall.Program) == null && firewall.State == "missing") { _log.Write(s.Id, $"Firewall: allowed {Path.GetFileName(firewall.Program)}"); }
                    else { _log.Write(s.Id, "[NOTICE] " + firewall.Message.Replace("Allow it through the firewall", "Use \"Allow through firewall\" on the server's overview")); }
                }
            }
            catch (Exception ex) { _log.Write(s.Id, $"[NOTICE] Couldn't check Windows Firewall: {ex.Message}"); }

            // NEXT: the server's before-start script (rotate logs, clean up…), for every game.
            string beforeStart = ServerScripts.BeforeStart(s.Config);
            if (beforeStart.Length > 0)
            {
                job.Report(stage: "Running the before-start script");
                bool ran = await ServerScripts.RunAsync(s, beforeStart, "before start", _log).ConfigureAwait(false);
                if (!ran && ServerScripts.BlocksStart(s.Config))
                {
                    return "The before-start script didn't finish successfully, so the server wasn't started (its log says why; Settings → Scripts).";
                }
                job.Report(stage: "Starting server");
            }

            // NEXT: like legacy, only games whose plugin allows it are captured. Asking one that can't (Rust) to
            // capture left it with neither its output in the panel nor a window of its own.
            bool capture = s.Config.EmbedConsole && GameCatalog.CanCapture((object)game);
            Dyn.TrySet((object)game, "AllowsEmbedConsole", capture);

            // NEXT: fresh console per run. Legacy cleared it on stop, which threw away the last output —
            // exactly what you need to see after a server stops unexpectedly. Clients resync via the
            // console generation, so they know a new run began.
            s.Console.Clear();
            // Last run's window is gone; the new one (if any) is set once it's found, below.
            s.ConsoleWindow = IntPtr.Zero;
            s.ConsoleWindowVisible = false;

            GiveUpIfKilled(s, kills, job); // the checks and the before-start script can take a while

            // NEXT: a game whose console isn't captured gets a console window of its own (ConsoleHost) — before, it
            // shared the agent's invisible one, so "Show the console window" had nothing to show.
            Process? p;
            IntPtr ownWindow = IntPtr.Zero;
            try
            {
                if (capture) { p = await game.Start(); }
                else { (p, ownWindow) = await ConsoleHost.StartInOwnConsoleAsync<Process?>(async () => (Process?)await game.Start()).ConfigureAwait(false); }
            }
            // Several games (and plugins) start their program without checking it's there first.
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
            {
                return "The game's program wasn't found — its files are missing or incomplete. Update it with Validate files on (Updates), or reinstall it.";
            }
            catch (Exception ex) { return "The game plugin failed to start the server: " + ex.Message; }
            if (p == null)
            {
                string err = Dyn.Get((object)game, "Error") as string ?? string.Empty;
                return string.IsNullOrWhiteSpace(err) ? "The game plugin didn't start a process." : err;
            }

            if (!Watch(s, p))
            {
                s.ClearProcessIf(p);
                return $"The server exited immediately (exit code {SafeExitCode(p)}).";
            }
            if (s.Kills != kills) // force stopped just as it was being started
            {
                s.ClearProcessIf(p);
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                GiveUpIfKilled(s, kills, job);
            }
            s.Reattached = false; // a fresh run: its console is ours again

            // NEXT: a game that gives the panel no console at all (Rust with -noconsole…) but writes a log file: after a
            // quiet start, the Console tab shows that file instead of staying empty.
            _ = Task.Run(async () =>
            {
                await Task.Delay(QuietConsoleWait).ConfigureAwait(false);
                // Not captured (Rust opens its own, often empty, -noconsole window): its output only reaches the log file.
                if (s.Process != p || SafeHasExited(p) || (capture && s.Console.Count > 0)) { return; }
                if (ConsoleLogTail.LogFileFor(s) is string logFile)
                {
                    ConsoleLogTail.Follow(s, p, logFile, recentLines: 0,
                        note: $"[WindowsGSM] The game sends no console output here, so this shows its log file ({Path.GetFileName(logFile)}). Commands still work over RCON if it's set up.");
                }
            });

            // Settle the console window in the background, like legacy.
            bool showConsole = s.Config.ShowConsole;
            _ = Task.Run(async () =>
            {
                IntPtr hWnd = ConsoleHost.Confirm(ownWindow, p);
                if (hWnd != IntPtr.Zero) { ConsoleWindows.Prime(hWnd, showConsole); }
                else if (ownWindow != IntPtr.Zero && ConsoleHost.TakeOverHome(p.Id, out _) is var moved && moved != IntPtr.Zero)
                {
                    hWnd = moved; // it already left its own console for the agent's (see below)
                    ConsoleWindows.Prime(hWnd, showConsole);
                }
                else { hWnd = ConsoleWindows.Settle(p, showConsole); }
                UseWindow(hWnd, showConsole);

                // NEXT: some games leave the console they were started in and join their parent's — the agent's
                // hidden one. Rust does, a few seconds in (Facepunch's console: FreeConsole, then AttachConsole to
                // the parent): its real console never showed, and the window WindowsGSM had was left empty. When that
                // happens the agent hands its console to the game and moves to a new one; the game's window then
                // shows, hides and takes commands like any other.
                // Checked often at first (that's when games do it), so another server doing the same moments later
                // finds a fresh console rather than sharing this one.
                if (ownWindow == IntPtr.Zero) { return; }
                var started = DateTime.UtcNow;
                while (DateTime.UtcNow - started < TimeSpan.FromMinutes(2) && s.Process == p && !SafeHasExited(p))
                {
                    await Task.Delay(DateTime.UtcNow - started < TimeSpan.FromSeconds(30) ? 50 : 1000).ConfigureAwait(false);
                    IntPtr taken = ConsoleHost.TakeOverHome(p.Id, out int others);
                    if (taken == IntPtr.Zero) { continue; }
                    ConsoleWindows.Prime(taken, s.Config.ShowConsole);
                    UseWindow(taken, s.Config.ShowConsole);
                    _log.Write(s.Id, "Console window: the game moved to the agent's console; it's the game's own now");
                    if (others > 0) { _log.Write(s.Id, $"[NOTICE] {others} other program(s) share this server's console (another server that did the same at the same moment?). Restart one of them to separate them."); }
                    return;
                }
            });

            void UseWindow(IntPtr hWnd, bool shown)
            {
                if (hWnd != IntPtr.Zero && s.Process == p)
                {
                    ConsoleWindows.Adopt(p, hWnd);
                    ConsoleWindows.Register(hWnd, p);
                    ConsoleWindows.SetTitle(hWnd, s.Name);
                    s.ConsoleWindow = hWnd;
                    // The setting may have changed while the window was being set up: the latest one wins.
                    s.ConsoleWindowVisible = s.Config.ShowConsole;
                    if (s.ConsoleWindowVisible != shown) { ConsoleWindows.SetVisible(hWnd, s.ConsoleWindowVisible); }
                }
                try { ServerCache.SaveWindowsIntPtr(s.Id, hWnd); } catch { /* cache is best effort */ }
            }

            if (p.HasExited)
            {
                s.ClearProcessIf(p);
                return $"The server exited immediately (exit code {SafeExitCode(p)}).";
            }

            try { Functions.CPU.Priority.SetProcessWithPriority(p, Functions.CPU.Priority.GetPriorityInteger(s.Config.CPUPriority)); }
            catch (Exception ex) { _log.Write(s.Id, $"[NOTICE] Fail to set priority. ({ex.Message})"); }
            try { p.ProcessorAffinity = Functions.CPU.Affinity.GetAffinityIntPtr(s.Config.CPUAffinity); }
            catch (Exception ex) { _log.Write(s.Id, $"[NOTICE] Fail to set affinity. ({ex.Message})"); }

            try
            {
                ServerCache.SavePID(s.Id, p.Id);
                ServerCache.SaveProcessName(s.Id, p.ProcessName);
            }
            catch (Exception ex) { _log.Write(s.Id, $"[NOTICE] Couldn't save the process cache: {ex.Message}"); }

            s.StartedAt = DateTimeOffset.Now;
            string notice = Dyn.Get((object)game, "Notice") as string ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(notice)) { _log.Write(s.Id, "[Notice] " + notice); }
            return null;
        }

        /// <summary>The server's after-stop script, if it has one (after a stop or a restart's stop — not Force stop).</summary>
        private async Task RunAfterStopScriptAsync(ServerInstance s, JobContext job)
        {
            string afterStop = ServerScripts.AfterStop(s.Config);
            if (afterStop.Length == 0) { return; }
            job.Report(stage: "Running the after-stop script");
            await ServerScripts.RunAsync(s, afterStop, "after stop", _log).ConfigureAwait(false);
        }

        /// <summary>Runs before a normal stop (not Kill), while the game still listens: the engine saves the world here.</summary>
        public Func<ServerInstance, Task>? BeforeStop { get; set; }

        /// <summary>
        /// Asks the game to stop (save first → plugin Stop → Ctrl+C → kill). Returns false if it had to be killed.
        /// NEXT: waits the server's stop timeout (default 30 s) for a clean exit — legacy gave 10 s, which can cut
        /// a big world's shutdown save short.
        /// </summary>
        private async Task<bool> BeginStopAsync(ServerInstance s, Process p)
        {
            try { return await StopGameAsync(s, p).ConfigureAwait(false); }
            finally { if (ReferenceEquals(s.StoppingProcess, p)) { s.StoppingProcess = null; } }
        }

        private async Task<bool> StopGameAsync(ServerInstance s, Process p)
        {
            int kills = s.Kills;
            if (BeforeStop != null && !p.HasExited)
            {
                try { await BeforeStop(s).WaitAsync(TimeSpan.FromMinutes(5)).ConfigureAwait(false); } catch { /* never block a stop */ }
            }
            s.StoppingProcess = p; // first: a force stop must always find the game in one or the other
            s.ClearProcessIf(p); // this exit is expected, not a crash

            // Plugins type their stop command into p.MainWindowHandle; make sure it's the game's window.
            if (ConsoleWindows.Exists(s.ConsoleWindow)) { ConsoleWindows.Adopt(p, s.ConsoleWindow); }

            dynamic? game = _plugins.Create(s.Game, s.Config);
            int timeout = WorldSave.StopTimeout(s);
            bool sentCtrlC = false;

            // NEXT: "Send Ctrl+C before the game's own stop" — for games whose plugin just ends the process (no save):
            // most servers shut down properly on Ctrl+C. If it worked, the plugin's stop isn't needed.
            if (StopWithCtrlCFirst(s.Config, StopsByKilling(s)))
            {
                sentCtrlC = true;
                bool sent = false;
                try { sent = ProcessManagement.SendCtrlC(p.Id); } catch { /* no console to reach */ }
                if (sent)
                {
                    _log.Write(s.Id, "Stopping with Ctrl+C first");
                    for (int i = 0; i < timeout && !p.HasExited; i++) { await Task.Delay(1000).ConfigureAwait(false); }
                }
                else { _log.Write(s.Id, "[NOTICE] Couldn't send Ctrl+C (no console to reach); using the game's own stop"); }
            }

            if (!p.HasExited)
            {
                ServerConsole.Stopping.Value = p; // keys a plugin "presses" with no window reach this server's console
                try
                {
                    if (game == null) { throw new InvalidOperationException("no plugin"); }
                    await game.Stop(p);
                }
                catch
                {
                    // No usable Stop() — try a console Ctrl+C, then kill.
                    // NEXT: and wait for it like a plugin stop; checking straight away killed the game mid-shutdown.
                    sentCtrlC = true;
                    try { ProcessManagement.StopProcess(p); } catch { /* fall through to kill */ }
                }
                finally { ServerConsole.Stopping.Value = null; }
                for (int i = 0; i < timeout && !p.HasExited; i++) { await Task.Delay(1000).ConfigureAwait(false); }
            }

            // NEXT: the plugin's own way didn't work (e.g. it types "quit" into a window the game doesn't have): most
            // console games also shut down cleanly on Ctrl+C — one more chance to save before the kill.
            if (!sentCtrlC && !p.HasExited)
            {
                bool sent = false;
                try { sent = ProcessManagement.SendCtrlC(p.Id); } catch { /* no console to reach */ }
                if (sent)
                {
                    _log.Write(s.Id, "[NOTICE] The game didn't stop in time; sent it Ctrl+C");
                    for (int i = 0; i < 10 && !p.HasExited; i++) { await Task.Delay(1000).ConfigureAwait(false); }
                }
            }

            if (s.Kills != kills) { return true; } // force stopped meanwhile: that has cleaned up (and it may be starting again)
            ClearPidCache(s.Id);
            s.StartedAt = null;

            if (!p.HasExited)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                // A kill takes a moment (seconds for a big game): until it's gone it still holds its port and files, and
                // the start right after (a restart, an update) was refused as "its own game, still running".
                using var waitFor = new CancellationTokenSource(KillWait);
                try { await p.WaitForExitAsync(waitFor.Token).ConfigureAwait(false); } catch { /* still going: the start says so */ }
                return false;
            }
            return true;
        }

        /// <summary>Hooks exit detection and makes <paramref name="p"/> the server's process. False if it already exited.</summary>
        private bool Watch(ServerInstance s, Process p)
        {
            try { p.EnableRaisingEvents = true; } catch { /* access denied on a foreign process — poll fallback below */ }
            p.Exited += (_, __) => OnProcessExited(s, p);
            s.SetProcess(p);

            // The process can exit before the handler is attached; then Exited never fires.
            if (p.HasExited) { s.ClearProcessIf(p); return false; }
            return true;
        }

        private async Task RunPreStartStepsAsync(ServerInstance s, StartReason reason, JobContext job)
        {
            foreach (var step in PreStartSteps)
            {
                job.Report(stage: step.Name);
                try { await step.RunAsync(s, reason, job).ConfigureAwait(false); }
                // NEXT: cancelling a start during its backup or update started the server anyway.
                catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested) { s.SetState(ServerState.Stopped); throw; }
                catch (Exception ex) { _log.Write(s.Id, $"[ERROR] {step.Name} failed: {ex.Message}"); }
            }
        }

        // ─────────────────────────────── Crashes & auto-restart ───────────────────────────────

        private void OnProcessExited(ServerInstance s, Process p)
        {
            // Only the server's current process matters: stop/kill/restart clear it first, so their exits
            // (and exits of processes from previous runs) are ignored here.
            if (!ReferenceEquals(s.Process, p) || s.State != ServerState.Running) { return; }
            _ = Task.Run(() => HandleCrashAsync(s, p));
        }

        private async Task HandleCrashAsync(ServerInstance s, Process p)
        {
            if (!s.ClearProcessIf(p)) { return; } // someone else already dealt with it

            var (report, exitCode) = CrashReport.Write(s, p, out string? hint);
            ClearPidCache(s.Id);
            s.StartedAt = null;
            s.ReloadConfig();
            bool autoRestart = s.Config.AutoRestart;

            s.SetState(autoRestart ? ServerState.Restarting : ServerState.Stopped);
            _log.Write(s.Id, string.IsNullOrWhiteSpace(exitCode) ? "Server: Crashed" : $"Server: Crashed (Exit Code: {exitCode})");
            _log.Write(s.Id, $"[ERROR] Crash details: {report}");
            if (hint != null) { _log.Write(s.Id, "[ERROR] " + hint); }
            _events.Publish(new ServerAlert(s.Id, AlertKind.Crashed,
                autoRestart ? $"{s.Name} crashed — auto-restarting" : $"{s.Name} crashed",
                autoRestart ? "The watchdog is bringing the server back up." : "The server stopped unexpectedly."));

            if (!autoRestart) { return; }

            // NEXT: auto-restart goes through the gate like every other operation (legacy didn't, so it
            // could collide with a user action), and runs as a job so the backoff wait is visible.
            // NEXT: something else under way for it (a live backup…): wait for that, then restart — it was skipped for good.
            IDisposable? lease;
            string? blockedBy;
            var waitUntil = DateTime.UtcNow + CrashRestartWait;
            bool said = false;
            while (!_gate.TryBegin(s.Id, OperationKind.Restart, "Auto-restart", out lease, out blockedBy))
            {
                if (s.State != ServerState.Restarting) { return; } // someone started or stopped it meanwhile
                if (DateTime.UtcNow > waitUntil)
                {
                    s.SetState(ServerState.Stopped);
                    _log.Write(s.Id, $"[NOTICE] Auto-restart skipped: {blockedBy} was still running after {CrashRestartWait.TotalMinutes:0} minutes.");
                    return;
                }
                if (!said) { _log.Write(s.Id, $"Auto-restart waits for {blockedBy} to finish."); said = true; }
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }

            var job = _jobs.Start("auto-restart", s.Id, $"Auto-restart {s.Name}", async ctx =>
            {
                using (lease) { return await AutoRestartAsync(s, ctx).ConfigureAwait(false); }
            });
            await job.Completion.ConfigureAwait(false);
        }

        private async Task<string?> AutoRestartAsync(ServerInstance s, JobContext job)
        {
            var decision = CrashLoopPolicy.OnCrash(s.RecentCrashes, DateTimeOffset.Now, CrashLoop);
            int minutes = (int)CrashLoop.Window.TotalMinutes;

            if (decision.Response == CrashResponse.Suspend)
            {
                s.CrashLoopSuspended = true;
                s.SetState(ServerState.Stopped);
                _log.Write(s.Id, $"[Crash Loop] {decision.CrashesInWindow} crashes in {minutes} min — auto-restart suspended. Start the server manually after resolving the issue.");
                _events.Publish(new ServerAlert(s.Id, AlertKind.CrashLoopSuspended, $"{s.Name} — auto-restart suspended",
                    $"Crashed {decision.CrashesInWindow} times in {minutes} min. Start it manually after fixing the issue."));
                return "Auto-restart suspended: crashing repeatedly.";
            }

            if (decision.Response == CrashResponse.RestartAfterDelay)
            {
                int seconds = (int)Math.Round(decision.Delay.TotalSeconds);
                _log.Write(s.Id, $"[Crash Loop] {decision.CrashesInWindow} crashes in {minutes} min — delaying auto-restart {seconds}s (backoff).");
                job.Report(stage: $"Waiting {seconds}s before restarting (crash backoff)");
                // Cancelled: it stays down (it was left as "Restarting", with neither Start nor Stop possible).
                try { await Task.Delay(decision.Delay, job.Cancellation).ConfigureAwait(false); }
                catch (OperationCanceledException) { s.SetState(ServerState.Stopped); throw; }

                // Bail if the user intervened (kill, or auto-restart turned off) during the wait.
                s.ReloadConfig();
                if (s.State != ServerState.Restarting || !s.Config.AutoRestart) { return null; }
            }

            int kills = s.Kills;
            await RunPreStartStepsAsync(s, StartReason.AutoRestart, job).ConfigureAwait(false);
            GiveUpIfKilled(s, kills, job);

            job.Report(stage: "Starting server");
            string? error = await BeginStartAsync(s, job).ConfigureAwait(false);
            GiveUpIfKilled(s, kills, job);
            if (error != null)
            {
                s.SetState(ServerState.Stopped);
                _log.Write(s.Id, "Server: Fail to start");
                _log.Write(s.Id, "[ERROR] " + error);
                return error;
            }

            s.SetState(ServerState.Running);
            _log.Write(s.Id, "Server: Started | Auto Restart");
            _events.Publish(new ServerAlert(s.Id, AlertKind.AutoRestarted, $"{s.Name} restarted", "Auto-restart brought the server back up."));
            return null;
        }

        /// <summary>Servers whose game runs as administrator while WindowsGSM doesn't (server id → PID): seen, not controllable.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, int> AdminOwned { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The process the server's record names, if it's still that one.</summary>
        private static Process? Cached(ServerInstance s, int pid)
        {
            Process p;
            try { p = Process.GetProcessById(pid); } catch { return null; }
            string cachedName;
            try { cachedName = ServerCache.GetProcessName(s.Id); } catch { return null; }
            if (string.IsNullOrWhiteSpace(cachedName) || !string.Equals(p.ProcessName, cachedName, StringComparison.OrdinalIgnoreCase)) { return null; }
            // NEXT: and it must be the same process, not a newer one that got the PID after a reboot — for java
            // (Minecraft) that could be any Java program, which Stop would then kill. The server's own process
            // was already running when its PID was saved; a later one with the same PID started after that.
            return SameProcess(p, ServerCache.GetPIDSavedAt(s.Id)) ? p : null;
        }

        /// <summary>Every process's program file — readable even for ones running as administrator.</summary>
        private static List<(int Pid, string Path)> ProgramFiles()
        {
            var list = new List<(int, string)>();
            foreach (var p in Process.GetProcesses())
            {
                try { if (global::WindowsGSM.Hosting.DataRootLock.ImagePath(p.Id) is string path) { list.Add((p.Id, path)); } }
                catch { /* gone */ }
                finally { p.Dispose(); }
            }
            return list;
        }

        /// <summary>The game started first from the server's folder (a launcher's children come later), or null.</summary>
        private static Process? FromServerFolder(ServerInstance s, List<(int Pid, string Path)> running)
        {
            string prefix = Path.Combine(WgsmEnvironment.DataRoot, "servers", s.Id) + Path.DirectorySeparatorChar;
            string elsewhere = ServerLocation.ProcessFolder(s.Id);
            Process? first = null;
            DateTime firstAt = DateTime.MaxValue;
            foreach (var (pid, path) in running)
            {
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(elsewhere, StringComparison.OrdinalIgnoreCase)) { continue; }
                Process p;
                try { p = Process.GetProcessById(pid); } catch { continue; }
                DateTime at;
                try { at = p.StartTime; } catch { at = DateTime.MaxValue - TimeSpan.FromDays(1); }
                if (at < firstAt) { first?.Dispose(); first = p; firstAt = at; } else { p.Dispose(); }
            }
            return first;
        }

        /// <summary>How long auto-restart waits for another operation on a crashed server before giving up.</summary>
        public static TimeSpan CrashRestartWait { get; set; } = TimeSpan.FromMinutes(15);

        /// <summary>
        /// Servers that were running when WindowsGSM last saw them but aren't any more (the PC restarted, or the game
        /// ended while the agent was stopped) — found by <see cref="ReattachRunningServers"/>.
        /// </summary>
        public HashSet<string> Interrupted { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>How long a fresh start may stay silent before the Console tab falls back to the game's log file.</summary>
        public static TimeSpan QuietConsoleWait { get; set; } = TimeSpan.FromSeconds(15);

        // ─────────────────────────────── Helpers ───────────────────────────────

        /// <summary>Kills processes running from this server's folder (servers\{id}\…), like legacy did before every start.</summary>
        internal static Task EndLeftoverProcessesAsync(string id) => Task.Run(() =>
        {
            string prefix = Path.Combine(WgsmEnvironment.DataRoot, "servers", id) + Path.DirectorySeparatorChar;
            string elsewhere = ServerLocation.ProcessFolder(id); // game files on another drive run from there
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string? file = global::WindowsGSM.Hosting.DataRootLock.ImagePath(p.Id);
                    if (file != null && (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || file.StartsWith(elsewhere, StringComparison.OrdinalIgnoreCase))) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); }
                }
                catch { /* no access / already gone */ }
                finally { p.Dispose(); }
            }
        });

        private static void ClearPidCache(string id)
        {
            try
            {
                ServerCache.SavePID(id, -1);
                ServerCache.SaveProcessName(id, string.Empty);
                ServerCache.SaveWindowsIntPtr(id, IntPtr.Zero);
            }
            catch { /* cache is best effort */ }
        }

        private static string? ValidateAddress(ServerConfig cfg)
        {
            string error = string.Empty;
            if (!string.IsNullOrWhiteSpace(cfg.ServerIP) && !IsValidIPv4(cfg.ServerIP)) { error += " IP address is not valid."; }
            if (!string.IsNullOrWhiteSpace(cfg.ServerPort) && !(int.TryParse(cfg.ServerPort, out int port) && port > 1 && port < 65535))
            {
                error += " Port number is not valid.";
            }
            return error.Length == 0 ? null : error;
        }

        private static bool IsValidIPv4(string ip)
        {
            string[] parts = ip.Split('.');
            return parts.Length == 4 && parts.All(r => byte.TryParse(r, out _));
        }

        private static string Notes(StartReason reason) => reason switch
        {
            StartReason.AutoStart => " | Auto Start",
            StartReason.AutoRestart => " | Auto Restart",
            _ => string.Empty,
        };

        /// <summary>The "Send Ctrl+C before the game's own stop" setting.</summary>
        public const string CtrlCFirstKey = "stopctrlcfirst";

        /// <summary>On when set; unset, on for games whose own stop just ends the process (Ctrl+C lets them save).</summary>
        internal static bool StopWithCtrlCFirst(ServerConfig cfg, bool stopsByKilling) =>
            cfg.GetCustomSetting(CtrlCFirstKey, string.Empty) switch { "1" => true, "0" => false, _ => stopsByKilling };

        private bool StopsByKilling(ServerInstance s) =>
            GameCatalog.StopsByKilling(s.Game, _plugins.Plugins.FirstOrDefault(p => p.IsLoaded && p.FullName == s.Game));

        /// <summary>Whether <paramref name="p"/> was already running when its PID was saved at <paramref name="savedAt"/>.</summary>
        internal static bool SameProcess(Process p, DateTime? savedAt)
        {
            if (savedAt == null) { return false; }
            try { return p.StartTime <= savedAt.Value.AddSeconds(5); } // a little slack for clock rounding
            catch { return false; } // can't tell (no access): don't adopt a process that may not be ours
        }

        private static bool SafeHasExited(Process p)
        {
            try { return p.HasExited; } catch { return true; }
        }

        private static string SafeExitCode(Process p)
        {
            try { return p.ExitCode.ToString(); } catch { return "unknown"; }
        }

        private static string Describe(ServerState state) => state switch
        {
            ServerState.Running => "already running",
            ServerState.BackingUp => "backing up",
            ServerState.UpdatingAddons => "updating add-ons",
            _ => state.ToString().ToLowerInvariant(),
        };
    }

    /// <summary>Reads/writes members on plugin objects without `dynamic` blowing up when a plugin lacks one.</summary>
    internal static class Dyn
    {
        public static object? Get(object target, string name)
        {
            var type = target.GetType();
            var field = type.GetField(name);
            if (field != null) { return field.GetValue(target); }
            var prop = type.GetProperty(name);
            return prop?.CanRead == true ? prop.GetValue(target) : null;
        }

        public static bool TrySet(object target, string name, object value)
        {
            try
            {
                var type = target.GetType();
                var field = type.GetField(name);
                if (field != null && !field.IsInitOnly && !field.IsLiteral) { field.SetValue(target, value); return true; }
                var prop = type.GetProperty(name);
                if (prop?.CanWrite == true) { prop.SetValue(target, value); return true; }
            }
            catch { /* plugin chose a type we can't assign — leave it */ }
            return false;
        }
    }
}
