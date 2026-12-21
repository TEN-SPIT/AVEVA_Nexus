using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nexus.Manager.Control;
using Nexus.Manager.Pipes;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Cli;

public static class CommandLine
{
    private const string Usage = """
        Usage: nexus <command>

          serve                       session registry only, no MCP (to keep it running in the background)
          sessions                    list the E3D sessions registered with the running Manager

        Environment: NEXUS_MANAGER_PIPE (pipe name, default nexus-manager),
        NEXUS_LOG_LEVEL (stderr log level, default Information).
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        var names = PipeNames.FromEnvironment();
        switch (args.FirstOrDefault())
        {
            case "serve":
                return await ServeAsync(names);
            case "sessions":
                return await SessionsCommand.RunAsync(new ControlClient(names), Console.Out, Console.Error);
            case null or "help" or "-h" or "--help":
                Console.Out.WriteLine(Usage);
                return args.Length == 0 ? 1 : 0;
            default:
                Console.Error.WriteLine($"Unknown command '{args[0]}'.\n\n{Usage}");
                return 1;
        }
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
