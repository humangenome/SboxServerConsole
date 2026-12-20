using System.Text.RegularExpressions;

namespace SboxServerConsole;

// Classifies one server output line as a player join, a player leave, or neither.
// Shared by the banlist (roster + bans) and the allowlist so both read every line
// the same way.
//
// Player names are attacker-controlled text that lands on the same line as the
// real SteamID. The engine prints the real SteamID last ("<name> [<id>] is
// connecting"), so both regexes run right to left and, when a line matches both,
// the match that ends further right wins. A player named
// "Bob [76561198000000000] is connecting" therefore cannot make the agent kick,
// ban-check or list somebody else.
//
// Other text reaches the same output. A dedicated server logs every chat line as
// "<time> <channel>  <name>: <message>", and the console echoes a typed command as
// "> <command>". So a matching line only counts as a real join when it is the
// engine's own: its time prefix, nothing shaped like chat or an echo before the
// SteamID, and nothing after the closing words. Trusted says which it was. An untrusted join may still be ban-checked
// (that can only kick the SteamID it names), but it must not enter the roster or
// take a slot. An untrusted leave is ignored, so chat cannot take a player off the
// roster either.
//
// Since s&box 26.12.17 a leave line can go on after "disconnected", with the reason:
//   "<name> [<id>] disconnected: <reason>"
//   "<name> [<id>] disconnected while joining: <reason>. They got to <step>"
// That is also what chat looks like when the sender's name is "<name> [<id>] disconnected".
// So such a line only counts when the name before the SteamID is the one that SteamID
// joined with, and when no joiner has a name that reads like the line itself.
public sealed class PlayerLineParser
{
    public enum Kind { None, Join, Leave }

    public readonly record struct Result(Kind Kind, string SteamId, string Name, bool Trusted = true);

    // The engine's own log prefix, for example "10:30:48 Generic  ".
    static readonly Regex TimePrefix = new(@"^\d{1,2}:\d{2}:\d{2}\s+\S+\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // That prefix alone on a line. The server's console redraw can split a log line
    // right after it, so the next line is the rest of the same log line.
    static readonly Regex BareTimePrefix = new(@"^\d{1,2}:\d{2}:\d{2}(?:\s+\S+)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // A leave line that goes on after "disconnected". Read left to right: the line starts with the
    // player's own name and SteamID, and the reason after them is text the player can choose.
    static readonly Regex LeaveWithReason = new(@"\[(?<steamid>[0-9]{17})\] disconnected(?=:(?: |$)| while joining[:.] )", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // "[<id>] disconnected" inside a joiner's name.
    static readonly Regex HoldsALeave = new(@"\[[0-9]{17}\]\s+disconnected", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Classify runs on the thread that reads the server's output, Reset on the one that sees it exit.
    readonly object _lock = new();
    bool _afterBarePrefix;

    // The name each SteamID joined with, and every joiner's name that holds a leave.
    readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    readonly HashSet<string> _namesHoldingALeave = new(StringComparer.Ordinal);
    const int MaxNamesHoldingALeave = 256;

    // SteamID64: the only form the default connect regex can capture. A person's account is exactly 17 ASCII digits from
    // 76561197960265729 (account 1) to 76561202255233023 (account 4,294,967,295), so the newer IDs that start 7656120 pass.
    // ASCII only: .NET's \d also matches other scripts' digits. Same length, digits only: comparing the text compares the numbers.
    internal static bool IsSteamId64(string? id)
    {
        if (id is null || id.Length != 17) return false;
        foreach (var c in id) if (c is < '0' or > '9') return false;
        return string.CompareOrdinal(id, "76561197960265729") >= 0 && string.CompareOrdinal(id, "76561202255233023") <= 0;
    }

    readonly Regex? _connect;
    readonly Regex? _disconnect;

    public PlayerLineParser(CliConfig cfg)
    {
        _connect = Compile(cfg.ConnectLineRegex);
        _disconnect = Compile(cfg.DisconnectLineRegex);
        UsesDefaultConnectRegex = cfg.ConnectLineRegex == CliConfig.DefaultConnectLineRegex;
        _checkLeaveOrigin = cfg.DisconnectLineRegex == CliConfig.DefaultDisconnectLineRegex;
    }

    // A custom regex describes its own line shape, so these checks only apply to the defaults.
    readonly bool _checkLeaveOrigin;

    public bool ConnectRegexConfigured => _connect is not null;
    public bool DisconnectRegexConfigured => _disconnect is not null;
    public bool UsesDefaultConnectRegex { get; }

    static Regex? Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return null;
        try { return new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.RightToLeft); }
        catch (ArgumentException) { return null; }
    }

    // Feed every stdout line in order: a line split after its time prefix is read across two calls.
    public Result Classify(string line)
    {
        lock (_lock) return ClassifyLocked(line);
    }

    // The server exited: nobody is connected any more.
    public void Reset()
    {
        lock (_lock)
        {
            _names.Clear();
            _namesHoldingALeave.Clear();
        }
    }

    Result ClassifyLocked(string line)
    {
        bool continued = _afterBarePrefix;
        _afterBarePrefix = BareTimePrefix.IsMatch(line.Trim());
        Match? join = _connect?.Match(line);
        Match? leave = _disconnect?.Match(line);
        bool j = join is { Success: true } && join.Groups["steamid"].Success && join.Groups["steamid"].Length > 0;
        bool l = leave is { Success: true } && leave.Groups["steamid"].Success && leave.Groups["steamid"].Length > 0;
        if (j && l)
        {
            if (join!.Index + join.Length >= leave!.Index + leave.Length) l = false;
            else j = false;
        }
        if (j)
        {
            string name = join!.Groups["name"].Success ? join.Groups["name"].Value.Trim() : "";
            string steamId = join.Groups["steamid"].Value;
            if (!UsesDefaultConnectRegex)
            {
                _names[steamId] = name;
                return new Result(Kind.Join, steamId, name);
            }
            // The "[" before the SteamID.
            var origin = ReadOrigin(line[..Math.Max(0, join.Groups["steamid"].Index - 1)]);
            bool trusted = !origin.Echo && !origin.Chat && (origin.HasPrefix || continued) && EndsTheLine(line, join);
            if (trusted && !origin.HasPrefix && origin.Text.Length > 0) name = origin.Text;
            if (trusted) _names[steamId] = name;
            // Untrusted too: a name holding "[<id>] disconnected: x" looks like chat in its own join line. Real chat
            // has its ": " before the words, and can't be mistaken for a leave later.
            var held = HoldsALeave.Match(origin.Text);
            if (held.Success && !origin.Text[..held.Index].Contains(": ", StringComparison.Ordinal) && _namesHoldingALeave.Count < MaxNamesHoldingALeave)
                _namesHoldingALeave.Add(origin.Text);
            return new Result(Kind.Join, steamId, name, trusted);
        }
        if (l)
        {
            if (!_checkLeaveOrigin) return Left(leave!.Groups["steamid"].Value);
            var origin = ReadOrigin(line[..leave!.Index]);
            // "[id] disconnected" in the middle of a line is a name, as in "<name>: hello", or a leave with a reason.
            if (!origin.Echo && !origin.Chat && (!leave.Value.StartsWith('[') || EndsTheLine(line, leave)))
                return Left(leave.Groups["steamid"].Value);
        }
        if (_checkLeaveOrigin && ReadLeaveWithReason(line, continued) is { } left) return Left(left);
        return new Result(Kind.None, "", "");
    }

    Result Left(string steamId)
    {
        _names.Remove(steamId);
        return new Result(Kind.Leave, steamId, "");
    }

    // The SteamID that left, or null when the line is not the engine's own.
    string? ReadLeaveWithReason(string line, bool continued)
    {
        // Every slot taken means somebody is filling it. Then a reason can't be told from chat any more.
        if (_namesHoldingALeave.Count >= MaxNamesHoldingALeave) return null;
        var text = line.Trim();
        var prefix = TimePrefix.Match(text);
        if (prefix.Success) text = text[prefix.Length..];
        else if (!continued) return null;
        foreach (Match m in LeaveWithReason.Matches(text))
        {
            if (!_names.TryGetValue(m.Groups["steamid"].Value, out var name) || text[..m.Index].TrimEnd() != name) continue;
            // "Joe [id] disconnected: hello" is chat when somebody joined as "Joe [id] disconnected".
            int end = m.Index + m.Length;
            if (_namesHoldingALeave.Any(n => n.Length >= end && text.StartsWith(n, StringComparison.Ordinal))) continue;
            return m.Groups["steamid"].Value;
        }
        return null;
    }

    // The engine's join line stops right after those words, and so did its leave line until 26.12.17. A name holding
    // the same words is followed by more text in any other line that prints it, for example "<name>: hello".
    static bool EndsTheLine(string line, Match m) => m.Index + m.Length >= line.TrimEnd().Length;

    readonly record struct Origin(bool HasPrefix, bool Echo, bool Chat, string Text);

    // Reads the text before the SteamID. Chat always has ": " after the sender's name, even
    // when the message starts with the fake SteamID (then the text ends in ":").
    static Origin ReadOrigin(string before)
    {
        var text = before.Trim();
        var prefix = TimePrefix.Match(text + " ");
        if (prefix.Success) text = (text + " ")[prefix.Length..].Trim();
        return new Origin(prefix.Success, text.StartsWith('>'), text.Contains(": ", StringComparison.Ordinal) || text.EndsWith(':'), text);
    }

    // Validates an ID an operator wants to ban or allow. With the default connect
    // regex only a SteamID64 can ever match a join line, so anything else would be
    // a ban that silently never fires. A custom regex may capture other forms, so
    // there the check is only that the ID is one plain token.
    public bool IsUsableId(string? id, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(id)) { error = "steamid required"; return false; }
        if (UsesDefaultConnectRegex)
        {
            if (IsSteamId64(id)) return true;
            error = "steamid must be the SteamID64 of a personal Steam account: 17 digits, 0-9 (for example 76561197960287930)";
            return false;
        }
        if (id.Length > 64 || id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            error = "steamid must be one token of at most 64 characters";
            return false;
        }
        return true;
    }
}
