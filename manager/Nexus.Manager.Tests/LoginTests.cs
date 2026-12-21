using Nexus.Manager.Cli;
using Nexus.Manager.Config;
using Nexus.Manager.Credentials;

namespace Nexus.Manager.Tests;

public sealed class LoginTests : IDisposable
{
    private const string Secret = "S3cret-pw";
    private readonly string directory = Directory.CreateTempSubdirectory("nexus-login-").FullName;
    private readonly FakeCredentialStore credentials = new();
    private readonly StringWriter output = new();
    private readonly StringWriter error = new();
    private ConfigStore Store => new(Path.Combine(directory, "config.json"));

    public LoginTests()
    {
        var config = new ManagerConfig();
        config.Projects["Car"] = new ProjectConfig { Project = "CARMCP", User = "system", Mdb = "/CAR" };
        config.Projects["Ad"] = new ProjectConfig { Project = "ADPROJ", User = "me", Auth = "windows" };
        Store.Save(config);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void Target_names_are_those_of_credstore_py()
    {
        Assert.Equal("NexusMCP/DEMO/SYSTEM", CredentialTarget.For("demo", "System"));
        Assert.Equal("NexusMCP/CARMCP/SYSTEM", CredentialTarget.For(" CARMCP ", "SYSTEM"));
    }

    [Fact]
    public void Set_stores_under_the_project_code_and_never_prints_the_password()
    {
        string? prompt = null;
        var code = LoginCommand.Run(["set", "car"], Store, credentials, output, error, p => { prompt = p; return Secret; });

        Assert.Equal(0, code);
        Assert.Equal(Secret, credentials.Stored["NexusMCP/CARMCP/SYSTEM"]);
        Assert.Contains("CARMCP", prompt);
        Assert.DoesNotContain(Secret, output.ToString() + error.ToString() + prompt);
        Assert.Contains("NexusMCP/CARMCP/SYSTEM", output.ToString());
    }

    [Fact]
    public void Set_with_another_user_stores_it_and_makes_the_project_use_it()
    {
        Assert.Equal(0, LoginCommand.Run(["set", "Car", "--user", "ADMIN"], Store, credentials, output, error, _ => Secret));

        Assert.True(credentials.Stored.ContainsKey("NexusMCP/CARMCP/ADMIN"));
        Assert.Equal("ADMIN", Store.Load().Projects["Car"].User);
    }

    [Fact]
    public void Remove_deletes_the_credential()
    {
        credentials.Write("CARMCP", "SYSTEM", Secret);
        Assert.Equal(0, LoginCommand.Run(["remove", "Car"], Store, credentials, output, error));
        Assert.Empty(credentials.Stored);
        Assert.Contains("Removed NexusMCP/CARMCP/SYSTEM", output.ToString());
    }

    [Fact]
    public void Windows_auth_needs_no_password()
    {
        Assert.Equal(0, LoginCommand.Run(["set", "Ad"], Store, credentials, output, error, _ => throw new InvalidOperationException("asked")));
        Assert.Empty(credentials.Stored);
        Assert.Contains("Windows authentication", output.ToString());
    }

    [Theory]
    [InlineData("pass word")]
    [InlineData("a&b")]
    [InlineData("50%")]
    [InlineData("quo\"te")]
    public void A_password_that_cannot_go_on_the_E3D_command_line_is_refused(string password)
    {
        Assert.Equal(1, LoginCommand.Run(["set", "Car"], Store, credentials, output, error, _ => password));
        Assert.Empty(credentials.Stored);
        Assert.DoesNotContain(password, output.ToString() + error.ToString());
    }

    [Fact]
    public void Empty_password_or_unknown_project_stores_nothing()
    {
        Assert.Equal(1, LoginCommand.Run(["set", "Car"], Store, credentials, output, error, _ => ""));
        Assert.Equal(1, LoginCommand.Run(["set", "Nope"], Store, credentials, output, error, _ => Secret));
        Assert.Equal(0, LoginCommand.Run(["set", "NEWCODE", "--user", "U"], Store, credentials, output, error, _ => Secret));
        Assert.Equal(["NexusMCP/NEWCODE/U"], credentials.Stored.Keys);
    }

    [Fact]
    public void Project_list_shows_the_login_state_not_the_password()
    {
        credentials.Write("CARMCP", "SYSTEM", Secret);
        Assert.Equal(0, ProjectCommand.Run(["list"], Store, output, error, credentials));
        var text = output.ToString();
        Assert.Contains("stored", text);
        Assert.Contains("windows", text);
        Assert.DoesNotContain(Secret, text);
    }

    [Fact]
    public void Config_set_and_unset_the_launch_settings()
    {
        Assert.Equal(0, ConfigCommand.Run(["set", "runtime", directory], Store, output, error));
        Assert.Equal(0, ConfigCommand.Run(["set", "launch-timeout", "120"], Store, output, error));
        Assert.Equal(1, ConfigCommand.Run(["set", "rundir", "has space"], Store, output, error));
        Assert.Equal(1, ConfigCommand.Run(["set", "launch-timeout", "x"], Store, output, error));
        var config = Store.Load();
        Assert.Equal(directory, config.RuntimeDir);
        Assert.Equal(120, config.LaunchTimeoutSeconds);
        Assert.Equal(2, config.Projects.Count);
        Assert.Equal(0, ConfigCommand.Run(["unset", "runtime"], Store, output, error));
        Assert.Null(Store.Load().RuntimeDir);
        Assert.Equal(0, ConfigCommand.Run(["show"], Store, output, error));
    }
}
