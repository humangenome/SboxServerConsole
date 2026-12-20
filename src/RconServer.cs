using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SboxServerConsole;

// Source RCON-compatible TCP listener. Speaks the Valve binary protocol so
// every existing RCON tool (mcrcon, BattleMetrics, GameDig, RustyConnector,
// Pterodactyl, ...) can connect with zero changes. Bridges directly to
// ServerProcess.TrySendCommand and harvests the per-call output window the
// same way HTTP /execute?collect=1 does.
//
// Protocol (little-endian):
//   int32 size  (length of remainder, = 4 + 4 + body + 1 + 1)
//   int32 id    (client-chosen, mirrored in response)
//   int32 type  (3=auth req, 2=auth resp / exec req, 0=response value)
//   bytes body  (NUL-terminated)
//   byte  pad   (NUL — second terminator)
//
// Auth: client sends type=3 with password body; server replies empty
// SERVERDATA_RESPONSE_VALUE (mcrcon expects this), then SERVERDATA_AUTH_RESPONSE
// with id mirrored on success or id=-1 on failure.
//
// Exec: client sends type=2 with command body; server collects output for
// ResponseCollectMs and returns as a single SERVERDATA_RESPONSE_VALUE.
// Body is split into multiple response packets if the output exceeds
// MaxBodyBytes.
public sealed class RconServer : IDisposable
{
    const int MaxBodyBytes = 4096;
    const int ResponseCollectMs = 250;
    const int MaxConcurrentClients = 8;
    const int IdleTimeoutMs = 600_000;
    // A client that has not authenticated gets a short leash, so a handful of idle
    // connections cannot hold every slot for ten minutes.
    const int AuthTimeoutMs = 10_000;
    static readonly TimeSpan AcceptCancelPoll = TimeSpan.FromMilliseconds(200);

    const int SERVERDATA_RESPONSE_VALUE = 0;
    const int SERVERDATA_AUTH_RESPONSE = 2;
    const int SERVERDATA_EXECCOMMAND = 2;
    const int SERVERDATA_AUTH = 3;

    readonly CliConfig _cfg;
    readonly ServerProcess _server;
    readonly MessageBuffer _buffer;
    readonly AuditLog _audit;
    readonly TcpListener _listener;
    readonly AuthThrottle _throttle;
    readonly CancellationTokenSource _cts = new();
    readonly object _execLock = new();
    int _activeClients;
    Thread? _acceptThread;

    public RconServer(CliConfig cfg, ServerProcess server, MessageBuffer buffer, AuditLog audit, AuthThrottle? throttle = null)
    {
        _throttle = throttle ?? new AuthThrottle();
        _cfg = cfg;
        _server = server;
        _buffer = buffer;
        _audit = audit;
        IPAddress addr = ResolveBind(cfg.BindAddress);
        _listener = new TcpListener(addr, cfg.RconPort);
    }

    internal static IPAddress ResolveBind(string? s) => s switch
    {
        null or "" => IPAddress.Loopback,
        "0.0.0.0" or "*" or "+" => IPAddress.Any,
        _ => IPAddress.TryParse(s, out var ip) ? ip : IPAddress.Loopback,
    };

    public bool Enabled => !_cfg.RconDisabled && !string.IsNullOrEmpty(_cfg.RconPassword) && _cfg.RconPort > 0;

    public void Start()
    {
        if (!Enabled) return;
        _listener.Start();
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "rcon-accept" };
        _acceptThread.Start();
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _acceptThread?.Join(2000); } catch { }
    }

    void AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (!_listener.Pending())
                {
                    Thread.Sleep(AcceptCancelPoll);
                    continue;
                }
                var client = _listener.AcceptTcpClient();
                if (_throttle.IsLockedOut((client.Client.RemoteEndPoint as IPEndPoint)?.Address))
                {
                    try { client.Close(); } catch { }
                    continue;
                }
                if (Interlocked.Increment(ref _activeClients) > MaxConcurrentClients)
                {
                    Interlocked.Decrement(ref _activeClients);
                    try { client.Close(); } catch { }
                    continue;
                }
                ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested)
                    _buffer.Append("system", $"rcon accept error: {ex.Message}");
            }
        }
    }

    void HandleClient(TcpClient client)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var remoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
        try
        {
            client.NoDelay = true;
            client.ReceiveTimeout = AuthTimeoutMs;
            client.SendTimeout = 5000;
            using var net = client.GetStream();
            bool authed = false;
            while (!_cts.IsCancellationRequested)
            {
                if (!TryReadPacket(net, out int id, out int type, out string body))
                    break;
                if (!authed)
                {
                    if (type != SERVERDATA_AUTH)
                    {
                        SendPacket(net, -1, SERVERDATA_AUTH_RESPONSE, "");
                        break;
                    }
                    bool ok = PasswordCheck.Matches(body, _cfg.RconPassword);
                    if (ok) _throttle.RecordSuccess(remoteAddress);
                    else if (_throttle.RecordFailure(remoteAddress))
                        _buffer.Append("system", $"rcon: {remoteAddress} locked out for {AuthThrottle.Lockout.TotalMinutes:0} minutes after {AuthThrottle.MaxFailures} wrong passwords");
                    if (_throttle.TakeNotice() is { } tableNotice) _buffer.Append("system", "rcon: " + tableNotice);
                    // mcrcon expects the empty mirror RESPONSE_VALUE before AUTH_RESPONSE.
                    SendPacket(net, id, SERVERDATA_RESPONSE_VALUE, "");
                    SendPacket(net, ok ? id : -1, SERVERDATA_AUTH_RESPONSE, "");
                    _audit.Record("rcon_auth", new Dictionary<string, object?>
                    {
                        ["client"] = remote,
                        ["success"] = ok,
                    });
                    if (!ok) break;
                    authed = true;
                    client.ReceiveTimeout = IdleTimeoutMs;
                    continue;
                }
                if (type != SERVERDATA_EXECCOMMAND)
                {
                    SendPacket(net, id, SERVERDATA_RESPONSE_VALUE, "");
                    continue;
                }
                if (string.IsNullOrEmpty(body))
                {
                    SendPacket(net, id, SERVERDATA_RESPONSE_VALUE, "");
                    continue;
                }
                if (!ServerProcess.IsSendableCommand(body))
                {
                    SendPacket(net, id, SERVERDATA_RESPONSE_VALUE, "command may not contain line breaks or control characters");
                    continue;
                }
                // One command window at a time across RCON clients: the reply is whatever the
                // server printed in the window, so two overlapping windows would each carry
                // the other client's output.
                bool sent;
                string reply;
                lock (_execLock)
                {
                    long preSeq = _buffer.LastSeq;
                    sent = _server.TrySendCommand(body);
                    reply = "";
                    if (sent)
                    {
                        Thread.Sleep(ResponseCollectMs);
                        var sb = new StringBuilder();
                        foreach (var e in _buffer.SinceSeq(preSeq))
                        {
                            if (e.Stream == "input") continue;
                            sb.Append(e.Line).Append('\n');
                        }
                        reply = sb.ToString();
                    }
                }
                _audit.Record("rcon_execute", new Dictionary<string, object?>
                {
                    ["client"] = remote,
                    ["cmd"] = body,
                    ["success"] = sent,
                });
                if (!sent)
                {
                    SendPacket(net, id, SERVERDATA_RESPONSE_VALUE, "The server isn't running.");
                    continue;
                }
                SendBodyChunked(net, id, reply);
            }
        }
        catch (IOException)
        {
            // Idle or unauthenticated timeout, or the client hung up. Internet scanners
            // do this all day on a public port; it is not worth a console line.
        }
        catch (Exception ex)
        {
            _buffer.Append("system", $"rcon client {remote} error: {ex.Message}");
        }
        finally
        {
            try { client.Close(); } catch { }
            Interlocked.Decrement(ref _activeClients);
        }
    }

    void SendBodyChunked(NetworkStream net, int id, string body)
    {
        if (string.IsNullOrEmpty(body))
        {
            SendPacket(net, id, SERVERDATA_RESPONSE_VALUE, "");
            return;
        }
        foreach (var chunk in SplitUtf8(body, MaxBodyBytes))
            SendPacket(net, id, SERVERDATA_RESPONSE_VALUE, chunk);
    }

    // Splits text into pieces of at most maxBytes UTF-8 bytes without cutting a character
    // in two (a cut at a fixed byte offset turned an accented or emoji name in a long
    // status into replacement characters).
    internal static List<string> SplitUtf8(string text, int maxBytes)
    {
        var parts = new List<string>();
        var bytes = Encoding.UTF8.GetBytes(text);
        int o = 0;
        while (o < bytes.Length)
        {
            int len = Math.Min(maxBytes, bytes.Length - o);
            if (o + len < bytes.Length)
            {
                // Step back off continuation bytes (10xxxxxx) to the start of a character.
                int cut = o + len;
                while (cut > o && (bytes[cut] & 0xC0) == 0x80) cut--;
                if (cut > o) len = cut - o;
            }
            parts.Add(Encoding.UTF8.GetString(bytes, o, len));
            o += len;
        }
        return parts;
    }

    static bool TryReadPacket(NetworkStream net, out int id, out int type, out string body)
    {
        id = 0; type = 0; body = "";
        var hdr = new byte[4];
        if (!ReadExact(net, hdr, 0, 4)) return false;
        int size = BitConverter.ToInt32(hdr, 0);
        if (size < 10 || size > MaxBodyBytes + 32) return false;
        var buf = new byte[size];
        if (!ReadExact(net, buf, 0, size)) return false;
        id = BitConverter.ToInt32(buf, 0);
        type = BitConverter.ToInt32(buf, 4);
        int bodyEnd = 8;
        while (bodyEnd < buf.Length && buf[bodyEnd] != 0) bodyEnd++;
        body = Encoding.UTF8.GetString(buf, 8, bodyEnd - 8);
        return true;
    }

    static bool ReadExact(NetworkStream net, byte[] dst, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = net.Read(dst, offset + total, count - total);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }

    static void SendPacket(NetworkStream net, int id, int type, string body)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        int size = 4 + 4 + bodyBytes.Length + 2;
        var pkt = new byte[4 + size];
        Buffer.BlockCopy(BitConverter.GetBytes(size), 0, pkt, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(id), 0, pkt, 4, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(type), 0, pkt, 8, 4);
        if (bodyBytes.Length > 0) Buffer.BlockCopy(bodyBytes, 0, pkt, 12, bodyBytes.Length);
        // Last two bytes already 0 (NUL body terminator + NUL pad).
        net.Write(pkt, 0, pkt.Length);
        net.Flush();
    }
}
