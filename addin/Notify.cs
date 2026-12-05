using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace AutoExport
{
    // A Windows notification when a background export finishes (Settings > After exporting): the export's summary,
    // and a click opens its folder. Shown from the background program's tray icon, which stays (so the notification
    // can still be clicked in Windows' notification list) until it's clicked or the background program ends.
    public sealed partial class AddIn
    {
        private static readonly ManualResetEvent NotificationsOver = new ManualResetEvent(false);
        private static int notificationsShowing;

        private static void NotifyFinished(string title, bool ok, string text, string folder)
        {
            if (text != null && text.Length > 250) text = text.Substring(0, 247) + "...";
            var thread = new Thread(() => {
                NotifyIcon icon = null;
                try
                {
                    Interlocked.Increment(ref notificationsShowing);
                    icon = new NotifyIcon { Icon = WorkerIcon(), Text = "Auto Export", Visible = true };
                    icon.BalloonTipTitle = (ok ? "Exported: " : "Export needs a look: ") + title;
                    icon.BalloonTipText = String.IsNullOrEmpty(text) ? "Finished." : text;
                    icon.BalloonTipIcon = ok ? ToolTipIcon.Info : ToolTipIcon.Warning;
                    EventHandler open = (sender, args) => {
                        try { if (!String.IsNullOrEmpty(folder) && Directory.Exists(folder)) Process.Start("explorer.exe", "\"" + folder + "\""); }
                        catch (Exception) { }
                        Application.ExitThread();
                    };
                    icon.BalloonTipClicked += open;
                    icon.Click += open;
                    // Gone when the background program ends, or after an hour.
                    var since = Stopwatch.StartNew();
                    var timer = new System.Windows.Forms.Timer { Interval = 1000 };
                    timer.Tick += (sender, args) => { if (NotificationsOver.WaitOne(0) || since.Elapsed > TimeSpan.FromHours(1)) Application.ExitThread(); };
                    timer.Start();
                    icon.ShowBalloonTip(15000);
                    Application.Run();
                    timer.Dispose();
                }
                catch (Exception error) { ExportLog.Note("The notification couldn't be shown: " + error.Message); }
                finally
                {
                    if (icon != null) { icon.Visible = false; icon.Dispose(); }
                    Interlocked.Decrement(ref notificationsShowing);
                }
            }) { IsBackground = true, Name = "Auto Export notification" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        // The background program is ending: its notifications go (after a moment, so the last one is seen).
        private static void EndNotifications()
        {
            if (notificationsShowing == 0) return;
            Thread.Sleep(10000);
            NotificationsOver.Set();
            for (int i = 0; i < 20 && notificationsShowing > 0; i++) Thread.Sleep(100);
        }

        private static Icon WorkerIcon()
        {
            try
            {
                var program = Assembly.GetEntryAssembly();
                var icon = program == null ? null : Icon.ExtractAssociatedIcon(program.Location);
                if (icon != null) return icon;
            }
            catch (Exception) { }
            return SystemIcons.Information;
        }
    }
}
