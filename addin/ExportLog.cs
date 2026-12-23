using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace AutoExport
{
    // A step-by-step log of the exports, in %LOCALAPPDATA%\AutoExport\export.log. Each line is written to disk
    // before the step it names, so when SolidWorks stops or closes partway, the last line says where. Each export is
    // added to the end, so a crash isn't lost when the next export starts; past 2 MB the older half goes to
    // export.old.log. It never stops an export: anything that goes wrong writing it is ignored.
    internal static class ExportLog
    {
        private static string File_ = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoExport", "export.log");
        private static readonly object LogLock = new object();
        private static DateTime started = DateTime.Now;
        private static StreamWriter writer;

        private static string currentSuffix = "";

        // Secondary parallel workers log to export-w2.log, export-w3.log, etc. so log lines never interleave.
        internal static void SetSuffix(string suffix)
        {
            if (String.IsNullOrEmpty(suffix)) return;
            lock (LogLock)
            {
                currentSuffix = suffix;
                try { if (writer != null) { writer.Dispose(); writer = null; } } catch (Exception) { writer = null; }
                File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoExport", "export" + suffix + ".log");
            }
        }

        internal static string GetSuffix() { return currentSuffix; }

        private static StreamWriter OpenWriter()
        {
            if (writer != null) return writer;
            Directory.CreateDirectory(Path.GetDirectoryName(File_));
            var stream = new FileStream(File_, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            return writer;
        }

        internal static void FlushAndClose()
        {
            lock (LogLock)
                try
                {
                    if (writer != null) { writer.Dispose(); writer = null; }
                }
                catch (Exception) { writer = null; }
        }

        internal static void Start(string text)
        {
            started = DateTime.Now;
            LastActivity = started;
            lock (LogLock)
                try
                {
                    if (writer != null) { writer.Dispose(); writer = null; }
                    Directory.CreateDirectory(Path.GetDirectoryName(File_));
                    if (File.Exists(File_) && new FileInfo(File_).Length > 2 * 1024 * 1024)
                    {
                        string old = Path.Combine(Path.GetDirectoryName(File_), "export.old.log");
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(File_, old);
                    }
                    OpenWriter().Write("\r\n" + started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text + "\r\n");
                }
                catch (Exception) { writer = null; }
        }

        // When the last step was logged: the background export's watchdog takes a long silence as SolidWorks stuck.
        internal static DateTime LastActivity = DateTime.Now;

        internal static void Touch() { LastActivity = DateTime.Now; }

        internal static void Note(string text)
        {
            LastActivity = DateTime.Now;
            lock (LogLock)
                try
                {
                    double seconds = (DateTime.Now - started).TotalSeconds;
                    OpenWriter().Write(seconds.ToString("0.00", CultureInfo.InvariantCulture).PadLeft(9) + "  " + text + "\r\n");
                }
                catch (Exception) { writer = null; }
        }
    }
}
