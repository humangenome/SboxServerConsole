using System.Net;
using System.Text.Json;
using Xunit;

namespace SboxServerConsole.Tests;

// Which addresses the two ports answer on. The dashboard and HTTP API can run any
// console command, so they open to other computers only when http-bind says so: a
// missing, empty or misspelled setting leaves them on 127.0.0.1. Until 1.6.4 one
// setting, bind, opened both ports.
public class ListenAddressTests : IDisposable
{
    const string Notice = "The dashboard and HTTP API answer only on 127.0.0.1. Since 1.6.5, bind is for RCON only.";

    readonly Scratch _s = new();

    public void Dispose() => _s.Dispose();

    // ---- the real program, started from a config file ----

    // The shape of every config written before 1.6.5: one address line, and it is "+".
    [Fact]
    public void AConfigWithOnlyBindOpensRconAndLeavesTheWebPartOnThisComputer()
    {
        if (!Configs.CanSpawnShellChild) return;
        using var agent = AgentProcess.Start(_s, ("bind", "+"));
        agent.WaitUntilUp();

        Assert.True(Knock.WebAnswers(IPAddress.Loopback, agent.WebPort), "the web port does not answer on 127.0.0.1");
        Assert.True(Knock.RconLogsIn(IPAddress.Loopback, agent.RconPort, AgentProcess.Password), "RCON does not answer on 127.0.0.1");
        foreach (var other in Knock.OtherAddresses())
        {
            Assert.False(Knock.Accepts(other, agent.WebPort), $"the web port answers on {other}");
            Assert.True(Knock.RconLogsIn(other, agent.RconPort, AgentProcess.Password), $"RCON does not answer on {other}");
        }
        if (Knock.HasIPv6Loopback()) Assert.False(Knock.Accepts(IPAddress.IPv6Loopback, agent.WebPort), "the web port answers on ::1");

        Assert.Contains($"HTTP API: http://127.0.0.1:{agent.WebPort}", agent.Output);
        Assert.Contains(Notice, agent.Output);
    }

    [Fact]
    public void HttpBindOpensTheWebPartAndLeavesRconAlone()
    {
        if (!Configs.CanSpawnShellChild) return;
        using var agent = AgentProcess.Start(_s, ("http-bind", "0.0.0.0"));
        agent.WaitUntilUp();

        Assert.True(Knock.WebAnswers(IPAddress.Loopback, agent.WebPort));
        Assert.True(Knock.RconLogsIn(IPAddress.Loopback, agent.RconPort, AgentProcess.Password));
        foreach (var other in Knock.OtherAddresses())
        {
            Assert.True(Knock.WebAnswers(other, agent.WebPort), $"the web port does not answer on {other}");
            Assert.False(Knock.Accepts(other, agent.RconPort), $"RCON answers on {other}");
        }
        Assert.DoesNotContain(Notice, agent.Output);
    }

    [Theory]
    [InlineData("bind", "127.0.0.1")]  // nothing opened, nothing to explain
    [InlineData("http-bind", "127.0.0.1")]
    public void NoNoticeWhenNobodyIsLeftGuessing(string key, string value)
    {
        if (!Configs.CanSpawnShellChild) return;
        // With http-bind written down, opening RCON was a choice made next to it.
        var settings = new List<(string, object?)> { (key, value) };
        if (key == "http-bind") settings.Add(("bind", "0.0.0.0"));
        using var agent = AgentProcess.Start(_s, settings.ToArray());
        agent.WaitUntilUp();
        Assert.Contains($"HTTP API: http://127.0.0.1:{agent.WebPort}", agent.Output);
        Assert.DoesNotContain(Notice, agent.Output);
    }

    [Fact]
    public void AnAddressThatCannotBeUsedStopsTheAgentAndSaysWhy()
    {
        if (!Configs.CanSpawnShellChild) return;
        using var agent = AgentProcess.Start(_s, ("http-bind", "my-server"));
        Assert.Equal(1, agent.WaitForExit());
        Assert.Contains("http-bind \"my-server\" isn't an address SboxServerConsole can use. Set it to 127.0.0.1", agent.Output);
    }

    // ---- the warning on Linux ----

    [Fact]
    public void OnLinuxAnOpenWebPartIsWarnedAbout()
    {
        if (!Configs.CanSpawnShellChild || !OperatingSystem.IsLinux()) return;
        using var agent = AgentProcess.Start(_s, ("http-bind", "+"));
        agent.WaitUntilUp();
        Assert.Contains("Warning: http-bind is 0.0.0.0, so the dashboard and HTTP API answer other computers. On Linux that isn't safe, even behind a reverse proxy.", agent.Output);
    }

    [Theory]
    [InlineData("http-bind", "192.0.2.10", true)]
    [InlineData("http-bind", "0.0.0.0", true)]
    [InlineData("http-bind", "127.0.0.1", false)]
    [InlineData("http-bind", "127.0.0.2", false)] // also this computer only
    [InlineData("bind", "0.0.0.0", false)]        // RCON is not HttpListener
    public void TheWarningIsForLinuxAndForAddressesOthersCanReach(string key, string value, bool warned)
    {
        var cfg = Configs.Parse(_s.Dir, "--" + key, value);
        Assert.Equal(warned && OperatingSystem.IsLinux(), cfg.Warnings.Any(w => w.StartsWith($"http-bind is {value}, so the dashboard")));
    }

    // ---- every value, on the real listeners ----

    [Theory]
    [InlineData("+")]
    [InlineData("*")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("my-server")]
    public void NoValueOfBindOpensTheWebPart(string bind)
    {
        using var h = ApiHost.Create("--bind", bind);
        Assert.True(Knock.WebAnswers(IPAddress.Loopback, h.Config.ListenPort));
        Assert.All(Knock.OtherAddresses(), a => Assert.False(Knock.Accepts(a, h.Config.ListenPort), $"answers on {a}"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")] // 127.0.0.1 by definition, whatever this computer's hosts file says
    public void ThisComputerOnlyMeansIPv4LoopbackOnly(string value)
    {
        using var h = ApiHost.Create("--http-bind", value, "--bind", "0.0.0.0");
        Assert.True(Knock.WebAnswers(IPAddress.Loopback, h.Config.ListenPort));
        Assert.All(Knock.OtherAddresses(), a => Assert.False(Knock.Accepts(a, h.Config.ListenPort), $"answers on {a}"));
        if (Knock.HasIPv6Loopback()) Assert.False(Knock.Accepts(IPAddress.IPv6Loopback, h.Config.ListenPort));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("*")]
    [InlineData("+")]
    public void EverySpellingOfEveryAddressOpensTheWebPart(string value)
    {
        using var h = ApiHost.Create("--http-bind", value);
        Assert.True(Knock.WebAnswers(IPAddress.Loopback, h.Config.ListenPort));
        Assert.All(Knock.OtherAddresses(), a => Assert.True(Knock.WebAnswers(a, h.Config.ListenPort), $"does not answer on {a}"));
    }

    [Fact]
    public void OneAddressMeansThatAddressOnly()
    {
        var one = Knock.OtherAddresses()[0];
        using var h = ApiHost.Create("--http-bind", one.ToString());
        Assert.True(Knock.WebAnswers(one, h.Config.ListenPort));
        Assert.False(Knock.Accepts(IPAddress.Loopback, h.Config.ListenPort));
    }

    // ---- values that are refused ----

    [Theory]
    [InlineData("::1")]                // no IPv6: HttpListener can't listen on it on Linux
    [InlineData("0")]                  // reads as 0.0.0.0
    [InlineData("127.1")]
    [InlineData("127.0.0.01")]
    [InlineData("256.0.0.1")]
    [InlineData("::")]
    [InlineData("[::]")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("fe80::1%1")]
    [InlineData("true")]
    [InlineData("example.com")]
    [InlineData("http://127.0.0.1")]
    [InlineData("127.0.0.1:27019")]
    [InlineData("127.0.0.1,0.0.0.0")]
    public void AnythingElseIsRefused(string value)
    {
        var (config, said) = ParseFile($"{{\"http-bind\":{JsonSerializer.Serialize(value)}}}");
        Assert.Null(config);
        Assert.Contains($"http-bind \"{value}\" isn't an address", said);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[\"127.0.0.1\"]")]
    [InlineData("0")]
    public void AJsonValueThatIsNotTextIsRefused(string json)
    {
        var (config, said) = ParseFile($"{{\"http-bind\":{json}}}");
        Assert.Null(config);
        Assert.Contains("isn't an address SboxServerConsole can use", said);
    }

    [Fact]
    public void AMisspelledSettingIsReportedAndOpensNothing()
    {
        using var h = ApiHost.Create("--http_bind", "0.0.0.0");
        Assert.Contains(h.Config.Warnings, w => w.Contains("http_bind"));
        Assert.All(Knock.OtherAddresses(), a => Assert.False(Knock.Accepts(a, h.Config.ListenPort), $"answers on {a}"));
    }

    [Theory]
    [InlineData("my-server", true)]
    [InlineData("localhost", false)]
    [InlineData("0.0.0.0", false)]
    public void ABindThatIsNotAnAddressIsReported(string bind, bool reported)
    {
        var cfg = Configs.Parse(_s.Dir, "--bind", bind);
        Assert.Equal(reported, cfg.Warnings.Any(w => w.StartsWith($"bind \"{bind}\" isn't an IP address, so RCON answers only on 127.0.0.1.")));
    }

    (CliConfig? Config, string Said) ParseFile(string json)
    {
        var path = _s.File("config.json");
        File.WriteAllText(path, json);
        var before = Console.Error;
        var said = new StringWriter();
        Console.SetError(said);
        try
        {
            return (CliConfig.Parse(new[]
            {
                "--config-file", path, "--exe", Configs.InertExe, "--game-dir", _s.Dir, "--child-args", "+port 27015",
            }), said.ToString());
        }
        finally { Console.SetError(before); }
    }
}
