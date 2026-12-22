using Nexus.Manager.Launch;
using Xunit;

namespace Nexus.Manager.Tests;

public sealed class BatchEnvTests
{
    private static Func<string, string?> Files(Dictionary<string, string> files) =>
        f => files.TryGetValue(f.Replace('/', '\\'), out var t) ? t : null;

    [Fact]
    public void Follows_set_and_call_lines_and_expands_variables()
    {
        var files = new Dictionary<string, string>
        {
            [@"B:\proj\launch.init"] = "rem SET CAF_ADDINS_PATH=X\r\nset ROOT=B:\\proj\r\n@call %ROOT%\\user.bat arg\r\nif exist \"B:\\none.bat\" call \"B:\\none.bat\"\r\n",
            [@"B:\proj\user.bat"] = "SET CAF_ADDINS_PATH=\\\\server\\Addins;%LOCAL%\\addins\r\necho set CAF_ADDINS_PATH=nope\r\n",
        };
        var env = BatchEnv.Scan(@"B:\proj\launch.init", new Dictionary<string, string> { ["LOCAL"] = @"A:\me" }, Files(files));
        Assert.Equal(@"\\server\Addins;A:\me\addins", env["CAF_ADDINS_PATH"]);
    }

    [Fact]
    public void Unknown_variables_are_empty_and_dp0_is_the_file_folder()
    {
        Assert.Equal(@"B:\a\x;", BatchEnv.Expand("%~dp0x;%NOPE%", new Dictionary<string, string>(), @"B:\a"));
    }

    [Fact]
    public void A_call_loop_stops()
    {
        var files = new Dictionary<string, string> { [@"B:\a.bat"] = "set N=1\r\ncall %HERE%\\a.bat\r\n" };
        Assert.Equal("1", BatchEnv.Scan(@"B:\a.bat", new Dictionary<string, string> { ["HERE"] = "B:" }, Files(files))["N"]);
    }
}

public sealed class AddinSetupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "nexus-addin-" + Guid.NewGuid().ToString("N")[..8]);
    private string Dir(string name) { var d = Path.Combine(root, name); Directory.CreateDirectory(d); return d; }
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    private AddinPackage Package(string version, string content)
    {
        var d = Dir(Path.Combine("pkg", version));
        File.WriteAllText(Path.Combine(d, AddinPackage.DllName), content);
        File.WriteAllText(Path.Combine(d, "Newtonsoft.Json.dll"), "json");
        return AddinPackage.Of(d);
    }

    private static string List(string dll) =>
        $"<?xml version=\"1.0\"?><ArrayOfString><string>{dll}</string></ArrayOfString>";

    private AddinStatus Check(AddinSetup setup, string addinsPath, AddinPackage? package) =>
        setup.Check(null, null, package, new Dictionary<string, string> { ["CAF_ADDINS_PATH"] = addinsPath });

    [Fact]
    public void Missing_then_installed_is_ok_and_remove_puts_back_exactly_what_was_there()
    {
        var addins = Dir("addins");
        var other = Path.Combine(addins, "DesignAddins.xml");
        File.WriteAllText(other, List(@"someone\Else"));
        var previous = Path.Combine(addins, "ParagonNexusAddins.xml");
        File.WriteAllText(previous, List(@"old\AVEVA_Nexux_Addin"));   // an older registration, ours
        var setup = new AddinSetup(Dir("home"), _ => true);
        var package = Package("1.2.0+abc", "dll v2");

        var before = Check(setup, addins, package);
        Assert.Equal(AddinState.Outdated, before.State);
        Assert.Equal(addins, before.InstallFolder);

        setup.Install(before, package);
        var after = Check(setup, addins, package);
        Assert.Equal(AddinState.Ok, after.State);
        Assert.All(after.Entries, e => Assert.StartsWith(Path.Combine(root, "home", "1.2.0+abc"), e.Dll));
        Assert.True(File.Exists(previous + ".nexus.bak"));
        Assert.Equal(List(@"someone\Else"), File.ReadAllText(other));   // someone else's list untouched

        setup.Remove();
        Assert.Equal(List(@"old\AVEVA_Nexux_Addin"), File.ReadAllText(previous));
        Assert.False(File.Exists(previous + ".nexus.bak"));
        Assert.False(File.Exists(Path.Combine(addins, "DesignNexusAddins.xml")));
        Assert.Equal(AddinState.Outdated, Check(setup, addins, package).State);
    }

    [Fact]
    public void Installing_twice_keeps_the_first_backup()
    {
        var addins = Dir("addins");
        var file = Path.Combine(addins, "DesignNexusAddins.xml");
        File.WriteAllText(file, List(@"original\AVEVA_Nexux_Addin"));
        var setup = new AddinSetup(Dir("home"), _ => true);
        setup.Install(Check(setup, addins, Package("v1", "one")), Package("v1", "one"));
        setup.Install(Check(setup, addins, Package("v2", "two")), Package("v2", "two"));
        setup.Remove();
        Assert.Equal(List(@"original\AVEVA_Nexux_Addin"), File.ReadAllText(file));
    }

    [Fact]
    public void A_file_changed_after_install_is_left_alone()
    {
        var addins = Dir("addins");
        var setup = new AddinSetup(Dir("home"), _ => true);
        var package = Package("v1", "one");
        setup.Install(Check(setup, addins, package), package);
        var file = Path.Combine(addins, "DesignNexusAddins.xml");
        File.WriteAllText(file, "edited by hand");
        Assert.Contains(setup.Remove(), l => l.Contains("no se toca"));
        Assert.Equal("edited by hand", File.ReadAllText(file));
    }

    [Fact]
    public void Network_folders_and_foreign_lists_are_never_written()
    {
        var setup = new AddinSetup(Dir("home"), _ => false);   // every folder counts as a network one
        var addins = Dir("addins");
        var status = Check(setup, addins, Package("v1", "one"));
        Assert.Equal(AddinState.Missing, status.State);
        Assert.Null(status.InstallFolder);
        Assert.Contains("red", status.WhyNoInstall);
        Assert.Throws<InvalidOperationException>(() => setup.Install(status, Package("v1", "one")));

        var local = new AddinSetup(Dir("home2"), _ => true);
        File.WriteAllText(Path.Combine(addins, "DesignAddins.xml"), List(@"x\AVEVA_Nexux_Addin"));
        var foreign = Check(local, addins, Package("v1", "one"));
        Assert.Null(foreign.InstallFolder);
        Assert.Contains("DesignAddins.xml", foreign.WhyNoInstall);
    }

    [Fact]
    public void No_add_ins_path_says_what_to_do()
    {
        var status = Check(new AddinSetup(Dir("home"), _ => true), "", Package("v1", "one"));
        Assert.Equal(AddinState.Missing, status.State);
        Assert.Contains("CAF_ADDINS_PATH", status.WhyNoInstall);
    }

    [Fact]
    public void The_PML_for_an_open_E3D_imports_and_starts_Nexus()
    {
        var pml = AddinSetup.PmlToLoad(Path.Combine("x", "v1"));
        Assert.Contains("import '" + Path.Combine("x", "v1", "AVEVA_Nexux_Addin") + "'", pml);
        Assert.Contains("!!nexusHost.Start()", pml);
    }
}
