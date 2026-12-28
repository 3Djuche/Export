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
        string worker = @"C:\Program Files\Export for SolidWorks\RRay.Export.Worker.exe";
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
        Equal("…\\Value Bag Flattener\\Exports\\DXF", Call("ShortFolder", @"C:\Users\jerem\My Drive\Projects\Value Bag Flattener\Exports\DXF"));
        Equal("…\\Value Bag Flattener\\Exports\\DXF", Call("ShortFolder", @"C:\Users\jerem\My Drive\Projects\Value Bag Flattener\Exports\DXF\"));
        Equal(@"C:\Jobs\Exports\DXF", Call("ShortFolder", @"C:\Jobs\Exports\DXF"));
    }

    static void DirectModeDetection()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ae-direct-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string partPath = Path.Combine(tempDir, "Bracket.SLDPRT");
            string drwPath = Path.Combine(tempDir, "Bracket.SLDDRW");
            File.WriteAllText(partPath, "part");
            File.WriteAllText(drwPath, "drw");

            var jobType = Nested("BackgroundJob");
            var outputType = Nested("Output");
            var directRowType = Nested("DirectRow");
            var directDrwType = Nested("DirectDrawing");

            Func<string, string, string, object> makeOutput = (rowKey, kind, format) => {
                var o = Activator.CreateInstance(outputType, true);
                Set(o, "Row", rowKey);
                Set(o, "Kind", kind);
                Set(o, "Format", format);
                return o;
            };
            Func<string, string, string, bool, object> makeDirectRow = (key, path, kind, isVirtual) => {
                var r = Activator.CreateInstance(directRowType, true);
                Set(r, "Key", key);
                Set(r, "Path", path);
                Set(r, "Title", Path.GetFileName(path));
                Set(r, "Name", Path.GetFileNameWithoutExtension(path));
                Set(r, "Kind", kind);
                Set(r, "Configuration", "Default");
                Set(r, "Quantity", 2);
                Set(r, "Virtual", isVirtual);
                return r;
            };
            Func<string, string, List<string>, object> makeDirectDrw = (key, path, models) => {
                var d = Activator.CreateInstance(directDrwType, true);
                Set(d, "Key", key);
                Set(d, "Path", path);
                Set(d, "Title", Path.GetFileName(path));
                Set(d, "Name", Path.GetFileNameWithoutExtension(path));
                Set(d, "Models", models);
                return d;
            };

            string partKey = partPath.ToLowerInvariant() + "|Default";
            string drwKey = drwPath.ToLowerInvariant() + "|drawing";
            var rowsListType = typeof(List<>).MakeGenericType(directRowType);
            var drwsListType = typeof(List<>).MakeGenericType(directDrwType);

            Func<object[], object[], object[], bool, bool> canDirect = (outs, rows, drws, replan) => {
                var job = Activator.CreateInstance(jobType, true);
                Set(job, "Replan", replan);
                var outArr = Array.CreateInstance(outputType, outs.Length);
                for (int i = 0; i < outs.Length; i++) outArr.SetValue(outs[i], i);
                Set(job, "Outputs", outArr);
                var rl = Activator.CreateInstance(rowsListType);
                foreach (var r in rows) rowsListType.GetMethod("Add").Invoke(rl, new[] { r });
                Set(job, "DirectRows", rl);
                var dl = Activator.CreateInstance(drwsListType);
                foreach (var d in drws) drwsListType.GetMethod("Add").Invoke(dl, new[] { d });
                Set(job, "DirectDrawings", dl);
                return (bool)Call("CanUseDirectMode", job);
            };

            // Standalone saved part: direct mode enabled.
            True(canDirect(new[] { makeOutput(partKey, "model", "step"), makeOutput(partKey, "flat", "dxf") },
                new[] { makeDirectRow(partKey, partPath, "part", false) }, new object[0], false), "standalone part");
            // Drawing of standalone saved part: direct mode enabled.
            True(canDirect(new[] { makeOutput(drwKey, "drawing", "pdf") },
                new[] { makeDirectRow(partKey, partPath, "part", false) },
                new[] { makeDirectDrw(drwKey, drwPath, new List<string> { partKey }) }, false), "drawing of standalone part");
            // Replan requires scanning the document.
            True(!canDirect(new[] { makeOutput(partKey, "model", "step") },
                new[] { makeDirectRow(partKey, partPath, "part", false) }, new object[0], true), "replan rejected");
            // asmflats requires scanning the assembly.
            True(!canDirect(new[] { makeOutput(partKey, "asmflats", "dxf") },
                new[] { makeDirectRow(partKey, partPath, "part", false) }, new object[0], false), "asmflats rejected");
            // Virtual part requires the assembly.
            True(!canDirect(new[] { makeOutput(partKey, "model", "step") },
                new[] { makeDirectRow(partKey, partPath, "part", true) }, new object[0], false), "virtual rejected");
            // Saved non-virtual assembly model export: direct mode enabled (skips full assembly scan).
            True(canDirect(new[] { makeOutput(partKey, "model", "step") },
                new[] { makeDirectRow(partKey, partPath, "assembly", false) }, new object[0], false), "saved assembly model allowed");
            // Non-model export on an assembly row cannot use direct mode.
            True(!canDirect(new[] { makeOutput(partKey, "flat", "dxf") },
                new[] { makeDirectRow(partKey, partPath, "assembly", false) }, new object[0], false), "assembly non-model rejected");
            // Missing part file cannot use direct mode.
            True(!canDirect(new[] { makeOutput(partKey, "model", "step") },
                new[] { makeDirectRow(partKey, Path.Combine(tempDir, "Missing.SLDPRT"), "part", false) }, new object[0], false), "missing file rejected");
            // FixedBodyKey normalizes optional .SLDPRT extension so foreground/background titles match.
            True((string)Call("FixedBodyKey", "Bracket.SLDPRT", "Default", "Flat-Pattern1") == "Bracket|Default|Flat-Pattern1", "strip sldprt");
            True((string)Call("FixedBodyKey", "Bracket", "Default", "Flat-Pattern1") == "Bracket|Default|Flat-Pattern1", "plain title");

            // Hybrid bind mode: assembly jobs with assembly outputs or >3 parts bind loaded models without scanning.
            string asmPath = Path.Combine(tempDir, "Top.SLDASM");
            File.WriteAllText(asmPath, "asm");
            string asmKey = asmPath.ToLowerInvariant() + "|Default";
            Func<string, object[], object[], bool, bool> canHybrid = (docPath, outs, rows, replan) => {
                var job = Activator.CreateInstance(jobType, true);
                Set(job, "Document", docPath);
                Set(job, "Replan", replan);
                var outArr = Array.CreateInstance(outputType, outs.Length);
                for (int i = 0; i < outs.Length; i++) outArr.SetValue(outs[i], i);
                Set(job, "Outputs", outArr);
                var rl = Activator.CreateInstance(rowsListType);
                foreach (var r in rows) rowsListType.GetMethod("Add").Invoke(rl, new[] { r });
                Set(job, "DirectRows", rl);
                var indices = Enumerable.Range(0, outs.Length).ToList();
                return (bool)Call("CanUseHybridBind", job, indices);
            };
            True(canHybrid(asmPath, new[] { makeOutput(asmKey, "model", "step"), makeOutput(partKey, "flat", "dxf") },
                new[] { makeDirectRow(asmKey, asmPath, "assembly", false), makeDirectRow(partKey, partPath, "part", false) }, false), "assembly job uses hybrid bind");
            True(!canHybrid(asmPath, new[] { makeOutput(partKey, "model", "step") },
                new[] { makeDirectRow(partKey, partPath, "part", false) }, false), "single part from assembly prefers direct mode");
            True(!canHybrid(partPath, new[] { makeOutput(partKey, "model", "step") },
                new[] { makeDirectRow(partKey, partPath, "part", false) }, false), "part document uses direct mode");
            True(!canHybrid(asmPath, new[] { makeOutput(asmKey, "model", "step") },
                new[] { makeDirectRow(asmKey, asmPath, "assembly", false) }, true), "replan rejects hybrid bind");

            // SplitIntoShards: balances heavy assemblies + parts across 2 workers while keeping same-file outputs together.
            var shardOutputs = new List<object> { makeOutput(asmKey, "model", "step") };
            var shardRows = new List<object> { makeDirectRow(asmKey, asmPath, "assembly", false) };
            for (int p = 1; p <= 8; p++)
            {
                string pp = Path.Combine(tempDir, "Part" + p + ".SLDPRT");
                File.WriteAllText(pp, "part");
                string pk = pp.ToLowerInvariant() + "|Default";
                shardRows.Add(makeDirectRow(pk, pp, "part", false));
                shardOutputs.Add(makeOutput(pk, "model", "step"));
                if (p <= 2) shardOutputs.Add(makeOutput(pk, "flat", "dxf"));
            }
            var shardJob = Activator.CreateInstance(jobType, true);
            Set(shardJob, "Document", asmPath);
            Set(shardJob, "Replan", false);
            var outArr2 = Array.CreateInstance(outputType, shardOutputs.Count);
            for (int i = 0; i < shardOutputs.Count; i++) outArr2.SetValue(shardOutputs[i], i);
            Set(shardJob, "Outputs", outArr2);
            var rl2 = Activator.CreateInstance(rowsListType);
            foreach (var r in shardRows) rowsListType.GetMethod("Add").Invoke(rl2, new[] { r });
            Set(shardJob, "DirectRows", rl2);
            var allIdx = Enumerable.Range(0, shardOutputs.Count).ToList();
            True(Call("SplitIntoShards", shardJob, allIdx, 1) == null, "1 worker disables sharding");
            var split = Call("SplitIntoShards", shardJob, allIdx, 2) as List<List<int>>;
            True(split != null && split.Count == 2, "2 shards created");
            True(split[0].Count + split[1].Count == shardOutputs.Count, "all outputs assigned once");
            True(split[0].Concat(split[1]).Distinct().Count() == shardOutputs.Count, "no duplicate indices");
            // Part1's model (idx 1) and flat (idx 2) must stay on the same shard.
            bool p1On0 = split[0].Contains(1) && split[0].Contains(2);
            bool p1On1 = split[1].Contains(1) && split[1].Contains(2);
            True(p1On0 || p1On1, "same-file outputs stay on one shard");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
