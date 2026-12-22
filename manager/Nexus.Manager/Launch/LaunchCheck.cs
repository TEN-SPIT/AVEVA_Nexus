namespace Nexus.Manager.Launch;

/// <summary>
/// Whether a project's launch files can open it: the init file and mon.exe exist, and the init chain (read with
/// BatchEnv, not run) defines the project's folders. E3D finds a project through the variables &lt;CODE&gt;000 (its
/// databases) and usually &lt;CODE&gt;ISO, &lt;CODE&gt;MAC and &lt;CODE&gt;PIC; an init that sets none of them would make
/// E3D quit, which the launcher only notices after minutes.
/// </summary>
public sealed record LaunchCheck(bool CanStart, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)
{
    public static readonly string[] Usual = ["ISO", "MAC", "PIC"];

    public string Word => !CanStart ? "invalid" : Warnings.Count > 0 ? "unconfirmed" : "ok";

    public string Summary => Problems.Count > 0 ? string.Join(" ", Problems)
        : Warnings.Count > 0 ? string.Join(" ", Warnings) : "El fichero de arranque define el proyecto.";

    public static LaunchCheck Of(string project, LaunchSettings launch, IReadOnlyDictionary<string, string>? seed = null,
        Func<string, string?>? read = null, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        read ??= f => { try { return File.Exists(f) ? File.ReadAllText(f) : null; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } };
        seed ??= Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "", StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(launch.Mon)) problems.Add("Falta mon.exe (el programa de E3D).");
        else if (!exists(launch.Mon)) problems.Add($"No existe {launch.Mon}.");
        if (string.IsNullOrWhiteSpace(launch.Init)) problems.Add("Falta el fichero de arranque (init) del proyecto.");
        else if (read(launch.Init) is null) problems.Add($"No se puede leer el fichero de arranque {launch.Init}.");
        else
        {
            var env = BatchEnv.Scan(launch.Init, seed, read);
            var code = project.Trim().ToUpperInvariant();
            if (!env.ContainsKey(code + "000"))
                problems.Add($"El fichero de arranque no define {code}000, la carpeta del proyecto {code}: E3D no lo encontraría. " +
                             "Elige el init que usa tu icono de E3D para ese proyecto.");
            else
            {
                var missing = Usual.Select(s => code + s).Where(v => !env.ContainsKey(v)).ToList();
                if (missing.Count > 0)
                    warnings.Add($"Define {code}000 pero no {string.Join(", ", missing)}: puede que algunas partes del proyecto no se encuentren.");
            }
        }
        return new LaunchCheck(problems.Count == 0, problems, warnings);
    }

    /// <summary>The check of a project already in projects.json.</summary>
    public static LaunchCheck For(string runtime, RuntimeProject project) =>
        Of(project.Project, RuntimeFolder.LaunchOf(runtime, project.Name));
}
