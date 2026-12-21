namespace Nexus.Manager.Pipes;

/// <summary>Names of the registration pipe (add-ins) and of the control pipe (other Manager processes, CLI).</summary>
public sealed record PipeNames(string Registry)
{
    public const string DefaultRegistry = "nexus-manager";

    public string Control => Registry + "-ctl";

    public static PipeNames FromEnvironment()
    {
        var name = Environment.GetEnvironmentVariable("NEXUS_MANAGER_PIPE");
        return new PipeNames(string.IsNullOrWhiteSpace(name) ? DefaultRegistry : name.Trim());
    }
}
