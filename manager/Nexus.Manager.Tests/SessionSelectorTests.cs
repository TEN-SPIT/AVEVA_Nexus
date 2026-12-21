using ModelContextProtocol;
using Nexus.Manager.Registry;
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

    // ---- protocol v2: sessions that are present but off ----

    private static Session Off(string id, int port = 5001, string? project = "DEMO", string? module = "DESIGN") =>
        Sessions.Make(id, port, project, module) with { Enabled = false, Port = null, BaseUrl = null };

    [Fact]
    public async Task Only_sessions_with_nexus_on_are_picked_by_default()
    {
        var selector = new SessionSelector(new FixedSessions(Off("off-1"), Sessions.Make("on-1", 5002)));

        Assert.Equal("on-1", (await selector.ResolveAsync(null, None)).SessionId);
    }

    [Fact]
    public async Task A_session_that_is_off_is_a_clear_error()
    {
        var selector = new SessionSelector(new FixedSessions(Off("off-1"), Sessions.Make("on-1", 5002)));

        var named = await Assert.ThrowsAsync<McpException>(() => selector.ResolveAsync("off-1", None));
        Assert.Contains("Nexus is off in session off-1", named.Message);
        Assert.Contains("nexus ui", named.Message);

        var only = new SessionSelector(new FixedSessions(Off("off-1")));
        Assert.Contains("Nexus is off in session off-1", (await Assert.ThrowsAsync<McpException>(() => only.ResolveAsync(null, None))).Message);

        var all = new SessionSelector(new FixedSessions(Off("off-1"), Off("off-2", 5002)));
        Assert.Contains("Manager window", (await Assert.ThrowsAsync<McpException>(() => all.ResolveAsync(null, None))).Message);
    }

    [Fact]
    public async Task Use_session_may_pick_a_session_that_is_off_but_calls_fail_until_it_is_on()
    {
        var sessions = new FixedSessions(Off("off-1"), Sessions.Make("on-1", 5002));
        var selector = new SessionSelector(sessions);

        Assert.False((await selector.UseAsync("off-1", None)).Enabled);
        await Assert.ThrowsAsync<McpException>(() => selector.ResolveAsync(null, None));

        sessions.Sessions[0] = Sessions.Make("off-1");
        Assert.Equal("off-1", (await selector.ResolveAsync(null, None)).SessionId);
    }

    [Fact]
    public async Task Project_module_prefers_the_one_session_with_nexus_on()
    {
        var selector = new SessionSelector(new FixedSessions(Off("off-1"), Sessions.Make("on-1", 5002)));

        Assert.Equal("on-1", (await selector.ResolveAsync("DEMO/DESIGN", None)).SessionId);
    }
}
