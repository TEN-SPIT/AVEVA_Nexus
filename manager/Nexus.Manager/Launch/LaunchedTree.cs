namespace Nexus.Manager.Launch;

/// <summary>A Windows Job Object holding the processes of one launch (see <see cref="WindowsJob"/>).</summary>
public interface IProcessJob : IDisposable
{
    IReadOnlyList<int> Pids();

    void Terminate();
}

/// <summary>
/// The processes of one launch: the Job Object when the launcher could put the root in one, and always the process
/// tree followed by parent pid (it also catches a child that left the job, and works alone when there is no job).
/// </summary>
public sealed class LaunchedTree(ProcessTree tree, int rootPid, IProcessJob? job) : ILaunchedProcess
{
    public string Mechanism => job is null ? "tree" : "job";

    public int RootPid { get; } = rootPid;

    public bool IsAlive => tree.IsAlive;

    public IReadOnlyCollection<ProcessIdentity> Members => tree.Members;

    public void Refresh() => tree.Refresh(JobPids());

    public void Adopt(int pid) => tree.Add(pid);

    public void Kill()
    {
        Refresh();
        try
        {
            job?.Terminate();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // the tree below still kills them one by one
        }
        tree.Kill();
    }

    private IReadOnlyList<int> JobPids()
    {
        try
        {
            return job?.Pids() ?? [];
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return [];
        }
    }

    public void Dispose() => job?.Dispose();
}
