using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RRay.Export
{
    // Flat-pattern drawings: a new drawing (SLDDRW) from SolidWorks' default drawing template, with a part's flat
    // pattern at 1:1 on a sheet sized to fit; one drawing per flat pattern, or every flat pattern of a part on one
    // sheet, side by side. The drawing refers to the part, so it updates with it like any drawing.
    //
    // The drawing calls are made late bound (by name), so a SolidWorks version without one gives a clear message
    // instead of stopping the add-in from loading.
    public sealed partial class AddIn
    {
        // Space around the flat patterns on the sheet, and between them, in meters.
        private const double DrawingMargin = 0.02;

        private static void LateSet(object target, string property, object value)
        {
            target.GetType().InvokeMember(property, BindingFlags.SetProperty, null, target, new[] { value });
        }

        // Writes the drawing for `items` (cut-list item names; "" for a part with one flat pattern) of the part.
        private List<string> WriteFlatDrawing(IModelDoc2 model, Row row, IList<string> items, string file)
        {
            var messages = new List<string>();
            if (row.Virtual || String.IsNullOrEmpty(row.Path) || !File.Exists(row.Path))
                throw new InvalidOperationException("A flat-pattern drawing needs " + row.Title + " saved in its own file.");
            int? templateSetting = Constant("swUserPreferenceStringValue_e", new[] { "swDefaultTemplateDrawing" }, new[] { "Default", "Template", "Drawing" });
            string template = templateSetting == null ? null : app.GetUserPreferenceStringValue(templateSetting.Value);
            if (String.IsNullOrEmpty(template) || !File.Exists(template))
                throw new InvalidOperationException("A flat-pattern drawing needs SolidWorks' default drawing template, and none is set. " +
                    "Choose one in Tools > Options > System Options > Default Templates.");
            var part = model as IPartDoc;
            if (part == null) throw new InvalidOperationException(row.Title + " isn't a part, so it has no flat pattern.");

            // A user-defined sheet to start with; it's sized to the flat patterns once they're placed. The drawing is
            // made out of sight first, as that's quicker; if SolidWorks won't put a flat pattern on a hidden drawing,
            // it's made again in a window of its own.
            int userDefined = Constant("swDwgPaperSizes_e", new[] { "swDwgPapersUserDefined" }, new string[0]) ?? 12;
            var tried = new List<string>();
            foreach (bool hidden in new[] { true, false })
            {
                var attempt = TryFlatDrawing(model, part, row, items, file, template, userDefined, hidden, tried);
                if (attempt != null) { messages.AddRange(attempt); return messages; }
            }
            throw new InvalidOperationException("SolidWorks couldn't put " + row.Title + "'s flat pattern on a drawing (configuration " +
                row.Configuration + ")" + (tried.Count > 0 ? ": " + String.Join("; ", tried.Distinct()) : "") + ".");
        }

        // One try at the drawing: returns its notes, or null (with what went wrong in `tried`) when no flat-pattern
        // view could be made, so it can be tried again another way. Other problems stop the export of this file.
        private List<string> TryFlatDrawing(IModelDoc2 model, IPartDoc part, Row row, IList<string> items, string file, string template,
            int userDefined, bool hidden, List<string> tried)
        {
            var messages = new List<string>();
            bool shown = app.GetDocumentVisible((int)swDocumentTypes_e.swDocDRAWING);
            if (hidden) app.DocumentVisible(false, (int)swDocumentTypes_e.swDocDRAWING);
            IModelDoc2 drawing;
            try { drawing = app.NewDocument(template, userDefined, 1.0, 1.0) as IModelDoc2; }
            finally { if (hidden) app.DocumentVisible(shown, (int)swDocumentTypes_e.swDocDRAWING); }
            if (drawing == null && userDefined != 0)
            {
                // Some templates won't take a user-defined size; the template's own size is used, and resized later.
                if (hidden) app.DocumentVisible(false, (int)swDocumentTypes_e.swDocDRAWING);
                try { drawing = app.NewDocument(template, 0, 0, 0) as IModelDoc2; }
                finally { if (hidden) app.DocumentVisible(shown, (int)swDocumentTypes_e.swDocDRAWING); }
            }
            if (drawing == null) throw new InvalidOperationException("SolidWorks couldn't make a new drawing from " + Path.GetFileName(template) + ".");
            string title = drawing.GetTitle();
            bool saved = false;
            try
            {
                if (!hidden)
                {
                    int activation = 0;
                    try { app.ActivateDoc3(title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                    catch (Exception) { }
                }
                var views = new List<object>();
                var flatPatterns = FlatPatternFeatures(model);
                foreach (var item in items.DefaultIfEmpty(""))
                {
                    // SolidWorks makes a flat-pattern view of the body selected in the part, as when Select Bodies is
                    // used by hand; a part with more than one body (multibody sheet metal, a weldment with sheet-metal
                    // bodies) gives no view without one. The body is this cut-list item's, or the flat pattern's.
                    var body = item.Length > 0 ? FindBody(model, part, item) : null;
                    if (body == null && flatPatterns.Count > 0) body = FixedBody(model, flatPatterns[0]);
                    if (body == null && item.Length > 0)
                        throw new InvalidOperationException("Couldn't find the body of " + item + " in " + row.Title + ". Click Refresh.");
                    // A plate (Plates.cs) has no flat pattern: it's drawn looking straight at its face instead.
                    var plate = item.Length > 0 ? PlateFor(model, part, item) : null;
                    string where = hidden ? "hidden drawing" : "drawing in a window";
                    var view = plate != null ? PlateView(drawing, model, body, plate, row, tried, where)
                        : FlatPatternView(drawing, model, body, row, tried, where);
                    if (view == null) return null;
                    // 1:1, whatever the sheet's scale.
                    try { LateSet(view, "UseSheetScale", 0); } catch (Exception) { }
                    try { LateSet(view, "ScaleDecimal", 1.0); }
                    catch (Exception) { messages.Add("SolidWorks wouldn't set the view to 1:1; check its scale."); }
                    views.Add(view);
                }
                try { LateCall(drawing, "ForceRebuild3", false); } catch (Exception) { }

                // Side by side, in rows, without overlapping; then the sheet is sized around them.
                var outlines = views.Select(view => LateCall(view, "GetOutline") as double[]).ToList();
                if (outlines.All(outline => outline != null && outline.Length >= 4))
                {
                    var boxes = outlines.Select(outline => new[] { outline[0], outline[1], outline[2], outline[3] }).ToList();
                    var offsets = DxfBendLines.Layout(boxes, DrawingMargin, 0);
                    for (int i = 0; i < views.Count; i++) Move(views[i], offsets[i][0], offsets[i][1]);
                    double minX = boxes.Select((box, i) => box[0] + offsets[i][0]).Min(), minY = boxes.Select((box, i) => box[1] + offsets[i][1]).Min();
                    double maxX = boxes.Select((box, i) => box[2] + offsets[i][0]).Max(), maxY = boxes.Select((box, i) => box[3] + offsets[i][1]).Max();
                    for (int i = 0; i < views.Count; i++) Move(views[i], DrawingMargin - minX, DrawingMargin - minY);
                    double width = Math.Max(maxX - minX + 2 * DrawingMargin, 0.2794), height = Math.Max(maxY - minY + 2 * DrawingMargin, 0.2159);
                    var sheet = LateCall(drawing, "GetCurrentSheet");
                    var resized = LateCall(sheet, "SetSize", userDefined, width, height);
                    if (!(resized is bool) || !(bool)resized)
                        messages.Add("SolidWorks wouldn't size the sheet to the flat pattern" + (views.Count > 1 ? "s" : "") + ", so the template's sheet size was kept.");
                }
                else messages.Add("SolidWorks didn't say how big the view" + (views.Count > 1 ? "s are, so they weren't" : " is, so it wasn't") + " laid out on the sheet.");

                // Saved as a DWG (a part's flat patterns in one file): the drawing's own lines only, without the
                // template's border and title block. The views are at 1:1, so the file is full size.
                bool export = !file.EndsWith(".slddrw", StringComparison.OrdinalIgnoreCase);
                if (export)
                    try { LateSet(LateCall(drawing, "GetCurrentSheet"), "SheetFormatVisible", false); }
                    catch (Exception) { messages.Add("SolidWorks wouldn't hide the sheet's border and title block, so they're in the file too."); }
                ExportLog.Note("  saving " + Path.GetFileName(file) + " from a drawing of " + views.Count + " flat pattern" + (views.Count == 1 ? "" : "s"));
                int errors = 0, warnings = 0;
                bool ok = drawing.Extension.SaveAs(file, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref errors, ref warnings);
                if (!ok || errors != 0 || !File.Exists(file))
                    throw new InvalidOperationException("SolidWorks couldn't save the flat-pattern drawing " + Path.GetFileName(file) + SaveError(errors) + ".");
                saved = !export;
            }
            finally
            {
                // Closed whether or not it was saved; an unsaved one (and one only exported to DWG) is discarded.
                try
                {
                    string name = saved ? drawing.GetTitle() : title;
                    if (saved) app.CloseDoc(name); else app.QuitDoc(name);
                }
                catch (Exception) { }
                try { model.ClearSelection2(true); } catch (Exception) { }
                int activation = 0;
                try { app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                catch (Exception) { }
            }
            return messages;
        }

        // A flat-pattern view of the part, made with the newest of SolidWorks' calls that this version has, or else
        // the part's "*Flat pattern" named view. The older calls return true or false, so the view they made is found
        // on the sheet. What each call did goes in `tried`, for the message when none works.
        // The configuration is given as "" (the part's active one, which the export has switched to) first, as SolidWorks
        // documents it for a selected body, then by name.
        private static object FlatPatternView(IModelDoc2 drawing, IModelDoc2 model, IBody2 body, Row row, List<string> tried, string where)
        {
            var attempts = new[] {
                new { Name = "CreateFlatPatternViewFromModelView3", Arguments = new object[] { row.Path, "", 0.1, 0.1, 0.0, false, false } },
                new { Name = "CreateFlatPatternViewFromModelView3", Arguments = new object[] { row.Path, row.Configuration, 0.1, 0.1, 0.0, false, false } },
                new { Name = "CreateFlatPatternViewFromModelView2", Arguments = new object[] { row.Path, "", 0.1, 0.1, 0.0, false } },
                new { Name = "CreateFlatPatternViewFromModelView", Arguments = new object[] { row.Path, "", 0.1, 0.1, 0.0 } },
                new { Name = "CreateDrawViewFromModelView3", Arguments = new object[] { row.Path, "*Flat pattern", 0.1, 0.1, 0.0 } }
            };
            foreach (var attempt in attempts)
            {
                // The body is selected again before each call, as a call that fails can clear the selection.
                if (body != null)
                {
                    bool selected = false;
                    try { model.ClearSelection2(true); selected = body.Select2(false, null); } catch (Exception) { }
                    if (!selected) { tried.Add("the body " + body.Name + " couldn't be selected in the part"); return null; }
                }
                int before = SheetViews(drawing).Count;
                object result;
                try { result = ((object)drawing).GetType().InvokeMember(attempt.Name, BindingFlags.InvokeMethod, null, drawing, attempt.Arguments); }
                catch (TargetInvocationException error)
                {
                    tried.Add(attempt.Name + " on a " + where + " failed (" + (error.InnerException ?? error).Message + ")");
                    continue;
                }
                catch (Exception error)
                {
                    tried.Add(attempt.Name + " isn't available (" + error.Message + ")");
                    continue;
                }
                if (result != null && !(result is bool))
                {
                    if (attempt.Name == "CreateDrawViewFromModelView3")
                        try { LateSet(result, "ReferencedConfiguration", row.Configuration); } catch (Exception) { }
                    return result;
                }
                // true from the older calls: the new view is the last one on the sheet.
                var views = SheetViews(drawing);
                if (result is bool && (bool)result && views.Count > before) return views[views.Count - 1];
                tried.Add(attempt.Name + (attempt.Arguments[1] as string == "" ? "" : " (" + attempt.Arguments[1] + ")") + " on a " + where +
                    (body == null ? "" : " with " + body.Name + " selected") + " returned " + (result == null ? "nothing" : result.ToString().ToLowerInvariant()));
            }
            return null;
        }

        // A plate's view: a view "relative to the model", with the plate's face as Front and one of its sides as Right
        // (an end, so its long side runs across the sheet), showing that body only. The two faces are selected in the
        // part first, as SolidWorks asks.
        private object PlateView(IModelDoc2 drawing, IModelDoc2 model, IBody2 body, PlateInfo plate, Row row, List<string> tried, string where)
        {
            object side = null;
            double best = -1;
            foreach (var face in LateCall(body, "GetFaces") as object[] ?? new object[0])
            {
                var surface = LateCall(face, "GetSurface");
                var isPlane = LateCall(surface, "IsPlane");
                var parameters = LateGet(surface, "PlaneParams") as double[];
                if (!(isPlane is bool) || !(bool)isPlane || parameters == null || parameters.Length < 3) continue;
                var normal = Unit(new[] { parameters[0], parameters[1], parameters[2] });
                if (normal == null || Math.Abs(Dot(normal, plate.Normal)) > 1e-6) continue;
                double along = Math.Abs(Dot(normal, plate.XAxis));
                if (along > best) { best = along; side = face; }
            }
            if (side == null) { tried.Add("the plate " + body.Name + " has no flat side to set the view's Right by"); return null; }
            int front = Constant("swRelativeViewCreationDirection_e", new[] { "swRelativeViewCreationDirection_FRONT" }, new string[0]) ?? 1;
            int right = Constant("swRelativeViewCreationDirection_e", new[] { "swRelativeViewCreationDirection_RIGHT" }, new string[0]) ?? 4;
            model.ClearSelection2(true);
            try
            {
                var manager = LateGet(model, "SelectionManager");
                var first = LateCall(manager, "CreateSelectData");
                var second = LateCall(manager, "CreateSelectData");
                try { LateSet(first, "Mark", 1); LateSet(second, "Mark", 2); } catch (Exception) { }
                bool selected = false;
                try
                {
                    selected = ((IEntity)plate.Face).Select4(false, first as SelectData) && ((IEntity)side).Select4(true, second as SelectData);
                }
                catch (Exception) { }
                if (!selected) { tried.Add("the faces of the plate " + body.Name + " couldn't be selected"); return null; }
                object view = null;
                try
                {
                    view = ((object)drawing).GetType().InvokeMember("CreateRelativeView", BindingFlags.InvokeMethod, null, drawing,
                        new object[] { row.Path, 0.1, 0.1, front, right });
                }
                catch (TargetInvocationException error) { tried.Add("CreateRelativeView on a " + where + " failed (" + (error.InnerException ?? error).Message + ")"); return null; }
                catch (Exception error) { tried.Add("CreateRelativeView isn't available (" + error.Message + ")"); return null; }
                if (view == null) { tried.Add("CreateRelativeView of the plate " + body.Name + " on a " + where + " returned nothing"); return null; }
                // Only the plate's body. SolidWorks takes the bodies as an array of dispatch wrappers from .NET, as its
                // own "Set Body for View" example does; a plain array of bodies is ignored, and the view keeps them all.
                ExportLog.Note("  plate view of " + body.Name + (ShowOnly(view, body) ? ", showing that body only" : ", but SolidWorks wouldn't show that body alone"));
                return view;
            }
            finally { model.ClearSelection2(true); }
        }

        // Shows only `body` in the view; true when the view then has just that one body.
        private static bool ShowOnly(object view, IBody2 body)
        {
            var wrappers = new[] { new System.Runtime.InteropServices.DispatchWrapper(body) };
            try
            {
                var typed = view as IView;
                if (typed != null) typed.Bodies = wrappers;
                else LateSet(view, "Bodies", wrappers);
            }
            catch (Exception) { return false; }
            var count = LateCall(view, "GetBodiesCount");
            return !(count is int) || (int)count == 1;
        }

        // The views on the drawing's current sheet (not the sheet itself), in order.
        private static List<object> SheetViews(IModelDoc2 drawing)
        {
            var views = new List<object>();
            var view = LateCall(drawing, "GetFirstView");
            for (view = LateCall(view, "GetNextView"); view != null && views.Count < 1000; view = LateCall(view, "GetNextView")) views.Add(view);
            return views;
        }

        private static void Move(object view, double dx, double dy)
        {
            if (dx == 0 && dy == 0) return;
            var position = LateGet(view, "Position") as double[];
            if (position == null || position.Length < 2) return;
            try { LateSet(view, "Position", new[] { position[0] + dx, position[1] + dy }); } catch (Exception) { }
        }
    }
}
