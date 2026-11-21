using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

[assembly: ComVisible(false)]
[assembly: AssemblyTitle("Auto Export")]
[assembly: AssemblyVersion("0.1.0.0")]

namespace AutoExport
{
    [Guid("1E64973B-2FDF-42A5-9976-1B3E2C715FC4")]
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class AddIn : ISwAddin
    {
        // Shown in the window. Keep in step with AssemblyVersion above and window/tauri.conf.json.
        public const string Version = "0.1.0";
        private const int GroupId = 681207;
        private const string WindowExe = "auto-export-window.exe";
        private ISldWorks app;
        private ICommandManager commands;
        // Posts work from the window's reader thread back to SolidWorks' main thread, where API calls must run.
        private System.Windows.Forms.Control dispatcher;
        private Session session;
        // While the window is open, keeps its document list in step with the documents open in SolidWorks.
        private System.Windows.Forms.Timer documentWatcher;
        private string lastDocuments;
        // True while a request from the window is being handled, so the watcher doesn't report the windows and
        // configuration switches an export makes.
        private bool handling;
        // Requests from the window waiting their turn. A request can show a dialog, which keeps SolidWorks' message
        // loop running and would otherwise start the next request in the middle of this one.
        private readonly Queue<KeyValuePair<Session, string>> requests = new Queue<KeyValuePair<Session, string>>();
        private bool draining;

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);

        // ---------------------------------------------------------------------------------------------------------
        // Registration and the SolidWorks command
        // ---------------------------------------------------------------------------------------------------------

        [ComRegisterFunction]
        public static void Register(Type type)
        {
            using (var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\SOLIDWORKS\AddIns\" + type.GUID.ToString("B")))
            {
                key.SetValue("", 0, RegistryValueKind.DWord);
                key.SetValue("Title", "Auto Export");
                key.SetValue("Description", "Export parts and assemblies to STEP and other 3D formats, and sheet metal to DXF or DWG flat patterns.");
                string icon = Path.Combine(Path.GetDirectoryName(type.Assembly.Location), "icons", "auto-export_16.png");
                if (File.Exists(icon)) key.SetValue("Icon Path", icon);
            }
        }

        [ComUnregisterFunction]
        public static void Unregister(Type type)
        {
            Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\SOLIDWORKS\AddIns\" + type.GUID.ToString("B"), false);
            Registry.CurrentUser.DeleteSubKeyTree(@"SOFTWARE\SOLIDWORKS\AddInsStartup\" + type.GUID.ToString("B"), false);
        }

        public bool ConnectToSW(object solidWorks, int cookie)
        {
            app = (ISldWorks)solidWorks;
            try
            {
                if (!app.SetAddinCallbackInfo2(0, this, cookie))
                    throw new InvalidOperationException("SolidWorks could not register the add-in callbacks.");
                dispatcher = new System.Windows.Forms.Control();
                if (dispatcher.Handle == IntPtr.Zero)
                    throw new InvalidOperationException("Could not create the add-in's message window.");
                commands = app.GetCommandManager(cookie);
                int error = 0;
                // Built fresh on every start, icon included (see Auto Cut List for why).
                var group = commands.CreateCommandGroup2(GroupId, "Auto Export",
                    "Export parts, assemblies and flat patterns", "Auto Export", -1, true, ref error);
                if (group == null)
                    throw new InvalidOperationException("Could not create the command group (" + error + ").");

                string iconFolder = Path.Combine(Path.GetDirectoryName(typeof(AddIn).Assembly.Location), "icons");
                var icons = new[] { 20, 32, 40, 64, 96, 128 }.Select(size =>
                    Path.Combine(iconFolder, "auto-export_" + size + ".png")).ToArray();
                bool hasIcons = icons.All(File.Exists);
                if (hasIcons)
                {
                    group.IconList = icons;
                    group.MainIconList = icons;
                }

                // SolidWorks only draws a command's icon in its menu when the command group also has a toolbar.
                var index = group.AddCommandItem2("Export Files", -1,
                    "Export the active part or assembly to STEP and other formats, and its sheet metal to flat patterns",
                    "Export Files", hasIcons ? 0 : -1, "OpenExport", "CanOpen", 1,
                    (int)(swCommandItemType_e.swMenuItem | swCommandItemType_e.swToolbarItem));
                group.HasMenu = true;
                group.HasToolbar = true;
                if (index < 0 || !group.Activate())
                    throw new InvalidOperationException("Could not activate the export command.");
                return true;
            }
            catch (Exception error)
            {
                Show(error.Message, swMessageBoxIcon_e.swMbStop);
                DisconnectFromSW();
                return false;
            }
        }

        public bool DisconnectFromSW()
        {
            if (session != null)
            {
                try { if (!session.Process.HasExited) session.Process.Kill(); } catch (Exception) { }
                session = null;
            }
            StopDocumentWatcher();
            if (dispatcher != null) { dispatcher.Dispose(); dispatcher = null; }
            if (commands != null) commands.RemoveCommandGroup(GroupId);
            commands = null;
            app = null;
            return true;
        }

        public int CanOpen()
        {
            return app != null ? 1 : 0;
        }

        // Opens the window on the active part or assembly (or empty, when neither is active).
        public void OpenExport()
        {
            try
            {
                var active = app.ActiveDoc as IModelDoc2;
                if (!IsExportable(active)) active = null;
                if (session != null && !session.Ended)
                {
                    session.Focus();
                    if (active != null && !ReferenceEquals(active, session.Document))
                        Push(session, new {
                            type = "documents", push = true, documents = OpenDocuments(), document = DocumentKey(session.Document),
                            suggest = DocumentKey(active), suggestTitle = active.GetTitle()
                        });
                    return;
                }
                StartSession(active);
            }
            catch (Exception error)
            {
                Show(error.Message, swMessageBoxIcon_e.swMbStop);
            }
        }

        private static bool IsExportable(IModelDoc2 model)
        {
            return model != null && (model is IPartDoc || model is IAssemblyDoc);
        }

        // ---------------------------------------------------------------------------------------------------------
        // The window: one open at a time, talking over stdin/stdout, one JSON message per line
        // ---------------------------------------------------------------------------------------------------------

        private const string WebView2Download = "https://developer.microsoft.com/microsoft-edge/webview2/";

        private static bool HasWebView2()
        {
            const string client = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
            foreach (var path in new[] {
                new { Hive = Registry.LocalMachine, Key = @"SOFTWARE\WOW6432Node\" + client },
                new { Hive = Registry.LocalMachine, Key = @"SOFTWARE\" + client },
                new { Hive = Registry.CurrentUser, Key = @"Software\" + client } })
            {
                using (var key = path.Hive.OpenSubKey(path.Key))
                {
                    var version = key == null ? null : key.GetValue("pv") as string;
                    if (!String.IsNullOrEmpty(version) && version != "0.0.0.0") return true;
                }
            }
            return false;
        }

        private sealed class Session
        {
            public Process Process;
            public StreamWriter Input;
            // The part or assembly the window scanned, and what the scan found, by row key.
            public IModelDoc2 Document;
            public string DocumentTitle = "";
            public Dictionary<string, Row> Rows = new Dictionary<string, Row>();
            public Dictionary<string, string> Previews = new Dictionary<string, string>();
            // Drawings found for the scanned models, by key.
            public Dictionary<string, DrawingRow> Drawings = new Dictionary<string, DrawingRow>();
            // The number of the request being answered (0 when none), echoed in its reply.
            public int RequestId;
            // Problems to mention alongside the current request's reply.
            public readonly List<string> Warnings = new List<string>();
            public bool Ended;
            // Set from the reader thread when the window asks to stop an export; checked between files.
            public volatile bool Cancel;
            public readonly StringBuilder Errors = new StringBuilder();

            public void Focus()
            {
                try
                {
                    Process.Refresh();
                    var window = Process.MainWindowHandle;
                    if (window == IntPtr.Zero) return;
                    if (IsIconic(window)) ShowWindow(window, 9);
                    SetForegroundWindow(window);
                }
                catch (Exception) { }
            }

            public IntPtr Window()
            {
                try { Process.Refresh(); return Process.MainWindowHandle; } catch (Exception) { return IntPtr.Zero; }
            }
        }

        private sealed class OwnerWindow : System.Windows.Forms.IWin32Window
        {
            public OwnerWindow(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; private set; }
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
        }

        private void StartSession(IModelDoc2 document)
        {
            string directory = Path.GetDirectoryName(typeof(AddIn).Assembly.Location);
            string executable = Path.Combine(directory, WindowExe);
            if (!File.Exists(executable))
                throw new InvalidOperationException("The Auto Export window (" + WindowExe + ") is missing from " + directory +
                    ". Run the setup program again to reinstall the add-in.");

            var current = new Session();
            var settings = ExportSettings.Load();
            object scan;
            if (document != null)
            {
                try { scan = Scan(current, document, settings); }
                catch (Exception error) { scan = EmptyScan(current, document.GetTitle() + " couldn't be read: " + error.Message, false); }
            }
            else scan = EmptyScan(current, OpenDocuments().Count == 0
                ? "No parts or assemblies are open. Open one in SolidWorks, then click Refresh."
                : "Choose a part or assembly from the list, or click Refresh to load the active one.", true);

            string payload = Serializer().Serialize(new {
                version = Version,
                settings,
                defaults = ExportSettings.Defaults(),
                formats = Formats.Select(format => new {
                    key = format.Key, name = format.Name, part = format.PartExtension, assembly = format.AssemblyExtension, folder = format.Folder
                }),
                // "dxfall" and "dwgall": every flat pattern of a part in one file (`base` is the format of that file).
                flatFormats = new[] {
                    new { key = "dxf", name = "DXF", extension = ".dxf", combined = false, @base = "dxf" },
                    new { key = "dwg", name = "DWG", extension = ".dwg", combined = false, @base = "dwg" },
                    new { key = "dxfall", name = "DXF, all in one", extension = ".dxf", combined = true, @base = "dxf" },
                    new { key = "dwgall", name = "DWG, all in one", extension = ".dwg", combined = true, @base = "dwg" }
                },
                dxfVersions = DxfVersions.Select(version => new { key = version.Key, name = version.Value }),
                drawingFormats = DrawingFormats.Select(format => new { key = format.Key, name = format.Name, extension = format.PartExtension, folder = format.Folder }),
                presets = PresetStore.Load(),
                activePreset = PresetStore.Active(),
                scan
            });

            var start = new ProcessStartInfo(executable) {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            Process process;
            try { process = Process.Start(start); }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new InvalidOperationException("Windows would not start the Auto Export window (" + error.Message + ").\n" +
                    "Check that antivirus software is not blocking " + executable + ", then reinstall the add-in.");
            }

            current.Process = process;
            process.ErrorDataReceived += (sender, data) => {
                if (!String.IsNullOrWhiteSpace(data.Data)) lock (current.Errors) current.Errors.AppendLine(data.Data.Trim());
            };
            process.BeginErrorReadLine();
            current.Input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            current.Input.WriteLine(payload);
            session = current;
            StartDocumentWatcher(current);

            var reader = new System.Threading.Thread(() => {
                try
                {
                    string line;
                    while ((line = process.StandardOutput.ReadLine()) != null)
                    {
                        // Stop requests are noted here, on the reader thread, because SolidWorks' main thread is busy
                        // with the export they're meant to stop.
                        if (IsCancelRequest(line)) { current.Cancel = true; continue; }
                        var text = line;
                        Post(() => Enqueue(current, text));
                    }
                }
                catch (Exception) { }
                int exitCode = 0;
                try
                {
                    if (process.WaitForExit(5000))
                    {
                        process.WaitForExit();
                        exitCode = process.ExitCode;
                    }
                    else process.Kill();
                }
                catch (Exception) { }
                Post(() => EndSession(current, exitCode));
            }) { IsBackground = true, Name = "Auto Export window reader" };
            reader.Start();
        }

        private static bool IsCancelRequest(string line)
        {
            return line != null && Regex.IsMatch(line, "\"Action\"\\s*:\\s*\"cancelExport\"");
        }

        // Runs requests strictly one after another, on SolidWorks' main thread.
        private void Enqueue(Session current, string line)
        {
            requests.Enqueue(new KeyValuePair<Session, string>(current, line));
            if (draining) return;
            draining = true;
            try
            {
                while (requests.Count > 0)
                {
                    var next = requests.Dequeue();
                    try { Handle(next.Key, next.Value); }
                    catch (Exception) { }
                }
            }
            finally { draining = false; }
        }

        private void Post(Action action)
        {
            var target = dispatcher;
            try { if (target != null && !target.IsDisposed) target.BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        private void EndSession(Session current, int exitCode)
        {
            if (current.Ended) return;
            current.Ended = true;
            if (session == current) { session = null; StopDocumentWatcher(); }
            try { current.Input.Dispose(); } catch (Exception) { }
            current.Process.Dispose();
            if (exitCode != 0 && app != null)
            {
                string detail;
                lock (current.Errors) detail = current.Errors.ToString().Trim();
                string advice = HasWebView2()
                    ? "\nIf this keeps happening, repair the Microsoft Edge WebView2 Runtime from " + WebView2Download + " and reinstall the add-in."
                    : "\nThe Microsoft Edge WebView2 Runtime does not appear to be installed. Install the Evergreen Runtime from " +
                      WebView2Download + ", then run the command again.";
                Show("The Auto Export window closed unexpectedly (exit code " + exitCode + ")." +
                    (detail.Length > 0 ? "\n" + detail : "") + advice, swMessageBoxIcon_e.swMbStop);
            }
        }

        // Answers the request being handled. Its number and any warnings are added to the reply.
        private static void Reply(Session current, object message)
        {
            try
            {
                var serializer = Serializer();
                string json = serializer.Serialize(message);
                var extra = new List<string>();
                if (current.RequestId > 0) extra.Add("\"requestId\":" + current.RequestId.ToString(CultureInfo.InvariantCulture));
                if (current.Warnings.Count > 0) extra.Add("\"warning\":" + serializer.Serialize(String.Join(" ", current.Warnings)));
                if (extra.Count > 0 && json.Length > 2 && json[0] == '{')
                    json = "{" + String.Join(",", extra) + "," + json.Substring(1);
                current.Input.WriteLine(json);
            }
            catch (Exception) { }
        }

        // Tells the window something it didn't ask about (documents opened or closed, export progress).
        private static void Push(Session current, object message)
        {
            try { current.Input.WriteLine(Serializer().Serialize(message)); }
            catch (Exception) { }
        }

        private static System.Windows.Forms.DialogResult ShowOwned(System.Windows.Forms.CommonDialog dialog, Session current)
        {
            var window = current.Window();
            return window == IntPtr.Zero ? dialog.ShowDialog() : dialog.ShowDialog(new OwnerWindow(window));
        }

        // ---------------------------------------------------------------------------------------------------------
        // Open documents
        // ---------------------------------------------------------------------------------------------------------

        // Parts and assemblies open in their own SolidWorks windows. Documents loaded only as components are left out.
        private List<object> OpenDocuments()
        {
            var list = new List<object>();
            foreach (var model in OpenModels())
                list.Add(new { key = DocumentKey(model), title = model.GetTitle(), kind = model is IAssemblyDoc ? "assembly" : "part" });
            return list;
        }

        private List<IModelDoc2> OpenModels()
        {
            var models = new List<IModelDoc2>();
            try
            {
                var documents = app.GetDocuments() as object[];
                if (documents == null) return models;
                foreach (var document in documents)
                {
                    var model = document as IModelDoc2;
                    if (IsExportable(model) && model.Visible) models.Add(model);
                }
            }
            catch (COMException) { }
            return models;
        }

        private IModelDoc2 FindDocument(string key)
        {
            if (String.IsNullOrEmpty(key)) return null;
            return OpenModels().FirstOrDefault(model => DocumentKey(model) == key);
        }

        // Identifies a document between messages: its file path, or its title if it has never been saved.
        private static string DocumentKey(IModelDoc2 model)
        {
            if (model == null) return "";
            try
            {
                string path = model.GetPathName();
                return String.IsNullOrEmpty(path) ? "title:" + model.GetTitle() : path;
            }
            catch (COMException) { return ""; }
        }

        private bool IsOpen(IModelDoc2 model)
        {
            if (model == null) return false;
            try
            {
                var documents = app.GetDocuments() as object[];
                return documents != null && Array.Exists(documents, document => ReferenceEquals(document, model));
            }
            catch (COMException) { return false; }
        }

        private void StartDocumentWatcher(Session current)
        {
            StopDocumentWatcher();
            lastDocuments = DocumentsSnapshot(current);
            documentWatcher = new System.Windows.Forms.Timer { Interval = 1500 };
            documentWatcher.Tick += (sender, args) => WatchDocuments();
            documentWatcher.Start();
        }

        private void StopDocumentWatcher()
        {
            if (documentWatcher == null) return;
            documentWatcher.Stop();
            documentWatcher.Dispose();
            documentWatcher = null;
        }

        private string DocumentsSnapshot(Session current)
        {
            return Serializer().Serialize(new { documents = OpenDocuments(), open = IsOpen(current.Document) });
        }

        // Runs on SolidWorks' main thread. Tells the window when documents are opened, closed or saved under a new name.
        private void WatchDocuments()
        {
            var current = session;
            if (current == null || current.Ended || app == null) { StopDocumentWatcher(); return; }
            if (handling) return;
            try
            {
                string snapshot = DocumentsSnapshot(current);
                if (snapshot == lastDocuments) return;
                lastDocuments = snapshot;
                bool closed = current.Document != null && !IsOpen(current.Document);
                if (closed)
                {
                    current.Document = null;
                    current.Rows.Clear();
                }
                Push(current, new {
                    type = "documents", push = true, documents = OpenDocuments(), document = DocumentKey(current.Document),
                    closed, message = closed ? current.DocumentTitle + " was closed. Choose an open part or assembly from the list." : null
                });
            }
            catch (Exception) { }
        }

        // ---------------------------------------------------------------------------------------------------------
        // Requests from the window
        // ---------------------------------------------------------------------------------------------------------

        private sealed class Request
        {
            public string Action { get; set; }
            public int RequestId { get; set; }
            public ExportSettings Settings { get; set; }
            public string DocumentKey { get; set; }
            public string RowKey { get; set; }
            // Preview: the body (cut-list item or solid body) of the row to show, or empty for the whole document.
            public string Item { get; set; }
            public Output[] Outputs { get; set; }
            public string Folder { get; set; }
            public string PresetsJson { get; set; }
            public string ActivePreset { get; set; }
            public string PresetName { get; set; }
            public string PresetJson { get; set; }
        }

        // One file to write: a 3D export of a row ("model") or one flat pattern of it ("flat", with its cut-list item).
        private sealed class Output
        {
            public string Row { get; set; }
            public string Kind { get; set; }
            public string Format { get; set; }
            public string Item { get; set; }
            public string File { get; set; }
        }

        // Runs on SolidWorks' main thread for each request from the window, and always answers it.
        private void Handle(Session current, string line)
        {
            if (current.Ended || app == null) return;
            Request message = null;
            string unreadable = null;
            try { message = Serializer().Deserialize<Request>(line); }
            catch (Exception error) { unreadable = error.Message; }
            if (message == null)
            {
                var number = Regex.Match(line ?? "", "\"RequestId\"\\s*:\\s*(\\d+)");
                int id;
                current.RequestId = number.Success && Int32.TryParse(number.Groups[1].Value, out id) ? id : 0;
                current.Warnings.Clear();
                Reply(current, new { type = "error", message = "The add-in couldn't read that request from the window" +
                    (unreadable == null ? "." : " (" + unreadable + ").") + " Nothing was exported." });
                current.RequestId = 0;
                return;
            }
            handling = true;
            current.RequestId = message.RequestId;
            current.Warnings.Clear();
            try
            {
                var settings = message.Settings != null ? message.Settings.Clean() : ExportSettings.Load();
                // Settings are saved only by Save settings, by an export (which keeps the settings it used) and with presets.
                if (message.Settings != null && SavesSettings(message.Action)) settings.Save();
                switch (message.Action)
                {
                    case "save":
                        Reply(current, new { type = "saved" });
                        return;
                    case "presets":
                        PresetStore.Save(message.PresetsJson, message.ActivePreset);
                        Reply(current, new { type = "presets" });
                        return;
                    case "presetExport":
                        Reply(current, ExportPreset(message, current));
                        return;
                    case "presetImport":
                        Reply(current, ImportPreset(current));
                        return;
                    case "browse":
                        Reply(current, BrowseFolder(current, message.Folder));
                        return;
                    case "openFolder":
                        Reply(current, OpenFolder(message.Folder));
                        return;
                    case "selectDocument":
                    {
                        var chosen = FindDocument(message.DocumentKey);
                        if (chosen == null)
                        {
                            Reply(current, EmptyScan(current, "That document is no longer open. The list was updated.", false));
                            return;
                        }
                        Reply(current, Scan(current, chosen, settings));
                        return;
                    }
                    case "refresh":
                    {
                        // With no document (or its document closed), Refresh loads the active part or assembly.
                        var target = IsOpen(current.Document) ? current.Document : null;
                        if (target == null)
                        {
                            var active = app.ActiveDoc as IModelDoc2;
                            target = IsExportable(active) && active.Visible ? active : OpenModels().FirstOrDefault();
                        }
                        if (target == null)
                        {
                            Reply(current, EmptyScan(current, "No parts or assemblies are open. Open one in SolidWorks, then click Refresh.", false));
                            return;
                        }
                        Reply(current, Scan(current, target, settings));
                        return;
                    }
                    case "preview":
                        Reply(current, String.IsNullOrEmpty(message.Item) ? Preview(current, message.RowKey)
                            : BodyPreview(current, message.RowKey, message.Item));
                        return;
                    case "export":
                        Reply(current, Export(current, message.Outputs, settings));
                        return;
                    default:
                        throw new InvalidOperationException("Unknown request from the window: " + message.Action);
                }
            }
            catch (Exception error)
            {
                Reply(current, new { type = "error", message = error.Message });
            }
            finally
            {
                handling = false;
                current.RequestId = 0;
                current.Warnings.Clear();
                lastDocuments = DocumentsSnapshot(current);
            }
        }

        private static bool SavesSettings(string action)
        {
            return action == "save" || action == "export" || action == "presets";
        }

        // Asks for the export folder with Windows' own folder picker (the Explorer-style one, with the address bar,
        // Quick access and search), owned by the Auto Export window. Falls back to the older folder tree if Windows
        // won't show it. An empty path means the user canceled.
        private object BrowseFolder(Session current, string start)
        {
            var window = current.Window();
            string chosen;
            if (PickFolder(window, start, out chosen)) return new { type = "folder", path = chosen ?? "" };
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog {
                Description = "Choose the folder to export to", ShowNewFolderButton = true
            })
            {
                if (!String.IsNullOrEmpty(start) && Directory.Exists(start)) dialog.SelectedPath = start;
                var result = window == IntPtr.Zero ? dialog.ShowDialog() : dialog.ShowDialog(new OwnerWindow(window));
                return new { type = "folder", path = result == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : "" };
            }
        }

        // The Windows Vista-and-later file dialog in folder mode (IFileOpenDialog with FOS_PICKFOLDERS). True when it
        // was shown, with `chosen` null if the user canceled; false if it couldn't be shown at all.
        private static bool PickFolder(IntPtr owner, string start, out string chosen)
        {
            chosen = null;
            IFileDialog dialog = null;
            try { dialog = (IFileDialog)new FileOpenDialog(); }
            catch (Exception) { return false; }
            try
            {
                uint options;
                dialog.GetOptions(out options);
                // Pick folders, real file-system folders only, and they must exist.
                dialog.SetOptions(options | 0x20 | 0x40 | 0x800);
                dialog.SetTitle("Choose the folder to export to");
                dialog.SetOkButtonLabel("Export here");
                if (!String.IsNullOrEmpty(start) && Directory.Exists(start))
                {
                    try
                    {
                        IShellItem folder;
                        SHCreateItemFromParsingName(start, IntPtr.Zero, typeof(IShellItem).GUID, out folder);
                        if (folder != null) dialog.SetFolder(folder);
                    }
                    catch (Exception) { }
                }
                int shown = dialog.Show(owner);
                // ERROR_CANCELLED as an HRESULT.
                if (shown == unchecked((int)0x800704C7)) return true;
                if (shown != 0) return false;
                IShellItem result;
                dialog.GetResult(out result);
                string path;
                // SIGDN_FILESYSPATH
                result.GetDisplayName(0x80058000, out path);
                chosen = path;
                return true;
            }
            catch (Exception) { return false; }
            finally { Marshal.ReleaseComObject(dialog); }
        }

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialog { }

        // IFileDialog (with IModalWindow's Show first), in vtable order; only the members used are called.
        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint count, IntPtr filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem folder);
            void SetFolder(IShellItem folder);
            void GetFolder(out IShellItem folder);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, int placement);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            void Close(int result);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr filter);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr context, ref Guid handler, ref Guid interfaceId, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint mask, out uint attributes);
            void Compare(IShellItem other, uint hint, out int order);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string path, IntPtr context,
            [MarshalAs(UnmanagedType.LPStruct)] Guid interfaceId, out IShellItem item);

        private static object OpenFolder(string folder)
        {
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                throw new InvalidOperationException("The folder " + folder + " doesn't exist.");
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
            return new { type = "done", message = "" };
        }

        // ---------------------------------------------------------------------------------------------------------
        // Scanning a part or assembly
        // ---------------------------------------------------------------------------------------------------------

        // One thing that can be exported: a part or assembly in one configuration, with how many the scanned
        // document uses. Sheet-metal parts also list their flat patterns (one per sheet-metal cut-list item), and
        // multibody parts their bodies.
        private sealed class Row
        {
            public IModelDoc2 Model;
            public string Key;
            public string Path = "";
            public string Title = "";
            public string Name = "";
            public string Kind = "part";
            public string Configuration = "";
            public int Configurations;
            public int Quantity;
            public bool Top;
            public bool Toolbox;
            public bool Excluded;
            public bool Virtual;
            public int SheetBodies;
            public int Bodies;
            public string Material = "";
            public Dictionary<string, string> Properties = new Dictionary<string, string>();
            public List<Flat> Flats = new List<Flat>();
            // A part with more than one solid body: its bodies, by cut-list item when it has a cut list.
            public List<BodyItem> BodyItems = new List<BodyItem>();
            public string Problem = "";
            // The keys of the listed assemblies this row is a component of directly (a sub-assembly that isn't listed
            // passes its components up to the one above it).
            public List<string> Within = new List<string>();
        }

        // One body of a multibody part that can be exported on its own: a cut-list item (with how many identical
        // bodies it holds and its properties) or, in a part with no cut list, one solid body.
        private sealed class BodyItem
        {
            public string Item = "";
            public int Bodies;
            public bool Sheet;
            public string Material = "";
            public Dictionary<string, string> Properties = new Dictionary<string, string>();
        }

        private sealed class Flat
        {
            public string Item = "";
            public int Bodies;
            public Dictionary<string, string> Properties = new Dictionary<string, string>();
        }

        private object EmptyScan(Session current, string message, bool ok)
        {
            current.Document = null;
            current.DocumentTitle = "";
            current.Rows.Clear();
            current.Drawings.Clear();
            current.Previews.Clear();
            return new {
                type = "scan", ok, message, document = "", documentTitle = "", documentFolder = "", documentKind = "",
                documents = OpenDocuments(), rows = new object[0], drawings = new object[0]
            };
        }

        private object Scan(Session current, IModelDoc2 document, ExportSettings settings)
        {
            current.Document = document;
            current.DocumentTitle = document.GetTitle();
            current.Rows.Clear();
            current.Drawings.Clear();
            current.Previews.Clear();
            var rows = new List<Row>();
            int resolved = 0;
            if (document is IAssemblyDoc) rows = ScanAssembly(current, document, settings, out resolved);
            else rows = ScanPart(current, document, settings);
            foreach (var row in rows) current.Rows[row.Key] = row;
            var drawings = FindDrawings(rows, settings.FindOtherDrawings);
            foreach (var drawing in drawings) current.Drawings[drawing.Key] = drawing;

            int parts = rows.Count(row => row.Kind == "part"), assemblies = rows.Count(row => row.Kind == "assembly");
            int flats = rows.Sum(row => row.Flats.Count);
            int bodies = rows.Sum(row => row.BodyItems.Count);
            string summary = document is IAssemblyDoc
                ? "Found " + Plural(parts, "unique part") + (assemblies > 1 ? " and " + Plural(assemblies - 1, "sub-assembly", "sub-assemblies") : "") +
                  Extras(bodies, flats) + " in " + current.DocumentTitle + "."
                : "Loaded " + current.DocumentTitle + (rows.Count > 1 ? " (" + Plural(rows.Count, "configuration") + ")" : "") +
                  Extras(bodies, flats) + ".";
            if (drawings.Count > 0) summary = summary.Substring(0, summary.Length - 1) + " " + Plural(drawings.Count, "drawing was", "drawings were") + " found.";
            if (resolved > 0) summary += " " + Plural(resolved, "lightweight component was", "lightweight components were") + " resolved to read them.";

            string path = SafePath(document);
            return new {
                type = "scan", ok = true, message = summary, document = DocumentKey(document), documentTitle = current.DocumentTitle,
                documentFolder = path.Length > 0 ? System.IO.Path.GetDirectoryName(path) : "",
                documentKind = document is IAssemblyDoc ? "assembly" : "part",
                documents = OpenDocuments(), rows = rows.Select(RowJson).ToList(),
                drawings = drawings.Select(drawing => new { key = drawing.Key, path = drawing.Path, title = drawing.Title, name = drawing.Name,
                    models = drawing.Models }).ToList()
            };
        }

        // ---------------------------------------------------------------------------------------------------------
        // Drawings
        // ---------------------------------------------------------------------------------------------------------

        // A drawing of one or more scanned models.
        private sealed class DrawingRow
        {
            public string Key = "";
            public string Path = "";
            public string Title = "";
            public string Name = "";
            // The keys of the scanned rows it shows, the first one being the row it's listed under.
            public List<string> Models = new List<string>();
        }

        // SolidWorks doesn't record which drawings show a model, so they're looked for beside it: the drawing with
        // the model's name (SolidWorks' own naming), and, when asked, any other drawing in the same folder. A drawing
        // counts when SolidWorks says it references the model's file (or, if it can't say, when the names match).
        private List<DrawingRow> FindDrawings(List<Row> rows, bool otherNames)
        {
            var found = new Dictionary<string, DrawingRow>(StringComparer.OrdinalIgnoreCase);
            var references = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var folders = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            Func<string, List<string>> referencesOf = drawing => {
                List<string> list;
                if (!references.TryGetValue(drawing, out list)) references[drawing] = list = DrawingReferences(drawing);
                return list;
            };
            Action<string, Row> add = (drawing, row) => {
                DrawingRow entry;
                if (!found.TryGetValue(drawing, out entry))
                {
                    entry = new DrawingRow { Key = drawing.ToLowerInvariant() + "|drawing", Path = drawing, Title = Path.GetFileName(drawing),
                        Name = Path.GetFileNameWithoutExtension(drawing) };
                    found[drawing] = entry;
                }
                if (!entry.Models.Contains(row.Key)) entry.Models.Add(row.Key);
            };
            // Each file once, in its first configuration listed: a drawing shows the file, not one configuration.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (row.Virtual || String.IsNullOrEmpty(row.Path) || !File.Exists(row.Path) || !seen.Add(row.Path)) continue;
                string folder = Path.GetDirectoryName(row.Path);
                string named = Path.Combine(folder, Path.GetFileNameWithoutExtension(row.Path) + ".SLDDRW");
                if (File.Exists(named))
                {
                    var list = referencesOf(named);
                    if (list.Count == 0 || list.Any(reference => Same(reference, row.Path))) add(Path.GetFullPath(named), row);
                }
                if (!otherNames) continue;
                string[] drawings;
                if (!folders.TryGetValue(folder, out drawings))
                {
                    try
                    {
                        drawings = Directory.GetFiles(folder, "*.slddrw").Where(file => !Path.GetFileName(file).StartsWith("~$", StringComparison.Ordinal))
                            .Take(500).ToArray();
                    }
                    catch (Exception) { drawings = new string[0]; }
                    folders[folder] = drawings;
                }
                foreach (var drawing in drawings)
                    if (referencesOf(drawing).Any(reference => Same(reference, row.Path))) add(Path.GetFullPath(drawing), row);
            }
            // In the order of the rows they're listed under, then by name.
            var order = rows.Select((row, index) => new { row.Key, index }).GroupBy(entry => entry.Key).ToDictionary(group => group.Key, group => group.First().index);
            return found.Values.OrderBy(drawing => order[drawing.Models[0]]).ThenBy(drawing => drawing.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // Whether two paths name the same file (or, when SolidWorks reports a model elsewhere, the same file name).
        private static bool Same(string reference, string path)
        {
            try
            {
                return String.Equals(Path.GetFullPath(reference), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(Path.GetFileName(reference), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        // The files a drawing references, read from the file without opening it (pairs of name and path).
        private List<string> DrawingReferences(string drawing)
        {
            var list = new List<string>();
            try
            {
                var raw = app.GetDocumentDependencies2(drawing, false, true, false) as Array;
                if (raw == null) return list;
                for (int i = 1; i < raw.Length; i += 2)
                {
                    var value = raw.GetValue(i) as string;
                    if (!String.IsNullOrEmpty(value)) list.Add(value);
                }
            }
            catch (Exception) { }
            return list;
        }

        // The formats a drawing can be saved in. PDF has every sheet; DXF and DWG follow SolidWorks' own option for
        // drawings with several sheets (Tools > Options > Export).
        private static readonly FormatInfo[] DrawingFormats = {
            new FormatInfo("pdf", "PDF", ".pdf", ".pdf", "PDF"),
            new FormatInfo("dxf", "DXF", ".dxf", ".dxf", "Drawing DXF"),
            new FormatInfo("dwg", "DWG", ".dwg", ".dwg", "Drawing DWG"),
            new FormatInfo("edrw", "eDrawings", ".edrw", ".edrw", "eDrawings")
        };

        // A drawing made ready to save: open (in its own window) and active. Release closes it again if it was opened here.
        private Prepared PrepareDrawing(DrawingRow drawing)
        {
            if (!File.Exists(drawing.Path)) throw new InvalidOperationException(drawing.Title + " is no longer there. Click Refresh.");
            var model = app.GetOpenDocumentByName(drawing.Path) as IModelDoc2;
            var prepared = new Prepared { Model = model, WasVisible = model != null && model.Visible, Configuration = null };
            if (model == null || !model.Visible)
            {
                int errors = 0, warnings = 0;
                model = app.OpenDoc6(drawing.Path, (int)swDocumentTypes_e.swDocDRAWING,
                    (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly), "", ref errors, ref warnings) as IModelDoc2;
                if (model == null) throw new InvalidOperationException("SolidWorks couldn't open " + drawing.Title + " (error " + errors + ").");
                prepared.Model = model;
            }
            int activation = 0;
            app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation);
            return prepared;
        }

        // Saves a drawing: PDF with every sheet, anything else by its extension.
        private void WriteDrawing(IModelDoc2 drawing, string file)
        {
            if (!file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) { WriteModel(drawing, file); return; }
            var data = app.GetExportFileData((int)swExportDataFileType_e.swExportPdfData) as IExportPdfData;
            if (data != null) data.SetSheets((int)swExportDataSheetsToExport_e.swExportData_ExportAllSheets, null);
            int errors = 0, warnings = 0;
            bool ok = drawing.Extension.SaveAs(file, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), data, ref errors, ref warnings);
            if (!ok || errors != 0 || !File.Exists(file))
                throw new InvalidOperationException("SolidWorks couldn't save " + Path.GetFileName(file) + SaveError(errors) + ".");
        }

        // ", with 4 bodies and 2 flat patterns" for the scan summary.
        private static string Extras(int bodies, int flats)
        {
            var parts = new List<string>();
            if (bodies > 0) parts.Add(Plural(bodies, "body", "bodies"));
            if (flats > 0) parts.Add(Plural(flats, "flat pattern"));
            return parts.Count == 0 ? "" : ", with " + String.Join(" and ", parts);
        }

        private static string Plural(int count, string one, string many = null)
        {
            return count + " " + (count == 1 ? one : many ?? one + "s");
        }

        private static object RowJson(Row row)
        {
            return new {
                key = row.Key, path = row.Path, title = row.Title, name = row.Name, kind = row.Kind, configuration = row.Configuration,
                configurations = row.Configurations, quantity = row.Quantity, top = row.Top, toolbox = row.Toolbox,
                excluded = row.Excluded, within = row.Within, isVirtual = row.Virtual, sheetBodies = row.SheetBodies, material = row.Material,
                properties = row.Properties, problem = row.Problem,
                flats = row.Flats.Select(flat => new { item = flat.Item, bodies = flat.Bodies, properties = flat.Properties }).ToList(),
                bodies = row.BodyItems.Select(body => new {
                    item = body.Item, bodies = body.Bodies, sheet = body.Sheet, material = body.Material, properties = body.Properties
                }).ToList()
            };
        }

        private static string SafePath(IModelDoc2 model)
        {
            try { return model.GetPathName() ?? ""; } catch (COMException) { return ""; }
        }

        private static string RowKey(string path, string title, string configuration)
        {
            return (String.IsNullOrEmpty(path) ? "title:" + title : path).ToLowerInvariant() + "|" + configuration;
        }

        // A part: its active configuration, or every configuration when asked.
        private List<Row> ScanPart(Session current, IModelDoc2 part, ExportSettings settings)
        {
            var rows = new List<Row>();
            string active = ActiveConfiguration(part);
            var names = ConfigurationNames(part);
            var wanted = settings.AllConfigurations && names.Count > 1 ? names : new List<string> { active };
            try
            {
                foreach (var configuration in wanted)
                {
                    var row = NewRow(part, configuration, names.Count);
                    row.Top = true;
                    row.Quantity = 1;
                    try
                    {
                        if (!Activate(part, configuration))
                            throw new InvalidOperationException("SolidWorks couldn't switch to this configuration to read it.");
                        ReadDetails(row, part);
                    }
                    catch (Exception error) { row.Problem = error.Message; }
                    rows.Add(row);
                }
            }
            finally { SwitchBack(current, part, active); }
            return rows;
        }

        private Row NewRow(IModelDoc2 model, string configuration, int configurations)
        {
            string path = SafePath(model);
            string title = model.GetTitle();
            var row = new Row {
                Model = model, Path = path, Title = title, Configuration = configuration, Configurations = configurations,
                Kind = model is IAssemblyDoc ? "assembly" : "part", Key = RowKey(path, title, configuration)
            };
            row.Name = FileStem(path.Length > 0 ? path : title);
            return row;
        }

        // A file's name without its folder or extension. Virtual components are named "Part1^Assembly", shown as "Part1".
        private static string FileStem(string path)
        {
            string name = path;
            try { name = Path.GetFileName(path); } catch (ArgumentException) { }
            foreach (var extension in new[] { ".sldprt", ".sldasm" })
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - extension.Length);
            int caret = name.IndexOf('^');
            return caret > 0 ? name.Substring(0, caret) : name;
        }

        // An assembly: itself, then every unique part (and sub-assembly) it uses, in the configuration it uses, with how
        // many there are in all. Suppressed components and envelopes are left out, with everything under them.
        private List<Row> ScanAssembly(Session current, IModelDoc2 assembly, ExportSettings settings, out int resolved)
        {
            resolved = 0;
            var top = NewRow(assembly, ActiveConfiguration(assembly), ConfigurationNames(assembly).Count);
            top.Top = true;
            top.Quantity = 1;
            try { ReadDetails(top, assembly); } catch (Exception error) { top.Problem = error.Message; }
            var rows = new List<Row> { top };
            var byKey = new Dictionary<string, Row>();

            var components = ((IAssemblyDoc)assembly).GetComponents(false) as object[] ?? new object[0];
            var skipped = new HashSet<string>();
            var excluded = new HashSet<string>();
            // Each component's name to the key of the nearest listed assembly at or above it.
            var assemblyOf = new Dictionary<string, string>();
            // Parents come before their children, so a component can check whether something above it was skipped.
            foreach (var item in components)
            {
                var component = item as IComponent2;
                if (component == null) continue;
                string name = SafeName(component);
                var parent = SafeParent(component);
                string parentName = parent == null ? "" : SafeName(parent);
                if (parentName.Length > 0 && skipped.Contains(parentName)) { skipped.Add(name); continue; }
                int state = component.GetSuppression2();
                if (state == (int)swComponentSuppressionState_e.swComponentSuppressed || SafeEnvelope(component)) { skipped.Add(name); continue; }
                bool isExcluded = (parentName.Length > 0 && excluded.Contains(parentName)) || SafeExcluded(component);
                if (isExcluded) excluded.Add(name);

                if (state == (int)swComponentSuppressionState_e.swComponentLightweight ||
                    state == (int)swComponentSuppressionState_e.swComponentFullyLightweight)
                {
                    try
                    {
                        component.SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved);
                        resolved++;
                    }
                    catch (COMException) { }
                }
                var model = component.GetModelDoc2() as IModelDoc2;
                if (model == null) { skipped.Add(name); continue; }
                bool isAssembly = model is IAssemblyDoc;
                string within;
                if (parentName.Length == 0 || !assemblyOf.TryGetValue(parentName, out within)) within = top.Key;
                if (isAssembly && !settings.IncludeSubassemblies) { assemblyOf[name] = within; continue; }

                string path = SafeComponentPath(component, model);
                string configuration = component.ReferencedConfiguration ?? "";
                string key = RowKey(path, model.GetTitle(), configuration);
                if (isAssembly) assemblyOf[name] = key;
                Row row;
                if (byKey.TryGetValue(key, out row))
                {
                    if (!row.Within.Contains(within)) row.Within.Add(within);
                    row.Quantity++;
                    row.Excluded = row.Excluded && isExcluded;
                    continue;
                }
                row = NewRow(model, configuration, ConfigurationNames(model).Count);
                row.Path = path;
                row.Key = key;
                row.Name = FileStem(path.Length > 0 ? path : model.GetTitle());
                row.Quantity = 1;
                row.Within.Add(within);
                row.Excluded = isExcluded;
                try { row.Virtual = component.IsVirtual; } catch (COMException) { }
                try { row.Toolbox = model.Extension.ToolboxPartType != 0; } catch (COMException) { }
                if (!isAssembly)
                {
                    try
                    {
                        object bodyInfo;
                        var solids = component.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo) as object[];
                        row.Bodies = solids == null ? 0 : solids.Length;
                        row.SheetBodies = SheetBodies(solids);
                    }
                    catch (COMException) { }
                }
                try { ReadComponentDetails(current, row, model); } catch (Exception error) { row.Problem = error.Message; }
                byKey.Add(key, row);
                rows.Add(row);
            }
            // The assembly first, then sub-assemblies, then parts, each by name.
            return rows.Take(1).Concat(rows.Skip(1).OrderBy(row => row.Kind == "assembly" ? 0 : 1)
                .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(row => row.Configuration, StringComparer.CurrentCultureIgnoreCase)).ToList();
        }

        private static string SafeName(IComponent2 component)
        {
            try { return component.Name2 ?? ""; } catch (COMException) { return ""; }
        }

        private static IComponent2 SafeParent(IComponent2 component)
        {
            try { return component.GetParent() as IComponent2; } catch (COMException) { return null; }
        }

        private static bool SafeEnvelope(IComponent2 component)
        {
            try { return component.IsEnvelope(); } catch (COMException) { return false; }
        }

        private static bool SafeExcluded(IComponent2 component)
        {
            try { return component.ExcludeFromBOM; } catch (COMException) { return false; }
        }

        private static string SafeComponentPath(IComponent2 component, IModelDoc2 model)
        {
            try
            {
                string path = component.GetPathName();
                if (!String.IsNullOrEmpty(path)) return path;
            }
            catch (COMException) { }
            return SafePath(model);
        }

        private static int SheetBodies(object[] bodies)
        {
            if (bodies == null) return 0;
            return bodies.Count(body => body is IBody2 && ((IBody2)body).IsSheetMetal());
        }

        // A component's model, read in the configuration the assembly uses. Only sheet-metal and multibody parts need
        // that configuration active (their cut list and bodies are read from the model); SolidWorks is switched back.
        private void ReadComponentDetails(Session current, Row row, IModelDoc2 model)
        {
            ReadProperties(row, model);
            var part = model as IPartDoc;
            if (part == null || (row.SheetBodies == 0 && row.Bodies <= 1)) return;
            string active = ActiveConfiguration(model);
            if (!Activate(model, row.Configuration))
                throw new InvalidOperationException("SolidWorks couldn't switch " + row.Title + " to configuration " + row.Configuration +
                    " to read its bodies and flat patterns.");
            try
            {
                if (row.SheetBodies > 0)
                {
                    row.Flats = ReadFlats(model, row.SheetBodies);
                    row.Problem = UnmatchedFlats(model, row.Flats);
                }
                if (row.Bodies > 1) row.BodyItems = ReadBodies(model, part, row.Configuration);
            }
            finally { SwitchBack(current, model, active); }
        }

        // A document in its active configuration (the row's): properties, material, bodies and flat patterns.
        private static void ReadDetails(Row row, IModelDoc2 model)
        {
            ReadProperties(row, model);
            var part = model as IPartDoc;
            if (part == null) return;
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            row.Bodies = bodies == null ? 0 : bodies.Length;
            row.SheetBodies = SheetBodies(bodies);
            if (row.SheetBodies > 0)
            {
                row.Flats = ReadFlats(model, row.SheetBodies);
                row.Problem = UnmatchedFlats(model, row.Flats);
            }
            if (row.Bodies > 1) row.BodyItems = ReadBodies(model, part, row.Configuration);
        }

        // File properties, overridden by the configuration's own, and the part's material.
        private static void ReadProperties(Row row, IModelDoc2 model)
        {
            foreach (var scope in new[] { "", row.Configuration })
            {
                ICustomPropertyManager manager = null;
                try { manager = model.Extension.CustomPropertyManager[scope]; } catch (COMException) { }
                foreach (var pair in ReadAll(manager)) row.Properties[pair.Key] = pair.Value;
            }
            var part = model as IPartDoc;
            if (part != null)
            {
                try
                {
                    string database;
                    row.Material = part.GetMaterialPropertyName2(row.Configuration, out database) ?? "";
                }
                catch (COMException) { }
            }
        }

        private static Dictionary<string, string> ReadAll(ICustomPropertyManager manager)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (manager == null) return values;
            var names = new List<string>();
            try
            {
                var raw = manager.GetNames() as Array;
                if (raw != null) foreach (var item in raw) if (item != null) names.Add(item.ToString());
            }
            catch (COMException) { }
            foreach (var name in names.Take(200))
            {
                if (name.Length == 0) continue;
                try
                {
                    string expression, evaluated;
                    bool wasResolved, linked;
                    manager.Get6(name, false, out expression, out evaluated, out wasResolved, out linked);
                    values[name] = evaluated ?? expression ?? "";
                }
                catch (COMException) { }
            }
            return values;
        }

        // One flat pattern per cut-list item that holds sheet-metal bodies, with the item's properties (SolidWorks
        // fills in Sheet Metal Thickness, Bounding Box Length and Width, and Material; Auto Cut List adds Description).
        private static List<Flat> ReadFlats(IModelDoc2 model, int sheetBodies)
        {
            var flats = new List<Flat>();
            foreach (var item in SheetMetalItems(model))
            {
                var flat = new Flat { Item = item.Feature.Name, Bodies = item.Bodies.Length };
                IFeature feature = item.Feature;
                ICustomPropertyManager manager = null;
                try { manager = feature.CustomPropertyManager; } catch (COMException) { }
                flat.Properties = ReadAll(manager);
                flats.Add(flat);
            }
            // A sheet-metal part with no cut list yet still has one flat pattern to export.
            if (flats.Count == 0 && sheetBodies > 0) flats.Add(new Flat { Item = "", Bodies = sheetBodies });
            return flats;
        }

        // In a part with several flat patterns, the cut-list items whose flat pattern can't be found (they couldn't be
        // exported), for the row's problem note.
        private static string UnmatchedFlats(IModelDoc2 model, List<Flat> flats)
        {
            var flatPatterns = FlatPatternFeatures(model);
            if (flatPatterns.Count < 2) return "";
            var missing = SheetMetalItems(model).Where(item => FlatPatternFor(model, flatPatterns, item.Bodies) == null)
                .Select(item => item.Feature.Name).ToList();
            return missing.Count == 0 ? "" : "No flat pattern was found for " + String.Join(", ", missing) +
                ", so " + (missing.Count == 1 ? "it" : "they") + " can't be exported as DXF or DWG.";
        }

        // The bodies of a multibody part: one per cut-list item, or, when the part has no cut list, one per solid body.
        private static List<BodyItem> ReadBodies(IModelDoc2 model, IPartDoc part, string configuration)
        {
            var list = new List<BodyItem>();
            foreach (var item in CutListItems(model, false))
            {
                ICustomPropertyManager manager = null;
                try { manager = item.Feature.CustomPropertyManager; } catch (COMException) { }
                var properties = ReadAll(manager);
                string material;
                properties.TryGetValue("Material", out material);
                list.Add(new BodyItem { Item = item.Feature.Name, Bodies = item.Bodies.Length, Sheet = SheetBodies(item.Bodies) > 0,
                    Material = material ?? "", Properties = properties });
            }
            if (list.Count > 0) return list;
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[] ?? new object[0];
            foreach (var body in bodies.OfType<IBody2>())
            {
                string material = "";
                try
                {
                    string database;
                    material = body.GetMaterialPropertyName(configuration, out database) ?? "";
                }
                catch (COMException) { }
                list.Add(new BodyItem { Item = body.Name ?? "", Bodies = 1, Sheet = body.IsSheetMetal(), Material = material });
            }
            return list;
        }

        private sealed class CutListItem
        {
            public IFeature Feature;
            public object[] Bodies;
        }

        // Cut-list items with sheet-metal bodies, in tree order.
        private static List<CutListItem> SheetMetalItems(IModelDoc2 model)
        {
            return CutListItems(model, true);
        }

        // Cut-list items that hold bodies (only sheet-metal ones when asked), in tree order. The cut list is updated
        // first if it has never been.
        private static List<CutListItem> CutListItems(IModelDoc2 model, bool sheetOnly)
        {
            var items = new List<CutListItem>();
            for (var root = model.FirstFeature() as IFeature; root != null; root = root.GetNextFeature() as IFeature)
            {
                if (root.GetTypeName2() != "SolidBodyFolder") continue;
                try
                {
                    var folder = root.GetSpecificFeature2() as IBodyFolder;
                    if (folder != null && folder.GetAutomaticCutList() && !HasPopulatedCutList(root)) folder.UpdateCutList();
                }
                catch (COMException) { }
                for (var item = root.GetFirstSubFeature() as IFeature; item != null; item = item.GetNextSubFeature() as IFeature)
                {
                    if (item.GetTypeName2() != "CutListFolder") continue;
                    var folder = item.GetSpecificFeature2() as IBodyFolder;
                    if (folder == null || folder.GetBodyCount() == 0) continue;
                    var bodies = folder.GetBodies() as object[];
                    if (bodies == null || bodies.Length == 0 || (sheetOnly && SheetBodies(bodies) == 0)) continue;
                    items.Add(new CutListItem { Feature = item, Bodies = bodies });
                }
            }
            return items;
        }

        private static bool HasPopulatedCutList(IFeature solidBodies)
        {
            for (var item = solidBodies.GetFirstSubFeature() as IFeature; item != null; item = item.GetNextSubFeature() as IFeature)
                if (item.GetTypeName2() == "CutListFolder" && ((IBodyFolder)item.GetSpecificFeature2()).GetBodyCount() > 0)
                    return true;
            return false;
        }

        // The preview SolidWorks saved in the file, as a PNG. Unsaved and virtual documents have none.
        private object Preview(Session current, string key)
        {
            string cached;
            if (key != null && current.Previews.TryGetValue(key, out cached))
                return new { type = "preview", key, image = cached };
            Row row;
            DrawingRow drawing;
            string image = "";
            string previewPath = null, previewConfiguration = "";
            if (key != null && current.Rows.TryGetValue(key, out row) && !row.Virtual && File.Exists(row.Path))
            {
                previewPath = row.Path;
                previewConfiguration = row.Configuration;
            }
            else if (key != null && current.Drawings.TryGetValue(key, out drawing) && File.Exists(drawing.Path)) previewPath = drawing.Path;
            if (previewPath != null)
            {
                string bitmap = Path.Combine(Path.GetTempPath(), "auto-export-preview-" + Guid.NewGuid().ToString("N") + ".bmp");
                try
                {
                    if (app.GetPreviewBitmapFile(previewPath, previewConfiguration, bitmap) && File.Exists(bitmap))
                    {
                        using (var picture = System.Drawing.Image.FromFile(bitmap))
                        using (var stream = new MemoryStream())
                        {
                            picture.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                            image = Convert.ToBase64String(stream.ToArray());
                        }
                    }
                }
                catch (Exception) { image = ""; }
                finally { try { if (File.Exists(bitmap)) File.Delete(bitmap); } catch (Exception) { } }
            }
            if (key != null) current.Previews[key] = image;
            return new { type = "preview", key, image };
        }

        // A body on its own, for the window's 3D viewer: its triangles, grouped by SolidWorks face, with its colors.
        // The part is switched to the row's configuration to find the body, then back.
        private object BodyPreview(Session current, string key, string item)
        {
            Row row;
            if (key == null || !current.Rows.TryGetValue(key, out row) || !(row.Model is IPartDoc))
                return new { type = "preview", key, item, image = "" };
            var mesh = new MeshData();
            var model = row.Model;
            string active = ActiveConfiguration(model);
            try
            {
                if (Activate(model, row.Configuration))
                {
                    var body = FindBody(model, (IPartDoc)model, item);
                    mesh = PreviewMesh(body, AppearanceColor(model, "MaterialPropertyValues"));
                }
            }
            catch (Exception) { mesh = new MeshData(); }
            finally { SwitchBack(current, model, active); }
            return new {
                type = "preview", key, item, image = "", mesh = mesh.Points, meshFaces = mesh.Faces, meshColors = mesh.FaceColors,
                color = mesh.BodyColor
            };
        }

        // Tessellated geometry for the viewer, as Auto Cut List sends it.
        private sealed class MeshData
        {
            public float[] Points = new float[0];
            // Triangles per SolidWorks face, in order, so the viewer can draw real model edges.
            public int[] Faces = new int[0];
            // Red, green, blue (0 to 1) for each face in Faces; empty when SolidWorks reports no colors.
            public double[] FaceColors = new double[0];
            public double[] BodyColor;
        }

        private static MeshData PreviewMesh(IBody2 body, double[] partColor)
        {
            var mesh = new MeshData();
            if (body == null) return mesh;
            try
            {
                var points = new List<float>();
                var counts = new List<int>();
                var colors = new List<double>();
                bool painted = false;
                mesh.BodyColor = AppearanceColor(body, "MaterialPropertyValues2") ?? partColor;
                var faces = body.GetFaces() as object[];
                if (faces == null) return mesh;
                foreach (var item in faces)
                {
                    var face = item as IFace2;
                    if (face == null) continue;
                    var triangles = face.GetTessTriangles(true) as float[];
                    if (triangles == null || triangles.Length % 9 != 0) continue;
                    points.AddRange(triangles);
                    counts.Add(triangles.Length / 9);
                    var own = AppearanceColor(face, "MaterialPropertyValues");
                    painted |= own != null;
                    colors.AddRange(own ?? mesh.BodyColor ?? new[] { -1.0, -1.0, -1.0 });
                }
                mesh.Points = points.ToArray();
                mesh.Faces = counts.ToArray();
                // Per-face colors only when a face has its own; otherwise the body color covers every face.
                if (painted && mesh.BodyColor != null) mesh.FaceColors = colors.ToArray();
                else if (painted) mesh.FaceColors = colors.Select(value => value < 0 ? 0.7 : value).ToArray();
                return mesh;
            }
            catch (COMException) { return new MeshData(); }
        }

        // A display color from SolidWorks' material property values (red, green, blue, ... each 0 to 1), read
        // late bound so a SolidWorks version without the property simply has no color. Null when none is set.
        private static double[] AppearanceColor(object target, string property)
        {
            if (target == null) return null;
            try
            {
                var values = target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, null) as double[];
                if (values == null || values.Length < 3) return null;
                for (int i = 0; i < 3; i++)
                    if (Double.IsNaN(values[i]) || values[i] < 0 || values[i] > 1) return null;
                return new[] { values[0], values[1], values[2] };
            }
            catch (Exception) { return null; }
        }

        // ---------------------------------------------------------------------------------------------------------
        // Exporting
        // ---------------------------------------------------------------------------------------------------------

        private sealed class FormatInfo
        {
            public string Key, Name, PartExtension, AssemblyExtension, Folder;
            public FormatInfo(string key, string name, string part, string assembly, string folder)
            {
                Key = key; Name = name; PartExtension = part; AssemblyExtension = assembly; Folder = folder;
            }
        }

        // SolidWorks picks the format from the file extension. Options not set here (STL resolution, IGES surfaces,
        // Parasolid version and so on) come from SolidWorks' own Tools > Options > Export settings.
        private static readonly FormatInfo[] Formats = {
            new FormatInfo("step", "STEP", ".step", ".step", "STEP"),
            new FormatInfo("iges", "IGES", ".igs", ".igs", "IGES"),
            new FormatInfo("x_t", "Parasolid (x_t)", ".x_t", ".x_t", "Parasolid"),
            new FormatInfo("x_b", "Parasolid binary (x_b)", ".x_b", ".x_b", "Parasolid"),
            new FormatInfo("sat", "ACIS (sat)", ".sat", ".sat", "ACIS"),
            new FormatInfo("stl", "STL", ".stl", ".stl", "STL"),
            new FormatInfo("3mf", "3MF", ".3mf", ".3mf", "3MF"),
            new FormatInfo("amf", "AMF", ".amf", ".amf", "AMF"),
            new FormatInfo("wrl", "VRML", ".wrl", ".wrl", "VRML"),
            new FormatInfo("3dxml", "3D XML", ".3dxml", ".3dxml", "3D XML"),
            new FormatInfo("edrawings", "eDrawings", ".eprt", ".easm", "eDrawings")
        };

        // The DXF/DWG versions SolidWorks writes (swDxfFormat_e values), for its swDxfVersion setting.
        private static readonly KeyValuePair<string, string>[] DxfVersions = {
            new KeyValuePair<string, string>("R12", "R12"),
            new KeyValuePair<string, string>("R13", "R13"),
            new KeyValuePair<string, string>("R14", "R14"),
            new KeyValuePair<string, string>("R2000", "R2000-2002"),
            new KeyValuePair<string, string>("R2004", "R2004-2006"),
            new KeyValuePair<string, string>("R2007", "R2007-2009"),
            new KeyValuePair<string, string>("R2010", "R2010-2012"),
            new KeyValuePair<string, string>("R2013", "R2013-2017"),
            new KeyValuePair<string, string>("R2018", "R2018 and later")
        };

        private static int DxfVersionValue(string key)
        {
            int index = Array.FindIndex(DxfVersions, version => version.Key == key);
            return index < 0 ? 3 : index;
        }

        // Flat-pattern contents for ExportToDWG2 (its SheetMetalOptions bitmask). Geometry is always included.
        internal const int FlatGeometry = 1, FlatHiddenEdges = 2, FlatBendLines = 4, FlatSketches = 8,
            FlatCoplanarFaces = 16, FlatLibraryFeatures = 32, FlatFormingTools = 64;
        private const int FlatOptionMask = 127;
        // ExportToDWG2's action for exporting a sheet-metal flat pattern (swExportToDWG_e.swExportToDWG_ExportSheetMetal).
        private const int ExportSheetMetal = 1;

        // A model made ready to export: open in a window, active, and in the row's configuration. Release puts back
        // what Prepare changed.
        private sealed class Prepared
        {
            public IModelDoc2 Model;
            public bool WasVisible;
            public string Configuration;
        }

        private Prepared Prepare(Row row)
        {
            var model = row.Model;
            try { model.GetTitle(); }
            catch (Exception) { throw new InvalidOperationException(row.Title + " is no longer open. Click Refresh and try again."); }
            var prepared = new Prepared { Model = model, WasVisible = model.Visible };
            if (!prepared.WasVisible && !row.Virtual && File.Exists(row.Path))
            {
                int errors = 0, warnings = 0;
                var opened = app.OpenDoc6(row.Path, row.Kind == "assembly" ? (int)swDocumentTypes_e.swDocASSEMBLY : (int)swDocumentTypes_e.swDocPART,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errors, ref warnings) as IModelDoc2;
                if (opened != null) prepared.Model = model = opened;
            }
            int activation = 0;
            app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation);
            prepared.Configuration = ActiveConfiguration(model);
            if (!Activate(model, row.Configuration))
                throw new InvalidOperationException("SolidWorks couldn't switch " + row.Title + " to configuration " + row.Configuration + ".");
            return prepared;
        }

        private void Release(Session current, Prepared prepared)
        {
            if (prepared.Configuration != null) SwitchBack(current, prepared.Model, prepared.Configuration);
            // Closing the window of a component's model leaves it loaded in the assembly, as it was before.
            if (!prepared.WasVisible)
                try { app.CloseDoc(prepared.Model.GetTitle()); } catch (Exception) { }
        }

        private object Export(Session current, Output[] outputs, ExportSettings settings)
        {
            outputs = outputs ?? new Output[0];
            if (outputs.Length == 0) throw new InvalidOperationException("Nothing to export. Check some rows and choose a format.");
            if (current.Document == null || !IsOpen(current.Document))
                throw new InvalidOperationException("The scanned document is no longer open. Choose one and try again.");
            current.Cancel = false;
            var results = new Dictionary<string, object>[outputs.Length];
            int done = 0, written = 0, skipped = 0, failed = 0;
            var folders = new List<string>();

            var active = app.ActiveDoc as IModelDoc2;
            int stepAP = settings.StepAP, dxfVersion = DxfVersionValue(settings.DxfVersion);
            int oldStep = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP);
            int oldDxf = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfVersion);
            bool anyStep = outputs.Any(output => output.Kind == "model" && output.Format == "step");
            // Flat patterns (one per file or all in one) and drawings saved as DXF or DWG use the chosen DXF/DWG version.
            bool anyFlat = outputs.Any(output => output.Kind == "flat" || output.Kind == "flats" ||
                (output.Kind == "drawing" && (output.Format == "dxf" || output.Format == "dwg")));
            try
            {
                if (anyStep && oldStep != stepAP &&
                    !app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP, stepAP))
                    current.Warnings.Add("SolidWorks wouldn't use STEP AP" + stepAP + ", so the STEP files use AP" + oldStep + ".");
                if (anyFlat && oldDxf != dxfVersion &&
                    !app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfVersion, dxfVersion))
                    current.Warnings.Add("SolidWorks wouldn't use DXF/DWG version " + settings.DxfVersion + ", so the flat patterns use its own setting.");

                // One row at a time, so each model is opened and switched once for all of its files.
                var groups = outputs.Select((output, index) => new { output, index }).GroupBy(entry => entry.output.Row ?? "");
                foreach (var group in groups)
                {
                    Row row;
                    DrawingRow drawing = null;
                    if (!current.Rows.TryGetValue(group.Key, out row)) current.Drawings.TryGetValue(group.Key, out drawing);
                    Prepared prepared = null;
                    string problem = row == null && drawing == null ? "This row is no longer in the scan. Click Refresh and try again." : null;
                    try
                    {
                        if (problem == null && !current.Cancel) prepared = drawing != null ? PrepareDrawing(drawing) : Prepare(row);
                    }
                    catch (Exception error) { problem = error.Message; }
                    try
                    {
                        foreach (var entry in group)
                        {
                            var output = entry.output;
                            string file = output.File ?? "";
                            if (current.Cancel)
                                results[entry.index] = Result("canceled", file, "Stopped before this file.");
                            else if (problem != null)
                                results[entry.index] = Result("failed", file, problem);
                            else
                            {
                                try
                                {
                                    string target = drawing != null ? ValidateDrawingOutput(output) : ValidateOutput(output, row);
                                    bool skip;
                                    target = ResolveConflict(target, settings.Conflict, out skip);
                                    if (skip) results[entry.index] = Result("skipped", target, "Already exists.");
                                    else
                                    {
                                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                                        var notes = new List<string>();
                                        if (drawing != null) WriteDrawing(prepared.Model, target);
                                        else if (output.Kind == "flat") notes = WriteFlat(prepared.Model, row, output.Item, target, settings);
                                        else if (output.Kind == "flats")
                                            notes = output.Format == "dwg" ? WriteCombinedDwg(prepared.Model, row, target, settings)
                                                : WriteCombined(prepared.Model, row, target, settings);
                                        else if (output.Kind == "body") WriteBody(prepared.Model, row, output.Item, target);
                                        else WriteModel(prepared.Model, target);
                                        results[entry.index] = Result("ok", target, String.Join(" ", notes));
                                        string folder = Path.GetDirectoryName(target);
                                        if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
                                    }
                                }
                                catch (Exception error) { results[entry.index] = Result("failed", file, error.Message); }
                            }
                            string status = (string)results[entry.index]["status"];
                            if (status == "ok") written++; else if (status == "skipped") skipped++; else if (status == "failed") failed++;
                            done++;
                            Push(current, new { type = "progress", push = true, done, total = outputs.Length,
                                file = (string)results[entry.index]["file"], status });
                        }
                    }
                    finally { if (prepared != null) Release(current, prepared); }
                }
            }
            finally
            {
                if (anyStep) app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP, oldStep);
                if (anyFlat) app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfVersion, oldDxf);
                if (active != null && IsOpen(active))
                {
                    int activation = 0;
                    try { app.ActivateDoc3(active.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                    catch (Exception) { }
                }
            }

            int canceled = outputs.Length - written - skipped - failed;
            var parts = new List<string> { Plural(written, "file") + " exported" };
            if (skipped > 0) parts.Add(skipped + " skipped (already there)");
            if (failed > 0) parts.Add(failed + " failed");
            if (canceled > 0) parts.Add(canceled + " not exported (stopped)");
            string folderText = folders.Count == 1 ? " to " + folders[0] : folders.Count > 1 ? " to " + Plural(folders.Count, "folder") : "";
            string root = CommonFolder(folders);
            if (settings.OpenFolder && written > 0 && root.Length > 0)
                try { OpenFolder(root); } catch (Exception) { }
            return new {
                type = "exported", ok = failed == 0, message = String.Join(", ", parts) + folderText + ".", folder = root, results
            };
        }

        private static Dictionary<string, object> Result(string status, string file, string message)
        {
            return new Dictionary<string, object> { { "status", status }, { "file", file }, { "message", message } };
        }

        // The deepest folder that holds every file written, for Open folder.
        internal static string CommonFolder(List<string> folders)
        {
            if (folders.Count == 0) return "";
            var common = folders[0].TrimEnd('\\').Split('\\');
            int length = common.Length;
            foreach (var folder in folders.Skip(1))
            {
                var parts = folder.TrimEnd('\\').Split('\\');
                length = Math.Min(length, parts.Length);
                for (int i = 0; i < length; i++)
                    if (!String.Equals(parts[i], common[i], StringComparison.OrdinalIgnoreCase)) { length = i; break; }
            }
            if (length == 0) return "";
            string path = String.Join("\\", common.Take(length));
            return path.EndsWith(":") ? path + "\\" : path;
        }

        // The window builds every path; the add-in checks it before writing anything: a full path, a file name
        // Windows accepts, and the extension that matches the format.
        private static string ValidateOutput(Output output, Row row)
        {
            string file = output.File ?? "";
            if (file.Trim().Length == 0) throw new InvalidOperationException("No file name was given.");
            string expected;
            if (output.Kind == "flats")
            {
                if (row != null && row.Kind != "part") throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat patterns.");
                if (output.Format != "dxf" && output.Format != "dwg") throw new InvalidOperationException("Unknown flat-pattern format " + output.Format + ".");
                expected = "." + output.Format;
            }
            else if (output.Kind == "flat")
            {
                if (output.Format != "dxf" && output.Format != "dwg") throw new InvalidOperationException("Unknown flat-pattern format " + output.Format + ".");
                expected = "." + output.Format;
            }
            else if (output.Kind == "body")
            {
                var format = Formats.FirstOrDefault(candidate => candidate.Key == output.Format);
                if (format == null) throw new InvalidOperationException("Unknown format " + output.Format + ".");
                if (row != null && row.Kind != "part") throw new InvalidOperationException(row.Title + " isn't a part, so it has no bodies.");
                if (String.IsNullOrEmpty(output.Item)) throw new InvalidOperationException("No body was named.");
                expected = format.PartExtension;
            }
            else if (output.Kind == "model")
            {
                var format = Formats.FirstOrDefault(candidate => candidate.Key == output.Format);
                if (format == null) throw new InvalidOperationException("Unknown format " + output.Format + ".");
                expected = row != null && row.Kind == "assembly" ? format.AssemblyExtension : format.PartExtension;
            }
            else throw new InvalidOperationException("Unknown kind of export: " + output.Kind + ".");
            return CheckPath(file, expected);
        }

        private static string ValidateDrawingOutput(Output output)
        {
            if (output.Kind != "drawing") throw new InvalidOperationException("A drawing can only be saved as a drawing.");
            var format = DrawingFormats.FirstOrDefault(candidate => candidate.Key == output.Format);
            if (format == null) throw new InvalidOperationException("Unknown drawing format " + output.Format + ".");
            return CheckPath(output.File ?? "", format.PartExtension);
        }

        internal static string CheckPath(string file, string extension)
        {
            if (file.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(file) || file.StartsWith("\\\\?\\"))
                throw new InvalidOperationException("Not a usable path: " + file);
            string full = Path.GetFullPath(file);
            string name = Path.GetFileName(full);
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Trim().TrimEnd('.').Length == 0)
                throw new InvalidOperationException("Not a usable file name: " + name);
            if (!String.Equals(Path.GetExtension(full), extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(name + " should end in " + extension + ".");
            if (full.Length >= 260)
                throw new InvalidOperationException("The path is too long for SolidWorks (" + full.Length + " characters): " + full);
            return full;
        }

        // What to do when the file is already there: "replace" it, "skip" it, or "number" (keep both, as "Name (2)").
        internal static string ResolveConflict(string path, string policy, out bool skip)
        {
            skip = false;
            if (!File.Exists(path)) return path;
            if (policy == "skip") { skip = true; return path; }
            if (policy != "number") return path;
            string folder = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
            for (int number = 2; ; number++)
            {
                string candidate = Path.Combine(folder, stem + " (" + number + ")" + extension);
                if (!File.Exists(candidate)) return candidate;
            }
        }

        private static void WriteModel(IModelDoc2 model, string file)
        {
            int errors = 0, warnings = 0;
            bool ok = model.Extension.SaveAs(file, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, ref errors, ref warnings);
            if (!ok || errors != 0 || !File.Exists(file))
                throw new InvalidOperationException("SolidWorks couldn't export " + Path.GetFileName(file) + SaveError(errors) + ".");
        }

        private static string SaveError(int errors)
        {
            // swFileSaveError_e bits.
            if (errors == 0) return "";
            if ((errors & 16) != 0) return " (the file is open in another program)";
            if ((errors & 2) != 0) return " (the file is read-only)";
            if ((errors & 32) != 0) return " (this SolidWorks can't save that format)";
            if ((errors & 8) != 0) return " (the name contains @)";
            return " (SolidWorks error " + errors + ")";
        }

        // One body on its own: a copy of it goes into a new, unsaved part (from SolidWorks' default part template),
        // which is exported and closed. The copy is plain geometry in the part's coordinates; it doesn't keep the
        // part's features, colors or material.
        private void WriteBody(IModelDoc2 model, Row row, string item, string file)
        {
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no bodies.");
            var body = FindBody(model, part, item);
            if (body == null) throw new InvalidOperationException(item + " is no longer in " + row.Title + ". Click Refresh.");
            var copy = body.Copy() as IBody2;
            if (copy == null) throw new InvalidOperationException("SolidWorks couldn't copy " + item + " to export it.");
            string template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            if (String.IsNullOrEmpty(template) || !File.Exists(template))
                throw new InvalidOperationException("Exporting a single body needs SolidWorks' default part template, and none is set. " +
                    "Choose one in Tools > Options > System Options > Default Templates.");
            var temporary = app.NewDocument(template, 0, 0, 0) as IModelDoc2;
            if (temporary == null) throw new InvalidOperationException("SolidWorks couldn't make a new part to export " + item + " from.");
            string title = temporary.GetTitle();
            try
            {
                var feature = ((IPartDoc)temporary).CreateFeatureFromBody3(copy, false, 0) as IFeature;
                if (feature == null) throw new InvalidOperationException("SolidWorks couldn't put a copy of " + item + " into a new part to export it.");
                WriteModel(temporary, file);
            }
            finally
            {
                try { app.QuitDoc(title); } catch (Exception) { }
                int activation = 0;
                try { app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                catch (Exception) { }
            }
        }

        // The body a body row stands for: its cut-list item's first body or, in a part with no cut list, the solid
        // body with that name (the same way the scan listed them).
        private static IBody2 FindBody(IModelDoc2 model, IPartDoc part, string item)
        {
            var items = CutListItems(model, false);
            if (items.Count > 0)
            {
                var match = items.FirstOrDefault(candidate => candidate.Feature.Name == item);
                return match == null ? null : match.Bodies.OfType<IBody2>().FirstOrDefault();
            }
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            return bodies == null ? null : bodies.OfType<IBody2>().FirstOrDefault(candidate => candidate.Name == item);
        }

        // One flat pattern, straight from the part (no drawing). A part with several flat patterns (multibody sheet
        // metal) needs the right flat-pattern feature selected first, or SolidWorks stops and asks which one; it's found
        // through its fixed face, whose body belongs to the cut-list item. A DXF with bend lines is then finished:
        // bend lines on their own layer, and bend notes if asked for. Returns anything worth telling about the file.
        private static List<string> WriteFlat(IModelDoc2 model, Row row, string item, string file, ExportSettings settings)
        {
            var messages = new List<string>();
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat pattern.");
            var items = SheetMetalItems(model);
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (items.Count == 0 && SheetBodies(bodies) == 0)
                throw new InvalidOperationException(row.Title + " [" + row.Configuration + "] has no sheet-metal bodies.");
            var flatPatterns = FlatPatternFeatures(model);
            IFeature flatPattern = flatPatterns.Count == 1 ? flatPatterns[0] : null;
            if (flatPatterns.Count > 1)
            {
                var match = String.IsNullOrEmpty(item) ? null : items.FirstOrDefault(candidate => candidate.Feature.Name == item);
                if (match == null) throw new InvalidOperationException("Cut-list item " + item + " is no longer in " + row.Title + ". Click Refresh.");
                flatPattern = FlatPatternFor(model, flatPatterns, match.Bodies);
                if (flatPattern == null)
                    throw new InvalidOperationException("Couldn't tell which of " + row.Title + "'s flat patterns is " + item +
                        ", so it wasn't exported. Check that each sheet-metal body has its own flat pattern, then click Refresh.");
            }

            // Only a part with several flat patterns needs one selected; a single-body part exports as it always has.
            IFeature selected = flatPatterns.Count > 1 ? flatPattern : null;
            int options = FlatGeometry | (settings.FlatOptions & FlatOptionMask);
            bool dxf = file.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase);
            bool finishing = (settings.BendStyling || settings.BendNotes) && (options & FlatBendLines) != 0;
            if (!finishing || !dxf)
            {
                if (finishing) messages.Add("Bend line styling and notes are added to DXF files only.");
                ExportFlat(model, part, selected, file, options);
                return messages;
            }

            List<BendLine> bends = null;
            if (settings.BendNotes)
            {
                string problem;
                bends = ReadBends(model, flatPattern ?? flatPatterns.FirstOrDefault(), out problem);
                if (problem != null) messages.Add(problem);
            }
            string stem = Path.Combine(Path.GetTempPath(), "auto-export-" + Guid.NewGuid().ToString("N"));
            string without = stem + "-without.dxf", with = stem + "-with.dxf";
            try
            {
                ExportFlat(model, part, selected, without, options & ~FlatBendLines);
                ExportFlat(model, part, selected, with, options | FlatBendLines);
                var style = new BendStyle {
                    Restyle = settings.BendStyling, Layer = settings.BendLayer, Color = settings.BendColor, Linetype = settings.BendLinetype,
                    Lineweight = settings.BendLineweight, Notes = settings.BendNotes, NoteHeight = settings.BendNoteHeight,
                    NoteFormat = settings.BendNoteFormat
                };
                messages.AddRange(DxfBendLines.Finish(without, with, file, style, bends));
            }
            finally
            {
                foreach (var temporary in new[] { without, with })
                    try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception) { }
            }
            return messages;
        }

        // Every flat pattern of a part in one DXF: each is exported (and finished) on its own, then they're laid out
        // side by side in rows, labeled with their Description (or cut-list item) and quantity when asked.
        private static List<string> WriteCombined(IModelDoc2 model, Row row, string file, ExportSettings settings)
        {
            var items = SheetMetalItems(model);
            if (items.Count < 2) return WriteFlat(model, row, items.Count == 1 ? items[0].Feature.Name : "", file, settings);
            var messages = new List<string>();
            var paths = new List<string>();
            var labels = new List<string>();
            string stem = Path.Combine(Path.GetTempPath(), "auto-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var item in items)
                {
                    string name = item.Feature.Name;
                    string path = stem + "-" + (paths.Count + 1) + ".dxf";
                    paths.Add(path);
                    foreach (var note in WriteFlat(model, row, name, path, settings)) messages.Add(name + ": " + note);
                    ICustomPropertyManager manager = null;
                    try { manager = item.Feature.CustomPropertyManager; } catch (COMException) { }
                    string description;
                    ReadAll(manager).TryGetValue("Description", out description);
                    int quantity = item.Bodies.Length * Math.Max(1, row.Quantity);
                    labels.Add(settings.LabelCombined
                        ? (String.IsNullOrWhiteSpace(description) ? name : description.Trim()) + "  QTY " + quantity : "");
                }
                messages.AddRange(DxfBendLines.Combine(paths, labels, file));
            }
            finally
            {
                foreach (var path in paths)
                    try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
            }
            return messages.Distinct().ToList();
        }

        // Every flat pattern of a part in one DWG. A DWG can't be edited here, so SolidWorks lays them out itself:
        // every flat-pattern feature is selected and exported to a single file, as its own export does.
        private static List<string> WriteCombinedDwg(IModelDoc2 model, Row row, string file, ExportSettings settings)
        {
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat patterns.");
            var flatPatterns = FlatPatternFeatures(model);
            if (flatPatterns.Count < 2)
            {
                var items = SheetMetalItems(model);
                return WriteFlat(model, row, items.Count == 1 ? items[0].Feature.Name : "", file, settings);
            }
            model.ClearSelection2(true);
            try
            {
                bool first = true;
                foreach (var flatPattern in flatPatterns)
                {
                    if (!flatPattern.Select2(!first, -1))
                        throw new InvalidOperationException("SolidWorks couldn't select " + flatPattern.Name + " to export it.");
                    first = false;
                }
                int options = FlatGeometry | (settings.FlatOptions & FlatOptionMask);
                bool ok = part.ExportToDWG2(file, SafePath(model), ExportSheetMetal, true, null, false, false, options, null);
                if (!ok || !File.Exists(file)) throw new InvalidOperationException("SolidWorks couldn't export the flat patterns to one DWG.");
            }
            finally { model.ClearSelection2(true); }
            var messages = new List<string>();
            if (settings.BendStyling || settings.BendNotes || settings.LabelCombined)
                messages.Add("Laid out by SolidWorks; bend-line styling, notes and labels are added to DXF files only.");
            return messages;
        }

        private static void ExportFlat(IModelDoc2 model, IPartDoc part, IFeature flatPattern, string file, int options)
        {
            model.ClearSelection2(true);
            try
            {
                if (flatPattern != null && !flatPattern.Select2(false, -1))
                    throw new InvalidOperationException("SolidWorks couldn't select " + flatPattern.Name + " to export it.");
                bool ok = part.ExportToDWG2(file, SafePath(model), ExportSheetMetal, true, null, false, false, options, null);
                if (!ok || !File.Exists(file))
                    throw new InvalidOperationException("SolidWorks couldn't export the flat pattern" + (flatPattern == null ? "" : " " + flatPattern.Name) + ".");
            }
            finally { model.ClearSelection2(true); }
        }

        // Every flat-pattern feature in the part, in tree order (a multibody part has one per sheet-metal body).
        private static List<IFeature> FlatPatternFeatures(IModelDoc2 model)
        {
            var found = new List<IFeature>();
            var names = new HashSet<string>();
            Action<IFeature> visit = null;
            visit = feature => {
                for (; feature != null; feature = (feature.GetNextSubFeature() as IFeature))
                {
                    if (feature.GetTypeName2() == "FlatPattern" && names.Add(feature.Name)) found.Add(feature);
                    visit(feature.GetFirstSubFeature() as IFeature);
                }
            };
            for (var feature = model.FirstFeature() as IFeature; feature != null; feature = feature.GetNextFeature() as IFeature)
            {
                if (feature.GetTypeName2() == "FlatPattern" && names.Add(feature.Name)) found.Add(feature);
                visit(feature.GetFirstSubFeature() as IFeature);
            }
            return found;
        }

        // The flat-pattern feature that flattens one of `bodies`: its fixed face (or edge) is on that body.
        private static IFeature FlatPatternFor(IModelDoc2 model, List<IFeature> flatPatterns, object[] bodies)
        {
            var wanted = new HashSet<string>(bodies.OfType<IBody2>().Select(body => body.Name ?? ""));
            foreach (var feature in flatPatterns)
            {
                var body = FixedBody(model, feature);
                if (body != null && wanted.Contains(body.Name ?? "")) return feature;
            }
            return null;
        }

        private static IBody2 FixedBody(IModelDoc2 model, IFeature feature)
        {
            object definition = null;
            try { definition = feature.GetDefinition(); } catch (COMException) { }
            if (definition == null) return null;
            var body = BodyOf(LateGet(definition, "FixedFace2") ?? LateGet(definition, "FixedFace"));
            if (body != null) return body;
            // Some versions only hand out the fixed face while the feature's selections are open.
            if (!(LateCall(definition, "AccessSelections", model, null) is bool)) return null;
            try { return BodyOf(LateGet(definition, "FixedFace2") ?? LateGet(definition, "FixedFace")); }
            finally { LateCall(definition, "ReleaseSelectionAccess"); }
        }

        private static IBody2 BodyOf(object entity)
        {
            try
            {
                var face = entity as IFace2;
                if (face != null) return face.GetBody() as IBody2;
                var edge = entity as IEdge;
                if (edge != null) return edge.GetBody() as IBody2;
                var vertex = entity as IVertex;
                var edges = vertex == null ? null : vertex.GetEdges() as object[];
                var first = edges == null ? null : edges.OfType<IEdge>().FirstOrDefault();
                return first == null ? null : first.GetBody() as IBody2;
            }
            catch (COMException) { return null; }
        }

        // A property read late bound, so a SolidWorks version without it gives null instead of failing to load.
        private static object LateGet(object target, string property)
        {
            if (target == null) return null;
            try { return target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, null); }
            catch (Exception) { return null; }
        }

        private static object LateCall(object target, string method, params object[] arguments)
        {
            if (target == null) return null;
            try { return target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, arguments); }
            catch (Exception) { return null; }
        }

        private static double LateDouble(object target, string property)
        {
            var value = LateGet(target, property);
            return value is double ? (double)value : Double.NaN;
        }

        // Each bend of a flat pattern: its bend lines (in the flat pattern's sketch), direction, angle and radius.
        // The flat pattern is unsuppressed (the part flattened) while it's read, then put back. `problem` says why
        // nothing could be read.
        private static List<BendLine> ReadBends(IModelDoc2 model, IFeature flatPattern, out string problem)
        {
            problem = null;
            var bends = new List<BendLine>();
            if (flatPattern == null) { problem = "No bend notes: the part has no flat pattern."; return bends; }
            bool suppressed = false;
            try { suppressed = flatPattern.IsSuppressed(); } catch (COMException) { }
            try
            {
                if (suppressed)
                    flatPattern.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                        (int)swInConfigurationOpts_e.swThisConfiguration, null);
                for (var sub = flatPattern.GetFirstSubFeature() as IFeature; sub != null; sub = sub.GetNextSubFeature() as IFeature)
                {
                    if (sub.GetTypeName2() != "UiBend") continue;
                    object data = null;
                    try { data = sub.GetDefinition(); } catch (COMException) { }
                    if (data == null) continue;
                    bool opened = LateCall(data, "AccessSelections", model, null) is bool;
                    try
                    {
                        double angle = LateDouble(data, "BendAngle");
                        // SolidWorks reports angles in radians.
                        if (!Double.IsNaN(angle) && Math.Abs(angle) <= 2 * Math.PI + 1e-9) angle = angle * 180 / Math.PI;
                        double radius = LateDouble(data, "BendRadius");
                        var segments = LateGet(data, "FlatPatternSketchSegments") as object[];
                        if (segments == null) continue;
                        foreach (var line in segments.OfType<ISketchLine>())
                        {
                            var bend = BendFrom(line, sub.Name);
                            if (bend == null) continue;
                            bend.Angle = Math.Abs(angle);
                            bend.Radius = radius;
                            bends.Add(bend);
                        }
                    }
                    finally { if (opened) LateCall(data, "ReleaseSelectionAccess"); }
                }
                // Without bend features to read, the bend-lines sketch still gives each line and its direction.
                if (bends.Count == 0)
                {
                    for (var sub = flatPattern.GetFirstSubFeature() as IFeature; sub != null; sub = sub.GetNextSubFeature() as IFeature)
                    {
                        if (sub.GetTypeName2() != "ProfileFeature" || !(sub.Name ?? "").StartsWith("Bend-Lines", StringComparison.OrdinalIgnoreCase)) continue;
                        var sketch = sub.GetSpecificFeature2() as ISketch;
                        var segments = sketch == null ? null : sketch.GetSketchSegments() as object[];
                        if (segments == null) continue;
                        int number = 0;
                        foreach (var line in segments.OfType<ISketchLine>())
                        {
                            var bend = BendFrom(line, sub.Name + "#" + (++number));
                            if (bend != null) bends.Add(bend);
                        }
                    }
                }
                if (bends.Count == 0) problem = "No bend notes: SolidWorks didn't report this flat pattern's bend lines.";
            }
            catch (Exception error)
            {
                problem = "No bend notes: " + error.Message;
                bends.Clear();
            }
            finally
            {
                if (suppressed)
                    try
                    {
                        flatPattern.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                            (int)swInConfigurationOpts_e.swThisConfiguration, null);
                    }
                    catch (Exception) { }
            }
            return bends;
        }

        private static BendLine BendFrom(ISketchLine line, string bend)
        {
            var start = line.GetStartPoint2() as ISketchPoint;
            var end = line.GetEndPoint2() as ISketchPoint;
            if (start == null || end == null) return null;
            int direction = 0;
            try { direction = line.GetBendLineDirection(); } catch (COMException) { }
            return new BendLine { X1 = start.X, Y1 = start.Y, X2 = end.X, Y2 = end.Y, Direction = direction, Bend = bend ?? "" };
        }

        // ---------------------------------------------------------------------------------------------------------
        // Configurations
        // ---------------------------------------------------------------------------------------------------------

        private static string ActiveConfiguration(IModelDoc2 model)
        {
            if (model == null) return "";
            try
            {
                var configuration = model.GetActiveConfiguration() as IConfiguration;
                return configuration == null ? "" : configuration.Name ?? "";
            }
            catch (COMException) { return ""; }
        }

        private static List<string> ConfigurationNames(IModelDoc2 model)
        {
            var names = new List<string>();
            if (model == null) return names;
            try
            {
                var raw = model.GetConfigurationNames() as Array;
                if (raw != null) foreach (var name in raw) if (name != null) names.Add(name.ToString());
            }
            catch (COMException) { }
            return names;
        }

        private static bool Activate(IModelDoc2 model, string configuration)
        {
            if (String.IsNullOrEmpty(configuration) || configuration == ActiveConfiguration(model)) return true;
            try { return model.ShowConfiguration2(configuration) && ActiveConfiguration(model) == configuration; }
            catch (COMException) { return false; }
        }

        // Switches `model` back to the configuration it was on. If SolidWorks refuses (twice), the reply says so.
        private static void SwitchBack(Session current, IModelDoc2 model, string configuration)
        {
            if (String.IsNullOrEmpty(configuration) || Activate(model, configuration) || Activate(model, configuration)) return;
            string title;
            try { title = model.GetTitle(); } catch (COMException) { title = "A document"; }
            current.Warnings.Add(title + " was left on configuration " + ActiveConfiguration(model) + " because SolidWorks wouldn't switch it back to " +
                configuration + ". Switch it back in SolidWorks.");
        }

        private void Show(string message, swMessageBoxIcon_e icon)
        {
            if (app != null) app.SendMsgToUser2(message, (int)icon, (int)swMessageBoxBtn_e.swMbOk);
        }

        // ---------------------------------------------------------------------------------------------------------
        // Settings and presets (saved per Windows user)
        // ---------------------------------------------------------------------------------------------------------

        internal sealed class ExportSettings
        {
            private const string Key = @"Software\AutoExport\Settings";
            // Auto Cut List's settings, whose theme, font and preview look a first run starts from, so the windows match.
            private const string CutListKey = @"Software\SheetMetalCutList\Settings\sheet";
            private static readonly string[] Themes = { "white", "offwhite", "gray", "black" };

            // The formats each kind of row starts with, by key, comma-separated ("step,stl"). Each row's own choice is
            // made in the window. Flat-pattern formats ("dxf", "dwg") apply to sheet-metal parts and bodies only.
            public string AssemblyFormats { get; set; }
            public string PartFormats { get; set; }
            public string SheetFormats { get; set; }
            public string BodyFormats { get; set; }
            public string NameTemplate { get; set; }
            public string FlatNameTemplate { get; set; }
            public string BodyNameTemplate { get; set; }
            public string DrawingNameTemplate { get; set; }
            // The formats drawings start with (pdf, dxf, dwg, edrw).
            public string DrawingFormats { get; set; }
            // Also look through the other drawings in each model's folder (slower), not just the one with its name.
            public bool FindOtherDrawings { get; set; }
            // "document" (next to the scanned document) or "custom" (OutputFolder).
            public string OutputLocation { get; set; }
            public string OutputFolder { get; set; }
            public string Subfolder { get; set; }
            public bool FolderPerFormat { get; set; }
            // Flat patterns in folders by "none", "thickness" or "material" (material and thickness).
            public string FlatGrouping { get; set; }
            // Existing files: "replace", "skip" or "number".
            public string Conflict { get; set; }
            public int StepAP { get; set; }
            public string DxfVersion { get; set; }
            public int FlatOptions { get; set; }
            public bool UncheckToolbox { get; set; }
            public bool UncheckExcluded { get; set; }
            public bool IncludeSubassemblies { get; set; }
            public bool AllConfigurations { get; set; }
            public bool OpenFolder { get; set; }
            // Flat-pattern DXF files: bend lines on their own layer, and bend notes (see DxfBendLines).
            public bool BendStyling { get; set; }
            // Label each flat pattern (Description or cut-list item, and quantity) in a part's combined DXF.
            public bool LabelCombined { get; set; }
            public string BendLayer { get; set; }
            public int BendColor { get; set; }
            public string BendLinetype { get; set; }
            // Hundredths of a millimeter, as DXF has them; -3 leaves SolidWorks' default.
            public int BendLineweight { get; set; }
            public bool BendNotes { get; set; }
            // Millimeters.
            public double BendNoteHeight { get; set; }
            public string BendNoteFormat { get; set; }
            public string Theme { get; set; }
            public string Font { get; set; }
            // The body viewer, as in Auto Cut List: "wireframe", "shaded" or "edges", and its lighting options.
            public string DisplayStyle { get; set; }
            public bool Shadows { get; set; }
            public bool Gloss { get; set; }
            public bool Cartoon { get; set; }
            public bool Perspective { get; set; }
            public bool PartColors { get; set; }

            public static ExportSettings Defaults()
            {
                return new ExportSettings {
                    AssemblyFormats = "step", PartFormats = "step", SheetFormats = "step,dxf", BodyFormats = "dxf",
                    NameTemplate = "{name}", FlatNameTemplate = "{name}_{item}",
                    BodyNameTemplate = "{name}_{item}", DrawingNameTemplate = "{name}", DrawingFormats = "pdf", FindOtherDrawings = false,
                    OutputLocation = "document", OutputFolder = "", Subfolder = "Exports", FolderPerFormat = true,
                    FlatGrouping = "none", Conflict = "replace", StepAP = 214, DxfVersion = "R2000",
                    FlatOptions = FlatGeometry | FlatBendLines, UncheckToolbox = true, UncheckExcluded = true,
                    IncludeSubassemblies = true, AllConfigurations = false, OpenFolder = false, Theme = "white", Font = "Segoe UI",
                    DisplayStyle = "edges", Shadows = false, Gloss = false, Cartoon = false, Perspective = false, PartColors = true,
                    LabelCombined = true, BendStyling = true, BendLayer = "BEND", BendColor = 1, BendLinetype = "CONTINUOUS", BendLineweight = 25,
                    BendNotes = false, BendNoteHeight = 3, BendNoteFormat = "{direction} {angle}° R{radius}"
                };
            }

            // Every value checked, anything missing or unknown replaced by its default.
            public ExportSettings Clean()
            {
                var defaults = Defaults();
                return new ExportSettings {
                    AssemblyFormats = FormatList(AssemblyFormats, defaults.AssemblyFormats, false),
                    PartFormats = FormatList(PartFormats, defaults.PartFormats, false),
                    SheetFormats = FormatList(SheetFormats, defaults.SheetFormats, true),
                    BodyFormats = FormatList(BodyFormats, defaults.BodyFormats, true),
                    NameTemplate = Text(NameTemplate, defaults.NameTemplate),
                    FlatNameTemplate = Text(FlatNameTemplate, defaults.FlatNameTemplate),
                    BodyNameTemplate = Text(BodyNameTemplate, defaults.BodyNameTemplate),
                    DrawingNameTemplate = Text(DrawingNameTemplate, defaults.DrawingNameTemplate),
                    DrawingFormats = DrawingFormats == null ? defaults.DrawingFormats
                        : String.Join(",", AddIn.DrawingFormats.Select(format => format.Key).Where(key => DrawingFormats.Split(',').Select(part => part.Trim()).Contains(key))),
                    FindOtherDrawings = FindOtherDrawings,
                    OutputLocation = OneOf(OutputLocation, defaults.OutputLocation, "document", "custom"),
                    OutputFolder = (OutputFolder ?? "").Trim(),
                    Subfolder = Subfolder == null ? defaults.Subfolder : Subfolder.Trim(),
                    FolderPerFormat = FolderPerFormat,
                    FlatGrouping = OneOf(FlatGrouping, defaults.FlatGrouping, "none", "thickness", "material"),
                    Conflict = OneOf(Conflict, defaults.Conflict, "replace", "skip", "number"),
                    StepAP = StepAP == 203 || StepAP == 214 || StepAP == 242 ? StepAP : defaults.StepAP,
                    DxfVersion = DxfVersions.Any(version => version.Key == DxfVersion) ? DxfVersion : defaults.DxfVersion,
                    FlatOptions = (FlatOptions & FlatOptionMask) | FlatGeometry,
                    UncheckToolbox = UncheckToolbox, UncheckExcluded = UncheckExcluded,
                    IncludeSubassemblies = IncludeSubassemblies, AllConfigurations = AllConfigurations, OpenFolder = OpenFolder,
                    Theme = Themes.Contains(Theme) ? Theme : defaults.Theme,
                    Font = SafeFont(Font),
                    DisplayStyle = OneOf(DisplayStyle, defaults.DisplayStyle, "wireframe", "shaded", "edges"),
                    Shadows = Shadows, Gloss = Gloss, Cartoon = Cartoon, Perspective = Perspective, PartColors = PartColors,
                    BendStyling = BendStyling, LabelCombined = LabelCombined,
                    BendLayer = Text(BendLayer, defaults.BendLayer),
                    BendColor = BendColor >= 1 && BendColor <= 256 ? BendColor : defaults.BendColor,
                    BendLinetype = OneOf(BendLinetype, defaults.BendLinetype, "CONTINUOUS", "DASHED", "CENTER", "PHANTOM", "HIDDEN"),
                    BendLineweight = Lineweights.Contains(BendLineweight) ? BendLineweight : defaults.BendLineweight,
                    BendNotes = BendNotes,
                    BendNoteHeight = BendNoteHeight >= 0.5 && BendNoteHeight <= 50 ? BendNoteHeight : defaults.BendNoteHeight,
                    BendNoteFormat = Text(BendNoteFormat, defaults.BendNoteFormat)
                };
            }

            // Known format keys only, each once, in the order the window lists them. Missing (null) means the default;
            // empty means none.
            private static string FormatList(string value, string fallback, bool flats)
            {
                if (value == null) return fallback;
                var known = AddIn.Formats.Select(format => format.Key).ToList();
                if (flats) known.AddRange(new[] { "dxf", "dwg", "dxfall", "dwgall" });
                var wanted = value.Split(',').Select(key => key.Trim()).ToList();
                return String.Join(",", known.Where(key => wanted.Contains(key)));
            }

            // The line weights DXF allows, in hundredths of a millimeter; -3 is the default weight.
            internal static readonly int[] Lineweights = { -3, 0, 5, 9, 13, 15, 18, 20, 25, 30, 35, 40, 50, 53, 60, 70, 80, 90, 100, 106, 120, 140, 158, 200, 211 };

            private static string OneOf(string value, string fallback, params string[] allowed)
            {
                return allowed.Contains(value) ? value : fallback;
            }

            private static string Text(string value, string fallback)
            {
                return String.IsNullOrWhiteSpace(value) ? fallback : value.Length > 200 ? value.Substring(0, 200) : value;
            }

            private static string SafeFont(string font)
            {
                return !String.IsNullOrWhiteSpace(font) && font.Length <= 64 && Regex.IsMatch(font, @"^[A-Za-z0-9 \-]+$")
                    ? font.Trim() : "Segoe UI";
            }

            public static ExportSettings Load()
            {
                using (var key = Registry.CurrentUser.OpenSubKey(Key))
                {
                    var json = key == null ? null : key.GetValue("Settings") as string;
                    if (!String.IsNullOrEmpty(json))
                    {
                        try
                        {
                            var saved = Serializer().Deserialize<ExportSettings>(json);
                            if (saved != null) return saved.Clean();
                        }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                    }
                }
                var settings = Defaults();
                using (var key = Registry.CurrentUser.OpenSubKey(CutListKey))
                {
                    if (key != null)
                    {
                        var theme = key.GetValue("Theme") as string;
                        if (Themes.Contains(theme)) settings.Theme = theme;
                        settings.Font = SafeFont(key.GetValue("Font") as string);
                        var style = key.GetValue("DisplayStyle") as string;
                        if (style == "wireframe" || style == "shaded" || style == "edges") settings.DisplayStyle = style;
                        settings.Shadows = Flag(key, "Shadows", false);
                        settings.Gloss = Flag(key, "Gloss", false);
                        settings.Cartoon = Flag(key, "Cartoon", false);
                        settings.Perspective = Flag(key, "Perspective", false);
                        settings.PartColors = Flag(key, "PartColors", true);
                    }
                }
                return settings;
            }

            private static bool Flag(RegistryKey key, string name, bool fallback)
            {
                var value = key.GetValue(name);
                return value is int ? (int)value != 0 : fallback;
            }

            public void Save()
            {
                using (var key = Registry.CurrentUser.CreateSubKey(Key))
                    key.SetValue("Settings", Serializer().Serialize(Clean()));
            }
        }

        private static object ExportPreset(Request message, Session current)
        {
            string name = String.IsNullOrWhiteSpace(message.PresetName) ? "Export preset" : message.PresetName.Trim();
            var safe = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            using (var dialog = new System.Windows.Forms.SaveFileDialog {
                Filter = "Export preset (*.json)|*.json", DefaultExt = "json", AddExtension = true,
                OverwritePrompt = true, FileName = safe + ".json"
            })
            {
                if (ShowOwned(dialog, current) != System.Windows.Forms.DialogResult.OK)
                    return new { type = "done", message = "Export canceled." };
                File.WriteAllText(dialog.FileName, message.PresetJson ?? "", new UTF8Encoding(false));
                return new { type = "done", message = "Saved preset " + name + " to " + dialog.FileName + "." };
            }
        }

        private static object ImportPreset(Session current)
        {
            using (var dialog = new System.Windows.Forms.OpenFileDialog {
                Filter = "Export preset (*.json)|*.json|All files (*.*)|*.*", CheckFileExists = true
            })
            {
                if (ShowOwned(dialog, current) != System.Windows.Forms.DialogResult.OK)
                    return new { type = "done", message = "Import canceled." };
                if (new FileInfo(dialog.FileName).Length > 1000000)
                    throw new InvalidOperationException("That file is too large to be an export preset.");
                return new { type = "presetFile", text = File.ReadAllText(dialog.FileName), file = Path.GetFileName(dialog.FileName) };
            }
        }

        // Named presets, one registry value per preset (its JSON), next to the other settings.
        private static class PresetStore
        {
            private const string PresetKey = @"Software\AutoExport\Presets";
            private const string SettingsKey = @"Software\AutoExport\Settings";

            public static List<object> Load()
            {
                var presets = new List<object>();
                var serializer = Serializer();
                using (var key = Registry.CurrentUser.OpenSubKey(PresetKey))
                {
                    if (key == null) return presets;
                    foreach (var name in key.GetValueNames().OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase))
                    {
                        var text = key.GetValue(name) as string;
                        if (String.IsNullOrEmpty(text)) continue;
                        try { presets.Add(serializer.DeserializeObject(text)); }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                    }
                }
                return presets;
            }

            public static string Active()
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsKey))
                    return key == null ? "" : key.GetValue("ActivePreset") as string ?? "";
            }

            public static void Save(string json, string active)
            {
                var serializer = Serializer();
                var items = serializer.DeserializeObject(String.IsNullOrEmpty(json) ? "[]" : json) as object[];
                if (items == null) throw new InvalidOperationException("The preset list could not be read.");
                var keep = new Dictionary<string, string>();
                foreach (var item in items)
                {
                    var preset = item as Dictionary<string, object>;
                    object name;
                    if (preset == null || !preset.TryGetValue("name", out name) || !(name is string) || ((string)name).Trim().Length == 0) continue;
                    keep[((string)name).Trim()] = serializer.Serialize(preset);
                }
                using (var key = Registry.CurrentUser.CreateSubKey(PresetKey))
                {
                    foreach (var pair in keep) key.SetValue(pair.Key, pair.Value);
                    foreach (var name in key.GetValueNames())
                        if (!keep.ContainsKey(name)) key.DeleteValue(name, false);
                }
                using (var key = Registry.CurrentUser.CreateSubKey(SettingsKey))
                    key.SetValue("ActivePreset", active ?? "");
            }
        }
    }
}
