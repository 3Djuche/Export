using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

using SolidWorks.Interop.sldworks;

namespace RRay.Export
{
    // Skip unchanged: what each exported file was made from, so an export can leave a file that would come out the
    // same. After a file is written, its stamp is kept in %LOCALAPPDATA%\RRay\Export\exported.json, by file: the saved
    // date and size of each file it came from (a part's files: the part; an assembly's own files: the assembly and
    // every file in it; a drawing: the drawing and its models), and the settings that change what's in a file. With
    // Skip unchanged on, a file that's still there with the same stamp isn't written again, and a row whose files are
    // all unchanged isn't opened at all.
    public sealed partial class AddIn
    {
        private const int RecordPruneAbove = 5000;

        private static string RecordFile() { return Path.Combine(AppDataFolder(), "exported.json"); }

        // The stamps by file (lower case), as read at the start of an export; what this export wrote is added to the
        // file at the end, over whatever another export wrote meanwhile.
        private sealed class ExportRecord
        {
            private readonly Dictionary<string, string> stamps;
            private readonly Dictionary<string, string> written = new Dictionary<string, string>();

            private ExportRecord(Dictionary<string, string> stamps) { this.stamps = stamps; }

            public static ExportRecord Load()
            {
                try
                {
                    if (File.Exists(RecordFile()))
                        return new ExportRecord(Read(File.ReadAllText(RecordFile())));
                }
                catch (Exception error) { ExportLog.Note("The export record couldn't be read: " + error.Message); }
                return new ExportRecord(new Dictionary<string, string>());
            }

            private static Dictionary<string, string> Read(string json)
            {
                var read = String.IsNullOrWhiteSpace(json) ? null : Serializer().Deserialize<Dictionary<string, string>>(json);
                return read == null ? new Dictionary<string, string>() : new Dictionary<string, string>(read, StringComparer.OrdinalIgnoreCase);
            }

            public string Get(string file)
            {
                string stamp;
                return stamps.TryGetValue(file.ToLowerInvariant(), out stamp) ? stamp : null;
            }

            public void Set(string file, string stamp)
            {
                stamps[file.ToLowerInvariant()] = stamp;
                written[file.ToLowerInvariant()] = stamp;
            }

            public void Save()
            {
                if (written.Count == 0) return;
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        Directory.CreateDirectory(AppDataFolder());
                        using (var stream = new FileStream(RecordFile(), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                        {
                            string text;
                            using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, true)) text = reader.ReadToEnd();
                            var merged = Read(text);
                            foreach (var pair in written) merged[pair.Key] = pair.Value;
                            // Files that are gone are let go once the record grows large.
                            if (merged.Count > RecordPruneAbove)
                                foreach (var gone in merged.Keys.Where(file => !File.Exists(file)).ToList()) merged.Remove(gone);
                            var bytes = new UTF8Encoding(false).GetBytes(Serializer().Serialize(merged));
                            stream.SetLength(0);
                            stream.Write(bytes, 0, bytes.Length);
                        }
                        written.Clear();
                        return;
                    }
                    catch (IOException) { Thread.Sleep(200); }
                    catch (Exception error) { ExportLog.Note("The export record couldn't be saved: " + error.Message); return; }
                }
                ExportLog.Note("The export record was in use, so this export's files weren't recorded.");
            }
        }

        // The settings that change what's inside a file (the others change only names, folders or the window, and a
        // new name is a new file), with the build quantity, which the combined files' labels count in.
        internal static string ContentSettings(ExportSettings settings, int build)
        {
            var content = new SortedDictionary<string, object>(StringComparer.Ordinal) {
                { "StepAP", settings.FastStep ? 203 : settings.StepAP }, { "FastStep", settings.FastStep },
                { "DxfVersion", settings.DxfVersion }, { "FlatOptions", settings.FlatOptions },
                { "BendStyling", settings.BendStyling }, { "BendLayer", settings.BendLayer }, { "BendColor", settings.BendColor },
                { "BendLinetype", settings.BendLinetype }, { "BendLineweight", settings.BendLineweight },
                { "BendNotes", settings.BendNotes }, { "BendNoteHeight", settings.BendNoteHeight }, { "BendNoteFormat", settings.BendNoteFormat },
                { "BendSplitDirection", settings.BendSplitDirection }, { "BendDownLayer", settings.BendDownLayer },
                { "BendDownColor", settings.BendDownColor }, { "BendDownLinetype", settings.BendDownLinetype },
                { "LabelCombined", settings.LabelCombined }, { "PlateFlats", settings.PlateFlats },
                { "PdfWatermark", settings.PdfWatermark },
                { "PdfWatermarkText", settings.PdfWatermark ? (settings.PdfWatermarkText ?? "") : "" },
                { "PdfWatermarkDate", settings.PdfWatermark && (settings.PdfWatermarkText ?? "").IndexOf("{date}", StringComparison.OrdinalIgnoreCase) >= 0
                    ? DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "" },
                { "FormatOptions", settings.FormatOptions == null ? new SortedDictionary<string, int>()
                    : new SortedDictionary<string, int>(settings.FormatOptions, StringComparer.Ordinal) },
                { "Build", build }
            };
            return Serializer().Serialize(content);
        }

        // Each file's saved date and size, in a stable order; a missing file says so.
        internal static string FileStamps(IEnumerable<string> paths)
        {
            return FileStampsCached(paths, null);
        }

        internal static string FileStampsCached(IEnumerable<string> paths, Dictionary<string, string> cache)
        {
            var parts = new List<string>();
            var distinct = paths.Where(path => !String.IsNullOrEmpty(path)).GroupBy(path => path.ToLowerInvariant()).OrderBy(group => group.Key, StringComparer.Ordinal);
            foreach (var group in distinct)
            {
                string cached;
                if (cache != null && cache.TryGetValue(group.Key, out cached))
                {
                    parts.Add(cached);
                    continue;
                }
                var info = new FileInfo(group.FirstOrDefault(File.Exists) ?? group.First());
                string stamp = group.Key + "|" + (info.Exists ? info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" +
                    info.Length.ToString(CultureInfo.InvariantCulture) : "missing");
                if (cache != null) cache[group.Key] = stamp;
                parts.Add(stamp);
            }
            return String.Join("\n", parts);
        }

        // One file's stamp: what it's made from, the content settings, and which of the row's files it is.
        internal static string Stamp(string sources, string contentSettings, string kind, string format, string item,
            string configuration = "", int quantity = 0)
        {
            using (var sha = SHA1.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sources + "\n#" + contentSettings + "\n#" + kind + "|" + format + "|" +
                    (item ?? "") + "|" + (configuration ?? "") + "|" + quantity.ToString(CultureInfo.InvariantCulture)));
                return BitConverter.ToString(bytes).Replace("-", "");
            }
        }

        private List<string> CachedDrawingReferences(string path)
        {
            if (String.IsNullOrEmpty(path)) return new List<string>();
            List<string> cached;
            if (drawingReferencesCache.TryGetValue(path, out cached)) return cached;
            cached = DrawingReferences(path);
            drawingReferencesCache[path] = cached;
            return cached;
        }

        // The files a row's (or drawing's) files are made from.
        private List<string> SourceFiles(Session current, Row row, DrawingRow drawing)
        {
            string rowKey = drawing != null ? drawing.Key : (row == null ? null : row.Key);
            List<string> precomputed;
            if (current.DirectSources != null && !String.IsNullOrEmpty(rowKey) && current.DirectSources.TryGetValue(rowKey, out precomputed))
                return precomputed;
            string document = SafePath(current.Document);
            Func<List<string>> everything = () => current.Rows.Values.Where(other => !other.Virtual).Select(other => other.Path)
                .Concat(new[] { document })
                .Concat(String.IsNullOrEmpty(document) ? (IEnumerable<string>)new string[0] : CachedDrawingReferences(document)).ToList();
            if (drawing != null)
            {
                var models = drawing.Models.Select(key => { Row model; return current.Rows.TryGetValue(key, out model) ? model : null; })
                    .Where(model => model != null).ToList();
                // A drawing of an assembly (or of a model it can't tell) depends on all of it.
                if (models.Count == 0 || models.Any(model => model.Kind == "assembly")) return everything().Concat(new[] { drawing.Path }).ToList();
                return models.Select(model => model.Virtual ? document : model.Path).Concat(new[] { drawing.Path }).ToList();
            }
            if (row.Kind == "assembly") return everything();
            if (row.Virtual) return new List<string> { document };
            return new[] { row.Path }.Concat(CachedDrawingReferences(row.Path)).ToList();
        }

        // Whether the row's model (or, for an assembly, the scanned document) has changes not yet saved: in the user's
        // own SolidWorks those are what's exported, so the saved dates don't tell. (The background SolidWorks exports
        // saved files; changes the scan made itself, bringing cut lists up to date, don't count.)
        private static bool UnsavedChanges(Session current, Row row, DrawingRow drawing)
        {
            if (current.StopIfDocumentCloses) return false;
            Func<IModelDoc2, bool> dirty = model => {
                try { return model != null && model.GetSaveFlag() && !CutListsBuilt.Contains(model.GetTitle()); }
                catch (Exception) { return false; }
            };
            if (drawing == null && row.Kind != "assembly") return dirty(row.Model);
            return dirty(current.Document) || current.Rows.Values.Any(other => dirty(other.Model));
        }
    }
}
