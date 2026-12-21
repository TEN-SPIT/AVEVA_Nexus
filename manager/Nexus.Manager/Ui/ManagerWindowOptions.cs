namespace Nexus.Manager.Ui;

/// <summary>Where the Manager window listens: http://localhost:<see cref="Port"/>/ (NEXUS_MANAGER_UI_PORT, default 5090).</summary>
public sealed record ManagerWindowOptions(int Port)
{
    public const int DefaultPort = 5090;

    public static ManagerWindowOptions FromEnvironment() =>
        new(int.TryParse(Environment.GetEnvironmentVariable("NEXUS_MANAGER_UI_PORT"), out var port) && port is > 0 and <= 65535
            ? port
            : DefaultPort);
}
