using Nexus.Manager.Config;
using Nexus.Manager.Control;
using Nexus.Manager.Launch;
using Nexus.Manager.Pipes;

namespace Nexus.Manager.Cli;

/// <summary><c>nexus runtime | projects | login | start</c>: background E3D sessions started by Nexus.</summary>
public static class LaunchCommand
{
    public static int Runtime(string[] args, ConfigStore store, TextWriter output, TextWriter error)
    {
        if (args.Length == 0)
        {
            output.WriteLine(RuntimeFolder.Find(store) ?? "(not set)");
            return 0;
        }
        var dir = Path.GetFullPath(args[0]);
        if (!File.Exists(Path.Combine(dir, "Start-Nexus.ps1")))
        {
            error.WriteLine($"{dir} has no Start-Nexus.ps1: that is not a Nexus runtime folder.");
            return 1;
        }
        store.Save(store.Load() with { Runtime = dir });
        output.WriteLine($"Runtime folder: {dir}");
        return 0;
    }

    public static int Projects(ConfigStore store, TextWriter output, TextWriter error)
    {
        try
        {
            var projects = RuntimeFolder.Projects(RuntimeFolder.Require(store));
            Table.Write(output, ["NAME", "PROJECT", "MDB", "MODULE", "USER", "LOGIN"],
                projects.Select(p => new[] { p.Name, p.Project, p.Mdb ?? "", p.Module, p.User ?? "", p.Login }));
            return 0;
        }
        catch (InvalidOperationException e)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    /// <summary>Asks for the password without echo and stores it in the Windows Credential Manager.</summary>
    public static int Login(string[] args, ConfigStore store, TextWriter output, TextWriter error)
    {
        try
        {
            if (args.Length == 0)
                throw new InvalidOperationException("Usage: nexus login <project name>");
            var project = RuntimeFolder.Project(RuntimeFolder.Require(store), args[0]);
            var user = project.User ?? throw new InvalidOperationException($"Project '{project.Name}' has no user in projects.json.");
            output.Write($"E3D password for {project.Project}/{user}: ");
            var password = ReadSecret();
            output.WriteLine();
            if (password.Length == 0)
                throw new InvalidOperationException("Nothing typed: nothing stored.");
            CredentialStore.Write(project.Project, user, password);
            output.WriteLine($"Stored in the Windows Credential Manager as {CredentialStore.Target(project.Project, user)}.");
            return 0;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    public static async Task<int> StartAsync(string[] args, ConfigStore store, PipeNames names, TextWriter output, TextWriter error)
    {
        try
        {
            if (args.Length == 0)
                throw new InvalidOperationException("Usage: nexus start <project name> [--mdb NAME]");
            var mdb = args.SkipWhile(a => a != "--mdb").Skip(1).FirstOrDefault();
            var control = new ControlClient(names);
            if (await control.ListAsync() is null)
                throw new InvalidOperationException("No Nexus Manager is running: open the Nexus program (or `nexus serve`) first.");
            var launcher = new SessionLauncher(RuntimeFolder.Require(store), names);
            output.WriteLine($"Starting {args[0]} in the background...");
            var result = await launcher.StartAsync(args[0], mdb, ct => control.ListAsync(ct), SessionLauncher.DefaultTimeout,
                seconds => output.WriteLine($"  waiting for E3D ({seconds} s)"), CancellationToken.None);
            output.WriteLine(result.Message);
            if (result.Session is { } session)
                output.WriteLine(SessionsCommand.Describe(session));
            return result.Status == "started" ? 0 : 2;
        }
        catch (InvalidOperationException e)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    private static string ReadSecret()
    {
        if (Console.IsInputRedirected)
            return Console.In.ReadLine() ?? "";
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                return text.ToString();
            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                    text.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
    }
}
