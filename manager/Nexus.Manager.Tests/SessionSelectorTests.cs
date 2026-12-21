using ModelContextProtocol;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Tests;

public class SessionSelectorTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task No_session_is_an_error()
    {
        var selector = new SessionSelector(new FixedSessions());

        var error = await Assert.ThrowsAsync<McpException>(() => selector.ResolveAsync(null, None));
        Assert.Contains("No E3D session", error.Message);
    }

    [Fact]
    public async Task The_only_session_is_used()
    {
        var selector = new SessionSelector(new FixedSessions(Sessions.Make("aaaa-1")));

        Assert.Equal("aaaa-1", (await selector.ResolveAsync(null, None)).SessionId);
    }

    [Fact]
    public async Task Several_sessions_without_choice_is_an_error_that_lists_them()
    {
        var selector = new SessionSelector(new FixedSessions(Sessions.Make("aaaa-1"), Sessions.Make("bbbb-2", 5002)));

        var error = await Assert.ThrowsAsync<McpException>(() => selector.ResolveAsync(null, None));
        Assert.Contains("aaaa-1", error.Message);
        Assert.Contains("bbbb-2", error.Message);
    }

    [Theory]
    [InlineData("bbbb-2")]
    [InlineData("BBBB-2")]
    [InlineData("bb")]
    [InlineData("other/draw")]
    public async Task Explicit_session_by_id_prefix_or_project_module(string key)
    {
        var selector = new SessionSelector(new FixedSessions(
            Sessions.Make("aaaa-1"), Sessions.Make("bbbb-2", 5002, project: "OTHER", module: "DRAW")));

        Assert.Equal("bbbb-2", (await selector.ResolveAsync(key, None)).SessionId);
    }

    [Fact]
    public async Task Ambiguous_prefix_and_unknown_key_are_errors()
    {
        var selector = new SessionSelector(new FixedSessions(Sessions.Make("ab-1"), Sessions.Make("ab-2", 5002)));

        Assert.Contains("several", (await Assert.ThrowsAsync<McpException>(() => selector.ResolveAsync("ab", None))).Message);
        Assert.Contains("No session matches", (await Assert.ThrowsAsync<McpException>(() => selector.ResolveAsync("zz", None))).Message);
        Assert.Contains("several", (await Assert.ThrowsAsync<McpException>(() => selector.ResolveAsync("DEMO/DESIGN", None))).Message);
    }

    [Fact]
    public async Task Sessions_with_nexus_off_are_never_chosen()
    {
        var off = Sessions.Make("aaaa-1") with { Enabled = false, Port = 0, BaseUrl = "" };
        var selector = new SessionSelector(new FixedSessions(off, Sessions.Make("bbbb-2", 5002)));

        Assert.Equal("bbbb-2", (await selector.ResolveAsync(null, None)).SessionId);
        Assert.Contains("Nexus is off", (await Assert.ThrowsAsync<McpException>(() => selector.ResolveAsync("aaaa", None))).Message);
        Assert.Contains("Nexus is off", (await Assert.ThrowsAsync<McpException>(() => selector.UseAsync("aaaa", None))).Message);
        Assert.Contains("off in every", (await Assert.ThrowsAsync<McpException>(
            () => new SessionSelector(new FixedSessions(off)).ResolveAsync(null, None))).Message);
    }

    [Fact]
    public async Task Use_session_sticks_until_that_session_is_gone()
    {
        var source = new FixedSessions(Sessions.Make("aaaa-1"), Sessions.Make("bbbb-2", 5002));
        var selector = new SessionSelector(source);

        await selector.UseAsync("bbbb", None);
        Assert.Equal("bbbb-2", (await selector.ResolveAsync(null, None)).SessionId);
        Assert.Equal("aaaa-1", (await selector.ResolveAsync("aaaa", None)).SessionId); // explicit wins

        source.Sessions.RemoveAt(1);
        Assert.Equal("aaaa-1", (await selector.ResolveAsync(null, None)).SessionId);
    }
}
