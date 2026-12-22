using Microsoft.Extensions.Hosting;
using Nexus.Manager;
using Nexus.Manager.Pipes;

namespace Nexus.App;

/// <summary>
/// The Nexus program: the open E3D sessions, Nexus on/off and read-only/edit in each, and background sessions.
/// It also runs the session registry when no other Nexus Manager does, so it works on its own.
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        var names = PipeNames.FromEnvironment();
        using var host = ManagerServices.CreateBuilder(names).Build();
        host.StartAsync().GetAwaiter().GetResult();
        try
        {
            Application.Run(new MainForm(names,
                Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                    .GetRequiredService<Nexus.Manager.Sessions.ManagerHost>(host.Services)));
        }
        finally
        {
            host.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }
    }
}
