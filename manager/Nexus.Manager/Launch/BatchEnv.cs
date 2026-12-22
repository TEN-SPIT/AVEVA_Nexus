namespace Nexus.Manager.Launch;

/// <summary>
/// Reads the <c>set</c> and <c>call</c> lines of an E3D init file and the batch files it calls, without running
/// anything, to learn the variables E3D will start with (CAF_ADDINS_PATH above all). Running the chain could map
/// drives or write logs; reading it cannot. What it does not understand (<c>if</c> blocks other than
/// <c>if exist X call Y</c>, <c>goto</c>, <c>%0</c>) is skipped, so the result is the common case, not a proof.
/// </summary>
public static class BatchEnv
{
    public const int MaxDepth = 6;

    public static Dictionary<string, string> Scan(string file, IReadOnlyDictionary<string, string> seed, Func<string, string?> read)
    {
        var env = new Dictionary<string, string>(seed, StringComparer.OrdinalIgnoreCase);
        Walk(file, env, read, 0);
        return env;
    }

    private static void Walk(string file, Dictionary<string, string> env, Func<string, string?> read, int depth)
    {
        if (depth > MaxDepth) return;
        var text = read(file);
        if (text is null) return;
        var dir = Path.GetDirectoryName(file) ?? "";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('@').Trim();
            if (line.Length == 0 || line.StartsWith("::") || IsWord(line, "rem") || IsWord(line, "echo")) continue;
            if (IsWord(line, "if"))
            {
                // Only "if exist <path> call <file>": the call is followed when that file exists anyway.
                var rest = line[2..].TrimStart();
                if (!IsWord(rest, "exist")) continue;
                rest = rest[5..].TrimStart();
                var (_, after) = Token(rest);
                line = after.TrimStart();
                if (!IsWord(line, "call")) continue;
            }
            if (IsWord(line, "set"))
            {
                var assignment = line[3..].Trim();
                if (assignment.StartsWith('/')) continue;   // set /a, set /p
                if (assignment.Length > 1 && assignment[0] == '"' && assignment.EndsWith('"')) assignment = assignment[1..^1];
                var eq = assignment.IndexOf('=');
                if (eq <= 0) continue;
                var name = assignment[..eq].Trim();
                var value = Expand(assignment[(eq + 1)..], env, dir).TrimEnd();
                if (value.Length == 0) env.Remove(name); else env[name] = value;
            }
            else if (IsWord(line, "call"))
            {
                var (target, _) = Token(line[4..].TrimStart());
                target = Expand(target, env, dir).Trim();
                if (target.Length == 0 || target.StartsWith(':')) continue;   // call :label
                if (!Path.IsPathRooted(target) && !target.StartsWith(@"\\")) target = Path.Combine(dir, target);
                Walk(target, env, read, depth + 1);
            }
        }
    }

    private static bool IsWord(string line, string word) =>
        line.StartsWith(word, StringComparison.OrdinalIgnoreCase)
        && (line.Length == word.Length || char.IsWhiteSpace(line[word.Length]) || (word == "echo" && line[word.Length] == '.'));

    private static (string Token, string After) Token(string text)
    {
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end < 0 ? (text[1..], "") : (text[1..end], text[(end + 1)..]);
        }
        var space = text.IndexOfAny([' ', '\t']);
        return space < 0 ? (text, "") : (text[..space], text[space..]);
    }

    /// <summary>%NAME% from <paramref name="env"/> (empty when unknown, as in a batch file); %~dp0 is the file's folder.</summary>
    public static string Expand(string text, IReadOnlyDictionary<string, string> env, string dir)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '%') { sb.Append(text[i]); continue; }
            if (string.CompareOrdinal(text, i, "%~dp0", 0, 5) == 0)
            {
                sb.Append(dir.EndsWith('\\') ? dir : dir + "\\");
                i += 4;
                continue;
            }
            var end = text.IndexOf('%', i + 1);
            if (end < 0) { sb.Append(text, i, text.Length - i); break; }
            var name = text[(i + 1)..end];
            if (name.Length > 0 && !char.IsDigit(name[0]) && env.TryGetValue(name, out var value)) sb.Append(value);
            i = end;
        }
        return sb.ToString();
    }
}
