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
          serve                       session registry and Manager window, no MCP (keep it running in the background)
          ui                          open the Manager window in the browser (starts `serve` if no Manager runs)
          sessions                    list the E3D sessions registered with the running Manager
          session start <project> [--mdb M] [--module M] [--gui]
                                      have the running Manager start E3D with Nexus on, read-only, and wait for it
                                      (the login stored with `nexus login set`; --gui: with its window)
          session stop <session>      close a session the Manager started (never one the person opened)
          project list                list the configured projects
          project add <name> [options]
                                      add or replace a project: --project --mdb --module --module3d --user
                                      --auth --product --init --mon, and --auto-enable (turn Nexus
                                      on by itself in every E3D of this project)
          project remove <name>       remove a project
          login set <project> [--user U]
                                      store the E3D password of a project in the Windows Credential Manager
                                      (typed hidden; never on the command line)
          login remove <project> [--user U]
                                      remove it
          config show | set <key> <value> | unset <key>
                                      launch settings: runtime, addin, rundir, launch-timeout

        Environment: NEXUS_MANAGER_PIPE (pipe name, default nexus-manager), NEXUS_CONFIG (config file),
        NEXUS_MANAGER_UI_PORT (Manager window port, default 5090), NEXUS_LOG_LEVEL (stderr log level, default Information).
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
            case "ui":
                return await UiCommand.RunAsync(new ControlClient(names), Console.Out, Console.Error);
            case "sessions":
                return await SessionsCommand.RunAsync(new ControlClient(names), Console.Out, Console.Error);
            case "session":
                return await SessionCommand.RunAsync(args[1..], new ControlClient(names), ConfigStore.FromEnvironment(),
                    Console.Out, Console.Error);
            case "project":
                return ProjectCommand.Run(args[1..], ConfigStore.FromEnvironment(), Console.Out, Console.Error,
                    Credentials.CredentialStores.ForThisMachine());
            case "login":
                return LoginCommand.Run(args[1..], ConfigStore.FromEnvironment(), Credentials.CredentialStores.ForThisMachine(),
                    Console.Out, Console.Error);
            case "config":
                return ConfigCommand.Run(args[1..], ConfigStore.FromEnvironment(), Console.Out, Console.Error);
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
            .WithTools<WriteTools>()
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
        Console.Error.WriteLine($"Nexus Manager listening on pipe '{names.Registry}'. Manager window: " +
            $"http://localhost:{host.Services.GetRequiredService<Ui.ManagerWindow>().Port}/ (open it with `nexus ui`). Ctrl+C to stop.");
        await host.WaitForShutdownAsync();
        return 0;
    }
}
