using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Nexus.Manager.Credentials;

/// <summary>
/// Generic credentials in the Windows Credential Manager through advapi32 (CredReadW / CredWriteW / CredDeleteW), the
/// same calls, blob encoding (UTF-16LE), persistence (local machine) and target names as mcp/credstore.py.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialStore : ICredentialStore
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public bool IsAvailable => true;

    public string? Read(string project, string user)
    {
        if (!NativeMethods.CredReadW(CredentialTarget.For(project, user), CredTypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound)
                return null;
            throw new Win32Exception(error, "CredReadW failed");
        }
        try
        {
            var credential = Marshal.PtrToStructure<NativeMethods.Credential>(pointer);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlob == IntPtr.Zero)
                return null;
            var blob = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
            try
            {
                return Encoding.Unicode.GetString(blob);
            }
            finally
            {
                Array.Clear(blob);
            }
        }
        finally
        {
            NativeMethods.CredFree(pointer);
        }
    }

    public void Write(string project, string user, string password)
    {
        var blob = Encoding.Unicode.GetBytes(password);
        var buffer = Marshal.AllocHGlobal(Math.Max(blob.Length, 1));
        try
        {
            Marshal.Copy(blob, 0, buffer, blob.Length);
            var credential = new NativeMethods.Credential
            {
                Type = CredTypeGeneric,
                TargetName = CredentialTarget.For(project, user),
                Comment = CredentialTarget.Comment,
                CredentialBlobSize = blob.Length,
                CredentialBlob = buffer,
                Persist = CredPersistLocalMachine,
                UserName = user.Trim().ToUpperInvariant(),
            };
            if (!NativeMethods.CredWriteW(ref credential, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CredWriteW failed");
        }
        finally
        {
            for (var i = 0; i < blob.Length; i++)
                Marshal.WriteByte(buffer, i, 0);
            Marshal.FreeHGlobal(buffer);
            Array.Clear(blob);
        }
    }

    public bool Delete(string project, string user)
    {
        if (NativeMethods.CredDeleteW(CredentialTarget.For(project, user), CredTypeGeneric, 0))
            return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == ErrorNotFound)
            return false;
        throw new Win32Exception(error, "CredDeleteW failed");
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct Credential
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string? Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string? TargetAlias;
            public string? UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredWriteW(ref Credential credential, int flags);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredDeleteW(string target, int type, int flags);

        [DllImport("advapi32.dll")]
        public static extern void CredFree(IntPtr buffer);
    }
}
