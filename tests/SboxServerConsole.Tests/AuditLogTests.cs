using System.Text.Json;
using Xunit;

namespace SboxServerConsole.Tests;

// The audit log is hand-rolled JSONL rather than JsonSerializer output, so its
// escaping and append behaviour are worth pinning: it is the only forensic record
// of who executed what, and a malformed line makes the whole file unparseable for
// whatever tool is reading it.
public class AuditLogTests
{
    static List<JsonElement> Lines(string path)
        => File.ReadAllLines(path)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

    [Fact]
    public void AppendsOneJsonObjectPerLine()
    {
        using var s = new Scratch();
        var path = s.File("audit.jsonl");
        using (var audit = new AuditLog(path))
        {
            audit.Record("startup");
            audit.Record("execute", new Dictionary<string, object?> { ["cmd"] = "status", ["success"] = true });
            audit.Record("ban_add", new Dictionary<string, object?> { ["steamid"] = "76561198000000001" });
        }

        var lines = Lines(path);
        Assert.Equal(3, lines.Count);
        Assert.Equal(new[] { "startup", "execute", "ban_add" }, lines.Select(l => l.GetProperty("event").GetString()));
        Assert.All(lines, l => Assert.True(DateTime.TryParse(l.GetProperty("at").GetString(), out _)));

        // "at" and "event" lead every record; tooling relies on that.
        Assert.Equal("at", lines[0].EnumerateObject().First().Name);
        Assert.Equal("event", lines[0].EnumerateObject().Skip(1).First().Name);
    }

    [Fact]
    public void TypesKeepTheirJsonKind()
    {
        using var s = new Scratch();
        var path = s.File("audit.jsonl");
        using (var audit = new AuditLog(path))
        {
            audit.Record("mixed", new Dictionary<string, object?>
            {
                ["flag"] = true,
                ["off"] = false,
                ["count"] = 42,
                ["big"] = 9_000_000_000L,
                ["text"] = "hello",
                ["nothing"] = null,
            });
        }

        var e = Assert.Single(Lines(path));
        Assert.Equal(JsonValueKind.True, e.GetProperty("flag").ValueKind);
        Assert.Equal(JsonValueKind.False, e.GetProperty("off").ValueKind);
        Assert.Equal(42, e.GetProperty("count").GetInt32());
        Assert.Equal(9_000_000_000L, e.GetProperty("big").GetInt64());
        Assert.Equal("hello", e.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, e.GetProperty("nothing").ValueKind);
    }

    [Fact]
    public void EscapesEverythingThatWouldBreakTheLine()
    {
        using var s = new Scratch();
        var path = s.File("audit.jsonl");
        const string nasty = "quote\" backslash\\ newline\n carriage\r tab\t bell end";
        using (var audit = new AuditLog(path))
        {
            audit.Record("execute", new Dictionary<string, object?> { ["cmd"] = nasty });
        }

        // A newline inside a value must not split the record into two lines.
        Assert.Single(File.ReadAllLines(path), l => l.Length > 0);
        var e = Assert.Single(Lines(path));
        Assert.Equal(nasty, e.GetProperty("cmd").GetString());
    }

    [Fact]
    public void EscapesRawControlCharacters()
    {
        using var s = new Scratch();
        var path = s.File("audit.jsonl");
        string nasty = "before" + (char)0x01 + (char)0x1F + "after";
        using (var audit = new AuditLog(path))
        {
            audit.Record("execute", new Dictionary<string, object?> { ["cmd"] = nasty });
        }

        var e = Assert.Single(Lines(path));
        Assert.Equal(nasty, e.GetProperty("cmd").GetString());
    }

    [Fact]
    public void ConcurrentWritersDoNotInterleave()
    {
        using var s = new Scratch();
        var path = s.File("audit.jsonl");
        using (var audit = new AuditLog(path))
        {
            Parallel.For(0, 8, t =>
            {
                for (int i = 0; i < 50; i++)
                    audit.Record("execute", new Dictionary<string, object?> { ["thread"] = t, ["i"] = i });
            });
        }

        var lines = Lines(path); // throws if any line is torn
        Assert.Equal(400, lines.Count);
        Assert.Equal(400, lines.Select(l => (l.GetProperty("thread").GetInt32(), l.GetProperty("i").GetInt32())).Distinct().Count());
    }

    [Fact]
    public void DisabledWhenNoPathIsConfigured()
    {
        using var s = new Scratch();
        using var audit = new AuditLog(null);
        Assert.False(audit.Enabled);
        Assert.Null(audit.Path);
        audit.Record("startup", new Dictionary<string, object?> { ["x"] = 1 }); // must not throw
        Assert.Empty(Directory.GetFiles(s.Dir));

        using var blank = new AuditLog("   ");
        Assert.False(blank.Enabled);
        blank.Record("startup");
    }

    [Fact]
    public void CreatesTheParentDirectory()
    {
        using var s = new Scratch();
        var path = Path.Combine(s.Dir, "nested", "deeper", "audit.jsonl");
        using var audit = new AuditLog(path);
        audit.Record("startup");
        Assert.True(File.Exists(path));
    }

    // ---- a path that can't be written ----

    // Both fail for every user, root included: a folder that can't be made because a file
    // has its name, and a "file" that is a folder.
    static string[] BadPaths(Scratch s)
    {
        File.WriteAllText(s.File("taken"), "");
        Directory.CreateDirectory(s.File("folder"));
        return new[] { Path.Combine(s.File("taken"), "audit.jsonl"), s.File("folder") };
    }

    [Fact]
    public void APathThatCannotBeWrittenIsAProblemAndNotACrash()
    {
        using var s = new Scratch();
        foreach (var path in BadPaths(s))
        {
            using var audit = new AuditLog(path);
            Assert.False(string.IsNullOrWhiteSpace(audit.Problem), path);
            audit.Record("startup"); // must not throw
        }
    }

    [Fact]
    public void AnExistingLogThatCannotBeWrittenIsAProblem()
    {
        // Root writes to it anyway, and Windows has no such file mode.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        using var s = new Scratch();
        var path = s.File("audit.jsonl");
        File.WriteAllText(path, "");
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        using var audit = new AuditLog(path);
        Assert.NotNull(audit.Problem);

        // Fixed while the agent runs: it records again without a restart.
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        audit.Record("startup");
        Assert.Single(Lines(path));
    }

    [Fact]
    public void CheckingThePathLeavesTheLogAsItWas()
    {
        using var s = new Scratch();
        var path = s.File("audit.jsonl");
        using (var fresh = new AuditLog(path)) Assert.Null(fresh.Problem);
        Assert.False(File.Exists(path), "an empty log file was left behind");
        File.WriteAllText(path, "{\"event\":\"old\"}\n");
        using (var again = new AuditLog(path)) Assert.Null(again.Problem);
        Assert.Equal("{\"event\":\"old\"}\n", File.ReadAllText(path));
    }

    [Fact]
    public void TheAgentSaysSoAndRunsWithoutTheLog()
    {
        if (!Configs.CanSpawnShellChild) return;
        using var s = new Scratch();
        var path = BadPaths(s)[0];
        using var agent = AgentProcess.Start(s, ("audit-log", path));
        agent.WaitUntilUp();
        Assert.Contains($"Warning: Can't write the audit log {path}: ", agent.Output);
        Assert.Contains("Commands, logins and bans aren't being recorded.", agent.Output);
        Assert.DoesNotContain("audit log: ", agent.Output);
    }
}
