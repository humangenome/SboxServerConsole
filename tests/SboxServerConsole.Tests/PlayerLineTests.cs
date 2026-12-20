using System.Text.Json;
using Xunit;

namespace SboxServerConsole.Tests;

// Join and leave detection, including player names chosen to fool it. Line shapes
// come from the engine source (NetworkSystem.Handshake.cs, NetworkSystem.Connections.cs).
public class PlayerLineTests : IDisposable
{
    const string Real = "76561198000000001";
    const string Victim = "76561198000000002";

    readonly Scratch _s = new();
    readonly CliConfig _cfg;
    readonly PlayerLineParser _p;

    public PlayerLineTests()
    {
        _cfg = Configs.Parse(_s.Dir, "--audit-log", _s.File("audit.jsonl"));
        _p = new PlayerLineParser(_cfg);
    }

    public void Dispose() => _s.Dispose();

    [Fact]
    public void ANameWithSpacesIsCapturedWhole()
    {
        var r = _p.Classify($"01:20:36 Generic  Joe The Builder [{Real}] is connecting");
        Assert.Equal(PlayerLineParser.Kind.Join, r.Kind);
        Assert.Equal(Real, r.SteamId);
        Assert.Equal("Joe The Builder", r.Name);
    }

    [Fact]
    public void WithoutTheTimePrefixTheLastWordIsTheName()
    {
        var r = _p.Classify($"Joe [{Real}] is connecting");
        Assert.Equal(PlayerLineParser.Kind.Join, r.Kind);
        Assert.Equal("Joe", r.Name);
        Assert.False(r.Trusted);
    }

    [Fact]
    public void TheEnginesOwnJoinLineIsTrusted()
    {
        var r = _p.Classify($"01:20:36 Generic  Joe The Builder [{Real}] is connecting");
        Assert.True(r.Trusted);
        // sbox pads its output lines.
        Assert.True(_p.Classify($"01:20:36 Generic  Joe [{Real}] is connecting                 ").Trusted);
    }

    // What a dedicated server logs for chat: "<name>: <message>". The message is the player's own text.
    [Theory]
    [InlineData("01:20:36 Generic  Joe: x [76561198000000002] is connecting")]
    [InlineData("01:20:36 Generic  Joe: [76561198000000002] is connecting")]
    [InlineData("01:20:36 Generic  Joe: 01:20:36 Generic  x [76561198000000002] is connecting")]
    [InlineData("01:20:36 Generic  Server: x [76561198000000002] is connecting")]
    public void AChatLineShapedLikeAJoinIsNotTrusted(string line)
    {
        var r = _p.Classify(line);
        Assert.Equal(PlayerLineParser.Kind.Join, r.Kind);
        Assert.False(r.Trusted);
    }

    [Theory]
    [InlineData("01:20:36 Generic  Joe: x [76561198000000002] disconnected")]
    [InlineData("01:20:36 Generic  Joe: [76561198000000002] disconnected")]
    [InlineData("01:20:36 Generic  Joe: SteamIdSocket - steamid:1: Disconnection (76561198000000002)")]
    [InlineData("> x [76561198000000002] disconnected")]
    public void AChatLineOrEchoShapedLikeALeaveIsIgnored(string line)
    {
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify(line).Kind);
    }

    // What the console echoes when a command is typed; seen on a real server.
    [Fact]
    public void ATypedCommandEchoIsNotTrusted()
    {
        Assert.False(_p.Classify($"> LabStandIn [{Victim}] is connecting").Trusted);
    }

    // A display name is the player's own text too, printed by every line that names them.
    [Fact]
    public void ANameHoldingAJoinIsNotAJoinInTheirChat()
    {
        var r = _p.Classify($"01:20:36 Generic  a [{Victim}] is connecting: hello");
        Assert.False(r.Kind == PlayerLineParser.Kind.Join && r.Trusted);
    }

    [Fact]
    public void ANameHoldingAJoinIsNotAJoinInAKickNotice()
    {
        var r = _p.Classify($"01:20:36 Generic  Kicked a [{Victim}] is connecting [{Real}] - bad password");
        Assert.False(r.Kind == PlayerLineParser.Kind.Join && r.Trusted);
    }

    [Fact]
    public void ANameHoldingALeaveIsNotALeaveInTheirChat()
    {
        Assert.NotEqual(PlayerLineParser.Kind.Leave, _p.Classify($"01:20:36 Generic  a [{Victim}] disconnected: hello").Kind);
    }

    [Fact]
    public void ANameHoldingAJoinStillJoinsAsThemselves()
    {
        var r = _p.Classify($"01:20:36 Generic  a [{Victim}] is connecting [{Real}] is connecting");
        Assert.Equal(PlayerLineParser.Kind.Join, r.Kind);
        Assert.Equal(Real, r.SteamId);
        Assert.True(r.Trusted);
    }

    [Fact]
    public void ANameHoldingALeaveStillLeavesAsThemselves()
    {
        var r = _p.Classify($"01:20:36 Generic  a [{Victim}] disconnected [{Real}] disconnected");
        Assert.Equal(PlayerLineParser.Kind.Leave, r.Kind);
        Assert.Equal(Real, r.SteamId);
    }

    // The console redraw can split a log line after its prefix; seen on a real server.
    [Fact]
    public void AJoinSplitAfterItsPrefixIsTrustedAndKeepsTheWholeName()
    {
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify("01:20:36 Generic").Kind);
        var r = _p.Classify($" Joe The Builder [{Real}] is connecting");
        Assert.Equal(PlayerLineParser.Kind.Join, r.Kind);
        Assert.True(r.Trusted);
        Assert.Equal("Joe The Builder", r.Name);
    }

    [Fact]
    public void ASplitOnlyCoversTheVeryNextLine()
    {
        _p.Classify("01:20:36 Generic");
        _p.Classify("something else");
        Assert.False(_p.Classify($"Joe [{Real}] is connecting").Trusted);
    }

    [Fact]
    public void AChatLineSplitAfterItsPrefixIsStillNotTrusted()
    {
        _p.Classify("01:20:36 Generic");
        Assert.False(_p.Classify($"Joe: x [{Victim}] is connecting").Trusted);
    }

    [Fact]
    public void ACustomRegexIsTakenAtItsWord()
    {
        var p = new PlayerLineParser(Configs.Parse(_s.Dir, "--connect-regex", @"(?<steamid>\d{17}) joined", "--disconnect-regex", @"(?<steamid>\d{17}) left: \w+"));
        Assert.True(p.Classify($"{Real} joined").Trusted);
        Assert.Equal(PlayerLineParser.Kind.Leave, p.Classify($"Joe: {Real} left: bye").Kind);
    }

    [Fact]
    public void ANameCannotSmuggleInAnotherSteamIdOnJoin()
    {
        var r = _p.Classify($"01:20:36 Generic  Bob [{Victim}] is connecting [{Real}] is connecting");
        Assert.Equal(PlayerLineParser.Kind.Join, r.Kind);
        Assert.Equal(Real, r.SteamId);
    }

    [Fact]
    public void ANameCannotTurnAJoinIntoALeave()
    {
        var r = _p.Classify($"01:20:36 Generic  Bob [{Victim}] disconnected [{Real}] is connecting");
        Assert.Equal(PlayerLineParser.Kind.Join, r.Kind);
        Assert.Equal(Real, r.SteamId);
    }

    [Fact]
    public void ANameCannotTurnALeaveIntoAJoin()
    {
        var r = _p.Classify($"01:20:36 Generic  Bob [{Victim}] is connecting [{Real}] disconnected");
        Assert.Equal(PlayerLineParser.Kind.Leave, r.Kind);
        Assert.Equal(Real, r.SteamId);
    }

    [Fact]
    public void TheCurrentDisconnectLineMatches()
    {
        var r = _p.Classify($"01:25:00 Generic  Joe [{Real}] disconnected");
        Assert.Equal(PlayerLineParser.Kind.Leave, r.Kind);
        Assert.Equal(Real, r.SteamId);
    }

    // ---- leave lines that go on after "disconnected" (s&box 26.12.17, NetworkSystem.Connections.cs) ----

    void Join(string name, string id)
        => Assert.Equal(PlayerLineParser.Kind.Join, _p.Classify($"01:20:36 Generic  {name} [{id}] is connecting").Kind);

    [Theory]
    [InlineData("disconnected: Connection dropped")]
    [InlineData("disconnected: closed by us, Kicked from server. Server is full.")]
    [InlineData("disconnected: ")]
    [InlineData("disconnected while joining: Timed out attempting to connect. They got to Welcomed in 12.3s")]
    [InlineData("disconnected while joining. They got to Connected in 0.4s")]
    [InlineData("disconnected")]
    public void ALeaveWithAReasonIsALeave(string words)
    {
        Join("Joe The Builder", Real);
        var r = _p.Classify($"01:25:00 Generic  Joe The Builder [{Real}] {words}");
        Assert.Equal(PlayerLineParser.Kind.Leave, r.Kind);
        Assert.Equal(Real, r.SteamId);
    }

    [Fact]
    public void ALeaveWithAReasonSplitAfterItsPrefixIsALeave()
    {
        Join("Joe", Real);
        _p.Classify("01:25:00 Generic");
        Assert.Equal(PlayerLineParser.Kind.Leave, _p.Classify($" Joe [{Real}] disconnected: Connection dropped").Kind);
    }

    // What somebody else can make the server print: their message, and their name.
    [Theory]
    [InlineData("01:25:00 Generic  Eve: Joe [76561198000000001] disconnected: bye")]
    [InlineData("01:25:00 Generic  Eve: [76561198000000001] disconnected while joining: bye. They got to x")]
    [InlineData("01:25:00 Generic  Eve: 01:25:00 Generic  Joe [76561198000000001] disconnected: bye")]
    [InlineData("01:25:00 Generic  [76561198000000001] disconnected: hello")]      // the longest Steam name that fits
    [InlineData("01:25:00 Generic  Jo [76561198000000001] disconnected: hello")]   // a name Joe didn't join with
    [InlineData("01:25:00 Generic  Joe [76561198000000001] disconnected from life: hello")]
    [InlineData("> Joe [76561198000000001] disconnected: hello")]
    [InlineData("Joe [76561198000000001] disconnected: hello")]                    // no prefix: not the engine's line
    public void ALineThatOnlyLooksLikeALeaveWithAReasonIsIgnored(string line)
    {
        Join("Joe", Real);
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify(line).Kind);
    }

    // A changed game client can send a longer name than Steam allows: the victim's whole leave line.
    [Theory]
    [InlineData("Joe [76561198000000001] disconnected")]
    [InlineData("Joe  [76561198000000001] disconnected")]
    [InlineData("Joe [76561198000000001] disconnected: x")]
    [InlineData("Joe [76561198000000001] disconnected while joining: x")]
    public void ANameThatIsSomebodyElsesLeaveLineTakesNobodyOff(string name)
    {
        Join("Joe", Real);
        Join(name, Victim);
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify($"01:25:00 Generic  {name}: hello").Kind);
        var own = _p.Classify($"01:26:00 Generic  {name} [{Victim}] disconnected: Connection dropped");
        Assert.NotEqual(Real, own.SteamId);
    }

    // The reason is the leaving player's text too.
    [Fact]
    public void AReasonCannotTakeSomebodyElseOff()
    {
        Join("Joe", Real);
        Join("Eve", Victim);
        var r = _p.Classify($"01:25:00 Generic  Eve [{Victim}] disconnected: x [{Real}] disconnected");
        Assert.Equal(PlayerLineParser.Kind.Leave, r.Kind);
        Assert.Equal(Victim, r.SteamId);
    }

    [Fact]
    public void ANameHoldingALeaveStillLeavesAsThemselvesWithAReason()
    {
        Join($"a [{Victim}] disconnected", Real);
        var r = _p.Classify($"01:25:00 Generic  a [{Victim}] disconnected [{Real}] disconnected: Connection dropped");
        Assert.Equal(PlayerLineParser.Kind.Leave, r.Kind);
        Assert.Equal(Real, r.SteamId);
    }

    // The list of such names has a limit. Once it is full, a reason proves nothing and only the bare line counts.
    [Fact]
    public void WithTooManyCraftedNamesOnlyTheBareLeaveLineCounts()
    {
        Join("Joe", Real);
        for (int i = 0; i < 300; i++) Join($"Joe [{Real}] disconnected: {i}", Victim);
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify($"01:25:00 Generic  Joe [{Real}] disconnected: 299: hello").Kind);
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify($"01:25:00 Generic  Joe [{Real}] disconnected: Connection dropped").Kind);
        Assert.Equal(PlayerLineParser.Kind.Leave, _p.Classify($"01:25:00 Generic  Joe [{Real}] disconnected").Kind);
    }

    [Fact]
    public void AfterTheServerExitsOldNamesCountForNothing()
    {
        Join("Joe", Real);
        _p.Reset();
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify($"01:25:00 Generic  Joe [{Real}] disconnected: bye").Kind);
    }

    [Fact]
    public void APlayerWhoLeftWithAReasonIsOffTheRosterAndTheirSlotIsFree()
    {
        var cfg = Configs.Parse(_s.Dir, "--max-players", "1", "--audit-log", _s.File("audit.jsonl"));
        using var buf = new MessageBuffer(100);
        using var srv = new ServerProcess(cfg, buf);
        using var audit = new AuditLog(cfg.AuditLogPath);
        using var discord = new DiscordWebhook("");
        using var bans = new Banlist(cfg, srv, buf, audit, discord);
        int leaves = 0;
        bans.OnPlayerLeave += _ => leaves++;

        foreach (var words in new[] { "disconnected: Connection dropped", "disconnected while joining: Timed out. They got to Welcomed in 12.3s" })
        {
            buf.Append("stdout", $"01:20:36 Generic  Joe [{Real}] is connecting");
            Assert.Single(bans.Online());
            buf.Append("stdout", $"01:21:00 Generic  Joe [{Real}] {words}");
            Assert.Empty(bans.Online());
        }
        Assert.Equal(2, leaves);
        buf.Append("stdout", $"01:22:00 Generic  Sam [{Victim}] is connecting");
        // Nothing else is recorded here, so a refused Sam would be the file's first line.
        Assert.False(File.Exists(cfg.AuditLogPath), "Sam was refused: the slot was still taken");

        // Chat that imitates the line leaves them on.
        buf.Append("stdout", $"01:23:00 Generic  Eve: Sam [{Victim}] disconnected: bye");
        Assert.Equal(Victim, Assert.Single(bans.Online()).SteamId);
    }

    [Fact]
    public void KickNoticesAreNeitherJoinNorLeave()
    {
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify($"01:20:36 Generic  Kicking Joe [{Real}] - banned").Kind);
        Assert.Equal(PlayerLineParser.Kind.None, _p.Classify($"01:20:36 Generic  Joe [{Real}] is connected").Kind);
    }

    [Theory]
    [InlineData("76561198000000001", true)]
    [InlineData("STEAM_0:1:12345", false)]
    [InlineData("7656119800000000", false)]
    [InlineData("76561198000000001\nquit", false)]
    [InlineData("", false)]
    [InlineData("76561197960265729", true)]   // account 1
    [InlineData("76561200000000001", true)]   // a newer account: starts 7656120
    [InlineData("76561202255233023", true)]   // the last account
    [InlineData("76561197960265728", false)]  // account 0
    [InlineData("76561202255233024", false)]  // past the last account
    [InlineData("76561190000000001", false)]  // below account 1
    [InlineData("\uFF17\uFF16\uFF15\uFF16\uFF11\uFF11\uFF19\uFF18\uFF10\uFF10\uFF10\uFF10\uFF10\uFF10\uFF10\uFF10\uFF11", false)]  // 17 fullwidth digits
    [InlineData("\u0667\u0666\u0665\u0666\u0661\u0661\u0669\u0668\u0660\u0660\u0660\u0660\u0660\u0660\u0660\u0660\u0661", false)]  // 17 Arabic-Indic digits
    [InlineData("7656119800000000\u0661", false)]  // one Arabic-Indic digit at the end
    public void OnlyASteamId64IsAcceptedWithTheDefaultRegex(string id, bool ok)
    {
        Assert.Equal(ok, _p.IsUsableId(id, out _));
    }

    [Fact]
    public void ARefusedSeventeenDigitIdIsToldItMustBeAPersonalAccount()
    {
        // 17 digits but below account 1: "must be 17 digits" alone would not tell the operator what is wrong.
        Assert.False(_p.IsUsableId("76561190000000001", out var error));
        Assert.Contains("personal Steam account", error);
        Assert.Contains("0-9", error);
    }

    [Fact]
    public void ACustomRegexAcceptsOtherIdForms()
    {
        var cfg = Configs.Parse(_s.Dir, "--connect-regex", @"(?<steamid>STEAM_\S+) joined");
        var p = new PlayerLineParser(cfg);
        Assert.True(p.IsUsableId("STEAM_0:1:12345", out _));
        Assert.False(p.IsUsableId("two words", out _));
    }

    [Fact]
    public void ALeaveIsAnnouncedOnceEvenWhenTwoLinesReportIt()
    {
        using var buf = new MessageBuffer(100);
        using var srv = new ServerProcess(_cfg, buf);
        using var audit = new AuditLog(_cfg.AuditLogPath);
        using var discord = new DiscordWebhook("");
        using var bans = new Banlist(_cfg, srv, buf, audit, discord);
        int leaves = 0;
        bans.OnPlayerLeave += _ => leaves++;

        buf.Append("stdout", $"01:20:36 Generic  Joe [{Real}] is connecting");
        buf.Append("stdout", $"SteamIdSocket - steamid:12345: Disconnection ({Real})");
        buf.Append("stdout", $"01:21:00 Generic  Joe [{Real}] disconnected");
        Assert.Equal(1, leaves);
        Assert.Empty(bans.Online());
    }

    [Fact]
    public void TheRosterEmptiesWhenTheServerExits()
    {
        using var buf = new MessageBuffer(100);
        using var srv = new ServerProcess(_cfg, buf);
        using var audit = new AuditLog(_cfg.AuditLogPath);
        using var discord = new DiscordWebhook("");
        using var bans = new Banlist(_cfg, srv, buf, audit, discord);
        buf.Append("stdout", $"01:20:36 Generic  Joe [{Real}] is connecting");
        Assert.Single(bans.Online());
        bans.ClearRoster();
        Assert.Empty(bans.Online());
    }

    [Fact]
    public void BlindJoinDetectionIsReportedOnce()
    {
        using var buf = new MessageBuffer(100);
        using var srv = new ServerProcess(_cfg, buf);
        using var audit = new AuditLog(_cfg.AuditLogPath);
        using var discord = new DiscordWebhook("");
        using var bans = new Banlist(_cfg, srv, buf, audit, discord);
        var t = new DateTime(2026, 10, 12, 12, 0, 0, DateTimeKind.Utc);
        bans.Now = () => t;
        int Warnings() => buf.Tail(50).Count(e => e.Line.Contains("no join line has matched"));

        bans.ObserveA2SPlayers(2);
        t = t.AddMinutes(2);
        bans.ObserveA2SPlayers(2);
        Assert.Equal(0, Warnings());

        t = t.AddMinutes(2);
        bans.ObserveA2SPlayers(2);
        Assert.Equal(1, Warnings());

        t = t.AddMinutes(10);
        bans.ObserveA2SPlayers(3);
        Assert.Equal(1, Warnings());
    }

    [Fact]
    public void ASeenJoinMeansDetectionIsNotBlind()
    {
        using var buf = new MessageBuffer(100);
        using var srv = new ServerProcess(_cfg, buf);
        using var audit = new AuditLog(_cfg.AuditLogPath);
        using var discord = new DiscordWebhook("");
        using var bans = new Banlist(_cfg, srv, buf, audit, discord);
        var t = new DateTime(2026, 10, 12, 12, 0, 0, DateTimeKind.Utc);
        bans.Now = () => t;

        buf.Append("stdout", $"01:20:36 Generic  Joe [{Real}] is connecting");
        bans.ObserveA2SPlayers(1);
        t = t.AddMinutes(30);
        bans.ObserveA2SPlayers(1);
        Assert.DoesNotContain(buf.Tail(50), e => e.Line.Contains("no join line has matched"));
    }
}
