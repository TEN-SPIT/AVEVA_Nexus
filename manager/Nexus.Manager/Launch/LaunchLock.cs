namespace Nexus.Manager.Launch;

/// <summary>A lock file in the runtime's run folder, shared by every Nexus process on this PC.</summary>
public static class LaunchLock
{
    public static async Task<IDisposable> AcquireAsync(string runtime, TimeSpan timeout, CancellationToken ct)
    {
        var folder = Path.Combine(runtime, "run");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, ".launch.lock");
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (DateTime.UtcNow < until)
            {
                await Task.Delay(500, ct);
            }
            catch (IOException)
            {
                throw new InvalidOperationException("Another E3D is still being opened by Nexus; try again in a minute.");
            }
        }
    }
}
