using Nexus.Manager.Launch;

namespace Nexus.Manager.Tests;

/// <summary>A machine's process list that a test edits; Kill removes the process (when the start time matches).</summary>
public sealed class FakeProcessTable : IProcessTable
{
    private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
    public List<ProcessEntry> Processes { get; } = [];
    public List<int> Killed { get; } = [];

    public ProcessEntry Add(int pid, int parent, string name, int secondsAfterStart)
    {
        var entry = new ProcessEntry(pid, parent, T0.AddSeconds(secondsAfterStart), name);
        Processes.Add(entry);
        return entry;
    }

    public void Exit(int pid) => Processes.RemoveAll(p => p.Pid == pid);

    public IReadOnlyList<ProcessEntry> Snapshot() => [.. Processes];

    public bool Kill(ProcessIdentity process)
    {
        var entry = Processes.FirstOrDefault(p => p.Pid == process.Pid && p.StartUtc == process.StartUtc);
        if (entry is null)
            return false;
        Processes.Remove(entry);
        Killed.Add(process.Pid);
        return true;
    }
}

public sealed class ProcessTreeTests
{
    private readonly FakeProcessTable table = new();

    private void Machine()
    {
        table.Add(4, 0, "System", -1000);
        table.Add(900, 4, "WmiPrvSE.exe", -500);
        table.Add(300, 4, "explorer.exe", -400);
        table.Add(310, 300, "mon.exe", -300);       // the person's own E3D
        table.Add(311, 310, "des.exe", -299);
        table.Add(320, 900, "des.exe", -200);       // another TTY E3D (des.exe -tty), not ours
    }

    [Fact]
    public void Follows_cmd_mon_des_even_after_mon_exits_and_kills_only_that_tree()
    {
        Machine();
        table.Add(1000, 900, "cmd.exe", 0);
        var tree = new ProcessTree(table);
        tree.Add(1000);
        table.Add(1001, 1000, "mon.exe", 1);
        tree.Refresh();
        table.Add(1002, 1001, "des.exe", 2);
        table.Exit(1001);                               // mon.exe starts des.exe and exits
        tree.Refresh();
        table.Add(1003, 1002, "PDMSConsole.exe", 3);
        tree.Refresh();

        Assert.Equal([1000, 1002, 1003], tree.Alive.Select(p => p.Pid).Order());
        Assert.Equal(3, tree.Kill());
        Assert.Equal([1003, 1002, 1000], table.Killed);
        Assert.Contains(table.Processes, p => p.Pid == 311);   // the person's des.exe
        Assert.Contains(table.Processes, p => p.Pid == 320);   // the other TTY des.exe
        Assert.False(tree.IsAlive);
    }

    [Fact]
    public void A_reused_pid_is_not_taken_for_a_member()
    {
        Machine();
        table.Add(2000, 900, "cmd.exe", 0);
        var tree = new ProcessTree(table);
        tree.Add(2000);
        table.Exit(2000);
        tree.Refresh();
        // pid 2000 reused by an unrelated process, which then starts a child
        table.Add(2000, 300, "notepad.exe", 50);
        table.Add(2001, 2000, "child.exe", 51);
        tree.Refresh();
        Assert.False(tree.IsAlive);
        Assert.Equal(0, tree.Kill());
        Assert.Empty(table.Killed);
    }

    [Fact]
    public void A_child_older_than_its_supposed_parent_is_not_adopted()
    {
        Machine();
        table.Add(3000, 900, "cmd.exe", 10);
        var tree = new ProcessTree(table);
        tree.Add(3000);
        table.Add(3001, 3000, "odd.exe", 5); // started before 3000: its parent was another process with that pid
        tree.Refresh();
        Assert.Equal([3000], tree.Alive.Select(p => p.Pid));
    }

    [Fact]
    public void Known_processes_from_an_earlier_Manager_join_only_with_the_same_start_time()
    {
        Machine();
        var des = table.Add(4002, 4001, "des.exe", 2);
        table.Add(4003, 4002, "PDMSConsole.exe", 3);
        var tree = new ProcessTree(table);
        tree.AddKnown([new ProcessIdentity(4002, des.StartUtc!.Value), new ProcessIdentity(311, DateTime.UnixEpoch)]);
        Assert.Equal([4002, 4003], tree.Alive.Select(p => p.Pid).Order());
    }

    private sealed class FakeJob : IProcessJob
    {
        public List<int> Members { get; } = [];
        public bool Terminated { get; private set; }
        public IReadOnlyList<int> Pids() => Members;
        public void Terminate() => Terminated = true;
        public void Dispose() { }
    }

    [Fact]
    public void Job_members_join_the_tree_and_kill_terminates_the_job_and_the_tree()
    {
        Machine();
        table.Add(5000, 900, "cmd.exe", 0);
        table.Add(5005, 4, "breakaway.exe", 3);  // left the parent chain but is in the job
        var job = new FakeJob();
        job.Members.AddRange([5000, 5005]);
        var tree = new ProcessTree(table);
        tree.Add(5000);
        using var launched = new LaunchedTree(tree, 5000, job);
        launched.Refresh();
        Assert.Equal("job", launched.Mechanism);
        Assert.Equal([5000, 5005], launched.Members.Select(p => p.Pid).Order());

        launched.Kill();
        Assert.True(job.Terminated);
        Assert.Equal([5000, 5005], table.Killed.Order());
        Assert.Contains(table.Processes, p => p.Pid == 320);
    }
}
