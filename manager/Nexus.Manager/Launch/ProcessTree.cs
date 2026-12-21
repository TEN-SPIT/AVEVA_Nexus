namespace Nexus.Manager.Launch;

/// <summary>
/// The process tree of one launch, followed by parent pid in repeated snapshots: cmd.exe -&gt; mon.exe -&gt;
/// des.exe / cata.exe (and their PDMSConsole.exe helpers). A process joins when its parent is a member (alive, or
/// seen alive earlier: mon.exe exits right after starting des.exe) and it started after that parent; that start
/// time check is what keeps a reused pid out. Killing affects members only, each checked again against its start time,
/// so no other E3D on the machine (the person's own, or another launch) is ever touched.
/// </summary>
public sealed class ProcessTree(IProcessTable table)
{
    private readonly Dictionary<int, ProcessIdentity> alive = [];
    private readonly Dictionary<int, ProcessIdentity> exited = [];
    private readonly Lock gate = new();

    public bool IsAlive
    {
        get
        {
            lock (gate)
                return alive.Count > 0;
        }
    }

    public IReadOnlyCollection<ProcessIdentity> Members
    {
        get
        {
            lock (gate)
                return [.. alive.Values, .. exited.Values];
        }
    }

    public IReadOnlyCollection<ProcessIdentity> Alive
    {
        get
        {
            lock (gate)
                return [.. alive.Values];
        }
    }

    /// <summary>Adds a process known to be ours (the root, a Job Object member, a registered E3D) if it still runs.</summary>
    public void Add(int pid) => Refresh([pid]);

    /// <summary>Adds processes recorded by an earlier Manager; each joins only if it still runs with the same start time.</summary>
    public void AddKnown(IEnumerable<ProcessIdentity> known)
    {
        var snapshot = table.Snapshot().DistinctBy(e => e.Pid).ToDictionary(e => e.Pid);
        lock (gate)
            foreach (var k in known)
                if (snapshot.TryGetValue(k.Pid, out var e) && e.StartUtc is { } start && Same(start, k.StartUtc))
                    alive[k.Pid] = k;
                else if (!snapshot.ContainsKey(k.Pid))
                    exited[k.Pid] = k;
        Refresh([]);
    }

    public void Refresh(IEnumerable<int>? extra = null)
    {
        var snapshot = table.Snapshot();
        var byPid = snapshot.DistinctBy(e => e.Pid).ToDictionary(e => e.Pid);
        lock (gate)
        {
            foreach (var pid in extra ?? [])
                if (!alive.ContainsKey(pid) && byPid.TryGetValue(pid, out var e) && e.StartUtc is { } start)
                {
                    alive[pid] = new ProcessIdentity(pid, start);
                    exited.Remove(pid);
                }
            // Members that exited, or whose pid now belongs to another process.
            foreach (var (pid, member) in alive.ToList())
                if (!byPid.TryGetValue(pid, out var e) || e.StartUtc is not { } start || !Same(start, member.StartUtc))
                {
                    alive.Remove(pid);
                    exited[pid] = member;
                }
            // A dead member's pid that is in use again by an unrelated process can no longer be a parent.
            foreach (var (pid, member) in exited.ToList())
                if (byPid.TryGetValue(pid, out var e) && e.StartUtc is { } start && !Same(start, member.StartUtc))
                    exited.Remove(pid);
            bool added;
            do
            {
                added = false;
                foreach (var e in snapshot)
                {
                    if (alive.ContainsKey(e.Pid) || e.StartUtc is not { } start || e.ParentPid == e.Pid)
                        continue;
                    var parent = alive.GetValueOrDefault(e.ParentPid) ?? exited.GetValueOrDefault(e.ParentPid);
                    if (parent is null || start.AddMilliseconds(50) < parent.StartUtc)
                        continue;
                    alive[e.Pid] = new ProcessIdentity(e.Pid, start);
                    exited.Remove(e.Pid);
                    added = true;
                }
            }
            while (added);
        }
    }

    /// <summary>Kills every live member (children first: newest first), each only if its start time still matches.</summary>
    public int Kill()
    {
        Refresh();
        var killed = 0;
        foreach (var member in Alive.OrderByDescending(m => m.StartUtc))
            if (table.Kill(member))
                killed++;
        Refresh();
        return killed;
    }

    /// <summary>Start times read twice may differ by rounding.</summary>
    private static bool Same(DateTime a, DateTime b) => Math.Abs((a - b).TotalMilliseconds) < 50;
}
