using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace Nexus.Manager.Launch;

public enum AddinState { Ok, Missing, Outdated, Unknown }

/// <summary>One <c>&lt;string&gt;</c> of an E3D add-ins list that names the Nexus DLL.</summary>
public sealed record AddinEntry(string Module, string File, string Dll)
{
    /// <summary>A list Nexus writes itself (DesignNexusAddins.xml...), as opposed to someone else's list.</summary>
    public bool Ours => Path.GetFileName(File).Equals(Module + AddinSetup.OwnSuffix, StringComparison.OrdinalIgnoreCase);
}

public sealed record AddinStatus(
    AddinState State, string Detail, IReadOnlyList<string> Folders, IReadOnlyList<AddinEntry> Entries,
    string? InstallFolder, string? WhyNoInstall)
{
    public string Word => State.ToString().ToLowerInvariant();
    public bool CanInstall => InstallFolder is not null;
}

/// <summary>The add-in to register: its folder (DLL and Newtonsoft.Json.dll), version and hash.</summary>
public sealed record AddinPackage(string Folder, string Version, string Sha256)
{
    public const string DllName = "AVEVA_Nexux_Addin.dll";
    public string Dll => Path.Combine(Folder, DllName);

    /// <summary>
    /// The one shipped with the program (<c>addin\&lt;version&gt;\</c> next to it), else the runtime's current
    /// version (<c>versions\&lt;current.txt&gt;\</c>). Null when neither is there.
    /// </summary>
    public static AddinPackage? Find(string appBase, string? runtime)
    {
        var shipped = Path.Combine(appBase, "addin");
        if (Directory.Exists(shipped))
        {
            var newest = Directory.GetDirectories(shipped)
                .Where(d => File.Exists(Path.Combine(d, DllName)))
                .OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
            if (newest is not null) return Of(newest);
        }
        if (runtime is null) return null;
        var current = Path.Combine(runtime, "current.txt");
        if (!File.Exists(current)) return null;
        var version = File.ReadLines(current).FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(version)) return null;
        var folder = Path.Combine(runtime, "versions", version);
        return File.Exists(Path.Combine(folder, DllName)) ? Of(folder) : null;
    }

    public static AddinPackage Of(string folder) =>
        new(folder, Path.GetFileName(folder.TrimEnd('\\', '/')), AddinSetup.Sha(Path.Combine(folder, DllName)));
}

/// <summary>
/// Whether E3D loads the Nexus add-in for a project, and registering it. E3D loads the DLLs named in every
/// <c>&lt;Module&gt;*Addins.xml</c> of the folders in CAF_ADDINS_PATH (set by the project's init chain) and of its own
/// folder. Nexus only ever writes its own lists, DesignNexusAddins.xml and ParagonNexusAddins.xml, in a local folder of
/// that path: never another list (DesignAddins.xml...), never a network folder (the whole project would load it), never
/// E3D's install folder. Each file it replaces is kept as .nexus.bak and every change is recorded, so Remove puts back
/// exactly what was there.
/// </summary>
public sealed class AddinSetup(string home, Func<string, bool>? isLocalFolder = null)
{
    public const string OwnSuffix = "NexusAddins.xml";
    public static readonly string[] Modules = ["Design", "Paragon"];

    /// <summary>%LOCALAPPDATA%\Nexus\addin: the DLL copies and the record of what was written.</summary>
    public static AddinSetup ForUser() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nexus", "addin"));

    private readonly Func<string, bool> isLocal = isLocalFolder ?? DefaultIsLocal;
    private string Ledger => Path.Combine(home, "installed.json");

    // ---- where E3D looks ----------------------------------------------------------------------------------------

    /// <summary>
    /// The add-ins folders of a project: CAF_ADDINS_PATH after its init file (read, not run), then E3D's folder.
    /// Null when the init file cannot be read.
    /// </summary>
    public static IReadOnlyList<string>? Folders(string? init, string? mon, IReadOnlyDictionary<string, string>? seed = null,
        Func<string, string?>? read = null)
    {
        read ??= ReadOrNull;
        seed ??= Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "", StringComparer.OrdinalIgnoreCase);
        var env = seed;
        if (init is not null)
        {
            if (read(init) is null) return null;
            env = BatchEnv.Scan(init, seed, read);
        }
        var folders = (env.TryGetValue("CAF_ADDINS_PATH", out var path) ? path : "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var e3d = mon is null ? null : Path.GetDirectoryName(mon);
        if (!string.IsNullOrEmpty(e3d)) folders.Add(e3d);
        return folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Every entry naming the Nexus DLL in the add-ins lists of those folders.</summary>
    public static IReadOnlyList<AddinEntry> Entries(IEnumerable<string> folders)
    {
        var list = new List<AddinEntry>();
        foreach (var folder in folders)
        {
            foreach (var module in Modules)
            {
                string[] files;
                try { files = Directory.Exists(folder) ? Directory.GetFiles(folder, module + "*Addins.xml") : []; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                foreach (var file in files.Order(StringComparer.OrdinalIgnoreCase))
                    foreach (var dll in NamedDlls(file))
                        if (BaseName(dll).Equals("AVEVA_Nexux_Addin", StringComparison.OrdinalIgnoreCase))
                            list.Add(new AddinEntry(module, file, dll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? dll : dll + ".dll"));
            }
        }
        return list;
    }

    // The lists hold Windows paths: split on both separators, whatever the OS running this.
    private static string BaseName(string path)
    {
        var name = path.Split('\\', '/')[^1];
        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static IEnumerable<string> NamedDlls(string file)
    {
        try { return XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "string").Select(e => e.Value.Trim()).ToList(); }
        catch (Exception) { return []; }
    }

    // ---- state --------------------------------------------------------------------------------------------------

    public AddinStatus Check(string? init, string? mon, AddinPackage? package,
        IReadOnlyDictionary<string, string>? seed = null, Func<string, string?>? read = null)
    {
        var folders = Folders(init, mon, seed, read);
        if (folders is null)
            return new AddinStatus(AddinState.Unknown, $"No se puede leer el fichero de arranque del proyecto ({init}).", [], [], null, null);
        var entries = Entries(folders);
        var (installFolder, why) = Target(folders, entries);
        if (package is null)
            return new AddinStatus(AddinState.Unknown, "No hay add-in para comparar (ni junto al programa ni en el runtime).",
                folders, entries, null, "No hay add-in que instalar.");

        var states = Modules.Select(m =>
        {
            var mine = entries.Where(e => e.Module == m).ToList();
            if (mine.Count == 0) return AddinState.Missing;
            return mine.Count == 1 && File.Exists(mine[0].Dll) && Sha(mine[0].Dll) == package.Sha256 ? AddinState.Ok : AddinState.Outdated;
        }).ToList();
        var state = states.All(s => s == AddinState.Ok) ? AddinState.Ok
            : states.All(s => s == AddinState.Missing) ? AddinState.Missing : AddinState.Outdated;
        var detail = state switch
        {
            AddinState.Ok => $"Registrado, versión {package.Version}.",
            AddinState.Missing => "No está registrado: E3D abrirá este proyecto sin Nexus.",
            _ => entries.Count == 0 ? "Registrado solo en parte."
                : entries.GroupBy(e => e.Module).Any(g => g.Count() > 1) ? "Registrado más de una vez: " + string.Join("; ", entries.Select(e => e.File).Distinct())
                : "Registrado con otra versión: " + string.Join("; ", entries.Select(e => e.Dll).Distinct()),
        };
        return new AddinStatus(state, detail, folders, entries, installFolder, why);
    }

    /// <summary>Where Nexus may write its own lists, or why it may not.</summary>
    private (string? Folder, string? Why) Target(IReadOnlyList<string> folders, IReadOnlyList<AddinEntry> entries)
    {
        var foreign = entries.FirstOrDefault(e => !e.Ours);
        if (foreign is not null)
            return (null, $"El add-in ya está en una lista que no es de Nexus ({foreign.File}). Quítalo de ahí antes; Nexus no la toca.");
        var ours = entries.Select(e => Path.GetDirectoryName(e.File)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ours.Count > 1)
            return (null, "El add-in está registrado en varias carpetas: " + string.Join("; ", ours) + ". Deja una sola.");
        var candidates = ours.Count == 1 ? ours : folders.ToList();
        var notes = new List<string>();
        foreach (var folder in candidates)
        {
            if (folder.StartsWith(@"\\") || !isLocal(folder)) { notes.Add($"{folder}: es de red (lo cargaría todo el proyecto)"); continue; }
            if (IsProgramFiles(folder)) { notes.Add($"{folder}: es la instalación de E3D (hace falta ser administrador)"); continue; }
            if (!Directory.Exists(folder)) { notes.Add($"{folder}: no existe"); continue; }
            if (!CanWrite(folder)) { notes.Add($"{folder}: sin permiso de escritura"); continue; }
            return (folder, null);
        }
        return (null, candidates.Count == 0
            ? "El proyecto no define CAF_ADDINS_PATH: hay que añadir una carpeta local a esa variable en el script de arranque del proyecto."
            : "Ninguna carpeta de CAF_ADDINS_PATH sirve: " + string.Join("; ", notes)
              + ". Hay que añadir una carpeta local a CAF_ADDINS_PATH en el script de arranque del proyecto (o pedírselo al administrador).");
    }

    // ---- install / remove ---------------------------------------------------------------------------------------

    private sealed record Written(string File, string? Backup, string Sha);

    /// <summary>
    /// Copies the add-in to <c>home\&lt;version&gt;\</c> and writes DesignNexusAddins.xml and ParagonNexusAddins.xml in
    /// the status's install folder. Returns what it did, one line per file.
    /// </summary>
    public IReadOnlyList<string> Install(AddinStatus status, AddinPackage package)
    {
        if (status.InstallFolder is not { } folder)
            throw new InvalidOperationException(status.WhyNoInstall ?? "No hay carpeta donde registrar el add-in.");
        var target = Path.Combine(home, package.Version);
        Directory.CreateDirectory(target);
        foreach (var dll in Directory.GetFiles(package.Folder, "*.dll"))
        {
            var copy = Path.Combine(target, Path.GetFileName(dll));
            if (!File.Exists(copy) || Sha(copy) != Sha(dll)) File.Copy(dll, copy, overwrite: true);
        }
        var path = Path.Combine(target, Path.GetFileNameWithoutExtension(AddinPackage.DllName));   // without .dll, as E3D's lists
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n"
                  + "<ArrayOfString xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n"
                  + $"  <string>{System.Security.SecurityElement.Escape(path)}</string>\r\n</ArrayOfString>\r\n";
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(xml);
        var ledger = LoadLedger();
        var said = new List<string>();
        foreach (var module in Modules)
        {
            var file = Path.Combine(folder, module + OwnSuffix);
            var known = ledger.FirstOrDefault(w => w.File.Equals(file, StringComparison.OrdinalIgnoreCase));
            if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes)) { said.Add($"{file}: ya estaba así"); continue; }
            string? backup = known?.Backup;
            if (known is null && File.Exists(file))
            {
                backup = file + ".nexus.bak";
                if (File.Exists(backup)) backup = file + $".nexus-{DateTime.Now:yyyyMMdd-HHmmss}.bak";
                File.Copy(file, backup);
            }
            File.WriteAllBytes(file, bytes);
            if (known is not null) ledger.Remove(known);
            ledger.Add(new Written(file, backup, Sha(file)));
            said.Add(backup is null ? $"{file}: creado" : $"{file}: escrito (el anterior queda en {backup})");
        }
        SaveLedger(ledger);
        return said;
    }

    /// <summary>Puts back every list Nexus wrote: the .nexus.bak where there was one, else deletes it.</summary>
    public IReadOnlyList<string> Remove()
    {
        var ledger = LoadLedger();
        var said = new List<string>();
        foreach (var w in ledger.ToList())
        {
            if (File.Exists(w.File) && Sha(w.File) != w.Sha)
            {
                said.Add($"{w.File}: alguien lo cambió después; no se toca");
                ledger.Remove(w);
                continue;
            }
            if (w.Backup is not null && File.Exists(w.Backup))
            {
                File.Copy(w.Backup, w.File, overwrite: true);
                File.Delete(w.Backup);
                said.Add($"{w.File}: restaurado como estaba");
            }
            else
            {
                if (File.Exists(w.File)) File.Delete(w.File);
                said.Add($"{w.File}: borrado (no existía antes)");
            }
            ledger.Remove(w);
        }
        SaveLedger(ledger);
        if (said.Count == 0) said.Add("Nexus no había registrado el add-in en ningún sitio.");
        return said;
    }

    public bool HasInstalled => LoadLedger().Count > 0;

    /// <summary>The per-user copy of a package (what the lists name), once Install made it.</summary>
    public string InstalledFolder(AddinPackage package) => Path.Combine(home, package.Version);

    private List<Written> LoadLedger()
    {
        try { return File.Exists(Ledger) ? JsonSerializer.Deserialize<List<Written>>(File.ReadAllText(Ledger)) ?? [] : []; }
        catch (JsonException) { return []; }
    }

    private void SaveLedger(List<Written> ledger)
    {
        Directory.CreateDirectory(home);
        File.WriteAllText(Ledger, JsonSerializer.Serialize(ledger, new JsonSerializerOptions { WriteIndented = true }));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    /// <summary>
    /// What a person types once in the command window of an E3D that is already open without the add-in: the same
    /// lines the background sessions run. Nexus then runs in that E3D until it closes.
    /// </summary>
    public static string PmlToLoad(string folder) =>
        $"import '{Path.Combine(folder, Path.GetFileNameWithoutExtension(AddinPackage.DllName))}'\r\n"
        + "handle any\r\nendhandle\r\n"
        + "using namespace 'AVEVA_Nexus.Config'\r\n"
        + "!!nexusHost = object HostConfig()\r\n"
        + "!!nexusHost.Start()\r\n";

    internal static string Sha(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string? ReadOrNull(string file)
    {
        try { return File.Exists(file) ? File.ReadAllText(file) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsProgramFiles(string folder) =>
        new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(p => p.Length > 0)
            .Any(p => folder.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static bool DefaultIsLocal(string folder)
    {
        if (!OperatingSystem.IsWindows()) return true;
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).DriveType == DriveType.Fixed; }
        catch (Exception) { return false; }
    }

    private static bool CanWrite(string folder)
    {
        var probe = Path.Combine(folder, ".nexus-write-test-" + Guid.NewGuid().ToString("N")[..8]);
        try { File.WriteAllText(probe, ""); File.Delete(probe); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>The add-in state of the runtime's projects, for the window, the CLI and list_projects.</summary>
public static class ProjectAddin
{
    public static AddinPackage? Package(string? runtime) => AddinPackage.Find(AppContext.BaseDirectory, runtime);

    public static AddinStatus Check(string runtime, string project, AddinSetup? setup = null)
    {
        var (init, mon) = RuntimeFolder.LaunchFiles(runtime, project);
        return (setup ?? AddinSetup.ForUser()).Check(init, mon, Package(runtime));
    }
}
