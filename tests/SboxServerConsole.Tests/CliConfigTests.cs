using Xunit;

namespace SboxServerConsole.Tests;

// Port derivation is the piece every deployment depends on: an installer passes
// --child-args and expects the HTTP and RCON ports to land at +4 and +5.
public class CliConfigTests
{
    [Fact]
    public void PortsDeriveFromTheChildPort()
    {
        using var s = new Scratch();
        var cfg = CliConfig.Parse(new[]
        {
            "--exe", Configs.InertExe,
            "--game-dir", s.Dir,
            "--child-args", "+port 13600 +net_query_port 13601",
        });
        Assert.NotNull(cfg);
        Assert.Equal(13600, cfg!.ChildPort);
        Assert.Equal(13601, cfg.QueryPort);
        Assert.Equal(13604, cfg.ListenPort);
        Assert.Equal(13605, cfg.RconPort);
    }

    [Fact]
    public void QueryPortFallsBackToTheEngineDefault()
    {
        // Without +net_query_port the s&box server answers A2S on 27016 whatever +port
        // is (Networking.QueryPort; measured on build 26.10.02). Polling the game port
        // got no answer at all.
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir, "--child-args", "+port 13600");
        Assert.Equal(27016, cfg.QueryPort);
    }

    [Fact]
    public void UnknownSettingsAreReported()
    {
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir, "--rcon-pasword", "secret");
        Assert.Contains(cfg.Warnings, w => w.Contains("rcon-pasword"));
        Assert.Contains(cfg.Warnings, w => w.Contains("rcon-password is empty"));
    }

    // Read from the example files themselves, so changing the password there can't leave the check behind.
    [Theory]
    [InlineData("examples.config.example.json")]
    [InlineData("examples.config.linux.example.json")]
    public void TheExamplePasswordIsWarnedAbout(string example)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(Res.Read(example));
        var password = doc.RootElement.GetProperty("rcon-password").GetString()!;
        using var s = new Scratch();
        const string warning = "rcon-password is still the one from the example config";
        Assert.Contains(Configs.Parse(s.Dir, "--rcon-password", password).Warnings, w => w.StartsWith(warning));
        Assert.DoesNotContain(Configs.Parse(s.Dir, "--rcon-password", password + "2").Warnings, w => w.StartsWith(warning));
        Assert.DoesNotContain(Configs.Parse(s.Dir).Warnings, w => w.StartsWith(warning));
    }

    [Fact]
    public void KnownSettingsRaiseNoUnknownWarning()
    {
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir, "--rcon-password", "x", "--shutdown-command", "quit", "--rcon-disabled");
        Assert.DoesNotContain(cfg.Warnings, w => w.Contains("doesn't know it"));
    }

    [Fact]
    public void ABrokenRegexIsReported()
    {
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir, "--connect-regex", "(unclosed");
        Assert.Contains(cfg.Warnings, w => w.StartsWith("connect-regex is not a valid regex"));
    }

    [Fact]
    public void ExplicitPortsWinOverDerivedOnes()
    {
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir,
            "--child-args", "+port 13600",
            "--listen-port", "9001",
            "--rcon-port", "9002",
            "--query-port", "9003");
        Assert.Equal(9001, cfg.ListenPort);
        Assert.Equal(9002, cfg.RconPort);
        Assert.Equal(9003, cfg.QueryPort);
    }

    [Fact]
    public void ChildPortMustBeKnowable()
    {
        using var s = new Scratch();
        Assert.Null(CliConfig.Parse(new[]
        {
            "--exe", Configs.InertExe,
            "--game-dir", s.Dir,
            "--child-args", "+hostname \"no port here\"",
        }));

        var cfg = CliConfig.Parse(new[]
        {
            "--exe", Configs.InertExe,
            "--game-dir", s.Dir,
            "--child-args", "+hostname \"no port here\"",
            "--child-port", "13600",
        });
        Assert.NotNull(cfg);
        Assert.Equal(13604, cfg!.ListenPort);
    }

    [Fact]
    public void RequiredArgsAreEnforced()
    {
        using var s = new Scratch();
        Assert.Null(CliConfig.Parse(Array.Empty<string>()));
        Assert.Null(CliConfig.Parse(new[] { "--game-dir", s.Dir }));
        Assert.Null(CliConfig.Parse(new[] { "--exe", Configs.InertExe }));
        Assert.Null(CliConfig.Parse(new[] { "--exe", Path.Combine(s.Dir, "nope.exe"), "--game-dir", s.Dir }));
        Assert.Null(CliConfig.Parse(new[] { "--exe", Configs.InertExe, "--game-dir", Path.Combine(s.Dir, "nope") }));
        Assert.Null(CliConfig.Parse(new[] { "--exe", Configs.InertExe, "--game-dir", s.Dir, "--child-port" })); // missing value
        Assert.Null(CliConfig.Parse(new[] { "positional", "--exe", Configs.InertExe }));                        // stray arg
        Assert.Null(CliConfig.Parse(new[] { "--help" }));
    }

    [Fact]
    public void NumericOptionsAreClamped()
    {
        using var s = new Scratch();
        Assert.Equal(10, Configs.Parse(s.Dir, "--buffer-size", "1").BufferSize);
        Assert.Equal(10000, Configs.Parse(s.Dir, "--buffer-size", "999999").BufferSize);
        Assert.Equal(500, Configs.Parse(s.Dir, "--buffer-size", "not-a-number").BufferSize);
        Assert.Equal(3600, Configs.Parse(s.Dir, "--query-poll-sec", "99999").QueryPollSeconds);
        Assert.Equal(1, Configs.Parse(s.Dir, "--restart-backoff-sec", "0").RestartBackoffSeconds);
        Assert.Equal(100, Configs.Parse(s.Dir, "--restart-max-attempts", "1000").RestartMaxAttempts);
        Assert.Equal(60, Configs.Parse(s.Dir, "--restart-window-sec", "1").RestartWindowSeconds);
    }

    [Fact]
    public void BareFlagsNeedNoValue()
    {
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir, "--dashboard-disabled", "--no-auto-restart", "--rcon-disabled");
        Assert.False(cfg.DashboardEnabled);
        Assert.False(cfg.AutoRestart);
        Assert.True(cfg.RconDisabled);

        var defaults = Configs.Parse(s.Dir);
        Assert.True(defaults.DashboardEnabled);
        Assert.True(defaults.AutoRestart);
        Assert.False(defaults.RconDisabled);
    }

    [Fact]
    public void DefaultsMatchTheDocumentedOnes()
    {
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir);
        Assert.Equal("127.0.0.1", cfg.BindAddress);
        Assert.Equal(500, cfg.BufferSize);
        Assert.Equal("quit", cfg.ShutdownCommand);
        Assert.Equal("kick {steamid}", cfg.KickCommandTemplate);
        Assert.Equal(5, cfg.RestartBackoffSeconds);
        Assert.Equal(5, cfg.RestartMaxAttempts);
        Assert.Equal(600, cfg.RestartWindowSeconds);
        Assert.Equal("", cfg.RconPassword);
        Assert.Equal("", cfg.LogsDir);
    }

    [Fact]
    public void LaterFlagsOverrideEarlierOnes()
    {
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir, "--bind", "0.0.0.0", "--bind", "127.0.0.1");
        Assert.Equal("127.0.0.1", cfg.BindAddress);
    }

    [Fact]
    public void AnEmptyConnectRegexMeansTheDefault()
    {
        using var s = new Scratch();
        var cfg = Configs.Parse(s.Dir, "--connect-regex", "", "--disconnect-regex", " ");
        Assert.Equal(CliConfig.DefaultConnectLineRegex, cfg.ConnectLineRegex);
        Assert.Equal(CliConfig.DefaultDisconnectLineRegex, cfg.DisconnectLineRegex);
    }

    [Fact]
    public void MaxPlayersIsOffByDefaultAndClamped()
    {
        using var s = new Scratch();
        Assert.Equal(0, Configs.Parse(s.Dir).MaxPlayers);
        Assert.Equal(10, Configs.Parse(s.Dir, "--max-players", "10").MaxPlayers);
        Assert.Equal(0, Configs.Parse(s.Dir, "--max-players", "-3").MaxPlayers);
        Assert.Equal(0, Configs.Parse(s.Dir, "--max-players", "ten").MaxPlayers);
        Assert.Equal(10000, Configs.Parse(s.Dir, "--max-players", "999999").MaxPlayers);
        Assert.DoesNotContain(Configs.Parse(s.Dir, "--max-players", "10").Warnings, w => w.Contains("doesn't know it"));
    }
}
