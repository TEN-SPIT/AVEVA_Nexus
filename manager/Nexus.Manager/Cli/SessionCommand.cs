using Nexus.Manager.Config;
using Nexus.Manager.Control;
using Nexus.Manager.Launch;

namespace Nexus.Manager.Cli;

/// <summary><c>nexus session start|stop</c>: asks the running (owner) Manager over the control pipe.</summary>
public static class SessionCommand
{
    private const string Usage = "Usage: nexus session start <project> [--mdb M] [--module M] [--gui] | stop <session>";

    public static async Task<int> RunAsync(string[] args, ControlClient control, ConfigStore config, TextWriter output, TextWriter error)
    {
        switch (args)
        {
            case ["start", var project, .. var rest] when !project.StartsWith("--"):
            {
                string? mdb = null, module = null;
                var gui = false;
                for (var i = 0; i < rest.Length; i++)
                {
                    switch (rest[i])
                    {
                        case "--gui":
                            gui = true;
                            break;
                        case "--mdb" when i + 1 < rest.Length:
                            mdb = rest[++i];
                            break;
                        case "--module" when i + 1 < rest.Length:
                            module = rest[++i];
                            break;
                        default:
                            error.WriteLine(Usage);
                            return 1;
                    }
                }
                var seconds = config.Load().LaunchTimeoutSeconds is > 0 and int s ? s : ManagerConfig.DefaultLaunchTimeoutSeconds;
                output.WriteLine($"Starting {project}{(gui ? " with its window" : " in the background")}, read-only (up to {seconds} s)...");
                var outcome = await control.StartAsync(new LaunchRequest(project, mdb, module, gui),
                    new Lines(error), TimeSpan.FromSeconds(seconds + 60));
                if (outcome is null)
                {
                    error.WriteLine(NoManager);
                    return 1;
                }
                (outcome.Ok ? output : error).WriteLine(outcome.Message);
                return outcome.Ok ? 0 : 1;
            }
            case ["stop", var session]:
            {
                var outcome = await control.StopAsync(session);
                if (outcome is null)
                {
                    error.WriteLine(NoManager);
                    return 1;
                }
                (outcome.Ok ? output : error).WriteLine(outcome.Message);
                return outcome.Ok ? 0 : 1;
            }
            default:
                error.WriteLine(Usage);
                return 1;
        }
    }

    private const string NoManager = "No Nexus Manager is running (start one with `nexus serve`, or let Claude Code start `nexus mcp`).";

    private sealed class Lines(TextWriter to) : IProgress<LaunchProgress>
    {
        public void Report(LaunchProgress value) => to.WriteLine($"  {value.ElapsedSeconds,4} s  {value.Message}");
    }
}
