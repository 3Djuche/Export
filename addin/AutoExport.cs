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
    public sealed partial class AddIn : ISwAddin
    {
        // Shown in the window. Keep in step with AssemblyVersion above and window/tauri.conf.json.
        public const string Version = "0.1.0";
        private const int GroupId = 681207;
        private const string WindowExe = "auto-export-window.exe";
        private ISldWorks app;
        // The same, for the static export helpers (set and cleared with it).
        private static ISldWorks SolidWorksApp;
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
            SolidWorksApp = app;
            try
            {
                if (!app.SetAddinCallbackInfo2(0, this, cookie))
                    throw new InvalidOperationException("SolidWorks could not register the add-in callbacks.");
                dispatcher = new System.Windows.Forms.Control();
                if (dispatcher.Handle == IntPtr.Zero)
                    throw new InvalidOperationException("Could not create the add-in's message window.");
                commands = app.GetCommandManager(cookie);
                try { MathUtility = LateCall(app, "GetMathUtility"); } catch (Exception) { MathUtility = null; }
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
                RestoreLightweight(session);
                try { if (!session.Process.HasExited) session.Process.Kill(); } catch (Exception) { }
                session = null;
            }
            StopDocumentWatcher();
            if (dispatcher != null) { dispatcher.Dispose(); dispatcher = null; }
            if (commands != null) commands.RemoveCommandGroup(GroupId);
            commands = null;
            app = null;
            SolidWorksApp = null;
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
            // Lightweight components the scan resolved to read them, with the state each was in. They stay resolved
            // while the window may still preview or export them, and go back when it's done (see RestoreLightweight).
            public readonly List<KeyValuePair<IComponent2, int>> Resolved = new List<KeyValuePair<IComponent2, int>>();
            // Documents a batch opened (by DocumentKey), which it closes again (Batch.cs).
            public readonly HashSet<string> BatchOpened = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly StringBuilder Errors = new StringBuilder();
            // Writes to the window come from SolidWorks' main thread and, during a background export, from the thread
            // reading the background program (Background.cs); one at a time.
            public readonly object InputLock = new object();
            // The background export program while it runs (Background.cs).
            public Process Worker;
            // A background export runs its files in parts, each in its own Export call: progress counts on from
            // ProgressOffset out of ProgressTotal, and the last call's results are kept in LastResults.
            public int ProgressOffset;
            public int ProgressTotal;
            public Dictionary<string, object>[] LastResults;
            // In the background SolidWorks: should the scanned document close partway (SolidWorks emptied), the
            // export stops there, leaving the rest for the fresh SolidWorks it then starts.
            public bool StopIfDocumentCloses;
            // Set (in the background SolidWorks) when SolidWorks failed inside a call: the export stops there, and the
            // files not yet written are exported in a fresh SolidWorks.
            public bool SolidWorksFaulted;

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
                // "drw": a 1:1 flat-pattern drawing (FlatDrawings.cs), "drwall" every flat pattern of a part on one sheet.
                flatFormats = new[] {
                    new { key = "dxf", name = "DXF", extension = ".dxf", combined = false, @base = "dxf", folder = "DXF" },
                    new { key = "dwg", name = "DWG", extension = ".dwg", combined = false, @base = "dwg", folder = "DWG" },
                    new { key = "drw", name = "Drawing", extension = ".slddrw", combined = false, @base = "drw", folder = "Flat pattern drawings" },
                    new { key = "dxfall", name = "DXF, all in one", extension = ".dxf", combined = true, @base = "dxf", folder = "DXF" },
                    new { key = "dwgall", name = "DWG, all in one", extension = ".dwg", combined = true, @base = "dwg", folder = "DWG" },
                    new { key = "drwall", name = "Drawing, all in one", extension = ".slddrw", combined = true, @base = "drw", folder = "Flat pattern drawings" }
                },
                dxfVersions = DxfVersions.Select(version => new { key = version.Key, name = version.Value }),
                // The export options this SolidWorks offers (FormatOptions.cs).
                formatOptions = SafeFormatOptions(),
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
                        if (IsCancelRequest(line))
                        {
                            current.Cancel = true;
                            StopWorker(current);
                            continue;
                        }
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

        private object SafeFormatOptions()
        {
            try { return FormatOptionsJson(); } catch (Exception) { return new object[0]; }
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
            RestoreLightweight(current);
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
                lock (current.InputLock) current.Input.WriteLine(json);
            }
            catch (Exception) { }
        }

        // Tells the window something it didn't ask about (documents opened or closed, export progress).
        private static void Push(Session current, object message)
        {
            try { string json = Serializer().Serialize(message); lock (current.InputLock) current.Input.WriteLine(json); }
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
                    // Its components went with it; there's nothing to put back.
                    current.Resolved.Clear();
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
            // What a folder is being chosen for (browse): "library", "batch", or the export folder.
            public string Purpose { get; set; }
            public string PresetsJson { get; set; }
            public string ActivePreset { get; set; }
            public string PresetName { get; set; }
            public string PresetJson { get; set; }
            // Export: how many of the scanned assembly are being built (quantities are multiplied by it), and for the
            // report, the window's details of each output (see ReportColumns).
            public int BuildQuantity { get; set; }
            // Batch: a file to open, and whether a folder's subfolders are listed too.
            public string Path { get; set; }
            public bool Subfolders { get; set; }
            public string[][] Report { get; set; }
            // Overnight (Overnight.cs): a waiting job's id, and the start time ("22:00").
            public string Id { get; set; }
            public string Time { get; set; }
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
                        Reply(current, BrowseFolder(current, message.Folder, message.Purpose));
                        return;
                    case "openFolder":
                        Reply(current, OpenFolder(message.Folder));
                        return;
                    case "listFolder":
                        Reply(current, ListFolder(message.Folder, message.Subfolders));
                        return;
                    case "openFile":
                        Reply(current, OpenBatchFile(current, message.Path, settings));
                        return;
                    case "closeFile":
                        Reply(current, CloseBatchFile(current, message.DocumentKey));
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
                        Reply(current, Export(current, message.Outputs, settings, Math.Max(1, Math.Min(100000, message.BuildQuantity)), message.Report));
                        return;
                    case "exportBackground":
                        // Answered by the background program when it's done (Background.cs); SolidWorks is free meanwhile.
                        ExportInBackground(current, message, settings);
                        return;
                    case "queueExport":
                        Reply(current, QueueExport(current, message, settings));
                        return;
                    case "queueList":
                        Reply(current, OvernightList(null));
                        return;
                    case "queueRemove":
                        Reply(current, RemoveQueued(message.Id));
                        return;
                    case "queueSchedule":
                        Reply(current, SetOvernightTime(message.Time));
                        return;
                    case "queueRunNow":
                        Reply(current, RunOvernightNow());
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
            return action == "save" || action == "export" || action == "exportBackground" || action == "queueExport" || action == "presets";
        }

        // Asks for the export folder with Windows' own folder picker (the Explorer-style one, with the address bar,
        // Quick access and search), owned by the Auto Export window. Falls back to the older folder tree if Windows
        // won't show it. An empty path means the user canceled.
        private object BrowseFolder(Session current, string start, string purpose)
        {
            var window = current.Window();
            string title = purpose == "library" ? "Choose a folder of purchased, vendor or library parts"
                : purpose == "batch" ? "Choose a folder of parts and assemblies to export" : "Choose the folder to export to";
            string button = purpose == "library" || purpose == "batch" ? "Add folder" : "Export here";
            string chosen;
            if (PickFolder(window, start, title, button, out chosen)) return new { type = "folder", path = chosen ?? "" };
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog {
                Description = title, ShowNewFolderButton = purpose != "library" && purpose != "batch"
            })
            {
                if (!String.IsNullOrEmpty(start) && Directory.Exists(start)) dialog.SelectedPath = start;
                var result = window == IntPtr.Zero ? dialog.ShowDialog() : dialog.ShowDialog(new OwnerWindow(window));
                return new { type = "folder", path = result == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : "" };
            }
        }

        // The Windows Vista-and-later file dialog in folder mode (IFileOpenDialog with FOS_PICKFOLDERS). True when it
        // was shown, with `chosen` null if the user canceled; false if it couldn't be shown at all.
        private static bool PickFolder(IntPtr owner, string start, string title, string button, out string chosen)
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
                dialog.SetTitle(title);
                dialog.SetOkButtonLabel(button);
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
            // A Toolbox part, or one in a library folder (Settings): bought, not made, so it has no flat patterns.
            public bool Purchased;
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
            // Not sheet metal, but a plate given a flat pattern (Plates.cs).
            public bool Plate;
            public string Material = "";
            public Dictionary<string, string> Properties = new Dictionary<string, string>();
        }

        private sealed class Flat
        {
            public string Item = "";
            public int Bodies;
            // A plate's face rather than a sheet-metal flat pattern (Plates.cs).
            public bool Plate;
            public Dictionary<string, string> Properties = new Dictionary<string, string>();
        }

        private object EmptyScan(Session current, string message, bool ok)
        {
            RestoreLightweight(current);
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
            RestoreLightweight(current);
            CutListsBuilt.Clear();
            PlatesWanted = settings.PlateFlats;
            FixedBodyNames.Clear();
            LibraryFolders = settings.LibraryFolders ?? new List<string>();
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
            if (resolved > 0) summary += " " + Plural(resolved, "lightweight component was", "lightweight components were") +
                " resolved to read them; they go back to lightweight when this window closes or scans something else.";
            if (CutListsBuilt.Count > 0)
                summary += " The cut list of " + String.Join(", ", CutListsBuilt) + " had never been updated, so it was updated to read it; " +
                    "SolidWorks will offer to save " + (CutListsBuilt.Count == 1 ? "that part" : "those parts") + " when it's closed.";

            string path = SafePath(document);
            return new {
                type = "scan", ok = true, message = summary, document = DocumentKey(document), documentTitle = current.DocumentTitle,
                documentFolder = path.Length > 0 ? System.IO.Path.GetDirectoryName(path) : "",
                documentKind = document is IAssemblyDoc ? "assembly" : "part",
                documents = OpenDocuments(), rows = rows.Select(RowJson).ToList(),
                drawings = drawings.Select(drawing => new { key = drawing.Key, path = drawing.Path, title = drawing.Title, name = drawing.Name,
                    models = drawing.Models, problem = drawing.Problem }).ToList()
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
            // Set when the drawing couldn't be checked (it's listed because it has the model's name).
            public string Problem = "";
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
            Action<string, Row, string> add = (drawing, row, problem) => {
                DrawingRow entry;
                if (!found.TryGetValue(drawing, out entry))
                {
                    entry = new DrawingRow { Key = drawing.ToLowerInvariant() + "|drawing", Path = drawing, Title = Path.GetFileName(drawing),
                        Name = Path.GetFileNameWithoutExtension(drawing) };
                    found[drawing] = entry;
                }
                if (!entry.Models.Contains(row.Key)) entry.Models.Add(row.Key);
                if (problem != null) entry.Problem = problem;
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
                    if (list.Count == 0)
                        add(Path.GetFullPath(named), row, "SolidWorks couldn't say which model this drawing shows; it's listed because it has " +
                            Path.GetFileName(row.Path) + "'s name. Check it before exporting.");
                    else if (list.Any(reference => Shows(reference, row.Path, named))) add(Path.GetFullPath(named), row, null);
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
                    if (referencesOf(drawing).Any(reference => Shows(reference, row.Path, drawing))) add(Path.GetFullPath(drawing), row, null);
            }
            // In the order of the rows they're listed under, then by name.
            var order = rows.Select((row, index) => new { row.Key, index }).GroupBy(entry => entry.Key).ToDictionary(group => group.Key, group => group.First().index);
            return found.Values.OrderBy(drawing => order[drawing.Models[0]]).ThenBy(drawing => drawing.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // Whether a drawing that references `reference` shows the model at `model`, the way SolidWorks would resolve it:
        // the same file; or a file of the same name when the model sits in the drawing's own folder (SolidWorks looks
        // there before the path the drawing recorded, so a copied project folder's drawing shows the copied part) or
        // the recorded path no longer exists. A same-named file in some other folder is a different model.
        internal static bool Shows(string reference, string model, string drawing)
        {
            try
            {
                string referenceFull = Path.GetFullPath(reference), modelFull = Path.GetFullPath(model);
                if (String.Equals(referenceFull, modelFull, StringComparison.OrdinalIgnoreCase)) return true;
                if (!String.Equals(Path.GetFileName(referenceFull), Path.GetFileName(modelFull), StringComparison.OrdinalIgnoreCase)) return false;
                bool besideDrawing = String.Equals(Path.GetDirectoryName(modelFull), Path.GetDirectoryName(Path.GetFullPath(drawing)),
                    StringComparison.OrdinalIgnoreCase);
                return besideDrawing || !File.Exists(referenceFull);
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
                prepared.Opened = true;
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
                purchased = row.Purchased,
                properties = row.Properties, problem = row.Problem,
                flats = row.Flats.Select(flat => new { item = flat.Item, bodies = flat.Bodies, plate = flat.Plate, properties = flat.Properties }).ToList(),
                bodies = row.BodyItems.Select(body => new {
                    item = body.Item, bodies = body.Bodies, sheet = body.Sheet, plate = body.Plate, material = body.Material, properties = body.Properties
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
                        current.Resolved.Add(new KeyValuePair<IComponent2, int>(component, state));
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
                row.Purchased = row.Toolbox || InLibrary(path);
                if (!isAssembly)
                {
                    try
                    {
                        object bodyInfo;
                        var solids = component.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo) as object[];
                        row.Bodies = solids == null ? 0 : solids.Length;
                        // A purchased part (Toolbox, or in a library folder) has no flat patterns, sheet metal or not.
                        row.SheetBodies = row.Purchased ? 0 : SheetBodies(solids);
                        // A one-body part needs no configuration switch to be read as a plate (its body's shape is
                        // the same in the assembly); a multibody part's plates are read with its bodies below.
                        if (PlatesWanted && !row.Purchased && row.SheetBodies == 0 && row.Bodies == 1) row.Flats = PlateFlats(model, solids);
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

        // Puts the components the last scan resolved back to lightweight, as they were. A component whose assembly
        // has been closed since is skipped.
        private static void RestoreLightweight(Session current)
        {
            foreach (var pair in current.Resolved)
            {
                try
                {
                    if (pair.Key.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentFullyResolved)
                        pair.Key.SetSuppression2(pair.Value);
                }
                catch (Exception) { }
            }
            current.Resolved.Clear();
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
                if (PlatesWanted && !row.Purchased) row.Flats.AddRange(PlateFlats(model, part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[]));
                if (row.Bodies > 1) row.BodyItems = ReadBodies(model, part, row.Configuration);
                MarkPlates(row);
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
            bool toolbox = false;
            try { toolbox = model.Extension.ToolboxPartType != 0; } catch (COMException) { }
            row.Purchased = toolbox || InLibrary(row.Path);
            row.SheetBodies = row.Purchased ? 0 : SheetBodies(bodies);
            if (row.SheetBodies > 0)
            {
                row.Flats = ReadFlats(model, row.SheetBodies);
                row.Problem = UnmatchedFlats(model, row.Flats);
            }
            if (PlatesWanted && !row.Purchased) row.Flats.AddRange(PlateFlats(model, bodies));
            if (row.Bodies > 1) row.BodyItems = ReadBodies(model, part, row.Configuration);
            MarkPlates(row);
        }

        // Folders of purchased, vendor or library parts (Settings), for this scan.
        private static List<string> LibraryFolders = new List<string>();

        // Whether a part's file is in one of the library folders, or a folder under one.
        internal static bool InLibrary(string path)
        {
            return InFolders(path, LibraryFolders);
        }

        internal static bool InFolders(string path, IEnumerable<string> folders)
        {
            if (String.IsNullOrEmpty(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); } catch (Exception) { return false; }
            foreach (var folder in folders)
            {
                if (String.IsNullOrWhiteSpace(folder)) continue;
                string root, trimmed = folder.Trim();
                // A drive alone ("D:") is its root, not its current folder.
                if (trimmed.EndsWith(":")) trimmed += Path.DirectorySeparatorChar;
                try { root = Path.GetFullPath(trimmed).TrimEnd('\\', '/') + Path.DirectorySeparatorChar; } catch (Exception) { continue; }
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // A body listed under a part is a plate when one of the part's flat patterns is that plate.
        private static void MarkPlates(Row row)
        {
            foreach (var body in row.BodyItems)
            {
                if (row.Purchased) body.Sheet = false;
                body.Plate = !body.Sheet && row.Flats.Any(flat => flat.Plate && flat.Item == body.Item);
            }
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
                    // Only a scan updates a cut list. During an export the part has just been flattened and folded
                    // (and rebuilt) for its flat patterns, and updating its cut list then is a large change made
                    // in the middle of SolidWorks' exports; the items the scan found are used as they are.
                    if (Exporting && folder != null && folder.GetAutomaticCutList() && !HasPopulatedCutList(root))
                        ExportLog.Note("    the cut list needs updating; it's read as it is during an export");
                    else if (folder != null && folder.GetAutomaticCutList() && !HasPopulatedCutList(root))
                    {
                        // Updating the cut list changes the part; the scan says so when the part had no changes before.
                        bool unchanged = !model.GetSaveFlag();
                        folder.UpdateCutList();
                        if (unchanged && model.GetSaveFlag()) CutListsBuilt.Add(model.GetTitle());
                    }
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

        // Whether an export is running (cut lists aren't updated then).
        private static bool Exporting;

        // Parts whose cut list was updated (and so changed) to read it, during the current scan, for its summary.
        private static readonly SortedSet<string> CutListsBuilt = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);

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
            // Opened in a window of its own here, so Release closes that window again.
            public bool Opened;
            public string Configuration;
        }

        // A part that isn't open in a window of its own is opened in one for its export. (Exporting it where the
        // assembly has it loaded, without a window, was tried: its first flat-pattern export failed just the same,
        // and SolidWorks' memory grew by about 250 MB a part until it crashed after 21 parts; with a window of its
        // own, memory stayed level over 23 parts.)
        private Prepared Prepare(Row row, bool inPlace = false)
        {
            var model = row.Model;
            try { model.GetTitle(); }
            catch (Exception) { throw new InvalidOperationException(row.Title + " is no longer open. Click Refresh and try again."); }
            var prepared = new Prepared { Model = model, WasVisible = model.Visible };
            if (!prepared.WasVisible && inPlace && row.Kind == "part")
                ExportLog.Note("  exporting " + row.Title + " where the assembly has it loaded, without a window of its own");
            else if (!prepared.WasVisible && !row.Virtual && File.Exists(row.Path))
            {
                int errors = 0, warnings = 0;
                var opened = app.OpenDoc6(row.Path, row.Kind == "assembly" ? (int)swDocumentTypes_e.swDocASSEMBLY : (int)swDocumentTypes_e.swDocPART,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errors, ref warnings) as IModelDoc2;
                if (opened != null) { prepared.Model = model = opened; prepared.Opened = true; }
            }
            // A virtual component can't be opened in a window of its own (it has no file), so it's exported where it's
            // loaded, in the assembly, without being activated.
            if (model.Visible)
            {
                int activation = 0;
                try { app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                catch (COMException) { }
            }
            prepared.Configuration = ActiveConfiguration(model);
            if (!Activate(model, row.Configuration))
                throw new InvalidOperationException("SolidWorks couldn't switch " + row.Title + " to configuration " + row.Configuration + ".");
            // A part opened here from an assembly, or switched to another configuration, isn't really rebuilt
            // (activation asks for no rebuild, and SolidWorks doesn't flag it out of date, so EditRebuild3 does
            // nothing); SolidWorks' flat-pattern export fails on such a part after some seconds, and is unstable
            // after. A full rebuild (ForceRebuild3) fixes that, at a second or two per part. A part that was already
            // open in its own window, in its configuration, only gets what's out of date rebuilt.
            bool full = prepared.Opened || !String.Equals(prepared.Configuration, row.Configuration, StringComparison.Ordinal);
            ExportLog.Note("  rebuilding " + row.Title + " [" + row.Configuration + "]" + (full ? " in full" : ""));
            if (full) LateCall(model, "ForceRebuild3", false); else LateCall(model, "EditRebuild3");
            // And drawn once, as a window SolidWorks has just opened hasn't been yet.
            if (prepared.Opened) LateCall(model, "GraphicsRedraw2");
            ExportLog.Note("  rebuilt");
            return prepared;
        }

        // In the background SolidWorks, a call that failed inside SolidWorks (RPC_E_SERVERFAULT) or lost it
        // (disconnected, unavailable, call failed) leaves the part, or SolidWorks, unusable: true, and noted, when
        // `message` says so.
        private static bool NoteFault(Session current, string message)
        {
            if (!current.StopIfDocumentCloses || current.SolidWorksFaulted || String.IsNullOrEmpty(message)) return false;
            var faults = new[] { "0x80010105", "0x80010108", "0x800706BA", "0x800706BE" };
            if (!faults.Any(code => message.IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0)) return false;
            current.SolidWorksFaulted = true;
            ExportLog.Note("  SolidWorks failed inside (" + message + "); stopping here, so what's left is exported in a fresh SolidWorks.");
            return true;
        }

        private void Release(Session current, Prepared prepared)
        {
            if (prepared.Configuration != null) SwitchBack(current, prepared.Model, prepared.Configuration);
            // Closing the window of a component's model leaves it loaded in the assembly, as it was before. A model that
            // wasn't opened here (a virtual component, exported where it's loaded) is left alone.
            bool openedLater = false;
            try { openedLater = OpenedForExport.Remove(prepared.Model.GetTitle()); } catch (Exception) { }
            if (prepared.Opened || openedLater)
                try { app.CloseDoc(prepared.Model.GetTitle()); } catch (Exception) { }
            // Every face, body and feature read from the part holds SolidWorks' object alive until .NET lets go of it,
            // which over a long export is thousands of them; they're let go of after each part, so SolidWorks can
            // free them.
            prepared.Model = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            ExportLog.Note("  SolidWorks is using " + (System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / (1024 * 1024)) +
                " MB, " + OpenDocumentCount() + " documents open");
        }

        // Titles of parts opened in a window of their own partway through their export (EnsureWindow), which Release
        // closes again.
        private static readonly HashSet<string> OpenedForExport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Opens a part that's being exported where the assembly has it loaded in a window of its own, activated and
        // rebuilt, as exports were before; true when it did (false when it already has one or can't have one).
        private static bool EnsureWindow(IModelDoc2 model)
        {
            try { if (model.Visible || SolidWorksApp == null) return false; } catch (COMException) { return false; }
            string path = SafePath(model);
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            string configuration = ActiveConfiguration(model);
            ExportLog.Note("  opening " + Path.GetFileName(path) + " in a window of its own");
            int errors = 0, warnings = 0;
            var opened = SolidWorksApp.OpenDoc6(path, (int)swDocumentTypes_e.swDocPART, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "",
                ref errors, ref warnings) as IModelDoc2;
            if (opened == null) return false;
            OpenedForExport.Add(opened.GetTitle());
            int activation = 0;
            try { SolidWorksApp.ActivateDoc3(opened.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
            catch (COMException) { }
            Activate(opened, configuration);
            LateCall(opened, "ForceRebuild3", false);
            return true;
        }

        private static int OpenDocumentCount()
        {
            try
            {
                var documents = SolidWorksApp == null ? null : SolidWorksApp.GetDocuments() as object[];
                return documents == null ? 0 : documents.Length;
            }
            catch (COMException) { return 0; }
        }

        private object Export(Session current, Output[] outputs, ExportSettings settings, int build, string[][] report)
        {
            outputs = outputs ?? new Output[0];
            if (outputs.Length == 0) throw new InvalidOperationException("Nothing to export. Check some rows and choose a format.");
            if (current.Document == null || !IsOpen(current.Document))
                throw new InvalidOperationException("The scanned document is no longer open. Choose one and try again.");
            current.Cancel = false;
            Exporting = true;
            try { return ExportFiles(current, outputs, settings, build, report); }
            finally { Exporting = false; }
        }

        private object ExportFiles(Session current, Output[] outputs, ExportSettings settings, int build, string[][] report)
        {
            PartBendsCache.Clear();
            OpenedForExport.Clear();
            ExportLog.Start("Export of " + outputs.Length + " files from " + current.DocumentTitle + " (bend styling " + settings.BendStyling +
                ", bend notes " + settings.BendNotes + ", plates " + settings.PlateFlats + ", flat options " + settings.FlatOptions + ")");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var results = new Dictionary<string, object>[outputs.Length];
            current.LastResults = results;
            int done = 0, written = 0, skipped = 0, failed = 0;
            var folders = new List<string>();

            var active = app.ActiveDoc as IModelDoc2;
            int stepAP = settings.StepAP, dxfVersion = DxfVersionValue(settings.DxfVersion);
            int oldStep = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP);
            int oldDxf = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfVersion);
            bool anyStep = outputs.Any(output => output.Kind == "model" && output.Format == "step");
            Action restoreOptions = null;
            // An assembly saved as STL or VRML is one file only with SolidWorks' "Save all components of an assembly in a
            // single file" on; otherwise it writes a file per component, under other names. It's turned on for the export.
            var singleFile = new List<KeyValuePair<int, bool>>();
            var toggles = new List<KeyValuePair<string, int>> {
                new KeyValuePair<string, int>("stl", (int)swUserPreferenceToggle_e.swSTLComponentsIntoOneFile),
                new KeyValuePair<string, int>("wrl", (int)swUserPreferenceToggle_e.swExportVrmlAllComponentsInSingleFile) };
            // IGES has the same setting; it's looked up by name, as not every SolidWorks has it.
            int? igesOneFile = IgesOneFileSetting();
            if (igesOneFile != null) toggles.Add(new KeyValuePair<string, int>("iges", igesOneFile.Value));
            foreach (var pair in toggles)
            {
                var toggle = new { Format = pair.Key, Setting = pair.Value };
                string format = toggle.Format;
                bool wanted = outputs.Any(output => output.Kind == "model" && output.Format == format && IsAssemblyRow(current, output.Row));
                if (wanted) singleFile.Add(new KeyValuePair<int, bool>(toggle.Setting, app.GetUserPreferenceToggle(toggle.Setting)));
            }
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
                restoreOptions = ApplyFormatOptions(current, outputs, settings);
                foreach (var toggle in singleFile)
                {
                    if (toggle.Value) continue;
                    // SetUserPreferenceToggle returns nothing, so the setting is read back to see that it took.
                    app.SetUserPreferenceToggle(toggle.Key, true);
                    if (!app.GetUserPreferenceToggle(toggle.Key))
                        current.Warnings.Add("SolidWorks wouldn't save assemblies as a single STL, VRML or IGES file, so those may be split into a file per component.");
                }

                // One row at a time, so each model is opened and switched once for all of its files.
                var groups = outputs.Select((output, index) => new { output, index }).GroupBy(entry => entry.output.Row ?? "");
                foreach (var group in groups)
                {
                    if (current.SolidWorksFaulted) break;
                    if (current.StopIfDocumentCloses && !IsOpen(current.Document))
                    {
                        ExportLog.Note("The assembly is no longer open in this SolidWorks; stopping here, so the rest are exported in a fresh one.");
                        break;
                    }
                    Row row;
                    DrawingRow drawing = null;
                    if (!current.Rows.TryGetValue(group.Key, out row)) current.Drawings.TryGetValue(group.Key, out drawing);
                    Prepared prepared = null;
                    string problem = row == null && drawing == null ? "This row is no longer in the scan. Click Refresh and try again." : null;
                    try
                    {
                        ExportLog.Note("Opening " + group.Key);
                        if (problem == null && !current.Cancel) prepared = drawing != null ? PrepareDrawing(drawing) : Prepare(row);
                    }
                    catch (Exception error)
                    {
                        problem = error.Message;
                        NoteFault(current, error.Message);
                    }
                    try
                    {
                        foreach (var entry in group)
                        {
                            if (current.SolidWorksFaulted) break;
                            var output = entry.output;
                            string file = output.File ?? "";
                            var fileClock = System.Diagnostics.Stopwatch.StartNew();
                            ExportLog.Note("File " + (done + 1) + " of " + outputs.Length + ": " + output.Kind + " " + output.Format +
                                (String.IsNullOrEmpty(output.Item) ? "" : " [" + output.Item.Replace("\n", ", ") + "]") + " -> " + file);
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
                                        else if (output.Kind == "flat" && output.Format == "drw")
                                            notes = WriteFlatDrawing(prepared.Model, row, new[] { output.Item ?? "" }, target);
                                        else if (output.Kind == "flat") notes = WriteFlat(prepared.Model, row, output.Item, target, settings);
                                        else if (output.Kind == "flats" && output.Format == "drw")
                                            notes = WriteFlatDrawing(prepared.Model, row, FlatItems(prepared.Model, row, settings.PlateFlats).Select(item => item.Name).ToList(), target);
                                        else if (output.Kind == "flats")
                                            notes = output.Format == "dwg" ? WriteCombinedDwgFile(prepared.Model, row, target, settings)
                                                : WriteCombined(prepared.Model, row, target, settings, build);
                                        else if (output.Kind == "asmflats") notes = WriteAssemblyFlats(current, output.Item, target, settings, build);
                                        else if (output.Kind == "body") WriteBody(prepared.Model, row, output.Item, target);
                                        else WriteModel(prepared.Model, target);
                                        results[entry.index] = Result("ok", target, String.Join(" ", notes));
                                        // Written, but SolidWorks failed inside along the way (reading its bends, say):
                                        // the part's next files go to a fresh SolidWorks.
                                        foreach (var note in notes) NoteFault(current, note);
                                        string folder = Path.GetDirectoryName(target);
                                        if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
                                    }
                                }
                                catch (Exception error)
                                {
                                    results[entry.index] = Result("failed", file, error.Message);
                                    if (NoteFault(current, error.Message))
                                    {
                                        // Not written: left unfinished, for the fresh SolidWorks.
                                        results[entry.index] = null;
                                        break;
                                    }
                                }
                            }
                            results[entry.index]["seconds"] = Math.Round(fileClock.Elapsed.TotalSeconds, 1);
                            ExportLog.Note("  " + results[entry.index]["status"] + " in " + results[entry.index]["seconds"] + " s" +
                                (String.IsNullOrEmpty(results[entry.index]["message"] as string) ? "" : ": " + results[entry.index]["message"]));
                            string status = (string)results[entry.index]["status"];
                            if (status == "ok") written++; else if (status == "skipped") skipped++; else if (status == "failed") failed++;
                            done++;
                            Push(current, new { type = "progress", push = true, done = current.ProgressOffset + done,
                                total = current.ProgressTotal > 0 ? current.ProgressTotal : outputs.Length,
                                file = (string)results[entry.index]["file"], status });
                        }
                    }
                    finally
                    {
                        ExportLog.Note("Done with " + group.Key + "; closing what was opened for it.");
                        if (prepared != null) Release(current, prepared);
                    }
                }
            }
            finally
            {
                if (anyStep) app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP, oldStep);
                if (anyFlat) app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfVersion, oldDxf);
                foreach (var toggle in singleFile) if (!toggle.Value) app.SetUserPreferenceToggle(toggle.Key, false);
                if (restoreOptions != null) restoreOptions();
                if (active != null && IsOpen(active))
                {
                    int activation = 0;
                    try { app.ActivateDoc3(active.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                    catch (Exception) { }
                }
            }

            return Summarize(current, results, settings, report, clock.Elapsed.TotalSeconds);
        }

        // The export's answer to the window: what was written, skipped and failed, with the report and zip when asked.
        private object Summarize(Session current, Dictionary<string, object>[] results, ExportSettings settings, string[][] report, double seconds)
        {
            int written = results.Count(result => result != null && (string)result["status"] == "ok");
            int skipped = results.Count(result => result != null && (string)result["status"] == "skipped");
            int failed = results.Count(result => result != null && (string)result["status"] == "failed");
            var folders = results.Where(result => result != null && (string)result["status"] == "ok")
                .Select(result => Path.GetDirectoryName((string)result["file"])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int canceled = results.Length - written - skipped - failed;
            var parts = new List<string> { Plural(written, "file") + " exported in " + Duration(seconds) };
            if (skipped > 0) parts.Add(skipped + " skipped (already there)");
            if (failed > 0) parts.Add(failed + " failed");
            if (canceled > 0) parts.Add(canceled + " not exported (stopped)");
            string folderText = folders.Count == 1 ? " to " + folders[0] : folders.Count > 1 ? " to " + Plural(folders.Count, "folder") : "";
            string root = CommonFolder(folders);
            // The report and zip go with the files, in the deepest folder that holds them all.
            if (written > 0 && root.Length > 0 && (settings.ExportReport || settings.ExportZip))
            {
                var writtenFiles = results.Where(result => result != null && (string)result["status"] == "ok").Select(result => (string)result["file"]).ToList();
                try
                {
                    if (settings.ExportReport)
                    {
                        string reportFile = WriteReport(root, current.DocumentTitle, results, report ?? new string[0][]);
                        writtenFiles.Add(reportFile);
                        parts.Add("a report (" + Path.GetFileName(reportFile) + ")");
                    }
                }
                catch (Exception error) { current.Warnings.Add("The export report couldn't be written: " + error.Message); }
                try
                {
                    if (settings.ExportZip)
                        parts.Add("zipped as " + Path.GetFileName(WriteZip(root, current.DocumentTitle, writtenFiles)));
                }
                catch (Exception error) { current.Warnings.Add("The zip couldn't be written: " + error.Message); }
            }
            if (settings.OpenFolder && written > 0 && root.Length > 0)
                try { OpenFolder(root); } catch (Exception) { }
            return new {
                type = "exported", ok = failed == 0, message = String.Join(", ", parts) + folderText + ".", folder = root, results
            };
        }

        private static bool IsAssemblyRow(Session current, string key)
        {
            Row row;
            return key != null && current.Rows.TryGetValue(key, out row) && row.Kind == "assembly";
        }

        // How long an export took, as people say it: 8.4 s, 3 min 12 s.
        internal static string Duration(double seconds)
        {
            if (seconds < 60) return seconds.ToString(seconds < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " s";
            int whole = (int)Math.Round(seconds);
            return whole / 60 + " min " + whole % 60 + " s";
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
            if (output.Kind == "asmflats")
            {
                if (row != null && row.Kind != "assembly") throw new InvalidOperationException(row.Title + " isn't an assembly.");
                if (output.Format != "dxf") throw new InvalidOperationException("An assembly's flat patterns can only be put in one DXF.");
                expected = ".dxf";
            }
            else if (output.Kind == "flats")
            {
                if (row != null && row.Kind != "part") throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat patterns.");
                expected = FlatExtension(output.Format);
            }
            else if (output.Kind == "flat")
            {
                expected = FlatExtension(output.Format);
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

        private static string FlatExtension(string format)
        {
            if (format == "dxf" || format == "dwg") return "." + format;
            if (format == "drw") return ".slddrw";
            throw new InvalidOperationException("Unknown flat-pattern format " + format + ".");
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
            // The temporary part is made without a window, so nothing flashes up for each body; SolidWorks' own setting
            // for new parts is put back straight after.
            bool shown = app.GetDocumentVisible((int)swDocumentTypes_e.swDocPART);
            app.DocumentVisible(false, (int)swDocumentTypes_e.swDocPART);
            IModelDoc2 temporary;
            try { temporary = app.NewDocument(template, 0, 0, 0) as IModelDoc2; }
            finally { app.DocumentVisible(shown, (int)swDocumentTypes_e.swDocPART); }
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
            var match = items.FirstOrDefault(candidate => candidate.Feature.Name == item);
            if (match != null) return match.Bodies.OfType<IBody2>().FirstOrDefault();
            // A body named for itself (a part with no cut list, or a one-body part listed by its body).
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
            // A plate: its face, as SolidWorks exports faces. It has no bend lines to finish.
            ExportLog.Note("  reading the cut list");
            var plate = PlateFor(model, part, item);
            if (plate != null)
            {
                WritePlate(model, part, plate, String.IsNullOrEmpty(item) ? row.Title : item, file);
                return messages;
            }
            var items = SheetMetalItems(model);
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (items.Count == 0 && SheetBodies(bodies) == 0)
                throw new InvalidOperationException(row.Title + " [" + row.Configuration + "] has no sheet-metal bodies.");
            var flatPatterns = FlatPatternFeatures(model);
            ExportLog.Note("  " + flatPatterns.Count + " flat patterns, " + items.Count + " sheet-metal cut-list items");
            IFeature flatPattern = flatPatterns.Count == 1 ? flatPatterns[0] : null;
            if (flatPatterns.Count > 1)
            {
                ExportLog.Note("  finding the flat pattern of " + item);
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

            // SolidWorks' export comes first, while the part is as the user left it; then the bend lines are read from
            // the flat pattern's sketch (and, for notes, their angles and radii). Where they land in that export picks
            // out the bend lines; when that can't be told for certain, a second export without bend lines does (the lines
            // only in the first are the bend lines).
            string stem = Path.Combine(Path.GetTempPath(), "auto-export-" + Guid.NewGuid().ToString("N"));
            string without = stem + "-without.dxf", with = stem + "-with.dxf";
            try
            {
                var style = new BendStyle {
                    Restyle = settings.BendStyling, Layer = settings.BendLayer, Color = settings.BendColor, Linetype = settings.BendLinetype,
                    Lineweight = settings.BendLineweight, Notes = settings.BendNotes, NoteHeight = settings.BendNoteHeight,
                    NoteFormat = settings.BendNoteFormat
                };
                ExportFlat(model, part, selected, with, options | FlatBendLines);

                string problem;
                var bendSource = flatPattern ?? flatPatterns.FirstOrDefault();
                ExportLog.Note("  reading bends of " + (bendSource == null ? "(no flat pattern)" : bendSource.Name));
                var bends = ReadBends(model, bendSource, settings.BendNotes, out problem);
                ExportLog.Note("  " + bends.Count + " bend lines" + (problem == null ? "" : " (" + problem + ")"));
                if (problem != null && settings.BendNotes) messages.Add(problem);

                List<string> single = null;
                try { single = DxfBendLines.FinishSingle(with, file, style, bends); }
                catch (Exception error) { ExportLog.Note("  finishing from one export failed: " + error.Message); single = null; }
                ExportLog.Note(single != null ? "  finished from one export" : "  bend lines not found in one export; exporting again without them");
                if (single != null) { messages.AddRange(single); return messages; }
                try { ExportFlat(model, part, selected, without, options & ~FlatBendLines); }
                catch (InvalidOperationException error)
                {
                    // The flat pattern is written as SolidWorks made it, bend lines and all, rather than not at all.
                    File.Copy(with, file, true);
                    messages.Add("Bend lines left as SolidWorks wrote them (no styling or notes): " + error.Message);
                    return messages;
                }
                messages.AddRange(DxfBendLines.Finish(without, with, file, style, settings.BendNotes ? bends : null));
            }
            finally
            {
                foreach (var temporary in new[] { without, with })
                    try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception) { }
            }
            return messages;
        }

        // A part's flat patterns to put in one file: its sheet-metal cut-list items (or "" for a part with no cut list),
        // then, when asked, its plates; each with how many bodies it stands for and its Description.
        private sealed class FlatItem
        {
            public string Name = "";
            public int Bodies = 1;
            public string Description;
            public bool Plate;
        }

        private static List<FlatItem> FlatItems(IModelDoc2 model, Row row, bool plates)
        {
            var list = new List<FlatItem>();
            foreach (var item in SheetMetalItems(model))
            {
                ICustomPropertyManager manager = null;
                try { manager = item.Feature.CustomPropertyManager; } catch (COMException) { }
                string description;
                ReadAll(manager).TryGetValue("Description", out description);
                list.Add(new FlatItem { Name = item.Feature.Name, Bodies = item.Bodies.Length, Description = description });
            }
            var part = model as IPartDoc;
            var bodies = part == null ? null : part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (list.Count == 0 && SheetBodies(bodies) > 0)
                list.Add(new FlatItem { Name = "", Bodies = Math.Max(1, row.Flats.Where(flat => !flat.Plate).Sum(flat => flat.Bodies)) });
            if (plates && part != null)
                foreach (var flat in PlateFlats(model, bodies))
                {
                    string description;
                    flat.Properties.TryGetValue("Description", out description);
                    list.Add(new FlatItem { Name = flat.Item, Bodies = flat.Bodies, Description = description, Plate = true });
                }
            return list;
        }

        // Every flat pattern of a part in one DXF: each is exported (and finished) on its own, then they're laid out
        // side by side in rows, labeled with their Description (or cut-list item) and quantity when asked.
        private static List<string> WriteCombined(IModelDoc2 model, Row row, string file, ExportSettings settings, int build)
        {
            var items = FlatItems(model, row, settings.PlateFlats);
            if (items.Count < 2) return WriteFlat(model, row, items.Count == 1 ? items[0].Name : "", file, settings);
            var messages = new List<string>();
            var paths = new List<string>();
            var labels = new List<string>();
            string stem = Path.Combine(Path.GetTempPath(), "auto-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var item in items)
                {
                    string name = item.Name;
                    string path = stem + "-" + (paths.Count + 1) + ".dxf";
                    paths.Add(path);
                    foreach (var note in WriteFlat(model, row, name, path, settings)) messages.Add(name + ": " + note);
                    int quantity = item.Bodies * Math.Max(1, row.Quantity) * Math.Max(1, build);
                    labels.Add(settings.LabelCombined
                        ? (String.IsNullOrWhiteSpace(item.Description) ? name : item.Description.Trim()) + "  QTY " + quantity : "");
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

        // Every flat pattern of an assembly's sheet-metal parts in one DXF: each part (one row key per line of `keys`) is
        // opened, its flat patterns exported and finished on their own, and the lot laid out and labeled as for one part.
        private List<string> WriteAssemblyFlats(Session current, string keys, string file, ExportSettings settings, int build)
        {
            var messages = new List<string>();
            var paths = new List<string>();
            var labels = new List<string>();
            string stem = Path.Combine(Path.GetTempPath(), "auto-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var key in (keys ?? "").Split('\n').Select(text => text.Trim()).Where(text => text.Length > 0).Distinct())
                {
                    if (current.Cancel) throw new InvalidOperationException("Stopped before every part was in.");
                    Row part;
                    if (!current.Rows.TryGetValue(key, out part) || part.Kind != "part" || part.Flats.Count == 0) continue;
                    Prepared prepared;
                    try { prepared = Prepare(part); }
                    catch (Exception error) { messages.Add(part.Name + ": " + error.Message); continue; }
                    try
                    {
                        var items = FlatItems(prepared.Model, part, settings.PlateFlats);
                        var names = items.Count > 0 ? items.Select(item => item.Name).ToList() : new List<string> { "" };
                        foreach (var name in names)
                        {
                            string path = stem + "-" + (paths.Count + 1) + ".dxf";
                            try
                            {
                                foreach (var note in WriteFlat(prepared.Model, part, name, path, settings))
                                    messages.Add(part.Name + (names.Count > 1 ? " " + name : "") + ": " + note);
                            }
                            catch (Exception error) { messages.Add(part.Name + (names.Count > 1 ? " " + name : "") + ": " + error.Message); continue; }
                            paths.Add(path);
                            var match = items.FirstOrDefault(item => item.Name == name && name.Length > 0);
                            string description = match == null ? null : match.Description;
                            int bodies = match != null ? match.Bodies : Math.Max(1, part.Flats.Sum(flat => flat.Bodies));
                            int quantity = bodies * Math.Max(1, part.Quantity) * Math.Max(1, build);
                            string title = String.IsNullOrWhiteSpace(description) ? part.Name + (names.Count > 1 ? " " + name : "") : description.Trim();
                            labels.Add(settings.LabelCombined ? title + "  QTY " + quantity : "");
                        }
                    }
                    finally { Release(current, prepared); }
                }
                if (paths.Count == 0) throw new InvalidOperationException("None of the sheet-metal parts' flat patterns could be exported.");
                if (paths.Count == 1) File.Copy(paths[0], file, true);
                else messages.AddRange(DxfBendLines.Combine(paths, labels, file));
            }
            finally
            {
                foreach (var path in paths)
                    try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
            }
            return messages.Distinct().ToList();
        }

        // Every flat pattern of a part in one DWG. SolidWorks' own flat-pattern export, given several flat patterns,
        // writes only one of them, so a part with more than one gets a flat-pattern drawing of them all, side by side
        // at 1:1 (as Drawing, all in one), saved as DWG and closed unsaved. Its bend lines and notes are SolidWorks'
        // own, as in any flat-pattern drawing. A part with one flat pattern is exported as usual.
        private List<string> WriteCombinedDwgFile(IModelDoc2 model, Row row, string file, ExportSettings settings)
        {
            // Plates go on the drawing too, each seen straight at its face.
            var items = FlatItems(model, row, settings.PlateFlats);
            if (items.Count < 2) return WriteCombinedDwg(model, row, file, settings);
            var messages = WriteFlatDrawing(model, row, items.Select(item => item.Name).ToList(), file);
            if (settings.BendStyling)
                messages.Add("Bend lines and notes are as SolidWorks draws them in a drawing; the bend-line settings are for DXF files.");
            return messages;
        }

        // A part's DWG "all in one" when it has one sheet-metal flat pattern, or only plates: SolidWorks' own export of
        // it (the flat patterns selected, should there be more than one).
        private static List<string> WriteCombinedDwg(IModelDoc2 model, Row row, string file, ExportSettings settings)
        {
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat patterns.");
            var flatPatterns = FlatPatternFeatures(model);
            // SolidWorks lays out sheet-metal flat patterns only, so plates can't join them in one DWG.
            var plates = settings.PlateFlats ? FlatItems(model, row, true).Where(item => item.Plate).ToList() : new List<FlatItem>();
            string platesLeftOut = plates.Count == 0 ? null : (plates.Count == 1 ? "The plate " + plates[0].Name + " isn't" : plates.Count + " plates aren't") +
                " in it: SolidWorks lays out sheet metal only in one DWG. Use DXF (1 file), or DWG for each.";
            if (flatPatterns.Count == 0)
            {
                if (plates.Count == 1) return WriteFlat(model, row, plates[0].Name, file, settings);
                throw new InvalidOperationException(platesLeftOut ?? row.Title + " has no flat patterns.");
            }
            if (flatPatterns.Count < 2)
            {
                var items = SheetMetalItems(model);
                var written = WriteFlat(model, row, items.Count == 1 ? items[0].Feature.Name : "", file, settings);
                if (platesLeftOut != null) written.Add(platesLeftOut);
                return written;
            }
            // The flat patterns of the sheet-metal bodies in this configuration: one per cut-list item. A part can have
            // more flat-pattern features than that (for bodies another configuration has), and selecting one of those
            // makes the export fail.
            var wanted = new List<IFeature>();
            foreach (var item in SheetMetalItems(model))
            {
                var match = FlatPatternFor(model, flatPatterns, item.Bodies);
                if (match != null && !wanted.Any(other => other.Name == match.Name)) wanted.Add(match);
            }
            if (wanted.Count == 0) wanted = flatPatterns;
            ExportLog.Note("  " + flatPatterns.Count + " flat patterns; " + wanted.Count + " for this configuration's sheet-metal bodies: " +
                String.Join(", ", wanted.Select(feature => feature.Name)));
            int options = FlatGeometry | (settings.FlatOptions & FlatOptionMask);
            try { ExportSheetMetalFile(model, part, wanted, file, options); }
            catch (InvalidOperationException) { throw new InvalidOperationException("SolidWorks couldn't export the flat patterns to one DWG."); }
            var messages = new List<string>();
            if (settings.BendStyling || settings.BendNotes || settings.LabelCombined)
                messages.Add("Laid out by SolidWorks; bend-line styling, notes and labels are added to DXF files only.");
            if (platesLeftOut != null) messages.Add(platesLeftOut);
            return messages;
        }

        // SolidWorks' own flat-pattern export of one flat pattern (`flatPattern` selected, or none for a part with
        // just one).
        private static void ExportFlat(IModelDoc2 model, IPartDoc part, IFeature flatPattern, string file, int options)
        {
            ExportSheetMetalFile(model, part, flatPattern == null ? null : new List<IFeature> { flatPattern }, file, options);
        }

        // SolidWorks' own flat-pattern export: `select` are the flat-pattern features to export (several go in one
        // file, laid out by SolidWorks), or null for a part with just one, which needs none selected.
        //
        // The part is flattened first (its flat patterns unsuppressed), exported, and folded again. When that fails,
        // it's tried again: folded, after a rebuild and a redraw; in a window of its own (a part exported where an
        // assembly has it loaded); after a full rebuild; with the flat pattern selected; then with the part's window
        // brought to the front. The log says which try worked.
        private static void ExportSheetMetalFile(IModelDoc2 model, IPartDoc part, List<IFeature> select, string file, int options)
        {
            List<IFeature> targets = select;
            if (targets == null)
            {
                var only = FlatPatternFeatures(model);
                targets = only.Count == 1 ? only : new List<IFeature>();
            }
            var tries = new[] { "with the part flattened", "folded", "in a window of its own", "after a full rebuild", "with the flat pattern selected", "with the part brought to the front" };
            for (int attempt = 0; attempt < tries.Length; attempt++)
            {
                var flattened = new List<IFeature>();
                if (attempt == 0)
                {
                    foreach (var target in targets)
                    {
                        bool suppressed = false;
                        try { suppressed = target.IsSuppressed(); } catch (COMException) { }
                        if (!suppressed) continue;
                        try
                        {
                            if (target.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                                (int)swInConfigurationOpts_e.swThisConfiguration, null)) flattened.Add(target);
                        }
                        catch (COMException) { }
                    }
                    if (flattened.Count > 0) LateCall(model, "EditRebuild3");
                }
                else if (attempt == 1) { LateCall(model, "EditRebuild3"); LateCall(model, "GraphicsRedraw2"); }
                else if (attempt == 2) { if (!EnsureWindow(model)) continue; }
                else if (attempt == 3) LateCall(model, "ForceRebuild3", false);
                else if (attempt == 4 && (select != null || targets.Count != 1)) continue;
                else if (attempt == 5)
                {
                    int activation = 0;
                    try { if (SolidWorksApp != null) SolidWorksApp.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                    catch (COMException) { }
                }
                var chosen = select ?? (attempt >= 4 ? targets : new List<IFeature>());
                model.ClearSelection2(true);
                try
                {
                    for (int i = 0; i < chosen.Count; i++)
                        if (!chosen[i].Select2(i > 0, -1))
                            throw new InvalidOperationException("SolidWorks couldn't select " + chosen[i].Name + " to export it.");
                    ExportLog.Note("  ExportToDWG2 (options " + options + ")" + (chosen.Count == 0 ? "" : " of " + String.Join(", ", chosen.Select(feature => feature.Name))) +
                        ", " + (attempt == 0 && flattened.Count == 0 ? "already flat" : tries[attempt]));
                    bool ok = false;
                    var before = DocumentTitles();
                    try { ok = part.ExportToDWG2(file, SafePath(model), ExportSheetMetal, true, null, false, false, options, null); }
                    catch (COMException error) { ExportLog.Note("  ExportToDWG2 threw " + error.Message); }
                    ExportLog.Note("  ExportToDWG2 returned " + ok + (ok && !File.Exists(file) ? " but wrote no file" : ""));
                    CloseLeftovers(before);
                    if (ok && File.Exists(file)) return;
                }
                finally
                {
                    model.ClearSelection2(true);
                    foreach (var target in flattened)
                        try
                        {
                            target.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                                (int)swInConfigurationOpts_e.swThisConfiguration, null);
                        }
                        catch (COMException) { }
                    if (flattened.Count > 0) LateCall(model, "EditRebuild3");
                }
            }
            throw new InvalidOperationException("SolidWorks couldn't export the flat pattern" + (select == null || select.Count != 1 ? "" : " " + select[0].Name) + ".");
        }

        // The titles of the documents open in SolidWorks (hidden ones too), with whether each is a drawing.
        private static Dictionary<string, bool> DocumentTitles()
        {
            var titles = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var documents = SolidWorksApp == null ? null : SolidWorksApp.GetDocuments() as object[];
                foreach (var model in (documents ?? new object[0]).OfType<IModelDoc2>())
                    try { titles[model.GetTitle()] = model is IDrawingDoc; } catch (COMException) { }
            }
            catch (COMException) { }
            return titles;
        }

        // SolidWorks' flat-pattern export makes a drawing of its own to write the file from. Should one be left open
        // after the export (as a failed one may leave it), it's closed, unsaved, so drawings don't pile up out of
        // sight over a long export; the log says what was found.
        private static void CloseLeftovers(Dictionary<string, bool> before)
        {
            var after = DocumentTitles();
            var added = after.Where(pair => !before.ContainsKey(pair.Key)).ToList();
            if (added.Count == 0) return;
            ExportLog.Note("  left open by SolidWorks: " + String.Join(", ", added.Select(pair => pair.Key + (pair.Value ? " (drawing)" : ""))));
            foreach (var pair in added.Where(pair => pair.Value))
                try { SolidWorksApp.QuitDoc(pair.Key); ExportLog.Note("  closed " + pair.Key); } catch (COMException) { }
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
                string name = FixedBodyName(model, feature);
                if (name != null && wanted.Contains(name)) return feature;
            }
            return null;
        }

        // The name of the body a flat-pattern feature flattens, read once per part, configuration and flat pattern
        // from one scan through its exports (FixedBodyNames, cleared when a scan starts). Reading it can take
        // AccessSelections, which opens the feature for editing; SolidWorks has crashed in that step on weldments
        // during exports, so it's done as seldom as it can be, and never again while the part is flattened.
        private static readonly Dictionary<string, string> FixedBodyNames = new Dictionary<string, string>();

        private static string FixedBodyName(IModelDoc2 model, IFeature feature)
        {
            string key = "";
            try { key = model.GetTitle() + "|" + ActiveConfiguration(model) + "|" + feature.Name; } catch (COMException) { }
            string name;
            if (key.Length > 0 && FixedBodyNames.TryGetValue(key, out name)) return name;
            ExportLog.Note("    reading which body " + feature.Name + " flattens");
            var body = FixedBody(model, feature);
            name = body == null ? null : body.Name;
            if (key.Length > 0) FixedBodyNames[key] = name;
            return name;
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

        // Each bend line of a flat pattern (from its Bend-Lines sketch), with its direction, and the angle and radius
        // of the bend it belongs to. The flat pattern is unsuppressed (the part flattened) while it's read, then put
        // back. `problem` says what couldn't be read.
        //
        // The angle and radius come from the bend features under the flat pattern or, when those give nothing (as in
        // multibody parts), from the bend features of the features that made the bends (PartBends). When every bend of
        // the body is alike, every line gets that angle and radius; otherwise each line goes to the bend whose faces
        // hold it. (Reading each bend's own lines, FlatPatternSketchSegments and AccessSelections, gave nothing usable
        // on real parts and rolled the part back per bend, so it isn't done.)
        private static List<BendLine> ReadBends(IModelDoc2 model, IFeature flatPattern, bool angles, out string problem)
        {
            problem = null;
            var bends = new List<BendLine>();
            if (flatPattern == null) { problem = "No bend notes: the part has no flat pattern."; return bends; }
            bool suppressed = false;
            try { suppressed = flatPattern.IsSuppressed(); } catch (COMException) { }
            try
            {
                ExportLog.Note("    flat pattern " + (suppressed ? "suppressed; unsuppressing it" : "already unsuppressed"));
                if (suppressed)
                {
                    flatPattern.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                        (int)swInConfigurationOpts_e.swThisConfiguration, null);
                    LateCall(model, "EditRebuild3");
                }
                var infos = new List<BendInfo>();
                for (var sub = angles ? flatPattern.GetFirstSubFeature() as IFeature : null; sub != null; sub = sub.GetNextSubFeature() as IFeature)
                {
                    string type = sub.GetTypeName2();
                    if (type != "UiBend" && type != "OneBend" && type != "SketchBend") continue;
                    object data = null;
                    try { data = sub.GetDefinition(); } catch (COMException) { }
                    double angle = LateDouble(data, "BendAngle"), radius = LateDouble(data, "BendRadius");
                    if (Double.IsNaN(angle) && Double.IsNaN(radius)) continue;
                    infos.Add(new BendInfo { Name = sub.Name ?? "", Angle = Degrees(angle), Radius = radius, Feature = sub });
                }
                string partNote = null;
                if (angles && !infos.Any(info => !Double.IsNaN(info.Angle) && !Double.IsNaN(info.Radius)))
                {
                    ExportLog.Note("    reading the part's bends");
                    infos = PartBends(model, flatPattern, out partNote);
                }
                ExportLog.Note("    " + infos.Count + " bends with angles; reading the bend-lines sketch");

                bool readable = infos.Count > 0 && infos.All(info => !Double.IsNaN(info.Angle) && !Double.IsNaN(info.Radius));
                var alike = readable && infos.Select(info => Math.Round(info.Angle, 3) + "|" + Math.Round(info.Radius, 7)).Distinct().Count() == 1
                    ? infos[0] : null;
                List<double[]> boxes = null;
                int unknown = 0;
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
                        if (bend == null) continue;
                        if (alike != null) { bend.Angle = alike.Angle; bend.Radius = alike.Radius; }
                        else if (infos.Count > 0)
                        {
                            // Where the line lies in the flattened part: inside the faces of one bend.
                            if (boxes == null) boxes = infos.Select(info => Union(info.Feature == null ? info.Boxes : BendBoxes(info.Feature))).ToList();
                            var middle = ToModel(sketch, (bend.X1 + bend.X2) / 2, (bend.Y1 + bend.Y2) / 2);
                            int index = middle == null ? -1 : BendAt(boxes, middle, 1e-4);
                            if (index >= 0) { bend.Angle = infos[index].Angle; bend.Radius = infos[index].Radius; bend.Bend = infos[index].Name; }
                            else unknown++;
                        }
                        else unknown++;
                        bends.Add(bend);
                    }
                }
                if (bends.Count == 0) problem = "No bend notes: SolidWorks didn't report this flat pattern's bend lines.";
                else if (unknown > 0 && angles)
                {
                    string why = infos.Count == 0 ? "SolidWorks gave no bend's angle and radius" + (partNote == null ? "" : " (" + partNote + ")")
                        : "this body's " + infos.Count + " bends differ in angle or radius, and " +
                          (MathUtility == null ? "SolidWorks' math tools weren't available" :
                           boxes != null && boxes.All(box => box == null) ? "SolidWorks gave no faces for them" : "their lines didn't fall inside one bend's faces") +
                          " to tell which bend each line is";
                    problem = (unknown == bends.Count ? "Bend notes have" : unknown + " of the " + bends.Count + " bend notes have") + " the direction only: " + why + ".";
                }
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
                        ExportLog.Note("    suppressing the flat pattern again");
                        flatPattern.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                            (int)swInConfigurationOpts_e.swThisConfiguration, null);
                        LateCall(model, "EditRebuild3");
                    }
                    catch (Exception) { }
            }
            return bends;
        }

        // SolidWorks reports angles in radians.
        private static double Degrees(double angle)
        {
            return !Double.IsNaN(angle) && Math.Abs(angle) <= 2 * Math.PI + 1e-9 ? Math.Abs(angle) * 180 / Math.PI : Math.Abs(angle);
        }

        // One box around all of a bend's face boxes, or null.
        private static double[] Union(List<double[]> boxes)
        {
            if (boxes == null || boxes.Count == 0) return null;
            return new[] {
                boxes.Min(box => Math.Min(box[0], box[3])), boxes.Min(box => Math.Min(box[1], box[4])), boxes.Min(box => Math.Min(box[2], box[5])),
                boxes.Max(box => Math.Max(box[0], box[3])), boxes.Max(box => Math.Max(box[1], box[4])), boxes.Max(box => Math.Max(box[2], box[5])) };
        }

        // SolidWorks' IMathUtility (read late bound), set when the add-in connects.
        private static object MathUtility;

        // One bend under the flat pattern: its angle and radius, and the boxes (model space) of its faces in the
        // flattened part, where its bend line lies.
        private sealed class BendInfo
        {
            public string Name = "";
            public double Angle = Double.NaN, Radius = Double.NaN;
            public List<double[]> Boxes = new List<double[]>();
            // The bend feature, whose faces' boxes are read only when lines have to be matched by place.
            public IFeature Feature;
        }

        // The boxes of a bend feature's faces (or, failing that, of the feature), read late bound.
        private static List<double[]> BendBoxes(IFeature bend)
        {
            var boxes = new List<double[]>();
            var faces = LateCall(bend, "GetFaces") as object[];
            foreach (var face in faces ?? new object[0])
            {
                var box = LateCall(face, "GetBox") as double[];
                if (box != null && box.Length >= 6) boxes.Add(box);
            }
            if (boxes.Count == 0)
            {
                var arguments = new object[] { null };
                try
                {
                    var byReference = new ParameterModifier(1);
                    byReference[0] = true;
                    ((object)bend).GetType().InvokeMember("GetBox", BindingFlags.InvokeMethod, null, bend, arguments, new[] { byReference }, null, null);
                    var box = arguments[0] as double[];
                    if (box != null && box.Length >= 6) boxes.Add(box);
                }
                catch (Exception) { }
            }
            return boxes;
        }

        // A point of a sketch in model space, through the sketch's ModelToSketchTransform turned around, as SolidWorks'
        // "Transform Sketch to Model" example does. Null when SolidWorks won't say.
        private static double[] ToModel(ISketch sketch, double x, double y)
        {
            if (MathUtility == null || sketch == null) return null;
            try
            {
                var toSketch = LateGet(sketch, "ModelToSketchTransform");
                var toModel = LateCall(toSketch, "Inverse");
                var point = LateCall(MathUtility, "CreatePoint", new object[] { new[] { x, y, 0.0 } });
                var moved = LateCall(point, "MultiplyTransform", toModel);
                var data = LateGet(moved, "ArrayData") as double[];
                return data != null && data.Length >= 3 ? data : null;
            }
            catch (Exception) { return null; }
        }

        // Every bend in the part, read from the features that made it (their bend sub-features, such as BaseBend1 under
        // Base-Flange1), with the bodies their faces belong to. Read once per part and configuration during an export
        // (PartBendsCache, cleared when an export starts), as every flat pattern of a multibody part asks for it.
        private sealed class PartBend
        {
            public BendInfo Info;
            public HashSet<string> Bodies;
        }

        private static readonly Dictionary<string, List<PartBend>> PartBendsCache = new Dictionary<string, List<PartBend>>();

        private static List<PartBend> AllPartBends(IModelDoc2 model, out int found)
        {
            found = 0;
            string key = SafePath(model) + "|" + model.GetTitle() + "|" + ActiveConfiguration(model);
            List<PartBend> cached;
            if (PartBendsCache.TryGetValue(key, out cached)) { found = -1; return cached; }
            var list = new List<PartBend>();
            int count = 0;
            Action<IFeature, int> visit = null;
            visit = (feature, depth) => {
                for (var sub = feature.GetFirstSubFeature() as IFeature; sub != null; sub = sub.GetNextSubFeature() as IFeature)
                {
                    string type = sub.GetTypeName2() ?? "";
                    if (type == "FlatPattern" || type == "ProfileFeature") continue;
                    if (depth < 3) visit(sub, depth + 1);
                    if (type.IndexOf("Bend", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    count++;
                    ExportLog.Note("      " + (sub.Name ?? "") + " (" + type + ")");
                    object data = null;
                    try { data = sub.GetDefinition(); } catch (COMException) { }
                    double angle = LateDouble(data, "BendAngle"), radius = LateDouble(data, "BendRadius");
                    if (Double.IsNaN(angle) && Double.IsNaN(radius)) continue;
                    var faces = LateCall(sub, "GetFaces") as object[] ?? new object[0];
                    var bodies = new HashSet<string>();
                    var boxes = new List<double[]>();
                    foreach (var face in faces)
                    {
                        var name = LateGet(LateCall(face, "GetBody"), "Name") as string;
                        if (!String.IsNullOrEmpty(name)) bodies.Add(name);
                        var box = LateCall(face, "GetBox") as double[];
                        if (box != null && box.Length >= 6) boxes.Add(box);
                    }
                    list.Add(new PartBend { Info = new BendInfo { Name = sub.Name ?? "", Angle = Degrees(angle), Radius = radius, Boxes = boxes }, Bodies = bodies });
                }
            };
            for (var feature = model.FirstFeature() as IFeature; feature != null; feature = feature.GetNextFeature() as IFeature)
                if ((feature.GetTypeName2() ?? "") != "FlatPattern") visit(feature, 1);
            PartBendsCache[key] = list;
            found = count;
            return list;
        }

        // The part's bends on this flat pattern's body; bends whose body can't be told are used only when none can be
        // placed (the one-body case, or every bend alike). `note` says what was found.
        private static List<BendInfo> PartBends(IModelDoc2 model, IFeature flatPattern, out string note)
        {
            // A part with one flat pattern has one sheet-metal body: every bend is its own, so there's no need to ask
            // SolidWorks which body that is (see FixedBodyName).
            string bodyName = FlatPatternFeatures(model).Count > 1 ? FixedBodyName(model, flatPattern) : null;
            int found;
            var all = AllPartBends(model, out found);
            var mine = all.Where(bend => bodyName == null || bend.Bodies.Contains(bodyName)).Select(bend => bend.Info).ToList();
            var unknown = all.Where(bend => bodyName != null && bend.Bodies.Count == 0).Select(bend => bend.Info).ToList();
            note = "in the part's features: " + (found >= 0 ? found + " bends, " : "") + all.Count + " with an angle or radius" +
                (bodyName == null ? "" : ", " + mine.Count + " on this body") + (unknown.Count > 0 ? ", " + unknown.Count + " whose body couldn't be told" : "");
            return mine.Count > 0 ? mine : unknown;
        }

        // The bend whose faces hold the point (the smallest such box), or null.
        internal static int BendAt(IList<double[]> boxesPerBend, double[] point, double tolerance)
        {
            int best = -1;
            double bestSize = Double.MaxValue;
            for (int i = 0; i < boxesPerBend.Count; i++)
            {
                var box = boxesPerBend[i];
                if (box == null) continue;
                bool inside = true;
                for (int axis = 0; axis < 3 && inside; axis++)
                {
                    double low = Math.Min(box[axis], box[axis + 3]) - tolerance, high = Math.Max(box[axis], box[axis + 3]) + tolerance;
                    inside = point[axis] >= low && point[axis] <= high;
                }
                if (!inside) continue;
                double size = Math.Abs(box[3] - box[0]) + Math.Abs(box[4] - box[1]) + Math.Abs(box[5] - box[2]);
                if (size < bestSize) { bestSize = size; best = i; }
            }
            return best;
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
            // List plates (flat bodies of one thickness that aren't sheet metal) with flat patterns: their face's outline.
            public bool PlateFlats { get; set; }
            // Folders of purchased, vendor or library parts: parts in them (or under them) get no flat patterns, as
            // Toolbox parts don't.
            public List<string> LibraryFolders { get; set; }
            public string BendLayer { get; set; }
            public int BendColor { get; set; }
            public string BendLinetype { get; set; }
            // Hundredths of a millimeter, as DXF has them; -3 leaves SolidWorks' default.
            public int BendLineweight { get; set; }
            public bool BendNotes { get; set; }
            // Millimeters.
            public double BendNoteHeight { get; set; }
            public string BendNoteFormat { get; set; }
            // After exporting: a CSV report of what was written, and a zip of the files.
            public bool ExportReport { get; set; }
            public bool ExportZip { get; set; }
            // Format export options chosen in Settings (see FormatOptions.cs), by key; a missing key means SolidWorks' own.
            public Dictionary<string, int> FormatOptions { get; set; }
            // The folder each format goes in when every format has its own (FolderPerFormat), by the window's format
            // key; a missing key means the usual name (STEP, DXF, ...).
            public Dictionary<string, string> FormatFolders { get; set; }
            // The window stays on top of other windows (SolidWorks included).
            public bool KeepOnTop { get; set; }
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
                    BendNotes = false, BendNoteHeight = 3, BendNoteFormat = "{direction} {angle}° R{radius}",
                    ExportReport = false, ExportZip = false, KeepOnTop = true, PlateFlats = false, LibraryFolders = new List<string>(),
                    FormatOptions = new Dictionary<string, int>(), FormatFolders = new Dictionary<string, string>()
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
                    BendNoteFormat = Text(BendNoteFormat, defaults.BendNoteFormat),
                    ExportReport = ExportReport, ExportZip = ExportZip, KeepOnTop = KeepOnTop, PlateFlats = PlateFlats,
                    LibraryFolders = (LibraryFolders ?? new List<string>())
                        .Where(folder => !String.IsNullOrWhiteSpace(folder) && folder.Trim().Length <= 260)
                        .Select(folder => folder.Trim().TrimEnd('\\', '/'))
                        .Where(folder => folder.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList(),
                    FormatOptions = (FormatOptions ?? new Dictionary<string, int>())
                        .Where(pair => pair.Key != null && Regex.IsMatch(pair.Key, @"^[a-z0-9_.]{1,40}$")).Take(100)
                        .ToDictionary(pair => pair.Key, pair => pair.Value),
                    FormatFolders = (FormatFolders ?? new Dictionary<string, string>())
                        .Where(pair => pair.Key != null && Regex.IsMatch(pair.Key, @"^[a-z0-9_:.]{1,40}$") && !String.IsNullOrWhiteSpace(pair.Value)).Take(100)
                        .ToDictionary(pair => pair.Key, pair => FolderName(pair.Value))
                        .Where(pair => pair.Value.Length > 0).ToDictionary(pair => pair.Key, pair => pair.Value)
                };
            }

            // Known format keys only, each once, in the order the window lists them. Missing (null) means the default;
            // empty means none.
            private static string FormatList(string value, string fallback, bool flats)
            {
                if (value == null) return fallback;
                var known = AddIn.Formats.Select(format => format.Key).ToList();
                if (flats) known.AddRange(new[] { "dxf", "dwg", "drw", "dxfall", "dwgall", "drwall" });
                var wanted = value.Split(',').Select(key => key.Trim()).ToList();
                return String.Join(",", known.Where(key => wanted.Contains(key)));
            }

            // The line weights DXF allows, in hundredths of a millimeter; -3 is the default weight.
            internal static readonly int[] Lineweights = { -3, 0, 5, 9, 13, 15, 18, 20, 25, 30, 35, 40, 50, 53, 60, 70, 80, 90, 100, 106, 120, 140, 158, 200, 211 };

            // A folder name Windows accepts: no path characters, no trailing dots or spaces, at most 80 characters.
            internal static string FolderName(string value)
            {
                string text = Regex.Replace(value ?? "", @"[<>:""/\\|?*\x00-\x1f]", "_").Trim().TrimEnd('.', ' ');
                if (text == "." || text == "..") text = "";
                return text.Length > 80 ? text.Substring(0, 80).TrimEnd('.', ' ') : text;
            }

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
                            var saved = FromJson(json);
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

            // Settings from JSON, laid over the defaults: settings saved before a setting existed get its default,
            // not false or 0. Null when the text isn't a JSON object.
            internal static ExportSettings FromJson(string json)
            {
                var serializer = Serializer();
                var saved = serializer.DeserializeObject(json) as Dictionary<string, object>;
                if (saved == null) return null;
                var merged = serializer.Deserialize<Dictionary<string, object>>(serializer.Serialize(Defaults()));
                foreach (var pair in saved) if (pair.Value != null) merged[pair.Key] = pair.Value;
                return serializer.ConvertToType<ExportSettings>(merged);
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
