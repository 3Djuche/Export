using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RRay.Export
{
    // The list of exports (%LOCALAPPDATA%\RRay\Export\queue). Export (and Batch) add a job to run now, or at a
    // chosen time, saving changed documents first. A job to run now starts the background program
    // (RRay.Export.Worker.exe --now); for a job at a time, a Windows scheduled task ("RRay Export scheduled") has a
    // trigger at each waiting job's time, which starts the background program then, waking the computer from sleep
    // (a time missed while it was off runs as soon as it's back). The background program runs the jobs that are due,
    // one after another (Background.cs), one at a time (the others wait their turn), keeping its SolidWorks between
    // jobs and for a while after. What came of each job is kept in queue\done, for the window (which follows the
    // export it started now) and the Exports page. The task runs as the signed-in user, only while they're signed in
    // (a locked computer is fine).
    public sealed partial class AddIn
    {
        private const string ScheduledTaskName = "RRay Export scheduled";
        private const string QueueMutex = @"Local\RRay.Export.Queue";
        private const string RunAtFormat = "yyyy-MM-dd'T'HH:mm:ss";
        private const int ResultsKept = 50;

        private sealed class JobResult
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public string Document { get; set; }
            public int Files { get; set; }
            public string Queued { get; set; }
            public string Started { get; set; }
            public string Finished { get; set; }
            public bool Ok { get; set; }
            public int Written { get; set; }
            public int Skipped { get; set; }
            public int Failed { get; set; }
            public string Message { get; set; }
            public string Folder { get; set; }
            public string Error { get; set; }
            // The files that failed, and why (the first 50).
            public List<JobFailure> Failures { get; set; }
            // The export's answer (JSON), for the window that started it; null when the job stopped with an error.
            public string Answer { get; set; }
        }

        private sealed class JobFailure
        {
            public string File { get; set; }
            public string Message { get; set; }
        }

        private sealed class RunningJob
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public int Done { get; set; }
            public int Total { get; set; }
            public string Text { get; set; }
            public string Since { get; set; }
        }

        private static string QueueFolder() { return Path.Combine(AppDataFolder(), "queue"); }
        private static string DoneFolder() { return Path.Combine(QueueFolder(), "done"); }
        private static string RunningFile() { return Path.Combine(QueueFolder(), "running.json"); }
        private static string RunAllFile() { return Path.Combine(QueueFolder(), "run-all"); }
        private static string QuitWorkerFile() { return Path.Combine(QueueFolder(), "quit"); }

        private static string NowText() { return DateTime.Now.ToString("s", CultureInfo.InvariantCulture); }

        // The waiting jobs, oldest first.
        private static string[] QueuedJobs()
        {
            string folder = QueueFolder();
            if (!Directory.Exists(folder)) return new string[0];
            return Directory.GetFiles(folder, "*.job.json").OrderBy(file => file, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static string JobId(string file)
        {
            string name = Path.GetFileName(file);
            return name.EndsWith(".job.json", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - ".job.json".Length) : name;
        }

        // When a job runs: null for now, else the time ("2026-12-03T17:00:00", local).
        internal static DateTime? RunTime(string runAt)
        {
            DateTime time;
            if (DateTime.TryParseExact(runAt, RunAtFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) return time;
            return null;
        }

        // A job's time as people say it: "5:00 PM", "tomorrow 1:00 AM", "Sat 9:00 AM".
        internal static string SpokenWhen(DateTime time, DateTime now)
        {
            string clock = time.ToString("h:mm tt", CultureInfo.InvariantCulture);
            if (time.Date == now.Date) return clock;
            if (time.Date == now.Date.AddDays(1)) return "tomorrow " + clock;
            return time.ToString("ddd", CultureInfo.InvariantCulture) + " " + clock;
        }

        // The window's chosen time: null for now (or a time already here), else the time. Refused past a week.
        internal static DateTime? ChosenTime(string when, DateTime now)
        {
            if (String.IsNullOrEmpty(when) || when == "now") return null;
            DateTime time;
            if (!DateTime.TryParse(when, CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
                throw new InvalidOperationException("That export time (" + when + ") wasn't understood. Choose one from the list.");
            if (time <= now.AddMinutes(1)) return null;
            if (time > now.AddDays(7)) throw new InvalidOperationException("Choose a time within the next week.");
            return new DateTime(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0);
        }

        // "…\Value Bag Flattener\Exports\DXF": a folder's last three parts, for a notification.
        internal static string ShortFolder(string folder)
        {
            var parts = folder.TrimEnd('\\').Split('\\');
            return parts.Length <= 4 ? folder : "…\\" + String.Join("\\", parts, parts.Length - 3, 3);
        }

        // A repeat the window chose: "daily", "weekdays", "weekly", or null for once.
        internal static string RepeatOf(string repeat)
        {
            return repeat == "daily" || repeat == "weekdays" || repeat == "weekly" ? repeat : null;
        }

        // How a repeat is said: "every day", "every weekday", "every week".
        internal static string SpokenRepeat(string repeat)
        {
            return repeat == "daily" ? "every day" : repeat == "weekdays" ? "every weekday" : repeat == "weekly" ? "every week" : "";
        }

        // A repeating job's next time after `last`: the next day, weekday (Monday to Friday) or week at the same time
        // of day, and after `now` (runs missed while the computer was off aren't made up one by one).
        internal static DateTime NextRun(DateTime last, string repeat, DateTime now)
        {
            var next = last;
            do next = next.AddDays(repeat == "weekly" ? 7 : 1);
            while (next <= now.AddMinutes(1) || (repeat == "weekdays" && (next.DayOfWeek == DayOfWeek.Saturday || next.DayOfWeek == DayOfWeek.Sunday)));
            return next;
        }

        // Whether a job is due: to run now, or its time has come.
        private static bool Due(string file)
        {
            var time = RunTime(RunAtOf(file));
            return time == null || time.Value <= DateTime.Now.AddMinutes(1);
        }

        // When a background program is running, or waiting its turn (each holds the mutex, or waits for it).
        private static bool QueueRunning()
        {
            try
            {
                using (Mutex.OpenExisting(QueueMutex)) return true;
            }
            catch (Exception) { return false; }
        }

        // ---------------------------------------------------------------------------------------------------------
        // In the add-in: the window's Export, and the Exports page
        // ---------------------------------------------------------------------------------------------------------

        private static string StopFile(string id) { return Path.Combine(QueueFolder(), id + ".stop"); }
        private static string DoneFile(string id) { return Path.Combine(DoneFolder(), id + ".json"); }
        // A finished job's own file, kept with its result so its failed files can be tried again.
        private static string DoneJobFile(string id) { return Path.Combine(DoneFolder(), id + ".job.json"); }

        // The finished jobs' results (not their kept job files), newest first.
        private static IEnumerable<string> DoneResults()
        {
            if (!Directory.Exists(DoneFolder())) return new string[0];
            return Directory.GetFiles(DoneFolder(), "*.json").Where(file => !file.EndsWith(".job.json", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file, StringComparer.OrdinalIgnoreCase);
        }

        private static string NewJobId()
        {
            string id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            while (File.Exists(JobFile(id)) || File.Exists(DoneFile(id))) { Thread.Sleep(2); id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture); }
            return id;
        }
        private static string JobFile(string id) { return Path.Combine(QueueFolder(), id + ".job.json"); }

        // Adds the window's export to the list: to run now, or at `time`. Returns null (with dirtyTitles populated)
        // when modified documents need confirmation before saving.
        private string AddJob(Session current, Request message, ExportSettings settings, DateTime? time, List<string> notes, out List<string> dirtyTitles)
        {
            var job = MakeJob(current, message, settings, notes, out dirtyTitles);
            if (job == null) return null;
            job.RunAt = time == null ? "now" : time.Value.ToString(RunAtFormat, CultureInfo.InvariantCulture);
            job.Repeat = time == null ? null : RepeatOf(message.Repeat);
            if (time != null)
            {
                // Nobody may be there to see the folder open later.
                job.Settings = job.Settings.Clean();
                job.Settings.OpenFolder = false;
            }
            Directory.CreateDirectory(QueueFolder());
            string id = NewJobId();
            File.WriteAllText(JobFile(id), Serializer().Serialize(job), new UTF8Encoding(false));
            return id;
        }

        // The window's Export: now in the background (followed by the window), later at the chosen time, or now in
        // the user's own SolidWorks when they've chosen that (a later export is always in the background).
        private object ExportRequested(Session current, Request message, ExportSettings settings)
        {
            var time = ChosenTime(message.When, DateTime.Now);
            if (time != null) return ExportLater(current, message, settings, time.Value);
            if (settings.ExportInMySolidWorks)
                return Export(current, message.Outputs, settings, Math.Max(1, Math.Min(100000, message.BuildQuantity)), message.Report);
            return ExportNow(current, message, settings);
        }

        // Export now: confirmed/saved per policy, added to the list to run now, and started; the window is told how it goes (FollowJob).
        private object ExportNow(Session current, Request message, ExportSettings settings)
        {
            var notes = new List<string>();
            List<string> dirtyTitles;
            string id = AddJob(current, message, settings, null, notes, out dirtyTitles);
            if (id == null)
                return new { type = "confirmSave", files = dirtyTitles ?? new List<string>(), message = FormatDirtyPrompt(dirtyTitles) };
            StartBackground(false);
            current.FollowingId = id;
            FollowJob(current, id);
            int files = (message.Outputs ?? new Output[0]).Length;
            return new {
                type = "queued", id, later = false,
                message = String.Join(" ", notes.Concat(new[] { "Exporting " + Plural(files, "file") + " in the background. You can keep working in SolidWorks." }))
            };
        }

        // Export later: confirmed/saved per policy, and added to the list for `time`, which Windows is asked to start then.
        private object ExportLater(Session current, Request message, ExportSettings settings, DateTime time)
        {
            var notes = new List<string>();
            List<string> dirtyTitles;
            string id = AddJob(current, message, settings, time, notes, out dirtyTitles);
            if (id == null)
                return new { type = "confirmSave", files = dirtyTitles ?? new List<string>(), message = FormatDirtyPrompt(dirtyTitles) };
            string warning = null;
            try { ScheduleExports(); }
            catch (Exception error)
            {
                warning = "Windows didn't schedule it (" + error.Message + "). Open Exports and choose Run now, or export again.";
            }
            int files = (message.Outputs ?? new Output[0]).Length;
            string repeat = RepeatOf(message.Repeat);
            if (warning != null) current.Warnings.Add(warning);
            return new {
                type = "queued", id, later = true,
                message = String.Join(" ", notes.Concat(new[] { Plural(files, "file") + " from " + current.DocumentTitle + " will export at " +
                    SpokenWhen(time, DateTime.Now) + (repeat == null ? "" : " and then " + SpokenRepeat(repeat) + " at that time") +
                    ", in the background. Exports shows what's waiting." }))
            };
        }

        // Queues batch files directly for the background worker with Replan = true so each document is opened and
        // scanned once out of sight instead of first in the user's SolidWorks.
        private object EnqueueBatchFiles(string[] paths, ExportSettings settings, int buildQuantity, string savePolicy = null)
        {
            var list = (paths ?? new string[0]).Where(p => !String.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0) throw new InvalidOperationException("No documents were chosen for the batch export.");
            var dirtyBatch = new List<KeyValuePair<IModelDoc2, string>>();
            var notes = new List<string>();
            foreach (var rawPath in list)
            {
                if (!File.Exists(rawPath)) continue;
                try
                {
                    var openDoc = app == null ? null : app.GetOpenDocumentByName(rawPath) as IModelDoc2;
                    if (openDoc != null && openDoc.GetSaveFlag())
                    {
                        string title = openDoc.GetTitle();
                        if (!CutListsBuilt.Contains(title))
                        {
                            if (openDoc.IsOpenedReadOnly())
                                notes.Add(title + " is open read-only, so its unsaved changes aren't in the export.");
                            else
                                dirtyBatch.Add(new KeyValuePair<IModelDoc2, string>(openDoc, title));
                        }
                    }
                }
                catch (Exception) { }
            }
            if (dirtyBatch.Count > 0)
            {
                string policy = EffectiveSavePolicy(savePolicy, settings.AutoSaveBeforeExport);
                if (policy == "ask")
                {
                    var titles = dirtyBatch.Select(pair => pair.Value).ToList();
                    return new { type = "confirmSave", files = titles, message = FormatDirtyPrompt(titles) };
                }
                if (policy == "save")
                {
                    var saved = new List<string>();
                    foreach (var pair in dirtyBatch)
                    {
                        try
                        {
                            int errors = 0, warnings = 0;
                            if (pair.Key.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings))
                                saved.Add(pair.Value);
                            else
                                notes.Add("Couldn't save " + pair.Value + " (error " + errors + "); exporting what's on disk.");
                        }
                        catch (Exception) { notes.Add("Couldn't save " + pair.Value + "; exporting what's on disk."); }
                    }
                    if (saved.Count > 0)
                        notes.Insert(0, "Saved " + (saved.Count == 1 ? saved[0] : saved.Count + " documents (" + String.Join(", ", saved.Take(3)) + (saved.Count > 3 ? ", ..." : "") + ")") + ".");
                }
                else
                {
                    var titles = dirtyBatch.Select(pair => pair.Value).ToList();
                    notes.Insert(0, titles.Count == 1
                        ? titles[0] + " wasn't saved, so the background export uses what's on disk."
                        : titles.Count + " documents weren't saved (" + String.Join(", ", titles.Take(3)) + (titles.Count > 3 ? ", ..." : "") + "), so the background export uses what's on disk.");
                }
            }

            string swExe = SolidWorksProgram(app == null ? null : app.GetExecutablePath());
            int build = Math.Max(1, Math.Min(100000, buildQuantity));
            bool includeDrawings = !String.IsNullOrWhiteSpace(settings.DrawingFormats);
            var cleanSettings = settings.Clean();
            var serializer = Serializer();
            var queued = new List<object>();
            int added = 0;
            Directory.CreateDirectory(QueueFolder());
            foreach (var rawPath in list)
            {
                if (!File.Exists(rawPath))
                {
                    queued.Add(new { path = rawPath, title = Path.GetFileName(rawPath), ok = false, message = "File not found." });
                    continue;
                }
                var job = new BackgroundJob {
                    SolidWorks = swExe, Document = rawPath, Configuration = "", Settings = cleanSettings,
                    Outputs = new Output[0], Build = build, Report = null,
                    Title = Path.GetFileName(rawPath), Queued = NowText(), RunAt = "now",
                    Replan = true, IncludeDrawings = includeDrawings
                };
                string id = NewJobId();
                File.WriteAllText(JobFile(id), serializer.Serialize(job), new UTF8Encoding(false));
                queued.Add(new { path = rawPath, title = Path.GetFileName(rawPath), ok = true, id });
                added++;
            }
            if (added > 0) StartBackground(false);
            string summary = added == 0 ? "No documents could be added to the exports."
                : added + " of " + list.Count + (list.Count == 1 ? " document" : " documents") +
                  " added to the exports, which run one after another in the background (Exports shows how they go).";
            if (notes.Count > 0) summary += " " + String.Join(" ", notes);
            return new { type = "batchQueued", added, results = queued, message = summary };
        }

        // Starts the background program: --now runs the jobs that are due, --all every waiting job. If one is
        // already running, the new one waits its turn (and finds the jobs already done).
        private static void StartBackground(bool everything)
        {
            string executable = WorkerPath();
            Process.Start(new ProcessStartInfo(executable, everything ? "--all" : "--now") {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)
            });
        }

        // Pre-warms the background worker + SolidWorks instance when the window opens so the first export starts immediately.
        private void StartWarmBackground()
        {
            if (QueueRunning()) return;
            try
            {
                string executable = WorkerPath();
                string swExe = SolidWorksProgram(app == null ? null : app.GetExecutablePath());
                string args = String.IsNullOrEmpty(swExe) ? "--warm" : "--warm \"" + swExe + "\"";
                Process.Start(new ProcessStartInfo(executable, args) {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)
                });
            }
            catch (Exception) { }
        }

        // Tells the window how job `id` goes: its progress while it runs, then its answer. On a thread of its own,
        // watching the queue folder (with a 1 s timeout fallback for exit/startup checks) until the job is done or the window closes.
        private static void FollowJob(Session current, string id)
        {
            new Thread(() => {
                var serializer = Serializer();
                string last = null;
                var started = Stopwatch.StartNew();
                Action<object> push = message => {
                    try { lock (current.InputLock) current.Input.WriteLine(serializer.Serialize(message)); } catch (Exception) { }
                };
                using (var changed = new AutoResetEvent(false))
                {
                    FileSystemWatcher watcher = null;
                    try
                    {
                        string folder = QueueFolder();
                        Directory.CreateDirectory(folder);
                        watcher = new FileSystemWatcher(folder) {
                            IncludeSubdirectories = true,
                            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                        };
                        FileSystemEventHandler signal = (s, e) => changed.Set();
                        RenamedEventHandler signalRenamed = (s, e) => changed.Set();
                        watcher.Created += signal;
                        watcher.Changed += signal;
                        watcher.Deleted += signal;
                        watcher.Renamed += signalRenamed;
                        watcher.EnableRaisingEvents = true;
                    }
                    catch (Exception) { watcher = null; }
                    try
                    {
                        while (true)
                        {
                            try { if (current.Process == null || current.Process.HasExited) return; } catch (Exception) { return; }
                            if (File.Exists(DoneFile(id)))
                            {
                                JobResult result = null;
                                for (int attempt = 0; attempt < 5 && result == null; attempt++)
                                {
                                    try { result = serializer.Deserialize<JobResult>(File.ReadAllText(DoneFile(id))); }
                                    catch (Exception) { Thread.Sleep(150); }
                                }
                                object answer = null;
                                try { if (result != null && result.Answer != null) answer = serializer.DeserializeObject(result.Answer); } catch (Exception) { }
                                push(new { type = "finished", push = true, id,
                                    answer = answer ?? new { type = "error", message = result != null && result.Error != null
                                        ? "The export stopped: " + result.Error : "The export stopped before it finished; export.log says where." } });
                                return;
                            }
                            if (!File.Exists(JobFile(id)))
                            {
                                changed.WaitOne(1000);   // just finished: the result is being written
                                if (File.Exists(DoneFile(id))) continue;
                                push(new { type = "finished", push = true, id, answer = new { type = "error", message = "The export was stopped before it started." } });
                                return;
                            }
                            RunningJob running = null;
                            try { if (File.Exists(RunningFile())) running = serializer.Deserialize<RunningJob>(File.ReadAllText(RunningFile())); }
                            catch (Exception) { }
                            object progress;
                            if (running != null && running.Id == id)
                                progress = new { type = "progress", push = true, id, done = running.Done, total = running.Total, text = running.Text };
                            else if (!QueueRunning() && started.Elapsed > TimeSpan.FromSeconds(60))
                            {
                                // Nothing is running it: the background program didn't start, or ended early.
                                push(new { type = "finished", push = true, id, answer = new { type = "error",
                                    message = "The background export didn't start. It's still in the list: open Exports and choose Run now." } });
                                return;
                            }
                            else progress = new { type = "progress", push = true, id, done = 0, total = 0,
                                text = running != null ? "Waiting for the export before it (" + running.Title + ") to finish..." : "Starting the background export..." };
                            string said = serializer.Serialize(progress);
                            if (said != last) { push(progress); last = said; }
                            changed.WaitOne(1000);
                        }
                    }
                    finally
                    {
                        if (watcher != null) watcher.Dispose();
                    }
                }
            }) { IsBackground = true, Name = "RRay Export follower" }.Start();
        }

        // The window's Stop (from its reader thread): the job it follows stops after the file being written, or, if
        // it hasn't started, leaves the list.
        private static void StopFollowed(Session current)
        {
            string id = current.FollowingId;
            if (String.IsNullOrEmpty(id)) return;
            try
            {
                if (RunningJobId() == id) File.WriteAllText(StopFile(id), "stop");
                else if (File.Exists(JobFile(id))) File.Delete(JobFile(id));
            }
            catch (Exception) { }
        }

        private static string RunningJobId()
        {
            if (!QueueRunning()) return null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!File.Exists(RunningFile())) return null;
                    var running = Serializer().Deserialize<RunningJob>(File.ReadAllText(RunningFile()));
                    return running == null ? null : running.Id;
                }
                catch (IOException) { Thread.Sleep(50); }
                catch (Exception) { return null; }
            }
            return null;
        }

        // A waiting job's RunAt: "now" or its time (RunTime reads it).
        private static string RepeatOfFile(string file)
        {
            try
            {
                var job = Serializer().Deserialize<BackgroundJob>(File.ReadAllText(file));
                return job == null ? null : job.Repeat;
            }
            catch (Exception) { return null; }
        }

        private static string RunAtOf(string file)
        {
            try
            {
                var job = Serializer().Deserialize<BackgroundJob>(File.ReadAllText(file));
                return job == null ? "now" : job.RunAt;
            }
            catch (Exception) { return "now"; }
        }

        private object QueueList(string message)
        {
            var serializer = Serializer();
            RunningJob running = null;
            if (QueueRunning() && File.Exists(RunningFile()))
                try { running = serializer.Deserialize<RunningJob>(File.ReadAllText(RunningFile())); }
                catch (Exception) { }
            var jobs = new List<object>();
            foreach (var file in QueuedJobs())
            {
                string id = JobId(file);
                try
                {
                    var job = serializer.Deserialize<BackgroundJob>(File.ReadAllText(file));
                    jobs.Add(new {
                        id, title = job.Title ?? Path.GetFileName(job.Document), document = job.Document,
                        files = job.Outputs == null ? 0 : job.Outputs.Length, queued = job.Queued,
                        runAt = RunTime(job.RunAt) == null ? "now" : RunTime(job.RunAt).Value.ToString(RunAtFormat, CultureInfo.InvariantCulture),
                        running = running != null && running.Id == id, repeat = SpokenRepeat(RepeatOf(job.Repeat))
                    });
                }
                catch (Exception) { jobs.Add(new { id, title = Path.GetFileName(file), document = "", files = 0, queued = "", runAt = "now", running = false, repeat = "" }); }
            }
            var done = new List<object>();
            foreach (var file in DoneResults().Take(20))
                    try
                    {
                        var result = serializer.Deserialize<JobResult>(File.ReadAllText(file));
                        // The window doesn't need each file's answer here; how many could be tried again, it does.
                        int retry = File.Exists(DoneJobFile(result.Id)) ? RetryIndexes(result).Count : 0;
                        done.Add(new {
                            result.Id, result.Title, result.Document, result.Files, result.Queued, result.Started, result.Finished,
                            result.Ok, result.Written, result.Skipped, result.Failed, result.Message, result.Folder, result.Error, result.Failures,
                            Retry = retry
                        });
                    }
                    catch (Exception) { }
            return new {
                type = "queue", message, scheduled = TaskScheduled(), running, jobs, done
            };
        }

        // Removes a waiting job, or stops the running one after the file being written.
        private object RemoveQueued(string id)
        {
            if (String.IsNullOrEmpty(id) || !Regex.IsMatch(id, "^[0-9-]+$")) throw new InvalidOperationException("That export wasn't found.");
            if (RunningJobId() == id)
            {
                File.WriteAllText(StopFile(id), "stop");
                return QueueList("Stopping after the file being written...");
            }
            bool repeating = File.Exists(JobFile(id)) && RepeatOf(RepeatOfFile(JobFile(id))) != null;
            if (File.Exists(JobFile(id))) File.Delete(JobFile(id));
            try { ScheduleExports(); } catch (Exception) { }
            return QueueList(repeating ? "Removed; it won't repeat any more." : "Removed.");
        }

        // The files of a finished job to try again: those that failed, and those not reached (it was stopped). A job
        // that stopped with an error has no answer: all of its files.
        private static List<int> RetryIndexes(JobResult result)
        {
            var indexes = new List<int>();
            if (result == null) return indexes;
            if (String.IsNullOrEmpty(result.Answer))
            {
                if (!String.IsNullOrEmpty(result.Error)) indexes.AddRange(Enumerable.Range(0, result.Files));
                return indexes;
            }
            var answer = Serializer().DeserializeObject(result.Answer) as Dictionary<string, object>;
            object value;
            var results = answer != null && answer.TryGetValue("results", out value) ? value as System.Collections.IEnumerable : null;
            if (results == null) return indexes;
            int index = 0;
            foreach (var item in results)
            {
                var one = item as Dictionary<string, object>;
                string status = one != null && one.TryGetValue("status", out value) ? value as string : null;
                if (one == null || status == "failed" || status == "canceled") indexes.Add(index);
                index++;
            }
            return indexes;
        }

        // Retry failed (Exports page): a job to run now of a finished job's failed files, with the same document,
        // configuration and settings (and their report rows).
        private object RetryFailed(string id)
        {
            if (String.IsNullOrEmpty(id) || !Regex.IsMatch(id, "^[0-9-]+$") || !File.Exists(DoneFile(id)) || !File.Exists(DoneJobFile(id)))
                throw new InvalidOperationException("That export's files can't be tried again: its details are no longer kept.");
            var serializer = Serializer();
            var result = serializer.Deserialize<JobResult>(File.ReadAllText(DoneFile(id)));
            var job = serializer.Deserialize<BackgroundJob>(File.ReadAllText(DoneJobFile(id)));
            var indexes = RetryIndexes(result).Where(index => job.Outputs != null && index < job.Outputs.Length).ToList();
            if (indexes.Count == 0) throw new InvalidOperationException("Nothing in that export failed.");
            var retry = MakeRetryJob(job, indexes, DateTime.Now);
            string newId = NewJobId();
            File.WriteAllText(JobFile(newId), serializer.Serialize(retry), new UTF8Encoding(false));
            StartBackground(false);
            return QueueList("Trying " + Plural(indexes.Count, "file") + " from " + job.Title + " again, in the background.");
        }

        // The retry of `indexes` of a job: run now, those files and their report rows only.
        private static BackgroundJob MakeRetryJob(BackgroundJob job, IList<int> indexes, DateTime now)
        {
            return new BackgroundJob {
                SolidWorks = job.SolidWorks, Document = job.Document, Configuration = job.Configuration, Settings = job.Settings,
                Outputs = indexes.Select(index => job.Outputs[index]).ToArray(), Build = job.Build,
                Report = job.Report == null || job.Report.Length != job.Outputs.Length ? null : indexes.Select(index => job.Report[index]).ToArray(),
                Title = job.Title, RunAt = "now", Queued = now.ToString("s", CultureInfo.InvariantCulture)
            };
        }

        // Run now (Exports page): every waiting job, the later ones included, starts now in the background.
        private object RunAllNow()
        {
            if (QueuedJobs().Length == 0) throw new InvalidOperationException("Nothing is waiting. Check files in the main window and click Export.");
            if (QueueRunning())
            {
                try { Directory.CreateDirectory(QueueFolder()); File.WriteAllText(RunAllFile(), ""); } catch (Exception) { }
            }
            else StartBackground(true);
            return QueueList("Started. SolidWorks takes a minute or two to start in the background.");
        }

        // Sets the scheduled task's triggers to the waiting jobs' times (one each, as this user while signed in,
        // waking the computer); with none waiting, removes it.
        private static void ScheduleExports()
        {
            using (var mutex = new Mutex(false, @"Local\RRay.Export.Schedule"))
            {
                try { mutex.WaitOne(10000); } catch (AbandonedMutexException) { }
                try
                {
                    int exit;
                    var times = QueuedJobs().Select(file => RunTime(RunAtOf(file))).Where(time => time != null)
                        .Select(time => time.Value).Where(time => time > DateTime.Now).Distinct().OrderBy(time => time).Take(48).ToList();
                    if (times.Count == 0)
                    {
                        if (TaskScheduled()) Schtasks("/Delete /TN \"" + ScheduledTaskName + "\" /F", out exit);
                        return;
                    }
                    string worker = WorkerPath();
                    string user = System.Environment.UserDomainName + "\\" + System.Environment.UserName;
                    Directory.CreateDirectory(QueueFolder());
                    string xmlFile = Path.Combine(QueueFolder(), "task-" + Guid.NewGuid().ToString("N") + ".xml");
                    File.WriteAllText(xmlFile, TaskXml(worker, times, user), Encoding.Unicode);
                    string said = Schtasks("/Create /TN \"" + ScheduledTaskName + "\" /XML \"" + xmlFile + "\" /F", out exit);
                    try { File.Delete(xmlFile); } catch (Exception) { }
                    if (exit != 0) throw new InvalidOperationException(said.Length > 0 ? said : "schtasks ended with " + exit);
                }
                finally { try { mutex.ReleaseMutex(); } catch (Exception) { } }
            }
        }

        internal static string TaskXml(string worker, IEnumerable<DateTime> times, string user)
        {
            Func<string, string> escape = text => System.Security.SecurityElement.Escape(text);
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Description>RRay Export: runs the exports set for later, in a SolidWorks of its own, out of sight.</Description></RegistrationInfo>\r\n" +
                "  <Triggers>" + String.Concat(times.Select(time => "<TimeTrigger><StartBoundary>" +
                    time.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + "</StartBoundary><Enabled>true</Enabled></TimeTrigger>")) + "</Triggers>\r\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
                "  <Settings><MultipleInstancesPolicy>Queue</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable>" +
                "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable><IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>" +
                "<AllowStartOnDemand>true</AllowStartOnDemand><Enabled>true</Enabled><Hidden>false</Hidden><RunOnlyIfIdle>false</RunOnlyIfIdle>" +
                "<WakeToRun>true</WakeToRun><ExecutionTimeLimit>PT14H</ExecutionTimeLimit><Priority>7</Priority></Settings>\r\n" +
                "  <Actions Context=\"Author\"><Exec><Command>" + escape(worker) + "</Command><Arguments>--due</Arguments><WorkingDirectory>" +
                escape(Path.GetDirectoryName(worker)) + "</WorkingDirectory></Exec></Actions>\r\n" +
                "</Task>\r\n";
        }

        private static bool TaskScheduled()
        {
            try
            {
                int exit;
                Schtasks("/Query /TN \"" + ScheduledTaskName + "\"", out exit);
                return exit == 0;
            }
            catch (Exception) { return false; }
        }

        // Runs Windows' schtasks.exe; returns what it said.
        private static string Schtasks(string arguments, out int exit)
        {
            var info = new ProcessStartInfo(Path.Combine(System.Environment.SystemDirectory, "schtasks.exe"), arguments) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var process = Process.Start(info))
            {
                var error = new StringBuilder();
                var output = new StringBuilder();
                process.OutputDataReceived += (sender, args) => { if (args.Data != null) lock (output) output.AppendLine(args.Data); };
                process.ErrorDataReceived += (sender, args) => { if (args.Data != null) lock (error) error.AppendLine(args.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(30000)) { try { process.Kill(); } catch (Exception) { } exit = -1; return "schtasks didn't answer."; }
                process.WaitForExit();
                exit = process.ExitCode;
                return (error + " " + output).Trim().Replace("ERROR: ", "");
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        // In the background program (RRay.Export.Worker.exe)
        // ---------------------------------------------------------------------------------------------------------

        // Entry point for secondary parallel worker shards spawned by RunParallelJob (RRay.Export.Worker.exe --shard).
        // Does not acquire QueueMutex (the primary worker owns it) and exits its SolidWorks instance as soon as the shard ends.
        public static int RunShard(string jobFile, string resultFile, string stopFile, string workerTag)
        {
            if (!String.IsNullOrEmpty(workerTag)) ExportLog.SetSuffix("-w" + workerTag);
            try { IOleMessageFilter previous; CoRegisterMessageFilter(new RetryFilter(), out previous); }
            catch (Exception) { }
            var addIn = new AddIn();
            var over = new ManualResetEvent(false);
            addIn.WatchBackgroundSolidWorks(over);
            var serializer = Serializer();
            try
            {
                var job = serializer.Deserialize<BackgroundJob>(File.ReadAllText(jobFile));
                string answer = addIn.RunJob(job, stopFile, message => {
                    try { Console.Out.WriteLine(serializer.Serialize(message)); Console.Out.Flush(); }
                    catch (Exception) { }
                });
                File.WriteAllText(resultFile, answer ?? "", new UTF8Encoding(false));
                return 0;
            }
            catch (Exception error)
            {
                ExportLog.Note("Shard worker stopped: " + error);
                try
                {
                    string fallback = serializer.Serialize(new { type = "exported", ok = false, warning = error.Message, results = new object[0] });
                    File.WriteAllText(resultFile, fallback, new UTF8Encoding(false));
                }
                catch (Exception) { }
                return 1;
            }
            finally
            {
                addIn.CloseBackgroundSolidWorks();
                over.Set();
                ExportLog.FlushAndClose();
            }
        }

        // The background program's work (RRay.Export.Worker.exe --now / --due, --all for Run now, or --warm to pre-start SolidWorks):
        // runs the waiting jobs, oldest first: the ones due (to run now, or their time has come), or with `everything` all of them.
        // Waits its turn if another is running. Keeps its SolidWorks for KeepWarm after the last job, taking any job
        // that falls due in that time.
        public static int RunQueue(bool everything, string warmExecutable = null)
        {
            UseNotificationIdentity();
            bool warmOnly = !String.IsNullOrEmpty(warmExecutable);
            using (var mutex = new Mutex(false, QueueMutex))
            {
                // Pre-warming exits immediately if another worker already owns the queue.
                if (warmOnly)
                {
                    try { if (!mutex.WaitOne(0)) return 0; }
                    catch (AbandonedMutexException) { }
                }
                else
                {
                    try { mutex.WaitOne(); }
                    catch (AbandonedMutexException) { }   // a background program that ended without letting go: its turn is over
                }
                try
                {
                    // SolidWorks turns calls away while it's busy; the filter has them tried again (Background.cs).
                    try { IOleMessageFilter previous; CoRegisterMessageFilter(new RetryFilter(), out previous); }
                    catch (Exception) { }
                    var addIn = new AddIn();
                    var over = new ManualResetEvent(false);
                    addIn.WatchBackgroundSolidWorks(over);
                    var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var runNow = everything ? new HashSet<string>(QueuedJobs(), StringComparer.OrdinalIgnoreCase) : null;
                    try { if (File.Exists(RunAllFile())) File.Delete(RunAllFile()); } catch (Exception) { }
                    if (warmOnly && addIn.backgroundSolidWorks == null)
                    {
                        try
                        {
                            ExportLog.Start("Pre-warming background SolidWorks");
                            addIn.backgroundSolidWorks = addIn.StartSolidWorks(warmExecutable);
                            addIn.backgroundParts = 0;
                        }
                        catch (Exception error)
                        {
                            ExportLog.Note("Pre-warm skipped: " + error.Message);
                        }
                        finally { ExportLog.FlushAndClose(); }
                    }
                    var idle = Stopwatch.StartNew();
                    try
                    {
                        while (true)
                        {
                            if (File.Exists(QuitWorkerFile()))
                            {
                                try { File.Delete(QuitWorkerFile()); } catch (Exception) { }
                                break;
                            }
                            if (File.Exists(RunAllFile()))
                            {
                                try { File.Delete(RunAllFile()); } catch (Exception) { }
                                if (runNow == null) runNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var file in QueuedJobs()) runNow.Add(file);
                            }
                            string next = QueuedJobs().FirstOrDefault(file => !tried.Contains(file) && ((runNow != null && runNow.Contains(file)) || Due(file)));
                            if (next != null)
                            {
                                tried.Add(next);
                                addIn.RunQueuedJob(next);
                                idle.Restart();
                                continue;
                            }
                            if (addIn.backgroundSolidWorks == null || idle.Elapsed > KeepWarm) break;
                            Thread.Sleep(2000);
                        }
                    }
                    finally
                    {
                        addIn.CloseBackgroundSolidWorks();
                        over.Set();
                        EndNotifications();
                    }
                }
                finally
                {
                    try { File.Delete(RunningFile()); } catch (Exception) { }
                    mutex.ReleaseMutex();
                }
            }
            return 0;
        }

        private void RunQueuedJob(string file)
        {
            var serializer = Serializer();
            string id = JobId(file);
            var result = new JobResult { Id = id, Title = Path.GetFileName(file), Started = NowText(), Failures = new List<JobFailure>() };
            var running = new RunningJob { Id = id, Title = result.Title, Text = "Starting...", Since = result.Started };
            BackgroundJob job = null;
            var lastWritten = Stopwatch.StartNew();
            Action<bool> writeRunning = always => {
                if (!always && lastWritten.Elapsed < TimeSpan.FromMilliseconds(750)) return;
                try
                {
                    string temporary = RunningFile() + ".tmp";
                    File.WriteAllText(temporary, serializer.Serialize(running), new UTF8Encoding(false));
                    File.Copy(temporary, RunningFile(), true);
                    try { File.Delete(temporary); } catch (Exception) { }
                }
                catch (Exception) { }
                lastWritten.Restart();
            };
            try
            {
                job = serializer.Deserialize<BackgroundJob>(File.ReadAllText(file));
                result.Title = running.Title = job.Title ?? Path.GetFileName(job.Document);
                result.Document = job.Document;
                result.Files = running.Total = job.Outputs == null ? 0 : job.Outputs.Length;
                result.Queued = job.Queued;
                writeRunning(true);
                // The export's progress, kept for the window and the Exports page.
                Action<object> say = message => {
                    try
                    {
                        var said = serializer.Deserialize<Dictionary<string, object>>(serializer.Serialize(message));
                        object value;
                        if (said == null || !said.TryGetValue("type", out value) || (value as string) != "progress") return;
                        if (said.TryGetValue("done", out value) && value is int) running.Done = (int)value;
                        if (said.TryGetValue("total", out value) && value is int && (int)value > 0) running.Total = (int)value;
                        if (said.TryGetValue("text", out value) && value is string && ((string)value).Length > 0) running.Text = (string)value;
                        else if (said.TryGetValue("file", out value) && value is string)
                            running.Text = "Exported " + running.Done + " of " + running.Total + ": " + Path.GetFileName((string)value);
                        writeRunning(false);
                    }
                    catch (Exception) { }
                };
                string answer = RunJob(job, StopFile(id), say);
                result.Answer = answer;
                ReadAnswer(answer, result);
            }
            catch (Exception error)
            {
                ExportLog.Note("The export of " + result.Title + " stopped: " + error);
                result.Ok = false;
                result.Error = error.Message;
            }
            result.Finished = NowText();
            try
            {
                Directory.CreateDirectory(DoneFolder());
                File.WriteAllText(DoneFile(id), serializer.Serialize(result), new UTF8Encoding(false));
                // The job's own file is kept with its result, for Retry failed.
                try { File.Copy(file, DoneJobFile(id), true); } catch (Exception) { }
                foreach (var old in DoneResults().Skip(ResultsKept))
                    try
                    {
                        File.Delete(old);
                        File.Delete(Path.ChangeExtension(old, null) + ".job.json");
                    }
                    catch (Exception) { }
            }
            catch (Exception error) { ExportLog.Note("The export's result couldn't be written: " + error.Message); }
            try { File.Delete(file); } catch (Exception error) { ExportLog.Note("The job " + file + " couldn't be removed: " + error.Message); }
            try { File.Delete(StopFile(id)); } catch (Exception) { }
            try { File.Delete(RunningFile()); } catch (Exception) { }

            // A repeating export goes back on the list for its next time.
            string repeat = job == null ? null : RepeatOf(job.Repeat);
            if (repeat != null)
                try
                {
                    var last = RunTime(job.RunAt) ?? DateTime.Now;
                    var next = NextRun(last, repeat, DateTime.Now);
                    job.RunAt = next.ToString(RunAtFormat, CultureInfo.InvariantCulture);
                    job.Queued = NowText();
                    job.Replan = true;
                    File.WriteAllText(JobFile(NewJobId()), serializer.Serialize(job), new UTF8Encoding(false));
                    ExportLog.Note("It repeats " + SpokenRepeat(repeat) + "; next at " + next.ToString("ddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ".");
                    ScheduleExports();
                }
                catch (Exception error) { ExportLog.Note("The next run of a repeating export couldn't be set: " + error.Message); }

            // A notification, unless turned off.
            if (job == null || job.Settings == null || job.Settings.NotifyWhenDone)
            {
                bool ok = result.Error == null && result.Failed == 0 && (result.Message ?? "").IndexOf("before cutting", StringComparison.Ordinal) < 0;
                string text = result.Error != null ? "Stopped: " + result.Error : result.Message;
                if (repeat != null) text += " Next: " + SpokenWhen(RunTime(job.RunAt) ?? DateTime.Now, DateTime.Now) + ".";
                // The folder's last three parts: a notification has room for a few lines, and clicking it opens the folder.
                if (!String.IsNullOrEmpty(result.Folder) && text != null) text = text.Replace(result.Folder, ShortFolder(result.Folder));
                NotifyFinished(result.Title, ok, text, result.Folder);
            }
        }

        // What an export's answer (Summarize) says, into a job's result.
        private static void ReadAnswer(string answer, JobResult result)
        {
            var said = Serializer().Deserialize<Dictionary<string, object>>(answer);
            object value;
            result.Ok = said.TryGetValue("ok", out value) && value is bool && (bool)value;
            string message = said.TryGetValue("message", out value) ? value as string : null;
            string warning = said.TryGetValue("warning", out value) ? value as string : null;
            result.Message = String.Join(" ", new[] { message, warning }.Where(text => !String.IsNullOrEmpty(text)));
            result.Folder = said.TryGetValue("folder", out value) ? value as string : null;
            if (result.Failures == null) result.Failures = new List<JobFailure>();
            if (said.TryGetValue("results", out value) && value is IEnumerable)
                foreach (var item in (IEnumerable)value)
                {
                    var one = item as Dictionary<string, object>;
                    if (one == null) continue;
                    string status = one.TryGetValue("status", out value) ? value as string : null;
                    if (status == "ok") result.Written++;
                    else if (status == "skipped") result.Skipped++;
                    else if (status == "failed")
                    {
                        result.Failed++;
                        if (result.Failures.Count < 50)
                            result.Failures.Add(new JobFailure {
                                File = one.TryGetValue("file", out value) ? value as string : "",
                                Message = one.TryGetValue("message", out value) ? value as string : ""
                            });
                    }
                }
        }

        // A stream that hands each line written to it (UTF-8) to `line`.
        private sealed class LineStream : Stream
        {
            private readonly Action<string> line;
            private readonly List<byte> pending = new List<byte>();

            public LineStream(Action<string> line) { this.line = line; }

            public override void Write(byte[] buffer, int offset, int count)
            {
                for (int i = offset; i < offset + count; i++)
                {
                    if (buffer[i] == (byte)'\n')
                    {
                        string text = Encoding.UTF8.GetString(pending.ToArray()).TrimEnd('\r');
                        pending.Clear();
                        if (text.Length > 0) line(text);
                    }
                    else pending.Add(buffer[i]);
                }
            }

            public override bool CanRead { get { return false; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override long Length { get { return 0; } }
            public override long Position { get { return 0; } set { } }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
        }
    }
}
