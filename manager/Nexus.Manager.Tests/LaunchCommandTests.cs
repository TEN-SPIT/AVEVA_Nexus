using Nexus.Manager.Config;
using Nexus.Manager.Launch;

namespace Nexus.Manager.Tests;

public sealed class LaunchCommandTests
{
    private const string Secret = "Pw-123";
    private const string LaunchId = "0f8e2d6a-1111-4222-8333-944455556666";

    private static readonly ProjectConfig Demo = new()
    {
        Project = "DEMO", Product = "E3D", Module3d = "DESIGN", Module = "DESIGN", User = "SYSTEM", Mdb = "/DEMO",
        Init = @"C:\Program Files (x86)\AVEVA\Everything3D3.1\E3Dinit.cmd",
        Mon = @"C:\Program Files (x86)\AVEVA\Everything3D3.1\mon.exe",
    };

    private static LaunchSpec Spec(bool graphical = false, ProjectConfig? project = null, string module = "DESIGN",
        string? mdb = "/DEMO", LaunchLogin? login = null, string runDirectory = @"C:\Temp\nexus\run\x1") => new()
    {
        Project = project ?? Demo, Module = module, Mdb = mdb, Graphical = graphical, LaunchId = LaunchId,
        PipeName = "nexus-manager", AddinImportPath = @"C:\Temp\nexus\versions\1.2.3\AVEVA_Nexux_Addin",
        RunDirectory = runDirectory, Login = login ?? new LaunchLogin("SYSTEM", Secret),
    };

    [Fact]
    public void Tty_command_is_the_one_of_Start_Nexus_ps1_with_the_launch_variables()
    {
        var command = LaunchCommandBuilder.Build(Spec());

        Assert.Equal(
            @"cmd /c cd /d ""C:\Temp\nexus\run\x1"" && set PDMS_CONSOLE_IDENTIFIER=nx0f8e2d6a.&& " +
            $"set NEXUS_LAUNCH_ID={LaunchId}&& set NEXUS_MANAGER_PIPE=nexus-manager&& set NEXUS_READONLY=1&& " +
            @"""C:\Program Files (x86)\AVEVA\Everything3D3.1\mon.exe"" E3D DESIGN init " +
            @"""C:\Program Files (x86)\AVEVA\Everything3D3.1\E3Dinit.cmd"" TTY DEMO SYSTEM/Pw-123 /DEMO " +
            @"$M/C:\Temp\nexus\run\x1\session.pmlmac > ""C:\Temp\nexus\run\x1\stdout.log"" 2>&1",
            command.CommandLine);
        Assert.Equal(command.CommandLine.Replace("SYSTEM/" + Secret, "SYSTEM/***"), command.Redacted);
        Assert.DoesNotContain(Secret, command.Redacted);
        Assert.DoesNotContain(Secret, command.ToString());
        Assert.Equal(@"C:\Temp\nexus\run\x1", command.WorkingDirectory);
        Assert.Equal(@"C:\Temp\nexus\run\x1\stdout.log", command.LogPath);
        Assert.False(command.Graphical);
    }

    [Fact]
    public void Gui_command_is_the_one_of_the_GUI_script_without_TTY_and_read_only()
    {
        var command = LaunchCommandBuilder.Build(Spec(graphical: true, module: "PARAGON", mdb: "/CATA"));

        Assert.Equal(
            $"cmd /c set NEXUS_LAUNCH_ID={LaunchId}&& set NEXUS_MANAGER_PIPE=nexus-manager&& set NEXUS_READONLY=1&& " +
            @"""C:\Program Files (x86)\AVEVA\Everything3D3.1\mon.exe"" E3D DESIGN init " +
            @"""C:\Program Files (x86)\AVEVA\Everything3D3.1\E3Dinit.cmd"" DEMO SYSTEM/Pw-123 /CATA " +
            @"$M/C:\Temp\nexus\run\x1\session.pmlmac",
            command.CommandLine);
        Assert.DoesNotContain(" TTY ", command.CommandLine);
        Assert.DoesNotContain("NEXUS_READONLY=0", command.CommandLine);
        Assert.Equal(@"C:\Program Files (x86)\AVEVA\Everything3D3.1", command.WorkingDirectory);
        Assert.Null(command.LogPath);
        Assert.StartsWith("PARAGON\r\n", command.MacroText);
    }

    [Fact]
    public void Macro_enters_the_module_imports_the_addin_and_starts_Nexus_on_a_free_port()
    {
        var command = LaunchCommandBuilder.Build(Spec());

        var lines = command.MacroText.Split("\r\n");
        Assert.Equal("DESIGN", lines[0]);
        Assert.Equal(@"import 'C:\Temp\nexus\versions\1.2.3\AVEVA_Nexux_Addin'", lines[1]);
        Assert.Contains("!!nexusHost.Start()", lines);
        Assert.DoesNotContain("SetPrefix", command.MacroText); // the add-in picks a free port
        Assert.DoesNotContain(Secret, command.MacroText);
    }

    [Fact]
    public void Windows_auth_passes_the_user_only()
    {
        var command = LaunchCommandBuilder.Build(Spec(login: new LaunchLogin("JDOE", null)));
        Assert.Contains(" TTY DEMO JDOE /DEMO ", command.CommandLine);
        Assert.Equal(command.CommandLine, command.Redacted);
    }

    [Fact]
    public void Optional_module3d_and_mdb_are_left_out()
    {
        var command = LaunchCommandBuilder.Build(Spec(project: Demo with { Module3d = null }, mdb: null));
        Assert.Contains(@"mon.exe"" E3D init ", command.CommandLine);
        Assert.Contains(" TTY DEMO SYSTEM/Pw-123 $M/", command.CommandLine);
    }

    [Theory]
    [InlineData("module", "DESIGN&calc")]
    [InlineData("mdb", "/DEMO MDB")]
    [InlineData("mdb", "/A|B")]
    [InlineData("project", "DE MO")]
    [InlineData("init", @"C:\Temp\%PATH%\init.cmd")]
    [InlineData("mon", @"C:\Temp\""mon.exe")]
    [InlineData("run", @"C:\Temp\with space")]
    [InlineData("password", "a b")]
    [InlineData("password", "a&calc")]
    [InlineData("user", "SYS/TEM")]
    public void Values_cmd_or_PML_would_interpret_are_refused_not_escaped(string field, string value)
    {
        var spec = field switch
        {
            "module" => Spec(module: value),
            "mdb" => Spec(mdb: value),
            "project" => Spec(project: Demo with { Project = value }),
            "init" => Spec(project: Demo with { Init = value }),
            "mon" => Spec(project: Demo with { Mon = value }),
            "run" => Spec(runDirectory: value),
            "password" => Spec(login: new LaunchLogin("SYSTEM", value)),
            _ => Spec(login: new LaunchLogin(value, Secret)),
        };
        var e = Assert.Throws<LaunchException>(() => LaunchCommandBuilder.Build(spec));
        if (field == "password")
            Assert.DoesNotContain(value, e.Message);
    }

    [Fact]
    public void Missing_mon_or_init_says_how_to_set_it()
    {
        var e = Assert.Throws<LaunchException>(() => LaunchCommandBuilder.Build(Spec(project: Demo with { Mon = null })));
        Assert.Contains("--mon", e.Message);
    }

    [Fact]
    public void Addin_comes_from_current_txt_then_bin_then_the_explicit_path()
    {
        var root = Directory.CreateTempSubdirectory("nexus-runtime-").FullName;
        try
        {
            Assert.Throws<LaunchException>(() => AddinLocator.Resolve(new ManagerConfig()));
            Assert.Throws<LaunchException>(() => AddinLocator.Resolve(new ManagerConfig { RuntimeDir = root }));

            Directory.CreateDirectory(Path.Combine(root, "bin"));
            File.WriteAllText(Path.Combine(root, "bin", AddinLocator.DllName), "");
            Assert.Equal(Path.Combine(root, "bin", "AVEVA_Nexux_Addin"), AddinLocator.Resolve(new ManagerConfig { RuntimeDir = root }));

            File.WriteAllText(Path.Combine(root, "current.txt"), "2.0.1\r\n");
            Assert.Throws<LaunchException>(() => AddinLocator.Resolve(new ManagerConfig { RuntimeDir = root }));
            Directory.CreateDirectory(Path.Combine(root, "versions", "2.0.1"));
            File.WriteAllText(Path.Combine(root, "versions", "2.0.1", AddinLocator.DllName), "");
            Assert.Equal(Path.Combine(root, "versions", "2.0.1", "AVEVA_Nexux_Addin"),
                AddinLocator.Resolve(new ManagerConfig { RuntimeDir = root }));

            var explicitDll = Path.Combine(root, "bin", AddinLocator.DllName);
            Assert.Equal(Path.Combine(root, "bin", "AVEVA_Nexux_Addin"),
                AddinLocator.Resolve(new ManagerConfig { RuntimeDir = root, AddinPath = explicitDll }));
            Assert.Throws<LaunchException>(() => AddinLocator.Resolve(new ManagerConfig { AddinPath = Path.Combine(root, "nope") }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
