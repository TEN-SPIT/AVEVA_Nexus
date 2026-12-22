using Nexus.Manager.Launch;
using Xunit;

namespace Nexus.Manager.Tests;

public class LaunchCheckTests
{
    private static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"B:\e3d\launch.init"] = "set X=1\r\ncall \"B:\\e3d\\setproject.bat\"\r\n",
        [@"B:\e3d\setproject.bat"] = "call B:\\e3d\\evarsKEM.bat\r\n",
        [@"B:\e3d\evarsKEM.bat"] = "SET KEM000=B:\\kem\\kem000\r\nSET KEMISO=B:\\kem\\kemiso\r\nSET KEMMAC=B:\\kem\\kemmac\r\n",
    };

    private static LaunchCheck Check(string code, string? init, string? mon = @"B:\e3d\mon.exe") =>
        LaunchCheck.Of(code, new LaunchSettings(init, mon, "PROD", "E3D"), new Dictionary<string, string>(),
            f => Files.TryGetValue(f, out var t) ? t : null, f => f == @"B:\e3d\mon.exe");

    [Fact]
    public void An_init_whose_chain_defines_the_project_can_start_it_and_names_the_missing_usual_folders()
    {
        var c = Check("kem", @"B:\e3d\launch.init");
        Assert.True(c.CanStart);
        Assert.Equal("unconfirmed", c.Word);
        Assert.Contains("KEMPIC", c.Summary);
    }

    [Fact]
    public void An_init_that_does_not_define_the_project_cannot_start_it()
    {
        var c = Check("CAR", @"B:\e3d\launch.init");
        Assert.False(c.CanStart);
        Assert.Equal("invalid", c.Word);
        Assert.Contains("CAR000", c.Summary);
    }

    [Fact]
    public void Missing_files_are_problems()
    {
        Assert.Contains("No se puede leer", Check("KEM", @"B:\nope.init").Summary);
        Assert.Contains("Falta el fichero de arranque", Check("KEM", null).Summary);
        Assert.Contains("No existe", Check("KEM", @"B:\e3d\launch.init", @"B:\other\mon.exe").Summary);
    }

    [Fact]
    public void A_mon_command_line_gives_product_module_and_init()
    {
        var l = OpenE3dLaunch.Parse("\"B:\\AVEVA\\mon.exe\" PROD E3D init \"B:\\x y\\launch.init\" CONSOLE", @"B:\AVEVA\mon.exe");
        Assert.Equal(new LaunchSettings(@"B:\x y\launch.init", @"B:\AVEVA\mon.exe", "PROD", "E3D"), l);
        Assert.Null(OpenE3dLaunch.Parse("\"B:\\AVEVA\\des.exe\" -modswitch -tty -module=78", @"B:\AVEVA\des.exe"));
    }

    [Fact]
    public void Icons_that_open_the_project_come_first_and_copies_last()
    {
        var good = new LaunchSettings(@"B:\e3d\launch.init", @"B:\e3d\mon.exe", "PROD", "E3D");
        var icons = new List<OpenE3dLaunch.Shortcut>
        {
            new("Other", new LaunchSettings(@"B:\nope.init", @"B:\e3d\mon.exe", "PROD", "E3D")),
            new("KEM-3D - Copy", good),
            new("Generic", good),
            new("KEM-3D", good),
        };
        var found = OpenE3dLaunch.ShortcutsFor("KEM", icons, new Dictionary<string, string>(),
            f => Files.TryGetValue(f, out var t) ? t : null);
        Assert.Equal(["KEM-3D", "KEM-3D - Copy", "Generic"], found.Select(s => s.Name));
    }

    [Fact]
    public void A_draft_from_an_open_E3D_gets_a_free_name()
    {
        var d = RuntimeFolder.Draft(["KEM_001-DES"], "kem", "/001-DES", "Design", "system");
        Assert.Equal(new RuntimeProject("KEM_001-DES-2", "KEM", "/001-DES", "DESIGN", "SYSTEM", "password"), d);
        var blank = RuntimeFolder.Draft([], null, null, null, null);
        Assert.Equal("NUEVO", blank.Name);
        Assert.Equal("DESIGN", blank.Module);
    }

    [Fact]
    public void Saving_launch_settings_writes_them_and_blank_ones_are_removed()
    {
        var runtime = Path.Combine(Path.GetTempPath(), "nexus-launch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(runtime, "config"));
        try
        {
            File.WriteAllText(Path.Combine(runtime, "config", "projects.json"),
                """{ "A": { "project": "CAR", "init": "B:/old.init", "mon": "B:/mon.exe", "product": "PROD", "module3d": "3D", "module": "DESIGN", "auth": "password" } }""");
            var p = new RuntimeProject("B", "KEM", "/X", "DESIGN", "SYSTEM", "password");
            RuntimeFolder.Save(runtime, p, null, new LaunchSettings("B:/kem.init", "B:/mon.exe", "PROD", null));
            Assert.Equal(new LaunchSettings("B:/kem.init", "B:/mon.exe", "PROD", null), RuntimeFolder.LaunchOf(runtime, "B"));
            Assert.Equal("B:/old.init", RuntimeFolder.LaunchOf(runtime, "A").Init);
            Assert.Equal("B:/old.init", RuntimeFolder.LaunchOf(runtime, "new one").Init); // a new project starts from the first
        }
        finally { Directory.Delete(runtime, true); }
    }
}
