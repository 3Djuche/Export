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
    }
}
