using System.Collections.Generic;
using System.Linq;
using AVEVA_Nexus.Scripts;

namespace Nexus.Tests
{
    // Vectors ported from mcp/tests/test_guard_bypass.py (BYPASSES, LEGIT) plus the rules new in C#.
    public static class PmlScanTests
    {
        static readonly string[][] Bypasses =
        {
            new[] { "abbrev sav", "sav" },
            new[] { "abbrev savew", "!x = 1\nsavew" },
            new[] { "after then (same line)", "if (!x eq 1) then savework" },
            new[] { "after then;", "if (true) then; savew; endif" },
            new[] { "after else", "if (!x) then\n  !y = 1\nelse savework\nendif" },
            new[] { "after handle any", "handle any savework\nendhandle" },
            new[] { "after handle (n,m)", "handle (2,109) savework" },
            new[] { "after dollar prefix", "$R savework" },
            new[] { "upper case", "IF (TRUE) THEN SAVEWORK" },
            new[] { "semicolon", "!a = 1; savework" },
            new[] { "macro", "$M/x.mac" },
            new[] { "macro lower", "!a = 1\n  $m /tmp/x" },
            new[] { "var expansion", "$!!cmd" },
            new[] { "var expansion after then", "if (true) then $!cmd" },
            new[] { "file object", "!f = object FILE(|C:/x.txt|)" },
            new[] { "file open", "!f.open(|WRITE|)" },
            new[] { "writefile", "!f.writefile(|x|)" },
            new[] { "alpha log", "ALPHA LOG /C:/x.log" },
            new[] { "alpha log abbreviated", "alp log end" },
            new[] { "inside one-line do", "do !i from 1 to 2 sav enddo" },
            new[] { "after a quote string holding a bar", "!x = 'a|' sav" },
            new[] { "synonym", "$S X=SAVEWORK\nX" },
            new[] { "synonym after then", "if (true) then $s X=SAV" },
            new[] { "rehash all", "PML REHASH ALL" },
            new[] { "rehash all lower", "pml rehash all" },
            new[] { "import", "import 'System.IO'" },
            new[] { "using namespace", "using namespace 'System.IO'" },
            new[] { "upper macro after THEN", "IF (TRUE) THEN $M/x.mac" },
            new[] { "upper macro after ELSE", "ELSE $M/x.mac" },
            new[] { "upper macro after DO", "DO $M/x.mac" },
            new[] { "upper macro after ANY", "HANDLE ANY $M/x" },
            new[] { "upper synonym after THEN", "IF (X) THEN $S A=SAV" },
            new[] { "upper synonym after ELSE", "ELSE $S A=SAV" },
            new[] { "upper synonym after DO", "DO $S A=SAV" },
            new[] { "upper synonym after ANY", "HANDLE ANY $S A=SAV" },
            new[] { "upper expansion after THEN", "IF (X) THEN $!cmd" },
            new[] { "upper expansion after ELSE", "ELSE $!cmd" },
            new[] { "upper expansion after DO", "DO $!cmd" },
            new[] { "upper expansion after ANY", "HANDLE ANY $!cmd" },
            new[] { "QUIT", "QUIT" },
            new[] { "EXIT", "EXIT" },
            new[] { "FINISH", "FINISH" },
            new[] { "MDB switch", "MDB /OTHER" },
            new[] { "LOCK", "LOCK" },
            new[] { "ADD DB", "ADD DB X" },
            new[] { "REMOVE DB", "REMOVE DB X" },
            new[] { "DELETE SITE", "DELETE SITE /S1" },
            new[] { "DELETE ZONE", "DELETE ZONE /Z1" },
            new[] { "DELETE WORLD", "DELETE WORLD" },
            new[] { "51 deletes", Lines(51, "DELETE EQUI /E1") },
        };

        static readonly string[][] Legit =
        {
            new[] { "name with SAV", "CE /SAVER-01" },
            new[] { "attribute :SAVINGS", "!x = :SAVINGS of /DEMO-MCP-TEST-EQ" },
            new[] { "variable saved", "!saved = 1\n!savedValue = !saved + 1" },
            new[] { "string with savework", "!c = |savework|\n!d = 'savework'" },
            new[] { "print text", "$P then save it; $P ok" },
            new[] { "print variable", "$P value $!x" },
            new[] { "comment", "-- savework here\n$* sav" },
            new[] { "plain query", "Q NAME" },
            new[] { "if block", "if (!a eq 1) then\n  !b = 2\nendif" },
            new[] { "method call", "!list.append(|x|)\n!n = !list.size()" },
            new[] { "dollar in string", "!s = |cost $M|" },
            new[] { "modelling", "NEW EQUI /SAVE-ZONE-P1\nPOS E 100 N 200 U 0\nORI X IS E AND Z IS U\nNEW BOX XLEN 100 YLEN 100 ZLEN 100" },
            new[] { "string saving", "!!a = 'saving'" },
            new[] { "rehash first folder only", "PML REHASH" },
            new[] { "Q MDB", "Q MDB" },
            new[] { "50 deletes", Lines(50, "DELETE EQUI /E1") },
            new[] { "$P quit now", "$P quit now" },
            new[] { "comment exit", "-- exit" },
            new[] { "variable lock", "!lock = 1" },
            new[] { "string import", "!x = |import|" },
        };

        static string Lines(int n, string line)
        {
            var l = new List<string>();
            for (int i = 0; i < n; i++) l.Add(line);
            return string.Join("\n", l);
        }

        public static void RunAll()
        {
            foreach (var c in Bypasses)
            {
                var script = c[1];
                Program.Run("Scan_refuses_" + c[0].Replace(' ', '_'), () =>
                    Check.True(PmlScan.Forbidden(script) != null || PmlScan.HasSaveCommand(script), "refused: " + script));
            }
            foreach (var c in Legit)
            {
                var script = c[1];
                Program.Run("Scan_allows_" + c[0].Replace(' ', '_'), () =>
                {
                    Check.Equal(null, PmlScan.Forbidden(script), "forbidden");
                    Check.True(!PmlScan.HasSaveCommand(script), "save");
                });
            }

            Program.Run("Scan_normalises_crlf_and_tabs", () =>
            {
                Check.True(PmlScan.Forbidden("!a = 1\r\n\tQUIT") != null, "crlf quit");
                Check.True(PmlScan.Forbidden("if (true) then\tsavework") != null, "tab");
            });

            Program.Run("Scan_gives_the_same_verdict_with_CRLF_and_tabs_as_with_LF", () =>
            {
                foreach (var c in Bypasses.Concat(Legit))
                {
                    var lf = c[1];
                    string expected = PmlScan.Forbidden(lf);
                    bool expectedSave = PmlScan.HasSaveCommand(lf);
                    foreach (var variant in new[] { lf.Replace("\n", "\r\n"), lf.Replace(" ", "\t") })
                    {
                        Check.Equal(expected, PmlScan.Forbidden(variant), "forbidden: " + c[0]);
                        Check.True(expectedSave == PmlScan.HasSaveCommand(variant), "save: " + c[0]);
                    }
                }
            });

            Program.Run("Scan_references_are_distinct_and_in_order", () =>
            {
                var r = PmlScan.References("CE /A\n!x = =12/34 + 5/6");
                Check.Equal(2, r.Count, "count");
                Check.Equal("/A", r[0], "first");
                Check.Equal("=12/34", r[1], "second");
                Check.Equal(1, PmlScan.References("CE /A\nCE /A").Count, "distinct");
            });

            Program.Run("Scan_used_for_editing", () =>
            {
                Check.True(PmlScan.UsedForEditing("CE /SPEC", "/SPEC"), "CE");
                Check.True(!PmlScan.UsedForEditing("PSPEC /SPEC", "/SPEC"), "PSPEC");
                Check.True(PmlScan.UsedForEditing("!x = /SPEC", "/SPEC"), "assign");
                Check.True(PmlScan.UsedForEditing("CE /SPEC/ITEM", "/SPEC"), "cut name");
                Check.True(!PmlScan.UsedForEditing("CE /SPEC-2", "/SPEC"), "longer name");
                Check.True(!PmlScan.UsedForEditing("if (!x == /SPEC) then", "/SPEC"), "equality");
            });

            Program.Run("Scan_survives_long_lines_and_non_ascii_names", () =>
            {
                var long1 = new string('a', 10000);
                var long2 = new string(';', 10000);
                Check.Equal(null, PmlScan.Forbidden(long1), "long legit line");
                Check.Equal(null, PmlScan.Forbidden("!x = 1 " + long1), "long legit line 2");
                Check.True(PmlScan.Forbidden("quit " + long1) != null, "quit with long tail");
                PmlScan.Forbidden(long2); PmlScan.HasSaveCommand(long1);
                PmlScan.References(long1 + " /X");
                PmlScan.Forbidden("CE /BOMBA-ÁREA");
                Check.Equal(1, PmlScan.References("CE /BOMBA-ÁREA").Count, "ref");
            });
        }
    }
}
