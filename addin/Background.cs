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
    // Exports run by a program of their own (AutoExport.Worker.exe) in a SolidWorks it starts out of sight, so the
    // user's SolidWorks stays free, and a crash of that SolidWorks costs no more than the file it was writing. The
    // window's Export (and Batch) add jobs to a list (Queue.cs), which the background program runs
    // one after another. For each job it:
    //   - opens the scanned document (as saved on disk) in the same configuration in its SolidWorks, and scans it as
    //     the window did, so the window's files find the same rows;
    //   - exports the files a few parts at a time, each part's files in one go, as the add-in does;
    //   - starts a fresh SolidWorks after every PartsPerSolidWorks parts, and after a crash, a fault inside SolidWorks,
    //     an emptied session, or StuckAfter without a step, carrying on from the file it was on; a file that fails
    //     SolidWorks twice is marked failed and left;
    //   - writes the report and zip once, at the end, over all the files.
    // The SolidWorks is kept between jobs, and for KeepWarm after the last, so the next export starts at once.
    public sealed partial class AddIn
    {
        private const string WorkerExe = "AutoExport.Worker.exe";
        // A fresh SolidWorks after this many parts: a long run in one SolidWorks is what has crashed it.
        private const int PartsPerSolidWorks = 12;
        // A SolidWorks that hasn't logged a step for this long is taken as stuck, closed, and started again.
        private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);
        // The background SolidWorks is kept this long after the last job, for the next export.
        private static readonly TimeSpan KeepWarm = TimeSpan.FromMinutes(15);

        // In the background program: its SolidWorks (kept between jobs), how many parts it has exported, and whether
        // a job is running (the watchdog only acts then).
        private Process backgroundSolidWorks;
        private int backgroundParts;
        private volatile bool jobRunning;
        private string backgroundDocument;

        private sealed class BackgroundJob
        {
            public string SolidWorks { get; set; }
            public string Document { get; set; }
            public string Configuration { get; set; }
            public ExportSettings Settings { get; set; }
            public Output[] Outputs { get; set; }
            public int Build { get; set; }
            public string[][] Report { get; set; }
            // The document's title, and when the job was added.
            public string Title { get; set; }
            public string Queued { get; set; }
            // "now", or the local time to run it ("2026-12-03T17:00:00").
            public string RunAt { get; set; }
            // "daily", "weekdays" or "weekly": after it runs, it's added again for the next such time (NextRun).
            public string Repeat { get; set; }
        }

        // ---------------------------------------------------------------------------------------------------------
        // In the add-in
        // ---------------------------------------------------------------------------------------------------------

        // The job for the window's export request. The background SolidWorks reads the files as saved, so the
        // document and the parts it exports are saved first if they've changed; `notes` says what was saved, or why
        // a change isn't in the export.
        private BackgroundJob MakeJob(Session current, Request message, ExportSettings settings, List<string> notes)
        {
            var outputs = message.Outputs ?? new Output[0];
            if (outputs.Length == 0) throw new InvalidOperationException("Nothing to export. Check some rows and choose a format.");
            if (current.Document == null || !IsOpen(current.Document))
                throw new InvalidOperationException("The scanned document is no longer open. Choose one and try again.");
            string document = SafePath(current.Document);
            if (String.IsNullOrEmpty(document) || !File.Exists(document))
                throw new InvalidOperationException(current.DocumentTitle + " has never been saved. Save it once (File > Save As), then export.");

            // The parts first, then the document that holds them.
            var models = new List<IModelDoc2>();
            foreach (var output in outputs)
            {
                Row row;
                if (output.Row != null && current.Rows.TryGetValue(output.Row, out row) && row.Model != null && !models.Any(model => ReferenceEquals(model, row.Model)))
                    models.Add(row.Model);
            }
            if (!models.Any(model => ReferenceEquals(model, current.Document))) models.Add(current.Document);
            var saved = new List<string>();
            foreach (var model in models)
            {
                string title;
                try
                {
                    if (!model.GetSaveFlag()) continue;
                    title = model.GetTitle();
                }
                catch (Exception) { continue; }
                // Changed only by the scan (its cut list brought up to date): the background scan does the same.
                if (CutListsBuilt.Contains(title)) continue;
                bool readOnly = false;
                try { readOnly = model.IsOpenedReadOnly(); } catch (Exception) { }
                if (readOnly)
                {
                    notes.Add(title + " is open read-only, so its unsaved changes aren't in the export.");
                    continue;
                }
                int errors = 0, warnings = 0;
                bool ok;
                try { ok = model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings); }
                catch (Exception error) { throw new InvalidOperationException("SolidWorks couldn't save " + title + " (" + error.Message + "). Save it yourself, then export."); }
                if (!ok) throw new InvalidOperationException("SolidWorks couldn't save " + title + " (error " + errors + "). Save it yourself, then export.");
                ExportLog.Note("Saved " + title + " for the background export.");
                saved.Add(title);
            }
            if (saved.Count > 0)
                notes.Insert(0, "Saved " + (saved.Count == 1 ? saved[0] : saved.Count + " documents (" + String.Join(", ", saved.Take(3)) + (saved.Count > 3 ? ", ..." : "") + ")") + ".");

            return new BackgroundJob {
                SolidWorks = SolidWorksProgram(app.GetExecutablePath()), Document = document, Configuration = ActiveConfiguration(current.Document),
                Settings = settings, Outputs = outputs, Build = Math.Max(1, Math.Min(100000, message.BuildQuantity)), Report = message.Report,
                Title = current.DocumentTitle, Queued = DateTime.Now.ToString("s", CultureInfo.InvariantCulture)
            };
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

        // ---------------------------------------------------------------------------------------------------------
        // In the background program
        // ---------------------------------------------------------------------------------------------------------

        // Runs one job and returns its answer (JSON, as the add-in's export answer). Progress goes to `say`; the job
        // stops after the file being written once `stopFile` exists. The SolidWorks it ends with is kept
        // (backgroundSolidWorks) for the next job.
        private string RunJob(BackgroundJob job, string stopFile, Action<object> say)
        {
            Interlocked.Exchange(ref windowsHidden, 0);
            // Set when the job is over, ending its heartbeat.
            var over = new ManualResetEvent(false);
            var settings = (job.Settings ?? ExportSettings.Defaults()).Clean();
            var outputs = job.Outputs ?? new Output[0];
            var results = new Dictionary<string, object>[outputs.Length];
            var crashes = new int[outputs.Length];
            var clock = Stopwatch.StartNew();
            var lines = new StreamWriter(new LineStream(line => {
                try { say(Serializer().DeserializeObject(line)); } catch (Exception) { }
            }), new UTF8Encoding(false)) { AutoFlush = true };
            var current = new Session { Input = lines, ProgressTotal = outputs.Length, StopIfDocumentCloses = true };
            // What the export is doing, said again every few seconds while nothing else is said (starting SolidWorks
            // and opening an assembly take minutes), so the window knows it's still going.
            string doing = null;
            var lastSaid = Stopwatch.StartNew();
            Action<string> status = text => {
                ExportLog.Note(text);
                doing = text;
                lock (current.InputLock) { say(new { type = "progress", push = true, done = results.Count(result => result != null), total = outputs.Length, text }); lastSaid.Restart(); }
            };
            // Stop: once asked for, it holds (Export clears Cancel when it starts, so Cancel alone was lost when Stop came
            // while SolidWorks was still opening the assembly, and one more part was exported).
            bool stopAsked = false;
            // A scan's progress goes to the window (not the log), at most once a second.
            current.ScanProgress = text => {
                if (lastSaid.Elapsed < TimeSpan.FromSeconds(1)) return;
                doing = text;
                lock (current.InputLock) { say(new { type = "progress", push = true, done = results.Count(result => result != null), total = outputs.Length, text }); lastSaid.Restart(); }
            };
            new Thread(() => {
                while (!over.WaitOne(1000))
                {
                    if (stopFile != null && !stopAsked && File.Exists(stopFile))
                    {
                        stopAsked = true;
                        status("Stopping as soon as SolidWorks finishes what it's doing (opening or writing a file can't be cut short)...");
                    }
                    if (stopAsked) current.Cancel = true;
                    if (doing == null || lastSaid.Elapsed < TimeSpan.FromSeconds(10)) continue;
                    lock (current.InputLock) { say(new { type = "progress", push = true, done = results.Count(result => result != null), total = outputs.Length, text = doing }); lastSaid.Restart(); }
                }
            }) { IsBackground = true, Name = "Auto Export heartbeat" }.Start();

            ExportLog.Start("Background export of " + outputs.Length + " files from " + job.Document + " [" + job.Configuration + "]");
            // Each output is identified by its index; the ones still to do, in the window's order.
            var pending = Enumerable.Range(0, outputs.Length).ToList();
            // The SolidWorks kept from the last job, if it's still well.
            Process solidWorks = backgroundSolidWorks;
            backgroundSolidWorks = null;
            if (solidWorks != null && (solidWorks.HasExited || !Responds(app)))
            {
                CloseSolidWorks(solidWorks, false);
                solidWorks = null;
            }
            else if (solidWorks != null && backgroundParts >= PartsPerSolidWorks)
            {
                CloseSolidWorks(solidWorks, true);
                solidWorks = null;
            }
            else if (solidWorks != null)
            {
                ExportLog.Note("  using the SolidWorks already running in the background (process " + solidWorks.Id + ")");
                // Another document's files are closed first; the same document's stay open (it opens at once).
                try
                {
                    if (!String.Equals(backgroundDocument, job.Document, StringComparison.OrdinalIgnoreCase)) app.CloseAllDocuments(true);
                }
                catch (Exception) { }
            }
            backgroundSolidWorks = solidWorks;
            bool scanned = false;
            int starts = 0;
            // Set when the job stopped on an error partway (said with the answer).
            string stopped = null;
            jobRunning = true;
            try
            {
                while (pending.Count > 0 && !stopAsked)
                {
                    if (solidWorks == null || solidWorks.HasExited)
                    {
                        if (++starts > 2 + outputs.Length / PartsPerSolidWorks * 2 + 4)
                            throw new InvalidOperationException("SolidWorks had to be started again too many times.");
                        status(starts == 1 ? "Starting SolidWorks in the background..." : "Starting SolidWorks again in the background, to carry on...");
                        solidWorks = backgroundSolidWorks = StartSolidWorks(job.SolidWorks);
                        backgroundParts = 0;
                        scanned = false;
                        // A moment to settle: a fresh SolidWorks once refused its first call ("the interface is unknown").
                        Thread.Sleep(3000);
                    }
                    if (!scanned)
                    {
                        status("Opening " + Path.GetFileName(job.Document) + " (a big assembly can take a few minutes)...");
                        try { OpenAndScan(current, job, settings); }
                        catch (COMException error)
                        {
                            // A SolidWorks that lost its connection (a fresh one once answered "the interface is
                            // unknown" a moment after starting) is started again, as after a crash.
                            if (!SolidWorksGone(error.Message)) throw;
                            ExportLog.Note("SolidWorks couldn't open " + Path.GetFileName(job.Document) + " (" + error.Message + "); starting it again.");
                            CloseSolidWorks(solidWorks, false);
                            solidWorks = backgroundSolidWorks = null;
                            Thread.Sleep(3000);
                            continue;
                        }
                        backgroundDocument = job.Document;
                        scanned = true;
                        if (stopAsked) break;
                    }

                    // The next few parts' files (each part's files together, as the add-in exports them).
                    var rowsInChunk = new List<string>();
                    var chunk = new List<int>();
                    int room = Math.Max(1, PartsPerSolidWorks - backgroundParts);
                    foreach (int index in pending)
                    {
                        string row = outputs[index].Row ?? "";
                        if (!rowsInChunk.Contains(row))
                        {
                            if (rowsInChunk.Count >= room) continue;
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
                            " (was it changed since the scan?). Scan it again and export.");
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
                    partSettings.CombinePdf = false;   // once, over every file, at the end
                    partSettings.OpenFolder = false;
                    current.SolidWorksFaulted = false;
                    if (stopAsked) break;
                    try { Export(current, chunk.Select(index => outputs[index]).ToArray(), partSettings, job.Build, null); }
                    catch (Exception error) { ExportLog.Note("The export stopped: " + error.Message); }
                    backgroundParts += rowsInChunk.Count;

                    // Gone, not answering, or still running with the assembly no longer open in it (it was found
                    // emptied once, partway through a run): any of these starts a fresh SolidWorks.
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
                        if (state == "ok" || state == "skipped" || state == "canceled" || (state == "failed" && !crashed))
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
                        solidWorks = backgroundSolidWorks = null;
                    }
                    else if (pending.Count > 0 && !stopAsked && backgroundParts >= PartsPerSolidWorks)
                    {
                        // A fresh SolidWorks for the next parts.
                        status("Starting a fresh SolidWorks for the next parts...");
                        CloseSolidWorks(solidWorks, true);
                        solidWorks = backgroundSolidWorks = null;
                    }
                }
            }
            catch (Exception error)
            {
                // A SolidWorks left in doubt isn't kept. What was done is kept, and the files not done are failed with
                // why, so Retry failed takes just those.
                ExportLog.Note("The export stopped: " + error);
                if (solidWorks != null) CloseSolidWorks(solidWorks, !solidWorks.HasExited);
                backgroundSolidWorks = null;
                foreach (int index in pending)
                    if (results[index] == null) results[index] = Result("failed", outputs[index].File, "The export stopped before this file: " + error.Message);
                stopped = "The export stopped partway: " + error.Message;
            }
            finally
            {
                jobRunning = false;
                over.Set();
            }

            int shown = Interlocked.Exchange(ref windowsHidden, 0);
            if (shown > 0) ExportLog.Note("The background SolidWorks showed a window " + Plural(shown, "time") + "; each was hidden again.");
            // Files not reached because of Stop are said to be canceled (so Retry failed offers them).
            if (stopAsked)
                foreach (int index in pending)
                    if (results[index] == null) results[index] = Result("canceled", outputs[index].File, "Stopped before this file.");
            // The report and zip, and the answer, over every file.
            current.Warnings.Clear();
            if (stopped != null) current.Warnings.Add(stopped);
            var answer = Summarize(current, results, settings, job.Report, clock.Elapsed.TotalSeconds);
            string json = Serializer().Serialize(answer);
            // Any warning goes last, so the answer still starts with its type.
            if (current.Warnings.Count > 0 && json.EndsWith("}"))
                json = json.Substring(0, json.Length - 1) + ",\"warning\":" + Serializer().Serialize(String.Join(" ", current.Warnings)) + "}";
            return json;
        }

        // The background SolidWorks' watchdog and window hider, for as long as the background program runs.
        private void WatchBackgroundSolidWorks(ManualResetEvent over)
        {
            new Thread(() => {
                while (!over.WaitOne(30000))
                {
                    var running = backgroundSolidWorks;
                    if (running != null && jobRunning && DateTime.Now - ExportLog.LastActivity > StuckAfter)
                    {
                        ExportLog.Note("SolidWorks has done nothing for " + StuckAfter.TotalMinutes + " minutes; closing it to start again.");
                        try { if (!running.HasExited) running.Kill(); } catch (Exception) { }
                    }
                }
            }) { IsBackground = true, Name = "Auto Export watchdog" }.Start();

            // SolidWorks hidden (Visible false) still shows its window on the user's screen as a part opens, which looks
            // like the user's own SolidWorks opening and closing parts; and closing it, thinking it a stray copy, emptied
            // the background session. Any window of its that shows is hidden again within a quarter second. Hiding it
            // the instant it showed (a WinEvent hook, 2026-12-04) made every flat-pattern export fail, so it isn't.
            new Thread(() => {
                var noted = new HashSet<IntPtr>();
                while (!over.WaitOne(250))
                {
                    var running = backgroundSolidWorks;
                    if (running == null) continue;
                    try { HideWindows(running.Id, noted); }
                    catch (Exception) { return; }   // not on Windows (the tests)
                }
            }) { IsBackground = true, Name = "Auto Export window hider" }.Start();
        }

        // How many times the background SolidWorks showed a window that was hidden again (noted per export).
        private static int windowsHidden;



        // Closes the kept SolidWorks (the background program is done).
        private void CloseBackgroundSolidWorks()
        {
            var solidWorks = backgroundSolidWorks;
            backgroundSolidWorks = null;
            if (solidWorks == null) return;
            ExportLog.Note("Closing the background SolidWorks.");
            CloseSolidWorks(solidWorks, !solidWorks.HasExited);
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
            // Documents keep their windows (the window hider hides them): with DocumentVisible off for parts, or even
            // just for drawings, every flat-pattern export failed (2026-12-04), as SolidWorks exports a flat pattern
            // through a drawing of its own.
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
                Interlocked.Increment(ref windowsHidden);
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
