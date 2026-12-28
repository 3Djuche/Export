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

namespace RRay.Export
{
    // The window's session: starting the window program, its messages to and from the add-in, and the list of
    // documents open in SolidWorks.
    public sealed partial class AddIn
    {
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
            // Where a scan has got to, for the background export's window (a big assembly takes minutes to read);
            // null when nothing is shown.
            public Action<string> ScanProgress;
            // Lightweight components the scan resolved to read them, with the state each was in. They stay resolved
            // while the window may still preview or export them, and go back when it's done (see RestoreLightweight).
            public readonly List<KeyValuePair<IComponent2, int>> Resolved = new List<KeyValuePair<IComponent2, int>>();
            // Documents a batch opened (by DocumentKey), which it closes again (Batch.cs).
            public readonly HashSet<string> BatchOpened = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly StringBuilder Errors = new StringBuilder();
            // Writes to the window come from SolidWorks' main thread and, during a background export, from the thread
            // reading the background program (Background.cs); one at a time.
            public readonly object InputLock = new object();
            // The export this window started in the background, which its Stop stops (Queue.cs).
            public string FollowingId;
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
            // True when the background worker exports standalone saved parts/drawings directly without opening the parent assembly.
            public bool DirectMode;
            // Shared across chunks in a background export job so ExportRecord and FileInfo stamps are reused once per job.
            internal ExportRecord SharedRecord;
            internal Dictionary<string, string> FileStampCache;
            // Precomputed source file lists per row key for Direct Mode (avoids needing the full assembly scan for SkipUnchanged stamps).
            internal Dictionary<string, List<string>> DirectSources;
            // Optional callback checked between file groups in background mode so ExportFiles can run in one pass
            // instead of tearing down/re-initializing every 12 parts, stopping cleanly if a restart is needed.
            internal Func<int, bool> ShouldStopAfterParts;
            // Number of distinct rows processed in the last ExportFiles call.
            internal int LastRowsProcessed;
            // Optional external PDM metadata (e.g. Revision, State, EcoNumber) supplied by RRay PDM for {pdm:*} tokens.
            internal Dictionary<string, string> ExternalMetadata;
            // Optional pre-resolved drawing index (model path -> drawing paths) supplied by RRay PDM.
            internal Dictionary<string, List<string>> DrawingMap;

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
                presets = PresetStore.Load(settings.TeamPresetsFolder),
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
            if (!settings.ExportInMySolidWorks)
            {
                // Pre-warm the background SolidWorks instance while the user chooses rows and formats.
                new System.Threading.Thread(() => StartWarmBackground()) { IsBackground = true, Name = "Auto Export pre-warm" }.Start();
            }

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
                            StopFollowed(current);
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
    }
}
