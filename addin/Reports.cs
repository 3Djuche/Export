using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace RRay.Export
{
    // After an export: a CSV report of what was written, for quoting, the shop floor or nesting software, and a zip
    // of the files, ready to send. Both are settings, and both go in the deepest folder that holds everything written.
    public sealed partial class AddIn
    {
        // The report's columns. The window sends, for each file, the values from Kind to Width, in this order.
        internal static readonly string[] ReportColumns = {
            "File", "Folder", "Status", "Kind", "Format", "Part", "Configuration", "Item", "Description", "Quantity", "Material",
            "Thickness", "Length", "Width", "Note", "Seconds"
        };

        // One CSV field: quoted when it holds a comma, quote or line break, with quotes doubled. A field that starts
        // like a formula (=, +, -, @) gets an apostrophe, so a spreadsheet shows it as text.
        internal static string CsvField(string value)
        {
            string text = value ?? "";
            if (text.Length > 0 && "=+-@".IndexOf(text[0]) >= 0 && !IsNumber(text)) text = "'" + text;
            return text.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
        }

        private static bool IsNumber(string text)
        {
            double value;
            return Double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        // Writes the report beside the files and returns its path. UTF-8 with a byte-order mark, so Excel reads it right.
        internal static string WriteReport(string folder, string documentTitle, IList<Dictionary<string, object>> results, IList<string[]> details)
        {
            string stem = Path.GetFileNameWithoutExtension(documentTitle ?? "");
            string path = Path.Combine(folder, (stem.Length > 0 ? stem + " " : "") + "export report.csv");
            var text = new StringBuilder();
            text.Append(String.Join(",", ReportColumns.Select(CsvField))).Append("\r\n");
            for (int i = 0; i < results.Count; i++)
            {
                var result = results[i];
                if (result == null) continue;
                string file = result["file"] as string ?? "";
                string status = result["status"] as string ?? "";
                var row = i < details.Count && details[i] != null ? details[i] : new string[0];
                Func<int, string> detail = index => index < row.Length ? row[index] ?? "" : "";
                var fields = new[] {
                    file.Length > 0 ? Path.GetFileName(file) : "", file.Length > 0 ? Path.GetDirectoryName(file) : "", status,
                    detail(0), detail(1), detail(2), detail(3), detail(4), detail(5), detail(6), detail(7), detail(8), detail(9), detail(10),
                    result["message"] as string ?? "",
                    result.ContainsKey("seconds") ? Convert.ToDouble(result["seconds"]).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : ""
                };
                text.Append(String.Join(",", fields.Select(CsvField))).Append("\r\n");
            }
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(true));
            return path;
        }

        private static string Sha256File(string file)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var stream = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        // Writes a structured v1 JSON manifest beside the exported files (for RRay PDM, nesting/CAM, or ERP handoff).
        internal static string WriteManifest(string folder, string documentTitle, string documentPath, string configuration,
            int build, double seconds, IList<Dictionary<string, object>> results, IList<string[]> details)
        {
            string stem = Path.GetFileNameWithoutExtension(documentTitle ?? "");
            string path = Path.Combine(folder, (stem.Length > 0 ? stem + " " : "") + "export manifest.json");
            string root = folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var list = results ?? new List<Dictionary<string, object>>();
            var detailRows = details ?? new List<string[]>();

            int written = 0, unchangedCount = 0, skipped = 0, failed = 0, canceled = 0, laserWarnings = 0;
            var artifacts = new List<Dictionary<string, object>>();
            for (int i = 0; i < list.Count; i++)
            {
                var result = list[i];
                if (result == null) continue;
                string file = result.ContainsKey("file") ? result["file"] as string ?? "" : "";
                string status = result.ContainsKey("status") ? result["status"] as string ?? "" : "";
                bool isUnchanged = result.ContainsKey("unchanged") && result["unchanged"] is bool && (bool)result["unchanged"];
                bool isDrawing = result.ContainsKey("drawing") && result["drawing"] is bool && (bool)result["drawing"];
                if (status == "ok") written++;
                else if (isUnchanged) unchangedCount++;
                else if (status == "skipped") skipped++;
                else if (status == "failed") failed++;
                else if (status == "canceled") canceled++;

                var checks = new List<string>();
                object checkObj;
                if (result.TryGetValue("check", out checkObj) && checkObj is IEnumerable<string>)
                    checks.AddRange((IEnumerable<string>)checkObj);
                else if (checkObj is System.Collections.IEnumerable && !(checkObj is string))
                    foreach (var item in (System.Collections.IEnumerable)checkObj)
                        if (item != null) checks.Add(item.ToString());
                if (checks.Count > 0) laserWarnings++;

                var row = i < detailRows.Count && detailRows[i] != null ? detailRows[i] : new string[0];
                Func<int, string> detail = index => index < row.Length ? row[index] ?? "" : "";

                long sizeBytes = 0;
                string sha256 = "";
                if (!String.IsNullOrEmpty(file) && (status == "ok" || isUnchanged) && File.Exists(file))
                {
                    try
                    {
                        sizeBytes = new FileInfo(file).Length;
                        sha256 = Sha256File(file);
                    }
                    catch (Exception) { }
                }

                string rel = !String.IsNullOrEmpty(file) && file.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    ? file.Substring(root.Length).Replace('\\', '/')
                    : (file.Length > 0 ? Path.GetFileName(file) : "");

                artifacts.Add(new Dictionary<string, object> {
                    { "file", file },
                    { "relativePath", rel },
                    { "fileName", file.Length > 0 ? Path.GetFileName(file) : "" },
                    { "status", status },
                    { "unchanged", isUnchanged },
                    { "drawing", isDrawing },
                    { "sizeBytes", sizeBytes },
                    { "sha256", sha256 },
                    { "kind", detail(0) },
                    { "format", detail(1) },
                    { "part", detail(2) },
                    { "configuration", detail(3) },
                    { "item", detail(4) },
                    { "description", detail(5) },
                    { "quantity", detail(6) },
                    { "material", detail(7) },
                    { "thickness", detail(8) },
                    { "length", detail(9) },
                    { "width", detail(10) },
                    { "note", result.ContainsKey("message") ? result["message"] as string ?? "" : "" },
                    { "laserChecks", checks },
                    { "seconds", result.ContainsKey("seconds") ? Math.Round(Convert.ToDouble(result["seconds"]), 2) : 0.0 }
                });
            }

            var manifest = new Dictionary<string, object> {
                { "schemaVersion", 1 },
                { "exportVersion", Version },
                { "generatedUtc", DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) },
                { "document", documentPath ?? "" },
                { "documentTitle", documentTitle ?? "" },
                { "configuration", configuration ?? "" },
                { "buildQuantity", Math.Max(1, build) },
                { "durationSeconds", Math.Round(Math.Max(0.0, seconds), 2) },
                { "rootFolder", folder ?? "" },
                { "summary", new Dictionary<string, object> {
                    { "total", artifacts.Count },
                    { "written", written },
                    { "unchanged", unchangedCount },
                    { "skipped", skipped },
                    { "failed", failed },
                    { "canceled", canceled },
                    { "laserWarnings", laserWarnings },
                    { "ok", failed == 0 }
                }},
                { "artifacts", artifacts }
            };

            string temporary = path + ".partial";
            if (File.Exists(temporary)) File.Delete(temporary);
            File.WriteAllText(temporary, Serializer().Serialize(manifest), new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
            return path;
        }

        private static readonly HashSet<string> AlreadyCompressedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".pdf", ".3mf", ".eprt", ".easm", ".edrw", ".png", ".jpg", ".jpeg", ".zip", ".3dxml"
        };

        // Zips the files into one archive in `folder`, each under its path below that folder.
        internal static string WriteZip(string folder, string documentTitle, IEnumerable<string> files)
        {
            string stem = Path.GetFileNameWithoutExtension(documentTitle ?? "");
            string path = Path.Combine(folder, (stem.Length > 0 ? stem + " " : "") + "export.zip");
            string root = folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            string temporary = path + ".partial";
            if (File.Exists(temporary)) File.Delete(temporary);
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    if (String.IsNullOrEmpty(file) || !File.Exists(file) || String.Equals(file, path, StringComparison.OrdinalIgnoreCase)) continue;
                    string name = file.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? file.Substring(root.Length) : Path.GetFileName(file);
                    name = name.Replace('\\', '/');
                    if (!added.Add(name)) continue;
                    var level = AlreadyCompressedExtensions.Contains(Path.GetExtension(file)) ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
                    var entry = archive.CreateEntry(name, level);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using (var input = File.OpenRead(file))
                    using (var output = entry.Open())
                        input.CopyTo(output);
                }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
            return path;
        }

        // Creates a self-contained diagnostics zip (environment, sanitized settings, recent queue results, and export logs)
        // for one-click bug reporting without exposing CAD geometry.
        internal static string WriteDiagnosticsZip(string zipPath, ExportSettings settings, string solidWorksRevision, string activePreset, string appDataDir = null)
        {
            string dataDir = String.IsNullOrEmpty(appDataDir) ? AppDataFolder() : appDataDir;
            string dir = Path.GetDirectoryName(zipPath);
            if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temporary = zipPath + ".partial";
            if (File.Exists(temporary)) File.Delete(temporary);
            var clean = (settings ?? ExportSettings.Defaults()).Clean();
            var recentJobs = new List<object>();
            string doneDir = Path.Combine(dataDir, "queue", "done");
            if (Directory.Exists(doneDir))
            {
                var serializer = Serializer();
                foreach (var file in Directory.GetFiles(doneDir, "*.json")
                    .Where(f => !f.EndsWith(".job.json", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                    .Take(10))
                {
                    try
                    {
                        var parsed = serializer.DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
                        if (parsed == null) continue;
                        parsed.Remove("Answer");
                        recentJobs.Add(parsed);
                    }
                    catch (Exception) { }
                }
            }
            var info = new Dictionary<string, object> {
                { "generatedUtc", DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) },
                { "exportVersion", Version },
                { "solidWorksRevision", solidWorksRevision ?? "" },
                { "osVersion", System.Environment.OSVersion.VersionString },
                { "clrVersion", System.Environment.Version.ToString() },
                { "is64BitProcess", System.Environment.Is64BitProcess },
                { "activePreset", activePreset ?? "" },
                { "settings", clean },
                { "recentJobs", recentJobs }
            };

            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var infoEntry = archive.CreateEntry("diagnostics.json", CompressionLevel.Fastest);
                using (var writer = new StreamWriter(infoEntry.Open(), new UTF8Encoding(false)))
                    writer.Write(Serializer().Serialize(info));
                if (Directory.Exists(dataDir))
                {
                    foreach (var logFile in Directory.GetFiles(dataDir, "export*.log")
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(20))
                    {
                        try
                        {
                            var entry = archive.CreateEntry("logs/" + Path.GetFileName(logFile), CompressionLevel.Fastest);
                            entry.LastWriteTime = File.GetLastWriteTime(logFile);
                            using (var input = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            using (var output = entry.Open())
                                input.CopyTo(output);
                        }
                        catch (Exception) { }
                    }
                }
            }
            if (File.Exists(zipPath)) File.Delete(zipPath);
            File.Move(temporary, zipPath);
            return zipPath;
        }

        private object SaveDiagnosticsBundle(Session current, ExportSettings settings)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            using (var dialog = new System.Windows.Forms.SaveFileDialog {
                Filter = "Diagnostics archive (*.zip)|*.zip", DefaultExt = "zip", AddExtension = true,
                OverwritePrompt = true, FileName = "rray-export-diagnostics-" + stamp + ".zip"
            })
            {
                if (ShowOwned(dialog, current) != System.Windows.Forms.DialogResult.OK)
                    return new { type = "done", message = "Diagnostics export canceled." };
                string swRev = "";
                try { swRev = app == null ? "" : app.RevisionNumber() ?? ""; } catch (Exception) { }
                ExportLog.FlushAndClose();
                WriteDiagnosticsZip(dialog.FileName, settings, swRev, PresetStore.Active());
                return new { type = "done", message = "Saved diagnostics to " + dialog.FileName + "." };
            }
        }
    }
}
