namespace Nexus.Manager.Commands;

/// <summary>The add-in's answer to a command (protocol v2 <c>result</c>), or the Manager's own refusal.</summary>
public sealed record CommandResult(bool Ok, string? Message = null, string? Url = null)
{
    public static CommandResult Fail(string message) => new(false, message);
}

/// <summary>The command names of protocol v2 (Manager to add-in).</summary>
public static class CommandNames
{
    public const string Enable = "enable";
    public const string Disable = "disable";
    public const string SetWritable = "setWritable";
    public const string PanelLink = "panelLink";

    public static readonly IReadOnlyList<string> All = [Enable, Disable, SetWritable, PanelLink];

    /// <summary>The canonical spelling of <paramref name="name"/>, or null when it is not a command.</summary>
    public static string? Normalize(string? name) =>
        All.FirstOrDefault(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
}
