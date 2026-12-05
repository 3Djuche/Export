// The export queue: times, the scheduled task, job results, faults and progress.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static partial class AddInTests
{
    static void Durations()
    {
        Equal("8.4 s", Call("Duration", 8.44));
        Equal("42 s", Call("Duration", 42.2));
        Equal("3 min 12 s", Call("Duration", 192.0));
    }

    static void ExportTimes()
    {
        var now = new DateTime(2026, 12, 3, 16, 15, 0);
        Equal(null, Call("ChosenTime", "now", now));
        Equal(null, Call("ChosenTime", "", now));
        Equal(null, Call("ChosenTime", "2026-12-03T16:00:00", now));   // already here: now
        Equal(new DateTime(2026, 12, 3, 17, 0, 0), Call("ChosenTime", "2026-12-03T17:00:00", now));
        Equal(new DateTime(2026, 12, 4, 1, 0, 0), Call("ChosenTime", "2026-12-04T01:00:00", now));
        Throws(() => Call("ChosenTime", "2026-12-20T17:00:00", now), "past a week");
        Throws(() => Call("ChosenTime", "five o'clock", now), "not a time");

        Equal(null, Call("RunTime", "now"));
        Equal(null, Call("RunTime", new object[] { null }));
        Equal(new DateTime(2026, 12, 3, 17, 0, 0), Call("RunTime", "2026-12-03T17:00:00"));
        Equal(null, Call("RunTime", "tonight"));   // not a time: now

        Equal("5:00 PM", Call("SpokenWhen", new DateTime(2026, 12, 3, 17, 0, 0), now));
        Equal("tomorrow 1:00 AM", Call("SpokenWhen", new DateTime(2026, 12, 4, 1, 0, 0), now));
        Equal("Sat 9:00 AM", Call("SpokenWhen", new DateTime(2026, 12, 5, 9, 0, 0), now));
    }

    static void ScheduledTask()
    {
        string worker = @"C:\Program Files\Auto Export\AutoExport.Worker.exe";
        var times = new List<DateTime> { new DateTime(2026, 12, 3, 17, 0, 0), new DateTime(2026, 12, 4, 1, 0, 0) };
        var xml = (string)Call("TaskXml", worker, times, @"PC\Jo & <Co>");
        var document = System.Xml.Linq.XDocument.Parse(xml);
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Func<string, string> value = name => document.Descendants(ns + name).Single().Value;
        var starts = document.Descendants(ns + "TimeTrigger").Select(trigger => trigger.Element(ns + "StartBoundary").Value).ToList();
        Equal(2, starts.Count);
        Equal("2026-12-03T17:00:00", starts[0]);
        Equal("2026-12-04T01:00:00", starts[1]);
        Equal(@"PC\Jo & <Co>", value("UserId"));
        Equal("InteractiveToken", value("LogonType"));
        Equal("true", value("WakeToRun"));
        Equal("true", value("StartWhenAvailable"));   // a time missed while the computer was off runs when it's back
        Equal("false", value("DisallowStartIfOnBatteries"));
        Equal(worker, value("Command"));
        Equal("--due", value("Arguments"));
        Equal(Path.GetDirectoryName(worker), value("WorkingDirectory"));
    }

    static void JobAnswers()
    {
        var result = Activator.CreateInstance(main.GetNestedType("JobResult", Any), true);
        string answer = "{\"type\":\"exported\",\"ok\":false,\"message\":\"1 file exported in 1 min 3 s, 1 skipped (already there), 1 failed to C:\\\\Out.\"," +
            "\"folder\":\"C:\\\\Out\",\"results\":[{\"status\":\"ok\",\"file\":\"C:\\\\Out\\\\A.dxf\",\"message\":\"\"}," +
            "{\"status\":\"skipped\",\"file\":\"C:\\\\Out\\\\B.dxf\",\"message\":\"\"}," +
            "{\"status\":\"failed\",\"file\":\"C:\\\\Out\\\\C.dxf\",\"message\":\"SolidWorks closed twice while writing this file, so it was left.\"}]," +
            "\"warning\":\"The zip couldn't be written: disk full\"}";
        Call("ReadAnswer", answer, result);
        Func<string, object> property = name => result.GetType().GetProperty(name).GetValue(result, null);
        Equal(false, property("Ok"));
        Equal(1, property("Written"));
        Equal(1, property("Skipped"));
        Equal(1, property("Failed"));
        Equal(@"C:\Out", property("Folder"));
        True(((string)property("Message")).StartsWith("1 file exported"), "message");
        True(((string)property("Message")).EndsWith("The zip couldn't be written: disk full"), "warning");
        var failures = (System.Collections.IList)property("Failures");
        Equal(1, failures.Count);
        Equal(@"C:\Out\C.dxf", failures[0].GetType().GetProperty("File").GetValue(failures[0], null));
    }

    static void SolidWorksFaults()
    {
        var sessionType = main.GetNestedType("Session", Any);
        Func<bool, object> session = background => {
            var made = Activator.CreateInstance(sessionType, true);
            sessionType.GetField("StopIfDocumentCloses").SetValue(made, background);
            return made;
        };
        Func<object, bool> faulted = made => (bool)sessionType.GetField("SolidWorksFaulted").GetValue(made);
        string fault = "No bend notes: The server threw an exception. (Exception from HRESULT: 0x80010105 (RPC_E_SERVERFAULT))";

        var inBackground = session(true);
        True(!(bool)Call("NoteFault", inBackground, "SolidWorks didn't report this flat pattern's bends."), "an ordinary note");
        True(!faulted(inBackground), "not faulted by an ordinary note");
        True((bool)Call("NoteFault", inBackground, fault), "a fault");
        True(faulted(inBackground), "faulted");
        True(!(bool)Call("NoteFault", inBackground, fault), "noted once");

        // A lost connection counts too; an ordinary failure doesn't.
        True((bool)Call("SolidWorksGone", "The interface is unknown. (Exception from HRESULT: 0x800706B5)"), "interface unknown");
        True((bool)Call("SolidWorksGone", "The RPC server is unavailable. (Exception from HRESULT: 0x800706BA)"), "server unavailable");
        True(!(bool)Call("SolidWorksGone", "SolidWorks couldn't export the flat pattern."), "an ordinary failure");
        True(!(bool)Call("SolidWorksGone", new object[] { null }), "nothing");

        var inSolidWorks = session(false);
        True(!(bool)Call("NoteFault", inSolidWorks, fault), "the user's own SolidWorks carries on as before");
        True(!faulted(inSolidWorks), "not faulted in the user's SolidWorks");
    }

    static void LineStreams()
    {
        var lines = new List<string>();
        var stream = (Stream)Activator.CreateInstance(main.GetNestedType("LineStream", Any), new object[] { new Action<string>(lines.Add) });
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"a\":1");
        stream.Write(bytes, 0, bytes.Length);
        bytes = System.Text.Encoding.UTF8.GetBytes("}\r\n\n\u00B0 two\nthree");
        stream.Write(bytes, 0, bytes.Length);
        Equal(2, lines.Count);
        Equal("{\"a\":1}", lines[0]);
        Equal("\u00B0 two", lines[1]);
    }

    static void RetryChoosesFailed()
    {
        var resultType = Nested("JobResult");
        var result = Activator.CreateInstance(resultType, true);
        Set(result, "Files", 4);
        Set(result, "Answer", "{\"type\":\"exported\",\"ok\":false,\"results\":[{\"status\":\"ok\",\"file\":\"a\"},{\"status\":\"failed\",\"file\":\"b\"}," +
            "{\"status\":\"skipped\",\"unchanged\":true,\"file\":\"c\"},{\"status\":\"canceled\",\"file\":\"d\"}]}");
        Equal("1,3", String.Join(",", (List<int>)Call("RetryIndexes", result)));
        // A job that stopped with an error: all of its files.
        var stopped = Activator.CreateInstance(resultType, true);
        Set(stopped, "Files", 3);
        Set(stopped, "Error", "SolidWorks wasn't found.");
        Equal("0,1,2", String.Join(",", (List<int>)Call("RetryIndexes", stopped)));
        // Nothing failed: nothing to retry.
        var fine = Activator.CreateInstance(resultType, true);
        Set(fine, "Answer", "{\"type\":\"exported\",\"ok\":true,\"results\":[{\"status\":\"ok\",\"file\":\"a\"}]}");
        Equal(0, ((List<int>)Call("RetryIndexes", fine)).Count);
    }

    static void RetryJobKeepsSettings()
    {
        var jobType = Nested("BackgroundJob");
        var outputType = Nested("Output");
        var job = Activator.CreateInstance(jobType, true);
        var outputs = Array.CreateInstance(outputType, 3);
        for (int i = 0; i < 3; i++)
        {
            var output = Activator.CreateInstance(outputType, true);
            Set(output, "File", "file" + i + ".dxf");
            outputs.SetValue(output, i);
        }
        Set(job, "Outputs", outputs);
        Set(job, "Report", new[] { new[] { "row0" }, new[] { "row1" }, new[] { "row2" } });
        Set(job, "Document", @"C:\Jobs\Frame.SLDASM");
        Set(job, "Configuration", "Long");
        Set(job, "Build", 3);
        Set(job, "Title", "Frame.SLDASM");
        Set(job, "RunAt", "2026-12-03T21:00:00");
        var retry = Call("MakeRetryJob", job, new List<int> { 0, 2 }, new DateTime(2026, 12, 3, 22, 30, 0));
        var files = ((Array)Get(retry, "Outputs")).Cast<object>().Select(output => (string)Get(output, "File")).ToList();
        Equal("file0.dxf,file2.dxf", String.Join(",", files));
        Equal("row0,row2", String.Join(",", ((string[][])Get(retry, "Report")).Select(row => row[0])));
        Equal("now", Get(retry, "RunAt"));
        Equal(@"C:\Jobs\Frame.SLDASM", Get(retry, "Document"));
        Equal("Long", Get(retry, "Configuration"));
        Equal(3, Get(retry, "Build"));
        Equal("2026-12-03T22:30:00", Get(retry, "Queued"));
    }

    static void RepeatsAtTheNextTime()
    {
        // Friday 4 December 2026, 5 PM.
        var friday = new DateTime(2026, 12, 4, 17, 0, 0);
        Equal(new DateTime(2026, 12, 5, 17, 0, 0), Call("NextRun", friday, "daily", friday.AddMinutes(30)));
        Equal(new DateTime(2026, 12, 7, 17, 0, 0), Call("NextRun", friday, "weekdays", friday.AddMinutes(30)));   // Monday
        Equal(new DateTime(2026, 12, 11, 17, 0, 0), Call("NextRun", friday, "weekly", friday.AddMinutes(30)));
        // The computer was off for three days: the next one from now, not each missed one.
        Equal(new DateTime(2026, 12, 8, 17, 0, 0), Call("NextRun", friday, "daily", new DateTime(2026, 12, 8, 9, 0, 0)));
        // Run early (Run now, at 9 AM Friday): still the next day's time.
        Equal(new DateTime(2026, 12, 5, 17, 0, 0), Call("NextRun", new DateTime(2026, 12, 4, 17, 0, 0), "daily", new DateTime(2026, 12, 4, 9, 0, 0)));
        Equal(null, Call("RepeatOf", "hourly"));
        Equal("every weekday", Call("SpokenRepeat", "weekdays"));
    }

    static void ShortensFoldersForNotifications()
    {
        Equal("…\\Value Bag Flattener\\Exports\\DXF", Call("ShortFolder", @"C:\Users\me\My Drive\Projects\Value Bag Flattener\Exports\DXF"));
        Equal("…\\Value Bag Flattener\\Exports\\DXF", Call("ShortFolder", @"C:\Users\me\My Drive\Projects\Value Bag Flattener\Exports\DXF\"));
        Equal(@"C:\Jobs\Exports\DXF", Call("ShortFolder", @"C:\Jobs\Exports\DXF"));
    }
}
