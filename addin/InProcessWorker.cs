using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RRay.Export
{
    // In-process background worker bridge: when RRay.Export.Worker.exe spawns a hidden background SLDWORKS.exe, it sets
    // RRAY_EXPORT_WORKER_PIPE. RRay.Export.dll loaded inside that SLDWORKS.exe skips UI menus and serves a Named Pipe
    // directly on SolidWorks' STA thread, executing OpenAndBind + ExportFiles at native in-process speed (0 cross-process
    // COM marshaling) while RRay.Export.Worker.exe remains the crash-isolated watchdog, window cloaker and queue supervisor.
    public sealed partial class AddIn
    {
        private const string InProcessPipeEnv = "RRAY_EXPORT_WORKER_PIPE";
        private const string InProcessLogSuffixEnv = "RRAY_EXPORT_LOG_SUFFIX";

        private volatile bool inProcessStop;
        private Thread inProcessServerThread;
        // Cached in-process Session across chunks of the same background job/document.
        private Session inProcessSession;
        private string inProcessOpenedDoc;

        private sealed class PipeExportRequest
        {
            public string Cmd { get; set; }
            public BackgroundJob Job { get; set; }
            public int[] Indices { get; set; }
            public int ProgressOffset { get; set; }
            public int ProgressTotal { get; set; }
            public string OpenMode { get; set; }   // "hybrid", "direct", "scan", "reuse"
            public string StopFile { get; set; }
            public int PartsSoFar { get; set; }
        }

        private sealed class PipeExportReply
        {
            public bool Ok { get; set; }
            public string Error { get; set; }
            public bool Faulted { get; set; }
            public bool Emptied { get; set; }
            public bool NeedRestart { get; set; }
            public int RowsProcessed { get; set; }
            public string OpenedDoc { get; set; }
            public List<string> Warnings { get; set; }
            public Dictionary<string, object>[] Results { get; set; }
            public Output[] ReplannedOutputs { get; set; }
            public string[][] ReplannedReport { get; set; }
        }

        private void StartInProcessPipeServer(string pipeName)
        {
            inProcessStop = false;
            inProcessServerThread = new Thread(() => RunInProcessPipeServer(pipeName)) {
                IsBackground = true, Name = "Auto Export in-process pipe"
            };
            inProcessServerThread.Start();
        }

        private void StopInProcessPipeServer()
        {
            inProcessStop = true;
        }

        private void RunInProcessPipeServer(string pipeName)
        {
            var serializer = Serializer();
            while (!inProcessStop)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    var wait = server.BeginWaitForConnection(null, null);
                    while (!wait.AsyncWaitHandle.WaitOne(250))
                        if (inProcessStop) { server.Dispose(); return; }
                    server.EndWaitForConnection(wait);

                    using (var reader = new StreamReader(server, Encoding.UTF8, false, 4096, true))
                    using (var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true })
                    {
                        var writeLock = new object();
                        Action<string> sendLine = line => {
                            lock (writeLock)
                            {
                                try { writer.WriteLine(line); } catch (Exception) { }
                            }
                        };
                        string reqLine = reader.ReadLine();
                        if (String.IsNullOrWhiteSpace(reqLine)) continue;
                        PipeExportRequest req = null;
                        try { req = serializer.Deserialize<PipeExportRequest>(reqLine); }
                        catch (Exception error)
                        {
                            sendLine(serializer.Serialize(new { type = "reply", ok = false, error = "Bad pipe request: " + error.Message }));
                            continue;
                        }
                        if (req == null || String.IsNullOrEmpty(req.Cmd))
                        {
                            sendLine(serializer.Serialize(new { type = "reply", ok = false, error = "Empty pipe command." }));
                            continue;
                        }
                        HandleInProcessCommand(req, sendLine);
                    }
                }
                catch (Exception)
                {
                    if (!inProcessStop) Thread.Sleep(100);
                }
                finally
                {
                    if (server != null) try { server.Dispose(); } catch (Exception) { }
                }
            }
        }

        private void HandleInProcessCommand(PipeExportRequest req, Action<string> sendLine)
        {
            var serializer = Serializer();
            if (req.Cmd == "ping")
            {
                sendLine(serializer.Serialize(new { type = "reply", ok = true }));
                return;
            }
            if (req.Cmd == "unload_addins" || req.Cmd == "unload_addins_keep_pdm")
            {
                bool keepPdm = req.Cmd == "unload_addins_keep_pdm";
                int unloaded = 0;
                RunOnSwThread(() => { unloaded = UnloadNonEssentialAddIns(app, keepPdm); });
                sendLine(serializer.Serialize(new { type = "reply", ok = true, unloaded }));
                return;
            }
            if (req.Cmd == "close_docs")
            {
                RunOnSwThread(() => {
                    try { app.CloseAllDocuments(true); } catch (Exception) { }
                    inProcessSession = null;
                    inProcessOpenedDoc = null;
                });
                sendLine(serializer.Serialize(new { type = "reply", ok = true }));
                return;
            }
            if (req.Cmd == "exit")
            {
                sendLine(serializer.Serialize(new { type = "reply", ok = true }));
                try
                {
                    dispatcher.BeginInvoke(new Action(() => {
                        try { app.CloseAllDocuments(true); app.ExitApp(); } catch (Exception) { }
                    }));
                }
                catch (Exception) { }
                return;
            }
            if (req.Cmd == "run_export")
            {
                var reply = ExecuteInProcessExport(req, sendLine);
                sendLine(serializer.Serialize(new { type = "reply", payload = reply }));
                return;
            }
            sendLine(serializer.Serialize(new { type = "reply", ok = false, error = "Unknown pipe command: " + req.Cmd }));
        }

        private void RunOnSwThread(Action action)
        {
            if (dispatcher == null || dispatcher.IsDisposed) throw new InvalidOperationException("SolidWorks dispatcher is unavailable.");
            Exception caught = null;
            dispatcher.Invoke(new Action(() => {
                try { action(); } catch (Exception error) { caught = error; }
            }));
            if (caught != null) throw caught;
        }

        private PipeExportReply ExecuteInProcessExport(PipeExportRequest req, Action<string> sendLine)
        {
            var reply = new PipeExportReply { Ok = true, Warnings = new List<string>() };
            var job = req.Job;
            if (job == null) { reply.Ok = false; reply.Error = "Missing job payload."; return reply; }
            var settings = (job.Settings ?? ExportSettings.Defaults()).Clean();
            var serializer = Serializer();
            var stopOver = new ManualResetEvent(false);

            var lineStream = new StreamWriter(new LineStream(line => {
                sendLine(line);
            }), new UTF8Encoding(false)) { AutoFlush = true };

            Session current = null;
            Thread stopWatcher = null;
            try
            {
                RunOnSwThread(() => {
                    bool reuse = req.OpenMode == "reuse" && inProcessSession != null &&
                        (inProcessSession.DirectMode || (inProcessSession.Document != null && IsOpen(inProcessSession.Document)));
                    if (!reuse)
                    {
                        inProcessSession = new Session { StopIfDocumentCloses = true };
                        inProcessOpenedDoc = null;
                    }
                    current = inProcessSession;
                    current.Input = lineStream;
                    current.ProgressOffset = req.ProgressOffset;
                    current.ProgressTotal = req.ProgressTotal;
                    current.Cancel = false;
                    current.SolidWorksFaulted = false;
                    current.Warnings.Clear();
                    current.SharedRecord = ExportRecord.Load();
                    current.FileStampCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    current.ExternalMetadata = job.PdmMetadata;
                    current.DrawingMap = job.DrawingMap;

                    if (!String.IsNullOrEmpty(req.StopFile))
                    {
                        stopWatcher = new Thread(() => {
                            while (!stopOver.WaitOne(400))
                                if (File.Exists(req.StopFile)) { current.Cancel = true; break; }
                        }) { IsBackground = true, Name = "Auto Export in-process stop watcher" };
                        stopWatcher.Start();
                    }

                    if (!reuse)
                    {
                        if (req.OpenMode == "hybrid")
                        {
                            sendLine(serializer.Serialize(new { type = "status", text = "Opening " + Path.GetFileName(job.Document) + " (in-process, skipping scan)..." }));
                            OpenAndBind(current, job);
                            inProcessOpenedDoc = job.Document;
                        }
                        else if (req.OpenMode == "direct")
                        {
                            sendLine(serializer.Serialize(new { type = "status", text = "Preparing files directly (in-process)..." }));
                            PrepareDirect(current, job);
                        }
                        else
                        {
                            current.DirectMode = false;
                            current.DirectSources = null;
                            sendLine(serializer.Serialize(new { type = "status", text = "Opening " + Path.GetFileName(job.Document) + " (in-process)..." }));
                            OpenAndScan(current, job, settings);
                            inProcessOpenedDoc = job.Document;
                        }
                        if (job.Replan)
                        {
                            string[][] plannedReport;
                            var plannedOutputs = PlanOutputs(current, settings, job.Build, job.IncludeDrawings, out plannedReport);
                            reply.ReplannedOutputs = plannedOutputs;
                            reply.ReplannedReport = plannedReport;
                            job.Outputs = plannedOutputs;
                            req.Indices = Enumerable.Range(0, plannedOutputs.Length).ToArray();
                            current.ProgressTotal = plannedOutputs.Length;
                        }
                    }

                    var allOutputs = job.Outputs ?? new Output[0];
                    var indices = req.Indices ?? new int[0];
                    var chunkOutputs = new List<Output>();
                    var mappedIndices = new List<int>();
                    reply.Results = new Dictionary<string, object>[indices.Length];
                    for (int k = 0; k < indices.Length; k++)
                    {
                        int idx = indices[k];
                        if (idx < 0 || idx >= allOutputs.Length) continue;
                        var wanted = allOutputs[idx];
                        bool exists = wanted.Kind == "drawing" ? current.Drawings.ContainsKey(wanted.Row ?? "") : current.Rows.ContainsKey(wanted.Row ?? "");
                        if (!exists)
                        {
                            reply.Results[k] = Result("failed", wanted.File ?? "",
                                "The background SolidWorks didn't find this in " + Path.GetFileName(job.Document ?? "") + " (was it changed since the scan?). Scan it again and export.");
                            continue;
                        }
                        chunkOutputs.Add(wanted);
                        mappedIndices.Add(k);
                    }

                    if (chunkOutputs.Count > 0 && !current.Cancel)
                    {
                        var partSettings = settings.Clean();
                        partSettings.ExportReport = false;
                        partSettings.ExportManifest = false;
                        partSettings.ExportZip = false;
                        partSettings.CombinePdf = false;
                        partSettings.OpenFolder = false;
                        var selfProc = Process.GetCurrentProcess();
                        current.ShouldStopAfterParts = processed => {
                            if (processed % CheckMemoryEveryParts != 0) return false;
                            if (NeedsRestart(selfProc, req.PartsSoFar + processed))
                            {
                                reply.NeedRestart = true;
                                return true;
                            }
                            return false;
                        };
                        current.LastResults = null;
                        try { Export(current, chunkOutputs.ToArray(), partSettings, job.Build, null); }
                        catch (Exception error) { ExportLog.Note("The in-process export stopped: " + error.Message); }
                        current.ShouldStopAfterParts = null;

                        var partResults = current.LastResults ?? new Dictionary<string, object>[chunkOutputs.Count];
                        for (int m = 0; m < mappedIndices.Count && m < partResults.Length; m++)
                            reply.Results[mappedIndices[m]] = partResults[m];
                        reply.RowsProcessed = current.LastRowsProcessed;
                    }

                    try { if (current.SharedRecord != null) current.SharedRecord.Save(); } catch (Exception) { }
                    current.SharedRecord = null;
                    current.FileStampCache = null;
                    reply.Faulted = current.SolidWorksFaulted;
                    reply.Emptied = !current.DirectMode && current.Document != null && !IsOpen(current.Document);
                    reply.OpenedDoc = inProcessOpenedDoc;
                    if (current.Warnings.Count > 0) reply.Warnings.AddRange(current.Warnings);
                });
            }
            catch (Exception error)
            {
                reply.Ok = false;
                reply.Error = error.Message;
                if (SolidWorksGone(error.Message)) reply.Faulted = true;
            }
            finally
            {
                stopOver.Set();
                ExportLog.FlushAndClose();
            }
            return reply;
        }

        // Unloads heavy non-essential add-ins inside the background SolidWorks session only (does not modify registry)
        // to cut per-document Open/Close/Rebuild/SaveAs event hook overhead and RAM usage.
        private static readonly string[] HeavyAddInKeywords = {
            "Simulation", "Flow Simulation", "Motion", "Routing", "Toolbox", "PhotoView", "Visualize",
            "Composer", "CircuitWorks", "Plastics", "SOLIDWORKS CAM", "Electrical", "ScanTo3D",
            "Autotrace", "FeatureWorks", "TolAnalyst", "Inspection", "MBD", "PDM", "Auto Cut List", "SheetMetalCutList"
        };

        internal static bool ShouldUnloadBackgroundAddIn(string title, bool keepPdm)
        {
            if (String.IsNullOrEmpty(title)) return false;
            if (keepPdm && title.IndexOf("PDM", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return HeavyAddInKeywords.Any(kw => title.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        internal static int UnloadNonEssentialAddIns(ISldWorks solidWorks, bool keepPdm = false)
        {
            if (solidWorks == null) return 0;
            string ownGuid = typeof(AddIn).GUID.ToString("B");
            int unloaded = 0;
            try
            {
                using (var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\SOLIDWORKS\AddIns"))
                {
                    if (root == null) return 0;
                    foreach (var guid in root.GetSubKeyNames())
                    {
                        if (String.Equals(guid, ownGuid, StringComparison.OrdinalIgnoreCase)) continue;
                        string title = "";
                        try
                        {
                            using (var sub = root.OpenSubKey(guid))
                                title = sub == null ? "" : (sub.GetValue("Title") as string ?? "");
                        }
                        catch (Exception) { continue; }
                        if (!ShouldUnloadBackgroundAddIn(title, keepPdm)) continue;
                        string dllPath = ResolveComServerDll(guid);
                        if (String.IsNullOrEmpty(dllPath)) continue;
                        try
                        {
                            int rc = solidWorks.UnloadAddIn(dllPath);
                            if (rc == 0) unloaded++;
                        }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
            if (unloaded > 0) ExportLog.Note("  unloaded " + unloaded + " non-essential background add-in(s)" + (keepPdm ? " (kept PDM)" : ""));
            return unloaded;
        }

        private static string ResolveComServerDll(string clsid)
        {
            try
            {
                using (var key = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + clsid + @"\InprocServer32"))
                {
                    if (key == null) return null;
                    string path = key.GetValue("") as string;
                    if (!String.IsNullOrEmpty(path) && !path.EndsWith("mscoree.dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                        return path;
                    string codebase = key.GetValue("CodeBase") as string;
                    if (!String.IsNullOrEmpty(codebase))
                    {
                        Uri uri;
                        if (Uri.TryCreate(codebase, UriKind.Absolute, out uri) && uri.IsFile && File.Exists(uri.LocalPath))
                            return uri.LocalPath;
                    }
                }
            }
            catch (Exception) { }
            return null;
        }

        // ---- Client helpers (called by RRay.Export.Worker.exe to talk to the in-process pipe) ----

        private string backgroundPipeName;

        private static bool PingInProcessPipe(string pipeName, int timeoutMs)
        {
            if (String.IsNullOrEmpty(pipeName)) return false;
            try
            {
                using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
                {
                    client.Connect(timeoutMs);
                    using (var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
                    using (var reader = new StreamReader(client, Encoding.UTF8, false, 1024, true))
                    {
                        writer.WriteLine("{\"Cmd\":\"ping\"}");
                        string line = reader.ReadLine();
                        return !String.IsNullOrEmpty(line) && line.IndexOf("\"ok\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }
            }
            catch (Exception) { return false; }
        }

        private static bool SendSimplePipeCommand(string pipeName, string cmd, int timeoutMs = 15000)
        {
            if (String.IsNullOrEmpty(pipeName)) return false;
            try
            {
                using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
                {
                    client.Connect(timeoutMs);
                    using (var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
                    using (var reader = new StreamReader(client, Encoding.UTF8, false, 1024, true))
                    {
                        writer.WriteLine("{\"Cmd\":\"" + cmd + "\"}");
                        string line = reader.ReadLine();
                        return !String.IsNullOrEmpty(line);
                    }
                }
            }
            catch (Exception) { return false; }
        }

        private static PipeExportReply SendInProcessExport(string pipeName, PipeExportRequest req, Action<object> say, Action<string> status)
        {
            var serializer = Serializer();
            using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
            {
                client.Connect(15000);
                using (var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, true) { AutoFlush = true })
                using (var reader = new StreamReader(client, Encoding.UTF8, false, 4096, true))
                {
                    writer.WriteLine(serializer.Serialize(req));
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (String.IsNullOrWhiteSpace(line)) continue;
                        var envelope = serializer.Deserialize<Dictionary<string, object>>(line);
                        if (envelope == null) continue;
                        object typeObj;
                        string type = envelope.TryGetValue("type", out typeObj) ? typeObj as string : null;
                        if (type == "reply")
                        {
                            object payloadObj;
                            if (envelope.TryGetValue("payload", out payloadObj) && payloadObj != null)
                                return serializer.ConvertToType<PipeExportReply>(payloadObj);
                            object errObj;
                            return new PipeExportReply {
                                Ok = false,
                                Error = envelope.TryGetValue("error", out errObj) ? errObj as string : "In-process worker returned an error."
                            };
                        }
                        if (type == "status")
                        {
                            object textObj;
                            if (status != null && envelope.TryGetValue("text", out textObj) && textObj is string)
                                status((string)textObj);
                            continue;
                        }
                        // Streamed progress message from ExportFiles().
                        if (say != null) say(envelope);
                    }
                }
            }
            return new PipeExportReply { Ok = false, Faulted = true, Error = "The in-process SolidWorks pipe closed unexpectedly." };
        }
    }
}
