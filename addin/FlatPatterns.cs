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
    // Flat-pattern files: one per flat pattern, all of a part's in one file, and an assembly's; and the
    // SolidWorks calls behind them.
    public sealed partial class AddIn
    {
        // One flat pattern, straight from the part (no drawing). A part with several flat patterns (multibody sheet
        // metal) needs the right flat-pattern feature selected first, or SolidWorks stops and asks which one; it's found
        // through its fixed face, whose body belongs to the cut-list item. A DXF with bend lines is then finished:
        // bend lines on their own layer, and bend notes if asked for. Returns anything worth telling about the file.
        private static List<string> WriteFlat(IModelDoc2 model, Row row, string item, string file, ExportSettings settings,
            bool skipRestore = false, List<CutListItem> preReadItems = null, List<IFeature> preReadFlatPatterns = null)
        {
            var messages = new List<string>();
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat pattern.");
            // Only query PlateFor when the scan didn't already identify this item as a sheet-metal flat pattern.
            var items = preReadItems ?? SheetMetalItems(model);
            bool knownSheet = !String.IsNullOrEmpty(item) && row.Flats != null &&
                row.Flats.Any(flat => String.Equals(flat.Item, item, StringComparison.Ordinal) && !flat.Plate);
            if (!knownSheet)
            {
                ExportLog.Note("  reading the cut list");
                var plate = PlateFor(model, part, item);
                if (plate != null)
                {
                    WritePlate(model, part, plate, String.IsNullOrEmpty(item) ? row.Title : item, file, settings);
                    return messages;
                }
            }
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (items.Count == 0 && SheetBodies(bodies) == 0)
                throw new InvalidOperationException(row.Title + " [" + row.Configuration + "] has no sheet-metal bodies.");
            var flatPatterns = preReadFlatPatterns ?? FlatPatternFeatures(model);
            ExportLog.Note("  " + flatPatterns.Count + " flat patterns, " + items.Count + " sheet-metal cut-list items");
            IFeature flatPattern = flatPatterns.Count == 1 ? flatPatterns[0] : null;
            CutListItem matchedItem = null;
            if (!String.IsNullOrEmpty(item) && (flatPatterns.Count > 1 || items.Count > 1))
            {
                ExportLog.Note("  finding the flat pattern of " + item);
                matchedItem = items.FirstOrDefault(candidate => candidate.Feature.Name == item);
                if (matchedItem == null) throw new InvalidOperationException("Cut-list item " + item + " is no longer in " + row.Title + ". Click Refresh.");
                flatPattern = FlatPatternFor(model, flatPatterns, matchedItem.Bodies);
                if (flatPattern == null)
                    throw new InvalidOperationException("Couldn't tell which of " + row.Title + "'s flat patterns is " + item +
                        ", so it wasn't exported. Check that each sheet-metal body has its own flat pattern, then click Refresh.");
            }
            else if (String.IsNullOrEmpty(item) && flatPatterns.Count > 1)
            {
                flatPattern = bodies == null ? null : FlatPatternFor(model, flatPatterns, bodies);
                if (flatPattern == null) flatPattern = flatPatterns[0];
            }

            // Only a part with several flat patterns needs one selected; a single-body part exports as it always has.
            IFeature selected = flatPatterns.Count > 1 ? flatPattern : null;
            int options = FlatGeometry | (settings.FlatOptions & FlatOptionMask);
            bool dxf = file.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase);
            bool finishing = (settings.BendStyling || settings.BendNotes) && (options & FlatBendLines) != 0;
            if (!finishing || !dxf)
            {
                if (finishing) messages.Add("Bend line styling and notes are added to DXF files only.");
                // Pre-unsuppress the flat pattern so ExportSheetMetalFile skips the folded attempt that fails on newly opened parts.
                var target = flatPattern ?? flatPatterns.FirstOrDefault();
                bool targetWasSuppressed = false, targetFlattened = false;
                if (target != null)
                    try { targetWasSuppressed = target.IsSuppressed(); } catch (COMException) { }
                try
                {
                    if (targetWasSuppressed && target != null)
                        try
                        {
                            ExportLog.Note("    flattening " + target.Name + " once for export");
                            if (target.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                                (int)swInConfigurationOpts_e.swThisConfiguration, null))
                            {
                                targetFlattened = true;
                                LateCall(model, "EditRebuild3");
                            }
                        }
                        catch (COMException) { }
                    if (dxf && settings.DirectDxf && (options & ~(FlatGeometry | FlatBendLines)) == 0)
                    {
                        var flatBody = FlattenedBodyFor(model, part, target, item);
                        List<BendLine> directBends = null;
                        if ((options & FlatBendLines) != 0 && target != null)
                        {
                            string unusedProb;
                            directBends = ReadBends(model, target, false, out unusedProb);
                        }
                        if (flatBody != null && DirectDxf.TryWriteBodyDxf(model, flatBody, file, settings, options, null, directBends))
                        {
                            ExportLog.Note("  direct DXF of " + (target == null ? row.Title : target.Name) + " (bypassed ExportToDWG2)");
                            return messages;
                        }
                    }
                    ExportFlat(model, part, selected, file, options);
                }
                finally
                {
                    if (!skipRestore && targetFlattened && target != null)
                        try
                        {
                            ExportLog.Note("    suppressing " + target.Name + " again");
                            target.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                                (int)swInConfigurationOpts_e.swThisConfiguration, null);
                            LateCall(model, "EditRebuild3");
                        }
                        catch (Exception) { }
                }
                return messages;
            }

            // Read folded bend metadata first (PartBends requires the folded body faces), then unsuppress the target
            // flat pattern once across DirectDxf / ExportToDWG2 + ReadBends (+ fallback export if needed) and restore in finally.
            string stem = Path.Combine(Path.GetTempPath(), "rray-export-" + Guid.NewGuid().ToString("N"));
            string without = stem + "-without.dxf", with = stem + "-with.dxf";
            var bendSource = flatPattern ?? flatPatterns.FirstOrDefault();
            List<BendInfo> folded = null;
            string partNote = null;
            bool wasSuppressed = false, flattenedHere = false;
            try
            {
                if (bendSource != null)
                {
                    try { wasSuppressed = bendSource.IsSuppressed(); } catch (COMException) { }
                    if (settings.BendNotes)
                        try
                        {
                            ExportLog.Note("    reading the part's bends" + (wasSuppressed ? " (folded)" : ""));
                            folded = PartBends(model, bendSource, out partNote);
                        }
                        catch (Exception error) { ExportLog.Note("    the part's bends couldn't be read: " + error.Message); }
                    // Fast path for 0-bend sheet metal: if the folded body has no bends and is already a clean flat plate,
                    // write its DXF directly without unsuppressing or calling ExportToDWG2!
                    if (settings.DirectDxf && (options & ~(FlatGeometry | FlatBendLines)) == 0 &&
                        folded != null && folded.Count == 0)
                    {
                        var foldedBody = matchedItem != null ? matchedItem.Bodies.OfType<IBody2>().FirstOrDefault()
                            : (bodies != null && bodies.Length == 1 ? bodies[0] as IBody2 : null);
                        if (foldedBody != null && DirectDxf.TryWriteBodyDxf(model, foldedBody, file, settings, FlatGeometry, null, null))
                        {
                            ExportLog.Note("  direct DXF of 0-bend sheet metal " + bendSource.Name + " (bypassed flatten + ExportToDWG2)");
                            return messages;
                        }
                    }
                    if (wasSuppressed)
                        try
                        {
                            ExportLog.Note("    flattening " + bendSource.Name + " once for export and bend notes");
                            if (bendSource.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                                (int)swInConfigurationOpts_e.swThisConfiguration, null))
                            {
                                flattenedHere = true;
                                LateCall(model, "EditRebuild3");
                            }
                        }
                        catch (COMException) { }
                }

                var style = new BendStyle {
                    Restyle = settings.BendStyling, Layer = settings.BendLayer, Color = settings.BendColor, Linetype = settings.BendLinetype,
                    Lineweight = settings.BendLineweight, Notes = settings.BendNotes, NoteHeight = settings.BendNoteHeight,
                    NoteFormat = settings.BendNoteFormat, SplitDirection = settings.BendSplitDirection,
                    DownLayer = settings.BendDownLayer, DownColor = settings.BendDownColor, DownLinetype = settings.BendDownLinetype
                };

                string problem;
                ExportLog.Note("  reading bends of " + (bendSource == null ? "(no flat pattern)" : bendSource.Name));
                var bends = ReadBends(model, bendSource, settings.BendNotes, out problem, folded, partNote);
                ExportLog.Note("  " + bends.Count + " bend lines" + (problem == null ? "" : " (" + problem + ")"));
                if (problem != null && settings.BendNotes) messages.Add(problem);

                if (settings.DirectDxf && (options & ~(FlatGeometry | FlatBendLines)) == 0)
                {
                    var flatBody = FlattenedBodyFor(model, part, bendSource, item, bends);
                    if (flatBody != null && DirectDxf.TryWriteBodyDxf(model, flatBody, file, settings, options | FlatBendLines, style, bends))
                    {
                        ExportLog.Note("  direct DXF of " + (bendSource == null ? row.Title : bendSource.Name) +
                            " (" + bends.Count + " bend lines; bypassed ExportToDWG2)");
                        return messages;
                    }
                    if (flatBody == null) ExportLog.Note("  direct DXF fallback (couldn't resolve flattened body for " + (item ?? "") + ")");
                }

                ExportFlat(model, part, selected, with, options | FlatBendLines);

                // No bends (a flat body): SolidWorks' export is the file; there are no bend lines to style or note.
                if (bends.Count == 0 && problem == null)
                {
                    File.Copy(with, file, true);
                    ExportLog.Note("  no bends: SolidWorks' export kept as it is");
                    return messages;
                }

                List<string> single = null;
                try { single = DxfBendLines.FinishSingle(with, file, style, bends); }
                catch (Exception error) { ExportLog.Note("  finishing from one export failed: " + error.Message); single = null; }
                ExportLog.Note(single != null ? "  finished from one export" : "  bend lines not found in one export; exporting again without them");
                if (single != null) { messages.AddRange(single); return messages; }
                try { ExportFlat(model, part, selected, without, options & ~FlatBendLines); }
                catch (InvalidOperationException error)
                {
                    // The flat pattern is written as SolidWorks made it, bend lines and all, rather than not at all.
                    File.Copy(with, file, true);
                    messages.Add("Bend lines left as SolidWorks wrote them (no styling or notes): " + error.Message);
                    return messages;
                }
                messages.AddRange(DxfBendLines.Finish(without, with, file, style, settings.BendNotes ? bends : null));
            }
            finally
            {
                if (!skipRestore && flattenedHere && bendSource != null)
                    try
                    {
                        ExportLog.Note("    suppressing " + bendSource.Name + " again");
                        bendSource.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                            (int)swInConfigurationOpts_e.swThisConfiguration, null);
                        LateCall(model, "EditRebuild3");
                    }
                    catch (Exception) { }
                foreach (var temporary in new[] { without, with })
                    try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception) { }
            }
            return messages;
        }

        // A part's flat patterns to put in one file: its sheet-metal cut-list items (or "" for a part with no cut list),
        // then, when asked, its plates; each with how many bodies it stands for and its Description.
        private sealed class FlatItem
        {
            public string Name = "";
            public int Bodies = 1;
            public string Description;
            public bool Plate;
        }

        private static List<FlatItem> FlatItems(IModelDoc2 model, Row row, bool plates)
        {
            var list = new List<FlatItem>();
            foreach (var item in SheetMetalItems(model))
            {
                ICustomPropertyManager manager = null;
                try { manager = item.Feature.CustomPropertyManager; } catch (COMException) { }
                string description;
                ReadAll(manager).TryGetValue("Description", out description);
                list.Add(new FlatItem { Name = item.Feature.Name, Bodies = item.Bodies.Length, Description = description });
            }
            var part = model as IPartDoc;
            var bodies = part == null ? null : part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (list.Count == 0 && SheetBodies(bodies) > 0)
                list.Add(new FlatItem { Name = "", Bodies = Math.Max(1, row.Flats.Where(flat => !flat.Plate).Sum(flat => flat.Bodies)) });
            if (plates && part != null)
                foreach (var flat in PlateFlats(model, bodies))
                {
                    string description;
                    flat.Properties.TryGetValue("Description", out description);
                    list.Add(new FlatItem { Name = flat.Item, Bodies = flat.Bodies, Description = description, Plate = true });
                }
            return list;
        }

        // Every flat pattern of a part in one DXF: each is exported (and finished) on its own, then they're laid out
        // side by side in rows, labeled with their Description (or cut-list item) and quantity when asked.
        private static List<string> WriteCombined(IModelDoc2 model, Row row, string file, ExportSettings settings, int build)
        {
            var items = FlatItems(model, row, settings.PlateFlats);
            if (items.Count < 2) return WriteFlat(model, row, items.Count == 1 ? items[0].Name : "", file, settings);
            var messages = new List<string>();
            var paths = new List<string>();
            var labels = new List<string>();
            string stem = Path.Combine(Path.GetTempPath(), "rray-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cachedSheetItems = SheetMetalItems(model);
                var cachedFlatPatterns = FlatPatternFeatures(model);
                foreach (var item in items)
                {
                    string name = item.Name;
                    string path = stem + "-" + (paths.Count + 1) + ".dxf";
                    paths.Add(path);
                    foreach (var note in WriteFlat(model, row, name, path, settings, false, cachedSheetItems, cachedFlatPatterns)) messages.Add(name + ": " + note);
                    int quantity = item.Bodies * Math.Max(1, row.Quantity) * Math.Max(1, build);
                    labels.Add(settings.LabelCombined
                        ? (String.IsNullOrWhiteSpace(item.Description) ? name : item.Description.Trim()) + "  QTY " + quantity : "");
                }
                messages.AddRange(DxfBendLines.Combine(paths, labels, file));
            }
            finally
            {
                foreach (var path in paths)
                    try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
            }
            return messages.Distinct().ToList();
        }

        // Every flat pattern of an assembly's sheet-metal parts in one DXF: each part (one row key per line of `keys`) is
        // opened, its flat patterns exported and finished on their own, and the lot laid out and labeled as for one part.
        private List<string> WriteAssemblyFlats(Session current, string keys, string file, ExportSettings settings, int build)
        {
            var messages = new List<string>();
            var paths = new List<string>();
            var labels = new List<string>();
            string stem = Path.Combine(Path.GetTempPath(), "rray-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var key in (keys ?? "").Split('\n').Select(text => text.Trim()).Where(text => text.Length > 0).Distinct())
                {
                    if (current.Cancel) throw new InvalidOperationException("Stopped before every part was in.");
                    Row part;
                    if (!current.Rows.TryGetValue(key, out part) || part.Kind != "part" || part.Flats.Count == 0) continue;
                    Prepared prepared;
                    try { prepared = Prepare(part); }
                    catch (Exception error) { messages.Add(part.Name + ": " + error.Message); continue; }
                    try
                    {
                        var items = FlatItems(prepared.Model, part, settings.PlateFlats);
                        var names = items.Count > 0 ? items.Select(item => item.Name).ToList() : new List<string> { "" };
                        foreach (var name in names)
                        {
                            string path = stem + "-" + (paths.Count + 1) + ".dxf";
                            try
                            {
                                foreach (var note in WriteFlat(prepared.Model, part, name, path, settings))
                                    messages.Add(part.Name + (names.Count > 1 ? " " + name : "") + ": " + note);
                            }
                            catch (Exception error) { messages.Add(part.Name + (names.Count > 1 ? " " + name : "") + ": " + error.Message); continue; }
                            paths.Add(path);
                            var match = items.FirstOrDefault(item => item.Name == name && name.Length > 0);
                            string description = match == null ? null : match.Description;
                            int bodies = match != null ? match.Bodies : Math.Max(1, part.Flats.Sum(flat => flat.Bodies));
                            int quantity = bodies * Math.Max(1, part.Quantity) * Math.Max(1, build);
                            string title = String.IsNullOrWhiteSpace(description) ? part.Name + (names.Count > 1 ? " " + name : "") : description.Trim();
                            labels.Add(settings.LabelCombined ? title + "  QTY " + quantity : "");
                        }
                    }
                    finally { Release(current, prepared); }
                }
                if (paths.Count == 0) throw new InvalidOperationException("None of the sheet-metal parts' flat patterns could be exported.");
                if (paths.Count == 1) File.Copy(paths[0], file, true);
                else messages.AddRange(DxfBendLines.Combine(paths, labels, file));
            }
            finally
            {
                foreach (var path in paths)
                    try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
            }
            return messages.Distinct().ToList();
        }

        // Every flat pattern of a part in one DWG. SolidWorks' own flat-pattern export, given several flat patterns,
        // writes only one of them, so a part with more than one gets a flat-pattern drawing of them all, side by side
        // at 1:1 (as Drawing, all in one), saved as DWG and closed unsaved. Its bend lines and notes are SolidWorks'
        // own, as in any flat-pattern drawing. A part with one flat pattern is exported as usual.
        private List<string> WriteCombinedDwgFile(IModelDoc2 model, Row row, string file, ExportSettings settings)
        {
            // Plates go on the drawing too, each seen straight at its face.
            var items = FlatItems(model, row, settings.PlateFlats);
            if (items.Count < 2) return WriteCombinedDwg(model, row, file, settings);
            var messages = WriteFlatDrawing(model, row, items.Select(item => item.Name).ToList(), file);
            if (settings.BendStyling)
                messages.Add("Bend lines and notes are as SolidWorks draws them in a drawing; the bend-line settings are for DXF files.");
            return messages;
        }

        // A part's DWG "all in one" when it has one sheet-metal flat pattern, or only plates: SolidWorks' own export of
        // it (the flat patterns selected, should there be more than one).
        private static List<string> WriteCombinedDwg(IModelDoc2 model, Row row, string file, ExportSettings settings)
        {
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat patterns.");
            var flatPatterns = FlatPatternFeatures(model);
            // SolidWorks lays out sheet-metal flat patterns only, so plates can't join them in one DWG.
            var plates = settings.PlateFlats ? FlatItems(model, row, true).Where(item => item.Plate).ToList() : new List<FlatItem>();
            string platesLeftOut = plates.Count == 0 ? null : (plates.Count == 1 ? "The plate " + plates[0].Name + " isn't" : plates.Count + " plates aren't") +
                " in it: SolidWorks lays out sheet metal only in one DWG. Use DXF (1 file), or DWG for each.";
            if (flatPatterns.Count == 0)
            {
                if (plates.Count == 1) return WriteFlat(model, row, plates[0].Name, file, settings);
                throw new InvalidOperationException(platesLeftOut ?? row.Title + " has no flat patterns.");
            }
            if (flatPatterns.Count < 2)
            {
                var items = SheetMetalItems(model);
                var written = WriteFlat(model, row, items.Count == 1 ? items[0].Feature.Name : "", file, settings);
                if (platesLeftOut != null) written.Add(platesLeftOut);
                return written;
            }
            // The flat patterns of the sheet-metal bodies in this configuration: one per cut-list item. A part can have
            // more flat-pattern features than that (for bodies another configuration has), and selecting one of those
            // makes the export fail.
            var wanted = new List<IFeature>();
            foreach (var item in SheetMetalItems(model))
            {
                var match = FlatPatternFor(model, flatPatterns, item.Bodies);
                if (match != null && !wanted.Any(other => other.Name == match.Name)) wanted.Add(match);
            }
            if (wanted.Count == 0) wanted = flatPatterns;
            ExportLog.Note("  " + flatPatterns.Count + " flat patterns; " + wanted.Count + " for this configuration's sheet-metal bodies: " +
                String.Join(", ", wanted.Select(feature => feature.Name)));
            int options = FlatGeometry | (settings.FlatOptions & FlatOptionMask);
            try { ExportSheetMetalFile(model, part, wanted, file, options); }
            catch (InvalidOperationException) { throw new InvalidOperationException("SolidWorks couldn't export the flat patterns to one DWG."); }
            var messages = new List<string>();
            if (settings.BendStyling || settings.BendNotes || settings.LabelCombined)
                messages.Add("Laid out by SolidWorks; bend-line styling, notes and labels are added to DXF files only.");
            if (platesLeftOut != null) messages.Add(platesLeftOut);
            return messages;
        }

        // SolidWorks' own flat-pattern export of one flat pattern (`flatPattern` selected, or none for a part with
        // just one).
        private static void ExportFlat(IModelDoc2 model, IPartDoc part, IFeature flatPattern, string file, int options)
        {
            ExportSheetMetalFile(model, part, flatPattern == null ? null : new List<IFeature> { flatPattern }, file, options);
        }

        // SolidWorks' own flat-pattern export: `select` are the flat-pattern features to export (several go in one
        // file, laid out by SolidWorks), or null for a part with just one, which needs none selected.
        //
        // The part is flattened first (its flat patterns unsuppressed), exported, and folded again. When that fails,
        // it's tried again: folded, after a rebuild and a redraw; in a window of its own (a part exported where an
        // assembly has it loaded); after a full rebuild; with the flat pattern selected; then with the part's window
        // brought to the front. The log says which try worked.
        private static void ExportSheetMetalFile(IModelDoc2 model, IPartDoc part, List<IFeature> select, string file, int options)
        {
            List<IFeature> targets = select;
            if (targets == null)
            {
                var only = FlatPatternFeatures(model);
                targets = only.Count == 1 ? only : new List<IFeature>();
            }
            // SolidWorks' first flat-pattern export of a part it has just opened usually fails (after 3 to 15 seconds),
            // whichever way it's tried: flattened first, 102 of 257 in the export log; folded first, 4 of 4 new parts on
            // 2026-12-03. The second try has always worked. The last resort, never yet needed, gives the part a window of
            // its own, rebuilds it in full and selects its flat pattern.
            // When targets are already flattened (unsuppressed by WriteFlat), skip the folded attempt and export directly.
            bool alreadyFlat = targets.Count > 0 && targets.All(target => {
                try { return !target.IsSuppressed(); } catch (COMException) { return false; }
            });
            var tries = new[] { "folded", "with the part flattened", "in a window of its own, rebuilt in full, flat pattern selected" };
            for (int attempt = alreadyFlat ? 1 : 0; attempt < tries.Length; attempt++)
            {
                var flattened = new List<IFeature>();
                if (attempt == 0) { LateCall(model, "EditRebuild3"); LateCall(model, "GraphicsRedraw2"); }
                else if (attempt == 1)
                {
                    foreach (var target in targets)
                    {
                        bool suppressed = false;
                        try { suppressed = target.IsSuppressed(); } catch (COMException) { }
                        if (!suppressed) continue;
                        try
                        {
                            if (target.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                                (int)swInConfigurationOpts_e.swThisConfiguration, null)) flattened.Add(target);
                        }
                        catch (COMException) { }
                    }
                    if (flattened.Count > 0) LateCall(model, "EditRebuild3");
                }
                else
                {
                    EnsureWindow(model);
                    LateCall(model, "ForceRebuild3", false);
                }
                var chosen = select ?? (attempt == 2 ? targets : new List<IFeature>());
                model.ClearSelection2(true);
                try
                {
                    for (int i = 0; i < chosen.Count; i++)
                        if (!chosen[i].Select2(i > 0, -1))
                            throw new InvalidOperationException("SolidWorks couldn't select " + chosen[i].Name + " to export it.");
                    ExportLog.Note("  ExportToDWG2 (options " + options + ")" + (chosen.Count == 0 ? "" : " of " + String.Join(", ", chosen.Select(feature => feature.Name))) +
                        ", " + (attempt == 1 && flattened.Count == 0 ? "already flat" : tries[attempt]));
                    bool ok = false;
                    var before = DocumentTitles();
                    try { ok = part.ExportToDWG2(file, SafePath(model), ExportSheetMetal, true, null, false, false, options, null); }
                    catch (COMException error) { ExportLog.Note("  ExportToDWG2 threw " + error.Message); }
                    ExportLog.Note("  ExportToDWG2 returned " + ok + (ok && !File.Exists(file) ? " but wrote no file" : ""));
                    CloseLeftovers(before);
                    if (ok && File.Exists(file)) return;
                }
                finally
                {
                    model.ClearSelection2(true);
                    foreach (var target in flattened)
                        try
                        {
                            target.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                                (int)swInConfigurationOpts_e.swThisConfiguration, null);
                        }
                        catch (COMException) { }
                    if (flattened.Count > 0) LateCall(model, "EditRebuild3");
                }
            }
            throw new InvalidOperationException("SolidWorks couldn't export the flat pattern" + (select == null || select.Count != 1 ? "" : " " + select[0].Name) + ".");
        }

        // The titles of the documents open in SolidWorks (hidden ones too), with whether each is a drawing.
        private static Dictionary<string, bool> DocumentTitles()
        {
            var titles = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var documents = SolidWorksApp == null ? null : SolidWorksApp.GetDocuments() as object[];
                foreach (var model in (documents ?? new object[0]).OfType<IModelDoc2>())
                    try { titles[model.GetTitle()] = model is IDrawingDoc; } catch (COMException) { }
            }
            catch (COMException) { }
            return titles;
        }

        // SolidWorks' flat-pattern export makes a drawing of its own to write the file from. Should one be left open
        // after the export (as a failed one may leave it), it's closed, unsaved, so drawings don't pile up out of
        // sight over a long export; the log says what was found.
        private static void CloseLeftovers(Dictionary<string, bool> before)
        {
            var after = DocumentTitles();
            var added = after.Where(pair => !before.ContainsKey(pair.Key)).ToList();
            if (added.Count == 0) return;
            ExportLog.Note("  left open by SolidWorks: " + String.Join(", ", added.Select(pair => pair.Key + (pair.Value ? " (drawing)" : ""))));
            foreach (var pair in added.Where(pair => pair.Value))
                try { SolidWorksApp.QuitDoc(pair.Key); ExportLog.Note("  closed " + pair.Key); } catch (COMException) { }
        }

        // Every flat-pattern feature in the part, in tree order (a multibody part has one per sheet-metal body).
        private static List<IFeature> FlatPatternFeatures(IModelDoc2 model)
        {
            var found = new List<IFeature>();
            var names = new HashSet<string>();
            Action<IFeature> visit = null;
            visit = feature => {
                for (; feature != null; feature = (feature.GetNextSubFeature() as IFeature))
                {
                    if (feature.GetTypeName2() == "FlatPattern" && names.Add(feature.Name)) found.Add(feature);
                    visit(feature.GetFirstSubFeature() as IFeature);
                }
            };
            for (var feature = model.FirstFeature() as IFeature; feature != null; feature = feature.GetNextFeature() as IFeature)
            {
                if (feature.GetTypeName2() == "FlatPattern" && names.Add(feature.Name)) found.Add(feature);
                visit(feature.GetFirstSubFeature() as IFeature);
            }
            return found;
        }

        // Returns the fresh flattened IBody2 after a flat pattern is unsuppressed (without calling AccessSelections).
        private static IBody2 FlattenedBodyFor(IModelDoc2 model, IPartDoc part, IFeature flatPattern, string item, IList<BendLine> bends = null)
        {
            var fresh = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (fresh == null || fresh.Length == 0) return null;
            var solids = fresh.OfType<IBody2>().ToList();
            if (solids.Count == 1) return solids[0];
            if (flatPattern != null)
            {
                // 1. Direct FixedFace2 -> GetBody() (no AccessSelections needed when SolidWorks exposes it directly).
                try
                {
                    var def = flatPattern.GetDefinition();
                    var direct = BodyOf(LateGet(def, "FixedFace2") ?? LateGet(def, "FixedFace"));
                    if (direct != null) return direct;
                }
                catch (Exception) { }
                // 2. Match by flat-pattern feature name or cached folded fixed-body name.
                var byFeatureName = solids.FirstOrDefault(b => String.Equals(b.Name, flatPattern.Name, StringComparison.OrdinalIgnoreCase));
                if (byFeatureName != null) return byFeatureName;
                string key = "";
                try { key = FixedBodyKey(model.GetTitle(), ActiveConfiguration(model), flatPattern.Name); } catch (COMException) { }
                string fixedName;
                if (key.Length > 0 && FixedBodyNames.TryGetValue(key, out fixedName) && !String.IsNullOrEmpty(fixedName))
                {
                    var byFixed = solids.FirstOrDefault(b => String.Equals(b.Name, fixedName, StringComparison.OrdinalIgnoreCase));
                    if (byFixed != null) return byFixed;
                }
            }
            // 3. Match by cut-list item name (note: SolidWorks updates cut-list bodies after flattening).
            if (!String.IsNullOrEmpty(item))
            {
                var cutItem = SheetMetalItems(model).FirstOrDefault(c => String.Equals(c.Feature.Name, item, StringComparison.Ordinal));
                if (cutItem != null && cutItem.Bodies != null)
                {
                    var b = cutItem.Bodies.OfType<IBody2>().FirstOrDefault();
                    if (b != null) return b;
                }
            }
            // 4. Spatial match: if we have 3D bend-line coordinates, find the solid body whose bounding box contains its midpoint.
            if (bends != null && bends.Count > 0 && bends[0].HasModelCoords)
            {
                double mx = (bends[0].ModelX1 + bends[0].ModelX2) * 0.5;
                double my = (bends[0].ModelY1 + bends[0].ModelY2) * 0.5;
                double mz = (bends[0].ModelZ1 + bends[0].ModelZ2) * 0.5;
                foreach (var b in solids)
                {
                    try
                    {
                        var box = b.GetBodyBox() as double[];
                        if (box != null && box.Length >= 6 &&
                            mx >= box[0] - 1e-3 && mx <= box[3] + 1e-3 &&
                            my >= box[1] - 1e-3 && my <= box[4] + 1e-3 &&
                            mz >= box[2] - 1e-3 && mz <= box[5] + 1e-3)
                            return b;
                    }
                    catch (COMException) { }
                }
            }
            return null;
        }

        // The flat-pattern feature that flattens one of `bodies`: its fixed face (or edge) is on that body.
        private static IFeature FlatPatternFor(IModelDoc2 model, List<IFeature> flatPatterns, object[] bodies)
        {
            var wanted = new HashSet<string>(bodies.OfType<IBody2>().Select(body => body.Name ?? ""));
            foreach (var feature in flatPatterns)
            {
                string name = FixedBodyName(model, feature);
                if (name != null && wanted.Contains(name)) return feature;
            }
            return null;
        }

        // The name of the body a flat-pattern feature flattens, read once per part, configuration and flat pattern
        // from one scan through its exports (FixedBodyNames, cleared when a scan starts). Reading it can take
        // AccessSelections, which opens the feature for editing; SolidWorks has crashed in that step on weldments
        // during exports, so it's done as seldom as it can be, and never again while the part is flattened.
        private static readonly Dictionary<string, string> FixedBodyNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal static string FixedBodyKey(string title, string config, string featureName)
        {
            if (String.IsNullOrEmpty(title) || String.IsNullOrEmpty(featureName)) return "";
            string baseTitle = title;
            if (baseTitle.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase))
                baseTitle = baseTitle.Substring(0, baseTitle.Length - 7);
            return baseTitle + "|" + (config ?? "") + "|" + featureName;
        }

        private static string FixedBodyName(IModelDoc2 model, IFeature feature)
        {
            string key = "";
            try { key = FixedBodyKey(model.GetTitle(), ActiveConfiguration(model), feature.Name); } catch (COMException) { }
            string name;
            if (key.Length > 0 && FixedBodyNames.TryGetValue(key, out name)) return name;
            ExportLog.Note("    reading which body " + feature.Name + " flattens");
            var body = FixedBody(model, feature);
            name = body == null ? null : body.Name;
            if (key.Length > 0) FixedBodyNames[key] = name;
            return name;
        }

        private static IBody2 FixedBody(IModelDoc2 model, IFeature feature)
        {
            object definition = null;
            try { definition = feature.GetDefinition(); } catch (COMException) { }
            if (definition == null) return null;
            var body = BodyOf(LateGet(definition, "FixedFace2") ?? LateGet(definition, "FixedFace"));
            if (body != null) return body;
            // Some versions only hand out the fixed face while the feature's selections are open.
            if (!(LateCall(definition, "AccessSelections", model, null) is bool)) return null;
            try { return BodyOf(LateGet(definition, "FixedFace2") ?? LateGet(definition, "FixedFace")); }
            finally { LateCall(definition, "ReleaseSelectionAccess"); }
        }

        private static IBody2 BodyOf(object entity)
        {
            try
            {
                var face = entity as IFace2;
                if (face != null) return face.GetBody() as IBody2;
                var edge = entity as IEdge;
                if (edge != null) return edge.GetBody() as IBody2;
                var vertex = entity as IVertex;
                var edges = vertex == null ? null : vertex.GetEdges() as object[];
                var first = edges == null ? null : edges.OfType<IEdge>().FirstOrDefault();
                return first == null ? null : first.GetBody() as IBody2;
            }
            catch (COMException) { return null; }
        }

        // A property read late bound, so a SolidWorks version without it gives null instead of failing to load.
        private static object LateGet(object target, string property)
        {
            if (target == null) return null;
            try { return target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, null); }
            catch (Exception) { return null; }
        }

        private static object LateCall(object target, string method, params object[] arguments)
        {
            if (target == null) return null;
            try { return target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, arguments); }
            catch (Exception) { return null; }
        }

        private static double LateDouble(object target, string property)
        {
            var value = LateGet(target, property);
            return value is double ? (double)value : Double.NaN;
        }
    }
}
