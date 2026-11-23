using System;
using System.IO;
using System.Text;

namespace AVEVA_Nexus.Services
{
    // Where E3D's ALPHA LOG output goes: a seam so tests need no disk.
    public interface ILogFiles
    {
        // A fresh path for one run's log file (its folder exists).
        string NewPath();

        // The text of the file (empty if it was never written) and removes the file.
        string ReadAndDelete(string path);
    }

    // %TEMP%\NexusMCP\logs\<guid>.log
    public sealed class TempLogFiles : ILogFiles
    {
        const int MaxChars = 20000;

        public string NewPath()
        {
            string dir = Path.Combine(Path.GetTempPath(), "NexusMCP", "logs");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, Guid.NewGuid().ToString("N") + ".log");
        }

        public string ReadAndDelete(string path)
        {
            try
            {
                string text = File.ReadAllText(path, Encoding.UTF8).Replace("\r", "").Trim();
                if (text.Length > MaxChars) text = text.Substring(0, MaxChars) + "\n... (log cut at " + MaxChars + " characters)";
                return text;
            }
            catch (FileNotFoundException) { return ""; }
            catch (DirectoryNotFoundException) { return ""; }
            finally
            {
                try { File.Delete(path); } catch { }
            }
        }
    }
}
