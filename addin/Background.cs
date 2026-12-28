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

namespace RRay.Export
{
    // Exports run by a program of their own (RRay.Export.Worker.exe) in a SolidWorks it starts out of sight, so the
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
        private const string WorkerExe = "RRay.Export.Worker.exe";
        // Restart background SolidWorks when private memory reaches this threshold (or after MaxPartsPerSolidWorks parts).
        private const long RestartMemoryBytes = 2500L * 1024 * 1024;
        private const int MaxPartsPerSolidWorks = 80;
        private const int CheckMemoryEveryParts = 12;

        private static long PrivateMemoryBytes(Process process)
        {
            if (process == null) return 0;
            try
            {
                process.Refresh();
                return process.PrivateMemorySize64;
            }
            catch (Exception) { return 0; }
        }

        private static bool NeedsRestart(Process process, int parts)
        {
            if (parts >= MaxPartsPerSolidWorks) return true;
            return PrivateMemoryBytes(process) >= RestartMemoryBytes;
        }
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
        private DateTime backgroundScannedAt;

        private sealed class DirectRow
        {
            public string Key { get; set; }
            public string Path { get; set; }
            public string Title { get; set; }
            public string Name { get; set; }
            public string Kind { get; set; }
            public string Configuration { get; set; }
            public int Quantity { get; set; }
            public bool Virtual { get; set; }
            // Non-plate sheet-metal flat item names from the foreground scan so WriteFlat skips redundant PlateFor lookups.
            public List<string> SheetFlats { get; set; }
            // Plate flat item names from the foreground scan so Prepare skips ForceRebuild3 on plate-only parts.
            public List<string> PlateFlats { get; set; }
        }

        private sealed class DirectDrawing
        {
            public string Key { get; set; }
            public string Path { get; set; }
            public string Title { get; set; }
            public string Name { get; set; }
            public List<string> Models { get; set; }
        }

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
            // Repeating runs after the first re-scan and re-plan outputs from disk so {date}, quantities, and new parts stay current.
            public bool Replan { get; set; }
            public bool IncludeDrawings { get; set; }
            // Optional metadata so the worker can export standalone saved parts/drawings without opening the parent assembly.
            public List<DirectRow> DirectRows { get; set; }
            public List<DirectDrawing> DirectDrawings { get; set; }
            // Source file paths per output row key so SkipUnchanged can pre-filter before launching SolidWorks.
            public Dictionary<string, List<string>> DirectSources { get; set; }
            // Flat-pattern fixed body map from the foreground scan so Direct Mode never calls AccessSelections on weldments during export.
            public Dictionary<string, string> DirectFixedBodies { get; set; }
            // Optional RRay PDM headless overrides: external {pdm:*} metadata, pre-resolved DrawingMap, and laser release gate.
            public Dictionary<string, string> PdmMetadata { get; set; }
            public Dictionary<string, List<string>> DrawingMap { get; set; }
            public bool FailOnLaserCheck { get; set; }
        }

        private static bool CanUseDirectMode(BackgroundJob job)
        {
            if (job == null || job.Outputs == null) return false;
            return CanUseDirectMode(job, Enumerable.Range(0, job.Outputs.Length).ToList());
        }

        private static bool CanUseDirectMode(BackgroundJob job, IList<int> pendingIndices)
        {
            if (job == null || job.Replan || job.Outputs == null || pendingIndices == null || pendingIndices.Count == 0) return false;
            var rows = new Dictionary<string, DirectRow>(StringComparer.OrdinalIgnoreCase);
            if (job.DirectRows != null)
                foreach (var row in job.DirectRows)
                    if (row != null && !String.IsNullOrEmpty(row.Key)) rows[row.Key] = row;
            var drawings = new Dictionary<string, DirectDrawing>(StringComparer.OrdinalIgnoreCase);
            if (job.DirectDrawings != null)
                foreach (var drawing in job.DirectDrawings)
                    if (drawing != null && !String.IsNullOrEmpty(drawing.Key)) drawings[drawing.Key] = drawing;
            if (rows.Count == 0 && drawings.Count == 0) return false;
            foreach (int idx in pendingIndices)
            {
                if (idx < 0 || idx >= job.Outputs.Length) return false;
                var output = job.Outputs[idx];
                if (output == null || String.IsNullOrEmpty(output.Row)) return false;
                if (output.Kind == "drawing")
                {
                    DirectDrawing drw;
                    if (!drawings.TryGetValue(output.Row, out drw) || String.IsNullOrEmpty(drw.Path) || !File.Exists(drw.Path)) return false;
                    // Drawings whose models aren't all known saved non-virtual models still need the assembly scan.
                    if (drw.Models == null || drw.Models.Count == 0) return false;
                    foreach (var modelKey in drw.Models)
                    {
                        DirectRow modelRow;
                        if (!rows.TryGetValue(modelKey, out modelRow) || modelRow.Virtual || String.IsNullOrEmpty(modelRow.Path))
                            return false;
                    }
                    continue;
                }
                if (output.Kind != "model" && output.Kind != "body" && output.Kind != "flat" && output.Kind != "flats") return false;
                DirectRow row;
                if (!rows.TryGetValue(output.Row, out row) || row.Virtual || String.IsNullOrEmpty(row.Path) || !File.Exists(row.Path))
                    return false;
                if (row.Kind != "part" && row.Kind != "assembly") return false;
                if (row.Kind == "assembly" && output.Kind != "model") return false;
            }
            return true;
        }

        private static void PrepareDirect(Session current, BackgroundJob job)
        {
            current.DirectMode = true;
            current.Document = null;
            current.DocumentTitle = job.Title ?? Path.GetFileName(job.Document ?? "");
            current.DirectSources = job.DirectSources;
            current.ExternalMetadata = job.PdmMetadata;
            current.DrawingMap = job.DrawingMap;
            current.Rows.Clear();
            current.Drawings.Clear();
            if (job.DirectRows != null)
                foreach (var d in job.DirectRows)
                {
                    if (d == null || String.IsNullOrEmpty(d.Key)) continue;
                    var row = new Row {
                        Key = d.Key, Path = d.Path ?? "", Title = d.Title ?? "", Name = d.Name ?? "",
                        Kind = d.Kind ?? "part", Configuration = d.Configuration ?? "", Quantity = d.Quantity, Virtual = d.Virtual
                    };
                    if (d.SheetFlats != null)
                        foreach (var item in d.SheetFlats)
                            row.Flats.Add(new Flat { Item = item ?? "", Plate = false });
                    if (d.PlateFlats != null)
                        foreach (var item in d.PlateFlats)
                            row.Flats.Add(new Flat { Item = item ?? "", Plate = true });
                    current.Rows[d.Key] = row;
                }
            if (job.DirectDrawings != null)
                foreach (var d in job.DirectDrawings)
                {
                    if (d == null || String.IsNullOrEmpty(d.Key)) continue;
                    current.Drawings[d.Key] = new DrawingRow {
                        Key = d.Key, Path = d.Path ?? "", Title = d.Title ?? "", Name = d.Name ?? "",
                        Models = d.Models == null ? new List<string>() : new List<string>(d.Models)
                    };
                }
            if (job.DirectFixedBodies != null && job.DirectFixedBodies.Count > 0)
                foreach (var pair in job.DirectFixedBodies)
                    if (!String.IsNullOrEmpty(pair.Key)) FixedBodyNames[pair.Key] = pair.Value;
            ExportLog.Note("  direct mode: skipping assembly scan (" + current.Rows.Count + " models, " + current.Drawings.Count + " drawings)");
        }

        // Hybrid mode for assembly jobs: opens the top-level .SLDASM once so all sub-assemblies and parts load into RAM
        // in one shot (avoiding repeated cloud/network OpenDoc6 calls), then binds DirectRows + DirectFixedBodies
        // directly to the loaded models without running the 35-45 s background Scan().
        private static bool CanUseHybridBind(BackgroundJob job, IList<int> pendingIndices)
        {
            if (job == null || job.Replan || job.Outputs == null || pendingIndices == null || pendingIndices.Count == 0) return false;
            if (String.IsNullOrEmpty(job.Document) || !job.Document.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) || !File.Exists(job.Document))
                return false;
            if (job.DirectRows == null || job.DirectRows.Count == 0) return false;
            var rows = new Dictionary<string, DirectRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in job.DirectRows)
                if (row != null && !String.IsNullOrEmpty(row.Key)) rows[row.Key] = row;
            var drawings = new Dictionary<string, DirectDrawing>(StringComparer.OrdinalIgnoreCase);
            if (job.DirectDrawings != null)
                foreach (var drawing in job.DirectDrawings)
                    if (drawing != null && !String.IsNullOrEmpty(drawing.Key)) drawings[drawing.Key] = drawing;
            bool hasAssembly = false;
            var uniqueRows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (int idx in pendingIndices)
            {
                if (idx < 0 || idx >= job.Outputs.Length) return false;
                var output = job.Outputs[idx];
                if (output == null || String.IsNullOrEmpty(output.Row)) return false;
                if (output.Kind == "asmflats") return false;
                if (output.Kind == "drawing")
                {
                    DirectDrawing drw;
                    if (!drawings.TryGetValue(output.Row, out drw) || String.IsNullOrEmpty(drw.Path) || !File.Exists(drw.Path)) return false;
                    uniqueRows.Add(output.Row);
                    continue;
                }
                DirectRow row;
                if (!rows.TryGetValue(output.Row, out row)) return false;
                if (row.Kind == "assembly") hasAssembly = true;
                uniqueRows.Add(output.Row);
            }
            // For tiny 1-3 part selections with no assembly export, Pure Direct Mode avoids opening the parent assembly.
            if (!hasAssembly && uniqueRows.Count <= 3 && CanUseDirectMode(job, pendingIndices)) return false;
            return true;
        }

        private void OpenAndBind(Session current, BackgroundJob job)
        {
            backgroundScannedAt = DateTime.UtcNow;
            int errors = 0, warnings = 0;
            var model = app.OpenDoc6(job.Document, (int)swDocumentTypes_e.swDocASSEMBLY,
                (int)swOpenDocOptions_e.swOpenDocOptions_Silent, job.Configuration ?? "", ref errors, ref warnings) as IModelDoc2;
            if (model == null)
                throw new InvalidOperationException("The background SolidWorks couldn't open " + Path.GetFileName(job.Document) + " (error " + errors + ").");
            if (!String.IsNullOrEmpty(job.Configuration)) Activate(model, job.Configuration);
            int activation = 0;
            try { app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); } catch (COMException) { }

            // Map every document SolidWorks just loaded in RAM by full path and title (1 COM call).
            var byPath = new Dictionary<string, IModelDoc2>(StringComparer.OrdinalIgnoreCase);
            var byTitle = new Dictionary<string, IModelDoc2>(StringComparer.OrdinalIgnoreCase);
            Action<IModelDoc2> indexDoc = doc => {
                if (doc == null) return;
                string p = SafePath(doc);
                if (!String.IsNullOrEmpty(p) && !byPath.ContainsKey(p)) byPath[p] = doc;
                try
                {
                    string t = doc.GetTitle();
                    if (!String.IsNullOrEmpty(t) && !byTitle.ContainsKey(t)) byTitle[t] = doc;
                }
                catch (COMException) { }
            };
            indexDoc(model);
            try
            {
                var openDocs = app.GetDocuments() as object[];
                if (openDocs != null)
                    foreach (var doc in openDocs.OfType<IModelDoc2>()) indexDoc(doc);
            }
            catch (COMException) { }

            // Populate rows/drawings from foreground scan metadata and bind loaded IModelDoc2 pointers.
            PrepareDirect(current, job);
            current.DirectMode = false;
            current.Document = model;
            current.DocumentTitle = job.Title ?? model.GetTitle();
            var missingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in current.Rows.Values)
            {
                IModelDoc2 found = null;
                if (!String.IsNullOrEmpty(row.Path)) byPath.TryGetValue(row.Path, out found);
                if (found == null && !String.IsNullOrEmpty(row.Title)) byTitle.TryGetValue(row.Title, out found);
                if (found != null) row.Model = found;
                else if (!String.IsNullOrEmpty(row.Path)) missingPaths.Add(row.Path);
            }
            // If any needed components were loaded lightweight, resolve only those components.
            if (missingPaths.Count > 0 && model is IAssemblyDoc)
            {
                try
                {
                    var components = ((IAssemblyDoc)model).GetComponents(false) as object[] ?? new object[0];
                    foreach (var comp in components.OfType<IComponent2>())
                    {
                        string compPath = "";
                        try { compPath = comp.GetPathName() ?? ""; } catch (COMException) { }
                        if (String.IsNullOrEmpty(compPath) || !missingPaths.Contains(compPath)) continue;
                        try
                        {
                            int state = comp.GetSuppression2();
                            if (state == (int)swComponentSuppressionState_e.swComponentLightweight ||
                                state == (int)swComponentSuppressionState_e.swComponentFullyLightweight)
                                comp.SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved);
                            var compModel = comp.GetModelDoc2() as IModelDoc2;
                            if (compModel != null) indexDoc(compModel);
                        }
                        catch (COMException) { }
                    }
                    foreach (var row in current.Rows.Values)
                    {
                        if (row.Model != null) continue;
                        IModelDoc2 found = null;
                        if (!String.IsNullOrEmpty(row.Path)) byPath.TryGetValue(row.Path, out found);
                        if (found == null && !String.IsNullOrEmpty(row.Title)) byTitle.TryGetValue(row.Title, out found);
                        if (found != null) row.Model = found;
                    }
                }
                catch (COMException) { }
            }
            int bound = current.Rows.Values.Count(r => r.Model != null);
            ExportLog.Note("  hybrid mode: bound " + bound + " of " + current.Rows.Count + " loaded models (skipped assembly scan)");
        }

        // Splits pending output indices across `workerCount` balanced shards using Longest Processing Time First (LPT)
        // bin-packing, keeping all outputs of the same document file on the same shard. Returns null when parallel
        // sharding isn't applicable (single worker, replan, asmflats, too few files, or unknown rows).
        private static List<List<int>> SplitIntoShards(BackgroundJob job, IList<int> pendingIndices, int workerCount)
        {
            if (workerCount <= 1 || job == null || job.Replan || job.Outputs == null || pendingIndices == null || pendingIndices.Count < 8)
                return null;
            if (job.DirectRows == null || job.DirectRows.Count == 0) return null;
            var rows = new Dictionary<string, DirectRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in job.DirectRows)
                if (r != null && !String.IsNullOrEmpty(r.Key)) rows[r.Key] = r;
            var drawings = new Dictionary<string, DirectDrawing>(StringComparer.OrdinalIgnoreCase);
            if (job.DirectDrawings != null)
                foreach (var d in job.DirectDrawings)
                    if (d != null && !String.IsNullOrEmpty(d.Key)) drawings[d.Key] = d;

            var byFile = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            var weights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            foreach (int idx in pendingIndices)
            {
                if (idx < 0 || idx >= job.Outputs.Length) return null;
                var output = job.Outputs[idx];
                if (output == null || String.IsNullOrEmpty(output.Row)) return null;
                if (output.Kind == "asmflats") return null;

                string fileKey;
                double w;
                if (output.Kind == "drawing")
                {
                    DirectDrawing drw;
                    if (!drawings.TryGetValue(output.Row, out drw) || String.IsNullOrEmpty(drw.Path)) return null;
                    fileKey = "drw:" + drw.Path.ToLowerInvariant();
                    w = 4.0;
                }
                else
                {
                    DirectRow row;
                    if (!rows.TryGetValue(output.Row, out row)) return null;
                    fileKey = !row.Virtual && !String.IsNullOrEmpty(row.Path) ? "path:" + row.Path.ToLowerInvariant() : "row:" + output.Row;
                    bool isTopAsm = row.Kind == "assembly" && !String.IsNullOrEmpty(job.Document) &&
                        String.Equals(row.Path, job.Document, StringComparison.OrdinalIgnoreCase);
                    // Factor in on-disk file size (MB) so heavy vendor geometry like gear racks split across shards.
                    double sizeBonus = 0;
                    if (output.Kind == "model" && !row.Virtual && !String.IsNullOrEmpty(row.Path))
                        try { if (File.Exists(row.Path)) sizeBonus = Math.Min(30.0, new FileInfo(row.Path).Length / (1024.0 * 1024.0) * 3.0); }
                        catch (Exception) { }
                    if (isTopAsm) w = 60.0 + sizeBonus;
                    else if (row.Kind == "assembly") w = 15.0 + sizeBonus;
                    else if (output.Kind == "flat" || output.Kind == "flats") w = 3.0;
                    else if (output.Kind == "body") w = 1.5;
                    else w = 1.0 + sizeBonus;
                }
                List<int> list;
                if (!byFile.TryGetValue(fileKey, out list))
                {
                    list = new List<int>();
                    byFile[fileKey] = list;
                    weights[fileKey] = 0;
                    order.Add(fileKey);
                }
                list.Add(idx);
                weights[fileKey] += w;
            }
            if (order.Count < 2) return null;

            int actual = Math.Min(workerCount, order.Count);
            var shards = new List<List<int>>(actual);
            var shardWeight = new double[actual];
            for (int i = 0; i < actual; i++) shards.Add(new List<int>());

            // LPT: assign heaviest file groups first to whichever shard has the lightest load so far.
            var sorted = order.Select((key, pos) => new { key, pos, weight = weights[key] })
                .OrderByDescending(g => g.weight)
                .ThenBy(g => g.pos)
                .ToList();
            foreach (var g in sorted)
            {
                int best = 0;
                for (int i = 1; i < actual; i++)
                    if (shardWeight[i] < shardWeight[best]) best = i;
                shards[best].AddRange(byFile[g.key]);
                shardWeight[best] += g.weight;
            }
            foreach (var shard in shards) shard.Sort();
            return shards.Where(s => s.Count > 0).ToList();
        }

        // Runs `shards` concurrently: shard 0 runs in this worker (reusing its warm SolidWorks), while shards 1..N-1
        // run in isolated child RRay.Export.Worker.exe --shard processes with their own SolidWorks instances.
        private string RunParallelJob(BackgroundJob job, ExportSettings settings, Output[] outputs,
            Dictionary<string, object>[] results, List<List<int>> shards, string stopFile, Action<object> say, Stopwatch clock)
        {
            var serializer = Serializer();
            string shardDir = Path.Combine(Path.GetTempPath(), "rray-export-shards-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(shardDir);
            int preSkipped = results.Count(r => r != null);
            var shardDone = new int[shards.Count];
            var progressLock = new object();
            Action<int, int, string> reportShardProgress = (shardIndex, doneCount, text) => {
                lock (progressLock)
                {
                    if (doneCount >= 0) shardDone[shardIndex] = Math.Min(shards[shardIndex].Count, doneCount);
                    int totalDone = preSkipped + shardDone.Sum();
                    string label = String.IsNullOrEmpty(text)
                        ? "Exporting in parallel (" + shards.Count + " workers): " + totalDone + " of " + outputs.Length
                        : "[" + shards.Count + " workers] " + text;
                    say(new { type = "progress", push = true, done = totalDone, total = outputs.Length, text = label });
                }
            };

            var shardSettings = settings.Clean();
            shardSettings.BackgroundWorkers = 1;
            shardSettings.ExportReport = false;
            shardSettings.ExportManifest = false;
            shardSettings.ExportZip = false;
            shardSettings.CombinePdf = false;
            shardSettings.OpenFolder = false;
            shardSettings.NotifyWhenDone = false;

            Func<int, BackgroundJob> makeShardJob = s => new BackgroundJob {
                SolidWorks = job.SolidWorks, Document = job.Document, Configuration = job.Configuration,
                Settings = shardSettings,
                Outputs = shards[s].Select(idx => outputs[idx]).ToArray(),
                Build = job.Build, Report = null, Title = job.Title, Queued = job.Queued,
                RunAt = "now", Repeat = null, Replan = false, IncludeDrawings = job.IncludeDrawings,
                DirectRows = job.DirectRows, DirectDrawings = job.DirectDrawings,
                DirectSources = job.DirectSources, DirectFixedBodies = job.DirectFixedBodies
            };

            ExportLog.Note("  parallel mode: splitting " + shards.Sum(s => s.Count) + " files across " + shards.Count +
                " SolidWorks workers (" + String.Join(" + ", shards.Select(s => s.Count.ToString(CultureInfo.InvariantCulture))) + ")");
            reportShardProgress(0, 0, "Starting " + shards.Count + " background SolidWorks workers...");

            var childProcs = new Process[shards.Count];
            var childResultFiles = new string[shards.Count];
            var childStopFiles = new string[shards.Count];
            var childReaders = new Thread[shards.Count];
            var stopWatcherOver = new ManualResetEvent(false);

            try
            {
                string workerExe = WorkerPath();
                for (int s = 1; s < shards.Count; s++)
                {
                    int shardIdx = s;
                    string jobPath = Path.Combine(shardDir, "shard-" + s + ".job.json");
                    string resPath = Path.Combine(shardDir, "shard-" + s + ".result.json");
                    string stpPath = Path.Combine(shardDir, "shard-" + s + ".stop");
                    childResultFiles[s] = resPath;
                    childStopFiles[s] = stpPath;
                    File.WriteAllText(jobPath, serializer.Serialize(makeShardJob(s)), new UTF8Encoding(false));
                    var psi = new ProcessStartInfo(workerExe,
                        "--shard \"" + jobPath + "\" \"" + resPath + "\" \"" + stpPath + "\" " + (s + 1)) {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                        WorkingDirectory = Path.GetDirectoryName(workerExe)
                    };
                    var proc = Process.Start(psi);
                    childProcs[s] = proc;
                    var reader = new Thread(() => {
                        try
                        {
                            string line;
                            while ((line = proc.StandardOutput.ReadLine()) != null)
                            {
                                if (String.IsNullOrWhiteSpace(line)) continue;
                                try
                                {
                                    var msg = serializer.Deserialize<Dictionary<string, object>>(line);
                                    if (msg == null) continue;
                                    object val;
                                    int d = msg.TryGetValue("done", out val) && val is int ? (int)val : -1;
                                    string t = msg.TryGetValue("text", out val) ? val as string : null;
                                    if (String.IsNullOrEmpty(t) && msg.TryGetValue("file", out val) && val is string)
                                        t = "Exported " + Path.GetFileName((string)val);
                                    reportShardProgress(shardIdx, d, t);
                                }
                                catch (Exception) { }
                            }
                        }
                        catch (Exception) { }
                    }) { IsBackground = true, Name = "Auto Export shard reader " + (s + 1) };
                    reader.Start();
                    childReaders[s] = reader;
                }

                // Forward Stop requests from the primary stopFile to every child shard immediately.
                if (!String.IsNullOrEmpty(stopFile))
                {
                    new Thread(() => {
                        while (!stopWatcherOver.WaitOne(250))
                        {
                            if (!File.Exists(stopFile)) continue;
                            for (int s = 1; s < shards.Count; s++)
                                if (!String.IsNullOrEmpty(childStopFiles[s]))
                                    try { File.WriteAllText(childStopFiles[s], "stop"); } catch (Exception) { }
                            break;
                        }
                    }) { IsBackground = true, Name = "Auto Export stop forwarder" }.Start();
                }

                // Run shard 0 on this (already warm) worker while shards 1..N-1 run in parallel.
                string shard0Json = RunJob(makeShardJob(0), stopFile, msg => {
                    try
                    {
                        var dict = serializer.Deserialize<Dictionary<string, object>>(serializer.Serialize(msg));
                        if (dict == null) return;
                        object val;
                        int d = dict.TryGetValue("done", out val) && val is int ? (int)val : -1;
                        string t = dict.TryGetValue("text", out val) ? val as string : null;
                        if (String.IsNullOrEmpty(t) && dict.TryGetValue("file", out val) && val is string)
                            t = "Exported " + Path.GetFileName((string)val);
                        reportShardProgress(0, d, t);
                    }
                    catch (Exception) { }
                });

                // Wait for all child shards to complete.
                for (int s = 1; s < shards.Count; s++)
                {
                    if (childProcs[s] != null) try { childProcs[s].WaitForExit(); } catch (Exception) { }
                    if (childReaders[s] != null) try { childReaders[s].Join(2000); } catch (Exception) { }
                }
                stopWatcherOver.Set();

                // Merge every shard's results back into the original output order.
                var warnings = new List<string>();
                Action<int, string> mergeShard = (shardIdx, jsonText) => {
                    if (String.IsNullOrWhiteSpace(jsonText)) return;
                    try
                    {
                        var parsed = serializer.Deserialize<Dictionary<string, object>>(jsonText);
                        if (parsed == null) return;
                        object warnVal;
                        if (parsed.TryGetValue("warning", out warnVal) && warnVal is string && !String.IsNullOrEmpty((string)warnVal))
                            warnings.Add((string)warnVal);
                        object resVal;
                        var arr = parsed.TryGetValue("results", out resVal) ? resVal as System.Collections.ArrayList : null;
                        if (arr == null) return;
                        var map = shards[shardIdx];
                        for (int k = 0; k < map.Count && k < arr.Count; k++)
                        {
                            var one = arr[k] as Dictionary<string, object>;
                            if (one != null) results[map[k]] = one;
                        }
                    }
                    catch (Exception error) { warnings.Add("Worker " + (shardIdx + 1) + " result couldn't be read: " + error.Message); }
                };

                mergeShard(0, shard0Json);
                for (int s = 1; s < shards.Count; s++)
                {
                    string text = File.Exists(childResultFiles[s]) ? File.ReadAllText(childResultFiles[s]) : null;
                    mergeShard(s, text);
                }
                bool stoppedByUser = !String.IsNullOrEmpty(stopFile) && File.Exists(stopFile);
                for (int i = 0; i < outputs.Length; i++)
                    if (results[i] == null)
                        results[i] = Result(stoppedByUser ? "canceled" : "failed", outputs[i].File ?? "",
                            stoppedByUser ? "Stopped before this file." : "A background worker ended before exporting this file.");

                var summarySession = new Session { DocumentTitle = job.Title ?? Path.GetFileName(job.Document ?? "") };
                foreach (var w in warnings) summarySession.Warnings.Add(w);
                var answer = Summarize(summarySession, results, settings, job.Report, clock.Elapsed.TotalSeconds, job.Build);
                string finalJson = serializer.Serialize(answer);
                if (summarySession.Warnings.Count > 0 && finalJson.EndsWith("}"))
                    finalJson = finalJson.Substring(0, finalJson.Length - 1) + ",\"warning\":" + serializer.Serialize(String.Join(" ", summarySession.Warnings)) + "}";
                return finalJson;
            }
            finally
            {
                stopWatcherOver.Set();
                for (int s = 1; s < shards.Count; s++)
                    if (childProcs[s] != null) try { childProcs[s].Dispose(); } catch (Exception) { }
                try { if (Directory.Exists(shardDir)) Directory.Delete(shardDir, true); } catch (Exception) { }
                ExportLog.FlushAndClose();
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        // In the add-in
        // ---------------------------------------------------------------------------------------------------------

        // Effective save policy for modified writable documents before a background export:
        // explicit "save" or "skip" overrides Settings; otherwise AutoSaveBeforeExport saves and default asks.
        internal static string EffectiveSavePolicy(string requestedPolicy, bool autoSaveSetting)
        {
            if (String.Equals(requestedPolicy, "save", StringComparison.OrdinalIgnoreCase)) return "save";
            if (String.Equals(requestedPolicy, "skip", StringComparison.OrdinalIgnoreCase)) return "skip";
            return autoSaveSetting ? "save" : "ask";
        }

        // Plain-language confirmation prompt listing modified documents before a background export.
        internal static string FormatDirtyPrompt(IList<string> titles)
        {
            var list = (titles ?? new List<string>()).Where(t => !String.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0) return "";
            if (list.Count == 1)
                return list[0] + " has unsaved changes. Background exports read what's saved on disk.";
            string preview = String.Join(", ", list.Take(3)) + (list.Count > 3 ? ", ..." : "");
            return list.Count + " documents have unsaved changes (" + preview + "). Background exports read what's saved on disk.";
        }

        // The job for the window's export request. The background SolidWorks reads the files as saved; modified
        // writable documents ask for confirmation unless SavePolicy or AutoSaveBeforeExport says to save or skip.
        // Returns null (with dirtyTitles populated) when confirmation is needed before saving.
        private BackgroundJob MakeJob(Session current, Request message, ExportSettings settings, List<string> notes, out List<string> dirtyTitles)
        {
            dirtyTitles = null;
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
            var dirtyModels = new List<KeyValuePair<IModelDoc2, string>>();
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
                dirtyModels.Add(new KeyValuePair<IModelDoc2, string>(model, title));
            }
            if (dirtyModels.Count > 0)
            {
                string policy = EffectiveSavePolicy(message.SavePolicy, settings.AutoSaveBeforeExport);
                if (policy == "ask")
                {
                    dirtyTitles = dirtyModels.Select(pair => pair.Value).ToList();
                    return null;
                }
                if (policy == "save")
                {
                    var saved = new List<string>();
                    foreach (var pair in dirtyModels)
                    {
                        int errors = 0, warnings = 0;
                        bool ok;
                        try { ok = pair.Key.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings); }
                        catch (Exception error) { throw new InvalidOperationException("SolidWorks couldn't save " + pair.Value + " (" + error.Message + "). Save it yourself, then export."); }
                        if (!ok) throw new InvalidOperationException("SolidWorks couldn't save " + pair.Value + " (error " + errors + "). Save it yourself, then export.");
                        ExportLog.Note("Saved " + pair.Value + " for the background export.");
                        saved.Add(pair.Value);
                    }
                    if (saved.Count > 0)
                        notes.Insert(0, "Saved " + (saved.Count == 1 ? saved[0] : saved.Count + " documents (" + String.Join(", ", saved.Take(3)) + (saved.Count > 3 ? ", ..." : "") + ")") + ".");
                }
                else
                {
                    var titles = dirtyModels.Select(pair => pair.Value).ToList();
                    notes.Insert(0, titles.Count == 1
                        ? titles[0] + " wasn't saved, so the background export uses what's on disk."
                        : titles.Count + " documents weren't saved (" + String.Join(", ", titles.Take(3)) + (titles.Count > 3 ? ", ..." : "") + "), so the background export uses what's on disk.");
                }
            }

            Func<Row, DirectRow> toDirectRow = r => new DirectRow {
                Key = r.Key, Path = r.Path, Title = r.Title, Name = r.Name,
                Kind = r.Kind, Configuration = r.Configuration, Quantity = r.Quantity, Virtual = r.Virtual,
                SheetFlats = r.Flats == null ? null : r.Flats.Where(f => !f.Plate && !String.IsNullOrEmpty(f.Item)).Select(f => f.Item).Distinct().ToList(),
                PlateFlats = r.Flats == null ? null : r.Flats.Where(f => f.Plate && !String.IsNullOrEmpty(f.Item)).Select(f => f.Item).Distinct().ToList()
            };
            var directRows = new Dictionary<string, DirectRow>(StringComparer.OrdinalIgnoreCase);
            var directDrawings = new Dictionary<string, DirectDrawing>(StringComparer.OrdinalIgnoreCase);
            foreach (var output in outputs)
            {
                if (output == null || String.IsNullOrEmpty(output.Row)) continue;
                Row row;
                DrawingRow drw;
                if (output.Kind == "drawing" && current.Drawings.TryGetValue(output.Row, out drw))
                {
                    if (!directDrawings.ContainsKey(drw.Key))
                        directDrawings[drw.Key] = new DirectDrawing {
                            Key = drw.Key, Path = drw.Path, Title = drw.Title, Name = drw.Name,
                            Models = drw.Models == null ? new List<string>() : new List<string>(drw.Models)
                        };
                    if (drw.Models != null)
                        foreach (var modelKey in drw.Models)
                        {
                            Row modelRow;
                            if (current.Rows.TryGetValue(modelKey, out modelRow) && !directRows.ContainsKey(modelRow.Key))
                                directRows[modelRow.Key] = toDirectRow(modelRow);
                        }
                }
                else if (current.Rows.TryGetValue(output.Row, out row) && !directRows.ContainsKey(row.Key))
                {
                    directRows[row.Key] = toDirectRow(row);
                }
            }

            var directSources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var output in outputs)
            {
                if (output == null || String.IsNullOrEmpty(output.Row) || directSources.ContainsKey(output.Row)) continue;
                try
                {
                    Row srcRow;
                    DrawingRow srcDrw = null;
                    if (!current.Rows.TryGetValue(output.Row, out srcRow)) current.Drawings.TryGetValue(output.Row, out srcDrw);
                    if (srcRow != null || srcDrw != null)
                        directSources[output.Row] = SourceFiles(current, srcRow, srcDrw).Where(p => !String.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }
                catch (Exception) { }
            }

            return new BackgroundJob {
                SolidWorks = SolidWorksProgram(app.GetExecutablePath()), Document = document, Configuration = ActiveConfiguration(current.Document),
                Settings = settings, Outputs = outputs, Build = Math.Max(1, Math.Min(100000, message.BuildQuantity)), Report = message.Report,
                Title = current.DocumentTitle, Queued = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
                IncludeDrawings = outputs.Any(output => output.Kind == "drawing"),
                DirectRows = directRows.Values.ToList(),
                DirectDrawings = directDrawings.Values.ToList(),
                DirectSources = directSources,
                DirectFixedBodies = FixedBodyNames.Count > 0 ? new Dictionary<string, string>(FixedBodyNames, StringComparer.OrdinalIgnoreCase) : null
            };
        }

        private static int appDataMigrated;

        internal static string AppDataFolder()
        {
            string local = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
            string target = Path.Combine(local, "RRay", "Export");
            if (Interlocked.CompareExchange(ref appDataMigrated, 1, 0) == 0 && !Directory.Exists(target))
            {
                string legacy = Path.Combine(local, "AutoExport");
                if (Directory.Exists(legacy))
                    TryCopyDirectory(legacy, target);
            }
            return target;
        }

        private static void TryCopyDirectory(string sourceDir, string destDir)
        {
            try
            {
                Directory.CreateDirectory(destDir);
                foreach (string file in Directory.GetFiles(sourceDir))
                {
                    string dest = Path.Combine(destDir, Path.GetFileName(file));
                    if (!File.Exists(dest))
                    {
                        try { File.Copy(file, dest, false); } catch (Exception) { }
                    }
                }
                foreach (string sub in Directory.GetDirectories(sourceDir))
                    TryCopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
            }
            catch (Exception) { }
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
                ExportLog.Touch();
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
            // Share one ExportRecord and FileInfo stamp cache across every chunk of this job.
            current.SharedRecord = ExportRecord.Load();
            current.FileStampCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // Each output is identified by its index; the ones still to do, in the window's order.
            var pending = Enumerable.Range(0, outputs.Length).ToList();

            // Pre-filter unchanged and cross-folder cached outputs before starting SolidWorks or opening any document.
            if (!job.Replan && (settings.SkipUnchanged || settings.UseExportCache) && job.DirectSources != null && job.DirectSources.Count > 0 && outputs.Length > 0)
            {
                string contentSettings = ContentSettings(settings, job.Build);
                var rowMap = new Dictionary<string, DirectRow>(StringComparer.OrdinalIgnoreCase);
                if (job.DirectRows != null)
                    foreach (var d in job.DirectRows)
                        if (d != null && !String.IsNullOrEmpty(d.Key)) rowMap[d.Key] = d;
                var stampByRow = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int preSkipped = 0, preCached = 0;
                foreach (int index in pending.ToList())
                {
                    var output = outputs[index];
                    if (output == null || String.IsNullOrEmpty(output.Row) || String.IsNullOrEmpty(output.File)) continue;
                    List<string> srcFiles;
                    if (!job.DirectSources.TryGetValue(output.Row, out srcFiles) || srcFiles == null || srcFiles.Count == 0) continue;
                    string sources;
                    if (!stampByRow.TryGetValue(output.Row, out sources))
                    {
                        try { sources = FileStampsCached(srcFiles, current.FileStampCache); }
                        catch (Exception) { sources = null; }
                        stampByRow[output.Row] = sources;
                    }
                    if (sources == null) continue;
                    try
                    {
                        DirectRow dr;
                        rowMap.TryGetValue(output.Row, out dr);
                        string config = output.Kind == "drawing" ? "" : (dr == null ? "" : dr.Configuration ?? "");
                        int qty = output.Kind == "flats" && dr != null ? dr.Quantity : 0;
                        string full = Path.GetFullPath(ShortenOutputPath(output.File));
                        string stamp = Stamp(sources, contentSettings, output.Kind, output.Format, output.Item, config, qty);
                        if (settings.SkipUnchanged && File.Exists(full) && current.SharedRecord.Get(full) == stamp)
                        {
                            var res = Result("skipped", full, "Unchanged since its last export.");
                            res["unchanged"] = true;
                            res["seconds"] = 0.0;
                            if (output.Kind == "drawing") res["drawing"] = true;
                            results[index] = res;
                            pending.Remove(index);
                            preSkipped++;
                        }
                        else if (settings.UseExportCache && output.Kind != "asmflats")
                        {
                            bool skipConflict;
                            string resolved = ResolveConflict(full, settings.Conflict, out skipConflict);
                            if (!skipConflict && ExportCache.TryCopy(ExportCache.Key(output.Row, stamp), resolved))
                            {
                                var res = Result("ok", resolved, "");
                                res["seconds"] = 0.0;
                                if (output.Kind == "drawing") res["drawing"] = true;
                                if (output.Kind != "drawing" && settings.CheckDxf) CheckForLaser(res, output, resolved, settings);
                                current.SharedRecord.Set(resolved, stamp);
                                results[index] = res;
                                pending.Remove(index);
                                preCached++;
                            }
                        }
                    }
                    catch (Exception) { }
                }
                if (preSkipped > 0 || preCached > 0)
                    ExportLog.Note("  pre-filter: " + preSkipped + " unchanged, " + preCached + " served from export cache (of " + outputs.Length + ", before SolidWorks)");
                if (preCached > 0) try { current.SharedRecord.Save(); } catch (Exception) { }
                if (pending.Count == 0)
                {
                    over.Set();
                    ExportLog.FlushAndClose();
                    var skippedAnswer = Summarize(current, results, settings, job.Report, clock.Elapsed.TotalSeconds, job.Build);
                    return Serializer().Serialize(skippedAnswer);
                }
            }
            // Parallel multi-worker dispatch for large jobs when BackgroundWorkers > 1.
            if (settings.BackgroundWorkers > 1)
            {
                var shards = SplitIntoShards(job, pending, settings.BackgroundWorkers);
                if (shards != null && shards.Count >= 2)
                {
                    over.Set();
                    return RunParallelJob(job, settings, outputs, results, shards, stopFile, say, clock);
                }
            }
            // The SolidWorks kept from the last job, if it's still well.
            Process solidWorks = backgroundSolidWorks;
            backgroundSolidWorks = null;
            if (solidWorks != null && (solidWorks.HasExited || !Responds(app)))
            {
                CloseSolidWorks(solidWorks, false);
                solidWorks = null;
            }
            else if (solidWorks != null && NeedsRestart(solidWorks, backgroundParts))
            {
                long mb = PrivateMemoryBytes(solidWorks) / (1024 * 1024);
                ExportLog.Note("  restarting background SolidWorks (" + backgroundParts + " parts, " + mb + " MB private memory)");
                CloseSolidWorks(solidWorks, true);
                solidWorks = null;
            }
            else if (solidWorks != null)
            {
                ExportLog.Note("  using the SolidWorks already running in the background (process " + solidWorks.Id + ")");
                // Another document's files are closed first; the same document's stay open only if nothing in it was saved on disk since.
                bool stale = !String.Equals(backgroundDocument, job.Document, StringComparison.OrdinalIgnoreCase);
                if (!stale)
                {
                    try
                    {
                        var openDocs = app.GetDocuments() as object[];
                        if (openDocs != null)
                            foreach (var doc in openDocs.OfType<IModelDoc2>())
                            {
                                string path = SafePath(doc);
                                if (!String.IsNullOrEmpty(path) && File.Exists(path) && File.GetLastWriteTimeUtc(path) >= backgroundScannedAt.AddSeconds(-2))
                                {
                                    stale = true;
                                    break;
                                }
                            }
                    }
                    catch (Exception) { stale = true; }
                }
                try
                {
                    if (stale)
                    {
                        if (!String.IsNullOrEmpty(backgroundPipeName)) SendSimplePipeCommand(backgroundPipeName, "close_docs");
                        else app.CloseAllDocuments(true);
                    }
                }
                catch (Exception) { }
            }
            backgroundSolidWorks = solidWorks;
            bool scanned = false, replanned = false;
            int starts = 0;
            // Set when the job stopped on an error partway (said with the answer).
            string stopped = null;
            jobRunning = true;
            try
            {
                while ((pending.Count > 0 || (job.Replan && !replanned)) && !stopAsked)
                {
                    if (solidWorks == null || solidWorks.HasExited)
                    {
                        if (++starts > 2 + outputs.Length / CheckMemoryEveryParts * 2 + 4)
                            throw new InvalidOperationException("SolidWorks had to be started again too many times.");
                        status(starts == 1 ? "Starting SolidWorks in the background..." : "Starting SolidWorks again in the background, to carry on...");
                        solidWorks = backgroundSolidWorks = StartSolidWorks(job.SolidWorks, settings.KeepPdmAddIn);
                        backgroundParts = 0;
                        scanned = false;
                        // A moment to settle: a fresh SolidWorks once refused its first call ("the interface is unknown").
                        Thread.Sleep(500);
                    }

                    // Fast in-process path: send the full remaining pending list over the Named Pipe into the background
                    // SLDWORKS.exe add-in so OpenAndBind + ExportFiles run with zero cross-process COM marshaling.
                    if (!String.IsNullOrEmpty(backgroundPipeName))
                    {
                        string openMode = "reuse";
                        if (!scanned)
                        {
                            bool useHybrid = CanUseHybridBind(job, pending);
                            bool useDirect = !useHybrid && CanUseDirectMode(job, pending);
                            openMode = useHybrid ? "hybrid" : useDirect ? "direct" : "scan";
                        }
                        var pipeChunk = new List<int>(pending);
                        var pipeReq = new PipeExportRequest {
                            Cmd = "run_export", Job = job, Indices = pipeChunk.ToArray(),
                            ProgressOffset = results.Count(result => result != null),
                            ProgressTotal = current.ProgressTotal > 0 ? current.ProgressTotal : outputs.Length,
                            OpenMode = openMode, StopFile = stopFile, PartsSoFar = backgroundParts
                        };
                        doing = null;
                        ExportLog.FlushAndClose();
                        PipeExportReply pipeReply = null;
                        try
                        {
                            pipeReply = SendInProcessExport(backgroundPipeName, pipeReq, say, status);
                        }
                        catch (Exception error)
                        {
                            ExportLog.Note("In-process pipe error: " + error.Message);
                            pipeReply = new PipeExportReply { Ok = false, Faulted = true, Error = error.Message };
                        }

                        if (pipeReply != null && pipeReply.ReplannedOutputs != null && !replanned)
                        {
                            replanned = true;
                            outputs = pipeReply.ReplannedOutputs;
                            job.Outputs = outputs;
                            job.Report = pipeReply.ReplannedReport;
                            results = new Dictionary<string, object>[outputs.Length];
                            crashes = new int[outputs.Length];
                            pending = Enumerable.Range(0, outputs.Length).ToList();
                            pipeChunk = new List<int>(pending);
                            current.ProgressTotal = outputs.Length;
                        }
                        if (pipeReply != null && pipeReply.Ok)
                        {
                            scanned = true;
                            if (!String.IsNullOrEmpty(pipeReply.OpenedDoc)) backgroundDocument = pipeReply.OpenedDoc;
                            backgroundScannedAt = DateTime.UtcNow;
                        }
                        if (pipeReply != null && pipeReply.Warnings != null)
                            foreach (var w in pipeReply.Warnings)
                                if (!String.IsNullOrEmpty(w) && !current.Warnings.Contains(w)) current.Warnings.Add(w);

                        backgroundParts += pipeReply == null ? 0 : pipeReply.RowsProcessed;
                        bool pExited = solidWorks.HasExited;
                        bool pCrashed = pExited || pipeReply == null || !pipeReply.Ok || pipeReply.Faulted || pipeReply.Emptied;
                        var pResults = (pipeReply == null ? null : pipeReply.Results) ?? new Dictionary<string, object>[pipeChunk.Count];
                        bool pFirst = true;
                        for (int k = 0; k < pipeChunk.Count; k++)
                        {
                            int index = pipeChunk[k];
                            var result = k < pResults.Length ? pResults[k] : null;
                            string state = result == null ? null : (string)result["status"];
                            if (state == "ok" || state == "skipped" || state == "canceled" || (state == "failed" && !pCrashed))
                            {
                                results[index] = result;
                                pending.Remove(index);
                                continue;
                            }
                            if (!pCrashed) continue;
                            if (pFirst && ++crashes[index] >= 2)
                            {
                                results[index] = Result("failed", outputs[index].File, "SolidWorks failed twice while writing this file, so it was left.");
                                pending.Remove(index);
                            }
                            pFirst = false;
                        }
                        if (pCrashed)
                        {
                            status(pipeReply != null && pipeReply.Emptied ? "SolidWorks closed the assembly partway; starting it again to carry on from the next file..." :
                                pipeReply != null && pipeReply.Faulted ? "SolidWorks failed inside; starting it again to carry on from the next file..." :
                                "SolidWorks closed partway; starting it again to carry on from the next file...");
                            CloseSolidWorks(solidWorks, !pExited);
                            solidWorks = backgroundSolidWorks = null;
                        }
                        else if (pending.Count > 0 && !stopAsked && ((pipeReply != null && pipeReply.NeedRestart) || NeedsRestart(solidWorks, backgroundParts)))
                        {
                            long mb = PrivateMemoryBytes(solidWorks) / (1024 * 1024);
                            status("Starting a fresh SolidWorks for the next parts (" + backgroundParts + " parts, " + mb + " MB)...");
                            CloseSolidWorks(solidWorks, true);
                            solidWorks = backgroundSolidWorks = null;
                        }
                        continue;
                    }

                    if (!scanned)
                    {
                        bool useHybrid = CanUseHybridBind(job, pending);
                        bool useDirect = !useHybrid && CanUseDirectMode(job, pending);
                        if (useHybrid)
                        {
                            status("Opening " + Path.GetFileName(job.Document) + " (skipping background scan)...");
                            try { OpenAndBind(current, job); }
                            catch (COMException error)
                            {
                                if (!SolidWorksGone(error.Message)) throw;
                                ExportLog.Note("SolidWorks couldn't open " + Path.GetFileName(job.Document) + " (" + error.Message + "); starting it again.");
                                CloseSolidWorks(solidWorks, false);
                                solidWorks = backgroundSolidWorks = null;
                                Thread.Sleep(3000);
                                continue;
                            }
                            backgroundDocument = job.Document;
                            scanned = true;
                        }
                        else if (useDirect)
                        {
                            status("Preparing " + Plural(pending.Count, "file") + " directly (skipping assembly scan)...");
                            PrepareDirect(current, job);
                            scanned = true;
                        }
                        else
                        {
                            current.DirectMode = false;
                            current.DirectSources = null;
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
                        }
                        if (job.Replan && !replanned)
                        {
                            replanned = true;
                            string[][] plannedReport;
                            outputs = PlanOutputs(current, settings, job.Build, job.IncludeDrawings, out plannedReport);
                            job.Outputs = outputs;
                            job.Report = plannedReport;
                            results = new Dictionary<string, object>[outputs.Length];
                            crashes = new int[outputs.Length];
                            pending = Enumerable.Range(0, outputs.Length).ToList();
                            current.ProgressTotal = outputs.Length;
                            ExportLog.Note("  re-planned " + outputs.Length + " files for background export");
                        }
                        if (stopAsked) break;
                    }

                    // Run remaining pending files in one continuous ExportFiles pass (stopping early between file groups
                    // only if NeedsRestart triggers), eliminating 12-part teardown/re-init overhead.
                    var chunk = new List<int>(pending);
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
                    partSettings.ExportManifest = false;
                    partSettings.ExportZip = false;
                    partSettings.CombinePdf = false;   // once, over every file, at the end
                    partSettings.OpenFolder = false;
                    current.SolidWorksFaulted = false;
                    var swProc = solidWorks;
                    int partsBefore = backgroundParts;
                    current.ShouldStopAfterParts = processed =>
                        processed % CheckMemoryEveryParts == 0 && NeedsRestart(swProc, partsBefore + processed);
                    if (stopAsked) break;
                    try { Export(current, chunk.Select(index => outputs[index]).ToArray(), partSettings, job.Build, null); }
                    catch (Exception error) { ExportLog.Note("The export stopped: " + error.Message); }
                    current.ShouldStopAfterParts = null;
                    backgroundParts += current.LastRowsProcessed;

                    // Gone, not answering, or still running with the assembly no longer open in it (it was found
                    // emptied once, partway through a run): any of these starts a fresh SolidWorks.
                    bool exited = solidWorks.HasExited, answers = !exited && Responds(app);
                    bool emptied = answers && !current.DirectMode && !IsOpen(current.Document);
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
                    else if (pending.Count > 0 && !stopAsked && NeedsRestart(solidWorks, backgroundParts))
                    {
                        long mb = PrivateMemoryBytes(solidWorks) / (1024 * 1024);
                        // A fresh SolidWorks for the next parts.
                        status("Starting a fresh SolidWorks for the next parts (" + backgroundParts + " parts, " + mb + " MB)...");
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
                try { if (current.SharedRecord != null) current.SharedRecord.Save(); } catch (Exception) { }
                current.SharedRecord = null;
                current.FileStampCache = null;
                ExportLog.FlushAndClose();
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
            var answer = Summarize(current, results, settings, job.Report, clock.Elapsed.TotalSeconds, job.Build);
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

            // SolidWorks hidden (Visible false) still shows its window on the user's screen as it starts or opens parts.
            // Any window of its that shows is cloaked off-screen and fully transparent (alpha = 0, WS_EX_TOOLWINDOW)
            // within 50 ms during startup and 250 ms while running.
            new Thread(() => {
                var noted = new HashSet<IntPtr>();
                while (!over.WaitOne(startingSolidWorks ? 50 : 250))
                {
                    var running = backgroundSolidWorks;
                    if (running == null) continue;
                    try { HideWindows(running.Id, noted); }
                    catch (Exception) { return; }   // not on Windows (the tests)
                }
            }) { IsBackground = true, Name = "Auto Export window hider" }.Start();
        }

        private volatile bool startingSolidWorks;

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
            current.ExternalMetadata = job.PdmMetadata;
            current.DrawingMap = job.DrawingMap;
            backgroundScannedAt = DateTime.UtcNow;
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

        private IntPtr backgroundJobObject;

        private static readonly string[] StartupBlockerKeywords = {
            "SolidNetWork", "License", "Activation", "3DEXPERIENCE", "Sign In", "Log In"
        };

        // Classifies a window title shown during background SolidWorks startup as a license/sign-in blocker (or null).
        internal static string ClassifyStartupDialog(string title)
        {
            if (String.IsNullOrWhiteSpace(title)) return null;
            string clean = title.Trim();
            if (StartupBlockerKeywords.Any(kw => clean.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0))
                return "Background SolidWorks stopped on a license or sign-in dialog (\"" + clean + "\"). " +
                    "Check your SolidWorks license seat availability, or turn on 'Export in my SolidWorks' in Settings.";
            return null;
        }

        private static string FindStartupBlockerDialog(int pid)
        {
            string found = null;
            try
            {
                EnumWindows((window, unused) => {
                    int owner;
                    GetWindowThreadProcessId(window, out owner);
                    if (owner != pid) return true;
                    var title = new StringBuilder(256);
                    GetWindowText(window, title, title.Capacity);
                    string blocker = ClassifyStartupDialog(title.ToString());
                    if (blocker != null) { found = blocker; return false; }
                    return true;
                }, IntPtr.Zero);
            }
            catch (Exception) { }
            return found;
        }

        private Process StartSolidWorks(string executable, bool keepPdm = false)
        {
            executable = SolidWorksProgram(executable);
            if (String.IsNullOrEmpty(executable) || !File.Exists(executable))
                throw new InvalidOperationException("SolidWorks wasn't found at " + executable + ".");
            backgroundPipeName = null;
            string pipeName = "rray-export-bg-" + Guid.NewGuid().ToString("N");
            var psi = new ProcessStartInfo(executable, "/r") {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.EnvironmentVariables[InProcessPipeEnv] = pipeName;
            string suffix = ExportLog.GetSuffix();
            if (!String.IsNullOrEmpty(suffix)) psi.EnvironmentVariables[InProcessLogSuffixEnv] = suffix;
            var process = Process.Start(psi);
            AttachToKillOnCloseJob(process);
            // Publish process immediately so the window hider cloaks splash/main windows the instant they appear.
            backgroundSolidWorks = process;
            startingSolidWorks = true;
            var started = Stopwatch.StartNew();
            ISldWorks solidWorks = null;
            try
            {
                while (solidWorks == null)
                {
                    if (process.HasExited) throw new InvalidOperationException("SolidWorks closed while starting (exit code " + process.ExitCode + ").");
                    if (started.Elapsed > TimeSpan.FromSeconds(15))
                    {
                        string blocker = FindStartupBlockerDialog(process.Id);
                        if (blocker != null) throw new InvalidOperationException(blocker);
                    }
                    if (started.Elapsed > TimeSpan.FromMinutes(5)) { throw new InvalidOperationException("SolidWorks didn't start within 5 minutes."); }
                    Thread.Sleep(100);
                    solidWorks = FromRunningObjects(process.Id);
                }
                // Hide as early as COM accepts calls, before add-ins finish loading.
                try { solidWorks.Visible = false; } catch (COMException) { }
                try { solidWorks.UserControl = false; } catch (COMException) { }
                try { var frame = solidWorks.Frame(); if (frame != null) LateSet(frame, "KeepInvisible", true); } catch (Exception) { }
                // SolidWorks says when it has finished starting (add-ins loaded); older versions don't, so it's given a moment.
                while (started.Elapsed < TimeSpan.FromMinutes(5))
                {
                    if (started.Elapsed > TimeSpan.FromSeconds(20))
                    {
                        string blocker = FindStartupBlockerDialog(process.Id);
                        if (blocker != null) throw new InvalidOperationException(blocker);
                    }
                    var done = LateGet(solidWorks, "StartupProcessCompleted");
                    if (!(done is bool) || (bool)done) break;
                    Thread.Sleep(250);
                }
            }
            catch
            {
                backgroundSolidWorks = null;
                try { if (!process.HasExited) process.Kill(); } catch (Exception) { }
                throw;
            }
            finally
            {
                startingSolidWorks = false;
            }
            try { solidWorks.Visible = false; } catch (COMException) { }
            try { solidWorks.UserControl = false; } catch (COMException) { }
            try { var frame = solidWorks.Frame(); if (frame != null) LateSet(frame, "KeepInvisible", true); } catch (Exception) { }
            // Documents keep their windows (the window hider hides them): with DocumentVisible off for parts, or even
            // just for drawings, every flat-pattern export failed (2026-12-04), as SolidWorks exports a flat pattern
            // through a drawing of its own.
            app = solidWorks;
            SolidWorksApp = solidWorks;
            try { MathUtility = LateCall(solidWorks, "GetMathUtility"); } catch (Exception) { MathUtility = null; }
            PartBendsCache.Clear();
            FixedBodyNames.Clear();
            // Probe for our in-process add-in pipe inside this background SolidWorks (falls back cleanly to out-of-process COM if unavailable).
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (PingInProcessPipe(pipeName, 250)) { backgroundPipeName = pipeName; break; }
                Thread.Sleep(150);
            }
            if (!String.IsNullOrEmpty(backgroundPipeName))
            {
                ExportLog.Note("  SolidWorks started (process " + process.Id + ") in " + Duration(started.Elapsed.TotalSeconds) + " [in-process worker connected]");
                SendSimplePipeCommand(backgroundPipeName, keepPdm ? "unload_addins_keep_pdm" : "unload_addins");
            }
            else
            {
                ExportLog.Note("  SolidWorks started (process " + process.Id + ") in " + Duration(started.Elapsed.TotalSeconds) + " [out-of-process COM]");
                UnloadNonEssentialAddIns(solidWorks, keepPdm);
            }
            return process;
        }

        // Closes the background SolidWorks: asked to exit, then ended if it doesn't. A crashed one is only cleared up.
        private void CloseSolidWorks(Process process, bool ask)
        {
            string pipe = backgroundPipeName;
            backgroundPipeName = null;
            if (ask)
            {
                if (!String.IsNullOrEmpty(pipe) && SendSimplePipeCommand(pipe, "exit", 5000)) { }
                else try { app.CloseAllDocuments(true); app.ExitApp(); } catch (Exception) { }
            }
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

        // Cloaks every visible top-level window of process `id` off-screen and fully transparent (alpha = 0,
        // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) instead of SW_HIDE, so the user never sees it or loses focus while
        // SolidWorks keeps a live Win32/OpenGL window context for ExportToDWG2.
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
                RECT rect;
                bool alreadyOffscreen = noted.Contains(window) && GetWindowRect(window, out rect) && rect.Left <= -16000;
                if (alreadyOffscreen) continue;
                try
                {
                    long exStyle = GetWindowLongPtr(window, -20).ToInt64(); // GWL_EXSTYLE
                    long cloakedStyle = (exStyle | 0x00080000L | 0x00000080L | 0x08000000L) & ~0x00040000L; // +LAYERED, +TOOLWINDOW, +NOACTIVATE, -APPWINDOW
                    if (cloakedStyle != exStyle) SetWindowLongPtr(window, -20, new IntPtr(cloakedStyle));
                    SetLayeredWindowAttributes(window, 0, 0, 0x2); // LWA_ALPHA = 0 (invisible)
                    SetWindowPos(window, IntPtr.Zero, -32000, -32000, 0, 0, 0x0001 | 0x0004 | 0x0010 | 0x0020); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED
                }
                catch (Exception)
                {
                    ShowWindow(window, 0);   // fallback SW_HIDE
                }
                Interlocked.Increment(ref windowsHidden);
                if (noted.Add(window))
                {
                    var title = new StringBuilder(256);
                    GetWindowText(window, title, title.Capacity);
                    ExportLog.Note("  cloaked a SolidWorks window off-screen: \"" + title + "\"");
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr window, out int processId);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr window, uint crKey, byte bAlpha, uint dwFlags);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);

        [DllImport("ole32.dll")] private static extern int CoRegisterMessageFilter(IOleMessageFilter filter, out IOleMessageFilter previous);
        [DllImport("ole32.dll")] private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);
        [DllImport("ole32.dll")] private static extern int CreateBindCtx(int reserved, out IBindCtx context);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string name);
        [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);
        [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        private void AttachToKillOnCloseJob(Process process)
        {
            try
            {
                if (backgroundJobObject == IntPtr.Zero)
                {
                    IntPtr job = CreateJobObject(IntPtr.Zero, null);
                    if (job != IntPtr.Zero)
                    {
                        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                        if (SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))))
                            backgroundJobObject = job;
                    }
                }
                if (backgroundJobObject != IntPtr.Zero) AssignProcessToJobObject(backgroundJobObject, process.Handle);
            }
            catch (Exception) { }
        }

        // The SolidWorks of process `id`, as it registers itself ("SolidWorks_PID_<id>"), or null until it has.
        private static ISldWorks FromRunningObjects(int id)
        {
            IRunningObjectTable table;
            if (GetRunningObjectTable(0, out table) != 0 || table == null) return null;
            IEnumMoniker monikers;
            table.EnumRunning(out monikers);
            if (monikers == null) return null;
            var one = new IMoniker[1];
            string wanted = "SolidWorks_PID_" + id.ToString(CultureInfo.InvariantCulture);
            while (monikers.Next(1, one, IntPtr.Zero) == 0)
            {
                try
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
                catch (Exception) { }
            }
            return null;
        }
    }
}
