using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace RRay.Export
{
    // Headless job execution contract for external callers such as RRay PDM:
    //   RRay.Export.Worker.exe --run-job <spec.json> [--manifest <out.json>] [--stop <stop.flag>] [--log <tag>]
    //
    // Exit codes:
    //   0 = All artifacts succeeded (and FailOnLaserCheck passed if enabled).
    //   1 = Completed with one or more failed/canceled artifacts, or FailOnLaserCheck gate rejected the release.
    //   2 = Fatal / invalid invocation, unreadable spec, missing document, or unrecoverable worker error.
    public sealed partial class AddIn
    {
        internal sealed class HeadlessJobSpec
        {
            public int SchemaVersion { get; set; }
            public string SolidWorks { get; set; }
            public string Document { get; set; }
            public string Configuration { get; set; }
            public string OutputFolder { get; set; }
            public string Subfolder { get; set; }
            public string Preset { get; set; }
            public string PresetFile { get; set; }
            public Dictionary<string, object> Settings { get; set; }
            public bool? IncludeDrawings { get; set; }
            public int BuildQuantity { get; set; }
            public bool? NeverSave { get; set; }
            public bool FailOnLaserCheck { get; set; }
            public Dictionary<string, string> PdmMetadata { get; set; }
            public Dictionary<string, List<string>> DrawingMap { get; set; }
        }

        private static string DiscoverSolidWorksExe(string configured)
        {
            if (!String.IsNullOrWhiteSpace(configured))
            {
                string resolved = SolidWorksProgram(configured.Trim());
                if (File.Exists(resolved)) return resolved;
            }
            string standard = @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe";
            if (File.Exists(standard)) return standard;
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\SLDWORKS.exe"))
                {
                    var path = key == null ? null : key.GetValue("") as string;
                    if (!String.IsNullOrEmpty(path) && File.Exists(path)) return path;
                }
            }
            catch (Exception) { }
            return standard;
        }

        private static Dictionary<string, object> LoadPresetSettingsForHeadless(HeadlessJobSpec spec, ExportSettings fallback)
        {
            var serializer = Serializer();
            if (!String.IsNullOrWhiteSpace(spec.PresetFile))
            {
                if (!File.Exists(spec.PresetFile))
                    throw new InvalidOperationException("Preset file not found: " + spec.PresetFile);
                var parsed = serializer.DeserializeObject(File.ReadAllText(spec.PresetFile)) as Dictionary<string, object>;
                object settingsObj;
                if (parsed == null || !parsed.TryGetValue("settings", out settingsObj) || !(settingsObj is Dictionary<string, object>))
                    throw new InvalidOperationException("Preset file doesn't contain a valid 'settings' object: " + spec.PresetFile);
                return (Dictionary<string, object>)settingsObj;
            }
            if (!String.IsNullOrWhiteSpace(spec.Preset))
            {
                string teamFolder = fallback == null ? null : fallback.TeamPresetsFolder;
                foreach (var item in PresetStore.Load(teamFolder))
                {
                    var dict = item as Dictionary<string, object>;
                    object nameObj, settingsObj;
                    if (dict != null && dict.TryGetValue("name", out nameObj) && nameObj is string &&
                        String.Equals(((string)nameObj).Trim(), spec.Preset.Trim(), StringComparison.OrdinalIgnoreCase) &&
                        dict.TryGetValue("settings", out settingsObj) && settingsObj is Dictionary<string, object>)
                        return (Dictionary<string, object>)settingsObj;
                }
                throw new InvalidOperationException("Named preset not found: " + spec.Preset);
            }
            return null;
        }

        private static Dictionary<string, string> CleanStringMap(Dictionary<string, string> raw)
        {
            var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (raw == null) return clean;
            foreach (var pair in raw)
                if (!String.IsNullOrWhiteSpace(pair.Key) && pair.Value != null)
                    clean[pair.Key.Trim()] = pair.Value.Trim();
            return clean;
        }

        private static Dictionary<string, List<string>> CleanDrawingMap(Dictionary<string, List<string>> raw)
        {
            var clean = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (raw == null) return clean;
            foreach (var pair in raw)
            {
                if (String.IsNullOrWhiteSpace(pair.Key) || pair.Value == null) continue;
                var files = pair.Value.Where(f => !String.IsNullOrWhiteSpace(f)).Select(f => f.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (files.Count > 0) clean[pair.Key.Trim()] = files;
            }
            return clean;
        }

        // Parses a HeadlessJobSpec JSON string into a normalized BackgroundJob (unit-tested without SolidWorks).
        private static BackgroundJob BuildHeadlessJob(string specJson, out HeadlessJobSpec parsedSpec, ExportSettings fallbackSettings = null, bool requireDocumentExists = true)
        {
            if (String.IsNullOrWhiteSpace(specJson))
                throw new InvalidOperationException("Job spec JSON is empty.");
            var serializer = Serializer();
            var rawDict = serializer.DeserializeObject(specJson) as Dictionary<string, object>;
            if (rawDict == null)
                throw new InvalidOperationException("Job spec must be a JSON object.");

            // Case-insensitive lookup helper so callers can use camelCase (schema docs) or PascalCase.
            var ci = new Dictionary<string, object>(rawDict, StringComparer.OrdinalIgnoreCase);
            Func<string, string> str = key => { object v; return ci.TryGetValue(key, out v) && v != null ? v.ToString() : null; };
            Func<string, bool?> optBool = key => { object v; return ci.TryGetValue(key, out v) && v is bool ? (bool?)v : null; };
            Func<string, int> optInt = key => {
                object v;
                if (!ci.TryGetValue(key, out v) || v == null) return 0;
                try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch (Exception) { return 0; }
            };

            var spec = new HeadlessJobSpec {
                SchemaVersion = optInt("schemaVersion") > 0 ? optInt("schemaVersion") : 1,
                SolidWorks = str("solidWorks"),
                Document = str("document"),
                Configuration = str("configuration") ?? "",
                OutputFolder = str("outputFolder"),
                Subfolder = ci.ContainsKey("subfolder") ? (str("subfolder") ?? "") : null,
                Preset = str("preset"),
                PresetFile = str("presetFile"),
                IncludeDrawings = optBool("includeDrawings"),
                BuildQuantity = Math.Max(1, Math.Min(100000, optInt("buildQuantity") > 0 ? optInt("buildQuantity") : 1)),
                NeverSave = optBool("neverSave"),
                FailOnLaserCheck = optBool("failOnLaserCheck") ?? false
            };

            object settingsObj;
            if (ci.TryGetValue("settings", out settingsObj) && settingsObj is Dictionary<string, object>)
                spec.Settings = (Dictionary<string, object>)settingsObj;

            object pdmObj;
            if (ci.TryGetValue("pdmMetadata", out pdmObj) && pdmObj is Dictionary<string, object>)
            {
                spec.PdmMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in (Dictionary<string, object>)pdmObj)
                    if (!String.IsNullOrWhiteSpace(pair.Key) && pair.Value != null)
                        spec.PdmMetadata[pair.Key.Trim()] = pair.Value.ToString();
            }

            object mapObj;
            if (ci.TryGetValue("drawingMap", out mapObj) && mapObj is Dictionary<string, object>)
            {
                spec.DrawingMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in (Dictionary<string, object>)mapObj)
                {
                    if (String.IsNullOrWhiteSpace(pair.Key) || pair.Value == null) continue;
                    var list = new List<string>();
                    if (pair.Value is string) list.Add((string)pair.Value);
                    else if (pair.Value is IEnumerable)
                        foreach (var item in (IEnumerable)pair.Value)
                            if (item != null && !String.IsNullOrWhiteSpace(item.ToString())) list.Add(item.ToString());
                    if (list.Count > 0) spec.DrawingMap[pair.Key.Trim()] = list;
                }
            }

            if (spec.SchemaVersion != 1)
                throw new InvalidOperationException("Unsupported job spec schemaVersion: " + spec.SchemaVersion + " (expected 1).");
            if (String.IsNullOrWhiteSpace(spec.Document))
                throw new InvalidOperationException("Job spec is missing required field 'document'.");
            if (requireDocumentExists && !File.Exists(spec.Document))
                throw new InvalidOperationException("Input document not found: " + spec.Document);
            if (String.IsNullOrWhiteSpace(spec.OutputFolder))
                throw new InvalidOperationException("Job spec is missing required field 'outputFolder'.");

            // Merge settings: Defaults <- Preset/PresetFile <- inline spec.settings <- headless invariants.
            var merged = serializer.Deserialize<Dictionary<string, object>>(serializer.Serialize(ExportSettings.Defaults()));
            var presetDict = LoadPresetSettingsForHeadless(spec, fallbackSettings);
            if (presetDict != null)
                foreach (var pair in presetDict) if (pair.Value != null) merged[pair.Key] = pair.Value;
            if (spec.Settings != null)
                foreach (var pair in spec.Settings) if (pair.Value != null) merged[pair.Key] = pair.Value;

            var settings = serializer.ConvertToType<ExportSettings>(merged).Clean();
            settings.OutputLocation = "custom";
            settings.OutputFolder = spec.OutputFolder.Trim();
            if (spec.Subfolder != null) settings.Subfolder = spec.Subfolder.Trim();
            settings.OpenFolder = false;
            settings.NotifyWhenDone = false;
            settings.AutoSaveBeforeExport = false;
            settings.ExportManifest = true;
            if (spec.FailOnLaserCheck) settings.CheckDxf = true;

            bool includeDrawings = spec.IncludeDrawings ?? !String.IsNullOrWhiteSpace(settings.DrawingFormats);
            parsedSpec = spec;
            return new BackgroundJob {
                SolidWorks = DiscoverSolidWorksExe(spec.SolidWorks),
                Document = Path.GetFullPath(spec.Document),
                Configuration = spec.Configuration ?? "",
                Settings = settings,
                Outputs = new Output[0],
                Build = spec.BuildQuantity,
                Report = null,
                Title = Path.GetFileName(spec.Document),
                Queued = NowText(),
                RunAt = "now",
                Repeat = null,
                Replan = true,
                IncludeDrawings = includeDrawings,
                FailOnLaserCheck = spec.FailOnLaserCheck,
                PdmMetadata = CleanStringMap(spec.PdmMetadata),
                DrawingMap = CleanDrawingMap(spec.DrawingMap)
            };
        }

        // Evaluates the worker's exported JSON answer against failure counts and FailOnLaserCheck release gating.
        internal static void EvaluateHeadlessOutcome(string exportedJson, bool failOnLaserCheck,
            out int exitCode, out string gateReason, out int failedCount, out int laserWarningCount, out string manifestPath)
        {
            exitCode = 2;
            gateReason = "";
            failedCount = 0;
            laserWarningCount = 0;
            manifestPath = "";
            if (String.IsNullOrWhiteSpace(exportedJson))
            {
                gateReason = "Worker produced no export result.";
                return;
            }
            var parsed = Serializer().DeserializeObject(exportedJson) as Dictionary<string, object>;
            if (parsed == null)
            {
                gateReason = "Worker result was not valid JSON.";
                return;
            }
            object manObj;
            if (parsed.TryGetValue("manifest", out manObj) && manObj is string) manifestPath = (string)manObj;

            int canceled = 0;
            object resObj;
            var results = parsed.TryGetValue("results", out resObj) ? resObj as IEnumerable : null;
            if (results != null)
            {
                foreach (var entryObj in results)
                {
                    var entry = entryObj as Dictionary<string, object>;
                    if (entry == null) continue;
                    object stObj;
                    string st = entry.TryGetValue("status", out stObj) ? stObj as string ?? "" : "";
                    if (st == "failed") failedCount++;
                    else if (st == "canceled") canceled++;
                    object chkObj;
                    if (entry.TryGetValue("check", out chkObj) && chkObj is IEnumerable && !(chkObj is string))
                    {
                        bool any = false;
                        foreach (var _ in (IEnumerable)chkObj) { any = true; break; }
                        if (any) laserWarningCount++;
                    }
                }
            }
            object okObj;
            bool ok = parsed.TryGetValue("ok", out okObj) && okObj is bool && (bool)okObj;

            if (!ok || failedCount > 0 || canceled > 0)
            {
                exitCode = 1;
                gateReason = failedCount > 0
                    ? Plural(failedCount, "file") + " failed to export."
                    : canceled > 0 ? Plural(canceled, "file") + " canceled before export."
                    : "Export did not complete cleanly.";
                return;
            }
            if (failOnLaserCheck && laserWarningCount > 0)
            {
                exitCode = 1;
                gateReason = "Laser check gate failed: " + Plural(laserWarningCount, "flat-pattern DXF") + " reported cut-geometry issues.";
                return;
            }
            exitCode = 0;
            gateReason = "";
        }

        // Ensures the requested --manifest output file always exists as a valid schema-v1 JSON manifest enriched with
        // headless gate status, exitCode, and pdmMetadata (even if the job failed fatally before Summarize ran).
        internal static void WriteHeadlessManifest(string targetManifestPath, string producedManifestPath, HeadlessJobSpec spec,
            int exitCode, string gateReason, string fatalError = null)
        {
            if (String.IsNullOrWhiteSpace(targetManifestPath)) return;
            var serializer = Serializer();
            Dictionary<string, object> manifest = null;
            if (!String.IsNullOrEmpty(producedManifestPath) && File.Exists(producedManifestPath))
            {
                try { manifest = serializer.DeserializeObject(File.ReadAllText(producedManifestPath)) as Dictionary<string, object>; }
                catch (Exception) { manifest = null; }
            }
            if (manifest == null)
            {
                manifest = new Dictionary<string, object> {
                    { "schemaVersion", 1 },
                    { "exportVersion", Version },
                    { "generatedUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                    { "document", spec == null ? "" : spec.Document ?? "" },
                    { "documentTitle", spec == null || String.IsNullOrEmpty(spec.Document) ? "" : Path.GetFileName(spec.Document) },
                    { "configuration", spec == null ? "" : spec.Configuration ?? "" },
                    { "buildQuantity", spec == null ? 1 : Math.Max(1, spec.BuildQuantity) },
                    { "durationSeconds", 0.0 },
                    { "rootFolder", spec == null ? "" : spec.OutputFolder ?? "" },
                    { "summary", new Dictionary<string, object> {
                        { "total", 0 }, { "written", 0 }, { "unchanged", 0 }, { "skipped", 0 },
                        { "failed", 0 }, { "canceled", 0 }, { "laserWarnings", 0 }, { "ok", false }
                    }},
                    { "artifacts", new List<object>() }
                };
            }
            var summary = manifest.ContainsKey("summary") ? manifest["summary"] as Dictionary<string, object> : null;
            if (summary == null)
            {
                summary = new Dictionary<string, object>();
                manifest["summary"] = summary;
            }
            bool gateFailed = exitCode != 0 && !String.IsNullOrEmpty(gateReason);
            summary["ok"] = exitCode == 0;
            summary["exitCode"] = exitCode;
            summary["gateFailed"] = gateFailed;
            summary["gateReason"] = gateReason ?? "";
            if (!String.IsNullOrEmpty(fatalError)) summary["error"] = fatalError;
            if (spec != null && spec.PdmMetadata != null && spec.PdmMetadata.Count > 0)
                manifest["pdmMetadata"] = CleanStringMap(spec.PdmMetadata);

            string dir = Path.GetDirectoryName(targetManifestPath);
            if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = targetManifestPath + ".partial";
            if (File.Exists(temp)) File.Delete(temp);
            File.WriteAllText(temp, serializer.Serialize(manifest), new UTF8Encoding(false));
            if (File.Exists(targetManifestPath)) File.Delete(targetManifestPath);
            File.Move(temp, targetManifestPath);
        }

        // Entry point for RRay.Export.Worker.exe --run-job <spec.json> [--manifest <out.json>] [--stop <stop.flag>] [--log <tag>].
        public static int RunHeadlessJob(string specFile, string manifestFile, string stopFile, string logTag)
        {
            if (!String.IsNullOrWhiteSpace(logTag)) ExportLog.SetSuffix("-" + Regex.Replace(logTag.Trim(), @"[^A-Za-z0-9_-]", "_"));
            else ExportLog.SetSuffix("-headless");
            try { IOleMessageFilter previous; CoRegisterMessageFilter(new RetryFilter(), out previous); }
            catch (Exception) { }

            HeadlessJobSpec spec = null;
            var serializer = Serializer();
            try
            {
                if (String.IsNullOrWhiteSpace(specFile) || !File.Exists(specFile))
                    throw new InvalidOperationException("Job spec file not found: " + (specFile ?? "(none)"));
                string specJson = File.ReadAllText(specFile);
                var fallback = ExportSettings.Load();
                var job = BuildHeadlessJob(specJson, out spec, fallback, true);
                if (String.IsNullOrWhiteSpace(manifestFile))
                    manifestFile = Path.Combine(job.Settings.OutputFolder, "export manifest.json");

                var addIn = new AddIn();
                var over = new ManualResetEvent(false);
                addIn.WatchBackgroundSolidWorks(over);
                try
                {
                    string answer = addIn.RunJob(job, stopFile, message => {
                        try { Console.Out.WriteLine(serializer.Serialize(message)); Console.Out.Flush(); }
                        catch (Exception) { }
                    });
                    int exitCode, failedCount, laserWarnings;
                    string gateReason, producedManifest;
                    EvaluateHeadlessOutcome(answer, spec.FailOnLaserCheck, out exitCode, out gateReason, out failedCount, out laserWarnings, out producedManifest);
                    WriteHeadlessManifest(manifestFile, producedManifest, spec, exitCode, gateReason);
                    try
                    {
                        Console.Out.WriteLine(serializer.Serialize(new {
                            type = "headlessResult", exitCode, ok = exitCode == 0, gateReason, failed = failedCount,
                            laserWarnings, manifest = manifestFile
                        }));
                        Console.Out.Flush();
                    }
                    catch (Exception) { }
                    return exitCode;
                }
                finally
                {
                    over.Set();
                    addIn.CloseBackgroundSolidWorks();
                }
            }
            catch (Exception error)
            {
                ExportLog.Note("Headless job failed fatally: " + error);
                try { WriteHeadlessManifest(manifestFile, null, spec, 2, error.Message, error.Message); } catch (Exception) { }
                try
                {
                    Console.Error.WriteLine(error.Message);
                    Console.Out.WriteLine(serializer.Serialize(new { type = "headlessResult", exitCode = 2, ok = false, error = error.Message, manifest = manifestFile ?? "" }));
                    Console.Out.Flush();
                }
                catch (Exception) { }
                return 2;
            }
        }
    }
}
