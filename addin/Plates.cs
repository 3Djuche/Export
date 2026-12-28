using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RRay.Export
{
    // Plates: bodies that aren't sheet metal but are flat and of one thickness (a plate cut from bar or sheet,
    // modeled as an extrude). With Settings > Flat patterns > "Give plates a flat pattern" on, they're listed and
    // exported like sheet-metal flat patterns: the DXF or DWG is the outline of the plate's face, with its holes,
    // written by SolidWorks' own "faces" export (as File > Save As DXF with a face selected). A plate has no bends,
    // and SolidWorks makes flat-pattern drawings of sheet metal only.
    //
    // The geometry is read late bound (by name), as only a few of SolidWorks' calls are needed and a version
    // without one then just finds no plates.
    public sealed partial class AddIn
    {
        // Whether this scan lists plates; set from the settings at the start of each scan.
        private static bool PlatesWanted;

        // SolidWorks' "export selected faces or loops" action of ExportToDWG2.
        private const int ExportFaces = 2;

        // A plate's face to export, how thick it is, and its size in that face's plane (meters).
        internal sealed class PlateInfo
        {
            public object Body;
            public object Face;
            public double Thickness, Length, Width;
            // Where the face's outline starts and which way its sides run: the export's alignment.
            public double[] Origin, XAxis, YAxis, Normal;
        }

        // The body as a plate, or null: two parallel planar faces facing apart (the largest face and one opposite it),
        // the body's volume that face's area times the distance between them (within 5%, for chamfers, countersinks and
        // such), and thinner than half its width.
        internal static PlateInfo Plate(object body)
        {
            if (body == null) return null;
            var sheet = LateCall(body, "IsSheetMetal");
            if (!(sheet is bool) || (bool)sheet) return null;
            var faces = LateCall(body, "GetFaces") as object[];
            if (faces == null || faces.Length < 3) return null;
            var planes = new List<Tuple<object, double[], double[], double>>();
            foreach (var face in faces)
            {
                var surface = LateCall(face, "GetSurface");
                var isPlane = LateCall(surface, "IsPlane");
                if (!(isPlane is bool) || !(bool)isPlane) continue;
                var parameters = LateGet(surface, "PlaneParams") as double[];
                if (parameters == null || parameters.Length < 6) continue;
                var normal = Unit(new[] { parameters[0], parameters[1], parameters[2] });
                if (normal == null) continue;
                var sense = LateCall(face, "FaceInSurfaceSense");
                if (sense is bool && !(bool)sense) normal = Scale(normal, -1);
                var area = LateCall(face, "GetArea");
                if (!(area is double) || (double)area <= 0) continue;
                planes.Add(Tuple.Create(face, normal, new[] { parameters[3], parameters[4], parameters[5] }, (double)area));
            }
            if (planes.Count < 2) return null;
            var top = planes.OrderByDescending(plane => plane.Item4).First();
            var bottom = planes.Where(plane => plane != top && Dot(plane.Item2, top.Item2) < -0.99999)
                .OrderByDescending(plane => plane.Item4).FirstOrDefault();
            if (bottom == null) return null;
            double thickness = Math.Abs(Dot(Subtract(bottom.Item3, top.Item3), top.Item2));
            if (thickness < 1e-6) return null;
            var mass = LateCall(body, "GetMassProperties", 1.0) as double[];
            if (mass == null || mass.Length < 4 || mass[3] <= 0) return null;
            double expected = top.Item4 * thickness;
            if (Math.Abs(mass[3] - expected) > 0.05 * expected) return null;

            // The face's own axes: along its longest straight edge, so a rectangular plate lines up with X and Y.
            var normal3 = top.Item2;
            double[] xAxis = null;
            double longest = 0;
            var points = new List<double[]>();
            foreach (var edge in LateCall(top.Item1, "GetEdges") as object[] ?? new object[0])
            {
                var start = LateCall(LateCall(edge, "GetStartVertex"), "GetPoint") as double[];
                var end = LateCall(LateCall(edge, "GetEndVertex"), "GetPoint") as double[];
                if (start != null) points.Add(start);
                if (end != null) points.Add(end);
                var isLine = LateCall(LateCall(edge, "GetCurve"), "IsLine");
                if (start == null || end == null || !(isLine is bool) || !(bool)isLine) continue;
                var along = Subtract(end, start);
                double length = Math.Sqrt(Dot(along, along));
                if (length > longest) { longest = length; xAxis = Unit(along); }
            }
            if (xAxis == null)
            {
                var other = Math.Abs(normal3[0]) < 0.9 ? new[] { 1.0, 0, 0 } : new[] { 0.0, 1, 0 };
                xAxis = Unit(Cross(other, normal3));
            }
            var yAxis = Cross(normal3, xAxis);
            // The face's extent along those axes, from its tessellation (which follows arcs), or else its edges' ends.
            var triangles = LateCall(top.Item1, "GetTessTriangles", true);
            var numbers = triangles is float[] ? ((float[])triangles).Select(value => (double)value).ToArray() : triangles as double[];
            if (numbers != null && numbers.Length >= 9)
            {
                points.Clear();
                for (int i = 0; i + 2 < numbers.Length; i += 3) points.Add(new[] { numbers[i], numbers[i + 1], numbers[i + 2] });
            }
            if (points.Count < 3) return null;
            double minX = points.Min(point => Dot(point, xAxis)), maxX = points.Max(point => Dot(point, xAxis));
            double minY = points.Min(point => Dot(point, yAxis)), maxY = points.Max(point => Dot(point, yAxis));
            double across = maxX - minX, up = maxY - minY;
            if (2 * thickness > Math.Min(across, up)) return null;
            if (Washer(top.Item1)) return null;
            double height = Dot(top.Item3, normal3);
            var origin = Add(Add(Scale(xAxis, minX), Scale(yAxis, minY)), Scale(normal3, height));
            return new PlateInfo {
                Body = body, Face = top.Item1, Thickness = thickness, Length = Math.Max(across, up), Width = Math.Min(across, up),
                Origin = origin, XAxis = xAxis, YAxis = yAxis, Normal = normal3
            };
        }

        // A washer (or a spacer, or a round shim): a face whose outline is round, with one round hole. Flat and of one
        // thickness, but hardware, not a plate to cut. A round plate with bolt holes has more than one hole, so it stays.
        internal static bool Washer(object face)
        {
            var loops = LateCall(face, "GetLoops") as object[];
            if (loops == null || loops.Length != 2) return false;
            foreach (var loop in loops)
            {
                var edges = LateCall(loop, "GetEdges") as object[];
                if (edges == null || edges.Length == 0) return false;
                foreach (var edge in edges)
                {
                    var round = LateCall(LateCall(edge, "GetCurve"), "IsCircle");
                    if (!(round is bool) || !(bool)round) return false;
                }
            }
            return true;
        }

        // The part's plates, as flat patterns: one per cut-list item of plates (its first body stands for the rest),
        // or, with no cut list, one per plate body, named by the body. Their size and thickness are added to the
        // item's properties, in the part's units, where SolidWorks hasn't given them.
        private static List<Flat> PlateFlats(IModelDoc2 model, object[] bodies)
        {
            var flats = new List<Flat>();
            var items = CutListItems(model, false);
            if (items.Count > 0)
            {
                foreach (var item in items)
                {
                    if (SheetBodies(item.Bodies) > 0) continue;
                    var plate = Plate(item.Bodies.OfType<IBody2>().FirstOrDefault());
                    if (plate == null) continue;
                    ICustomPropertyManager manager = null;
                    try { manager = item.Feature.CustomPropertyManager; } catch (COMException) { }
                    var properties = ReadAll(manager);
                    AddPlateProperties(model, properties, plate);
                    flats.Add(new Flat { Item = item.Feature.Name, Bodies = item.Bodies.Length, Properties = properties, Plate = true });
                }
                return flats;
            }
            foreach (var body in (bodies ?? new object[0]).OfType<IBody2>())
            {
                var plate = Plate(body);
                if (plate == null) continue;
                var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                AddPlateProperties(model, properties, plate);
                flats.Add(new Flat { Item = body.Name ?? "", Bodies = 1, Properties = properties, Plate = true });
            }
            return flats;
        }

        private static void AddPlateProperties(IModelDoc2 model, Dictionary<string, string> properties, PlateInfo plate)
        {
            var values = new[] {
                new KeyValuePair<string, double>("Thickness", plate.Thickness),
                new KeyValuePair<string, double>("Bounding Box Length", plate.Length),
                new KeyValuePair<string, double>("Bounding Box Width", plate.Width) };
            foreach (var pair in values)
            {
                string existing;
                if (!properties.TryGetValue(pair.Key, out existing) || String.IsNullOrWhiteSpace(existing))
                    properties[pair.Key] = Length(model, pair.Value);
            }
        }

        // A length in the part's units and decimal places, as SolidWorks writes its own size properties.
        internal static string Length(IModelDoc2 model, double meters)
        {
            int units = 3, places = 3;
            if (model != null)
            {
                var value = LateCall(model, "GetUserPreferenceIntegerValue", (int)swUserPreferenceIntegerValue_e.swUnitsLinear);
                if (value is int) units = (int)value;
                value = LateCall(model, "GetUserPreferenceIntegerValue", (int)swUserPreferenceIntegerValue_e.swUnitsLinearDecimalPlaces);
                if (value is int && (int)value >= 0 && (int)value <= 8) places = (int)value;
            }
            return FormatLength(meters, units, places);
        }

        // swLengthUnit_e: 0 mm, 1 cm, 2 m, 3 inches, 4 feet, 5 feet and inches (written in inches here).
        internal static string FormatLength(double meters, int units, int places)
        {
            double value = units == 0 ? meters * 1000 : units == 1 ? meters * 100 : units == 2 ? meters :
                units == 4 ? meters / 0.3048 : meters / 0.0254;
            return value.ToString("F" + places, CultureInfo.InvariantCulture);
        }

        // Writes a plate's face to a DXF or DWG: tries DirectDxf first for clean planar plates in DXF (~20 ms), falling
        // back automatically to SolidWorks' ExportToDWG2 if beveled, chamfered, countersunk, spline-edged, or DWG.
        private static void WritePlate(IModelDoc2 model, IPartDoc part, PlateInfo plate, string name, string file, ExportSettings settings = null)
        {
            if (settings != null && settings.DirectDxf && file.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) &&
                DirectDxf.TryWriteBodyDxf(model, plate.Body, file, settings, FlatGeometry, null, null,
                    plate.Origin, plate.XAxis, plate.YAxis, plate.Normal))
            {
                ExportLog.Note("  direct DXF of plate " + name + " (bypassed ExportToDWG2)");
                return;
            }
            var alignment = plate.Origin.Concat(plate.XAxis).Concat(plate.YAxis).Concat(plate.Normal).ToArray();
            // Lined up, then as SolidWorks places it; then both again with the part in a window of its own, should it
            // be exported where an assembly has it loaded.
            var tries = new List<object> { alignment, null };
            for (int i = 0; i < tries.Count; i++)
            {
                var aligned = tries[i];
                if (i == 2 && !EnsureWindow(model)) break;
                model.ClearSelection2(true);
                try
                {
                    var entity = plate.Face as IEntity;
                    bool selected = false;
                    try { selected = entity != null && entity.Select4(false, null); } catch (COMException) { }
                    if (!selected) throw new InvalidOperationException("SolidWorks couldn't select the face of " + name + " to export it.");
                    bool ok = false;
                    ExportLog.Note("  ExportToDWG2 of the face of " + name + (aligned == null ? " (SolidWorks' alignment)" : ""));
                    try { ok = part.ExportToDWG2(file, SafePath(model), ExportFaces, true, aligned, false, false, 0, null); }
                    catch (COMException) { }
                    if (ok && File.Exists(file)) return;
                }
                finally { model.ClearSelection2(true); }
                if (i == 1 && tries.Count == 2) { tries.Add(alignment); tries.Add(null); }
            }
            throw new InvalidOperationException("SolidWorks couldn't export the face of " + name + ".");
        }

        // The plate a flat-pattern item names (a cut-list item of plates, or a plate body), or null when it isn't one.
        private static PlateInfo PlateFor(IModelDoc2 model, IPartDoc part, string item)
        {
            if (String.IsNullOrEmpty(item)) return null;
            ExportLog.Note("    is " + item + " sheet metal or a plate?");
            if (SheetMetalItems(model).Any(candidate => candidate.Feature.Name == item)) return null;
            var body = FindBody(model, part, item);
            ExportLog.Note("    reading the faces of " + item + (body == null ? " (no body found)" : ""));
            return Plate(body);
        }

        private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
        private static double[] Subtract(double[] a, double[] b) { return new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] }; }
        private static double[] Add(double[] a, double[] b) { return new[] { a[0] + b[0], a[1] + b[1], a[2] + b[2] }; }
        private static double[] Scale(double[] a, double factor) { return new[] { a[0] * factor, a[1] * factor, a[2] * factor }; }
        private static double[] Cross(double[] a, double[] b)
        {
            return new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
        }
        private static double[] Unit(double[] a)
        {
            double length = Math.Sqrt(Dot(a, a));
            return length < 1e-12 ? null : Scale(a, 1 / length);
        }
    }
}
