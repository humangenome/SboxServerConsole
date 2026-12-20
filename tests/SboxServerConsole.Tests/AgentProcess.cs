using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace SboxServerConsole.Tests;

// The real agent program, started from a config file the way people run it, with a
// shell script standing in for the game server. Linux and macOS only.
sealed class AgentProcess : IDisposable
{
    readonly Process _process;
    readonly List<string> _output = new();

    public int WebPort { get; }
    public int RconPort { get; }

    public const string Password = "test-password";

    AgentProcess(Process process, int webPort, int rconPort)
    {
        _process = process;
        WebPort = webPort;
        RconPort = rconPort;
    }

    // `settings` is added to the paths, ports and password every config file has. Only
    // what is in `settings` can say anything about addresses.
    public static AgentProcess Start(Scratch scratch, params (string Key, object? Value)[] settings)
    {
        string bin = Path.Combine(AppContext.BaseDirectory, "SboxServerConsole");
        Assert.True(File.Exists(bin), $"agent binary not found at {bin}");

        var stub = scratch.File("server.sh");
        File.WriteAllText(stub, "#!/bin/sh\ncr=$(printf '\\r')\nwhile IFS= read -r line; do\n  line=${line%$cr}\n  [ \"$line\" = quit ] && exit 0\ndone\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        int webPort = Ports.Free(), rconPort = Ports.Free();
        var config = new Dictionary<string, object?>
        {
            ["exe"] = stub,
            ["game-dir"] = scratch.Dir,
            ["child-args"] = "",
            ["child-port"] = 27015,
            ["listen-port"] = webPort,
            ["rcon-port"] = rconPort,
            ["query-poll-sec"] = 0,
            ["rcon-password"] = Password,
            ["shutdown-command"] = "quit",
        };
        foreach (var (key, value) in settings) config[key] = value;
        var configPath = scratch.File("agent.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(config));

        var process = new Process
        {
            StartInfo = new ProcessStartInfo(bin)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "--config-file", configPath },
            },
        };
        var agent = new AgentProcess(process, webPort, rconPort);
        process.OutputDataReceived += (_, e) => agent.Keep(e.Data);
        process.ErrorDataReceived += (_, e) => agent.Keep(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return agent;
    }

    void Keep(string? line)
    {
        if (line is null) return;
        lock (_output) _output.Add(line);
    }

    public string Output { get { lock (_output) return string.Join("\n", _output); } }

    // The last startup line is written after both listeners are up.
    public void WaitUntilUp()
        => Assert.True(Wait.For(() => Output.Contains("Source RCON: TCP port"), timeoutMs: 20000), "the agent did not come up:\n" + Output);

    public int WaitForExit(int timeoutMs = 20000)
    {
        Assert.True(_process.WaitForExit(timeoutMs), "the agent did not exit:\n" + Output);
        _process.WaitForExit(); // drains the output that is still on its way
        return _process.ExitCode;
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                using var kill = Process.Start("kill", new[] { "-s", "TERM", _process.Id.ToString() });
                kill.WaitForExit(5000);
                if (!_process.WaitForExit(15000)) _process.Kill(entireProcessTree: true);
            }
        }
        catch { }
        _process.Dispose();
    }
}

// Asks an address from the outside, the way another program would.
static class Knock
{
    // This computer's addresses other than 127.0.0.1. Linux answers on all of 127.0.0.0/8,
    // so there is always one to ask, also on a machine without a network.
    public static IReadOnlyList<IPAddress> OtherAddresses()
    {
        var found = NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Distinct()
            .ToList();
        if (OperatingSystem.IsLinux()) found.Add(IPAddress.Parse("127.0.0.2"));
        Assert.NotEmpty(found);
        return found;
    }

    public static bool HasIPv6Loopback()
    {
        try
        {
            var l = new TcpListener(IPAddress.IPv6Loopback, 0);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    // True when anything at all accepts a connection there.
    public static bool Accepts(IPAddress address, int port)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try { return socket.ConnectAsync(new IPEndPoint(address, port)).Wait(3000); }
        catch (AggregateException) { return false; }
    }

    public static bool WebAnswers(IPAddress address, int port)
    {
        if (!Accepts(address, port)) return false;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
        using var resp = client.GetAsync($"http://{host}:{port}/health").GetAwaiter().GetResult();
        return resp.StatusCode == HttpStatusCode.OK;
    }

    // The whole answer to one request written by hand, so the Host header can claim anything.
    public static string RawWeb(IPAddress address, int port, string method, string path, string hostHeader, string password)
    {
        using var client = new TcpClient(address.AddressFamily) { ReceiveTimeout = 10000 };
        client.Connect(address, port);
        var net = client.GetStream();
        string body = method == "POST" ? "{\"cmd\":\"status\"}" : "";
        net.Write(Encoding.ASCII.GetBytes(
            $"{method} {path} HTTP/1.1\r\nHost: {hostHeader}\r\nX-RCON-Password: {password}\r\n"
            + $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
        using var answer = new StreamReader(net, Encoding.UTF8);
        return answer.ReadToEnd();
    }

    public static bool RconLogsIn(IPAddress address, int port, string password)
    {
        if (!Accepts(address, port)) return false;
        using var client = new TcpClient(address.AddressFamily) { ReceiveTimeout = 10000 };
        client.Connect(address, port);
        var net = client.GetStream();
        RconWire.Send(net, 7, RconWire.Auth, password);
        while (RconWire.TryRead(net, out int id, out int type, out _))
            if (type == RconWire.AuthResponse) return id == 7;
        return false;
    }
}
