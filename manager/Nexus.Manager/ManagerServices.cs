using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nexus.Manager.AddIn;
using Nexus.Manager.Commands;
using Nexus.Manager.Config;
using Nexus.Manager.Credentials;
using Nexus.Manager.Launch;
using Nexus.Manager.Control;
using Nexus.Manager.Pipes;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;
using Nexus.Manager.Ui;

namespace Nexus.Manager;

public static class ManagerServices
{
    /// <summary>A host with the registry; logs go to stderr only, because stdout may carry MCP.</summary>
    public static HostApplicationBuilder CreateBuilder(PipeNames names)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(
            Enum.TryParse<LogLevel>(Environment.GetEnvironmentVariable("NEXUS_LOG_LEVEL"), true, out var level)
                ? level
                : LogLevel.Information);
        builder.Logging.AddFilter("ModelContextProtocol", LogLevel.Warning); // one line per request otherwise
        builder.Services.Configure<ConsoleLifetimeOptions>(o => o.SuppressStatusMessages = true);
        builder.Services.AddSingleton(names);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IProcessProbe, SystemProcessProbe>();
        builder.Services.AddSingleton<SessionRegistry>();
        builder.Services.AddSingleton<ControlClient>();
        builder.Services.AddSingleton(new AddInConnections());
        builder.Services.AddSingleton<SessionCommands>();
        builder.Services.AddSingleton(_ => ConfigStore.FromEnvironment());
        builder.Services.AddSingleton<AutoEnabler>();
        builder.Services.AddSingleton(_ => CredentialStores.ForThisMachine());
        builder.Services.AddSingleton<ISessionLauncher>(_ =>
            OperatingSystem.IsWindows() ? new WmiSessionLauncher() : new UnsupportedSessionLauncher());
        builder.Services.AddSingleton<IPortProbe, TcpPortProbe>();
        builder.Services.AddSingleton(sp => new LaunchService(
            sp.GetRequiredService<ConfigStore>(), sp.GetRequiredService<ICredentialStore>(),
            sp.GetRequiredService<ISessionLauncher>(), sp.GetRequiredService<SessionRegistry>(),
            sp.GetRequiredService<AddInConnections>(), names, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IPortProbe>(), null, sp.GetRequiredService<ILogger<LaunchService>>()));
        builder.Services.AddSingleton<SessionLaunches>();
        builder.Services.AddSingleton(_ => ManagerWindowOptions.FromEnvironment());
        builder.Services.AddSingleton<ManagerWindow>();
        builder.Services.AddSingleton<ManagerHost>();
        builder.Services.AddSingleton<ISessionSource>(sp => sp.GetRequiredService<ManagerHost>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ManagerHost>());
        builder.Services.AddHostedService<ManagerWindowService>();
        builder.Services.AddSingleton<SessionSelector>();
        builder.Services.AddSingleton<NexusClient>();
        builder.Services.AddSingleton<NexusOperations>();
        builder.Services.AddSingleton<PmlOperations>();
        return builder;
    }
}
