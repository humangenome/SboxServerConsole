using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace SboxServerConsole;

public sealed class HttpApi : IDisposable
{
    const int MaxBodyBytes = 4 * 1024;
    const int MaxConcurrentStreams = 16;
    const int StreamChannelCapacity = 256;
    const int ExecuteCollectMsDefault = 250;
    const int ExecuteCollectMsMax = 10000;
    const int ChatReplyWindowMs = 1000;
    static readonly TimeSpan StreamHeartbeatInterval = TimeSpan.FromSeconds(15);

    readonly CliConfig _cfg;
    readonly ServerProcess _server;
    readonly MessageBuffer _buffer;
    readonly AuditLog _audit;
    readonly Banlist _banlist;
    readonly Allowlist _allowlist;
    readonly Scheduler _scheduler;
    readonly A2SQuery _a2s;
    readonly LogsBrowser _logs;
    readonly AuthThrottle _throttle;
    readonly HttpListener _listener;
    readonly CancellationTokenSource _cts = new();
    readonly DateTime _startedAt = DateTime.UtcNow;
    readonly List<Channel<MessageBuffer.Entry>> _streamChannels = new();
    readonly object _streamLock = new();
    readonly byte[]? _dashboardHtml;
    long _executeTotal;
    long _streamClientsActive;
    Thread? _thread;

    public HttpApi(CliConfig cfg, ServerProcess server, MessageBuffer buffer, AuditLog audit, Banlist banlist, Allowlist allowlist, Scheduler scheduler, A2SQuery a2s, LogsBrowser logs, AuthThrottle? throttle = null)
    {
        _throttle = throttle ?? new AuthThrottle();
        _cfg = cfg;
        _server = server;
        _buffer = buffer;
        _audit = audit;
        _banlist = banlist;
        _allowlist = allowlist;
        _scheduler = scheduler;
        _a2s = a2s;
        _logs = logs;
        _dashboardHtml = cfg.DashboardEnabled ? LoadDashboardBytes() : null;
        _listener = new HttpListener();
        // http-bind only. The bind setting is for RCON and never opens this port.
        _listener.Prefixes.Add(ListenAddress.ListenerPrefix(cfg.HttpBindAddress, cfg.ListenPort));
        _buffer.OnAppend += FanOutToStreams;
    }

    public void Start()
    {
        _listener.Start();
        _thread = new Thread(Loop) { IsBackground = true, Name = "sbox-console-http" };
        _thread.Start();
    }

    public void Stop()
    {
        _cts.Cancel();
        _buffer.OnAppend -= FanOutToStreams;
        try { _listener.Stop(); } catch { }
        lock (_streamLock)
        {
            foreach (var ch in _streamChannels) ch.Writer.TryComplete();
            _streamChannels.Clear();
        }
    }

    public void Dispose() => Stop();

    void FanOutToStreams(MessageBuffer.Entry e)
    {
        // Never block the producer (stdio capture). Drop the entry for any client whose channel is full.
        Channel<MessageBuffer.Entry>[] snapshot;
        lock (_streamLock) snapshot = _streamChannels.ToArray();
        foreach (var ch in snapshot) ch.Writer.TryWrite(e);
    }

    void Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            ThreadPool.QueueUserWorkItem(_ => HandleSafe(ctx));
        }
    }

    void HandleSafe(HttpListenerContext ctx)
    {
        try { Handle(ctx); }
        catch (Exception ex)
        {
            try { Write(ctx, 500, "application/json", $"{{\"error\":{JsonEncodedString(ex.Message)}}}"); } catch { }
        }
    }

    // This computer's end of the connection, as the system reports it. Never the Host header:
    // the caller writes that one.
    static IPAddress? LocalAddress(HttpListenerContext ctx)
    {
        try { return ctx.Request.LocalEndPoint?.Address; }
        catch (Exception) { return null; }
    }

    // Says nothing about what runs here.
    static void Refuse(HttpListenerContext ctx)
    {
        ctx.Response.StatusCode = 403;
        ctx.Response.ContentLength64 = 0;
        ctx.Response.KeepAlive = false;
        ctx.Response.Close();
    }

    void Handle(HttpListenerContext ctx)
    {
        // Before any route: the dashboard, /health and /version ask for no password.
        if (!ListenAddress.MayAnswer(_cfg.HttpBindAddress, LocalAddress(ctx))) { Refuse(ctx); return; }

        string path = ctx.Request.Url?.AbsolutePath ?? "/";
        if (path == "/" || path == "/index.html") { Dashboard(ctx); return; }
        if (path == "/health") { Health(ctx); return; }
        if (path == "/version") { Version(ctx); return; }
        if (path == "/history") { RequireAuth(ctx, () => History(ctx)); return; }
        if (path == "/execute") { RequireAuth(ctx, () => Execute(ctx)); return; }
        if (path == "/chat") { RequireAuth(ctx, () => Chat(ctx)); return; }
        if (path == "/stream") { RequireAuth(ctx, () => Stream(ctx)); return; }
        if (path == "/status") { RequireAuth(ctx, () => Status(ctx)); return; }
        if (path == "/players") { RequireAuth(ctx, () => Players(ctx)); return; }
        if (path == "/bans") { RequireAuth(ctx, () => Bans(ctx)); return; }
        if (path.StartsWith("/bans/", StringComparison.Ordinal)) { RequireAuth(ctx, () => BanOne(ctx, path[6..])); return; }
        if (path == "/allows") { RequireAuth(ctx, () => Allows(ctx)); return; }
        if (path.StartsWith("/allows/", StringComparison.Ordinal)) { RequireAuth(ctx, () => AllowOne(ctx, path[8..])); return; }
        if (path == "/scheduler") { RequireAuth(ctx, () => SchedulerList(ctx)); return; }
        if (path.StartsWith("/scheduler/", StringComparison.Ordinal)) { RequireAuth(ctx, () => SchedulerItem(ctx, path[11..])); return; }
        if (path == "/server/start") { RequireAuth(ctx, () => ServerStart(ctx)); return; }
        if (path == "/server/stop") { RequireAuth(ctx, () => ServerStop(ctx)); return; }
        if (path == "/server/restart") { RequireAuth(ctx, () => ServerRestart(ctx)); return; }
        if (path == "/logs") { RequireAuth(ctx, () => LogsList(ctx)); return; }
        if (path.StartsWith("/logs/", StringComparison.Ordinal)) { RequireAuth(ctx, () => LogsTail(ctx, path[6..])); return; }

        Write(ctx, 404, "application/json", "{\"error\":\"not found\"}");
    }

    void RequireAuth(HttpListenerContext ctx, Action next)
    {
        if (string.IsNullOrEmpty(_cfg.RconPassword))
        {
            Write(ctx, 503, "application/json", "{\"error\":\"Set rcon-password in the config, then restart SboxServerConsole.\"}");
            return;
        }
        string? supplied = ctx.Request.Headers["X-RCON-Password"];
        if (supplied is null)
        {
            var authz = ctx.Request.Headers["Authorization"];
            if (!string.IsNullOrEmpty(authz) && authz.StartsWith("Bearer ", StringComparison.Ordinal))
                supplied = authz.Substring(7);
        }
        if (supplied is null && ctx.Request.QueryString["password"] is { } qp) supplied = qp;
        var remote = ctx.Request.RemoteEndPoint?.Address;
        if (_throttle.IsLockedOut(remote))
        {
            Write(ctx, 429, "application/json", "{\"error\":\"Too many wrong passwords from this address. Wait a few minutes, then try again.\"}");
            return;
        }
        if (!PasswordCheck.Matches(supplied, _cfg.RconPassword))
        {
            if (_throttle.RecordFailure(remote))
                _buffer.Append("system", $"http: {remote} locked out for {AuthThrottle.Lockout.TotalMinutes:0} minutes after {AuthThrottle.MaxFailures} wrong passwords");
            if (_throttle.TakeNotice() is { } tableNotice) _buffer.Append("system", "http: " + tableNotice);
            Write(ctx, 401, "application/json", "{\"error\":\"unauthorized\"}");
            return;
        }
        _throttle.RecordSuccess(remote);
        next();
    }

    void Health(HttpListenerContext ctx)
    {
        var json = $$"""
            {"ok":true,"uptime_sec":{{(int)(DateTime.UtcNow - _startedAt).TotalSeconds}},"child_pid":{{_server.ChildPid}},"child_alive":{{(_server.IsAlive ? "true" : "false")}}}
            """;
        Write(ctx, 200, "application/json", json);
    }

    void Version(HttpListenerContext ctx)
    {
        var asm = typeof(HttpApi).Assembly;
        string ver = asm.GetName().Version?.ToString(3) ?? "0.0.0";
        var json = $$"""
            {"sidecar":"SboxServerConsole","version":"{{ver}}","child_pid":{{_server.ChildPid}},"child_alive":{{(_server.IsAlive ? "true" : "false")}}}
            """;
        Write(ctx, 200, "application/json", json);
    }

    void History(HttpListenerContext ctx)
    {
        int count = 100;
        if (int.TryParse(ctx.Request.QueryString["count"], out int c)) count = Math.Clamp(c, 1, _cfg.BufferSize);
        var entries = _buffer.Tail(count);
        var sb = new StringBuilder("{\"entries\":[");
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"seq\":").Append(e.SeqNo)
              .Append(",\"at\":\"").Append(e.UtcAt.ToString("o")).Append('"')
              .Append(",\"stream\":\"").Append(e.Stream).Append('"')
              .Append(",\"line\":").Append(JsonEncodedString(e.Line)).Append('}');
        }
        sb.Append("]}");
        Write(ctx, 200, "application/json", sb.ToString());
    }

    void Execute(HttpListenerContext ctx)
    {
        if (ctx.Request.HttpMethod != "POST")
        {
            Write(ctx, 405, "application/json", "{\"error\":\"POST required\"}");
            return;
        }
        var body = ReadBody(ctx);
        if (body is null) return;
        string? cmd;
        try
        {
            using var doc = JsonDocument.Parse(body);
            cmd = doc.RootElement.TryGetProperty("cmd", out var v) ? v.GetString() : null;
        }
        catch (JsonException) { Write(ctx, 400, "application/json", "{\"error\":\"invalid json\"}"); return; }
        if (string.IsNullOrWhiteSpace(cmd)) { Write(ctx, 400, "application/json", "{\"error\":\"cmd required\"}"); return; }
        if (cmd.Length > 1024) { Write(ctx, 400, "application/json", "{\"error\":\"That command is too long (1,024 characters at most).\"}"); return; }
        // Line breaks and other control characters would reach the server console as
        // keystrokes; TrySendCommand refuses them, and the caller gets a clear 400 here
        // instead of a 503 that reads as "the server is down".
        if (!ServerProcess.IsSendableCommand(cmd)) { Write(ctx, 400, "application/json", "{\"error\":\"Commands can't contain line breaks or control characters.\"}"); return; }

        bool collect = ctx.Request.QueryString["collect"] is { } cv
            && (cv == "1" || cv.Equals("true", StringComparison.OrdinalIgnoreCase));
        // Optional ?wait_ms=N override for the collect window (default 250ms, clamped to 50..10000).
        // Needed for verbose dumps like cvarlist that don't fit in 250ms on busy hosts.
        int waitMs = ExecuteCollectMsDefault;
        if (ctx.Request.QueryString["wait_ms"] is { } wv && int.TryParse(wv, out var wParsed))
        {
            waitMs = Math.Clamp(wParsed, 50, ExecuteCollectMsMax);
        }
        long preSeq = _buffer.LastSeq;

        bool ok = _server.TrySendCommand(cmd);
        Interlocked.Increment(ref _executeTotal);
        _audit.Record("execute", new Dictionary<string, object?>
        {
            ["cmd"] = cmd,
            ["client_ip"] = ctx.Request.RemoteEndPoint?.Address.ToString(),
            ["success"] = ok,
        });

        if (!ok)
        {
            Write(ctx, 503, "application/json", "{\"error\":\"The server isn't running.\"}");
            return;
        }
        if (!collect)
        {
            Write(ctx, 200, "application/json", "{\"ok\":true}");
            return;
        }
        Thread.Sleep(waitMs);
        var collected = _buffer.SinceSeq(preSeq);
        var sb2 = new StringBuilder("{\"ok\":true,\"output\":[");
        for (int i = 0; i < collected.Count; i++)
        {
            var e = collected[i];
            if (i > 0) sb2.Append(',');
            sb2.Append("{\"seq\":").Append(e.SeqNo)
              .Append(",\"stream\":\"").Append(e.Stream).Append('"')
              .Append(",\"line\":").Append(JsonEncodedString(e.Line)).Append('}');
        }
        sb2.Append("]}");
        Write(ctx, 200, "application/json", sb2.ToString());
    }

    void Chat(HttpListenerContext ctx)
    {
        // The broadcast goes through the game's `say` command. The engine's
        // tokenizer cuts an unquoted argument at the first space, so the message
        // is sent quoted. Quoting did not survive older builds
        // (Facepunch/sbox-public#2507), which is why 1.3.x replaced spaces with
        // U+00B7; on build 26.10.02 `hostname "a b c"` keeps all three words, so
        // the message now arrives as typed. Embedded double quotes would end the
        // argument early and become single quotes.
        if (ctx.Request.HttpMethod != "POST")
        {
            Write(ctx, 405, "application/json", "{\"error\":\"POST required\"}");
            return;
        }
        var body = ReadBody(ctx);
        if (body is null) return;
        string? text;
        try
        {
            using var doc = JsonDocument.Parse(body);
            text = doc.RootElement.TryGetProperty("text", out var v) ? v.GetString() : null;
        }
        catch (JsonException) { Write(ctx, 400, "application/json", "{\"error\":\"invalid json\"}"); return; }
        if (string.IsNullOrWhiteSpace(text)) { Write(ctx, 400, "application/json", "{\"error\":\"text required\"}"); return; }
        if (text.Length > 512) { Write(ctx, 400, "application/json", "{\"error\":\"text too long (512 char max)\"}"); return; }
        if (text.Contains('\n') || text.Contains('\r')) { Write(ctx, 400, "application/json", "{\"error\":\"text may not contain newline\"}"); return; }

        string message = Regex.Replace(text.Trim(), @"\s+", " ").Replace('"', '\'');
        string cmd = "say \"" + message + "\"";
        if (!ServerProcess.IsSendableCommand(cmd)) { Write(ctx, 400, "application/json", "{\"error\":\"text may not contain control characters\"}"); return; }
        long preSeq = _buffer.LastSeq;
        bool ok = _server.TrySendCommand(cmd);
        Interlocked.Increment(ref _executeTotal);
        // s&box builds before 26.11.24 have no `say` unless the running game adds one
        // (they answer "Unknown Command 'say'"). Watch the
        // reply briefly so a broadcast nobody received is not reported as sent.
        bool unknown = false;
        if (ok)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(ChatReplyWindowMs);
            while (!unknown && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
                unknown = _buffer.SinceSeq(preSeq).Any(e => e.Stream == "stdout"
                    && e.Line.Contains("Unknown Command", StringComparison.OrdinalIgnoreCase)
                    && e.Line.Contains("say", StringComparison.OrdinalIgnoreCase));
            }
        }
        _audit.Record("chat", new Dictionary<string, object?>
        {
            ["text"] = text,
            ["client_ip"] = ctx.Request.RemoteEndPoint?.Address.ToString(),
            ["success"] = ok && !unknown,
        });
        if (!ok) { Write(ctx, 503, "application/json", "{\"error\":\"The server isn't running.\"}"); return; }
        if (unknown)
        {
            Write(ctx, 422, "application/json", "{\"error\":\"This server has no say command, so it can't send chat messages. s&box 26.11.24 and later have one.\"}");
            return;
        }
        _buffer.Append("chat", $"Server: {text}");
        Write(ctx, 200, "application/json", "{\"ok\":true}");
    }

    void Stream(HttpListenerContext ctx)
    {
        Channel<MessageBuffer.Entry> ch;
        lock (_streamLock)
        {
            if (_streamChannels.Count >= MaxConcurrentStreams)
            {
                Write(ctx, 429, "application/json", $"{{\"error\":\"max {MaxConcurrentStreams} concurrent stream clients\"}}");
                return;
            }
            ch = Channel.CreateBounded<MessageBuffer.Entry>(new BoundedChannelOptions(StreamChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
            _streamChannels.Add(ch);
        }

        Interlocked.Increment(ref _streamClientsActive);
        try
        {
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers["Cache-Control"] = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            ctx.Response.SendChunked = true;
            var stream = ctx.Response.OutputStream;

            // Browser EventSource fires onerror if the proxy/load-balancer closes the
            // connection before the first body byte. With SendChunked the response headers
            // do not actually go on the wire until the first Write, so a quiet server
            // (no /chat or /execute traffic) leaves the client hanging until the 15s
            // heartbeat, which is past most browser/proxy connect-idle limits. Emit an
            // SSE comment line and the backlog before entering the live loop so the
            // client transitions to onopen instantly.
            //
            // Backlog: ?history=N sends the last N lines. A reconnecting client that
            // passes the last seq it saw (the Last-Event-ID header EventSource sends by
            // itself, or ?since=<seq>) gets exactly what it missed instead.
            List<MessageBuffer.Entry> backlog;
            string? resume = ctx.Request.Headers["Last-Event-ID"] ?? ctx.Request.QueryString["since"];
            if (long.TryParse(resume, out long sinceSeq) && sinceSeq >= 0)
            {
                backlog = _buffer.SinceSeq(sinceSeq);
            }
            else
            {
                int historyCount = 0;
                if (int.TryParse(ctx.Request.QueryString["history"], out int hc))
                    historyCount = Math.Clamp(hc, 0, _cfg.BufferSize);
                backlog = historyCount > 0 ? _buffer.Tail(historyCount) : new List<MessageBuffer.Entry>();
            }

            // The channel was registered before the backlog was read, so a line can be
            // in both. Remember where the backlog ends and skip anything at or before it.
            long sentThrough = backlog.Count > 0 ? backlog[^1].SeqNo : 0;
            try
            {
                var hello = Encoding.UTF8.GetBytes(": connected\n\n");
                stream.Write(hello, 0, hello.Length);
                foreach (var e in backlog)
                {
                    var bytes = Encoding.UTF8.GetBytes(SseEvent(e));
                    stream.Write(bytes, 0, bytes.Length);
                }
                stream.Flush();
            }
            catch { /* client gone before first byte; loop will exit on next heartbeat */ }

            // Async loop with cancellable WaitToReadAsync prevents abandoned waiters from accumulating.
            StreamLoopAsync(ch, stream, sentThrough).GetAwaiter().GetResult();
        }
        finally
        {
            lock (_streamLock) _streamChannels.Remove(ch);
            ch.Writer.TryComplete();
            try { ctx.Response.OutputStream.Close(); } catch { }
            Interlocked.Decrement(ref _streamClientsActive);
        }
    }

    static string SseEvent(MessageBuffer.Entry e)
        => $"id: {e.SeqNo}\ndata: {{\"seq\":{e.SeqNo},\"stream\":\"{e.Stream}\",\"line\":{JsonEncodedString(e.Line)}}}\n\n";

    async Task StreamLoopAsync(Channel<MessageBuffer.Entry> ch, Stream stream, long sentThrough)
    {
        while (!_cts.IsCancellationRequested)
        {
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            heartbeatCts.CancelAfter(StreamHeartbeatInterval);
            bool wrote = false;
            try
            {
                bool more = await ch.Reader.WaitToReadAsync(heartbeatCts.Token).ConfigureAwait(false);
                if (!more) break;
                while (ch.Reader.TryRead(out var e))
                {
                    if (e.SeqNo <= sentThrough) continue;
                    var bytes = Encoding.UTF8.GetBytes(SseEvent(e));
                    await stream.WriteAsync(bytes).ConfigureAwait(false);
                    wrote = true;
                }
                if (wrote) await stream.FlushAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
            {
                // heartbeat tick: emit a comment line so dead clients are detected by write failure
                try
                {
                    var hb = Encoding.UTF8.GetBytes(": heartbeat\n\n");
                    await stream.WriteAsync(hb).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                catch { break; }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { break; }
        }
    }

    void Status(HttpListenerContext ctx)
    {
        long executeTotal = Interlocked.Read(ref _executeTotal);
        long streamClientsActive = Interlocked.Read(ref _streamClientsActive);
        int uptimeSec = (int)(DateTime.UtcNow - _startedAt).TotalSeconds;
        long childMem = 0;
        double childCpuSec = 0;
        int serverPid = _server.IsAlive ? _server.ServerPid : 0;
        if (serverPid > 0)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(serverPid);
                childMem = p.WorkingSet64;
                childCpuSec = p.TotalProcessorTime.TotalSeconds;
            }
            catch { /* child may have exited mid-read */ }
        }
        var info = _a2s.LatestInfo();
        var sb = new StringBuilder("{");
        sb.Append("\"child_alive\":").Append(_server.IsAlive ? "true" : "false");
        sb.Append(",\"child_pid\":").Append(_server.ChildPid);
        sb.Append(",\"server_pid\":").Append(serverPid);
        sb.Append(",\"child_uptime_sec\":").Append((int)_server.Uptime.TotalSeconds);
        sb.Append(",\"child_memory_bytes\":").Append(childMem);
        sb.Append(",\"child_cpu_seconds\":").Append(childCpuSec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"sidecar_uptime_sec\":").Append(uptimeSec);
        sb.Append(",\"buffer_capacity\":").Append(_cfg.BufferSize);
        sb.Append(",\"listen_port\":").Append(_cfg.ListenPort);
        sb.Append(",\"child_port\":").Append(_cfg.ChildPort);
        sb.Append(",\"query_port\":").Append(_cfg.QueryPort);
        sb.Append(",\"execute_total\":").Append(executeTotal);
        sb.Append(",\"stream_clients_active\":").Append(streamClientsActive);
        // The agent's own player limit (--max-players; 0 = none). server.max_players (from A2S) is
        // the server's figure: its +maxplayers since s&box 26.12.15, the game's own before that.
        sb.Append(",\"player_limit\":").Append(_cfg.MaxPlayers);
        sb.Append(",\"server\":");
        if (info is null) sb.Append("null");
        else
        {
            sb.Append('{');
            sb.Append("\"name\":").Append(JsonEncodedString(info.Name));
            sb.Append(",\"map\":").Append(JsonEncodedString(info.Map));
            sb.Append(",\"folder\":").Append(JsonEncodedString(info.Folder));
            sb.Append(",\"game\":").Append(JsonEncodedString(info.Game));
            sb.Append(",\"players\":").Append(info.Players);
            sb.Append(",\"max_players\":").Append(info.MaxPlayers);
            sb.Append(",\"bots\":").Append(info.Bots);
            sb.Append(",\"fetched_at\":\"").Append(info.FetchedAt.ToString("o")).Append('"');
            sb.Append('}');
        }
        sb.Append('}');
        Write(ctx, 200, "application/json", sb.ToString());
    }

    void Dashboard(HttpListenerContext ctx)
    {
        if (_dashboardHtml is null)
        {
            Write(ctx, 404, "application/json", "{\"error\":\"dashboard disabled\"}");
            return;
        }
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.ContentLength64 = _dashboardHtml.Length;
        ctx.Response.OutputStream.Write(_dashboardHtml, 0, _dashboardHtml.Length);
        ctx.Response.OutputStream.Close();
    }

    static byte[]? LoadDashboardBytes()
    {
        var asm = typeof(HttpApi).Assembly;
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("index.html", StringComparison.OrdinalIgnoreCase));
        if (name is null) return null;
        using var s = asm.GetManifestResourceStream(name);
        if (s is null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    void Players(HttpListenerContext ctx)
    {
        var roster = _banlist.Online();
        var a2sPlayers = _a2s.LatestPlayers();
        var sb = new StringBuilder("{\"players\":[");
        for (int i = 0; i < roster.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var p = roster[i];
            sb.Append("{\"steamid\":").Append(JsonEncodedString(p.SteamId))
              .Append(",\"name\":").Append(JsonEncodedString(p.Name))
              .Append(",\"seen_at\":\"").Append(p.SeenAt.ToString("o")).Append("\"}");
        }
        sb.Append("],\"a2s_players\":[");
        for (int i = 0; i < a2sPlayers.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var p = a2sPlayers[i];
            sb.Append("{\"name\":").Append(JsonEncodedString(p.Name))
              .Append(",\"score\":").Append(p.Score)
              .Append(",\"duration_sec\":").Append(p.Duration.ToString("F1", System.Globalization.CultureInfo.InvariantCulture))
              .Append('}');
        }
        sb.Append("]}");
        Write(ctx, 200, "application/json", sb.ToString());
    }

    void Bans(HttpListenerContext ctx)
    {
        switch (ctx.Request.HttpMethod)
        {
            case "GET":
                {
                    var list = _banlist.All();
                    var sb = new StringBuilder("{\"bans\":[");
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        var b = list[i];
                        sb.Append("{\"steamid\":").Append(JsonEncodedString(b.SteamId))
                          .Append(",\"reason\":").Append(JsonEncodedString(b.Reason))
                          .Append(",\"added_at\":").Append(JsonEncodedString(b.AddedAt))
                          .Append(",\"added_by\":").Append(JsonEncodedString(b.AddedBy))
                          .Append('}');
                    }
                    sb.Append("]}");
                    Write(ctx, 200, "application/json", sb.ToString());
                    return;
                }
            case "POST":
                {
                    var body = ReadBody(ctx);
                    if (body is null) return;
                    string? sid; string? reason;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        sid = doc.RootElement.TryGetProperty("steamid", out var s) ? s.GetString() : null;
                        reason = doc.RootElement.TryGetProperty("reason", out var r) ? r.GetString() : "";
                    }
                    catch (JsonException) { Write(ctx, 400, "application/json", "{\"error\":\"invalid json\"}"); return; }
                    var by = ctx.Request.RemoteEndPoint?.Address.ToString() ?? "";
                    if (!_banlist.TryAdd(sid ?? "", reason ?? "", by, out string banErr))
                    {
                        Write(ctx, 400, "application/json", $"{{\"error\":{JsonEncodedString(banErr)}}}");
                        return;
                    }
                    Write(ctx, 200, "application/json", "{\"ok\":true}");
                    return;
                }
            default:
                Write(ctx, 405, "application/json", "{\"error\":\"GET or POST\"}");
                return;
        }
    }

    void BanOne(HttpListenerContext ctx, string steamid)
    {
        steamid = WebUtility.UrlDecode(steamid);
        if (ctx.Request.HttpMethod != "DELETE") { Write(ctx, 405, "application/json", "{\"error\":\"DELETE\"}"); return; }
        if (!_banlist.Remove(steamid)) { Write(ctx, 404, "application/json", "{\"error\":\"not found\"}"); return; }
        Write(ctx, 200, "application/json", "{\"ok\":true}");
    }

    void Allows(HttpListenerContext ctx)
    {
        switch (ctx.Request.HttpMethod)
        {
            case "GET":
                {
                    var list = _allowlist.All();
                    var sb = new StringBuilder("{\"enforced\":");
                    sb.Append(_allowlist.Enforced ? "true" : "false");
                    sb.Append(",\"allow\":[");
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        var a = list[i];
                        sb.Append("{\"steamid\":").Append(JsonEncodedString(a.SteamId))
                          .Append(",\"note\":").Append(JsonEncodedString(a.Note))
                          .Append(",\"added_at\":").Append(JsonEncodedString(a.AddedAt))
                          .Append(",\"added_by\":").Append(JsonEncodedString(a.AddedBy))
                          .Append('}');
                    }
                    sb.Append("]}");
                    Write(ctx, 200, "application/json", sb.ToString());
                    return;
                }
            case "POST":
                {
                    var body = ReadBody(ctx);
                    if (body is null) return;
                    string? sid; string? note;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        sid = doc.RootElement.TryGetProperty("steamid", out var s) ? s.GetString() : null;
                        note = doc.RootElement.TryGetProperty("note", out var n) ? n.GetString() : "";
                    }
                    catch (JsonException) { Write(ctx, 400, "application/json", "{\"error\":\"invalid json\"}"); return; }
                    var by = ctx.Request.RemoteEndPoint?.Address.ToString() ?? "";
                    if (!_allowlist.TryAdd(sid ?? "", note ?? "", by, out string allowErr))
                    {
                        Write(ctx, 400, "application/json", $"{{\"error\":{JsonEncodedString(allowErr)}}}");
                        return;
                    }
                    Write(ctx, 200, "application/json", "{\"ok\":true}");
                    return;
                }
            default:
                Write(ctx, 405, "application/json", "{\"error\":\"GET or POST\"}");
                return;
        }
    }

    void AllowOne(HttpListenerContext ctx, string steamid)
    {
        steamid = WebUtility.UrlDecode(steamid);
        if (ctx.Request.HttpMethod != "DELETE") { Write(ctx, 405, "application/json", "{\"error\":\"DELETE\"}"); return; }
        if (!_allowlist.Remove(steamid)) { Write(ctx, 404, "application/json", "{\"error\":\"not found\"}"); return; }
        Write(ctx, 200, "application/json", "{\"ok\":true}");
    }

    void SchedulerList(HttpListenerContext ctx)
    {
        switch (ctx.Request.HttpMethod)
        {
            case "GET":
                {
                    var list = _scheduler.All();
                    var sb = new StringBuilder("{\"jobs\":[");
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        var j = list[i];
                        var nx = _scheduler.NextFireFor(j.Id);
                        string nxStr = nx == DateTime.MaxValue ? "" : nx.ToString("o");
                        sb.Append("{\"id\":").Append(JsonEncodedString(j.Id))
                          .Append(",\"schedule\":").Append(JsonEncodedString(j.Schedule))
                          .Append(",\"command\":").Append(JsonEncodedString(j.Command))
                          .Append(",\"enabled\":").Append(j.Enabled ? "true" : "false")
                          .Append(",\"created_at\":").Append(JsonEncodedString(j.CreatedAt))
                          .Append(",\"last_run_at\":").Append(j.LastRunAt is null ? "null" : JsonEncodedString(j.LastRunAt))
                          .Append(",\"next_fire_at\":").Append(JsonEncodedString(nxStr))
                          .Append(",\"run_count\":").Append(j.RunCount)
                          .Append('}');
                    }
                    sb.Append("]}");
                    Write(ctx, 200, "application/json", sb.ToString());
                    return;
                }
            case "POST":
                {
                    var body = ReadBody(ctx);
                    if (body is null) return;
                    string? id; string? schedule; string? command;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        id = doc.RootElement.TryGetProperty("id", out var i) ? i.GetString() : null;
                        schedule = doc.RootElement.TryGetProperty("schedule", out var s) ? s.GetString() : null;
                        command = doc.RootElement.TryGetProperty("command", out var c) ? c.GetString() : null;
                    }
                    catch (JsonException) { Write(ctx, 400, "application/json", "{\"error\":\"invalid json\"}"); return; }
                    if (!_scheduler.TryAdd(id ?? "", schedule ?? "", command ?? "", out string err, out string jobId))
                    {
                        Write(ctx, 400, "application/json", $"{{\"error\":{JsonEncodedString(err)}}}");
                        return;
                    }
                    Write(ctx, 200, "application/json", $"{{\"ok\":true,\"id\":{JsonEncodedString(jobId)}}}");
                    return;
                }
            default:
                Write(ctx, 405, "application/json", "{\"error\":\"GET or POST\"}");
                return;
        }
    }

    void ServerStart(HttpListenerContext ctx)
    {
        if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, "application/json", "{\"error\":\"POST required\"}"); return; }
        bool started = _server.TryStartIfStopped();
        _audit.Record("server_start", new Dictionary<string, object?>
        {
            ["client_ip"] = ctx.Request.RemoteEndPoint?.Address.ToString(),
            ["already_running"] = !started,
        });
        if (!started) { Write(ctx, 409, "application/json", "{\"error\":\"already running\"}"); return; }
        Write(ctx, 200, "application/json", "{\"ok\":true}");
    }

    void ServerStop(HttpListenerContext ctx)
    {
        if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, "application/json", "{\"error\":\"POST required\"}"); return; }
        if (!_server.IsAlive) { Write(ctx, 409, "application/json", "{\"error\":\"already stopped\"}"); return; }
        _audit.Record("server_stop", new Dictionary<string, object?>
        {
            ["client_ip"] = ctx.Request.RemoteEndPoint?.Address.ToString(),
        });
        _server.Stop(TimeSpan.FromSeconds(15));
        Write(ctx, 200, "application/json", "{\"ok\":true}");
    }

    void ServerRestart(HttpListenerContext ctx)
    {
        if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, "application/json", "{\"error\":\"POST required\"}"); return; }
        _audit.Record("server_restart", new Dictionary<string, object?>
        {
            ["client_ip"] = ctx.Request.RemoteEndPoint?.Address.ToString(),
        });
        _server.Restart(TimeSpan.FromSeconds(15));
        Write(ctx, 200, "application/json", "{\"ok\":true}");
    }

    void LogsList(HttpListenerContext ctx)
    {
        if (!_logs.Enabled) { Write(ctx, 404, "application/json", "{\"error\":\"logs-dir not configured\"}"); return; }
        var list = _logs.List();
        var sb = new StringBuilder("{\"root\":");
        sb.Append(JsonEncodedString(_logs.Root ?? ""));
        sb.Append(",\"files\":[");
        for (int i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var f = list[i];
            sb.Append("{\"name\":").Append(JsonEncodedString(f.Name))
              .Append(",\"size\":").Append(f.SizeBytes)
              .Append(",\"modified_at\":\"").Append(f.ModifiedUtc.ToString("o")).Append("\"}");
        }
        sb.Append("]}");
        Write(ctx, 200, "application/json", sb.ToString());
    }

    void LogsTail(HttpListenerContext ctx, string nameSegment)
    {
        if (!_logs.Enabled) { Write(ctx, 404, "application/json", "{\"error\":\"logs-dir not configured\"}"); return; }
        string name = WebUtility.UrlDecode(nameSegment);
        if (!_logs.TryResolve(name, out string fullPath))
        {
            Write(ctx, 404, "application/json", "{\"error\":\"not found\"}");
            return;
        }
        int tail = 500;
        if (int.TryParse(ctx.Request.QueryString["tail"], out int t)) tail = Math.Clamp(t, 1, 10000);
        string body = _logs.TailToString(fullPath, tail);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }

    void SchedulerItem(HttpListenerContext ctx, string rest)
    {
        // /scheduler/<id>          DELETE
        // /scheduler/<id>/enable   POST
        // /scheduler/<id>/disable  POST
        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) { Write(ctx, 404, "application/json", "{\"error\":\"id required\"}"); return; }
        string id = WebUtility.UrlDecode(parts[0]);
        if (parts.Length == 1)
        {
            if (ctx.Request.HttpMethod != "DELETE") { Write(ctx, 405, "application/json", "{\"error\":\"DELETE\"}"); return; }
            if (!_scheduler.Remove(id)) { Write(ctx, 404, "application/json", "{\"error\":\"not found\"}"); return; }
            Write(ctx, 200, "application/json", "{\"ok\":true}");
            return;
        }
        string action = parts[1];
        bool? on = action switch { "enable" => true, "disable" => false, _ => null };
        if (on is null) { Write(ctx, 404, "application/json", "{\"error\":\"unknown action\"}"); return; }
        if (!_scheduler.SetEnabled(id, on.Value)) { Write(ctx, 404, "application/json", "{\"error\":\"not found\"}"); return; }
        Write(ctx, 200, "application/json", "{\"ok\":true}");
    }

    string? ReadBody(HttpListenerContext ctx)
    {
        if (ctx.Request.ContentLength64 > MaxBodyBytes)
        {
            Write(ctx, 413, "application/json", "{\"error\":\"body too large\"}");
            return null;
        }
        var raw = new byte[MaxBodyBytes + 1];
        int total = 0;
        var input = ctx.Request.InputStream;
        while (total <= MaxBodyBytes)
        {
            int n = input.Read(raw, total, raw.Length - total);
            if (n <= 0) break;
            total += n;
        }
        if (total > MaxBodyBytes)
        {
            Write(ctx, 413, "application/json", "{\"error\":\"body too large\"}");
            return null;
        }
        return Encoding.UTF8.GetString(raw, 0, total);
    }

    static string JsonEncodedString(string s) => JsonSerializer.Serialize(s);

    static void Write(HttpListenerContext ctx, int status, string contentType, string body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }
}
