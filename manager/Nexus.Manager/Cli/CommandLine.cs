using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nexus.Manager.Config;
using Nexus.Manager.Control;
using Nexus.Manager.Mcp;
using Nexus.Manager.Pipes;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Cli;

public static class CommandLine
{
    private const string Usage = """
        Usage: nexus <command>

          mcp                         MCP server on stdio for Claude Code (also runs the session registry)
          serve                       session registry only, no MCP (to keep it running in the background)
          sessions                    list the open E3D sessions, and whether Nexus is on in each
          enable [session]            switch Nexus on in an open E3D session (id, start of the id, or PROJECT/MODULE)
          disable [session]           switch Nexus off in it; E3D stays open
          edit [session]              let Claude change the model of that session (live); saving still asks save_work
          readonly [session]          Claude may only read that session (the default)
          projects                    the projects the runtime can start, and whether their login is stored
          login [set|remove] <name> [--user U]
          launchfiles [<name>|icons|for <code>]
                          how each project starts E3D (init file, mon.exe) and whether its init defines the
                          project; the E3D icons of this user, all or those whose init opens a project code
          addin [status [<name>]|install <name>|remove|pml]
                          whether E3D loads the Nexus add-in for each project; register it (in a local folder of the
                          project's CAF_ADDINS_PATH, keeping .nexus.bak copies); undo that; the PML for an open E3D
                                      store (asked without echo) or remove a project's E3D password in the
                                      Windows Credential Manager
          start <name> [--mdb NAME]   open a background E3D (read-only) and wait until it registers
          stop <session>              close a background E3D that Nexus started (never one with a window)
          runtime [folder]            show or set the Nexus runtime folder (the one with Start-Nexus.ps1)
          project list                list the configured projects
          project add <name> [options]
                                      add or replace a project: --project --mdb --module --module3d --user
                                      --auth --product --init --mon
          project remove <name>       remove a project

        Environment: NEXUS_MANAGER_PIPE (pipe name, default nexus-manager), NEXUS_CONFIG (config file), NEXUS_RUNTIME,
        NEXUS_LOG_LEVEL (stderr log level, default Information).
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        var names = PipeNames.FromEnvironment();
        switch (args.FirstOrDefault())
        {
            case "mcp":
                await RunMcpAsync(names);
                return 0;
            case "serve":
                return await ServeAsync(names);
            case "sessions":
                return await SessionsCommand.RunAsync(new ControlClient(names), Console.Out, Console.Error);
            case "enable" or "disable" or "edit" or "readonly":
                return await SessionsCommand.ChangeAsync(new ControlClient(names), args[0],
                    args.ElementAtOrDefault(1), Console.Out, Console.Error);
            case "runtime":
                return LaunchCommand.Runtime(args[1..], ConfigStore.FromEnvironment(), Console.Out, Console.Error);
            case "projects":
                return LaunchCommand.Projects(ConfigStore.FromEnvironment(), Console.Out, Console.Error);
            case "login":
                return LaunchCommand.Login(args[1..], ConfigStore.FromEnvironment(), Console.Out, Console.Error);
            case "launchfiles":
                return LaunchFilesCommand.Run(args[1..], ConfigStore.FromEnvironment(), Console.Out, Console.Error);
            case "addin":
                return AddinCommand.Run(args[1..], ConfigStore.FromEnvironment(), Console.Out, Console.Error);
            case "stop":
                return await LaunchCommand.StopAsync(args[1..], names, Console.Out, Console.Error);
            case "start":
                return await LaunchCommand.StartAsync(args[1..], ConfigStore.FromEnvironment(), names, Console.Out, Console.Error);
            case "project":
                return ProjectCommand.Run(args[1..], ConfigStore.FromEnvironment(), Console.Out, Console.Error);
            case null or "help" or "-h" or "--help":
                Console.Out.WriteLine(Usage);
                return args.Length == 0 ? 1 : 0;
            default:
                Console.Error.WriteLine($"Unknown command '{args[0]}'.\n\n{Usage}");
                return 1;
        }
    }

    private static Task RunMcpAsync(PipeNames names)
    {
        var builder = ManagerServices.CreateBuilder(names);
        builder.Services
            .AddMcpServer(o => o.ServerInfo = new() { Name = "nexus", Version = typeof(CommandLine).Assembly.GetName().Version!.ToString(3) })
            .WithStdioServerTransport()
            .WithTools<SessionTools>()
            .WithTools<ElementTools>()
            .WithTools<EditTools>()
            .WithTools<AuditTools>()
            .WithTools<LaunchTools>()
            .WithResources<NexusResources>();
        return builder.Build().RunAsync();
    }

    private static async Task<int> ServeAsync(PipeNames names)
    {
        using var host = ManagerServices.CreateBuilder(names).Build();
        await host.StartAsync();
        if (!await host.Services.GetRequiredService<ManagerHost>().FirstClaim)
        {
            Console.Error.WriteLine($"Another Nexus Manager already owns pipe '{names.Registry}'.");
            await host.StopAsync();
            return 1;
        }
        Console.Error.WriteLine($"Nexus Manager listening on pipe '{names.Registry}'. Ctrl+C to stop.");
        await host.WaitForShutdownAsync();
        return 0;
    }
}
