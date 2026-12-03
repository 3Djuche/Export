using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace AutoExport
{
    // Export in background: the window's export, run by a program of its own (AutoExport.Worker.exe) in a SolidWorks
    // it starts out of sight, so the user's SolidWorks stays free, and a crash of that SolidWorks costs no more than the
    // file it was writing. The background program:
    //   - starts SolidWorks hidden, opens the scanned document (as saved on disk) in the same configuration, and scans
    //     it as the window did, so the window's files find the same rows;
    //   - exports the files a few parts at a time, each part's files in one go, as the add-in does;
    //   - starts a fresh SolidWorks after every PartsPerSolidWorks parts, and after a crash (or when SolidWorks has done
    //     nothing for StuckAfter), carrying on from the file it was on; a file that SolidWorks crashes on twice is
    //     marked failed and left;
    //   - writes the report and zip once, at the end, over all the files.
    // It talks to the add-in in JSON lines: progress on its standard output, as the add-in's own pushes, and the
    // export's answer last; "stop" on its standard input stops it after the file being written.
    public sealed partial class AddIn
    {
        private const string WorkerExe = "AutoExport.Worker.exe";
        // A fresh SolidWorks after this many parts: a long run in one SolidWorks is what has crashed it.
        private const int PartsPerSolidWorks = 12;
        // A SolidWorks that hasn't logged a step for this long is taken as stuck, closed, and started again.
        private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);

        private sealed class BackgroundJob
        {
            public string SolidWorks { get; set; }
            public string Document { get; set; }
            public string Configuration { get; set; }
            public ExportSettings Settings { get; set; }
            public Output[] Outputs { get; set; }
            public int Build { get; set; }
            public string[][] Report { get; set; }
            // Overnight jobs (Overnight.cs): the document's title, and when the job was added.
            public string Title { get; set; }
            public string Queued { get; set; }
        }

        // ---------------------------------------------------------------------------------------------------------
        // In the add-in: starting the background program and passing on what it says
        // ---------------------------------------------------------------------------------------------------------

        private void ExportInBackground(Session current, Request message, ExportSettings settings)
        {
            if (current.Worker != null && !current.Worker.HasExited)
                throw new InvalidOperationException("A background export is already running.");
            var job = MakeJob(current, message, settings);
            string folder = Path.Combine(AppDataFolder(), "jobs");
            Directory.CreateDirectory(folder);
            foreach (var old in Directory.GetFiles(folder, "job-*.json").Where(file => File.GetLastWriteTime(file) < DateTime.Now.AddDays(-7)))
                try { File.Delete(old); } catch (Exception) { }
            string jobFile = Path.Combine(folder, "job-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json");
            File.WriteAllText(jobFile, Serializer().Serialize(job), new UTF8Encoding(false));

            string executable = WorkerPath();
            var process = new Process {
                StartInfo = new ProcessStartInfo(executable, "\"" + jobFile + "\"") {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(executable)
                }
            };
            process.Start();
            current.Worker = process;
            current.Cancel = false;
            int requestId = current.RequestId;
            var reader = new Thread(() => {
                bool answered = false;
                try
                {
                    string line;
                    while ((line = process.StandardOutput.ReadLine()) != null)
                    {
                        if (line.Trim().Length == 0) continue;
                        // The export's answer ends it; anything else is progress, passed on as it is.
                        if (Regex.IsMatch(line, "^\\s*\\{\\s*\"type\"\\s*:\\s*\"(exported|error)\""))
                        {
                            ReplyTo(current, requestId, line);
                            answered = true;
                        }
                        else lock (current.InputLock) current.Input.WriteLine(line);
                    }
                }
                catch (Exception) { }
                try { process.WaitForExit(10000); } catch (Exception) { }
                if (!answered)
                    ReplyTo(current, requestId, Serializer().Serialize(new {
                        type = "error", message = "The background export stopped before it finished. The files it wrote are in place; " +
                            "%LOCALAPPDATA%\\AutoExport\\export.log says where it stopped." }));
                current.Worker = null;
            }) { IsBackground = true, Name = "Auto Export background reader" };
            reader.Start();
        }

        // The job for the window's export request, after checking a background SolidWorks can do it: the document
        // and the parts it exports are saved (it reads them from disk).
        private BackgroundJob MakeJob(Session current, Request message, ExportSettings settings)
        {
            var outputs = message.Outputs ?? new Output[0];
            if (outputs.Length == 0) throw new InvalidOperationException("Nothing to export. Check some rows and choose a format.");
            if (current.Document == null || !IsOpen(current.Document))
                throw new InvalidOperationException("The scanned document is no longer open. Choose one and try again.");
            string document = SafePath(current.Document);
            if (String.IsNullOrEmpty(document) || !File.Exists(document))
                throw new InvalidOperationException(current.DocumentTitle + " hasn't been saved, so a background SolidWorks can't open it. Save it, or export without the background.");

            // The background SolidWorks reads the files as saved: unsaved changes wouldn't be in what it exports.
            var unsaved = new List<string>();
            Action<IModelDoc2> check = model => {
                try { if (model != null && model.GetSaveFlag() && !unsaved.Contains(model.GetTitle())) unsaved.Add(model.GetTitle()); }
                catch (Exception) { }
            };
            check(current.Document);
            foreach (var output in outputs)
            {
                Row row;
                if (output.Row != null && current.Rows.TryGetValue(output.Row, out row)) check(row.Model);
            }
            // Parts whose cut list the scan itself updated count as changed only by the scan.
            unsaved.RemoveAll(title => CutListsBuilt.Contains(title));
            if (unsaved.Count > 0)
                throw new InvalidOperationException("Save " + (unsaved.Count == 1 ? unsaved[0] : unsaved.Count + " documents (" +
                    String.Join(", ", unsaved.Take(5)) + (unsaved.Count > 5 ? ", ..." : "") + ")") +
                    " first: the background SolidWorks exports the files as they're saved on disk.");

            var job = new BackgroundJob {
                SolidWorks = SolidWorksProgram(app.GetExecutablePath()), Document = document, Configuration = ActiveConfiguration(current.Document),
                Settings = settings, Outputs = outputs, Build = Math.Max(1, Math.Min(100000, message.BuildQuantity)), Report = message.Report,
                Title = current.DocumentTitle, Queued = DateTime.Now.ToString("s", CultureInfo.InvariantCulture)
            };
            return job;
        }

        private static string AppDataFolder()
        {
            return Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "AutoExport");
        }

        private static string WorkerPath()
        {
            string executable = Path.Combine(Path.GetDirectoryName(typeof(AddIn).Assembly.Location), WorkerExe);
            if (!File.Exists(executable))
                throw new InvalidOperationException("The background export program (" + WorkerExe + ") is missing. Run the setup program again.");
            return executable;
        }

        // The answer to request `id`, written when the background program gives it (from the reader thread).
        private static void ReplyTo(Session current, int id, string json)
        {
            try
            {
                json = json.Trim();
                if (id > 0 && json.StartsWith("{"))
                    json = "{\"requestId\":" + id.ToString(CultureInfo.InvariantCulture) + "," + json.Substring(1);
                lock (current.InputLock) current.Input.WriteLine(json);
            }
            catch (Exception) { }
        }

        // Asks the background program to stop after the file being written (from the window reader thread).
        private static void StopWorker(Session current)
        {
            var worker = current.Worker;
            if (worker == null) return;
            try { if (!worker.HasExited) worker.StandardInput.WriteLine("stop"); } catch (Exception) { }
        }

        // ---------------------------------------------------------------------------------------------------------
        // In the background program
        // ---------------------------------------------------------------------------------------------------------

        // The background program's work: called by AutoExport.Worker.exe with the job file. Returns its exit code.
        public static int RunInBackground(string jobFile)
        {
            var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            var serializer = Serializer();
            Action<object> say = message => { try { output.WriteLine(serializer.Serialize(message)); } catch (Exception) { } };
            BackgroundJob job;
            try { job = serializer.Deserialize<BackgroundJob>(File.ReadAllText(jobFile)); }
            catch (Exception error) { say(new { type = "error", message = "The background export couldn't read its job: " + error.Message }); return 2; }
            // SolidWorks turns calls away while it's busy (loading, rebuilding); the filter has them tried again.
            try { IOleMessageFilter previous; CoRegisterMessageFilter(new RetryFilter(), out previous); }
            catch (Exception) { }
            try
            {
                output.WriteLine(new AddIn().RunJob(job, output, say, true));
                return 0;
            }
            catch (Exception error)
            {
                ExportLog.Note("The background export stopped: " + error);
                say(new { type = "error", message = "The background export stopped: " + error.Message });
                return 1;
            }
        }

        // Runs one job and returns its answer (JSON, as the add-in's export answer). `stoppable`: "stop" on standard
        // input stops it (the window's Stop; overnight jobs have no window).
        private string RunJob(BackgroundJob job, StreamWriter output, Action<object> say, bool stoppable)
        {
            // Set when the job is over, ending its heartbeat and watchdog.
            var over = new ManualResetEvent(false);
            var settings = (job.Settings ?? ExportSettings.Defaults()).Clean();
            var outputs = job.Outputs ?? new Output[0];
            var results = new Dictionary<string, object>[outputs.Length];
            var crashes = new int[outputs.Length];
            var clock = Stopwatch.StartNew();
            var current = new Session { Input = output, ProgressTotal = outputs.Length, StopIfDocumentCloses = true };
            // What the background export is doing, said again every few seconds while nothing else is said (starting
            // SolidWorks and opening an assembly take minutes), so the window knows it's still going.
            string doing = null;
            var lastSaid = Stopwatch.StartNew();
            Action<string> status = text => {
                ExportLog.Note(text);
                doing = text;
                lock (current.InputLock) { say(new { type = "progress", push = true, done = results.Count(result => result != null), total = outputs.Length, text }); lastSaid.Restart(); }
            };
            new Thread(() => {
                while (!over.WaitOne(5000))
                {
                    if (doing == null || lastSaid.Elapsed < TimeSpan.FromSeconds(10)) continue;
                    lock (current.InputLock) { say(new { type = "progress", push = true, done = results.Count(result => result != null), total = outputs.Length, text = doing }); lastSaid.Restart(); }
                }
            }) { IsBackground = true, Name = "Auto Export heartbeat" }.Start();

            // "stop" from the add-in stops the export after the file being written.
            if (stoppable) new Thread(() => {
                try
                {
                    string line;
                    while ((line = Console.In.ReadLine()) != null)
                        if (line.Trim() == "stop") current.Cancel = true;
                }
                catch (Exception) { }
            }) { IsBackground = true, Name = "Auto Export stop reader" }.Start();

            ExportLog.Start("Background export of " + outputs.Length + " files from " + job.Document + " [" + job.Configuration + "]");
            // Each output is identified by its index; the ones still to do, in the window's order.
            var pending = Enumerable.Range(0, outputs.Length).ToList();
            Process solidWorks = null;
            var watchdog = new Thread(() => {
                while (!over.WaitOne(30000))
                {
                    var running = solidWorks;
                    if (running != null && DateTime.Now - ExportLog.LastActivity > StuckAfter)
                    {
                        ExportLog.Note("SolidWorks has done nothing for " + StuckAfter.TotalMinutes + " minutes; closing it to start again.");
                        try { if (!running.HasExited) running.Kill(); } catch (Exception) { }
                    }
                }
            }) { IsBackground = true, Name = "Auto Export watchdog" };
            watchdog.Start();

            // SolidWorks hidden (Visible false) still showed a document's window on the user's screen once, and
            // closing it, thinking it a stray copy, emptied the background session. Any window of its that shows is
            // hidden again at once (and noted in the log).
            new Thread(() => {
                var noted = new HashSet<IntPtr>();
                while (!over.WaitOne(250))
                {
                    var running = solidWorks;
                    if (running == null) continue;
                    try { HideWindows(running.Id, noted); }
                    catch (Exception) { return; }   // not on Windows (the tests)
                }
            }) { IsBackground = true, Name = "Auto Export window hider" }.Start();
            int starts = 0;
            try
            {
                while (pending.Count > 0 && !current.Cancel)
                {
                    if (solidWorks == null || solidWorks.HasExited)
                    {
                        if (++starts > 2 + outputs.Length / PartsPerSolidWorks * 2 + 4)
                            throw new InvalidOperationException("SolidWorks had to be started again too many times.");
                        status(starts == 1 ? "Starting SolidWorks in the background..." : "Starting SolidWorks again in the background, to carry on...");
                        solidWorks = StartSolidWorks(job.SolidWorks);
                        status("Opening " + Path.GetFileName(job.Document) + " and reading it, as the window did...");
                        OpenAndScan(current, job, settings);
                    }

                    // The next few parts' files (each part's files together, as the add-in exports them).
                    var rowsInChunk = new List<string>();
                    var chunk = new List<int>();
                    foreach (int index in pending)
                    {
                        string row = outputs[index].Row ?? "";
                        if (!rowsInChunk.Contains(row))
                        {
                            if (rowsInChunk.Count >= PartsPerSolidWorks) continue;
                            rowsInChunk.Add(row);
                        }
                        chunk.Add(index);
                    }
                    // Files of rows the background scan didn't find are skipped with why.
                    foreach (int index in chunk.ToList())
                    {
                        var wanted = outputs[index];
                        if (wanted.Kind == "drawing" ? current.Drawings.ContainsKey(wanted.Row ?? "") : current.Rows.ContainsKey(wanted.Row ?? "")) continue;
                        results[index] = Result("failed", wanted.File, "The background SolidWorks didn't find this in " + Path.GetFileName(job.Document) +
                            " (was it changed since the scan?). Export it without the background.");
                        chunk.Remove(index);
                        pending.Remove(index);
                    }
                    if (chunk.Count == 0) continue;

                    doing = null;
                    current.ProgressOffset = results.Count(result => result != null);
                    current.LastResults = null;
                    var partSettings = settings.Clean();
                    partSettings.ExportReport = false;
                    partSettings.ExportZip = false;
                    partSettings.OpenFolder = false;
                    current.SolidWorksFaulted = false;
                    try { Export(current, chunk.Select(index => outputs[index]).ToArray(), partSettings, job.Build, null); }
                    catch (Exception error) { ExportLog.Note("The export stopped: " + error.Message); }

                    // Gone, not answering, or still running with the assembly no longer open in it (it was found
                    // emptied once, partway through an overnight run): any of these starts a fresh SolidWorks.
                    bool exited = solidWorks.HasExited, answers = !exited && Responds(app);
                    bool emptied = answers && !IsOpen(current.Document);
                    bool faulted = answers && !emptied && current.SolidWorksFaulted;
                    bool crashed = exited || !answers || emptied || faulted;
                    if (emptied) ExportLog.Note("SolidWorks is still running but the assembly is no longer open in it.");
                    var partResults = current.LastResults ?? new Dictionary<string, object>[chunk.Count];
                    bool first = true;
                    for (int k = 0; k < chunk.Count; k++)
                    {
                        int index = chunk[k];
                        var result = partResults[k];
                        string state = result == null ? null : (string)result["status"];
                        if (state == "ok" || state == "skipped" || (state == "failed" && !crashed))
                        {
                            results[index] = result;
                            pending.Remove(index);
                            continue;
                        }
                        if (!crashed) continue;   // not reached (stopped)
                        // The first file not done when SolidWorks went down is the one it went down on.
                        if (first && ++crashes[index] >= 2)
                        {
                            results[index] = Result("failed", outputs[index].File, "SolidWorks failed twice while writing this file, so it was left.");
                            pending.Remove(index);
                        }
                        first = false;
                    }
                    if (crashed)
                    {
                        status(emptied ? "SolidWorks closed the assembly partway; starting it again to carry on from the next file..." :
                            faulted ? "SolidWorks failed inside; starting it again to carry on from the next file..." :
                            "SolidWorks closed partway; starting it again to carry on from the next file...");
                        CloseSolidWorks(solidWorks, emptied || faulted);
                        solidWorks = null;
                    }
                    else if (pending.Count > 0 && !current.Cancel)
                    {
                        // A fresh SolidWorks for the next parts.
                        status("Starting a fresh SolidWorks for the next parts...");
                        CloseSolidWorks(solidWorks, true);
                        solidWorks = null;
                    }
                }
            }
            finally
            {
                if (solidWorks != null) CloseSolidWorks(solidWorks, true);
                over.Set();
            }

            // The report and zip, and the answer, over every file.
            current.Warnings.Clear();
            var answer = Summarize(current, results, settings, job.Report, clock.Elapsed.TotalSeconds);
            string json = Serializer().Serialize(answer);
            // Any warning goes last, so the answer still starts with its type (which the add-in looks for).
            if (current.Warnings.Count > 0 && json.EndsWith("}"))
                json = json.Substring(0, json.Length - 1) + ",\"warning\":" + Serializer().Serialize(String.Join(" ", current.Warnings)) + "}";
            return json;
        }

        // Opens the job's document in the background SolidWorks, in its configuration, and scans it.
        private void OpenAndScan(Session current, BackgroundJob job, ExportSettings settings)
        {
            int errors = 0, warnings = 0;
            int type = job.Document.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) ? (int)swDocumentTypes_e.swDocASSEMBLY : (int)swDocumentTypes_e.swDocPART;
            var model = app.OpenDoc6(job.Document, type, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, job.Configuration ?? "", ref errors, ref warnings) as IModelDoc2;
            if (model == null)
                throw new InvalidOperationException("The background SolidWorks couldn't open " + Path.GetFileName(job.Document) + " (error " + errors + ").");
            if (!String.IsNullOrEmpty(job.Configuration)) Activate(model, job.Configuration);
            int activation = 0;
            try { app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); } catch (COMException) { }
            Scan(current, model, settings);
            ExportLog.Note("  scanned: " + current.Rows.Count + " rows, " + current.Drawings.Count + " drawings");
        }

        // Starts a SolidWorks of its own, out of sight, and connects to it (by its process, through Windows' running
        // object table, so it's never the user's SolidWorks).
        // SolidWorks' GetExecutablePath gives its folder, not its program: the program is SLDWORKS.exe in that folder.
        // The add-in runs inside SolidWorks, so its own process is the surest answer.
        private static string SolidWorksProgram(string reported)
        {
            try
            {
                string own = Process.GetCurrentProcess().MainModule.FileName;
                if (String.Equals(Path.GetFileName(own), "SLDWORKS.exe", StringComparison.OrdinalIgnoreCase)) return own;
            }
            catch (Exception) { }
            if (String.IsNullOrEmpty(reported) || File.Exists(reported) || reported.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return reported;
            return Path.Combine(reported, "SLDWORKS.exe");
        }

        private Process StartSolidWorks(string executable)
        {
            executable = SolidWorksProgram(executable);
            if (String.IsNullOrEmpty(executable) || !File.Exists(executable))
                throw new InvalidOperationException("SolidWorks wasn't found at " + executable + ".");
            var process = Process.Start(new ProcessStartInfo(executable, "/r") {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            });
            var started = Stopwatch.StartNew();
            ISldWorks solidWorks = null;
            while (solidWorks == null)
            {
                if (process.HasExited) throw new InvalidOperationException("SolidWorks closed while starting (exit code " + process.ExitCode + ").");
                if (started.Elapsed > TimeSpan.FromMinutes(5)) { try { process.Kill(); } catch (Exception) { } throw new InvalidOperationException("SolidWorks didn't start within 5 minutes."); }
                Thread.Sleep(1000);
                solidWorks = FromRunningObjects(process.Id);
            }
            // SolidWorks says when it has finished starting (add-ins loaded); older versions don't, so it's given a moment.
            while (started.Elapsed < TimeSpan.FromMinutes(5))
            {
                var done = LateGet(solidWorks, "StartupProcessCompleted");
                if (!(done is bool) || (bool)done) break;
                Thread.Sleep(1000);
            }
            try { solidWorks.Visible = false; } catch (COMException) { }
            try { solidWorks.UserControl = false; } catch (COMException) { }
            app = solidWorks;
            SolidWorksApp = solidWorks;
            try { MathUtility = LateCall(solidWorks, "GetMathUtility"); } catch (Exception) { MathUtility = null; }
            PartBendsCache.Clear();
            FixedBodyNames.Clear();
            ExportLog.Note("  SolidWorks started (process " + process.Id + ") in " + Duration(started.Elapsed.TotalSeconds));
            return process;
        }

        // Closes the background SolidWorks: asked to exit, then ended if it doesn't. A crashed one is only cleared up.
        private void CloseSolidWorks(Process process, bool ask)
        {
            if (ask)
                try { app.CloseAllDocuments(true); app.ExitApp(); } catch (Exception) { }
            app = null;
            SolidWorksApp = null;
            MathUtility = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            try { if (!process.WaitForExit(ask ? 60000 : 5000)) process.Kill(); } catch (Exception) { }
        }

        private static bool Responds(ISldWorks solidWorks)
        {
            try { return solidWorks != null && solidWorks.RevisionNumber() != null; } catch (Exception) { return false; }
        }

        // Calls to another program's COM objects that it turns away because it's busy ("call was rejected by callee")
        // are tried again every tenth of a second, for up to ten minutes, as SolidWorks' own examples for programs
        // outside it do.
        [ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IOleMessageFilter
        {
            [PreserveSig] int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo);
            [PreserveSig] int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType);
            [PreserveSig] int MessagePending(IntPtr callee, int tickCount, int pendingType);
        }

        private sealed class RetryFilter : IOleMessageFilter
        {
            public int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo) { return 0; }
            // SERVERCALL_RETRYLATER (2): try again after 100 ms; anything else, or after ten minutes, gives up.
            public int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType) { return rejectType == 2 && tickCount < 600000 ? 100 : -1; }
            public int MessagePending(IntPtr callee, int tickCount, int pendingType) { return 2; }
        }

        // Hides every visible top-level window of process `id`, noting each new one in the log.
        private static void HideWindows(int id, HashSet<IntPtr> noted)
        {
            var found = new List<IntPtr>();
            EnumWindows((window, unused) => {
                int owner;
                GetWindowThreadProcessId(window, out owner);
                if (owner == id && IsWindowVisible(window)) found.Add(window);
                return true;
            }, IntPtr.Zero);
            foreach (var window in found)
            {
                ShowWindow(window, 0);   // SW_HIDE
                if (noted.Add(window))
                {
                    var title = new StringBuilder(256);
                    GetWindowText(window, title, title.Capacity);
                    ExportLog.Note("  hid a SolidWorks window that showed: \"" + title + "\"");
                }
            }
        }

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr window, out int processId);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);

        [DllImport("ole32.dll")] private static extern int CoRegisterMessageFilter(IOleMessageFilter filter, out IOleMessageFilter previous);
        [DllImport("ole32.dll")] private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);
        [DllImport("ole32.dll")] private static extern int CreateBindCtx(int reserved, out IBindCtx context);

        // The SolidWorks of process `id`, as it registers itself ("SolidWorks_PID_<id>"), or null until it has.
        private static ISldWorks FromRunningObjects(int id)
        {
            IRunningObjectTable table;
            if (GetRunningObjectTable(0, out table) != 0 || table == null) return null;
            IEnumMoniker monikers;
            table.EnumRunning(out monikers);
            var one = new IMoniker[1];
            string wanted = "SolidWorks_PID_" + id.ToString(CultureInfo.InvariantCulture);
            while (monikers.Next(1, one, IntPtr.Zero) == 0)
            {
                IBindCtx context;
                CreateBindCtx(0, out context);
                string name;
                one[0].GetDisplayName(context, null, out name);
                if (name == null || name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) < 0) continue;
                object found;
                table.GetObject(one[0], out found);
                return found as ISldWorks;
            }
            return null;
        }
    }
}
