using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace RRay.Export
{
    // The drawings of the scanned models, found next to them, and exporting them.
    public sealed partial class AddIn
    {
        // A drawing of one or more scanned models.
        private sealed class DrawingRow
        {
            public string Key = "";
            public string Path = "";
            public string Title = "";
            public string Name = "";
            // The keys of the scanned rows it shows, the first one being the row it's listed under.
            public List<string> Models = new List<string>();
            // Set when the drawing couldn't be checked (it's listed because it has the model's name).
            public string Problem = "";
        }

        // SolidWorks doesn't record which drawings show a model, so they're looked for beside it: the drawing with
        // the model's name (SolidWorks' own naming), and, when asked, any other drawing in the same folder. A drawing
        // counts when SolidWorks says it references the model's file (or, if it can't say, when the names match).
        private List<DrawingRow> FindDrawings(List<Row> rows, bool otherNames)
        {
            var found = new Dictionary<string, DrawingRow>(StringComparer.OrdinalIgnoreCase);
            var references = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var folders = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            Func<string, List<string>> referencesOf = drawing => {
                List<string> list;
                if (!references.TryGetValue(drawing, out list)) references[drawing] = list = DrawingReferences(drawing);
                return list;
            };
            Action<string, Row, string> add = (drawing, row, problem) => {
                DrawingRow entry;
                if (!found.TryGetValue(drawing, out entry))
                {
                    entry = new DrawingRow { Key = drawing.ToLowerInvariant() + "|drawing", Path = drawing, Title = Path.GetFileName(drawing),
                        Name = Path.GetFileNameWithoutExtension(drawing) };
                    found[drawing] = entry;
                }
                if (!entry.Models.Contains(row.Key)) entry.Models.Add(row.Key);
                if (problem != null) entry.Problem = problem;
            };
            // Each file once, in its first configuration listed: a drawing shows the file, not one configuration.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (row.Virtual || String.IsNullOrEmpty(row.Path) || !File.Exists(row.Path) || !seen.Add(row.Path)) continue;
                string folder = Path.GetDirectoryName(row.Path);
                string named = Path.Combine(folder, Path.GetFileNameWithoutExtension(row.Path) + ".SLDDRW");
                if (File.Exists(named))
                {
                    var list = referencesOf(named);
                    if (list.Count == 0)
                        add(Path.GetFullPath(named), row, "SolidWorks couldn't say which model this drawing shows; it's listed because it has " +
                            Path.GetFileName(row.Path) + "'s name. Check it before exporting.");
                    else if (list.Any(reference => Shows(reference, row.Path, named))) add(Path.GetFullPath(named), row, null);
                }
                if (!otherNames) continue;
                string[] drawings;
                if (!folders.TryGetValue(folder, out drawings))
                {
                    try
                    {
                        drawings = Directory.GetFiles(folder, "*.slddrw").Where(file => !Path.GetFileName(file).StartsWith("~$", StringComparison.Ordinal))
                            .Take(500).ToArray();
                    }
                    catch (Exception) { drawings = new string[0]; }
                    folders[folder] = drawings;
                }
                foreach (var drawing in drawings)
                    if (referencesOf(drawing).Any(reference => Shows(reference, row.Path, drawing))) add(Path.GetFullPath(drawing), row, null);
            }
            // In the order of the rows they're listed under, then by name.
            var order = rows.Select((row, index) => new { row.Key, index }).GroupBy(entry => entry.Key).ToDictionary(group => group.Key, group => group.First().index);
            return found.Values.OrderBy(drawing => order[drawing.Models[0]]).ThenBy(drawing => drawing.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // Whether a drawing that references `reference` shows the model at `model`, the way SolidWorks would resolve it:
        // the same file; or a file of the same name when the model sits in the drawing's own folder (SolidWorks looks
        // there before the path the drawing recorded, so a copied project folder's drawing shows the copied part) or
        // the recorded path no longer exists. A same-named file in some other folder is a different model.
        internal static bool Shows(string reference, string model, string drawing)
        {
            try
            {
                string referenceFull = Path.GetFullPath(reference), modelFull = Path.GetFullPath(model);
                if (String.Equals(referenceFull, modelFull, StringComparison.OrdinalIgnoreCase)) return true;
                if (!String.Equals(Path.GetFileName(referenceFull), Path.GetFileName(modelFull), StringComparison.OrdinalIgnoreCase)) return false;
                bool besideDrawing = String.Equals(Path.GetDirectoryName(modelFull), Path.GetDirectoryName(Path.GetFullPath(drawing)),
                    StringComparison.OrdinalIgnoreCase);
                return besideDrawing || !File.Exists(referenceFull);
            }
            catch (Exception) { return false; }
        }

        // The files a drawing references, read from the file without opening it (pairs of name and path).
        private List<string> DrawingReferences(string drawing)
        {
            var list = new List<string>();
            try
            {
                var raw = app.GetDocumentDependencies2(drawing, false, true, false) as Array;
                if (raw == null) return list;
                for (int i = 1; i < raw.Length; i += 2)
                {
                    var value = raw.GetValue(i) as string;
                    if (!String.IsNullOrEmpty(value)) list.Add(value);
                }
            }
            catch (Exception) { }
            return list;
        }

        // The formats a drawing can be saved in. PDF has every sheet; DXF and DWG follow SolidWorks' own option for
        // drawings with several sheets (Tools > Options > Export).
        private static readonly FormatInfo[] DrawingFormats = {
            new FormatInfo("pdf", "PDF", ".pdf", ".pdf", "PDF"),
            new FormatInfo("dxf", "DXF", ".dxf", ".dxf", "Drawing DXF"),
            new FormatInfo("dwg", "DWG", ".dwg", ".dwg", "Drawing DWG"),
            new FormatInfo("edrw", "eDrawings", ".edrw", ".edrw", "eDrawings")
        };

        // A drawing made ready to save: open (in its own window) and active. Release closes it again if it was opened here.
        private Prepared PrepareDrawing(Session current, DrawingRow drawing)
        {
            if (!File.Exists(drawing.Path)) throw new InvalidOperationException(drawing.Title + " is no longer there. Click Refresh.");
            var model = app.GetOpenDocumentByName(drawing.Path) as IModelDoc2;
            var prepared = new Prepared { Model = model, WasVisible = model != null && model.Visible, Configuration = null };
            if (model == null || !model.Visible)
            {
                int errors = 0, warnings = 0;
                model = app.OpenDoc6(drawing.Path, (int)swDocumentTypes_e.swDocDRAWING,
                    (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly), "", ref errors, ref warnings) as IModelDoc2;
                if (model == null) throw new InvalidOperationException("SolidWorks couldn't open " + drawing.Title + " (error " + errors + ").");
                prepared.Model = model;
                prepared.Opened = true;
                // In the background, a drawing of the assembly being exported stays open (see Prepared.KeepOpen).
                if (current.StopIfDocumentCloses && current.Document != null)
                {
                    string main = Path.GetFileName(SafePath(current.Document) ?? "");
                    prepared.KeepOpen = main.Length > 0 && DrawingReferences(drawing.Path).Any(reference =>
                        String.Equals(Path.GetFileName(reference), main, StringComparison.OrdinalIgnoreCase));
                }
            }
            int activation = 0;
            app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation);
            try
            {
                var view = model.ActiveView as IModelView;
                if (view != null)
                {
                    prepared.ActiveView = view;
                    prepared.HadGraphicsUpdate = view.EnableGraphicsUpdate;
                    if (prepared.HadGraphicsUpdate) view.EnableGraphicsUpdate = false;
                }
            }
            catch (COMException) { }
            return prepared;
        }

        // Saves a drawing: PDF with every sheet, anything else by its extension.
        private void WriteDrawing(IModelDoc2 drawing, string file)
        {
            if (!file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) { WriteModel(drawing, file); return; }
            var data = app.GetExportFileData((int)swExportDataFileType_e.swExportPdfData) as IExportPdfData;
            if (data != null) data.SetSheets((int)swExportDataSheetsToExport_e.swExportData_ExportAllSheets, null);
            int errors = 0, warnings = 0;
            bool ok = drawing.Extension.SaveAs(file, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), data, ref errors, ref warnings);
            if (!ok || errors != 0 || !File.Exists(file))
                throw new InvalidOperationException("SolidWorks couldn't save " + Path.GetFileName(file) + SaveError(errors) + ".");
        }
    }
}
