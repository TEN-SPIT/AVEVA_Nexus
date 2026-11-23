using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Scripts;

namespace AVEVA_Nexus.Services
{
    public class SandboxSaveResult { public string Path { get; set; } public int Bytes { get; set; } }
    public class SandboxDeleteResult { public bool Deleted { get; set; } public string Path { get; set; } }
    public class SandboxListResult { public string Sandbox { get; set; } public List<string> Files { get; set; } }

    // C# port of mcp/pml_dev.py save/delete/listing. Test PML lives in ONE sandbox folder, under names that
    // start with "mcp", so it can never shadow a real function or object. Saving executes nothing, so it also
    // works in read-only mode. Pure logic: no Aveva.* references.
    public class SandboxService
    {
        public const int MaxFileBytes = 100000;
        public const string DefaultFolder = @"C:\Temp\PMLRepos\_mcp_sandbox";

        sealed class Kind
        {
            public string Folder, Extension;
            public Regex Pattern;
        }

        static readonly Dictionary<string, Kind> Kinds = new Dictionary<string, Kind>
        {
            { "function", new Kind { Folder = "fnc", Extension = ".pmlfnc", Pattern = new Regex(@"define\s+function\s+!!(\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) } },
            { "object", new Kind { Folder = "obj", Extension = ".pmlobj", Pattern = new Regex(@"define\s+object\s+(\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) } },
            { "form", new Kind { Folder = "frm", Extension = ".pmlfrm", Pattern = new Regex(@"setup\s+form\s+!!(\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) } },
        };

        static readonly Regex NamePattern = new Regex(@"^mcp[a-z0-9_]{0,40}\z", RegexOptions.CultureInvariant);

        readonly string _root;

        public SandboxService() : this(Environment.GetEnvironmentVariable("NEXUS_PML_SANDBOX")) { }

        public SandboxService(string folder)
        {
            _root = string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder;
        }

        string PathFor(string kind, string name, out Kind info)
        {
            info = null;
            if (kind == null || !Kinds.TryGetValue(kind, out info))
            {
                throw new NexusException("Unknown kind '" + kind + "'. Use one of: " + string.Join(", ", Kinds.Keys) + ".", 400);
            }
            string lower = (name ?? "").ToLowerInvariant();
            if (!NamePattern.IsMatch(lower))
                throw new NexusException(
                    "Names must be lowercase, start with 'mcp' and use only letters, digits and '_' " +
                    "(for example 'mcpecho'). The prefix guarantees test code never replaces a real tool.", 400);
            return Path.Combine(_root, info.Folder, lower + info.Extension);
        }

        public SandboxSaveResult Save(string kind, string name, string content)
        {
            Kind info;
            string path = PathFor(kind, name, out info);
            string lower = name.ToLowerInvariant();
            content = content ?? "";

            if (Encoding.UTF8.GetByteCount(content) > MaxFileBytes)
                throw new NexusException("File too large (max " + MaxFileBytes + " bytes).", 413);

            string reason;
            try { reason = PmlScan.Forbidden(content); }
            catch (Exception) { reason = "the code could not be scanned safely"; }  // incl. regex timeout: refuse
            if (reason != null)
                throw new NexusException("Test code refused: " + reason, 403);

            var defined = new HashSet<string>(
                info.Pattern.Matches(content).Cast<Match>().Select(m => m.Groups[1].Value.ToLowerInvariant()));
            if (defined.Count != 1 || !defined.Contains(lower))
                throw new NexusException(
                    "The file must define exactly one " + kind + " named '" + lower + "' (E3D finds it by file name); found: " +
                    (defined.Count == 0 ? "none" : string.Join(", ", defined.OrderBy(s => s, StringComparer.Ordinal))) + ".", 400);

            // PML files are CRLF/ANSI. The exact encoder rejects characters cp1252 cannot hold.
            Encoding ansi = Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
            byte[] data;
            try { data = ansi.GetBytes(content.Replace("\r\n", "\n").Replace("\n", "\r\n")); }
            catch (EncoderFallbackException)
            {
                throw new NexusException("The code contains characters that cannot be saved as ANSI (cp1252).", 400);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, data);
            return new SandboxSaveResult { Path = path, Bytes = data.Length };
        }

        public SandboxDeleteResult Delete(string kind, string name)
        {
            Kind info;
            string path = PathFor(kind, name, out info);
            bool existed = File.Exists(path);
            if (existed) File.Delete(path);
            return new SandboxDeleteResult { Deleted = existed, Path = path };
        }

        public SandboxListResult List()
        {
            var files = new List<string>();
            if (Directory.Exists(_root))
            {
                string prefix = _root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
                    .Select(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? f.Substring(prefix.Length) : f)
                    .OrderBy(f => f, StringComparer.Ordinal).ToList();
            }
            return new SandboxListResult { Sandbox = _root, Files = files };
        }
    }
}
