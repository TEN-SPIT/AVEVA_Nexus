using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AVEVA_Nexus.Addin
{
    // Whether E3D's main window is up: a visible top-level window of this process titled "<project> | <mdb> | <module>
    // - AVEVA ...". The splash screen has no title and the start-up message boxes are titled "Error", "Warning"...
    internal static class MainWindow
    {
        delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

        public static bool IsUp()
        {
            uint me = (uint)Process.GetCurrentProcess().Id;
            bool found = false;
            EnumWindows((hwnd, l) =>
            {
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid != me || !IsWindowVisible(hwnd)) return true;
                var title = new StringBuilder(512);
                GetWindowText(hwnd, title, title.Capacity);
                if (IsMainTitle(title.ToString())) { found = true; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        public static bool IsMainTitle(string title)
        {
            return !string.IsNullOrEmpty(title) && title.IndexOf(" - AVEVA ", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
