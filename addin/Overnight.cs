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
    // Overnight exports: the window's Tonight button adds the export to a list (a job file in
    // %LOCALAPPDATA%\AutoExport\overnight), and a Windows scheduled task ("Auto Export overnight") starts the background
    // program with --overnight at the chosen time each night. It runs the waiting jobs one after another, each as a
    // background export (Background.cs), and keeps what came of each in overnight\done for the window's Overnight page.
    // The task runs as the signed-in user, only while they're signed in (a locked computer is fine), and wakes the
    // computer from sleep; with nothing waiting it ends at once.
    public sealed partial class AddIn
    {
        private const string OvernightTaskName = "Auto Export overnight";
        private const string OvernightMutex = @"Local\AutoExport.Overnight";
        private const string DefaultOvernightTime = "22:00";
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

        private sealed class OvernightSchedule
        {
            public string Time { get; set; }
        }

        private static string OvernightFolder() { return Path.Combine(AppDataFolder(), "overnight"); }
        private static string OvernightDoneFolder() { return Path.Combine(OvernightFolder(), "done"); }
        private static string OvernightRunningFile() { return Path.Combine(OvernightFolder(), "running.json"); }
        private static string OvernightScheduleFile() { return Path.Combine(OvernightFolder(), "schedule.json"); }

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

        // The start time, "HH:mm" (24-hour).
        private static string OvernightTime()
        {
            try
            {
                if (File.Exists(OvernightScheduleFile()))
                {
                    var saved = Serializer().Deserialize<OvernightSchedule>(File.ReadAllText(OvernightScheduleFile()));
                    if (saved != null && ValidTime(saved.Time)) return NormalTime(saved.Time);
                }
            }
            catch (Exception) { }
            return DefaultOvernightTime;
        }

        internal static bool ValidTime(string time)
        {
            return time != null && Regex.IsMatch(time.Trim(), "^([01]?[0-9]|2[0-3]):[0-5][0-9]$");
        }

        internal static string NormalTime(string time)
        {
            var parts = time.Trim().Split(':');
            return Int32.Parse(parts[0], CultureInfo.InvariantCulture).ToString("00", CultureInfo.InvariantCulture) + ":" + parts[1];
        }

        // "10:00 PM"
        internal static string SpokenTime(string time)
        {
            var parts = NormalTime(time).Split(':');
            return DateTime.Today.AddHours(Int32.Parse(parts[0], CultureInfo.InvariantCulture)).AddMinutes(Int32.Parse(parts[1], CultureInfo.InvariantCulture))
                .ToString("h:mm tt", CultureInfo.InvariantCulture);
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

        private object QueueExport(Session current, Request message, ExportSettings settings)
        {
            var job = MakeJob(current, message, settings);
            // Nobody's there to see the folder open at night.
            job.Settings = job.Settings.Clean();
            job.Settings.OpenFolder = false;
            Directory.CreateDirectory(OvernightFolder());
            string id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            File.WriteAllText(Path.Combine(OvernightFolder(), id + ".job.json"), Serializer().Serialize(job), new UTF8Encoding(false));
            string time = OvernightTime();
            string warning = null;
            try { ScheduleOvernight(time); }
            catch (Exception error)
            {
                warning = "Windows didn't schedule the overnight run (" + error.Message + "). Open Overnight and choose Run now, or set the time again.";
            }
            int waiting = QueuedJobs().Length;
            return new {
                type = "queued",
                message = Plural(job.Outputs.Length, "file") + " from " + job.Title + " added to the overnight exports" +
                    (waiting > 1 ? " (" + waiting + " jobs waiting)" : "") + ". They start at " + SpokenTime(time) + ".",
                warning
            };
        }

        private object OvernightList(string message)
        {
            var serializer = Serializer();
            OvernightRunning running = null;
            bool runningNow = OvernightRunningNow();
            if (runningNow)
            {
                try { running = serializer.Deserialize<OvernightRunning>(File.ReadAllText(OvernightRunningFile())); }
                catch (Exception) { running = new OvernightRunning { Text = "Starting..." }; }
            }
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
                        running = running != null && running.Id == id
                    });
                }
                catch (Exception) { jobs.Add(new { id, title = Path.GetFileName(file), document = "", files = 0, queued = "", running = false }); }
            }
            var done = new List<OvernightResult>();
            if (Directory.Exists(OvernightDoneFolder()))
                foreach (var file in Directory.GetFiles(OvernightDoneFolder(), "*.json").OrderByDescending(file => file, StringComparer.OrdinalIgnoreCase).Take(20))
                    try { done.Add(serializer.Deserialize<OvernightResult>(File.ReadAllText(file))); }
                    catch (Exception) { }
            return new {
                type = "queue", message, time = OvernightTime(), scheduled = OvernightScheduled(), running, jobs, done
            };
        }

        private object RemoveQueued(string id)
        {
            if (String.IsNullOrEmpty(id) || !Regex.IsMatch(id, "^[0-9-]+$")) throw new InvalidOperationException("That overnight job wasn't found.");
            string file = Path.Combine(OvernightFolder(), id + ".job.json");
            if (OvernightRunningNow())
            {
                try
                {
                    var running = Serializer().Deserialize<OvernightRunning>(File.ReadAllText(OvernightRunningFile()));
                    if (running != null && running.Id == id) throw new InvalidOperationException("That job is being exported now, so it can't be removed.");
                }
                catch (InvalidOperationException) { throw; }
                catch (Exception) { }
            }
            if (File.Exists(file)) File.Delete(file);
            return OvernightList("Removed.");
        }

        private object SetOvernightTime(string time)
        {
            if (!ValidTime(time)) throw new InvalidOperationException("Choose a start time, such as 10:00 PM.");
            time = NormalTime(time);
            Directory.CreateDirectory(OvernightFolder());
            File.WriteAllText(OvernightScheduleFile(), Serializer().Serialize(new OvernightSchedule { Time = time }), new UTF8Encoding(false));
            ScheduleOvernight(time);
            return OvernightList("Overnight exports start at " + SpokenTime(time) + " each night.");
        }

        // Starts the waiting jobs now, through the scheduled task (so they run apart from this SolidWorks); started
        // directly if Windows won't.
        private object RunOvernightNow()
        {
            if (OvernightRunningNow()) throw new InvalidOperationException("The overnight exports are already running.");
            if (QueuedJobs().Length == 0) throw new InvalidOperationException("Nothing is waiting. Check files in the main window and click Tonight.");
            int exit;
            string said = "";
            try
            {
                ScheduleOvernight(OvernightTime());
                said = Schtasks("/Run /TN \"" + OvernightTaskName + "\"", out exit);
            }
            catch (Exception error) { exit = -1; said = error.Message; }
            if (exit != 0)
            {
                ExportLog.Note("Windows didn't start the overnight task (" + said + "); starting it directly.");
                string executable = WorkerPath();
                Process.Start(new ProcessStartInfo(executable, "--overnight") {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)
                });
            }
            return OvernightList("Started. SolidWorks takes a minute or two to start in the background.");
        }

        // Creates (or updates) the scheduled task: daily at `time`, as this user while signed in, waking the computer.
        private static void ScheduleOvernight(string time)
        {
            string worker = WorkerPath();
            var parts = NormalTime(time).Split(':');
            var next = DateTime.Today.AddHours(Int32.Parse(parts[0], CultureInfo.InvariantCulture)).AddMinutes(Int32.Parse(parts[1], CultureInfo.InvariantCulture));
            if (next <= DateTime.Now) next = next.AddDays(1);
            string user = System.Environment.UserDomainName + "\\" + System.Environment.UserName;
            string xml = TaskXml(worker, next, user);
            Directory.CreateDirectory(OvernightFolder());
            string xmlFile = Path.Combine(OvernightFolder(), "task.xml");
            File.WriteAllText(xmlFile, xml, Encoding.Unicode);
            int exit;
            string said = Schtasks("/Create /TN \"" + OvernightTaskName + "\" /XML \"" + xmlFile + "\" /F", out exit);
            try { File.Delete(xmlFile); } catch (Exception) { }
            if (exit != 0) throw new InvalidOperationException(said.Length > 0 ? said : "schtasks ended with " + exit);
        }

        internal static string TaskXml(string worker, DateTime start, string user)
        {
            Func<string, string> escape = text => System.Security.SecurityElement.Escape(text);
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Description>Auto Export: runs the exports added with Tonight, in a SolidWorks of its own, out of sight.</Description></RegistrationInfo>\r\n" +
                "  <Triggers><CalendarTrigger><StartBoundary>" + start.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) +
                "</StartBoundary><Enabled>true</Enabled><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger></Triggers>\r\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
                "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>false</StartWhenAvailable>" +
                "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable><IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>" +
                "<AllowStartOnDemand>true</AllowStartOnDemand><Enabled>true</Enabled><Hidden>false</Hidden><RunOnlyIfIdle>false</RunOnlyIfIdle>" +
                "<WakeToRun>true</WakeToRun><ExecutionTimeLimit>PT14H</ExecutionTimeLimit><Priority>7</Priority></Settings>\r\n" +
                "  <Actions Context=\"Author\"><Exec><Command>" + escape(worker) + "</Command><Arguments>--overnight</Arguments><WorkingDirectory>" +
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

        public static int RunOvernight()
        {
            bool mine;
            using (var mutex = new Mutex(true, OvernightMutex, out mine))
            {
                if (!mine) return 3;   // already running
                try
                {
                    // SolidWorks turns calls away while it's busy; the filter has them tried again (Background.cs).
                    try { IOleMessageFilter previous; CoRegisterMessageFilter(new RetryFilter(), out previous); }
                    catch (Exception) { }
                    var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    // Jobs added while it runs are picked up too.
                    while (true)
                    {
                        string next = QueuedJobs().FirstOrDefault(file => !tried.Contains(file));
                        if (next == null) break;
                        tried.Add(next);
                        RunOvernightJob(next);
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

        private static void RunOvernightJob(string file)
        {
            var serializer = Serializer();
            string id = JobId(file);
            var result = new OvernightResult { Id = id, Title = Path.GetFileName(file), Started = NowText(), Failures = new List<OvernightFailure>() };
            var running = new OvernightRunning { Id = id, Title = result.Title, Text = "Starting...", Since = result.Started };
            var lastWritten = Stopwatch.StartNew();
            Action<bool> writeRunning = always => {
                if (!always && lastWritten.Elapsed < TimeSpan.FromSeconds(2)) return;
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
                // The export's progress, which the window would have shown, kept for the Overnight page instead.
                var output = new StreamWriter(new LineStream(line => {
                    try
                    {
                        var said = serializer.Deserialize<Dictionary<string, object>>(line);
                        object value;
                        if (said == null || !said.TryGetValue("type", out value) || (value as string) != "progress") return;
                        if (said.TryGetValue("done", out value) && value is int) running.Done = (int)value;
                        if (said.TryGetValue("total", out value) && value is int) running.Total = (int)value;
                        if (said.TryGetValue("text", out value) && value is string && ((string)value).Length > 0) running.Text = (string)value;
                        writeRunning(false);
                    }
                    catch (Exception) { }
                }), new UTF8Encoding(false)) { AutoFlush = true };
                Action<object> say = message => { try { output.WriteLine(serializer.Serialize(message)); } catch (Exception) { } };
                string answer = new AddIn().RunJob(job, output, say, false);
                ReadAnswer(answer, result);
            }
            catch (Exception error)
            {
                ExportLog.Note("The overnight export of " + result.Title + " stopped: " + error);
                result.Ok = false;
                result.Error = error.Message;
            }
            result.Finished = NowText();
            try
            {
                Directory.CreateDirectory(OvernightDoneFolder());
                File.WriteAllText(Path.Combine(OvernightDoneFolder(), id + ".json"), serializer.Serialize(result), new UTF8Encoding(false));
                foreach (var old in Directory.GetFiles(OvernightDoneFolder(), "*.json").OrderByDescending(name => name, StringComparer.OrdinalIgnoreCase).Skip(OvernightResultsKept))
                    try { File.Delete(old); } catch (Exception) { }
            }
            catch (Exception error) { ExportLog.Note("The overnight result couldn't be written: " + error.Message); }
            try { File.Delete(file); } catch (Exception error) { ExportLog.Note("The overnight job " + file + " couldn't be removed: " + error.Message); }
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
