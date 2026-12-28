using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RRay.Export
{
    // 2D orthographic drawings for 3D parts and assemblies: a temporary drawing (never saved as SLDDRW) from
    // SolidWorks' default drawing template, with a 1:1 Top view and all of its respective projected views
    // (Front, Back, Left, Right, and Bottom) aligned without overlapping, border/title block hidden, exported
    // to DXF or DWG.
    public sealed partial class AddIn
    {
        private List<string> WriteModelViews(IModelDoc2 model, Row row, string file)
        {
            var messages = new List<string>();
            if (row.Virtual || String.IsNullOrEmpty(row.Path) || !File.Exists(row.Path))
                throw new InvalidOperationException("Exporting 2D views needs " + row.Title + " saved in its own file.");
            int? templateSetting = Constant("swUserPreferenceStringValue_e", new[] { "swDefaultTemplateDrawing" }, new[] { "Default", "Template", "Drawing" });
            string template = templateSetting == null ? null : app.GetUserPreferenceStringValue(templateSetting.Value);
            if (String.IsNullOrEmpty(template) || !File.Exists(template))
                throw new InvalidOperationException("Exporting 2D views needs SolidWorks' default drawing template, and none is set. " +
                    "Choose one in Tools > Options > System Options > Default Templates.");

            int userDefined = Constant("swDwgPaperSizes_e", new[] { "swDwgPapersUserDefined" }, new string[0]) ?? 12;
            var tried = new List<string>();
            foreach (bool hidden in new[] { true, false })
            {
                var attempt = TryModelViews(model, row, file, template, userDefined, hidden, tried);
                if (attempt != null) { messages.AddRange(attempt); return messages; }
            }
            throw new InvalidOperationException("SolidWorks couldn't put " + row.Title + "'s 2D views on a drawing (configuration " +
                row.Configuration + ")" + (tried.Count > 0 ? ": " + String.Join("; ", tried.Distinct()) : "") + ".");
        }

        private List<string> TryModelViews(IModelDoc2 model, Row row, string file, string template,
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
                if (hidden) app.DocumentVisible(false, (int)swDocumentTypes_e.swDocDRAWING);
                try { drawing = app.NewDocument(template, 0, 0, 0) as IModelDoc2; }
                finally { if (hidden) app.DocumentVisible(shown, (int)swDocumentTypes_e.swDocDRAWING); }
            }
            if (drawing == null) throw new InvalidOperationException("SolidWorks couldn't make a new drawing from " + Path.GetFileName(template) + ".");
            string title = drawing.GetTitle();
            string where = hidden ? "hidden drawing" : "drawing in a window";
            IModelView activeView = null;
            bool hadGraphics = false;
            try
            {
                if (!hidden)
                {
                    int activation = 0;
                    try { app.ActivateDoc3(title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                    catch (Exception) { }
                }
                try
                {
                    activeView = drawing.ActiveView as IModelView;
                    if (activeView != null)
                    {
                        hadGraphics = activeView.EnableGraphicsUpdate;
                        if (hadGraphics) activeView.EnableGraphicsUpdate = false;
                    }
                }
                catch (Exception) { }

                // Base view: *Top at 1:1.
                var topView = CreateNamedModelView(drawing, row, "*Top", 0.5, 0.5, tried, where);
                if (topView == null) return null;
                SetViewScaleOneToOne(topView, messages);
                try { LateCall(drawing, "ForceRebuild3", false); } catch (Exception) { }

                var topOutline = LateCall(topView, "GetOutline") as double[];
                var topPos = LateGet(topView, "Position") as double[];
                double tcx = topPos != null && topPos.Length >= 2 ? topPos[0] : 0.5;
                double tcy = topPos != null && topPos.Length >= 2 ? topPos[1] : 0.5;
                double tw = topOutline != null && topOutline.Length >= 4 ? Math.Max(topOutline[2] - topOutline[0], 0.02) : 0.15;
                double th = topOutline != null && topOutline.Length >= 4 ? Math.Max(topOutline[3] - topOutline[1], 0.02) : 0.15;

                // Project Front (below), Back (above), Left, Right from Top, and Bottom from Front.
                var frontView = ProjectOrthographicView(drawing, topView, tcx, tcy - th - DrawingMargin, tried, where);
                var backView = ProjectOrthographicView(drawing, topView, tcx, tcy + th + DrawingMargin, tried, where);
                var leftView = ProjectOrthographicView(drawing, topView, tcx - tw - DrawingMargin, tcy, tried, where);
                var rightView = ProjectOrthographicView(drawing, topView, tcx + tw + DrawingMargin, tcy, tried, where);
                var bottomView = frontView != null
                    ? ProjectOrthographicView(drawing, frontView, tcx, tcy - 2 * (th + DrawingMargin), tried, where)
                    : null;

                var views = new List<object> { topView };
                foreach (var projected in new[] { frontView, backView, leftView, rightView, bottomView })
                {
                    if (projected == null) continue;
                    SetViewScaleOneToOne(projected, messages);
                    views.Add(projected);
                }
                try { LateCall(drawing, "ForceRebuild3", false); } catch (Exception) { }

                // Adjust each projected view along its projection axis and update its cached outline arithmetically
                // (avoids a redundant third ForceRebuild3 after moving views).
                var viewOutlines = views.Select(view => {
                    var o = LateCall(view, "GetOutline") as double[];
                    return o != null && o.Length >= 4 ? new[] { o[0], o[1], o[2], o[3] } : null;
                }).ToList();
                Func<object, double[]> getOutline = view => {
                    int idx = views.IndexOf(view);
                    return idx >= 0 ? viewOutlines[idx] : null;
                };
                Action<object, double, double> moveAndShift = (view, dx, dy) => {
                    Move(view, dx, dy);
                    var o = getOutline(view);
                    if (o != null) { o[0] += dx; o[1] += dy; o[2] += dx; o[3] += dy; }
                };

                topOutline = getOutline(topView);
                if (topOutline != null)
                {
                    if (frontView != null)
                    {
                        var o = getOutline(frontView);
                        if (o != null) moveAndShift(frontView, 0, (topOutline[1] - DrawingMargin) - o[3]);
                    }
                    if (backView != null)
                    {
                        var o = getOutline(backView);
                        if (o != null) moveAndShift(backView, 0, (topOutline[3] + DrawingMargin) - o[1]);
                    }
                    if (leftView != null)
                    {
                        var o = getOutline(leftView);
                        if (o != null) moveAndShift(leftView, (topOutline[0] - DrawingMargin) - o[2], 0);
                    }
                    if (rightView != null)
                    {
                        var o = getOutline(rightView);
                        if (o != null) moveAndShift(rightView, (topOutline[2] + DrawingMargin) - o[0], 0);
                    }
                    if (bottomView != null && frontView != null)
                    {
                        var fo = getOutline(frontView);
                        var bo = getOutline(bottomView);
                        if (fo != null && bo != null) moveAndShift(bottomView, 0, (fo[1] - DrawingMargin) - bo[3]);
                    }
                }

                // Shift all views into positive sheet coordinates and size the sheet around them.
                if (viewOutlines.All(outline => outline != null))
                {
                    double minX = viewOutlines.Min(o => o[0]), minY = viewOutlines.Min(o => o[1]);
                    double maxX = viewOutlines.Max(o => o[2]), maxY = viewOutlines.Max(o => o[3]);
                    foreach (var view in views) moveAndShift(view, DrawingMargin - minX, DrawingMargin - minY);
                    double width = Math.Max(maxX - minX + 2 * DrawingMargin, 0.2794);
                    double height = Math.Max(maxY - minY + 2 * DrawingMargin, 0.2159);
                    var sheet = LateCall(drawing, "GetCurrentSheet");
                    var resized = LateCall(sheet, "SetSize", userDefined, width, height);
                    if (!(resized is bool) || !(bool)resized)
                        messages.Add("SolidWorks wouldn't size the sheet to the 2D views, so the template's sheet size was kept.");
                }
                else messages.Add("SolidWorks didn't say how big the 2D views are, so they weren't laid out on the sheet.");

                try { LateSet(LateCall(drawing, "GetCurrentSheet"), "SheetFormatVisible", false); }
                catch (Exception) { messages.Add("SolidWorks wouldn't hide the sheet's border and title block, so they're in the file too."); }

                ExportLog.Note("  saving " + Path.GetFileName(file) + " from a drawing of " + views.Count + " 2D view" + (views.Count == 1 ? "" : "s"));
                int errors = 0, warnings = 0;
                bool ok = drawing.Extension.SaveAs(file, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref errors, ref warnings);
                if (!ok || errors != 0 || !File.Exists(file))
                    throw new InvalidOperationException("SolidWorks couldn't save the 2D views " + Path.GetFileName(file) + SaveError(errors) + ".");
            }
            finally
            {
                if (activeView != null && hadGraphics)
                    try { activeView.EnableGraphicsUpdate = true; } catch (Exception) { }
                try { app.QuitDoc(title); } catch (Exception) { }
                try { model.ClearSelection2(true); } catch (Exception) { }
                int activation = 0;
                try { app.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activation); }
                catch (Exception) { }
            }
            return messages;
        }

        private static object CreateNamedModelView(IModelDoc2 drawing, Row row, string viewName, double x, double y, List<string> tried, string where)
        {
            int before = SheetViews(drawing).Count;
            object result;
            try
            {
                result = ((object)drawing).GetType().InvokeMember("CreateDrawViewFromModelView3", BindingFlags.InvokeMethod,
                    null, drawing, new object[] { row.Path, viewName, x, y, 0.0 });
            }
            catch (TargetInvocationException error)
            {
                tried.Add("CreateDrawViewFromModelView3 (" + viewName + ") on a " + where + " failed (" + (error.InnerException ?? error).Message + ")");
                return null;
            }
            catch (Exception error)
            {
                tried.Add("CreateDrawViewFromModelView3 isn't available (" + error.Message + ")");
                return null;
            }
            if (result != null && !(result is bool))
            {
                if (!String.IsNullOrEmpty(row.Configuration))
                    try { LateSet(result, "ReferencedConfiguration", row.Configuration); } catch (Exception) { }
                return result;
            }
            var views = SheetViews(drawing);
            if (result is bool && (bool)result && views.Count > before)
            {
                var created = views[views.Count - 1];
                if (!String.IsNullOrEmpty(row.Configuration))
                    try { LateSet(created, "ReferencedConfiguration", row.Configuration); } catch (Exception) { }
                return created;
            }
            tried.Add("CreateDrawViewFromModelView3 (" + viewName + ") on a " + where + " returned " + (result == null ? "nothing" : result.ToString().ToLowerInvariant()));
            return null;
        }

        private static object ProjectOrthographicView(IModelDoc2 drawing, object parentView, double x, double y, List<string> tried, string where)
        {
            string parentName = LateGet(parentView, "Name") as string ?? LateCall(parentView, "GetName2") as string;
            if (String.IsNullOrEmpty(parentName))
            {
                tried.Add("couldn't read the parent view's name to project from");
                return null;
            }
            try { drawing.ClearSelection2(true); } catch (Exception) { }
            bool selected = false;
            try { selected = drawing.Extension.SelectByID2(parentName, "DRAWINGVIEW", 0, 0, 0, false, 0, null, 0); }
            catch (Exception) { }
            if (!selected)
            {
                tried.Add("couldn't select " + parentName + " on a " + where + " to project views");
                return null;
            }
            int before = SheetViews(drawing).Count;
            object result;
            try
            {
                result = ((object)drawing).GetType().InvokeMember("CreateUnfoldedViewAt3", BindingFlags.InvokeMethod,
                    null, drawing, new object[] { x, y, 0.0, false });
            }
            catch (TargetInvocationException error)
            {
                tried.Add("CreateUnfoldedViewAt3 on a " + where + " failed (" + (error.InnerException ?? error).Message + ")");
                return null;
            }
            catch (Exception error)
            {
                tried.Add("CreateUnfoldedViewAt3 isn't available (" + error.Message + ")");
                return null;
            }
            if (result != null && !(result is bool)) return result;
            var views = SheetViews(drawing);
            if (result is bool && (bool)result && views.Count > before) return views[views.Count - 1];
            tried.Add("CreateUnfoldedViewAt3 on a " + where + " returned " + (result == null ? "nothing" : result.ToString().ToLowerInvariant()));
            return null;
        }

        private static void SetViewScaleOneToOne(object view, List<string> messages)
        {
            try { LateSet(view, "UseSheetScale", 0); } catch (Exception) { }
            try { LateSet(view, "ScaleDecimal", 1.0); }
            catch (Exception) { messages.Add("SolidWorks wouldn't set a 2D view to 1:1; check its scale."); }
        }
    }
}
