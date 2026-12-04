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

namespace AutoExport
{
    // Bend lines and notes: reading a flat pattern's bend lines, and the angle and radius of the bend each belongs to.
    public sealed partial class AddIn
    {
        // Each bend line of a flat pattern (from its Bend-Lines sketch), with its direction, and the angle and radius
        // of the bend it belongs to. The flat pattern is unsuppressed (the part flattened) while it's read, then put
        // back. `problem` says what couldn't be read.
        //
        // The angle and radius come from the bend features under the flat pattern or, when those give nothing (as in
        // multibody parts), from the bend features of the features that made the bends (PartBends). When every bend of
        // the body is alike, every line gets that angle and radius; otherwise each line goes to the bend whose faces
        // hold it. (Reading each bend's own lines, FlatPatternSketchSegments and AccessSelections, gave nothing usable
        // on real parts and rolled the part back per bend, so it isn't done.)
        private static List<BendLine> ReadBends(IModelDoc2 model, IFeature flatPattern, bool angles, out string problem)
        {
            problem = null;
            var bends = new List<BendLine>();
            if (flatPattern == null) { problem = "No bend notes: the part has no flat pattern."; return bends; }
            bool suppressed = false;
            try { suppressed = flatPattern.IsSuppressed(); } catch (COMException) { }
            try
            {
                ExportLog.Note("    flat pattern " + (suppressed ? "suppressed; unsuppressing it" : "already unsuppressed"));
                if (suppressed)
                {
                    flatPattern.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                        (int)swInConfigurationOpts_e.swThisConfiguration, null);
                    LateCall(model, "EditRebuild3");
                }
                var infos = new List<BendInfo>();
                for (var sub = angles ? flatPattern.GetFirstSubFeature() as IFeature : null; sub != null; sub = sub.GetNextSubFeature() as IFeature)
                {
                    string type = sub.GetTypeName2();
                    if (type != "UiBend" && type != "OneBend" && type != "SketchBend") continue;
                    object data = null;
                    try { data = sub.GetDefinition(); } catch (COMException) { }
                    double angle = LateDouble(data, "BendAngle"), radius = LateDouble(data, "BendRadius");
                    if (Double.IsNaN(angle) && Double.IsNaN(radius)) continue;
                    infos.Add(new BendInfo { Name = sub.Name ?? "", Angle = Degrees(angle), Radius = radius, Feature = sub });
                }
                string partNote = null;
                if (angles && !infos.Any(info => !Double.IsNaN(info.Angle) && !Double.IsNaN(info.Radius)))
                {
                    ExportLog.Note("    reading the part's bends");
                    infos = PartBends(model, flatPattern, out partNote);
                }
                ExportLog.Note("    " + infos.Count + " bends with angles; reading the bend-lines sketch");

                bool readable = infos.Count > 0 && infos.All(info => !Double.IsNaN(info.Angle) && !Double.IsNaN(info.Radius));
                var alike = readable && infos.Select(info => Math.Round(info.Angle, 3) + "|" + Math.Round(info.Radius, 7)).Distinct().Count() == 1
                    ? infos[0] : null;
                List<double[]> boxes = null;
                int unknown = 0;
                for (var sub = flatPattern.GetFirstSubFeature() as IFeature; sub != null; sub = sub.GetNextSubFeature() as IFeature)
                {
                    if (sub.GetTypeName2() != "ProfileFeature" || !(sub.Name ?? "").StartsWith("Bend-Lines", StringComparison.OrdinalIgnoreCase)) continue;
                    var sketch = sub.GetSpecificFeature2() as ISketch;
                    var segments = sketch == null ? null : sketch.GetSketchSegments() as object[];
                    if (segments == null) continue;
                    int number = 0;
                    foreach (var line in segments.OfType<ISketchLine>())
                    {
                        var bend = BendFrom(line, sub.Name + "#" + (++number));
                        if (bend == null) continue;
                        if (alike != null) { bend.Angle = alike.Angle; bend.Radius = alike.Radius; }
                        else if (infos.Count > 0)
                        {
                            // Where the line lies in the flattened part: inside the faces of one bend.
                            if (boxes == null) boxes = infos.Select(info => Union(info.Feature == null ? info.Boxes : BendBoxes(info.Feature))).ToList();
                            var middle = ToModel(sketch, (bend.X1 + bend.X2) / 2, (bend.Y1 + bend.Y2) / 2);
                            int index = middle == null ? -1 : BendAt(boxes, middle, 1e-4);
                            if (index >= 0) { bend.Angle = infos[index].Angle; bend.Radius = infos[index].Radius; bend.Bend = infos[index].Name; }
                            else unknown++;
                        }
                        else unknown++;
                        bends.Add(bend);
                    }
                }
                if (bends.Count == 0) problem = "No bend notes: SolidWorks didn't report this flat pattern's bend lines.";
                else if (unknown > 0 && angles)
                {
                    string why = infos.Count == 0 ? "SolidWorks gave no bend's angle and radius" + (partNote == null ? "" : " (" + partNote + ")")
                        : "this body's " + infos.Count + " bends differ in angle or radius, and " +
                          (MathUtility == null ? "SolidWorks' math tools weren't available" :
                           boxes != null && boxes.All(box => box == null) ? "SolidWorks gave no faces for them" : "their lines didn't fall inside one bend's faces") +
                          " to tell which bend each line is";
                    problem = (unknown == bends.Count ? "Bend notes have" : unknown + " of the " + bends.Count + " bend notes have") + " the direction only: " + why + ".";
                }
            }
            catch (Exception error)
            {
                problem = "No bend notes: " + error.Message;
                bends.Clear();
            }
            finally
            {
                if (suppressed)
                    try
                    {
                        ExportLog.Note("    suppressing the flat pattern again");
                        flatPattern.SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                            (int)swInConfigurationOpts_e.swThisConfiguration, null);
                        LateCall(model, "EditRebuild3");
                    }
                    catch (Exception) { }
            }
            return bends;
        }

        // SolidWorks reports angles in radians.
        private static double Degrees(double angle)
        {
            return !Double.IsNaN(angle) && Math.Abs(angle) <= 2 * Math.PI + 1e-9 ? Math.Abs(angle) * 180 / Math.PI : Math.Abs(angle);
        }

        // One box around all of a bend's face boxes, or null.
        private static double[] Union(List<double[]> boxes)
        {
            if (boxes == null || boxes.Count == 0) return null;
            return new[] {
                boxes.Min(box => Math.Min(box[0], box[3])), boxes.Min(box => Math.Min(box[1], box[4])), boxes.Min(box => Math.Min(box[2], box[5])),
                boxes.Max(box => Math.Max(box[0], box[3])), boxes.Max(box => Math.Max(box[1], box[4])), boxes.Max(box => Math.Max(box[2], box[5])) };
        }

        // SolidWorks' IMathUtility (read late bound), set when the add-in connects.
        private static object MathUtility;

        // One bend under the flat pattern: its angle and radius, and the boxes (model space) of its faces in the
        // flattened part, where its bend line lies.
        private sealed class BendInfo
        {
            public string Name = "";
            public double Angle = Double.NaN, Radius = Double.NaN;
            public List<double[]> Boxes = new List<double[]>();
            // The bend feature, whose faces' boxes are read only when lines have to be matched by place.
            public IFeature Feature;
        }

        // The boxes of a bend feature's faces (or, failing that, of the feature), read late bound.
        private static List<double[]> BendBoxes(IFeature bend)
        {
            var boxes = new List<double[]>();
            var faces = LateCall(bend, "GetFaces") as object[];
            foreach (var face in faces ?? new object[0])
            {
                var box = LateCall(face, "GetBox") as double[];
                if (box != null && box.Length >= 6) boxes.Add(box);
            }
            if (boxes.Count == 0)
            {
                var arguments = new object[] { null };
                try
                {
                    var byReference = new ParameterModifier(1);
                    byReference[0] = true;
                    ((object)bend).GetType().InvokeMember("GetBox", BindingFlags.InvokeMethod, null, bend, arguments, new[] { byReference }, null, null);
                    var box = arguments[0] as double[];
                    if (box != null && box.Length >= 6) boxes.Add(box);
                }
                catch (Exception) { }
            }
            return boxes;
        }

        // A point of a sketch in model space, through the sketch's ModelToSketchTransform turned around, as SolidWorks'
        // "Transform Sketch to Model" example does. Null when SolidWorks won't say.
        private static double[] ToModel(ISketch sketch, double x, double y)
        {
            if (MathUtility == null || sketch == null) return null;
            try
            {
                var toSketch = LateGet(sketch, "ModelToSketchTransform");
                var toModel = LateCall(toSketch, "Inverse");
                var point = LateCall(MathUtility, "CreatePoint", new object[] { new[] { x, y, 0.0 } });
                var moved = LateCall(point, "MultiplyTransform", toModel);
                var data = LateGet(moved, "ArrayData") as double[];
                return data != null && data.Length >= 3 ? data : null;
            }
            catch (Exception) { return null; }
        }

        // Every bend in the part, read from the features that made it (their bend sub-features, such as BaseBend1 under
        // Base-Flange1), with the bodies their faces belong to. Read once per part and configuration during an export
        // (PartBendsCache, cleared when an export starts), as every flat pattern of a multibody part asks for it.
        private sealed class PartBend
        {
            public BendInfo Info;
            public HashSet<string> Bodies;
        }

        private static readonly Dictionary<string, List<PartBend>> PartBendsCache = new Dictionary<string, List<PartBend>>();

        private static List<PartBend> AllPartBends(IModelDoc2 model, out int found)
        {
            found = 0;
            string key = SafePath(model) + "|" + model.GetTitle() + "|" + ActiveConfiguration(model);
            List<PartBend> cached;
            if (PartBendsCache.TryGetValue(key, out cached)) { found = -1; return cached; }
            var list = new List<PartBend>();
            int count = 0;
            Action<IFeature, int> visit = null;
            visit = (feature, depth) => {
                for (var sub = feature.GetFirstSubFeature() as IFeature; sub != null; sub = sub.GetNextSubFeature() as IFeature)
                {
                    string type = sub.GetTypeName2() ?? "";
                    if (type == "FlatPattern" || type == "ProfileFeature") continue;
                    if (depth < 3) visit(sub, depth + 1);
                    if (type.IndexOf("Bend", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    count++;
                    ExportLog.Note("      " + (sub.Name ?? "") + " (" + type + ")");
                    object data = null;
                    try { data = sub.GetDefinition(); } catch (COMException) { }
                    double angle = LateDouble(data, "BendAngle"), radius = LateDouble(data, "BendRadius");
                    if (Double.IsNaN(angle) && Double.IsNaN(radius)) continue;
                    var faces = LateCall(sub, "GetFaces") as object[] ?? new object[0];
                    var bodies = new HashSet<string>();
                    var boxes = new List<double[]>();
                    foreach (var face in faces)
                    {
                        var name = LateGet(LateCall(face, "GetBody"), "Name") as string;
                        if (!String.IsNullOrEmpty(name)) bodies.Add(name);
                        var box = LateCall(face, "GetBox") as double[];
                        if (box != null && box.Length >= 6) boxes.Add(box);
                    }
                    list.Add(new PartBend { Info = new BendInfo { Name = sub.Name ?? "", Angle = Degrees(angle), Radius = radius, Boxes = boxes }, Bodies = bodies });
                }
            };
            for (var feature = model.FirstFeature() as IFeature; feature != null; feature = feature.GetNextFeature() as IFeature)
                if ((feature.GetTypeName2() ?? "") != "FlatPattern") visit(feature, 1);
            PartBendsCache[key] = list;
            found = count;
            return list;
        }

        // The part's bends on this flat pattern's body; bends whose body can't be told are used only when none can be
        // placed (the one-body case, or every bend alike). `note` says what was found.
        private static List<BendInfo> PartBends(IModelDoc2 model, IFeature flatPattern, out string note)
        {
            // A part with one flat pattern has one sheet-metal body: every bend is its own, so there's no need to ask
            // SolidWorks which body that is (see FixedBodyName).
            string bodyName = FlatPatternFeatures(model).Count > 1 ? FixedBodyName(model, flatPattern) : null;
            int found;
            var all = AllPartBends(model, out found);
            var mine = all.Where(bend => bodyName == null || bend.Bodies.Contains(bodyName)).Select(bend => bend.Info).ToList();
            var unknown = all.Where(bend => bodyName != null && bend.Bodies.Count == 0).Select(bend => bend.Info).ToList();
            note = "in the part's features: " + (found >= 0 ? found + " bends, " : "") + all.Count + " with an angle or radius" +
                (bodyName == null ? "" : ", " + mine.Count + " on this body") + (unknown.Count > 0 ? ", " + unknown.Count + " whose body couldn't be told" : "");
            return mine.Count > 0 ? mine : unknown;
        }

        // The bend whose faces hold the point (the smallest such box), or null.
        internal static int BendAt(IList<double[]> boxesPerBend, double[] point, double tolerance)
        {
            int best = -1;
            double bestSize = Double.MaxValue;
            for (int i = 0; i < boxesPerBend.Count; i++)
            {
                var box = boxesPerBend[i];
                if (box == null) continue;
                bool inside = true;
                for (int axis = 0; axis < 3 && inside; axis++)
                {
                    double low = Math.Min(box[axis], box[axis + 3]) - tolerance, high = Math.Max(box[axis], box[axis + 3]) + tolerance;
                    inside = point[axis] >= low && point[axis] <= high;
                }
                if (!inside) continue;
                double size = Math.Abs(box[3] - box[0]) + Math.Abs(box[4] - box[1]) + Math.Abs(box[5] - box[2]);
                if (size < bestSize) { bestSize = size; best = i; }
            }
            return best;
        }

        private static BendLine BendFrom(ISketchLine line, string bend)
        {
            var start = line.GetStartPoint2() as ISketchPoint;
            var end = line.GetEndPoint2() as ISketchPoint;
            if (start == null || end == null) return null;
            int direction = 0;
            try { direction = line.GetBendLineDirection(); } catch (COMException) { }
            return new BendLine { X1 = start.X, Y1 = start.Y, X2 = end.X, Y2 = end.Y, Direction = direction, Bend = bend ?? "" };
        }
    }
}
