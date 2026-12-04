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

namespace AutoExport
{
    // The list of exports (%LOCALAPPDATA%\AutoExport\overnight). Export (and Batch) add a job to run now, or at a
    // chosen time, saving changed documents first. A job to run now starts the background program
    // (AutoExport.Worker.exe --now); for a job at a time, a Windows scheduled task ("Auto Export scheduled") has a
    // trigger at each waiting job's time, which starts the background program then, waking the computer from sleep
    // (a time missed while it was off runs as soon as it's back). The background program runs the jobs that are due,
    // one after another (Background.cs), one at a time (the others wait their turn), keeping its SolidWorks between
    // jobs and for a while after. What came of each job is kept in overnight\done, for the window (which follows the
    // export it started now) and the Exports page. The task runs as the signed-in user, only while they're signed in
    // (a locked computer is fine).
    public sealed partial class AddIn
    {
        private const string OvernightTaskName = "Auto Export scheduled";
        // The earlier daily task (Tonight's), removed when the task is next set.
        private const string OldOvernightTaskName = "Auto Export overnight";
        private const string OvernightMutex = @"Local\AutoExport.Overnight";
        private const string RunAtFormat = "yyyy-MM-dd'T'HH:mm:ss";
        private const int OvernightResultsKept = 50;

        private sealed class OvernightResult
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
            public List<OvernightFailure> Failures { get; set; }
            // The export's answer (JSON), for the window that started it; null when the job stopped with an error.
            public string Answer { get; set; }
        }

        private sealed class OvernightFailure
        {
            public string File { get; set; }
            public string Message { get; set; }
        }

        private sealed class OvernightRunning
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public int Done { get; set; }
            public int Total { get; set; }
            public string Text { get; set; }
            public string Since { get; set; }
        }

        private static string OvernightFolder() { return Path.Combine(AppDataFolder(), "overnight"); }
        private static string OvernightDoneFolder() { return Path.Combine(OvernightFolder(), "done"); }
        private static string OvernightRunningFile() { return Path.Combine(OvernightFolder(), "running.json"); }

        private static string NowText() { return DateTime.Now.ToString("s", CultureInfo.InvariantCulture); }

        // The waiting jobs, oldest first.
        private static string[] QueuedJobs()
        {
            string folder = OvernightFolder();
            if (!Directory.Exists(folder)) return new string[0];
            return Directory.GetFiles(folder, "*.job.json").OrderBy(file => file, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static string JobId(string file)
        {
            string name = Path.GetFileName(file);
            return name.EndsWith(".job.json", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - ".job.json".Length) : name;
        }

        // When a job runs: null for now, else the time ("2026-12-03T17:00:00", local). An older Tonight job runs at the
        // next 10 PM it's waited for.
        internal static DateTime? RunTime(string runAt)
        {
            if (String.IsNullOrEmpty(runAt) || runAt == "now") return null;
            DateTime time;
            if (DateTime.TryParseExact(runAt, RunAtFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) return time;
            return DateTime.Today.AddHours(22);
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

        // Whether a job is due: to run now, or its time has come.
        private static bool Due(string file)
        {
            var time = RunTime(RunAtOf(file));
            return time == null || time.Value <= DateTime.Now.AddMinutes(1);
        }

        // When the overnight program is running (it holds the mutex while it runs).
        private static bool OvernightRunningNow()
        {
            try
            {
                using (Mutex.OpenExisting(OvernightMutex)) return true;
            }
            catch (Exception) { return false; }
        }

        // ---------------------------------------------------------------------------------------------------------
        // In the add-in: the window's Tonight button and Overnight page
        // ---------------------------------------------------------------------------------------------------------

        private static string StopFile(string id) { return Path.Combine(OvernightFolder(), id + ".stop"); }
        private static string DoneFile(string id) { return Path.Combine(OvernightDoneFolder(), id + ".json"); }
        private static string JobFile(string id) { return Path.Combine(OvernightFolder(), id + ".job.json"); }

        // Adds the window's export to the list: to run now, or at `time`. Changed documents are saved first (the
        // background SolidWorks exports what's on disk). Returns the job's id.
        private string AddJob(Session current, Request message, ExportSettings settings, DateTime? time, List<string> notes)
        {
            var job = MakeJob(current, message, settings, notes);
            job.RunAt = time == null ? "now" : time.Value.ToString(RunAtFormat, CultureInfo.InvariantCulture);
            if (time != null)
            {
                // Nobody may be there to see the folder open later.
                job.Settings = job.Settings.Clean();
                job.Settings.OpenFolder = false;
            }
            Directory.CreateDirectory(OvernightFolder());
            string id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            while (File.Exists(JobFile(id)) || File.Exists(DoneFile(id))) { Thread.Sleep(2); id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture); }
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

        // Export now: saved, added to the list to run now, and started; the window is told how it goes (FollowJob).
        private object ExportNow(Session current, Request message, ExportSettings settings)
        {
            var notes = new List<string>();
            string id = AddJob(current, message, settings, null, notes);
            StartBackground(false);
            current.FollowingId = id;
            FollowJob(current, id);
            int files = (message.Outputs ?? new Output[0]).Length;
            return new {
                type = "queued", id, later = false,
                message = String.Join(" ", notes.Concat(new[] { "Exporting " + Plural(files, "file") + " in the background. You can keep working in SolidWorks." })),
                warning = (string)null
            };
        }

        // Export later: saved, and added to the list for `time`, which Windows is asked to start then.
        private object ExportLater(Session current, Request message, ExportSettings settings, DateTime time)
        {
            var notes = new List<string>();
            string id = AddJob(current, message, settings, time, notes);
            string warning = null;
            try { ScheduleExports(); }
            catch (Exception error)
            {
                warning = "Windows didn't schedule it (" + error.Message + "). Open Exports and choose Run now, or export again.";
            }
            int files = (message.Outputs ?? new Output[0]).Length;
            return new {
                type = "queued", id, later = true,
                message = String.Join(" ", notes.Concat(new[] { Plural(files, "file") + " from " + current.DocumentTitle + " will export at " +
                    SpokenWhen(time, DateTime.Now) + ", in the background. Exports shows what's waiting." })),
                warning
            };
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

        // Tells the window how job `id` goes: its progress while it runs, then its answer. On a thread of its own,
        // reading the list's files, until the job is done or the window closes.
        private static void FollowJob(Session current, string id)
        {
            new Thread(() => {
                var serializer = Serializer();
                string last = null;
                var started = Stopwatch.StartNew();
                Action<object> push = message => {
                    try { lock (current.InputLock) current.Input.WriteLine(serializer.Serialize(message)); } catch (Exception) { }
                };
                while (true)
                {
                    Thread.Sleep(1000);
                    try { if (current.Process == null || current.Process.HasExited) return; } catch (Exception) { return; }
                    if (File.Exists(DoneFile(id)))
                    {
                        OvernightResult result = null;
                        for (int attempt = 0; attempt < 5 && result == null; attempt++)
                        {
                            try { result = serializer.Deserialize<OvernightResult>(File.ReadAllText(DoneFile(id))); }
                            catch (Exception) { Thread.Sleep(300); }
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
                        Thread.Sleep(1500);   // just finished: the result is being written
                        if (File.Exists(DoneFile(id))) continue;
                        push(new { type = "finished", push = true, id, answer = new { type = "error", message = "The export was stopped before it started." } });
                        return;
                    }
                    OvernightRunning running = null;
                    try { if (File.Exists(OvernightRunningFile())) running = serializer.Deserialize<OvernightRunning>(File.ReadAllText(OvernightRunningFile())); }
                    catch (Exception) { }
                    object progress;
                    if (running != null && running.Id == id)
                        progress = new { type = "progress", push = true, id, done = running.Done, total = running.Total, text = running.Text };
                    else if (!OvernightRunningNow() && started.Elapsed > TimeSpan.FromSeconds(60))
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
                }
            }) { IsBackground = true, Name = "Auto Export follower" }.Start();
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
            if (!OvernightRunningNow()) return null;
            try
            {
                var running = Serializer().Deserialize<OvernightRunning>(File.ReadAllText(OvernightRunningFile()));
                return running == null ? null : running.Id;
            }
            catch (Exception) { return null; }
        }

        // A waiting job's RunAt: "now" or its time (RunTime reads it).
        private static string RunAtOf(string file)
        {
            try
            {
                var job = Serializer().Deserialize<BackgroundJob>(File.ReadAllText(file));
                return job == null ? "now" : job.RunAt;
            }
            catch (Exception) { return "now"; }
        }

        private object OvernightList(string message)
        {
            var serializer = Serializer();
            OvernightRunning running = null;
            if (OvernightRunningNow() && File.Exists(OvernightRunningFile()))
                try { running = serializer.Deserialize<OvernightRunning>(File.ReadAllText(OvernightRunningFile())); }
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
                        running = running != null && running.Id == id
                    });
                }
                catch (Exception) { jobs.Add(new { id, title = Path.GetFileName(file), document = "", files = 0, queued = "", runAt = "now", running = false }); }
            }
            var done = new List<object>();
            if (Directory.Exists(OvernightDoneFolder()))
                foreach (var file in Directory.GetFiles(OvernightDoneFolder(), "*.json").OrderByDescending(file => file, StringComparer.OrdinalIgnoreCase).Take(20))
                    try
                    {
                        var result = serializer.Deserialize<OvernightResult>(File.ReadAllText(file));
                        // The window doesn't need each file's answer here.
                        done.Add(new {
                            result.Id, result.Title, result.Document, result.Files, result.Queued, result.Started, result.Finished,
                            result.Ok, result.Written, result.Skipped, result.Failed, result.Message, result.Folder, result.Error, result.Failures
                        });
                    }
                    catch (Exception) { }
            return new {
                type = "queue", message, scheduled = OvernightScheduled(), running, jobs, done
            };
        }

        // Removes a waiting job, or stops the running one after the file being written.
        private object RemoveQueued(string id)
        {
            if (String.IsNullOrEmpty(id) || !Regex.IsMatch(id, "^[0-9-]+$")) throw new InvalidOperationException("That export wasn't found.");
            if (RunningJobId() == id)
            {
                File.WriteAllText(StopFile(id), "stop");
                return OvernightList("Stopping after the file being written...");
            }
            if (File.Exists(JobFile(id))) File.Delete(JobFile(id));
            try { ScheduleExports(); } catch (Exception) { }
            return OvernightList("Removed.");
        }

        // Run now (Exports page): every waiting job, the later ones included, starts now in the background.
        private object RunOvernightNow()
        {
            if (QueuedJobs().Length == 0) throw new InvalidOperationException("Nothing is waiting. Check files in the main window and click Export.");
            StartBackground(true);
            return OvernightList("Started. SolidWorks takes a minute or two to start in the background.");
        }

        // Sets the scheduled task's triggers to the waiting jobs' times (one each, as this user while signed in,
        // waking the computer); with none waiting, removes it. The earlier daily task goes too.
        private static void ScheduleExports()
        {
            int exit;
            Schtasks("/Delete /TN \"" + OldOvernightTaskName + "\" /F", out exit);
            var times = QueuedJobs().Select(file => RunTime(RunAtOf(file))).Where(time => time != null)
                .Select(time => time.Value).Where(time => time > DateTime.Now).Distinct().OrderBy(time => time).Take(48).ToList();
            if (times.Count == 0)
            {
                if (OvernightScheduled()) Schtasks("/Delete /TN \"" + OvernightTaskName + "\" /F", out exit);
                return;
            }
            string worker = WorkerPath();
            string user = System.Environment.UserDomainName + "\\" + System.Environment.UserName;
            Directory.CreateDirectory(OvernightFolder());
            string xmlFile = Path.Combine(OvernightFolder(), "task.xml");
            File.WriteAllText(xmlFile, TaskXml(worker, times, user), Encoding.Unicode);
            string said = Schtasks("/Create /TN \"" + OvernightTaskName + "\" /XML \"" + xmlFile + "\" /F", out exit);
            try { File.Delete(xmlFile); } catch (Exception) { }
            if (exit != 0) throw new InvalidOperationException(said.Length > 0 ? said : "schtasks ended with " + exit);
        }

        internal static string TaskXml(string worker, IEnumerable<DateTime> times, string user)
        {
            Func<string, string> escape = text => System.Security.SecurityElement.Escape(text);
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Description>Auto Export: runs the exports set for later, in a SolidWorks of its own, out of sight.</Description></RegistrationInfo>\r\n" +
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

        private static bool OvernightScheduled()
        {
            try
            {
                int exit;
                Schtasks("/Query /TN \"" + OvernightTaskName + "\"", out exit);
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
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                if (!process.WaitForExit(30000)) { try { process.Kill(); } catch (Exception) { } exit = -1; return "schtasks didn't answer."; }
                exit = process.ExitCode;
                return (error + " " + output).Trim().Replace("ERROR: ", "");
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        // In the background program (AutoExport.Worker.exe --overnight)
        // ---------------------------------------------------------------------------------------------------------

        // The background program's work (AutoExport.Worker.exe --now / --due, or --all for Run now): runs the waiting
        // jobs, oldest first: the ones due (to run now, or their time has come), or with `everything` all of them.
        // Waits its turn if another is running. Keeps its SolidWorks for KeepWarm after the last job, taking any job
        // that falls due in that time.
        public static int RunQueue(bool everything)
        {
            using (var mutex = new Mutex(false, OvernightMutex))
            {
                try { mutex.WaitOne(); }
                catch (AbandonedMutexException) { }   // a background program that ended without letting go: its turn is over
                try
                {
                    // SolidWorks turns calls away while it's busy; the filter has them tried again (Background.cs).
                    try { IOleMessageFilter previous; CoRegisterMessageFilter(new RetryFilter(), out previous); }
                    catch (Exception) { }
                    var addIn = new AddIn();
                    var over = new ManualResetEvent(false);
                    addIn.WatchBackgroundSolidWorks(over);
                    var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var idle = Stopwatch.StartNew();
                    try
                    {
                        while (true)
                        {
                            string next = QueuedJobs().FirstOrDefault(file => !tried.Contains(file) && (everything || Due(file)));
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
                    }
                }
                finally
                {
                    try { File.Delete(OvernightRunningFile()); } catch (Exception) { }
                    mutex.ReleaseMutex();
                }
            }
            return 0;
        }

        private void RunQueuedJob(string file)
        {
            var serializer = Serializer();
            string id = JobId(file);
            var result = new OvernightResult { Id = id, Title = Path.GetFileName(file), Started = NowText(), Failures = new List<OvernightFailure>() };
            var running = new OvernightRunning { Id = id, Title = result.Title, Text = "Starting...", Since = result.Started };
            var lastWritten = Stopwatch.StartNew();
            Action<bool> writeRunning = always => {
                if (!always && lastWritten.Elapsed < TimeSpan.FromMilliseconds(750)) return;
                try { File.WriteAllText(OvernightRunningFile(), serializer.Serialize(running), new UTF8Encoding(false)); } catch (Exception) { }
                lastWritten.Restart();
            };
            try
            {
                var job = serializer.Deserialize<BackgroundJob>(File.ReadAllText(file));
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
                Directory.CreateDirectory(OvernightDoneFolder());
                File.WriteAllText(DoneFile(id), serializer.Serialize(result), new UTF8Encoding(false));
                foreach (var old in Directory.GetFiles(OvernightDoneFolder(), "*.json").OrderByDescending(name => name, StringComparer.OrdinalIgnoreCase).Skip(OvernightResultsKept))
                    try { File.Delete(old); } catch (Exception) { }
            }
            catch (Exception error) { ExportLog.Note("The export's result couldn't be written: " + error.Message); }
            try { File.Delete(file); } catch (Exception error) { ExportLog.Note("The job " + file + " couldn't be removed: " + error.Message); }
            try { File.Delete(StopFile(id)); } catch (Exception) { }
            try { File.Delete(OvernightRunningFile()); } catch (Exception) { }
        }

        // What an export's answer (Summarize) says, into an overnight result.
        private static void ReadAnswer(string answer, OvernightResult result)
        {
            var said = Serializer().Deserialize<Dictionary<string, object>>(answer);
            object value;
            result.Ok = said.TryGetValue("ok", out value) && value is bool && (bool)value;
            string message = said.TryGetValue("message", out value) ? value as string : null;
            string warning = said.TryGetValue("warning", out value) ? value as string : null;
            result.Message = String.Join(" ", new[] { message, warning }.Where(text => !String.IsNullOrEmpty(text)));
            result.Folder = said.TryGetValue("folder", out value) ? value as string : null;
            if (result.Failures == null) result.Failures = new List<OvernightFailure>();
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
                            result.Failures.Add(new OvernightFailure {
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
