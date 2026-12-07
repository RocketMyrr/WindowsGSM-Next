using WindowsGSM.Engine.Events;
using WindowsGSM.Engine.Operations;
using WindowsGSM.Engine.Servers;
using WindowsGSM.Engine.Services;
using WindowsGSM.Functions;
using WindowsGSM.Hosting;

namespace WindowsGSM.Core.Tests;

/// <summary>Scheduler (legacy crontab compatibility + managed schedules) and the monitor (players, health, memory guard).</summary>
[Collection("Lifecycle")]
public class SchedulerAndMonitorTests
{
    private static async Task<JobSnapshot> Run(OperationRequest request)
    {
        Assert.True(request.Accepted, request.Error);
        return await request.Job!.Completion.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private static void CrontabCsv(string id, params string[] lines)
    {
        string dir = ServerPath.GetServersConfigs(id, "Crontab");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "tasks.csv"), lines);
    }

    // ── Legacy .csv format ──

    [Fact]
    public void Legacy_crontab_files_parse_every_documented_form()
    {
        var entries = SchedulerService.ParseCrontabFile(new[]
        {
            "// comment",
            "5 1 * * *;exec;cmd.exe;/C \"C:\\Full\\Path\\To\\test.bat\"",
            "5 * * * *;ServerConsoleCommand;cheat serverchat hello; with a semicolon",
            "5 6 * * *;RconCommand;say restart in 5",
            "* 2 * * *;restart",
            "not a cron;restart",
        }).ToList();

        Assert.Equal(4, entries.Count);
        Assert.Equal((ScheduledAction.Exec, "cmd.exe", "/C \"C:\\Full\\Path\\To\\test.bat\""), (entries[0].Action, entries[0].Payload, entries[0].Arguments));
        Assert.Equal((ScheduledAction.Command, "cheat serverchat hello; with a semicolon"), (entries[1].Action, entries[1].Payload));
        Assert.Equal((ScheduledAction.Rcon, "say restart in 5"), (entries[2].Action, entries[2].Payload));
        Assert.Equal(ScheduledAction.Restart, entries[3].Action);
        Assert.All(entries, e => Assert.Equal(ScheduleSource.CrontabFile, e.Source));
    }

    [Fact]
    public async Task Managed_schedules_reject_programs_and_bad_expressions()
    {
        EngineFixture.CreateServer("201");
        using var engine = await EngineFixture.StartEngineAsync();

        Assert.Contains("Crontab .csv", engine.Scheduler.SaveManaged("201", new[] { new ScheduleEntry("* * * * *", ScheduledAction.Exec, "cmd.exe") }));
        Assert.Contains("isn't a valid schedule", engine.Scheduler.SaveManaged("201", new[] { new ScheduleEntry("every day", ScheduledAction.Restart) }));
        Assert.Null(engine.Scheduler.SaveManaged("201", new[] { new ScheduleEntry("0 6 * * *", ScheduledAction.Backup) }));
        Assert.Contains(engine.Scheduler.GetSchedules("201"), e => e.Source == ScheduleSource.Managed && e.Action == ScheduledAction.Backup);
    }

    [Fact]
    public async Task An_unreadable_Crontab_folder_is_skipped_and_the_other_schedules_stay()
    {
        EngineFixture.CreateServer("240", extraSettings: new[] { "restartcrontab=\"1\"", "crontabformat=\"0 6 * * *\"" });
        // A folder that's there but can't be listed. (A deny-read ACL would be closer to the real case, but an
        // elevated test run reads straight through it.) Here: a junction to a folder that's gone.
        string gone = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "wgsm-gone-" + Guid.NewGuid().ToString("N"))).FullName;
        string crontab = ServerPath.GetServersConfigs("240", "Crontab");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{crontab}\" \"{gone}\"") { CreateNoWindow = true })!.WaitForExit();
        Directory.Delete(gone);
        Assert.ThrowsAny<IOException>(() => Directory.GetFiles(crontab, "*.csv", SearchOption.AllDirectories));

        using var engine = await EngineFixture.StartEngineAsync();
        Assert.Contains(engine.Scheduler.GetSchedules("240"), e => e.Source == ScheduleSource.RestartSetting);
        await engine.Scheduler.TickAsync(); // doesn't throw, so the other servers' schedules still run
        Assert.Contains(engine.Log.Tail("240", 20), l => l.Contains("Crontab skipped"));
    }

    [Fact]
    public async Task Query_port_discovery_never_borrows_a_port_another_server_here_uses()
    {
        EngineFixture.CreateServer("105");
        EngineFixture.CreateServer("106");
        using var engine = await EngineFixture.StartEngineAsync();
        var s = engine.Servers.Get("105")!;
        int game = int.Parse(s.Config.ServerPort), query = int.Parse(s.Config.ServerQueryPort);
        var neighbour = engine.Servers.Get("106")!;
        neighbour.Config.ServerQueryPort = (game + 2).ToString(); // the next server's query port is this one's game port + 2

        var candidates = MonitorService.Candidates(s, query, engine.Servers.All).ToList();
        Assert.Equal(query, candidates[0]);                // its own setting comes first
        Assert.DoesNotContain(game + 2, candidates);       // the neighbour's answer isn't taken for this server's
        Assert.Contains(game, candidates);
    }

    // ── Firing (time is moved with the scheduler's clock, not waited for) ──

    [Fact]
    public async Task Restart_schedule_restarts_a_running_server_at_its_time()
    {
        EngineFixture.CreateServer("202", extraSettings: new[] { "restartcrontab=\"1\"", "crontabformat=\"0 6 * * *\"" });
        using var engine = await EngineFixture.StartEngineAsync();
        engine.Lifecycle.RestartPause = TimeSpan.FromMilliseconds(50);
        var s = engine.Servers.Get("202")!;
        var now = new DateTime(2026, 1, 1, 5, 59, 0);
        engine.Scheduler.Clock = () => now;
        System.Diagnostics.Process? before = null;
        try
        {
            await Run(engine.Lifecycle.Start("202"));
            before = s.Process;
            await engine.Scheduler.TickAsync(); // arms: next run 06:00
            now = new DateTime(2026, 1, 1, 6, 0, 1);
            await engine.Scheduler.TickAsync(); // due

            await EngineFixture.WaitUntil(() => s.Process != null && s.Process.Id != before!.Id && s.State == ServerState.Running, "scheduled restart");
        }
        finally { EngineFixture.KillQuietly(before); EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public async Task Crontab_file_tasks_only_run_with_restart_on_schedule_on_like_legacy()
    {
        EngineFixture.CreateServer("203", extraSettings: "restartcrontab=\"0\"");
        CrontabCsv("203", "0 6 * * *;ServerConsoleCommand;say hi");
        using var engine = await EngineFixture.StartEngineAsync();
        var events = EngineFixture.Record(engine, "203");
        var s = engine.Servers.Get("203")!;
        var now = new DateTime(2026, 1, 1, 5, 59, 0);
        engine.Scheduler.Clock = () => now;
        try
        {
            await Run(engine.Lifecycle.Start("203"));
            await engine.Scheduler.TickAsync();
            now = now.AddMinutes(2);
            await engine.Scheduler.TickAsync();
            lock (events) { Assert.DoesNotContain(events, e => e is ServerLogged l && l.Message.Contains("Scheduled Command")); }
        }
        finally { EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public async Task Managed_start_schedule_starts_a_stopped_server()
    {
        EngineFixture.CreateServer("204");
        using var engine = await EngineFixture.StartEngineAsync();
        Assert.Null(engine.Scheduler.SaveManaged("204", new[] { new ScheduleEntry("30 7 * * *", ScheduledAction.Start) }));
        var s = engine.Servers.Get("204")!;
        var now = new DateTime(2026, 1, 1, 7, 29, 0);
        engine.Scheduler.Clock = () => now;
        try
        {
            await engine.Scheduler.TickAsync();
            Assert.Equal(ServerState.Stopped, s.State); // arming never fires a run it didn't see coming
            now = new DateTime(2026, 1, 1, 7, 30, 2);
            await engine.Scheduler.TickAsync();
            await EngineFixture.WaitUntil(() => s.State == ServerState.Running, "scheduled start");
        }
        finally { EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public async Task Auto_start_starts_only_servers_that_ask_for_it()
    {
        EngineFixture.CreateServer("205", extraSettings: "autostart=\"1\"");
        EngineFixture.CreateServer("206");
        using var engine = await EngineFixture.StartEngineAsync();
        var a = engine.Servers.Get("205")!;
        var b = engine.Servers.Get("206")!;
        try
        {
            engine.Scheduler.StartAutoStartServers();
            await EngineFixture.WaitUntil(() => a.State == ServerState.Running, "auto-start server");
            Assert.Equal(ServerState.Stopped, b.State);
        }
        finally
        {
            EngineFixture.KillQuietly(a.Process);
            // Leave nothing that would auto-start in other tests' engines.
            EngineFixture.CreateServer("205");
        }
    }

    // ── Monitor ──

    [Fact]
    public async Task Monitor_samples_memory_and_reports_players_from_the_games_query()
    {
        EngineFixture.CreateServer("207", mode: "players");
        using var engine = await EngineFixture.StartEngineAsync();
        var events = EngineFixture.Record(engine, "207");
        var s = engine.Servers.Get("207")!;
        try
        {
            await Run(engine.Lifecycle.Start("207"));
            await engine.Monitor.TickAsync();
            await engine.Monitor.TickAsync();

            var sample = engine.Monitor.Latest("207")!;
            Assert.True(sample.MemoryMb > 0);
            Assert.Equal((3, 10), (sample.Players, sample.MaxPlayers));
            Assert.Equal(2, engine.Monitor.History("207").Count);
            lock (events)
            {
                var players = Assert.Single(events.OfType<PlayersChanged>()); // published once, not every tick
                Assert.Equal(new[] { "Alice", "Bob", "Cara" }, players.Players.Select(p => p.Name));
            }
        }
        finally { EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public async Task The_player_query_finds_the_port_the_game_really_answers_on()
    {
        // The game answers A2S on its game port; the configured query port is wrong (nothing there).
        using var game = new A2SQueryTests.FakeServer { Reply = req => new() { A2SQueryTests.Single(req[4] == 0x54 ? A2SQueryTests.Info(4, 20) : A2SQueryTests.Players("Ann", "Ben", "Cy", "Di")) } };
        int wrong;
        using (var probe = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0))) { wrong = ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port; }
        EngineFixture.CreateServer("212", mode: "a2s");
        ServerConfig.SetSetting("212", ServerConfig.SettingName.ServerIP, "203.0.113.9"); // a public address — must not be asked
        ServerConfig.SetSetting("212", LifecycleService.AutoServerIpKey, "0"); // kept as it is (not moved to this PC's address at start)
        ServerConfig.SetSetting("212", ServerConfig.SettingName.ServerPort, game.Port.ToString());
        ServerConfig.SetSetting("212", ServerConfig.SettingName.ServerQueryPort, wrong.ToString());
        using var engine = await EngineFixture.StartEngineAsync();
        var s = engine.Servers.Get("212")!;
        MonitorService.StartupGrace = TimeSpan.Zero; // no waiting for a game that's loading
        try
        {
            await Run(engine.Lifecycle.Start("212"));
            await engine.Monitor.TickAsync();
            await engine.Monitor.TickAsync(); // second miss → looks for the port in the background
            await EngineFixture.WaitUntil(() => engine.Monitor.QueryState("212").Endpoint == $"127.0.0.1:{game.Port}", "the answering port to be found");
            await engine.Monitor.TickAsync();

            var sample = engine.Monitor.Latest("212")!;
            Assert.Equal((4, 20), (sample.Players, sample.MaxPlayers));
            Assert.Equal(new[] { "Ann", "Ben", "Cy", "Di" }, engine.Monitor.Players("212").Select(p => p.Name));
            var state = engine.Monitor.QueryState("212");
            Assert.True(state.Answering);
            Assert.Contains($"port {game.Port}", state.Note);
        }
        finally { MonitorService.StartupGrace = TimeSpan.FromMinutes(5); EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public async Task A_server_that_stops_answering_its_query_is_killed_and_restarted()
    {
        EngineFixture.CreateServer("208", mode: "freezes", autoRestart: true); // answers once, then hangs
        using var engine = await EngineFixture.StartEngineAsync();
        engine.Monitor.Options.HealthChecks = true;
        engine.Monitor.Options.HealthGrace = TimeSpan.Zero;
        engine.Monitor.Options.HealthInterval = TimeSpan.Zero;
        engine.Monitor.Options.HealthFailuresBeforeRestart = 2;
        var s = engine.Servers.Get("208")!;
        System.Diagnostics.Process? first = null;
        try
        {
            await Run(engine.Lifecycle.Start("208"));
            first = s.Process;
            await engine.Monitor.TickAsync(); // answers
            await engine.Monitor.TickAsync();
            await engine.Monitor.TickAsync(); // second silent probe → treated as hung

            await EngineFixture.WaitUntil(() => first!.HasExited, "hung process to be killed");
            await EngineFixture.WaitUntil(() => s.State == ServerState.Running && s.Process?.Id != first!.Id, "auto-restart after the hang");
        }
        finally { EngineFixture.KillQuietly(first); EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public async Task A_server_whose_query_never_answered_is_not_treated_as_hung()
    {
        // A wrong query port, a game with its query off, a map still generating: silence from the start isn't a hang.
        EngineFixture.CreateServer("250", mode: "hung", autoRestart: true);
        using var engine = await EngineFixture.StartEngineAsync();
        engine.Monitor.Options.HealthChecks = true;
        engine.Monitor.Options.HealthGrace = TimeSpan.Zero;
        engine.Monitor.Options.HealthInterval = TimeSpan.Zero;
        engine.Monitor.Options.HealthFailuresBeforeRestart = 2;
        var s = engine.Servers.Get("250")!;
        try
        {
            await Run(engine.Lifecycle.Start("250"));
            var p = s.Process!;
            for (int i = 0; i < 4; i++) { await engine.Monitor.TickAsync(); }
            await Task.Delay(500);
            Assert.False(p.HasExited);
            Assert.Equal(p.Id, s.Process?.Id);
        }
        finally { EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public async Task Memory_guard_restarts_a_server_that_stays_over_its_threshold()
    {
        EngineFixture.CreateServer("209", extraSettings: new[] { "memoryguard=\"1\"", "memoryguardthresholdmb=\"1\"", "memoryguardsustainminutes=\"1\"" });
        using var engine = await EngineFixture.StartEngineAsync();
        engine.Lifecycle.RestartPause = TimeSpan.FromMilliseconds(50);
        var events = EngineFixture.Record(engine, "209");
        var s = engine.Servers.Get("209")!;
        System.Diagnostics.Process? first = null;
        try
        {
            await Run(engine.Lifecycle.Start("209"));
            first = s.Process;
            await engine.Monitor.TickAsync();                                 // over 1 MB → starts the clock
            Assert.NotNull(s.MemoryOverThresholdSince);
            s.MemoryOverThresholdSince = DateTimeOffset.Now.AddMinutes(-2);   // …as if two minutes had passed
            await engine.Monitor.TickAsync();

            await EngineFixture.WaitUntil(() => s.State == ServerState.Running && s.Process?.Id != first!.Id, "memory-guard restart");
            lock (events) { Assert.Contains(events, e => e is ServerAlert { Kind: AlertKind.MemoryGuard }); }
        }
        finally { EngineFixture.KillQuietly(first); EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public async Task A_run_missed_while_asleep_is_skipped_and_a_busy_server_is_tried_again()
    {
        EngineFixture.CreateServer("198");
        using var engine = await EngineFixture.StartEngineAsync();
        var events = EngineFixture.Record(engine, "198");
        Assert.Null(engine.Scheduler.SaveManaged("198", new[] { new ScheduleEntry("0 6 * * *", ScheduledAction.Backup) }));
        var now = new DateTime(2026, 1, 1, 5, 59, 0);
        engine.Scheduler.Clock = () => now;
        await engine.Scheduler.TickAsync();                  // armed for 06:00
        now = new DateTime(2026, 1, 1, 9, 0, 0);             // the PC slept through it
        await engine.Scheduler.TickAsync();
        await EngineFixture.WaitUntil(() => { lock (events) { return events.Any(e => e is ServerLogged l && l.Message.Contains("was missed")); } }, "was missed");
        Assert.Empty(engine.Backups.List("198"));

        // Next day, the server's busy at 06:00: tried again 3 minutes later, and then it runs.
        Assert.True(engine.Operations.TryBegin("198", WindowsGSM.Engine.Operations.OperationKind.Update, "Busy", out var lease, out _));
        now = new DateTime(2026, 1, 2, 6, 0, 1);
        await engine.Scheduler.TickAsync();
        await EngineFixture.WaitUntil(() => { lock (events) { return events.Any(e => e is ServerLogged l && l.Message.Contains("Scheduled Backup skipped")); } }, "Scheduled Backup skipped");
        lease!.Dispose();
        now = now + SchedulerService.BusyRetry + TimeSpan.FromSeconds(1);
        await engine.Scheduler.TickAsync();
        await EngineFixture.WaitUntil(() => engine.Backups.List("198").Count == 1, "the retried backup");
    }

    [Fact]
    public async Task A_server_running_before_the_PC_restarted_comes_back_with_auto_restart_on()
    {
        EngineFixture.CreateServer("199", autoRestart: true);
        ServerCache.SavePID("199", 999_999);          // the PID it had; no such process now
        ServerCache.SaveProcessName("199", "gone");
        using var engine = await EngineFixture.StartEngineAsync();
        var s = engine.Servers.Get("199")!;
        try
        {
            Assert.Contains("199", engine.Lifecycle.Interrupted);
            engine.Scheduler.StartAutoStartServers();
            await EngineFixture.WaitUntil(() => s.State == ServerState.Running, "the server to come back");
        }
        finally { EngineFixture.KillQuietly(s.Process); }
    }

    [Fact]
    public void Old_server_logs_are_removed_after_the_keep_period()
    {
        _ = TestData.DataRoot;
        string logs = Path.Combine(WindowsGSM.Hosting.WgsmEnvironment.DataRoot, "logs");
        Directory.CreateDirectory(Path.Combine(logs, "servers", "198"));
        string old = Path.Combine(logs, "L20200101.log"), recent = Path.Combine(logs, "servers", "198", "crash_new.log"), oldCrash = Path.Combine(logs, "servers", "198", "crash_old.log");
        foreach (var f in new[] { old, recent, oldCrash }) { File.WriteAllText(f, "x"); }
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-200));
        File.SetLastWriteTime(oldCrash, DateTime.Now.AddDays(-91));
        ServerLog.PruneOld(DateTime.Now);
        Assert.False(File.Exists(old));
        Assert.False(File.Exists(oldCrash));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public async Task A_game_started_by_hand_from_its_folder_is_taken_over()
    {
        EngineFixture.CreateServer("104");
        if (Directory.Exists(ServerPath.GetServersCache("104"))) { foreach (var f in Directory.GetFiles(ServerPath.GetServersCache("104"))) { File.Delete(f); } } // no record of it
        string game = ServerPath.GetServersServerFiles("104", "game.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), game, overwrite: true);
        var manual = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(game, "-n 120 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            using var engine = await EngineFixture.StartEngineAsync();
            var s = engine.Servers.Get("104")!;
            Assert.Equal(ServerState.Running, s.State);
            Assert.Equal(manual.Id, s.Process!.Id);
            Assert.Equal(manual.Id, ServerCache.GetPID("104")); // recorded, so the next agent start finds it the usual way
            Assert.DoesNotContain("104", engine.Lifecycle.AdminOwned.Keys);
        }
        finally { EngineFixture.KillQuietly(manual); }
    }
}
