using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AutoExport
{
    // A Windows notification when a background export finishes (Settings > After exporting): the export's summary,
    // and a click opens its folder. Shown from the background program's tray icon, which stays (so the notification
    // can still be clicked in Windows' notification list) until it's clicked or the background program ends.
    //
    // A finished export shows Auto Export's own picture (icons\notify\export-finished.ico, built into the add-in);
    // one that needs a look shows Windows' warning sign. WinForms' NotifyIcon can only show Windows' own signs, so the
    // tray icon is made here with Shell_NotifyIcon (NIIF_USER and NIIF_LARGE_ICON, with hBalloonIcon).
    public sealed partial class AddIn
    {
        private static readonly ManualResetEvent NotificationsOver = new ManualResetEvent(false);
        private static int notificationsShowing;

        private static void NotifyFinished(string title, bool ok, string text, string folder)
        {
            if (text != null && text.Length > 250) text = text.Substring(0, 247) + "...";
            var thread = new Thread(() => {
                Tray tray = null;
                Icon picture = null;
                var timer = new System.Windows.Forms.Timer { Interval = 1000 };
                try
                {
                    Interlocked.Increment(ref notificationsShowing);
                    picture = ok ? FinishedIcon() : null;
                    tray = new Tray(WorkerIcon(), "Auto Export");
                    tray.Clicked += () => {
                        try { if (!String.IsNullOrEmpty(folder) && Directory.Exists(folder)) Process.Start("explorer.exe", "\"" + folder + "\""); }
                        catch (Exception) { }
                        Application.ExitThread();
                    };
                    tray.Show((ok ? "Exported: " : "Export needs a look: ") + title, String.IsNullOrEmpty(text) ? "Finished." : text, picture, ok);
                    // Gone when the background program ends, or after an hour.
                    var since = Stopwatch.StartNew();
                    timer.Tick += (sender, args) => { if (NotificationsOver.WaitOne(0) || since.Elapsed > TimeSpan.FromHours(1)) Application.ExitThread(); };
                    timer.Start();
                    Application.Run();
                }
                catch (Exception error) { ExportLog.Note("The notification couldn't be shown: " + error.Message); }
                finally
                {
                    timer.Dispose();
                    if (tray != null) tray.Remove();
                    if (picture != null) picture.Dispose();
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

        // The finished picture, from the add-in's resources (Build.ps1 adds it), large enough for the notification
        // to scale down; null if it's missing, and Windows' info sign is shown instead.
        private static Icon FinishedIcon()
        {
            try
            {
                using (var stream = typeof(AddIn).Assembly.GetManifestResourceStream("AutoExport.export-finished.ico"))
                    return stream == null ? null : new Icon(stream, new Size(128, 128));
            }
            catch (Exception) { return null; }
        }

        // Windows keeps the name and icon it first saw for a program's notifications, and doesn't look again when the
        // program changes. So the background program has an app ID of its own for them (AutoExport.Notifications),
        // with the name and icon given here (the installed icons\auto-export_64.png), which Windows reads from the
        // registry. Called at the start of the background program, before it makes any window.
        private const string NotificationAppId = "AutoExport.Notifications";

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

        private static void UseNotificationIdentity()
        {
            try
            {
                string icon = Path.Combine(Path.GetDirectoryName(typeof(AddIn).Assembly.Location), "icons", "auto-export_64.png");
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + NotificationAppId))
                {
                    key.SetValue("DisplayName", "Auto Export");
                    if (File.Exists(icon)) key.SetValue("IconUri", icon);
                    else key.DeleteValue("IconUri", false);
                }
                SetCurrentProcessExplicitAppUserModelID(NotificationAppId);
            }
            catch (Exception error) { ExportLog.Note("The notifications' name and icon couldn't be set: " + error.Message); }
        }

        // One tray icon and its notification, with clicks on either reported. It lives on the thread that made it,
        // which must run a message loop (Application.Run).
        private sealed class Tray : NativeWindow
        {
            private const int CallbackMessage = 0x8001;                                 // WM_APP + 1
            private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
            private const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
            private const int NIIF_INFO = 1, NIIF_WARNING = 2, NIIF_USER = 4, NIIF_LARGE_ICON = 0x20;
            private const int NIN_BALLOONUSERCLICK = 0x405, WM_LBUTTONUP = 0x202;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct NotifyIconData
            {
                public int cbSize;
                public IntPtr hWnd;
                public int uID;
                public int uFlags;
                public int uCallbackMessage;
                public IntPtr hIcon;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
                public int dwState;
                public int dwStateMask;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
                public int uVersion;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
                public int dwInfoFlags;
                public Guid guidItem;
                public IntPtr hBalloonIcon;
            }

            [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
            private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

            public event Action Clicked;
            private readonly Icon icon;
            private bool added;

            public Tray(Icon icon, string tip)
            {
                this.icon = icon;
                CreateHandle(new CreateParams());
                var data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP);
                data.szTip = tip;
                added = Shell_NotifyIcon(NIM_ADD, ref data);
                if (!added) throw new InvalidOperationException("Windows didn't add the notification icon");
                // Version 4: a click on the notification comes as NIN_BALLOONUSERCLICK in the low word.
                data.uVersion = 4;
                Shell_NotifyIcon(NIM_SETVERSION, ref data);
            }

            // The notification: Auto Export's picture when there is one, otherwise Windows' info or warning sign.
            public void Show(string title, string text, Icon picture, bool ok)
            {
                var data = Data(NIF_INFO);
                data.szInfoTitle = title.Length > 63 ? title.Substring(0, 60) + "..." : title;
                data.szInfo = text;
                if (picture != null) { data.dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON; data.hBalloonIcon = picture.Handle; }
                else data.dwInfoFlags = ok ? NIIF_INFO : NIIF_WARNING;
                Shell_NotifyIcon(NIM_MODIFY, ref data);
            }

            public void Remove()
            {
                if (added) { var data = Data(0); Shell_NotifyIcon(NIM_DELETE, ref data); added = false; }
                DestroyHandle();
            }

            private NotifyIconData Data(int flags)
            {
                return new NotifyIconData {
                    cbSize = Marshal.SizeOf(typeof(NotifyIconData)), hWnd = Handle, uID = 1, uFlags = flags,
                    uCallbackMessage = CallbackMessage, hIcon = icon.Handle, szTip = "", szInfo = "", szInfoTitle = ""
                };
            }

            protected override void WndProc(ref Message message)
            {
                if (message.Msg == CallbackMessage)
                {
                    int happened = (int)((long)message.LParam & 0xFFFF);
                    if ((happened == NIN_BALLOONUSERCLICK || happened == WM_LBUTTONUP) && Clicked != null) Clicked();
                    return;
                }
                base.WndProc(ref message);
            }
        }
    }
}
