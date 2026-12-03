using System;
using System.Globalization;
using System.IO;

namespace AutoExport
{
    // A step-by-step log of the exports, in %LOCALAPPDATA%\AutoExport\export.log. Each line is written to disk
    // before the step it names, so when SolidWorks stops or closes partway, the last line says where. Each export is
    // added to the end, so a crash isn't lost when the next export starts; past 2 MB the older half goes to
    // export.old.log. It never stops an export: anything that goes wrong writing it is ignored.
    internal static class ExportLog
    {
        private static readonly string File_ = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoExport", "export.log");
        private static DateTime started = DateTime.Now;

        internal static void Start(string text)
        {
            started = DateTime.Now;
            LastActivity = started;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File_));
                if (File.Exists(File_) && new FileInfo(File_).Length > 2 * 1024 * 1024)
                {
                    string old = Path.Combine(Path.GetDirectoryName(File_), "export.old.log");
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(File_, old);
                }
                File.AppendAllText(File_, "\r\n" + started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text + "\r\n");
            }
            catch (Exception) { }
        }

        // When the last step was logged: the background export's watchdog takes a long silence as SolidWorks stuck.
        internal static DateTime LastActivity = DateTime.Now;

        internal static void Note(string text)
        {
            LastActivity = DateTime.Now;
            try
            {
                double seconds = (DateTime.Now - started).TotalSeconds;
                File.AppendAllText(File_, seconds.ToString("0.00", CultureInfo.InvariantCulture).PadLeft(9) + "  " + text + "\r\n");
            }
            catch (Exception) { }
        }
    }
}
