using Nexus.Manager.Cli;
using Nexus.Manager.Config;

namespace Nexus.Manager.Tests;

public sealed class ConfigTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("nexus-config-").FullName;
    private ConfigStore Store => new(Path.Combine(directory, "sub", "config.json"));

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void Missing_file_is_an_empty_config()
    {
        Assert.Empty(Store.Load().Projects);
    }

    [Fact]
    public void Round_trip_keeps_every_field_and_ignores_case_of_names()
    {
        var config = new ManagerConfig();
        config.Projects["DEMO"] = new ProjectConfig
        {
            Project = "DEMO", Product = "E3D", Module3d = "DESIGN", Module = "DESIGN", Mdb = "/DEMO", User = "SYSTEM",
            Auth = "password", Init = @"C:\Program Files\AVEVA\E3Dinit.cmd", Mon = @"C:\Program Files\AVEVA\mon.exe",
        };
        Store.Save(config);

        var loaded = Store.Load();

        Assert.Equal(config.Projects["DEMO"], loaded.Projects["demo"]);
        var text = File.ReadAllText(Store.Path);
        Assert.Contains("\"module3d\"", text);
        Assert.DoesNotContain("port", text);
        Assert.DoesNotContain("password\":", text);
    }

    [Fact]
    public void Project_command_adds_lists_and_removes()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(0, ProjectCommand.Run(["add", "DEMO", "--mdb", "/DEMO", "--user", "SYSTEM"], Store, output, error));
        Assert.Equal(0, ProjectCommand.Run(["list"], Store, output, error));
        Assert.Contains("/DEMO", output.ToString());
        var project = Store.Load().Projects["DEMO"];
        Assert.Equal(("DEMO", "E3D", "DESIGN", "/DEMO", "SYSTEM"), (project.Project, project.Product, project.Module, project.Mdb, project.User));

        Assert.Equal(1, ProjectCommand.Run(["add", "X", "--password", "nope"], Store, output, error));
        Assert.Equal(0, ProjectCommand.Run(["remove", "demo"], Store, output, error));
        Assert.Empty(Store.Load().Projects);
        Assert.Equal(1, ProjectCommand.Run(["remove", "DEMO"], Store, output, error));
    }
}
