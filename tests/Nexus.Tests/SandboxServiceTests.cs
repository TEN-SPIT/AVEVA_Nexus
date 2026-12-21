using System;
using System.IO;
using System.Text;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Services;

namespace Nexus.Tests
{
    public static class SandboxServiceTests
    {
        const string Fn = "define function !!mcpecho()\n  $P é\nendfunction\n";

        static string TempDir()
        {
            return Path.Combine(Path.GetTempPath(), "nexus-sandbox-" + Guid.NewGuid().ToString("N"));
        }

        static int StatusOf(Action act, string name)
        {
            var ex = Check.Throws<NexusException>(act, name);
            return ex == null ? -1 : ex.StatusCode;
        }

        public static void RunAll()
        {
            Program.Run("Sandbox: save writes a cp1252 CRLF file", () =>
            {
                string dir = TempDir();
                try
                {
                    var svc = new SandboxService(dir);
                    svc.Save("function", "mcpecho", Fn);
                    string file = Path.Combine(dir, "fnc", "mcpecho.pmlfnc");
                    Check.True(File.Exists(file), "file exists");
                    byte[] bytes = File.ReadAllBytes(file);
                    Check.Equal(Encoding.GetEncoding(1252).GetString(bytes), Fn.Replace("\n", "\r\n"), "content");
                    Check.True(Array.IndexOf(bytes, (byte)0xE9) >= 0, "e-acute is one cp1252 byte");
                }
                finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            });

            Program.Run("Sandbox: savework in content is 403 and writes nothing", () =>
            {
                string dir = TempDir();
                try
                {
                    var svc = new SandboxService(dir);
                    Check.Equal(403, StatusOf(() => svc.Save("function", "mcpecho",
                        "define function !!mcpecho()\n  savework\nendfunction\n"), "savework"), "status");
                    Check.True(!File.Exists(Path.Combine(dir, "fnc", "mcpecho.pmlfnc")), "no file");
                }
                finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            });

            Program.Run("Sandbox: bad kind, bad names are 400", () =>
            {
                var svc = new SandboxService(TempDir());
                Check.Equal(400, StatusOf(() => svc.Save("macro", "mcpecho", Fn), "kind"), "kind");
                Check.Equal(400, StatusOf(() => svc.Save("function", "echo", Fn), "prefix"), "prefix");
                Check.Equal(400, StatusOf(() => svc.Save("function", @"..\x", Fn), "traversal"), "traversal");
                Check.Equal(400, StatusOf(() => svc.Save("function", "mcp/../x", Fn), "slash"), "slash");
                Check.Equal(400, StatusOf(() => svc.Save("function", null, Fn), "null name"), "null name");
                Check.Equal(400, StatusOf(() => svc.Delete("function", @"..\x"), "delete traversal"), "delete traversal");
            });

            Program.Run("Sandbox: content must define exactly the named item", () =>
            {
                var svc = new SandboxService(TempDir());
                Check.Equal(400, StatusOf(() => svc.Save("function", "mcpother", Fn), "wrong name"), "wrong name");
                Check.Equal(400, StatusOf(() => svc.Save("function", "mcpecho", "!x = 1"), "none"), "none");
            });

            Program.Run("Sandbox: over 100000 bytes is 413", () =>
            {
                var svc = new SandboxService(TempDir());
                string head = "define function !!mcpecho()\n";
                string big = head + new string('a', 100001 - head.Length);
                Check.Equal(413, StatusOf(() => svc.Save("function", "mcpecho", big), "413"), "413");
            });

            Program.Run("Sandbox: not encodable as cp1252 is 400", () =>
            {
                var svc = new SandboxService(TempDir());
                Check.Equal(400, StatusOf(() => svc.Save("function", "mcpecho",
                    "define function !!mcpecho()\n  $P \u4e2d\nendfunction\n"), "cp1252"), "cp1252");
            });

            Program.Run("Sandbox: delete and list", () =>
            {
                string dir = TempDir();
                try
                {
                    var svc = new SandboxService(dir);
                    Check.Equal(0, svc.List().Files.Count, "empty list");
                    svc.Save("function", "mcpecho", Fn);
                    var list = svc.List();
                    Check.Equal(dir, list.Sandbox, "sandbox");
                    Check.Equal(1, list.Files.Count, "one file");
                    Check.Equal(Path.Combine("fnc", "mcpecho.pmlfnc"), list.Files[0], "relative path");   // fnc\... on Windows
                    Check.True(svc.Delete("function", "MCPecho").Deleted, "deleted");
                    Check.True(!svc.Delete("function", "mcpecho").Deleted, "second delete");
                    Check.Equal(0, svc.List().Files.Count, "list after");
                }
                finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            });
        }
    }
}
