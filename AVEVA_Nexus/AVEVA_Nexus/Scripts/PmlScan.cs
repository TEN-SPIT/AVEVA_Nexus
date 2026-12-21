using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace AVEVA_Nexus.Scripts
{
    // Static scan of PML text: C# port of mcp/pml_dev.py (forbidden_in_writable, has_save_command) and of the
    // reference helpers in mcp/write_guard.py, plus rules that are new here.
    //
    // BEST EFFORT ONLY. PML can build commands at run time ($!x expansion, macros, computed names), so no static
    // scan proves a script harmless. This catches the obvious ways around the write guard, and mistakes, early.
    //
    // Text is first cleaned: string literals (|..|, '..', ".."), are blanked and comments (-- and $*) are cut,
    // so words inside them are never flagged. A word counts as a COMMAND only where a statement can start.
    //
    // Pure logic: must not reference Aveva.* (it is compiled by the unit-test runner).
    public static class PmlScan
    {
        const int MaxDeletes = 50;
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

        const string StatementStart = @"(?:^|;|\b(?i:then|else|do|any)\b|\)|\$[A-OQ-Za-oq-z]\s+|\$\s+)\s*";

        static Regex Rx(string pattern) { return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout); }
        static Regex RxCase(string pattern) { return new Regex(pattern, RegexOptions.CultureInvariant, Timeout); }

        // Bare means not glued to a name (/), attribute (:), variable (!), method (.), $ prefix or a hyphenated word.
        static readonly Regex SaveCmd = Rx(@"(?<![\w/:!.$@\-])sav\w*\b");
        static readonly Regex SynonymCmd = RxCase(StatementStart + @"\$[sS]\b");
        static readonly Regex MacroCmd = RxCase(StatementStart + @"\$[mM]\b");
        static readonly Regex ExpandCmd = RxCase(StatementStart + @"\$!");
        static readonly Regex AlphaLog = Rx(StatementStart + @"alp\w*\s+log\b");
        static readonly Regex RehashAll = Rx(@"\bpml\s+reh\w*\s+all\b");
        static readonly Regex FileIo = Rx(
            @"\bobject\s+(?:file|[\w.]*\bio\b)|\.\s*(?:writefile|readfile|open|writerecord|readrecord|" +
            @"writeline|readline|copyfile|deletefile|appendfile)\s*\(");
        static readonly Regex PrintText = Rx(@"^((?:[^;]*;)*?\s*)\$p\b[^;]*");

        // New rules (not in the Python scan).
        static readonly Regex DotNetOrExit = Rx(StatementStart + @"(?:import|using\s+namespace|quit|exit|finish|lock)\b");
        static readonly Regex MdbSwitch = Rx(StatementStart + @"mdb\s+\S");
        static readonly Regex AddRemoveDb = Rx(StatementStart + @"(?:add|remove)\s+db\b");
        static readonly Regex DeleteHigh = Rx(StatementStart + @"delete\s+(?:site|zone|world)\b");
        // Nexus's own control object (!!nexusHost / object HostConfig) and OS command execution (SYSCOM).
        static readonly Regex HostObject = Rx(@"\b(?:nexushost|hostconfig)\b");
        static readonly Regex SysCom = Rx(StatementStart + @"syscom\b");
        static readonly Regex DeleteAny = Rx(StatementStart + @"delete\b");

        // dbrefs (=123/45) and element names (/NAME). A name must not be glued to a word, so 5/6 is not a name.
        static readonly Regex Reference = RxCase(@"=\d+/\d+|(?<![\w)\]])/[A-Za-z0-9_][\w.\-]*");
        const string EditingUse = @"(?:\b(?:CE|INCLUDE|INCL|REORDER|CLAIM|EXTRACT)\s+|(?<![=!<>])=\s*)";

        static List<string> Clean(string text)
        {
            var result = new List<string>();
            text = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ');
            foreach (var line in text.Split('\n'))
            {
                var sb = new StringBuilder();
                int i = 0;
                while (i < line.Length)
                {
                    char ch = line[i];
                    if (ch == '|' || ch == '\'' || ch == '"')
                    {
                        int end = line.IndexOf(ch, i + 1);
                        if (end != -1) { sb.Append("\"\""); i = end + 1; continue; }
                    }
                    else if (string.CompareOrdinal(line, i, "--", 0, 2) == 0 || string.CompareOrdinal(line, i, "$*", 0, 2) == 0)
                    {
                        break;
                    }
                    sb.Append(ch);
                    i++;
                }
                // `$P free text` only prints: its words are text, not commands (what follows a `;` still counts).
                result.Add(PrintText.Replace(sb.ToString(), m => m.Groups[1].Value + "$P"));
            }
            return result;
        }

        // NEW/CREATE SITE (or WORLD): the command names no database, so E3D picks one (verified live: it chose a
        // blocked database). Callers refuse it while a Design database is not open for writing.
        static readonly Regex TopLevelCreate = Rx(StatementStart + @"(?:new|cre\w*)\s+(?:sit\w*|world)\b");

        public static bool CreatesTopLevel(string text)
        {
            foreach (var line in Clean(text)) if (TopLevelCreate.IsMatch(line)) return true;
            return false;
        }

        public static bool HasSaveCommand(string text)
        {
            foreach (var line in Clean(text)) if (SaveCmd.IsMatch(line)) return true;
            return false;
        }

        // Reason why the text may not run in a writable session, or null.
        public static string Forbidden(string text)
        {
            int deletes = 0;
            foreach (var line in Clean(text))
            {
                if (SaveCmd.IsMatch(line))
                    return "SAVEWORK is not allowed inside run_pml. Use the save_work tool, which only saves allowed databases.";
                if (MacroCmd.IsMatch(line))
                    return "Running macros ($M) is not allowed: a macro could contain commands this server cannot check.";
                if (SynonymCmd.IsMatch(line))
                    return "Defining synonyms ($S) is not allowed: a synonym can hide a command this server cannot check.";
                if (ExpandCmd.IsMatch(line))
                    return "Running a command built from a variable ($!x / $!!x as a statement) is not allowed: it cannot be checked.";
                if (HostObject.IsMatch(line))
                    return "Nexus's own control object (nexusHost / HostConfig) is not allowed in scripts: only the person using the E3D interface can change what Nexus may do.";
                if (SysCom.IsMatch(line))
                    return "SYSCOM (running operating system commands) is not allowed.";
                if (FileIo.IsMatch(line))
                    return "File input/output (object FILE, .open/.writefile ...) is not allowed in writable runs.";
                if (RehashAll.IsMatch(line))
                    return "PML REHASH ALL is not allowed: it rewrites the pml.index of every PMLLIB folder, shared server folders included. Use PML REHASH (first folder only, where the sandbox lives).";
                if (AlphaLog.IsMatch(line))
                    return "ALPHA LOG is not allowed: the server owns the log file.";
                if (DotNetOrExit.IsMatch(line))
                    return "import / using namespace (.NET), QUIT, EXIT, FINISH and LOCK are not allowed in writable runs.";
                if (MdbSwitch.IsMatch(line))
                    return "Switching MDB is not allowed in writable runs: the write guard checks the databases of the current MDB.";
                if (AddRemoveDb.IsMatch(line))
                    return "ADD DB / REMOVE DB is not allowed in writable runs: it changes which databases the MDB holds.";
                if (DeleteHigh.IsMatch(line))
                    return "Deleting a SITE, ZONE or WORLD is not allowed in writable runs.";
                if (DeleteAny.IsMatch(line)) deletes++;
            }
            if (deletes > MaxDeletes)
                return "More than " + MaxDeletes + " DELETE statements in one script are not allowed. Split the work or delete fewer elements.";
            return null;
        }

        // Distinct =123/45 and /NAME tokens, in order of first appearance.
        public static IList<string> References(string text)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<string>();
            foreach (Match m in Reference.Matches(text ?? ""))
                if (seen.Add(m.Value)) list.Add(m.Value);
            return list;
        }

        // True if the token appears where the script could navigate to it or get an editable handle on it. A
        // following "/..." still counts: References cuts /SPEC/ITEM down to /SPEC (fail closed).
        public static bool UsedForEditing(string text, string token)
        {
            var pattern = EditingUse + Regex.Escape(token) + @"(?![\w.\-])";
            return Rx(pattern).IsMatch(text ?? "");
        }
    }
}
