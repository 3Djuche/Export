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
    // Bend lines and notes: reading a flat pattern's bend lines, and the angle and radius of the bend each belongs to.
    public sealed partial class AddIn
    {
        // Each bend line of a flat pattern (from its Bend-Lines sketch), with its direction, and the angle and radius
        // of the bend it belongs to. The flat pattern is unsuppressed (the part flattened) while it's read, then put
        // back. `problem` says what couldn't be read.
        //
        // The angle and radius come from the bend features under the flat pattern or, when those give nothing (as in
        // multibody parts), from the bend features of the features that made the bends (PartBends), read while the part
        // is still folded: flattened, those have no faces, so their bodies can't be told and a body would get every
        // bend in the part. When every bend of the body is alike, every line gets that angle and radius; otherwise each
        // line goes to the bend whose faces (flattened) hold it, with the flat pattern's own bend features, or, with the
        // part's (folded) bends, to the bend whose axis it runs along and lies beside (PlaceLines). Lines that can't be
        // told keep their direction only rather than risk a wrong note. A body whose
        // Bend-Lines sketch has no lines has no bends: no notes, and nothing to say. (Reading each bend's own lines,
        // FlatPatternSketchSegments and AccessSelections, gave nothing usable on real parts and rolled the part back
        // per bend, so it isn't done.)
        private static List<BendLine> ReadBends(IModelDoc2 model, IFeature flatPattern, bool angles, out string problem,
            List<BendInfo> preReadFolded = null, string preReadPartNote = null)
        {
            problem = null;
            var bends = new List<BendLine>();
            if (flatPattern == null) { problem = "No bend notes: the part has no flat pattern."; return bends; }
            bool suppressed = false;
            try { suppressed = flatPattern.IsSuppressed(); } catch (COMException) { }
            // The part's own bends, while it's folded (see above); used if the flat pattern's bend features give no angles.
            List<BendInfo> folded = preReadFolded;
            string partNote = preReadPartNote;
            if (angles && folded == null)
                try
                {
                    ExportLog.Note("    reading the part's bends" + (suppressed ? " (folded)" : ""));
                    folded = PartBends(model, flatPattern, out partNote);
                }
                catch (Exception error) { ExportLog.Note("    the part's bends couldn't be read: " + error.Message); }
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
                    bool subSuppressed = false;
                    try { subSuppressed = sub.IsSuppressed(); } catch (COMException) { }
                    if (subSuppressed) continue;
                    string type = sub.GetTypeName2();
                    if (type != "UiBend" && type != "OneBend" && type != "SketchBend") continue;
                    object data = null;
                    try { data = sub.GetDefinition(); } catch (COMException) { }
                    double angle = LateDouble(data, "BendAngle"), radius = LateDouble(data, "BendRadius");
                    if (Double.IsNaN(angle) && Double.IsNaN(radius)) continue;
                    infos.Add(new BendInfo { Name = sub.Name ?? "", Angle = Degrees(angle), Radius = radius, Feature = sub });
                }
                bool fromPart = false;
                if (angles && !infos.Any(info => !Double.IsNaN(info.Angle) && !Double.IsNaN(info.Radius)))
                {
                    infos = folded ?? new List<BendInfo>();
                    fromPart = true;
                }
                ExportLog.Note("    " + infos.Count + " bends with angles; reading the bend-lines sketch");

                bool readable = infos.Count > 0 && infos.All(info => !Double.IsNaN(info.Angle) && !Double.IsNaN(info.Radius));
                var alike = readable && infos.Select(info => Math.Round(info.Angle, 3) + "|" + Math.Round(info.Radius, 7)).Distinct().Count() == 1
                    ? infos[0] : null;
                List<double[]> boxes = null;
                int unknown = 0;
                // Each bend line's ends in the part (or null), for placing it by the folded bends' axes.
                var inPart = new List<double[]>();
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
                        else if (infos.Count > 0 && !fromPart)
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
                        var start3 = ToModel(sketch, bend.X1, bend.Y1);
                        var end3 = ToModel(sketch, bend.X2, bend.Y2);
                        if (start3 != null && end3 != null)
                        {
                            bend.HasModelCoords = true;
                            bend.ModelX1 = start3[0]; bend.ModelY1 = start3[1]; bend.ModelZ1 = start3[2];
                            bend.ModelX2 = end3[0]; bend.ModelY2 = end3[1]; bend.ModelZ2 = end3[2];
                        }
                        if (alike == null && fromPart)
                            inPart.Add(start3 == null || end3 == null ? null : new[] { start3[0], start3[1], start3[2], end3[0], end3[1], end3[2] });
                    }
                }
                // The part's bends that differ: each line goes to the bend it lies along (see PlaceLines).
                if (unknown > 0 && angles && fromPart && alike == null && readable && inPart.Count == bends.Count)
                {
                    ExportLog.Note("    the bends' round faces (folded): " + String.Join(", ", infos.Select(info => info.Name + " " + info.Axes.Count)) +
                        "; lines found in the part: " + inPart.Count(line => line != null) + " of " + inPart.Count);
                    string how;
                    var placed = PlaceLines(inPart, infos, out how);
                    for (int i = 0; i < bends.Count; i++)
                        if (placed[i] >= 0) { bends[i].Angle = infos[placed[i]].Angle; bends[i].Radius = infos[placed[i]].Radius; bends[i].Bend = infos[placed[i]].Name; }
                    unknown = bends.Count(bend => Double.IsNaN(bend.Angle));
                    ExportLog.Note("    bend lines placed by the bends' axes: " + how);
                }
                if (bends.Count == 0) ExportLog.Note("    no bend lines in the flat pattern: the body has no bends");
                else if (unknown > 0 && angles)
                {
                    string why = infos.Count == 0 ? "SolidWorks gave no bend's angle and radius" + (partNote == null ? "" : " (" + partNote + ")")
                        : fromPart ? "this body's " + infos.Count + " bends differ in angle or radius (" + Describe(infos) + "), and " +
                          (MathUtility == null ? "SolidWorks' math tools weren't available" : "not every line lies along one of them") + " to tell which bend each line is"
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

        // "90° R0.030 x2, 45° R0.030" for messages and the log (radius in meters as SolidWorks gives it, shown in inches).
        private static string Describe(IEnumerable<BendInfo> infos)
        {
            return String.Join(", ", infos.GroupBy(info => Math.Round(info.Angle, 1).ToString(CultureInfo.InvariantCulture) + "° R" +
                    (Double.IsNaN(info.Radius) ? "?" : (info.Radius / 0.0254).ToString("0.###", CultureInfo.InvariantCulture)))
                .Select(group => group.Key + (group.Count() > 1 ? " x" + group.Count() : "")));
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
        internal sealed class BendInfo
        {
            public string Name = "";
            public double Angle = Double.NaN, Radius = Double.NaN;
            public List<double[]> Boxes = new List<double[]>();
            // The axes of its round faces, folded ({origin x, y, z, direction x, y, z, radius}, as SolidWorks'
            // CylinderParams), for the part's bends.
            public List<double[]> Axes = new List<double[]>();
            // The bend feature, whose faces' boxes are read only when lines have to be matched by place.
            public IFeature Feature;
        }

        // Which of the body's (folded) bends each flattened bend line belongs to; -1 for a line that can't be told.
        // SolidWorks flattens about the fixed face, which doesn't move, so a bend next to it keeps its place: its line
        // runs along the bend's axis, beside it (within the bend's outer radius across, and half the flattened bend
        // along the face). A line along the axes of bends that differ is left. Then, if the lines left are as many as
        // the bends that got none, and those bends are all alike, each of those lines gets that bend (two bends, one
        // placed: the other line is the other bend). `lines` are {x1, y1, z1, x2, y2, z2} in the part, or null.
        internal static int[] PlaceLines(IList<double[]> lines, IList<BendInfo> bends, out string how)
        {
            var placed = Enumerable.Repeat(-1, lines.Count).ToArray();
            Func<int, string> kind = b => Math.Round(bends[b].Angle, 3) + "|" + Math.Round(bends[b].Radius, 7);
            int byAxis = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line == null) continue;
                double[] middle = { (line[0] + line[3]) / 2, (line[1] + line[4]) / 2, (line[2] + line[5]) / 2 };
                double[] along = { line[3] - line[0], line[4] - line[1], line[5] - line[2] };
                double length = Math.Sqrt(along.Sum(v => v * v));
                if (length < 1e-9) continue;
                var near = new List<int>();
                for (int b = 0; b < bends.Count; b++)
                {
                    var axes = bends[b].Axes ?? new List<double[]>();
                    if (axes.Count == 0) continue;
                    double outer = axes.Max(axis => axis[6]);
                    double angle = bends[b].Angle * Math.PI / 180;
                    if (Double.IsNaN(angle)) continue;
                    double reach = Math.Sqrt(Math.Pow(outer, 2) + Math.Pow(angle * outer / 2, 2)) * 1.25 + 1e-4;
                    var box = Union(bends[b].Boxes);
                    if (box != null && BendAt(new[] { box }, middle, reach) < 0) continue;
                    foreach (var axis in axes)
                    {
                        double[] direction = { axis[3], axis[4], axis[5] };
                        double size = Math.Sqrt(direction.Sum(v => v * v));
                        if (size < 1e-9) continue;
                        double parallel = Math.Abs((along[0] * direction[0] + along[1] * direction[1] + along[2] * direction[2]) / (length * size));
                        if (parallel < 0.999) continue;
                        double[] offset = { middle[0] - axis[0], middle[1] - axis[1], middle[2] - axis[2] };
                        double t = (offset[0] * direction[0] + offset[1] * direction[1] + offset[2] * direction[2]) / (size * size);
                        double across = Math.Sqrt(Enumerable.Range(0, 3).Sum(k => Math.Pow(offset[k] - t * direction[k], 2)));
                        if (across <= reach) { near.Add(b); break; }
                    }
                }
                if (near.Count > 0 && near.Select(kind).Distinct().Count() == 1) { placed[i] = near[0]; byAxis++; }
            }
            var left = Enumerable.Range(0, lines.Count).Where(i => placed[i] < 0).ToList();
            var unused = Enumerable.Range(0, bends.Count).Where(b => !placed.Contains(b)).ToList();
            int byElimination = 0;
            if (left.Count > 0 && left.Count == unused.Count && unused.Select(kind).Distinct().Count() == 1)
                foreach (int i in left) { placed[i] = unused[0]; byElimination++; }
            how = byAxis + " of " + lines.Count + " by axis" + (byElimination > 0 ? ", " + byElimination + " as the bend left" : "") +
                (placed.Contains(-1) ? ", " + placed.Count(b => b < 0) + " not told" : "");
            return placed;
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
                    bool subSuppressed = false;
                    try { subSuppressed = sub.IsSuppressed(); } catch (COMException) { }
                    if (subSuppressed) continue;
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
                    var axes = new List<double[]>();
                    foreach (var face in faces)
                    {
                        var name = LateGet(LateCall(face, "GetBody"), "Name") as string;
                        if (!String.IsNullOrEmpty(name)) bodies.Add(name);
                        var box = LateCall(face, "GetBox") as double[];
                        if (box != null && box.Length >= 6) boxes.Add(box);
                        try
                        {
                            var surface = LateCall(face, "GetSurface");
                            if (LateCall(surface, "IsCylinder") is bool && (bool)LateCall(surface, "IsCylinder"))
                            {
                                var cylinder = LateGet(surface, "CylinderParams") as double[];
                                if (cylinder != null && cylinder.Length >= 7) axes.Add(cylinder.Take(7).ToArray());
                            }
                        }
                        catch (Exception) { }
                    }
                    list.Add(new PartBend { Info = new BendInfo { Name = sub.Name ?? "", Angle = Degrees(angle), Radius = radius, Boxes = boxes, Axes = axes }, Bodies = bodies });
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
            ExportLog.Note("      " + note + (bodyName == null ? "" : " (body " + bodyName + ")") +
                (mine.Count > 0 ? ": " + Describe(mine) : unknown.Count > 0 ? "; using those: " + Describe(unknown) : ""));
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
