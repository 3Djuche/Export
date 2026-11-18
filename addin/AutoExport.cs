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
                flatFormats = new[] { new { key = "dxf", name = "DXF", extension = ".dxf" }, new { key = "dwg", name = "DWG", extension = ".dwg" } },
                dxfVersions = DxfVersions.Select(version => new { key = version.Key, name = version.Value }),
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
                        Reply(current, Preview(current, message.RowKey));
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

        private object BrowseFolder(Session current, string start)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog {
                Description = "Choose the folder to export to", ShowNewFolderButton = true
            })
            {
                if (!String.IsNullOrEmpty(start) && Directory.Exists(start)) dialog.SelectedPath = start;
                var window = current.Window();
                var result = window == IntPtr.Zero ? dialog.ShowDialog() : dialog.ShowDialog(new OwnerWindow(window));
                return new { type = "folder", path = result == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : "" };
            }
        }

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
        // document uses. Sheet-metal parts also list their flat patterns (one per sheet-metal cut-list item).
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
            public string Problem = "";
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
            current.Previews.Clear();
            return new {
                type = "scan", ok, message, document = "", documentTitle = "", documentFolder = "", documentKind = "",
                documents = OpenDocuments(), rows = new object[0]
            };
        }

        private object Scan(Session current, IModelDoc2 document, ExportSettings settings)
        {
            current.Document = document;
            current.DocumentTitle = document.GetTitle();
            current.Rows.Clear();
            current.Previews.Clear();
            var rows = new List<Row>();
            int resolved = 0;
            if (document is IAssemblyDoc) rows = ScanAssembly(current, document, settings, out resolved);
            else rows = ScanPart(current, document, settings);
            foreach (var row in rows) current.Rows[row.Key] = row;

            int parts = rows.Count(row => row.Kind == "part"), assemblies = rows.Count(row => row.Kind == "assembly");
            int flats = rows.Sum(row => row.Flats.Count);
            string summary = document is IAssemblyDoc
                ? "Found " + Plural(parts, "unique part") + (assemblies > 1 ? " and " + Plural(assemblies - 1, "sub-assembly", "sub-assemblies") : "") +
                  (flats > 0 ? ", with " + Plural(flats, "flat pattern") : "") + " in " + current.DocumentTitle + "."
                : "Loaded " + current.DocumentTitle + (rows.Count > 1 ? " (" + Plural(rows.Count, "configuration") + ")" : "") +
                  (flats > 0 ? ", with " + Plural(flats, "flat pattern") : "") + ".";
            if (resolved > 0) summary += " " + Plural(resolved, "lightweight component was", "lightweight components were") + " resolved to read them.";

            string path = SafePath(document);
            return new {
                type = "scan", ok = true, message = summary, document = DocumentKey(document), documentTitle = current.DocumentTitle,
                documentFolder = path.Length > 0 ? System.IO.Path.GetDirectoryName(path) : "",
                documentKind = document is IAssemblyDoc ? "assembly" : "part",
                documents = OpenDocuments(), rows = rows.Select(RowJson).ToList()
            };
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
                excluded = row.Excluded, isVirtual = row.Virtual, sheetBodies = row.SheetBodies, material = row.Material,
                properties = row.Properties, problem = row.Problem,
                flats = row.Flats.Select(flat => new { item = flat.Item, bodies = flat.Bodies, properties = flat.Properties }).ToList()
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
                if (isAssembly && !settings.IncludeSubassemblies) continue;

                string path = SafeComponentPath(component, model);
                string configuration = component.ReferencedConfiguration ?? "";
                string key = RowKey(path, model.GetTitle(), configuration);
                Row row;
                if (byKey.TryGetValue(key, out row))
                {
                    row.Quantity++;
                    row.Excluded = row.Excluded && isExcluded;
                    continue;
                }
                row = NewRow(model, configuration, ConfigurationNames(model).Count);
                row.Path = path;
                row.Key = key;
                row.Name = FileStem(path.Length > 0 ? path : model.GetTitle());
                row.Quantity = 1;
                row.Excluded = isExcluded;
                try { row.Virtual = component.IsVirtual; } catch (COMException) { }
                try { row.Toolbox = model.Extension.ToolboxPartType != 0; } catch (COMException) { }
                if (!isAssembly)
                {
                    try
                    {
                        object bodyInfo;
                        row.SheetBodies = SheetBodies(component.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo) as object[]);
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

        // A component's model, read in the configuration the assembly uses. Only sheet-metal parts need that
        // configuration active (their cut list is read from the model); SolidWorks is switched back afterward.
        private void ReadComponentDetails(Session current, Row row, IModelDoc2 model)
        {
            ReadProperties(row, model);
            if (row.SheetBodies == 0) return;
            string active = ActiveConfiguration(model);
            if (!Activate(model, row.Configuration))
                throw new InvalidOperationException("SolidWorks couldn't switch " + row.Title + " to configuration " + row.Configuration +
                    " to read its flat patterns.");
            try { row.Flats = ReadFlats(model, row.SheetBodies); }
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
            if (row.SheetBodies > 0) row.Flats = ReadFlats(model, row.SheetBodies);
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

        private sealed class CutListItem
        {
            public IFeature Feature;
            public object[] Bodies;
        }

        // Cut-list items with sheet-metal bodies, in tree order. The cut list is updated first if it has never been.
        private static List<CutListItem> SheetMetalItems(IModelDoc2 model)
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
                    if (bodies == null || SheetBodies(bodies) == 0) continue;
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
            string image = "";
            if (key != null && current.Rows.TryGetValue(key, out row) && !row.Virtual && File.Exists(row.Path))
            {
                string bitmap = Path.Combine(Path.GetTempPath(), "auto-export-preview-" + Guid.NewGuid().ToString("N") + ".bmp");
                try
                {
                    if (app.GetPreviewBitmapFile(row.Path, row.Configuration, bitmap) && File.Exists(bitmap))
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
            SwitchBack(current, prepared.Model, prepared.Configuration);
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
            bool anyFlat = outputs.Any(output => output.Kind == "flat");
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
                    current.Rows.TryGetValue(group.Key, out row);
                    Prepared prepared = null;
                    string problem = row == null ? "This row is no longer in the scan. Click Refresh and try again." : null;
                    try
                    {
                        if (problem == null && !current.Cancel) prepared = Prepare(row);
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
                                    string target = ValidateOutput(output, row);
                                    bool skip;
                                    target = ResolveConflict(target, settings.Conflict, out skip);
                                    if (skip) results[entry.index] = Result("skipped", target, "Already exists.");
                                    else
                                    {
                                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                                        if (output.Kind == "flat") WriteFlat(prepared.Model, row, output.Item, target, settings.FlatOptions);
                                        else WriteModel(prepared.Model, target);
                                        results[entry.index] = Result("ok", target, "");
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
            if (output.Kind == "flat")
            {
                if (output.Format != "dxf" && output.Format != "dwg") throw new InvalidOperationException("Unknown flat-pattern format " + output.Format + ".");
                expected = "." + output.Format;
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

        // One flat pattern, straight from the part (no drawing). In a part with several bodies, the cut-list item's
        // first body is selected so SolidWorks exports that body's flat pattern.
        private static void WriteFlat(IModelDoc2 model, Row row, string item, string file, int options)
        {
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat pattern.");
            var items = SheetMetalItems(model);
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (items.Count == 0 && SheetBodies(bodies) == 0)
                throw new InvalidOperationException(row.Title + " [" + row.Configuration + "] has no sheet-metal bodies.");
            IBody2 body = null;
            if (!String.IsNullOrEmpty(item))
            {
                var match = items.FirstOrDefault(candidate => candidate.Feature.Name == item);
                if (match == null) throw new InvalidOperationException("Cut-list item " + item + " is no longer in " + row.Title + ". Click Refresh.");
                body = match.Bodies.OfType<IBody2>().FirstOrDefault(candidate => candidate.IsSheetMetal());
            }
            else if (bodies != null && bodies.Length > 1)
                body = bodies.OfType<IBody2>().FirstOrDefault(candidate => candidate.IsSheetMetal());

            model.ClearSelection2(true);
            try
            {
                if (body != null && bodies != null && bodies.Length > 1 && !body.Select2(false, null))
                    throw new InvalidOperationException("SolidWorks couldn't select the body of " + (item ?? row.Title) + " to flatten it.");
                int sheetOptions = FlatGeometry | (options & FlatOptionMask);
                bool ok = part.ExportToDWG2(file, SafePath(model), ExportSheetMetal, true, null, false, false, sheetOptions, null);
                if (!ok || !File.Exists(file))
                    throw new InvalidOperationException("SolidWorks couldn't export the flat pattern" + (String.IsNullOrEmpty(item) ? "" : " of " + item) + ".");
            }
            finally { model.ClearSelection2(true); }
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
            // Auto Cut List's settings, whose theme and font a first run starts from, so the two windows match.
            private const string CutListKey = @"Software\SheetMetalCutList\Settings\sheet";
            private static readonly string[] Themes = { "white", "offwhite", "gray", "black" };

            // Formats to export, by key, comma-separated ("step,stl").
            public string Formats { get; set; }
            // "none", "dxf" or "dwg".
            public string FlatFormat { get; set; }
            public string NameTemplate { get; set; }
            public string FlatNameTemplate { get; set; }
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
            public string Theme { get; set; }
            public string Font { get; set; }

            public static ExportSettings Defaults()
            {
                return new ExportSettings {
                    Formats = "step", FlatFormat = "dxf", NameTemplate = "{name}", FlatNameTemplate = "{name}_{item}",
                    OutputLocation = "document", OutputFolder = "", Subfolder = "Exports", FolderPerFormat = true,
                    FlatGrouping = "none", Conflict = "replace", StepAP = 214, DxfVersion = "R2000",
                    FlatOptions = FlatGeometry | FlatBendLines, UncheckToolbox = true, UncheckExcluded = true,
                    IncludeSubassemblies = true, AllConfigurations = false, OpenFolder = false, Theme = "white", Font = "Segoe UI"
                };
            }

            // Every value checked, anything missing or unknown replaced by its default.
            public ExportSettings Clean()
            {
                var defaults = Defaults();
                var known = AddIn.Formats.Select(format => format.Key).ToList();
                var formats = (Formats ?? "").Split(',').Select(key => key.Trim()).Where(known.Contains).Distinct();
                return new ExportSettings {
                    Formats = String.Join(",", formats),
                    FlatFormat = OneOf(FlatFormat, defaults.FlatFormat, "none", "dxf", "dwg"),
                    NameTemplate = Text(NameTemplate, defaults.NameTemplate),
                    FlatNameTemplate = Text(FlatNameTemplate, defaults.FlatNameTemplate),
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
                    Font = SafeFont(Font)
                };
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
                    }
                }
                return settings;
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
