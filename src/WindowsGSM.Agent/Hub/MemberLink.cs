using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using WindowsGSM.Agent.Api;
using WindowsGSM.Agent.Realtime;
using WindowsGSM.Agent.Security;
using WindowsGSM.Contracts;
using WindowsGSM.Engine.Events;
using WindowsGSM.Hosting;

namespace WindowsGSM.Agent.Hub;

public enum LinkState { NotJoined, Connecting, Connected, Offline, Removed }

/// <summary>
/// The member's side of multi-machine: this agent keeps one outbound connection to its hub (so no ports need
/// opening here), answers the requests the hub relays by replaying them against its own API over loopback, and
/// streams its events up. Reconnects with back-off; stops for good if the hub removes this machine.
/// </summary>
public sealed class MemberLink : IAsyncDisposable
{
    private static readonly TimeSpan SnapshotEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SnapshotDebounce = TimeSpan.FromSeconds(1);
    private static readonly Regex MachineSegment = new(@"^/api/v2/machines/[^/?]+", RegexOptions.Compiled);

    /// <summary>Opens the WebSocket to the hub (replaceable in tests).</summary>
    public delegate Task<WebSocket> Connector(Uri uri, string authorization, string? pinnedThumbprint, CancellationToken token);

    private readonly AgentContext _ctx;
    private readonly Func<HttpClient> _local;
    private readonly Connector _connect;
    private readonly Action<string> _log;
    private readonly string _machineId;
    private readonly AgentSettings _settings;
    private CancellationTokenSource? _run;
    private Task? _loop;
    private HashSet<string> _watched = new();
    private readonly ConcurrentDictionary<int, (Pipe? Body, CancellationTokenSource Cancel)> _requests = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _credits = new();
    private LinkChannel? _channel;

    public MemberLink(AgentContext ctx, Func<HttpClient> localApi, Connector? connect, Action<string> log, string? machineIdOverride = null, AgentSettings? settings = null)
    {
        _settings = settings ?? ctx.Settings;
        _ctx = ctx;
        _local = localApi;
        _connect = connect ?? ConnectAsync;
        _log = log;
        _machineId = machineIdOverride ?? ctx.MachineId;
    }

    /// <summary>This machine's own notifications, sent up so the hub shows them too (set by the app).</summary>
    public global::WindowsGSM.Agent.Notifications.NotificationCentre? Notifications { get; set; }

    public LinkState State { get; private set; } = LinkState.NotJoined;
    public string? LastError { get; private set; }
    public DateTimeOffset? ConnectedSince { get; private set; }

    public bool Joined => !string.IsNullOrWhiteSpace(_settings.HubUrl) && !string.IsNullOrWhiteSpace(_settings.HubCredential);

    public void Start()
    {
        if (!Joined || _loop != null) { if (!Joined) { State = LinkState.NotJoined; } return; }
        _run = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_run.Token));
    }

    public async Task StopAsync()
    {
        _run?.Cancel();
        if (_loop != null) { try { await _loop; } catch { /* stopping */ } }
        _loop = null;
        _run = null;
    }

    // ───────────────────────────── Joining ─────────────────────────────

    /// <summary>
    /// Pairs this machine with a hub using a code shown on the hub. For an https hub with a certificate this
    /// machine doesn't trust (self-signed), the certificate seen now is pinned and required from then on.
    /// </summary>
    public async Task<string?> JoinAsync(string hubUrl, string code, HttpMessageHandler? handler = null)
    {
        if (!Uri.TryCreate(hubUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var hub) || (hub.Scheme != "http" && hub.Scheme != "https"))
        {
            return "Enter the hub's address, like https://game-box-a:8971.";
        }
        string? thumbprint = null;
        using var http = new HttpClient(handler ?? new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (errors != SslPolicyErrors.None && cert != null) { thumbprint = cert.GetCertHashString(); }
                return true; // trust on first use: pinned below
            },
        }) { BaseAddress = hub, Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Add("X-WGSM-CSRF", "1");
        HttpResponseMessage res;
        try
        {
            res = await http.PostAsJsonAsync("/api/v2/hub/pair", new { code, machineId = _machineId, machineName = _settings.MachineName, version = WgsmEnvironment.Version });
        }
        // NEXT: the usual cause is the hub's Windows Firewall, which only showed in the hub's logs.
        catch (Exception ex) { return $"Couldn't reach the hub at {hub}: {ex.Message} Check the address, and that the hub allows its port through Windows Firewall (the hub's Add a machine window offers it)."; }
        var body = await res.Content.ReadFromJsonAsync<JsonObject>();
        if (!res.IsSuccessStatusCode) { return (string?)body?["error"] ?? $"The hub refused ({(int)res.StatusCode})."; }

        await StopAsync();
        var s = _settings;
        s.HubUrl = hub.ToString().TrimEnd('/');
        s.HubCredential = (string?)body?["credential"];
        s.HubName = (string?)body?["hubName"];
        s.HubCertThumbprint = hub.Scheme == "https" ? thumbprint : null;
        s.HubFallbackUrl = s.HubFallbackThumbprint = null;
        s.Save();
        _log($"Joined the hub {s.HubName} at {s.HubUrl}.");
        Start();
        return null;
    }

    public async Task LeaveAsync()
    {
        // Connected: tell the hub, so it doesn't keep this machine as "offline" for good.
        if (_channel is { IsOpen: true } live) { try { await live.SendAsync(new { t = "leave" }); } catch { /* leaving anyway */ } }
        await StopAsync();
        var s = _settings;
        s.HubUrl = s.HubCredential = s.HubName = s.HubCertThumbprint = s.HubFallbackUrl = s.HubFallbackThumbprint = null;
        s.Save();
        State = LinkState.NotJoined;
        LastError = null;
    }

    // ───────────────────────────── Connection loop ─────────────────────────────

    private async Task RunAsync(CancellationToken token)
    {
        int attempt = 0;
        while (!token.IsCancellationRequested && Joined)
        {
            State = LinkState.Connecting;
            WebSocketCloseStatus? closed = null;
            try
            {
                var (url, pinned) = PickAddress(_settings, attempt);
                var uri = new Uri(Regex.Replace(url, "^http", "ws") + "/api/v2/hub/link");
                using var socket = await _connect(uri, $"WGSM-Machine {_machineId}:{_settings.HubCredential}", pinned, token);
                await using var channel = new LinkChannel(socket);
                _channel = channel;
                attempt = 0;
                State = LinkState.Connected;
                ConnectedSince = DateTimeOffset.UtcNow;
                LastError = null;
                _log($"Connected to the hub {_settings.HubName}.");
                closed = (await ServeAsync(channel, token)).Status;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) { LastError = ex.Message; }
            finally
            {
                _channel = null;
                ConnectedSince = null;
                foreach (int id in _requests.Keys) { if (_requests.TryRemove(id, out var r)) { End(r); } }
            }

            if (closed == LinkChannel.Codes.Unpaired)
            {
                _log("The hub removed this machine; no longer linked.");
                var s = _settings;
                s.HubUrl = s.HubCredential = s.HubCertThumbprint = s.HubFallbackUrl = s.HubFallbackThumbprint = null;
                s.Save();
                State = LinkState.Removed;
                return;
            }
            State = LinkState.Offline;
            LastError ??= "Disconnected from the hub.";
            var delay = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(attempt++, 6))));
            // Neither fixes itself in a minute: retry rarely instead of knocking (or fighting the other PC) every few seconds.
            if (closed == LinkChannel.Codes.Replaced)
            {
                LastError = $"Another computer is connected to the hub as this machine ({_machineId}) — WindowsGSM's folder was probably copied from it, or the PC cloned. " +
                    "On the copy: stop WindowsGSM, remove the \"machineId\" line from configs\\next\\agent.json, start it, then leave the hub and join again.";
                _log(LastError);
                delay = TimeSpan.FromMinutes(5);
            }
            else if (LastError == LinkChannel.UnknownToHubException.Text) { delay = TimeSpan.FromMinutes(5); }
            try { await Task.Delay(delay, token); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task<(WebSocketCloseStatus? Status, string? Description)> ServeAsync(LinkChannel channel, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var outbox = Channel.CreateBounded<object>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        // A server changed: send a fresh snapshot soon, so the hub's copy (what it shows if this machine drops
        // off) is never much older than the last change.
        var nudge = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        // Engine events → the hub. Console lines only for consoles someone is watching on the hub.
        using var subscription = _ctx.Engine.Events.Subscribe(e =>
        {
            if (e is Engine.Events.ServerStateChanged or Engine.Events.ServerListChanged or Engine.Events.ServerConfigChanged) { nudge.Writer.TryWrite(true); }
            var m = EventMapper.Map(e, _ctx);
            if (m == null || (m.IsConsole && !_watched.Contains(m.Server ?? ""))) { return; }
            outbox.Writer.TryWrite(new { t = "event", type = m.Type, topic = m.Topic, server = m.Server, at = e.At, data = m.Data, vis = m.Visibility });
        });

        // Ones this agent raises itself (not from engine events, which go up above): its crashes, update and
        // automation notices. Sent as "remoteNotification" so the hub records them without looping.
        void OnNote(global::WindowsGSM.Agent.Notifications.NotificationEntry n) =>
            outbox.Writer.TryWrite(new { t = "event", type = "remoteNotification", topic = "alerts", server = n.Server, at = n.At, data = global::WindowsGSM.Agent.Notifications.NotificationCentre.ToDto(n), vis = n.Visibility });
        if (Notifications != null) { Notifications.Added += OnNote; }
        using var unsubscribe = new Disposer(() => { if (Notifications != null) { Notifications.Added -= OnNote; } });

        var sender = Task.Run(async () =>
        {
            await foreach (object msg in outbox.Reader.ReadAllAsync(stop.Token)) { await channel.SendAsync(msg, stop.Token); }
        });
        var snapshots = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                outbox.Writer.TryWrite(Snapshot());
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                await Task.WhenAny(Task.Delay(SnapshotEvery, wait.Token), nudge.Reader.WaitToReadAsync(wait.Token).AsTask());
                wait.Cancel();
                if (nudge.Reader.TryRead(out _)) { await Task.Delay(SnapshotDebounce, stop.Token); } // one snapshot per burst of changes
            }
        });

        await channel.SendAsync(new { t = "hello", machine = _machineId, name = _settings.MachineName, version = WgsmEnvironment.Version }, token);
        try
        {
            return await channel.RunAsync(m => OnMessageAsync(channel, m, stop.Token), OnChunkAsync, stop.Token);
        }
        finally
        {
            stop.Cancel();
            outbox.Writer.TryComplete();
            await Task.WhenAll(sender.ContinueWith(_ => { }), snapshots.ContinueWith(_ => { }));
        }
    }

    private object Snapshot()
    {
        var system = new AgentUser { Username = "hub", Role = Contracts.Role.Owner, Enabled = true };
        var servers = _ctx.Engine.Servers.All.Select(s => _ctx.ToDto(s, system)).ToList();
        return new { t = "snapshot", servers, metrics = _ctx.Metrics.Sample() };
    }

    private Task OnMessageAsync(LinkChannel channel, JsonObject m, CancellationToken token)
    {
        switch ((string?)m["t"])
        {
            case "req":
                int id = (int?)m["id"] ?? 0;
                bool hasBody = (bool?)m["hasBody"] ?? false;
                (Pipe? Body, CancellationTokenSource Cancel) entry = (hasBody ? new Pipe() : null, CancellationTokenSource.CreateLinkedTokenSource(token));
                var cancelled = entry.Cancel.Token; // now: once it's ended the source is disposed
                _requests[id] = entry;
                _ = Task.Run(async () =>
                {
                    try { await ExecuteAsync(channel, id, m, entry.Body, cancelled); }
                    // Disposed: each would otherwise stay attached to the link's own token until the link drops — weeks, often.
                    finally { if (_requests.TryRemove(KeyValuePair.Create(id, entry))) { entry.Cancel.Dispose(); } }
                });
                break;
            case "reqend":
                if (_requests.TryGetValue((int?)m["id"] ?? 0, out var r) && r.Body != null) { r.Body.Writer.Complete(); }
                break;
            case "cancel":
                if (_requests.TryRemove((int?)m["id"] ?? 0, out var c)) { End(c); }
                break;
            case "ack":
                if (_credits.TryGetValue((int?)m["id"] ?? 0, out var credit)) { credit.Release(); }
                break;
            case "address":
                if ((string?)m["url"] is { } url && (string?)m["id"] is { } hubId) { _ = Task.Run(() => AdoptAddressAsync(url, hubId)); }
                break;
            case "watch":
                _watched = new HashSet<string>(m["servers"]?.AsArray().Select(x => (string?)x ?? "") ?? Enumerable.Empty<string>());
                break;
        }
        return Task.CompletedTask;
    }

    /// <summary>Cancels a request taken out of <see cref="_requests"/> (whoever took it out disposes it, once).</summary>
    private static void End((Pipe? Body, CancellationTokenSource Cancel) request)
    {
        request.Cancel.Cancel();
        request.Cancel.Dispose();
        request.Body?.Writer.Complete();
    }

    /// <summary>The hub's address for this attempt: after a failure, the one joined with takes turns with the domain.</summary>
    internal static (string Url, string? Pinned) PickAddress(AgentSettings s, int attempt) =>
        s.HubFallbackUrl != null && attempt % 2 == 1 ? (s.HubFallbackUrl, s.HubFallbackThumbprint) : (s.HubUrl!, s.HubCertThumbprint);

    /// <summary>
    /// The hub has a Let's Encrypt domain: use it from the next connection on, if this machine reaches it with a
    /// certificate Windows trusts and it answers as the same hub. (Inside the hub's own network the domain often
    /// doesn't resolve; then nothing changes.)
    /// </summary>
    private async Task AdoptAddressAsync(string url, string hubId)
    {
        var s = _settings;
        if (string.Equals(url, s.HubUrl, StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") { return; }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) }; // normal certificate checks: no pinning
            var health = await http.GetFromJsonAsync<JsonObject>(new Uri(u, "/api/v2/health"));
            if (!string.Equals((string?)health?["machine"], hubId, StringComparison.OrdinalIgnoreCase)) { return; }
        }
        catch { return; } // not reachable from here, or not a trusted certificate
        if (s.HubUrl == null) { return; } // left meanwhile
        s.HubFallbackUrl = s.HubUrl;
        s.HubFallbackThumbprint = s.HubCertThumbprint;
        s.HubUrl = url;
        s.HubCertThumbprint = null;
        s.Save();
        _log($"The hub {s.HubName} has a trusted address, {url}: using it from the next connection on (falls back to {s.HubFallbackUrl} if it can't be reached).");
    }

    private async Task OnChunkAsync(byte kind, int id, ReadOnlyMemory<byte> payload)
    {
        if (kind == LinkChannel.RequestBody && _requests.TryGetValue(id, out var r) && r.Body != null)
        {
            await r.Body.Writer.WriteAsync(payload);
        }
    }

    /// <summary>Replays one relayed request against this agent's own API and streams the response back.</summary>
    private async Task ExecuteAsync(LinkChannel channel, int id, JsonObject m, Pipe? body, CancellationToken token)
    {
        bool headSent = false;
        try
        {
            // This machine only serves itself: whatever id the hub used, it's "local" here.
            string path = MachineSegment.Replace((string?)m["path"] ?? "/", "/api/v2/machines/local");
            using var request = new HttpRequestMessage(new HttpMethod((string?)m["method"] ?? "GET"), path);
            request.Headers.Add(AgentContext.InternalHeader, _ctx.InternalSecret);
            request.Headers.Add(AgentContext.DelegateHeader, (string?)m["user"] ?? "");
            request.Headers.Add("X-WGSM-CSRF", "1");
            if ((string?)m["ip"] is string ip && ip.Length > 0) { request.Headers.Add(AgentContext.ClientIpHeader, ip); }
            if (body != null)
            {
                request.Content = new StreamContent(body.Reader.AsStream());
                if ((string?)m["contentType"] is string ct && ct.Length > 0) { request.Content.Headers.TryAddWithoutValidation("Content-Type", ct); }
            }

            using var client = _local();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var headers = new Dictionary<string, string>();
            foreach (var h in response.Headers.Concat(response.Content.Headers)) { headers[h.Key] = string.Join(", ", h.Value); }
            await channel.SendAsync(new { t = "res", id, status = (int)response.StatusCode, headers }, token);
            headSent = true;

            // A hub that confirms chunks ("credit") gets at most CreditWindow unconfirmed ones; an older hub, as before.
            var credit = (bool?)m["credit"] == true ? _credits[id] = new SemaphoreSlim(LinkChannel.CreditWindow) : null;
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            byte[] buffer = new byte[LinkChannel.ChunkSize];
            int n;
            while ((n = await stream.ReadAsync(buffer, token)) > 0)
            {
                if (credit != null) { await credit.WaitAsync(token); }
                await channel.SendChunkAsync(LinkChannel.ResponseBody, id, buffer.AsMemory(0, n), token);
            }
            await channel.SendAsync(new { t = "resend", id }, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            try
            {
                if (!headSent)
                {
                    var err = new ApiError($"The machine couldn't handle this request: {ex.Message}", "machine_error");
                    await channel.SendAsync(new { t = "res", id, status = 502, headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" } });
                    await channel.SendChunkAsync(LinkChannel.ResponseBody, id, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(err, LinkChannel.Json));
                    await channel.SendAsync(new { t = "resend", id });
                }
                else { await channel.SendAsync(new { t = "resend", id, error = ex.Message }); }
            }
            catch { /* the link is gone */ }
        }
        catch (OperationCanceledException) { /* cancelled by the hub or the link closed */ }
        finally
        {
            _credits.TryRemove(id, out _); // not disposed: a late "ack" may still Release it
        }
    }

    // ───────────────────────────── Real connection ─────────────────────────────

    private static async Task<WebSocket> ConnectAsync(Uri uri, string authorization, string? pinnedThumbprint, CancellationToken token)
    {
        var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        ws.Options.SetRequestHeader("Authorization", authorization);
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20); // NEXT: no answer to a ping in 20 s = the link is dead (power or network gone), so reconnect
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            errors == SslPolicyErrors.None
            || (pinnedThumbprint != null && cert != null && string.Equals(new X509Certificate2(cert).Thumbprint, pinnedThumbprint, StringComparison.OrdinalIgnoreCase));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await ws.ConnectAsync(uri, timeout.Token);
            return ws;
        }
        catch (WebSocketException) when (ws.HttpStatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            ws.Dispose();
            throw new LinkChannel.UnknownToHubException();
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private sealed class Disposer(Action action) : IDisposable { public void Dispose() => action(); }
}
