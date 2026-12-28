using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RRay.Export
{
    // Batch export: the window runs it one document at a time (scan, export with the Settings defaults, next). The
    // add-in lists the parts and assemblies in a folder, opens one that isn't open, and closes it again after.
    public sealed partial class AddIn
    {
        private const int BatchFolderLimit = 2000;

        // The parts and assemblies in a folder (and its subfolders when asked), sorted by path. Temporary files that
        // SolidWorks leaves (~$Name.SLDPRT) are left out.
        internal static List<string> ModelFiles(string folder, bool subfolders, out bool truncated)
        {
            truncated = false;
            var files = new List<string>();
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return files;
            var pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                try
                {
                    foreach (var file in Directory.GetFiles(current))
                    {
                        string extension = Path.GetExtension(file).ToLowerInvariant();
                        if ((extension == ".sldprt" || extension == ".sldasm") && !Path.GetFileName(file).StartsWith("~$", StringComparison.Ordinal))
                            files.Add(file);
                    }
                    if (subfolders)
                        foreach (var child in Directory.GetDirectories(current).OrderByDescending(name => name, StringComparer.OrdinalIgnoreCase))
                            pending.Push(child);
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
                if (files.Count > BatchFolderLimit) { truncated = true; break; }
            }
            return files.OrderBy(file => file, StringComparer.CurrentCultureIgnoreCase).Take(BatchFolderLimit).ToList();
        }

        private object ListFolder(string folder, bool subfolders)
        {
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder)) throw new InvalidOperationException("The folder " + folder + " doesn't exist.");
            bool truncated;
            var files = ModelFiles(folder, subfolders, out truncated);
            return new {
                type = "files", folder, truncated,
                files = files.Select(file => new {
                    path = file, title = Path.GetFileName(file),
                    kind = Path.GetExtension(file).Equals(".sldasm", StringComparison.OrdinalIgnoreCase) ? "assembly" : "part"
                }).ToList()
            };
        }

        // Opens a part or assembly from a file for a batch (in a window, silently), unless it's already open, and
        // scans it. Documents opened here are remembered, so CloseBatchFile closes only those.
        private object OpenBatchFile(Session current, string path, ExportSettings settings)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) throw new InvalidOperationException(path + " is no longer there.");
            bool assembly = Path.GetExtension(path).Equals(".sldasm", StringComparison.OrdinalIgnoreCase);
            var model = app.GetOpenDocumentByName(path) as IModelDoc2;
            if (model == null || !model.Visible)
            {
                int errors = 0, warnings = 0;
                var opened = app.OpenDoc6(path, assembly ? (int)swDocumentTypes_e.swDocASSEMBLY : (int)swDocumentTypes_e.swDocPART,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errors, ref warnings) as IModelDoc2;
                if (opened == null) throw new InvalidOperationException("SolidWorks couldn't open " + Path.GetFileName(path) + " (error " + errors + ").");
                if (model == null || !ReferenceEquals(model, opened)) current.BatchOpened.Add(DocumentKey(opened));
                else if (!model.Visible) current.BatchOpened.Add(DocumentKey(opened));
                model = opened;
            }
            return Scan(current, model, settings);
        }

        private object CloseBatchFile(Session current, string key)
        {
            if (String.IsNullOrEmpty(key) || !current.BatchOpened.Remove(key)) return new { type = "done", message = "" };
            var model = FindDocument(key);
            if (model != null)
            {
                if (ReferenceEquals(model, current.Document))
                {
                    RestoreLightweight(current);
                    current.Document = null;
                    current.Rows.Clear();
                    current.Drawings.Clear();
                }
                try { app.CloseDoc(model.GetTitle()); } catch (Exception) { }
            }
            return new { type = "done", message = "" };
        }
    }
}
