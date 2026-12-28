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
    // Exporting: each row's files in turn, opening and closing what it needs, and the summary of what came of it.
    public sealed partial class AddIn
    {
        private sealed class FormatInfo
        {
            public string Key, Name, PartExtension, AssemblyExtension, Folder;
            public FormatInfo(string key, string name, string part, string assembly, string folder)
            {
                Key = key; Name = name; PartExtension = part; AssemblyExtension = assembly; Folder = folder;
            }
        }

        // SolidWorks picks the format from the file extension. Options not set here (STL resolution, IGES surfaces,
        // Parasolid version and so on) come from SolidWorks' own Tools > Options > Export settings.
        private static readonly FormatInfo[] Formats = {
            new FormatInfo("step", "STEP", ".step", ".step", "STEP"),
            new FormatInfo("iges", "IGES", ".igs", ".igs", "IGES"),
            new FormatInfo("x_t", "Parasolid (x_t)", ".x_t", ".x_t", "Parasolid"),
            new FormatInfo("x_b", "Parasolid binary (x_b)", ".x_b", ".x_b", "Parasolid"),
            new FormatInfo("sat", "ACIS (sat)", ".sat", ".sat", "ACIS"),
            new FormatInfo("stl", "STL", ".stl", ".stl", "STL"),
            new FormatInfo("3mf", "3MF", ".3mf", ".3mf", "3MF"),
            new FormatInfo("amf", "AMF", ".amf", ".amf", "AMF"),
            new FormatInfo("wrl", "VRML", ".wrl", ".wrl", "VRML"),
            new FormatInfo("3dxml", "3D XML", ".3dxml", ".3dxml", "3D XML"),
            new FormatInfo("edrawings", "eDrawings", ".eprt", ".easm", "eDrawings"),
            new FormatInfo("3dpdf", "3D PDF", ".pdf", ".pdf", "3D PDF"),
            new FormatInfo("view_dxf", "DXF (2D views)", ".dxf", ".dxf", "2D DXF"),
            new FormatInfo("view_dwg", "DWG (2D views)", ".dwg", ".dwg", "2D DWG")
        };

        // The DXF/DWG versions SolidWorks writes (swDxfFormat_e values), for its swDxfVersion setting.
        private static readonly KeyValuePair<string, string>[] DxfVersions = {
            new KeyValuePair<string, string>("R12", "R12"),
            new KeyValuePair<string, string>("R13", "R13"),
            new KeyValuePair<string, string>("R14", "R14"),
            new KeyValuePair<string, string>("R2000", "R2000-2002"),
            new KeyValuePair<string, string>("R2004", "R2004-2006"),
            new KeyValuePair<string, string>("R2007", "R2007-2009"),
            new KeyValuePair<string, string>("R2010", "R2010-2012"),
            new KeyValuePair<string, string>("R2013", "R2013-2017"),
            new KeyValuePair<string, string>("R2018", "R2018 and later")
        };

        private static int DxfVersionValue(string key)
        {
            int index = Array.FindIndex(DxfVersions, version => version.Key == key);
            return index < 0 ? 3 : index;
        }

        // Flat-pattern contents for ExportToDWG2 (its SheetMetalOptions bitmask). Geometry is always included.
        internal const int FlatGeometry = 1, FlatHiddenEdges = 2, FlatBendLines = 4, FlatSketches = 8,
            FlatCoplanarFaces = 16, FlatLibraryFeatures = 32, FlatFormingTools = 64;
        private const int FlatOptionMask = 127;
        // ExportToDWG2's action for exporting a sheet-metal flat pattern (swExportToDWG_e.swExportToDWG_ExportSheetMetal).
        private const int ExportSheetMetal = 1;

        // A model made ready to export: open in a window, active, and in the row's configuration. Release puts back
        // what Prepare changed.
        private sealed class Prepared
        {
            public IModelDoc2 Model;
            public bool WasVisible;
            // Opened in a window of its own here, so Release closes that window again.
            public bool Opened;
            // Exported directly from an assembly-loaded IModelDoc2 without opening an MDI graphics window.
            public bool InPlace;
            public string Configuration;
            // A drawing of the background export's own assembly: closing it would close the assembly too (it's open
            // without a window), so it's left open until the export ends.
            public bool KeepOpen;
            // UI state suppressed during non-flat export and restored in Release.
            public IModelView ActiveView;
            public bool HadGraphicsUpdate;
        }

        // True when a row's outputs require unsuppressing a sheet-metal flat pattern (excludes plate-only DXFs).
        private static bool RowNeedsSheetFlatten(Row row, IEnumerable<Output> outputs)
        {
            if (outputs == null) return false;
            foreach (var output in outputs)
            {
                if (output == null) continue;
                if (output.Kind == "flats" || output.Kind == "asmflats") return true;
                if (output.Kind != "flat") continue;
                if (row != null && row.Flats != null && !String.IsNullOrEmpty(output.Item) &&
                    row.Flats.Any(flat => String.Equals(flat.Item, output.Item, StringComparison.Ordinal) && flat.Plate))
                    continue;
                return true;
            }
            return false;
        }

        // True when all outputs for a file group are pure 3D model/body exports that can try in-place export without
        // opening an MDI window (falls back automatically via EnsureWindow if SolidWorks rejects an unactivated save).
        private static readonly HashSet<string> InPlaceFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "step", "x_t", "x_b", "iges", "stl", "3mf", "amf", "wrl", "eprt", "easm"
        };

        private static bool CanExportGroupInPlace(Row row, IEnumerable<Output> outputs)
        {
            if (row == null || row.Model == null || row.Virtual || outputs == null) return false;
            bool any = false;
            foreach (var output in outputs)
            {
                if (output == null) continue;
                any = true;
                if (output.Kind != "model" && output.Kind != "body") return false;
                if (output.Kind == "body" && !String.Equals(output.Format, "step", StringComparison.OrdinalIgnoreCase)) return false;
                if (!InPlaceFormats.Contains(output.Format ?? "")) return false;
            }
            return any;
        }

        // A part that isn't open in a window of its own is opened in one for flat-pattern exports. (Exporting a flat
        // pattern where the assembly has it loaded, without a window, failed and grew memory ~250 MB/part; with a window
        // of its own, memory stayed level.) Pure 3D STEP/body exports on already-loaded models whose configuration
        // already matches try in-place export first (skipping OpenDoc6, EditRebuild3 and CloseDoc) and fall back to
        // EnsureWindow automatically if SolidWorks refuses.
        private Prepared Prepare(Row row, bool needsFlat = true, bool canExportInPlace = false)
        {
            var model = row.Model;
            bool directOpen = false;
            if (model == null)
            {
                if (row.Virtual || String.IsNullOrEmpty(row.Path) || !File.Exists(row.Path))
                    throw new InvalidOperationException(row.Title + " is no longer available on disk.");
                int errors = 0, warnings = 0;
                int openOpts = (int)swOpenDocOptions_e.swOpenDocOptions_Silent;
                // Read-only avoids Google Drive ~$ lock files on non-flat documents (SetSuppression2 on sheet metal needs writable).
                if (!needsFlat) openOpts |= (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly;
                model = app.OpenDoc6(row.Path, row.Kind == "assembly" ? (int)swDocumentTypes_e.swDocASSEMBLY : (int)swDocumentTypes_e.swDocPART,
                    openOpts, row.Configuration ?? "", ref errors, ref warnings) as IModelDoc2;
                if (model == null)
                    throw new InvalidOperationException("SolidWorks couldn't open " + row.Title + " (error " + errors + ").");
                directOpen = true;
            }
            else
            {
                try { model.GetTitle(); }
                catch (Exception) { throw new InvalidOperationException(row.Title + " is no longer open. Click Refresh and try again."); }
            }
            var prepared = new Prepared { Model = model, WasVisible = !directOpen && model.Visible, Opened = directOpen };
            if (!directOpen && !prepared.WasVisible && !row.Virtual && canExportInPlace)
            {
                string loadedConfig = ActiveConfiguration(model);
                if (String.IsNullOrEmpty(row.Configuration) || String.Equals(loadedConfig, row.Configuration, StringComparison.Ordinal))
                {
                    prepared.Configuration = loadedConfig;
                    prepared.InPlace = true;
                    return prepared;
                }
            }
            if (!directOpen && !prepared.WasVisible && !row.Virtual && File.Exists(row.Path))
            {
                int errors = 0, warnings = 0;
                model = app.OpenDoc6(row.Path, row.Kind == "assembly" ? (int)swDocumentTypes_e.swDocASSEMBLY : (int)swDocumentTypes_e.swDocPART,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref errors, ref warnings) as IModelDoc2;
                if (model != null) { prepared.Model = model; prepared.Opened = true; }
                else model = prepared.Model;
            }
            // A virtual component can't be opened in a window of its own (it has no file), so it's exported where it's
            // loaded, in the assembly, without being activated. In hidden background SolidWorks, model.Visible can be
            // false even for a document just opened via OpenDoc6, so always activate when prepared.Opened is true.
            if (model.Visible || prepared.Opened)
            {
                int activation = 0;
                try { app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                catch (COMException) { }
            }
            // Suppress graphics updates only when not exporting flat patterns; keep EnableFeatureTree = true
            // because SolidWorks' ExportToDWG2 and flat-pattern unsuppression can crash when the feature tree is frozen.
            if (!needsFlat)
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
            prepared.Configuration = ActiveConfiguration(model);
            bool configChanged = !String.IsNullOrEmpty(row.Configuration) && !String.Equals(prepared.Configuration, row.Configuration, StringComparison.Ordinal);
            if (!Activate(model, row.Configuration))
                throw new InvalidOperationException("SolidWorks couldn't switch " + row.Title + " to configuration " + row.Configuration + ".");
            // A part opened here from an assembly, or switched to another configuration, isn't really rebuilt for flat-pattern
            // export; ForceRebuild3 fixes that on sheet-metal parts. Non-flat exports only rebuild if the configuration changed
            // (a resolved part already in its target configuration does not need EditRebuild3 just to write STEP).
            bool full = prepared.Opened || configChanged;
            if (needsFlat)
            {
                ExportLog.Note("  rebuilding " + row.Title + " [" + row.Configuration + "]" + (full ? " in full" : ""));
                if (full) LateCall(model, "ForceRebuild3", false); else LateCall(model, "EditRebuild3");
                // And drawn once, as a window SolidWorks has just opened hasn't been yet.
                if (prepared.Opened) LateCall(model, "GraphicsRedraw2");
                ExportLog.Note("  rebuilt");
            }
            else if (configChanged)
            {
                ExportLog.Note("  rebuilding " + row.Title + " [" + row.Configuration + "]");
                LateCall(model, "EditRebuild3");
                ExportLog.Note("  rebuilt");
            }
            return prepared;
        }

        // In the background SolidWorks, a call that failed inside SolidWorks (RPC_E_SERVERFAULT) or lost it
        // (disconnected, unavailable, call failed) leaves the part, or SolidWorks, unusable: true, and noted, when
        // `message` says so.
        // A message (an exception's) that says SolidWorks failed inside or lost its connection: server fault,
        // disconnected, server unavailable, call failed, or interface unknown.
        internal static bool SolidWorksGone(string message)
        {
            if (String.IsNullOrEmpty(message)) return false;
            var faults = new[] { "0x80010105", "0x80010108", "0x800706BA", "0x800706BE", "0x800706B5" };
            return faults.Any(code => message.IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool NoteFault(Session current, string message)
        {
            if (!current.StopIfDocumentCloses || current.SolidWorksFaulted || !SolidWorksGone(message)) return false;
            current.SolidWorksFaulted = true;
            ExportLog.Note("  SolidWorks failed inside (" + message + "); stopping here, so what's left is exported in a fresh SolidWorks.");
            return true;
        }

        private const int GcEveryRows = 12;
        private int rowsSinceGc;
        private readonly Dictionary<string, List<string>> drawingReferencesCache = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        private void Release(Session current, Prepared prepared, bool heavyRow = false)
        {
            if (prepared.ActiveView != null && prepared.HadGraphicsUpdate)
                try { prepared.ActiveView.EnableGraphicsUpdate = true; } catch (COMException) { }
            prepared.ActiveView = null;
            bool isMainDocument = current.Document != null && ReferenceEquals(prepared.Model, current.Document);
            if (!isMainDocument && current.Document != null)
            {
                try
                {
                    string mainPath = SafePath(current.Document), prepPath = SafePath(prepared.Model);
                    if (!String.IsNullOrEmpty(mainPath) && String.Equals(mainPath, prepPath, StringComparison.OrdinalIgnoreCase))
                        isMainDocument = true;
                }
                catch (Exception) { }
            }
            bool openedLater = false;
            try { openedLater = OpenedForExport.Remove(prepared.Model.GetTitle()); } catch (Exception) { }
            bool keepMainOpen = current.StopIfDocumentCloses && isMainDocument;
            bool closingInBackground = current.StopIfDocumentCloses && (prepared.Opened || openedLater) && !prepared.KeepOpen && !keepMainOpen;
            if (prepared.Configuration != null && !closingInBackground) SwitchBack(current, prepared.Model, prepared.Configuration);
            bool isDirectAssembly = current.DirectMode && prepared.Model is IAssemblyDoc;
            // Closing the window of a component's model leaves it loaded in the assembly, as it was before. A model that
            // wasn't opened here (a virtual component, exported where it's loaded) is left alone.
            if (prepared.KeepOpen) ExportLog.Note("  leaving the drawing open: closing it would close the assembly too");
            else if (keepMainOpen) ExportLog.Note("  leaving the main document open for the rest of the background export");
            else if (isDirectAssembly)
                try { app.CloseAllDocuments(true); } catch (Exception) { }
            else if (prepared.Opened || openedLater)
                try { app.CloseDoc(prepared.Model.GetTitle()); } catch (Exception) { }
            // Every face, body and feature read from the part holds SolidWorks' object alive until .NET lets go of it.
            // Release immediately after heavy rows (flats, bodies, assemblies) and periodically for simple single-STEP parts.
            prepared.Model = null;
            rowsSinceGc++;
            if (heavyRow || rowsSinceGc >= GcEveryRows)
            {
                rowsSinceGc = 0;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                ExportLog.Note("  SolidWorks is using " + (System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / (1024 * 1024)) +
                    " MB, " + OpenDocumentCount() + " documents open");
            }
        }

        // Titles of parts opened in a window of their own partway through their export (EnsureWindow), which Release
        // closes again.
        private static readonly HashSet<string> OpenedForExport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Opens a part that's being exported where the assembly has it loaded in a window of its own, activated and
        // rebuilt, as exports were before; true when it did (false when it already has one or can't have one).
        private static bool EnsureWindow(IModelDoc2 model, bool rebuild = true)
        {
            try { if (model.Visible || SolidWorksApp == null) return false; } catch (COMException) { return false; }
            string path = SafePath(model);
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            string configuration = ActiveConfiguration(model);
            ExportLog.Note("  opening " + Path.GetFileName(path) + " in a window of its own");
            int errors = 0, warnings = 0;
            int docType = model is IAssemblyDoc ? (int)swDocumentTypes_e.swDocASSEMBLY : (int)swDocumentTypes_e.swDocPART;
            var opened = SolidWorksApp.OpenDoc6(path, docType, (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "",
                ref errors, ref warnings) as IModelDoc2;
            if (opened == null) return false;
            OpenedForExport.Add(opened.GetTitle());
            int activation = 0;
            try { SolidWorksApp.ActivateDoc3(opened.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
            catch (COMException) { }
            Activate(opened, configuration);
            if (rebuild) LateCall(opened, "ForceRebuild3", false);
            return true;
        }

        private static int OpenDocumentCount()
        {
            try
            {
                var documents = SolidWorksApp == null ? null : SolidWorksApp.GetDocuments() as object[];
                return documents == null ? 0 : documents.Length;
            }
            catch (COMException) { return 0; }
        }

        private object Export(Session current, Output[] outputs, ExportSettings settings, int build, string[][] report)
        {
            outputs = outputs ?? new Output[0];
            if (outputs.Length == 0) throw new InvalidOperationException("Nothing to export. Check some rows and choose a format.");
            if (!current.DirectMode && (current.Document == null || !IsOpen(current.Document)))
                throw new InvalidOperationException("The scanned document is no longer open. Choose one and try again.");
            current.Cancel = false;
            Exporting = true;
            try { return ExportFiles(current, outputs, settings, build, report); }
            finally { Exporting = false; }
        }

        private object ExportFiles(Session current, Output[] outputs, ExportSettings settings, int build, string[][] report)
        {
            PartBendsCache.Clear();
            OpenedForExport.Clear();
            drawingReferencesCache.Clear();
            rowsSinceGc = 0;
            ExportLog.Start("Export of " + outputs.Length + " files from " + current.DocumentTitle + " (bend styling " + settings.BendStyling +
                ", bend notes " + settings.BendNotes + ", plates " + settings.PlateFlats + ", flat options " + settings.FlatOptions + ")");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var results = new Dictionary<string, object>[outputs.Length];
            current.LastResults = results;
            int done = 0, written = 0, skipped = 0, failed = 0;
            var folders = new List<string>();
            // What each file was made from (ExportRecord.cs): recorded for every file written, and with Skip unchanged
            // on, a file made from the same is left as it is.
            bool ownsRecord = current.SharedRecord == null;
            var record = current.SharedRecord ?? ExportRecord.Load();
            string contentSettings = ContentSettings(settings, build);

            var active = app.ActiveDoc as IModelDoc2;
            int stepAP = settings.FastStep ? 203 : settings.StepAP, dxfVersion = DxfVersionValue(settings.DxfVersion);
            int oldStep = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP);
            int oldDxf = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfVersion);
            bool anyStep = outputs.Any(output => (output.Kind == "model" || output.Kind == "body") && output.Format == "step");
            var asyncChecks = new List<System.Threading.Tasks.Task>();
            current.LastRowsProcessed = 0;
            Action restoreOptions = null;
            // An assembly saved as STL or VRML is one file only with SolidWorks' "Save all components of an assembly in a
            // single file" on; otherwise it writes a file per component, under other names. It's turned on for the export.
            var singleFile = new List<KeyValuePair<int, bool>>();
            var toggles = new List<KeyValuePair<string, int>> {
                new KeyValuePair<string, int>("stl", (int)swUserPreferenceToggle_e.swSTLComponentsIntoOneFile),
                new KeyValuePair<string, int>("wrl", (int)swUserPreferenceToggle_e.swExportVrmlAllComponentsInSingleFile) };
            // IGES has the same setting; it's looked up by name, as not every SolidWorks has it.
            int? igesOneFile = IgesOneFileSetting();
            if (igesOneFile != null) toggles.Add(new KeyValuePair<string, int>("iges", igesOneFile.Value));
            foreach (var pair in toggles)
            {
                var toggle = new { Format = pair.Key, Setting = pair.Value };
                string format = toggle.Format;
                bool wanted = outputs.Any(output => output.Kind == "model" && output.Format == format && IsAssemblyRow(current, output.Row));
                if (wanted) singleFile.Add(new KeyValuePair<int, bool>(toggle.Setting, app.GetUserPreferenceToggle(toggle.Setting)));
            }
            // Flat patterns (one per file or all in one) and drawings saved as DXF or DWG use the chosen DXF/DWG version.
            bool anyFlat = outputs.Any(output => output.Kind == "flat" || output.Kind == "flats" || output.Kind == "asmflats" ||
                output.Format == "view_dxf" || output.Format == "view_dwg" ||
                (output.Kind == "drawing" && (output.Format == "dxf" || output.Format == "dwg")));
            bool anyDrawingInJob = outputs.Any(output => output.Kind == "drawing");
            bool oldCommandInProgress = false;
            try { oldCommandInProgress = app.CommandInProgress; } catch (Exception) { }
            try
            {
                // CommandInProgress = true eliminates 20x-100x out-of-process COM latency on feature/body/bend queries.
                try { app.CommandInProgress = true; } catch (Exception) { }
                if (anyStep && oldStep != stepAP &&
                    !app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP, stepAP))
                    current.Warnings.Add("SolidWorks wouldn't use STEP AP" + stepAP + ", so the STEP files use AP" + oldStep + ".");
                if (anyFlat && oldDxf != dxfVersion &&
                    !app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfVersion, dxfVersion))
                    current.Warnings.Add("SolidWorks wouldn't use DXF/DWG version " + settings.DxfVersion + ", so the flat patterns use its own setting.");
                restoreOptions = ApplyFormatOptions(current, outputs, settings);
                foreach (var toggle in singleFile)
                {
                    if (toggle.Value) continue;
                    // SetUserPreferenceToggle returns nothing, so the setting is read back to see that it took.
                    app.SetUserPreferenceToggle(toggle.Key, true);
                    if (!app.GetUserPreferenceToggle(toggle.Key))
                        current.Warnings.Add("SolidWorks wouldn't save assemblies as a single STL, VRML or IGES file, so those may be split into a file per component.");
                }

                // Group by underlying document file first so multiple configurations of the same part/assembly share
                // one open/close cycle, then one row (configuration) at a time inside each file.
                var rowGroups = outputs.Select((output, index) => new { output, index })
                    .GroupBy(entry => entry.output.Row ?? "")
                    .ToList();
                var fileGroups = rowGroups.GroupBy(group => {
                    Row candidate;
                    if (current.Rows.TryGetValue(group.Key, out candidate) && !candidate.Virtual && !String.IsNullOrEmpty(candidate.Path))
                        return "path:" + candidate.Path.ToLowerInvariant();
                    return "row:" + group.Key;
                });
                foreach (var fileGroup in fileGroups)
                {
                    if (current.SolidWorksFaulted) break;
                    if (current.StopIfDocumentCloses && !current.DirectMode && !IsOpen(current.Document))
                    {
                        ExportLog.Note("The assembly is no longer open in this SolidWorks; stopping here, so the rest are exported in a fresh one.");
                        break;
                    }
                    if (current.LastRowsProcessed > 0 && current.ShouldStopAfterParts != null && current.ShouldStopAfterParts(current.LastRowsProcessed))
                        break;
                    Prepared prepared = null;
                    bool fileGroupInPlaceOk = CanExportGroupInPlace(
                        current.Rows.ContainsKey(fileGroup.First().Key) ? current.Rows[fileGroup.First().Key] : null,
                        fileGroup.SelectMany(g => g).Select(e => e.output));
                    try
                    {
                        foreach (var group in fileGroup)
                        {
                            if (current.SolidWorksFaulted) break;
                            if (current.StopIfDocumentCloses && !current.DirectMode && !IsOpen(current.Document))
                            {
                                ExportLog.Note("The assembly is no longer open in this SolidWorks; stopping here, so the rest are exported in a fresh one.");
                                break;
                            }
                            Row row;
                            DrawingRow drawing = null;
                            if (!current.Rows.TryGetValue(group.Key, out row)) current.Drawings.TryGetValue(group.Key, out drawing);
                            string problem = row == null && drawing == null ? "This row is no longer in the scan. Click Refresh and try again." : null;
                            // The row's files' stamps, and which of them are unchanged or already in the cross-folder cache.
                            string sources = null;
                            bool canReuse = false;
                            var unchanged = new Dictionary<int, string>();
                            var stampByIndex = new Dictionary<int, string>();
                            var cachedTargetByIndex = new Dictionary<int, string>();
                            if (problem == null)
                            {
                                try { sources = FileStampsCached(SourceFiles(current, row, drawing), current.FileStampCache); }
                                catch (Exception error) { ExportLog.Note("  couldn't read what " + group.Key + " is made from: " + error.Message); }
                                canReuse = sources != null && !UnsavedChanges(current, row, drawing);
                                if (canReuse)
                                    foreach (var entry in group)
                                        try
                                        {
                                            string target = drawing != null ? ValidateDrawingOutput(entry.output) : ValidateOutput(entry.output, row);
                                            string config = row != null ? row.Configuration : "";
                                            int qty = entry.output.Kind == "flats" && row != null ? row.Quantity : 0;
                                            string stamp = Stamp(sources, contentSettings, entry.output.Kind, entry.output.Format, entry.output.Item, config, qty);
                                            stampByIndex[entry.index] = stamp;
                                            if (settings.SkipUnchanged && File.Exists(target) && record.Get(target) == stamp)
                                                unchanged[entry.index] = target;
                                            else if (settings.UseExportCache && entry.output.Kind != "asmflats")
                                            {
                                                bool skipConflict;
                                                string resolved = ResolveConflict(target, settings.Conflict, out skipConflict);
                                                if (!skipConflict && ExportCache.TryCopy(ExportCache.Key(group.Key, stamp), resolved))
                                                    cachedTargetByIndex[entry.index] = resolved;
                                            }
                                        }
                                        catch (Exception) { }
                            }
                            bool allHandledWithoutOpen = unchanged.Count + cachedTargetByIndex.Count == group.Count();
                            try
                            {
                                if (allHandledWithoutOpen) ExportLog.Note(group.Key + ": every file unchanged or served from cache; not opened");
                                else ExportLog.Note("Opening " + group.Key);
                                if (problem == null && !current.Cancel && !allHandledWithoutOpen)
                                {
                                    bool needsFlat = drawing == null && RowNeedsSheetFlatten(row, group.Select(entry => entry.output));
                                    if (prepared == null)
                                        prepared = drawing != null ? PrepareDrawing(current, drawing) : Prepare(row, needsFlat, fileGroupInPlaceOk);
                                    else if (drawing == null)
                                    {
                                        // Reuse the already-open window for the next configuration of the same file.
                                        if (prepared.InPlace)
                                        {
                                            if (EnsureWindow(prepared.Model, false)) prepared.InPlace = false;
                                        }
                                        string prevConfig = ActiveConfiguration(prepared.Model);
                                        if (!Activate(prepared.Model, row.Configuration))
                                            throw new InvalidOperationException("SolidWorks couldn't switch " + row.Title + " to configuration " + row.Configuration + ".");
                                        if (needsFlat && !String.Equals(prevConfig, row.Configuration, StringComparison.Ordinal))
                                        {
                                            ExportLog.Note("  rebuilding " + row.Title + " [" + row.Configuration + "] in full");
                                            LateCall(prepared.Model, "ForceRebuild3", false);
                                            ExportLog.Note("  rebuilt");
                                        }
                                        else if (!String.Equals(prevConfig, row.Configuration, StringComparison.Ordinal))
                                        {
                                            ExportLog.Note("  rebuilding " + row.Title + " [" + row.Configuration + "]");
                                            LateCall(prepared.Model, "EditRebuild3");
                                            ExportLog.Note("  rebuilt");
                                        }
                                    }
                                }
                            }
                            catch (Exception error)
                            {
                                problem = error.Message;
                                NoteFault(current, error.Message);
                            }
                            // Export folded 3D outputs (model, body) before flat-pattern outputs (flat, flats) so we
                            // avoid unnecessary flat-pattern re-suppress rebuilds in background mode.
                            var groupEntries = group.OrderBy(entry => {
                                string k = entry.output.Kind;
                                return k == "model" ? 0 : k == "body" ? 1 : (k == "flat" || k == "flats" || k == "asmflats") ? 2 : 3;
                            }).ToList();
                            bool noMoreConfigs = fileGroup.Count() == 1;
                            // Per-configuration caches so multi-body parts don't re-walk the feature tree for every body/flat.
                            List<CutListItem> cachedCutList = null;
                            List<CutListItem> cachedSheetItems = null;
                            List<IFeature> cachedFlatPatterns = null;
                            object[] cachedSolidBodies = null;
                            bool hasCutListCache = false, hasSheetCache = false, hasFlatPatternCache = false, hasBodyCache = false;
                            for (int gIdx = 0; gIdx < groupEntries.Count; gIdx++)
                            {
                                var entry = groupEntries[gIdx];
                                if (current.SolidWorksFaulted) break;
                                var output = entry.output;
                                string file = output.File ?? "";
                                var fileClock = System.Diagnostics.Stopwatch.StartNew();
                                ExportLog.Note("File " + (done + 1) + " of " + outputs.Length + ": " + output.Kind + " " + output.Format +
                                    (String.IsNullOrEmpty(output.Item) ? "" : " [" + output.Item.Replace("\n", ", ") + "]") + " -> " + file);
                                if (current.Cancel)
                                    results[entry.index] = Result("canceled", file, "Stopped before this file.");
                                else if (unchanged.ContainsKey(entry.index))
                                {
                                    results[entry.index] = Result("skipped", unchanged[entry.index], "Unchanged since its last export.");
                                    results[entry.index]["unchanged"] = true;
                                }
                                else if (cachedTargetByIndex.ContainsKey(entry.index))
                                {
                                    string cachedTarget = cachedTargetByIndex[entry.index];
                                    results[entry.index] = Result("ok", cachedTarget, "");
                                    ExportLog.Note("  served from export cache");
                                    if (drawing == null && settings.CheckDxf)
                                    {
                                        var checkRes = results[entry.index];
                                        var checkOut = output;
                                        var checkPath = cachedTarget;
                                        asyncChecks.Add(System.Threading.Tasks.Task.Factory.StartNew(() => CheckForLaser(checkRes, checkOut, checkPath, settings)));
                                    }
                                    string cachedStamp;
                                    if (stampByIndex.TryGetValue(entry.index, out cachedStamp)) record.Set(cachedTarget, cachedStamp);
                                    string folder = Path.GetDirectoryName(cachedTarget);
                                    if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
                                }
                                else if (problem != null)
                                    results[entry.index] = Result("failed", file, problem);
                                else
                                {
                                    try
                                    {
                                        string target = drawing != null ? ValidateDrawingOutput(output) : ValidateOutput(output, row);
                                        bool skip;
                                        target = ResolveConflict(target, settings.Conflict, out skip);
                                        if (skip) results[entry.index] = Result("skipped", target, "Already exists.");
                                        else
                                        {
                                            Directory.CreateDirectory(Path.GetDirectoryName(target));
                                            var notes = new List<string>();
                                            bool noMoreNonFlat = !groupEntries.Skip(gIdx + 1).Any(next => next.output.Kind != "flat" && next.output.Kind != "flats");
                                            // Skip re-suppressing flat patterns when closing this part in background mode and no drawings
                                            // are in the batch (assemblies are exported first, so leaving a closed part flattened is safe).
                                            bool skipFlatRestore = !anyDrawingInJob && noMoreConfigs && noMoreNonFlat && current.StopIfDocumentCloses && prepared != null && prepared.Opened && !prepared.KeepOpen;
                                            if (drawing != null)
                                            {
                                                WriteDrawing(prepared.Model, target);
                                                if (settings.PdfWatermark && target.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                                                {
                                                    Row drawingModel = null;
                                                    if (drawing.Models != null && drawing.Models.Count > 0)
                                                        current.Rows.TryGetValue(drawing.Models[0], out drawingModel);
                                                    string wmText = RenderWatermarkText(settings.PdfWatermarkText, drawingModel, drawing, build,
                                                        DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), current.ExternalMetadata);
                                                    if (!String.IsNullOrWhiteSpace(wmText))
                                                    {
                                                        try { PdfCombine.Watermark(target, wmText); }
                                                        catch (Exception wmError) { notes.Add("PDF watermark couldn't be applied: " + wmError.Message); }
                                                    }
                                                }
                                            }
                                            else if (output.Kind == "flat" && output.Format == "drw")
                                                notes = WriteFlatDrawing(prepared.Model, row, new[] { output.Item ?? "" }, target);
                                            else if (output.Kind == "flat")
                                            {
                                                if (!hasSheetCache) { cachedSheetItems = SheetMetalItems(prepared.Model); hasSheetCache = true; }
                                                if (!hasFlatPatternCache) { cachedFlatPatterns = FlatPatternFeatures(prepared.Model); hasFlatPatternCache = true; }
                                                notes = WriteFlat(prepared.Model, row, output.Item, target, settings, skipFlatRestore, cachedSheetItems, cachedFlatPatterns);
                                            }
                                            else if (output.Kind == "flats" && output.Format == "drw")
                                                notes = WriteFlatDrawing(prepared.Model, row, FlatItems(prepared.Model, row, settings.PlateFlats).Select(item => item.Name).ToList(), target);
                                            else if (output.Kind == "flats")
                                                notes = output.Format == "dwg" ? WriteCombinedDwgFile(prepared.Model, row, target, settings)
                                                    : WriteCombined(prepared.Model, row, target, settings, build);
                                            else if (output.Kind == "asmflats") notes = WriteAssemblyFlats(current, output.Item, target, settings, build);
                                            else if (output.Kind == "body")
                                            {
                                                if (!hasCutListCache) { cachedCutList = CutListItems(prepared.Model, false); hasCutListCache = true; }
                                                if (!hasBodyCache && prepared.Model is IPartDoc) { cachedSolidBodies = ((IPartDoc)prepared.Model).GetBodies2((int)swBodyType_e.swSolidBody, true) as object[]; hasBodyCache = true; }
                                                notes = WriteBody(current, prepared, row, output.Item, output.Format, target, cachedCutList, cachedSolidBodies);
                                            }
                                            else if (output.Format == "3dpdf") { try { prepared.Model.ClearSelection2(true); } catch (COMException) { } Write3dPdf(prepared.Model, target); }
                                            else if (output.Format == "view_dxf" || output.Format == "view_dwg")
                                                notes = WriteModelViews(prepared.Model, row, target);
                                            else { try { prepared.Model.ClearSelection2(true); } catch (COMException) { } WriteModelWithFallback(prepared, target); }
                                            results[entry.index] = Result("ok", target, String.Join(" ", notes));
                                            if (drawing == null && settings.CheckDxf)
                                            {
                                                var checkRes = results[entry.index];
                                                var checkOut = output;
                                                var checkPath = target;
                                                asyncChecks.Add(System.Threading.Tasks.Task.Factory.StartNew(() => CheckForLaser(checkRes, checkOut, checkPath, settings)));
                                            }
                                            string stamp;
                                            if (sources != null)
                                            {
                                                if (!stampByIndex.TryGetValue(entry.index, out stamp))
                                                {
                                                    string config = row != null ? row.Configuration : "";
                                                    int qty = output.Kind == "flats" && row != null ? row.Quantity : 0;
                                                    stamp = Stamp(sources, contentSettings, output.Kind, output.Format, output.Item, config, qty);
                                                }
                                                record.Set(target, stamp);
                                                if (settings.UseExportCache && canReuse && notes.Count == 0 && output.Kind != "asmflats")
                                                    ExportCache.Put(ExportCache.Key(group.Key, stamp), target);
                                            }
                                            // Written, but SolidWorks failed inside along the way (reading its bends, say):
                                            // the part's next files go to a fresh SolidWorks.
                                            foreach (var note in notes) NoteFault(current, note);
                                            string folder = Path.GetDirectoryName(target);
                                            if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
                                        }
                                    }
                                    catch (Exception error)
                                    {
                                        results[entry.index] = Result("failed", file, error.Message);
                                        if (NoteFault(current, error.Message))
                                        {
                                            // Not written: left unfinished, for the fresh SolidWorks.
                                            results[entry.index] = null;
                                            break;
                                        }
                                    }
                                }
                                results[entry.index]["seconds"] = Math.Round(fileClock.Elapsed.TotalSeconds, 1);
                                if (drawing != null) results[entry.index]["drawing"] = true;
                                ExportLog.Note("  " + results[entry.index]["status"] + " in " + results[entry.index]["seconds"] + " s" +
                                    (String.IsNullOrEmpty(results[entry.index]["message"] as string) ? "" : ": " + results[entry.index]["message"]));
                                string status = (string)results[entry.index]["status"];
                                if (status == "ok") written++; else if (status == "skipped") skipped++; else if (status == "failed") failed++;
                                done++;
                                Push(current, new { type = "progress", push = true, done = current.ProgressOffset + done,
                                    total = current.ProgressTotal > 0 ? current.ProgressTotal : outputs.Length,
                                    file = (string)results[entry.index]["file"], status });
                            }
                            current.LastRowsProcessed++;
                        }
                    }
                    finally
                    {
                        if (prepared != null)
                        {
                            bool heavy = prepared.Model is IAssemblyDoc || fileGroup.SelectMany(g => g).Any(entry =>
                                entry.output.Kind == "flat" || entry.output.Kind == "flats" || entry.output.Kind == "asmflats" || entry.output.Kind == "body");
                            if (!prepared.InPlace) ExportLog.Note("Done with " + fileGroup.Key + "; closing what was opened for it.");
                            Release(current, prepared, heavy);
                        }
                    }
                }
            }
            finally
            {
                if (asyncChecks.Count > 0)
                    try { System.Threading.Tasks.Task.WaitAll(asyncChecks.ToArray()); } catch (Exception) { }
                try { app.CommandInProgress = oldCommandInProgress; } catch (Exception) { }
                if (anyStep) app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP, oldStep);
                if (anyFlat) app.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swDxfVersion, oldDxf);
                foreach (var toggle in singleFile) if (!toggle.Value) app.SetUserPreferenceToggle(toggle.Key, false);
                if (ownsRecord) record.Save();
                if (restoreOptions != null) restoreOptions();
                if (active != null && IsOpen(active))
                {
                    int activation = 0;
                    try { app.ActivateDoc3(active.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                    catch (Exception) { }
                }
                ExportLog.FlushAndClose();
            }

            return Summarize(current, results, settings, report, clock.Elapsed.TotalSeconds, build);
        }

        // The export's answer to the window: what was written, skipped and failed, with the report, manifest and zip when asked.
        private object Summarize(Session current, Dictionary<string, object>[] results, ExportSettings settings, string[][] report, double seconds, int build = 1)
        {
            int written = results.Count(result => result != null && (string)result["status"] == "ok");
            int unchanged = results.Count(result => result != null && result.ContainsKey("unchanged"));
            int skipped = results.Count(result => result != null && (string)result["status"] == "skipped") - unchanged;
            int failed = results.Count(result => result != null && (string)result["status"] == "failed");
            // The job's files: those written now, and those left unchanged (they go in the report, the zip and the folder count).
            var package = results.Where(result => result != null && ((string)result["status"] == "ok" || result.ContainsKey("unchanged"))).ToList();
            var folders = package.Select(result => Path.GetDirectoryName((string)result["file"])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int canceled = results.Length - written - skipped - unchanged - failed;
            var parts = new List<string> { Plural(written, "file") + " exported in " + Duration(seconds) };
            if (unchanged > 0) parts.Add(unchanged + " unchanged");
            if (skipped > 0) parts.Add(skipped + " skipped (already there)");
            if (failed > 0) parts.Add(failed + " failed");
            if (canceled > 0) parts.Add(canceled + " not exported (stopped)");
            int toCheck = results.Count(result => result != null && result.ContainsKey("check"));
            if (toCheck > 0) parts.Add(Plural(toCheck, "DXF") + " to look at before cutting");
            string folderText = folders.Count == 1 ? " to " + folders[0] : folders.Count > 1 ? " to " + Plural(folders.Count, "folder") : "";
            string root = CommonFolder(folders);
            // The drawings' PDFs in one, beside them, in the window's order, in place of them: once it's written, each
            // drawing's PDF is removed and its result says where its pages are. If it can't be written, they're kept.
            string combined = null;
            if (settings.CombinePdf)
            {
                var pdfs = package.Where(result => result.ContainsKey("drawing") && ((string)result["file"]).EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    .Select(result => (string)result["file"]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (pdfs.Count >= 2)
                    try
                    {
                        string stem = Path.GetFileNameWithoutExtension(current.DocumentTitle ?? "");
                        combined = Path.Combine(CommonFolder(pdfs.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).ToList()),
                            (stem.Length > 0 ? stem + " " : "") + "drawings.pdf");
                        var counts = PdfCombine.Combine(pdfs, pdfs.Select(Path.GetFileNameWithoutExtension).ToList(), combined);
                        int pages = counts.Sum();
                        ExportLog.Note("Combined " + pdfs.Count + " drawing PDFs (" + pages + " pages) into " + combined);
                        var firstPage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0, page = 1; i < pdfs.Count; page += counts[i], i++)
                            firstPage[pdfs[i]] = counts[i] == 1 ? "page " + page : "pages " + page + "–" + (page + counts[i] - 1);
                        foreach (var pdf in pdfs)
                            try { File.Delete(pdf); } catch (Exception error) { ExportLog.Note("  " + pdf + " couldn't be removed: " + error.Message); }
                        foreach (var result in package.Where(result => firstPage.ContainsKey((string)result["file"])))
                        {
                            string where = "In " + Path.GetFileName(combined) + ", " + firstPage[(string)result["file"]] + ".";
                            string message = result["message"] as string;
                            result["message"] = String.IsNullOrEmpty(message) ? where : message + " " + where;
                            result["file"] = combined;
                        }
                        parts.Add("the drawings in one PDF (" + Path.GetFileName(combined) + ", " + Plural(pages, "page") + ")");
                    }
                    catch (Exception error)
                    {
                        ExportLog.Note("The drawings couldn't be combined: " + error);
                        current.Warnings.Add("The drawings couldn't be put in one PDF: " + error.Message);
                        combined = null;
                    }
            }
            // The report, manifest and zip go with the files, in the deepest folder that holds them all.
            string manifestFile = null;
            if (package.Count > 0 && root.Length > 0 && (settings.ExportReport || settings.ExportManifest || settings.ExportZip))
            {
                var writtenFiles = package.Select(result => (string)result["file"]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                try
                {
                    if (settings.ExportReport)
                    {
                        string reportFile = WriteReport(root, current.DocumentTitle, results, report ?? new string[0][]);
                        writtenFiles.Add(reportFile);
                        parts.Add("a report (" + Path.GetFileName(reportFile) + ")");
                    }
                }
                catch (Exception error) { current.Warnings.Add("The export report couldn't be written: " + error.Message); }
                try
                {
                    if (settings.ExportManifest)
                    {
                        string docPath = current.Document != null ? SafePath(current.Document) : "";
                        string docConfig = current.Document != null ? ActiveConfiguration(current.Document) : "";
                        manifestFile = WriteManifest(root, current.DocumentTitle, docPath, docConfig, build, seconds, results, report ?? new string[0][]);
                        writtenFiles.Add(manifestFile);
                        parts.Add("a manifest (" + Path.GetFileName(manifestFile) + ")");
                    }
                }
                catch (Exception error) { current.Warnings.Add("The export manifest couldn't be written: " + error.Message); }
                try
                {
                    if (settings.ExportZip)
                        parts.Add("zipped as " + Path.GetFileName(WriteZip(root, current.DocumentTitle, writtenFiles)));
                }
                catch (Exception error) { current.Warnings.Add("The zip couldn't be written: " + error.Message); }
            }
            if (settings.OpenFolder && package.Count > 0 && root.Length > 0)
                try { OpenFolder(root); } catch (Exception) { }
            return new {
                type = "exported", ok = failed == 0, message = String.Join(", ", parts) + folderText + ".", folder = root, manifest = manifestFile ?? "", results
            };
        }

        // A flat-pattern DXF's check before the laser (DxfBendLines.Check): what would cut wrong goes in the file's
        // message (and so the report) and its "check".
        private static void CheckForLaser(Dictionary<string, object> result, Output output, string target, ExportSettings settings)
        {
            if (!target.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) || (output.Kind != "flat" && output.Kind != "flats" && output.Kind != "asmflats")) return;
            try
            {
                var skip = settings.BendStyling
                    ? new[] { DxfBendLines.Clean(settings.BendLayer, "BEND"), DxfBendLines.Clean(settings.BendLayer, "BEND") + "_NOTES",
                        settings.BendSplitDirection ? DxfBendLines.Clean(settings.BendDownLayer, "BEND_DOWN") : "" }
                    : new string[0];
                var problems = DxfBendLines.Check(target, skip);
                ExportLog.Note("  checked for the laser: " + (problems.Count == 0 ? "fine" : String.Join("; ", problems)));
                if (problems.Count == 0) return;
                string text = "Check before cutting: " + String.Join("; ", problems) + ".";
                string message = result["message"] as string;
                result["message"] = String.IsNullOrEmpty(message) ? text : message + " " + text;
                result["check"] = problems;
            }
            catch (Exception error) { ExportLog.Note("  the laser check couldn't read the file: " + error.Message); }
        }

        private static bool IsAssemblyRow(Session current, string key)
        {
            Row row;
            return key != null && current.Rows.TryGetValue(key, out row) && row.Kind == "assembly";
        }

        // How long an export took, as people say it: 8.4 s, 3 min 12 s.
        internal static string Duration(double seconds)
        {
            if (seconds < 60) return seconds.ToString(seconds < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " s";
            int whole = (int)Math.Round(seconds);
            return whole / 60 + " min " + whole % 60 + " s";
        }

        private static Dictionary<string, object> Result(string status, string file, string message)
        {
            return new Dictionary<string, object> { { "status", status }, { "file", file }, { "message", message } };
        }

        // The deepest folder that holds every file written, for Open folder.
        internal static string CommonFolder(List<string> folders)
        {
            if (folders.Count == 0) return "";
            var common = folders[0].TrimEnd('\\').Split('\\');
            int length = common.Length;
            foreach (var folder in folders.Skip(1))
            {
                var parts = folder.TrimEnd('\\').Split('\\');
                length = Math.Min(length, parts.Length);
                for (int i = 0; i < length; i++)
                    if (!String.Equals(parts[i], common[i], StringComparison.OrdinalIgnoreCase)) { length = i; break; }
            }
            if (length == 0) return "";
            string path = String.Join("\\", common.Take(length));
            return path.EndsWith(":") ? path + "\\" : path;
        }

        // The window builds every path; the add-in checks it before writing anything: a full path, a file name
        // Windows accepts, and the extension that matches the format.
        // Shortens only the filename stem (preserving folder, extension, and uniqueness via a 6-char hash suffix)
        // when an imported STEP body name pushes the output path near Windows' 260-character MAX_PATH limit.
        internal static string ShortenOutputPath(string file)
        {
            if (String.IsNullOrEmpty(file) || file.Length < 250) return file;
            int sep = file.LastIndexOf('\\');
            if (sep <= 0 || sep >= file.Length - 1) return file;
            string dir = file.Substring(0, sep);
            string name = file.Substring(sep + 1);
            int dot = name.LastIndexOf('.');
            string stem = dot > 0 ? name.Substring(0, dot) : name;
            string ext = dot > 0 ? name.Substring(dot) : "";
            int maxStem = 240 - dir.Length - 1 - ext.Length - 7;
            if (maxStem < 8) return file;
            string hash;
            using (var sha = System.Security.Cryptography.SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(stem))).Replace("-", "").Substring(0, 6).ToLowerInvariant();
            string trimmed = stem.Substring(0, Math.Min(stem.Length, maxStem)).TrimEnd(' ', '.', '_', '-');
            if (trimmed.Length == 0) trimmed = "item";
            return dir + "\\" + trimmed + "_" + hash + ext;
        }

        private static string ValidateOutput(Output output, Row row)
        {
            string file = ShortenOutputPath(output.File ?? "");
            if (file.Trim().Length == 0) throw new InvalidOperationException("No file name was given.");
            string expected;
            if (output.Kind == "asmflats")
            {
                if (row != null && row.Kind != "assembly") throw new InvalidOperationException(row.Title + " isn't an assembly.");
                if (output.Format != "dxf") throw new InvalidOperationException("An assembly's flat patterns can only be put in one DXF.");
                expected = ".dxf";
            }
            else if (output.Kind == "flats")
            {
                if (row != null && row.Kind != "part") throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat patterns.");
                expected = FlatExtension(output.Format);
            }
            else if (output.Kind == "flat")
            {
                expected = FlatExtension(output.Format);
            }
            else if (output.Kind == "body")
            {
                var format = Formats.FirstOrDefault(candidate => candidate.Key == output.Format);
                if (format == null) throw new InvalidOperationException("Unknown format " + output.Format + ".");
                if (row != null && row.Kind != "part") throw new InvalidOperationException(row.Title + " isn't a part, so it has no bodies.");
                if (String.IsNullOrEmpty(output.Item)) throw new InvalidOperationException("No body was named.");
                expected = format.PartExtension;
            }
            else if (output.Kind == "model")
            {
                var format = Formats.FirstOrDefault(candidate => candidate.Key == output.Format);
                if (format == null) throw new InvalidOperationException("Unknown format " + output.Format + ".");
                expected = row != null && row.Kind == "assembly" ? format.AssemblyExtension : format.PartExtension;
            }
            else throw new InvalidOperationException("Unknown kind of export: " + output.Kind + ".");
            return CheckPath(file, expected);
        }

        private static string FlatExtension(string format)
        {
            if (format == "dxf" || format == "dwg") return "." + format;
            if (format == "drw") return ".slddrw";
            throw new InvalidOperationException("Unknown flat-pattern format " + format + ".");
        }

        private static string ValidateDrawingOutput(Output output)
        {
            if (output.Kind != "drawing") throw new InvalidOperationException("A drawing can only be saved as a drawing.");
            var format = DrawingFormats.FirstOrDefault(candidate => candidate.Key == output.Format);
            if (format == null) throw new InvalidOperationException("Unknown drawing format " + output.Format + ".");
            return CheckPath(ShortenOutputPath(output.File ?? ""), format.PartExtension);
        }

        internal static string CheckPath(string file, string extension)
        {
            if (file.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(file) || file.StartsWith("\\\\?\\"))
                throw new InvalidOperationException("Not a usable path: " + file);
            string full = Path.GetFullPath(file);
            string name = Path.GetFileName(full);
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Trim().TrimEnd('.').Length == 0)
                throw new InvalidOperationException("Not a usable file name: " + name);
            if (!String.Equals(Path.GetExtension(full), extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(name + " should end in " + extension + ".");
            if (full.Length >= 260)
                throw new InvalidOperationException("The path is too long for SolidWorks (" + full.Length + " characters): " + full);
            return full;
        }

        // What to do when the file is already there: "replace" it, "skip" it, or "number" (keep both, as "Name (2)").
        internal static string ResolveConflict(string path, string policy, out bool skip)
        {
            skip = false;
            if (!File.Exists(path)) return path;
            if (policy == "skip") { skip = true; return path; }
            if (policy != "number") return path;
            string folder = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
            for (int number = 2; ; number++)
            {
                string candidate = Path.Combine(folder, stem + " (" + number + ")" + extension);
                if (!File.Exists(candidate)) return candidate;
            }
        }

        private static void WriteModel(IModelDoc2 model, string file)
        {
            int errors = 0, warnings = 0;
            bool ok = model.Extension.SaveAs(file, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, ref errors, ref warnings);
            if (!ok || errors != 0 || !File.Exists(file))
                throw new InvalidOperationException("SolidWorks couldn't export " + Path.GetFileName(file) + SaveError(errors) + ".");
        }

        // Attempts SaveAs directly on an assembly-loaded in-place model; if SolidWorks requires an active window,
        // automatically opens one via EnsureWindow (without ForceRebuild3) and retries once.
        private static void WriteModelWithFallback(Prepared prepared, string file)
        {
            if (prepared == null || !prepared.InPlace) { WriteModel(prepared.Model, file); return; }
            try
            {
                WriteModel(prepared.Model, file);
                return;
            }
            catch (Exception error)
            {
                if (SolidWorksGone(error.Message)) throw;
                ExportLog.Note("  in-place save needed a window (" + error.Message + "); opening and retrying");
                if (!EnsureWindow(prepared.Model, false)) throw;
                prepared.InPlace = false;
                WriteModel(prepared.Model, file);
            }
        }

        private void Write3dPdf(IModelDoc2 model, string file)
        {
            var data = app.GetExportFileData((int)swExportDataFileType_e.swExportPdfData) as IExportPdfData;
            if (data == null)
                throw new InvalidOperationException("SolidWorks couldn't prepare 3D PDF export data.");
            data.ExportAs3D = true;
            data.ViewPdfAfterSaving = false;
            int errors = 0, warnings = 0;
            bool ok = model.Extension.SaveAs(file, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), data, ref errors, ref warnings);
            if (!ok || errors != 0 || !File.Exists(file))
                throw new InvalidOperationException("SolidWorks couldn't export " + Path.GetFileName(file) + SaveError(errors) + ".");
        }

        private static string SaveError(int errors)
        {
            // swFileSaveError_e bits.
            if (errors == 0) return "";
            if ((errors & 16) != 0) return " (the file is open in another program)";
            if ((errors & 2) != 0) return " (the file is read-only)";
            if ((errors & 32) != 0) return " (this SolidWorks can't save that format)";
            if ((errors & 8) != 0) return " (the name contains @)";
            return " (SolidWorks error " + errors + ")";
        }

        // One body on its own: for STEP, select the body directly and SaveAs (SolidWorks exports only the selected
        // body without creating/closing a temporary part document, which is faster and avoids DocumentVisible churn).
        // Other formats fall back to copying the body into a new, unsaved part from SolidWorks' default part template.
        private List<string> WriteBody(Session current, Prepared prepared, Row row, string item, string format, string file,
            List<CutListItem> preReadCutList = null, object[] preReadBodies = null)
        {
            var model = prepared.Model;
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no bodies.");
            var body = FindBody(model, part, item, preReadCutList, preReadBodies);
            if (body == null) throw new InvalidOperationException(item + " is no longer in " + row.Title + ". Click Refresh.");
            if (format == "step")
            {
                bool selected = false;
                try
                {
                    model.ClearSelection2(true);
                    selected = body.Select2(false, null);
                }
                catch (Exception) { selected = false; }
                if (!selected && prepared.InPlace && EnsureWindow(model, false))
                {
                    prepared.InPlace = false;
                    try
                    {
                        model.ClearSelection2(true);
                        selected = body.Select2(false, null);
                    }
                    catch (Exception) { selected = false; }
                }
                if (selected)
                {
                    try
                    {
                        WriteModelWithFallback(prepared, file);
                        return new List<string>();
                    }
                    finally { try { model.ClearSelection2(true); } catch (COMException) { } }
                }
            }
            var copy = body.Copy() as IBody2;
            if (copy == null) throw new InvalidOperationException("SolidWorks couldn't copy " + item + " to export it.");
            string template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            if (String.IsNullOrEmpty(template) || !File.Exists(template))
                throw new InvalidOperationException("Exporting a single body needs SolidWorks' default part template, and none is set. " +
                    "Choose one in Tools > Options > System Options > Default Templates.");
            // In foreground SolidWorks, make the temporary part without a window so nothing flashes up; in background
            // SolidWorks, the frame is already cloaked off-screen so avoid toggling DocumentVisible (which destabilizes ExportToDWG2).
            IModelDoc2 temporary;
            if (current.StopIfDocumentCloses)
                temporary = app.NewDocument(template, 0, 0, 0) as IModelDoc2;
            else
            {
                bool shown = app.GetDocumentVisible((int)swDocumentTypes_e.swDocPART);
                app.DocumentVisible(false, (int)swDocumentTypes_e.swDocPART);
                try { temporary = app.NewDocument(template, 0, 0, 0) as IModelDoc2; }
                finally { app.DocumentVisible(shown, (int)swDocumentTypes_e.swDocPART); }
            }
            if (temporary == null) throw new InvalidOperationException("SolidWorks couldn't make a new part to export " + item + " from.");
            string title = temporary.GetTitle();
            string tempPart = null;
            try
            {
                var feature = ((IPartDoc)temporary).CreateFeatureFromBody3(copy, false, 0) as IFeature;
                if (feature == null) throw new InvalidOperationException("SolidWorks couldn't put a copy of " + item + " into a new part to export it.");
                if (format == "view_dxf" || format == "view_dwg")
                {
                    tempPart = Path.Combine(Path.GetTempPath(), "rray-export-" + Guid.NewGuid().ToString("N") + ".sldprt");
                    WriteModel(temporary, tempPart);
                    return WriteModelViews(temporary, new Row { Path = tempPart, Title = item, Configuration = "" }, file);
                }
                if (format == "3dpdf") Write3dPdf(temporary, file);
                else WriteModel(temporary, file);
                return new List<string>();
            }
            finally
            {
                try { app.QuitDoc(title); } catch (Exception) { }
                if (tempPart != null) try { File.Delete(tempPart); } catch (Exception) { }
                int activation = 0;
                try { app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                catch (Exception) { }
            }
        }

        // The body a body row stands for: its cut-list item's first body or, in a part with no cut list, the solid
        // body with that name (the same way the scan listed them).
        private static IBody2 FindBody(IModelDoc2 model, IPartDoc part, string item,
            List<CutListItem> preReadCutList = null, object[] preReadBodies = null)
        {
            var items = preReadCutList ?? CutListItems(model, false);
            var match = items.FirstOrDefault(candidate => candidate.Feature.Name == item);
            if (match != null) return match.Bodies.OfType<IBody2>().FirstOrDefault();
            // A body named for itself (a part with no cut list, or a one-body part listed by its body).
            var bodies = preReadBodies ?? (part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[]);
            return bodies == null ? null : bodies.OfType<IBody2>().FirstOrDefault(candidate => candidate.Name == item);
        }
    }
}
