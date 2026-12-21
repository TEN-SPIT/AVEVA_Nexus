using Nexus.Manager.Config;
using Nexus.Manager.Credentials;
using Nexus.Manager.Launch;

namespace Nexus.Manager.Cli;

/// <summary>
/// <c>nexus login set|remove &lt;project&gt; [--user U]</c>: stores or removes the E3D password the Manager uses to
/// launch sessions of a project, in the Windows Credential Manager (target NexusMCP/&lt;PROJECT&gt;/&lt;USER&gt;, as
/// mcp/credstore.py). The password is typed with hidden input (or read from stdin when it is redirected), never
/// taken from the command line, and never printed.
/// </summary>
public static class LoginCommand
{
    private const string Usage = "Usage: nexus login set <project> [--user U] | remove <project> [--user U]";

    public static int Run(string[] args, ConfigStore config, ICredentialStore credentials, TextWriter output,
        TextWriter error, Func<string, string?>? readPassword = null)
    {
        readPassword ??= ConsolePassword.Read;
        if (args is not [("set" or "remove") and var action, var key, .. var rest] || key.StartsWith("--"))
        {
            error.WriteLine(Usage);
            return 1;
        }
        string? user = null;
        if (rest is ["--user", var u])
            user = u.Trim();
        else if (rest.Length != 0)
        {
            error.WriteLine(Usage);
            return 1;
        }

        var loaded = config.Load();
        var found = ProjectLookup.Find(loaded, key);
        string code;
        if (found is { } entry)
        {
            if (ProjectLookup.UsesWindowsAuth(entry.Value))
            {
                output.WriteLine($"Project '{entry.Key}' uses Windows authentication (auth \"windows\"): no password is needed.");
                return 0;
            }
            code = entry.Value.Project;
            user ??= entry.Value.User;
        }
        else if (user is not null)
            code = key.Trim(); // an E3D project code that is not in the config file yet
        else
        {
            error.WriteLine($"No project '{key}' in {config.Path}. Add it with `nexus project add`, or pass --user " +
                "to use it as an E3D project code.");
            return 1;
        }
        if (string.IsNullOrWhiteSpace(user))
        {
            error.WriteLine($"Project '{key}' has no user: pass --user or set it with `nexus project add ... --user U`.");
            return 1;
        }
        if (!credentials.IsAvailable)
        {
            error.WriteLine("The Windows Credential Manager is only available on Windows.");
            return 1;
        }
        var target = CredentialTarget.For(code, user);

        if (action == "remove")
        {
            output.WriteLine(credentials.Delete(code, user) ? $"Removed {target}." : $"Nothing stored for {target}.");
            return 0;
        }

        var password = readPassword($"E3D password for {code} user {user.ToUpperInvariant()}: ");
        if (string.IsNullOrEmpty(password))
        {
            error.WriteLine("No password entered; nothing stored.");
            return 1;
        }
        if (LaunchLogin.Problem(user, password) is { } problem)
        {
            error.WriteLine(problem + " Nothing stored.");
            return 1;
        }
        credentials.Write(code, user, password);
        output.WriteLine($"Stored {target} in the Windows Credential Manager.");
        if (found is { } f && !string.Equals(f.Value.User, user, StringComparison.OrdinalIgnoreCase))
        {
            loaded.Projects[f.Key] = f.Value with { User = user };
            config.Save(loaded);
            output.WriteLine($"Project '{f.Key}' now logs in as {user}.");
        }
        return 0;
    }
}

/// <summary>Reads a password from the console without echoing it; from stdin (one line) when stdin is redirected.</summary>
public static class ConsolePassword
{
    public static string? Read(string prompt)
    {
        if (Console.IsInputRedirected)
            return Console.In.ReadLine()?.TrimEnd('\r', '\n');
        Console.Error.Write(prompt);
        var typed = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Escape)
            {
                Console.Error.WriteLine();
                return null;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (typed.Length > 0)
                    typed.Length--;
                continue;
            }
            if (!char.IsControl(key.KeyChar))
                typed.Append(key.KeyChar);
        }
        Console.Error.WriteLine();
        return typed.ToString();
    }
}
