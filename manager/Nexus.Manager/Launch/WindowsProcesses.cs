using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Nexus.Manager.Launch;

/// <summary>
/// Starts E3D the way launcher/Start-Nexus.ps1 does: <c>Win32_Process.Create</c> (WMI). The process is created by the
/// WMI service, not as a child of the Manager: it is outside the Manager's (and Claude Code's) process tree and job,
/// has no inherited console or handles, and keeps running when the Manager or Claude Code exits. Started with
/// Process.Start / Start-Process from inside Claude Code, des.exe failed with "Unable to open communications file to
/// read"; through WMI it works. CreateProcess from the Manager would recreate that situation, so it is not used.
///
/// The root (cmd.exe) is created suspended (Win32_ProcessStartup.CreateFlags), put in a Job Object of the Manager and
/// only then resumed, so mon.exe, des.exe and every helper start inside the job. The job does not kill on close (the
/// session outlives the Manager) and lets a child break away (E3D must never fail to start because of it); the
/// parent-pid tree (<see cref="ProcessTree"/>) follows such a child, and works alone when the job cannot be used.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WmiSessionLauncher(IProcessTable? table = null) : ISessionLauncher
{
    private const uint CreateSuspended = 0x4;
    private readonly IProcessTable table = table ?? new WindowsProcessTable();

    public ILaunchedProcess Start(LaunchCommand command)
    {
        uint pid;
        try
        {
            using var processClass = new ManagementClass(@"root\cimv2", "Win32_Process", null);
            using var startupClass = new ManagementClass(@"root\cimv2", "Win32_ProcessStartup", null);
            using var startup = startupClass.CreateInstance();
            startup["CreateFlags"] = CreateSuspended;
            using var input = processClass.GetMethodParameters("Create");
            input["CommandLine"] = command.CommandLine;
            input["CurrentDirectory"] = command.WorkingDirectory;
            input["ProcessStartupInformation"] = startup;
            using var output = processClass.InvokeMethod("Create", input, null);
            var code = Convert.ToUInt32(output["ReturnValue"]);
            if (code != 0)
                throw new LaunchException($"Win32_Process.Create failed (code {code}). E3D was not started.");
            pid = Convert.ToUInt32(output["ProcessId"]);
        }
        catch (ManagementException e)
        {
            throw new LaunchException($"Win32_Process.Create failed: {e.Message}. E3D was not started.");
        }
        catch (COMException e)
        {
            throw new LaunchException($"WMI is not available: {e.Message}. E3D was not started.");
        }

        WindowsJob? job = null;
        try
        {
            job = WindowsJob.Create();
            if (!job.TryAssign((int)pid))
            {
                job.Dispose();
                job = null;
            }
        }
        catch (Win32Exception)
        {
            job?.Dispose();
            job = null;
        }
        var tree = new ProcessTree(table);
        tree.Add((int)pid);
        WindowsJob.ResumeProcess((int)pid);
        var launched = new LaunchedTree(tree, (int)pid, job);
        launched.Refresh();
        return launched;
    }

    public ILaunchedProcess Reattach(IEnumerable<ProcessIdentity> known)
    {
        var tree = new ProcessTree(table);
        var list = known.ToList();
        tree.AddKnown(list);
        return new LaunchedTree(tree, list.FirstOrDefault()?.Pid ?? 0, null);
    }
}

/// <summary>A Job Object: no kill on close, breakaway allowed; terminated by the Manager on stop.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsJob : IProcessJob
{
    private readonly SafeFileHandle handle;

    private WindowsJob(SafeFileHandle handle) => this.handle = handle;

    public static WindowsJob Create()
    {
        var handle = Native.CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject failed");
        var limits = new Native.ExtendedLimitInformation
        {
            BasicLimitInformation = new Native.BasicLimitInformation { LimitFlags = Native.JobObjectLimitBreakawayOk },
        };
        if (!Native.SetInformationJobObject(handle, Native.JobObjectExtendedLimitInformation, ref limits,
                (uint)Marshal.SizeOf<Native.ExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error, "SetInformationJobObject failed");
        }
        return new WindowsJob(handle);
    }

    public bool TryAssign(int pid)
    {
        using var process = Native.OpenProcess(Native.ProcessSetQuota | Native.ProcessTerminate, false, (uint)pid);
        return !process.IsInvalid && Native.AssignProcessToJobObject(handle, process);
    }

    public IReadOnlyList<int> Pids()
    {
        // JOBOBJECT_BASIC_PROCESS_ID_LIST: two DWORDs, then ULONG_PTR ids.
        const int capacity = 1024;
        var size = 8 + capacity * IntPtr.Size;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!Native.QueryInformationJobObject(handle, Native.JobObjectBasicProcessIdList, buffer, (uint)size, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "QueryInformationJobObject failed");
            var count = Marshal.ReadInt32(buffer, 4);
            var pids = new List<int>(count);
            for (var i = 0; i < Math.Min(count, capacity); i++)
                pids.Add((int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size));
            return pids;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Terminate()
    {
        if (!Native.TerminateJobObject(handle, 1))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "TerminateJobObject failed");
    }

    /// <summary>Resumes the threads of a process created suspended (only its own threads).</summary>
    public static void ResumeProcess(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            foreach (System.Diagnostics.ProcessThread thread in process.Threads)
            {
                using var t = Native.OpenThread(Native.ThreadSuspendResume, false, (uint)thread.Id);
                if (!t.IsInvalid)
                    Native.ResumeThread(t);
            }
        }
        catch (ArgumentException)
        {
            // already gone
        }
    }

    public void Dispose() => handle.Dispose();

    private static class Native
    {
        public const uint ProcessSetQuota = 0x0100;
        public const uint ProcessTerminate = 0x0001;
        public const uint ThreadSuspendResume = 0x0002;
        public const int JobObjectBasicProcessIdList = 3;
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint JobObjectLimitBreakawayOk = 0x00000800;

        [StructLayout(LayoutKind.Sequential)]
        public struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimitInformation info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, uint length, out uint returned);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeFileHandle OpenThread(uint access, bool inherit, uint threadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(SafeFileHandle thread);
    }
}

/// <summary>Toolhelp32 process snapshot (pid, parent pid, name) plus each process's start time.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessTable : IProcessTable
{
    public IReadOnlyList<ProcessEntry> Snapshot()
    {
        var entries = new List<ProcessEntry>();
        using var snapshot = Native.CreateToolhelp32Snapshot(Native.SnapProcess, 0);
        if (snapshot.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateToolhelp32Snapshot failed");
        var entry = new Native.ProcessEntry32 { Size = (uint)Marshal.SizeOf<Native.ProcessEntry32>() };
        if (!Native.Process32FirstW(snapshot, ref entry))
            return entries;
        do
            entries.Add(new ProcessEntry((int)entry.ProcessId, (int)entry.ParentProcessId, StartTime((int)entry.ProcessId), entry.ExeFile));
        while (Native.Process32NextW(snapshot, ref entry));
        return entries;
    }

    public bool Kill(ProcessIdentity process)
    {
        using var handle = Native.OpenProcess(Native.ProcessTerminate | Native.ProcessQueryLimited, false, (uint)process.Pid);
        if (handle.IsInvalid || StartTime(handle) is not { } start || Math.Abs((start - process.StartUtc).TotalMilliseconds) >= 50)
            return false;
        return Native.TerminateProcess(handle, 1);
    }

    private static DateTime? StartTime(int pid)
    {
        using var handle = Native.OpenProcess(Native.ProcessQueryLimited, false, (uint)pid);
        return handle.IsInvalid ? null : StartTime(handle);
    }

    private static DateTime? StartTime(SafeFileHandle handle) =>
        Native.GetProcessTimes(handle, out var created, out _, out _, out _) ? DateTime.FromFileTimeUtc(created) : null;

    private static class Native
    {
        public const uint SnapProcess = 0x2;
        public const uint ProcessTerminate = 0x0001;
        public const uint ProcessQueryLimited = 0x1000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct ProcessEntry32
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetProcessTimes(SafeFileHandle process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
    }
}
