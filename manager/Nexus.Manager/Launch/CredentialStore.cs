using System.Runtime.InteropServices;
using System.Text;

namespace Nexus.Manager.Launch;

/// <summary>
/// E3D passwords in the Windows Credential Manager (generic credentials, protected by Windows and bound to this
/// Windows user), under the same names as the Python launcher: <c>NexusMCP/&lt;PROJECT&gt;/&lt;USER&gt;</c>. Nothing
/// here ever writes a password to a file, a log or the console.
/// </summary>
public static partial class CredentialStore
{
    public static string Target(string project, string user) => $"NexusMCP/{project.ToUpperInvariant()}/{user.ToUpperInvariant()}";

    public static bool Has(string project, string user) => Read(project, user) is not null;

    public static string? Read(string project, string user)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        if (!CredRead(Target(project, user), CredTypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
                return null;
            throw new IOException($"Cannot read the stored E3D login (Windows error {error}).");
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlob == IntPtr.Zero)
                return "";
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public static void Write(string project, string user, string password)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows Credential Manager is only on Windows.");
        var bytes = Encoding.Unicode.GetBytes(password);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = Target(project, user),
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                UserName = user,
                Comment = "E3D login used by Nexus",
            };
            if (!CredWrite(ref credential, 0))
                throw new IOException($"Cannot store the E3D login (Windows error {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            Array.Clear(bytes);
            Marshal.FreeHGlobal(blob);
        }
    }

    public static bool Delete(string project, string user) =>
        OperatingSystem.IsWindows() && CredDelete(Target(project, user), CredTypeGeneric, 0);

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);
}
