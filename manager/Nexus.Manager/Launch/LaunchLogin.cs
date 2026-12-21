namespace Nexus.Manager.Launch;

/// <summary>
/// The E3D login of one launch: the user, and the password unless the project uses Windows authentication. The
/// password goes on the mon.exe command line (as the launch scripts do), so it is checked for characters cmd or PML
/// would interpret (refused, never escaped) and it is never shown: <see cref="ToString"/> and every log and result
/// use <see cref="LaunchCommand.Redacted"/>.
/// </summary>
public sealed class LaunchLogin(string user, string? password)
{
    /// <summary>The characters refused in user and password (mcp/e3d_launcher.py <c>_FORBIDDEN_IN_LOGIN</c>).</summary>
    public const string Forbidden = "&|<>^%\"'` \t\r\n";

    public string User { get; } = user;

    public string? Password { get; } = password;

    /// <summary>The login argument of mon.exe: <c>USER/PASSWORD</c>, or <c>USER</c> with Windows authentication.</summary>
    public string Argument => Password is null ? User : $"{User}/{Password}";

    public string RedactedArgument => Password is null ? User : $"{User}/***";

    public override string ToString() => RedactedArgument;

    /// <summary>Why this user / password cannot be passed safely on the E3D command line, or null when it can.</summary>
    public static string? Problem(string? user, string? password)
    {
        if (string.IsNullOrWhiteSpace(user))
            return "The E3D user is empty.";
        if ((user + (password ?? "")).IndexOfAny(Forbidden.ToCharArray()) >= 0 || user.Contains('/'))
            return "The user name or password contains a character that cannot be passed safely on the E3D command " +
                "line (spaces, / in the user, and & | < > ^ % quotes).";
        return null;
    }
}
