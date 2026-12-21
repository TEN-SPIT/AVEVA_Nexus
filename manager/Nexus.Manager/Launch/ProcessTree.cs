using System.Runtime.InteropServices;

namespace Nexus.Manager.Launch;

/// <summary>A snapshot of the running processes: id, parent id and executable name (Toolhelp32, Windows only).</summary>
public static partial class ProcessTree
{
    public readonly record struct Entry(int Pid, int ParentPid, string Name);

    public static IReadOnlyList<Entry> Snapshot()
    {
        var list = new List<Entry>();
        if (!OperatingSystem.IsWindows())
            return list;
        var snapshot = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == -1)
            return list;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
                list.Add(new Entry((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return list;
    }

    /// <summary>
    /// The E3D console that the monitor started next to des.exe (same parent): it is not a child of des, so killing
    /// the des tree leaves it behind.
    /// </summary>
    public static IReadOnlyList<int> SiblingConsoles(IReadOnlyList<Entry> all, int pid)
    {
        var self = all.FirstOrDefault(e => e.Pid == pid);
        if (self.Pid == 0 || self.ParentPid == 0)
            return [];
        return all.Where(e => e.ParentPid == self.ParentPid && e.Pid != pid
                              && e.Name.Equals("PDMSConsole.exe", StringComparison.OrdinalIgnoreCase))
                  .Select(e => e.Pid).ToList();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public nint th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(nint snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(nint snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
