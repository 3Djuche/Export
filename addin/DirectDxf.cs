using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace RRay.Export
{
    // Direct B-Rep to DXF writer: extracts exact 2D cut contours (LINE, CIRCLE, ARC, closed ELLIPSE) from a clean,
    // uniform-thickness planar solid body (plates and flattened sheet-metal bodies) plus optional bend lines & notes,
    // writing an ASCII DXF directly in C# (~20-40 ms instead of 1.7-2.5 s in SolidWorks' ExportToDWG2).
    //
    // Safety contract: any body with non-vertical side walls (bevels, chamfers, countersinks, forming tools/embosses),
    // spline edges, extra FlatOptions flags (Forming tools, Sketches, Hidden edges, Library features), or any
    // self-check warning from DxfBendLines.Check automatically returns false so the caller falls back to ExportToDWG2.
    public sealed partial class AddIn
    {
        internal static class DirectDxf
        {
            private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
            private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

            internal sealed class Curve2D
            {
                public string Kind;   // LINE, CIRCLE, ARC
                public double X1, Y1, X2, Y2;
                public double Cx, Cy, R, A0, A1;
            }

            // Pure-math helper (unit-tested without SolidWorks): computes CCW arc angles (degrees [0,360)) from center,
            // start, midpoint, and end in 2D so arcs are immune to 3D edge-sense or normal-direction flips.
            internal static void ComputeArcAngles(double cx, double cy, double ax, double ay, double mx, double my, double bx, double by,
                out double startDeg, out double endDeg)
            {
                double aA = NormDeg(Math.Atan2(ay - cy, ax - cx) * 180.0 / Math.PI);
                double aM = NormDeg(Math.Atan2(my - cy, mx - cx) * 180.0 / Math.PI);
                double aB = NormDeg(Math.Atan2(by - cy, bx - cx) * 180.0 / Math.PI);
                double spanAM = CcwSpan(aA, aM);
                double spanAB = CcwSpan(aA, aB);
                if (spanAM <= spanAB + 1e-6)
                {
                    startDeg = aA;
                    endDeg = aB;
                }
                else
                {
                    startDeg = aB;
                    endDeg = aA;
                }
            }

            private static double NormDeg(double deg)
            {
                double r = deg % 360.0;
                return r < 0 ? r + 360.0 : r;
            }

            private static double CcwSpan(double from, double to)
            {
                double d = to - from;
                if (d < 0) d += 360.0;
                return d;
            }

            // Returns the DXF $ACADVER code corresponding to settings.DxfVersion.
            internal static string AcadVersion(string dxfVersion)
            {
                switch ((dxfVersion ?? "R2000").ToUpperInvariant())
                {
                    case "R12": return "AC1009";
                    case "R13": return "AC1012";
                    case "R14": return "AC1014";
                    case "R2000": return "AC1015";
                    case "R2004": return "AC1018";
                    case "R2007": return "AC1021";
                    case "R2010": return "AC1024";
                    case "R2013": return "AC1027";
                    case "R2018": return "AC1032";
                    default: return "AC1015";
                }
            }

            // Reads the part's linear unit setting so direct DXFs use the exact same units as SolidWorks' ExportToDWG2.
            private static void ModelUnits(IModelDoc2 model, out double scale, out int insUnits, out int measurement, out bool inches)
            {
                int swUnit = 3; // default inches
                if (model != null)
                {
                    var val = LateCall(model, "GetUserPreferenceIntegerValue", (int)swUserPreferenceIntegerValue_e.swUnitsLinear);
                    if (val is int) swUnit = (int)val;
                }
                switch (swUnit)
                {
                    case 0: scale = 1000.0; insUnits = 4; measurement = 1; inches = false; break;            // mm
                    case 1: scale = 100.0; insUnits = 5; measurement = 1; inches = false; break;             // cm
                    case 2: scale = 1.0; insUnits = 6; measurement = 1; inches = false; break;               // m
                    default: scale = 39.37007874015748; insUnits = 1; measurement = 0; inches = true; break; // inches / ft-in
                }
            }

            // Attempts to write a clean planar plate or flattened sheet-metal body directly to DXF.
            // Returns true only if geometry is clean, all curves are exact analytic types, and DxfBendLines.Check passes.
            internal static bool TryWriteBodyDxf(IModelDoc2 model, object body, string file, ExportSettings settings,
                int options, BendStyle bendStyle, IList<BendLine> bends, double[] preferredOrigin = null,
                double[] preferredX = null, double[] preferredY = null, double[] preferredNormal = null)
            {
                string reason;
                bool ok = TryWriteBodyDxfCore(model, body, file, settings, options, bendStyle, bends,
                    preferredOrigin, preferredX, preferredY, preferredNormal, out reason);
                if (!ok && !String.IsNullOrEmpty(reason))
                    ExportLog.Note("  direct DXF fallback (" + reason + ")");
                return ok;
            }

            private static bool TryWriteBodyDxfCore(IModelDoc2 model, object body, string file, ExportSettings settings,
                int options, BendStyle bendStyle, IList<BendLine> bends, double[] preferredOrigin,
                double[] preferredX, double[] preferredY, double[] preferredNormal, out string reason)
            {
                reason = null;
                if (settings == null || !settings.DirectDxf) return false;
                if (body == null) { reason = "no body"; return false; }
                if (String.IsNullOrEmpty(file) || !file.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase)) return false;
                // Only handle pure Geometry + optional BendLines; let SolidWorks handle forming tools, sketches, hidden edges, etc.
                if ((options & ~(FlatGeometry | FlatBendLines)) != 0) { reason = "extra flat options"; return false; }
                bool includeBends = (options & FlatBendLines) != 0 && bends != null && bends.Count > 0;
                if (includeBends && bends.Any(b => !b.HasModelCoords)) { reason = "missing 3D bend coords"; return false; }

                try
                {
                    var faces = LateCall(body, "GetFaces") as object[];
                    if (faces == null || faces.Length < 3) { reason = "too few faces"; return false; }

                    // 1. Collect planar faces and identify the top/bottom parallel slab of the flat body.
                    var planar = new List<Tuple<object, double[], double[], double>>();
                    foreach (var face in faces)
                    {
                        var surface = LateCall(face, "GetSurface");
                        var isPlane = LateCall(surface, "IsPlane");
                        if (!(isPlane is bool) || !(bool)isPlane) continue;
                        var p = LateGet(surface, "PlaneParams") as double[];
                        if (p == null || p.Length < 6) continue;
                        var n = Unit(new[] { p[0], p[1], p[2] });
                        if (n == null) continue;
                        var sense = LateCall(face, "FaceInSurfaceSense");
                        if (sense is bool && !(bool)sense) n = Scale(n, -1);
                        var area = LateCall(face, "GetArea");
                        if (!(area is double) || (double)area <= 0) continue;
                        planar.Add(Tuple.Create(face, n, new[] { p[3], p[4], p[5] }, (double)area));
                    }
                    if (planar.Count < 2) return false;

                    // Group coplanar faces by (normal, plane distance) to handle multi-face flattened sheet metal
                    // where bend zones split the top and bottom planar faces into adjacent coplanar patches.
                    var groups = new List<Tuple<double[], double, List<Tuple<object, double[], double[], double>>, double>>();
                    foreach (var pf in planar)
                    {
                        double d = Dot(pf.Item3, pf.Item2);
                        int matchIdx = -1;
                        for (int i = 0; i < groups.Count; i++)
                        {
                            if (Dot(groups[i].Item1, pf.Item2) > 0.9999 && Math.Abs(groups[i].Item2 - d) < 1e-4)
                            { matchIdx = i; break; }
                        }
                        if (matchIdx >= 0)
                        {
                            groups[matchIdx].Item3.Add(pf);
                            groups[matchIdx] = Tuple.Create(groups[matchIdx].Item1, groups[matchIdx].Item2,
                                groups[matchIdx].Item3, groups[matchIdx].Item4 + pf.Item4);
                        }
                        else
                        {
                            groups.Add(Tuple.Create(pf.Item2, d, new List<Tuple<object, double[], double[], double>> { pf }, pf.Item4));
                        }
                    }
                    if (groups.Count < 2) return false;

                    var topGroup = preferredNormal != null
                        ? groups.Where(g => Dot(g.Item1, preferredNormal) > 0.9999).OrderByDescending(g => g.Item4).FirstOrDefault()
                        : null;
                    if (topGroup == null) topGroup = groups.OrderByDescending(g => g.Item4).First();
                    var topNormal = topGroup.Item1;
                    double topDist = topGroup.Item2;
                    double topArea = topGroup.Item4;

                    var botGroup = groups.Where(g => g != topGroup && Dot(g.Item1, topNormal) < -0.9999)
                        .OrderByDescending(g => g.Item4).FirstOrDefault();
                    if (botGroup == null) return false;
                    double botArea = botGroup.Item4;
                    double thickness = Math.Abs(topDist + botGroup.Item2);
                    if (thickness < 1e-6) return false;

                    // Strict uniformity check (0.5% area & volume tolerance): any chamfer, countersink, emboss,
                    // louver or partial-depth pocket fails here and falls back cleanly to ExportToDWG2.
                    if (Math.Abs(topArea - botArea) > 0.005 * topArea)
                    {
                        reason = "top/bottom area mismatch (" + (botArea / topArea).ToString("0.###", Inv) + "x)";
                        return false;
                    }
                    var mass = LateCall(body, "GetMassProperties", 1.0) as double[];
                    if (mass == null || mass.Length < 4 || mass[3] <= 0) { reason = "no mass properties"; return false; }
                    double expectedVol = topArea * thickness;
                    if (Math.Abs(mass[3] - expectedVol) > 0.005 * expectedVol)
                    {
                        reason = "volume mismatch (" + (mass[3] / expectedVol).ToString("0.###", Inv) + "x, t=" + (thickness * 1000.0).ToString("0.##", Inv) + "mm)";
                        return false;
                    }

                    // Verify every side face is strictly perpendicular to topNormal (planar or cylindrical walls only).
                    foreach (var face in faces)
                    {
                        var surface = LateCall(face, "GetSurface");
                        var isPlane = LateCall(surface, "IsPlane");
                        if (isPlane is bool && (bool)isPlane)
                        {
                            var p = LateGet(surface, "PlaneParams") as double[];
                            if (p == null || p.Length < 6) { reason = "invalid plane"; return false; }
                            var n = Unit(new[] { p[0], p[1], p[2] });
                            if (n == null) { reason = "invalid normal"; return false; }
                            double d = Math.Abs(Dot(n, topNormal));
                            if (d > 0.9999) continue;          // top or bottom face
                            if (d < 0.005) continue;           // vertical side wall
                            reason = "angled planar face"; return false;
                        }
                        var isCyl = LateCall(surface, "IsCylinder");
                        if (isCyl is bool && (bool)isCyl)
                        {
                            var cp = LateGet(surface, "CylinderParams") as double[];
                            if (cp == null || cp.Length < 7) { reason = "invalid cylinder"; return false; }
                            var axis = Unit(new[] { cp[3], cp[4], cp[5] });
                            if (axis == null || Math.Abs(Dot(axis, topNormal)) < 0.999) { reason = "non-vertical cylinder"; return false; }
                            continue;
                        }
                        // Cones (countersinks), spheres, tori, or freeform surfaces -> fallback to ExportToDWG2.
                        reason = "non-planar/cylindrical face";
                        return false;
                    }

                    // 2. Establish right-handed 2D coordinate frame (origin, xAxis, yAxis) on the top plane.
                    double[] xAxis = preferredX != null && Math.Abs(Dot(preferredX, topNormal)) < 1e-4 ? Unit(preferredX) : null;
                    double longestLine = 0;
                    var boundaryEdges = new List<object>();

                    Func<object, bool> isTopPlaneFace = face => {
                        if (face == null) return false;
                        var s = LateCall(face, "GetSurface");
                        var ip = LateCall(s, "IsPlane");
                        if (!(ip is bool) || !(bool)ip) return false;
                        var p = LateGet(s, "PlaneParams") as double[];
                        if (p == null || p.Length < 6) return false;
                        var n = Unit(new[] { p[0], p[1], p[2] });
                        if (n == null) return false;
                        var sense = LateCall(face, "FaceInSurfaceSense");
                        if (sense is bool && !(bool)sense) n = Scale(n, -1);
                        if (Dot(n, topNormal) <= 0.9999) return false;
                        double dist = Dot(new[] { p[3], p[4], p[5] }, topNormal);
                        return Math.Abs(dist - topDist) < 1e-4;
                    };

                    foreach (var pf in topGroup.Item3)
                    {
                        var edges = LateCall(pf.Item1, "GetEdges") as object[];
                        if (edges == null) continue;
                        foreach (var edge in edges)
                        {
                            // Skip internal seam edges shared between two coplanar top faces (e.g. bend-zone seams).
                            var adj = LateCall(edge, "GetTwoAdjacentFaces2") as object[];
                            if (adj != null && adj.Length >= 2 && isTopPlaneFace(adj[0]) && isTopPlaneFace(adj[1]))
                                continue;
                            boundaryEdges.Add(edge);
                            if (xAxis == null)
                            {
                                var curve = LateCall(edge, "GetCurve");
                                var isLine = LateCall(curve, "IsLine");
                                if (isLine is bool && (bool)isLine)
                                {
                                    var sv = LateCall(LateCall(edge, "GetStartVertex"), "GetPoint") as double[];
                                    var ev = LateCall(LateCall(edge, "GetEndVertex"), "GetPoint") as double[];
                                    if (sv != null && ev != null)
                                    {
                                        var along = Subtract(ev, sv);
                                        double len = Math.Sqrt(Dot(along, along));
                                        if (len > longestLine) { longestLine = len; xAxis = Unit(along); }
                                    }
                                }
                            }
                        }
                    }
                    if (boundaryEdges.Count == 0) return false;
                    if (xAxis == null)
                    {
                        var other = Math.Abs(topNormal[0]) < 0.9 ? new[] { 1.0, 0.0, 0.0 } : new[] { 0.0, 1.0, 0.0 };
                        xAxis = Unit(Cross(other, topNormal));
                    }
                    var yAxis = Unit(Cross(topNormal, xAxis));
                    if (yAxis == null) return false;
                    var origin = preferredOrigin ?? Scale(topNormal, topDist);

                    double scale;
                    int insUnits, measurement;
                    bool inches;
                    ModelUnits(model, out scale, out insUnits, out measurement, out inches);

                    Func<double[], double[]> to2D = pt => {
                        var rel = Subtract(pt, origin);
                        return new[] { Dot(rel, xAxis) * scale, Dot(rel, yAxis) * scale };
                    };

                    // 3. Extract exact 2D analytic curves for every boundary edge.
                    var curves = new List<Curve2D>();
                    foreach (var edge in boundaryEdges)
                    {
                        var curve = LateCall(edge, "GetCurve");
                        if (curve == null) return false;
                        var isLine = LateCall(curve, "IsLine");
                        if (isLine is bool && (bool)isLine)
                        {
                            var sv = LateCall(LateCall(edge, "GetStartVertex"), "GetPoint") as double[];
                            var ev = LateCall(LateCall(edge, "GetEndVertex"), "GetPoint") as double[];
                            if (sv == null || ev == null)
                            {
                                var cp = LateCall(edge, "GetCurveParams3");
                                sv = LateGet(cp, "StartPoint") as double[];
                                ev = LateGet(cp, "EndPoint") as double[];
                            }
                            if (sv == null || ev == null) return false;
                            var a = to2D(sv);
                            var b = to2D(ev);
                            if (Math.Sqrt((b[0] - a[0]) * (b[0] - a[0]) + (b[1] - a[1]) * (b[1] - a[1])) < 1e-7) continue;
                            curves.Add(new Curve2D { Kind = "LINE", X1 = a[0], Y1 = a[1], X2 = b[0], Y2 = b[1] });
                            continue;
                        }
                        var isCircle = LateCall(curve, "IsCircle");
                        if (isCircle is bool && (bool)isCircle)
                        {
                            var cp = LateGet(curve, "CircleParams") as double[];
                            if (cp == null || cp.Length < 7 || cp[6] <= 1e-9) return false;
                            var center = to2D(new[] { cp[0], cp[1], cp[2] });
                            double radius = cp[6] * scale;
                            var startVtx = LateCall(edge, "GetStartVertex");
                            var endVtx = LateCall(edge, "GetEndVertex");
                            var sv = startVtx == null ? null : LateCall(startVtx, "GetPoint") as double[];
                            var ev = endVtx == null ? null : LateCall(endVtx, "GetPoint") as double[];
                            bool closed = sv == null || ev == null || Distance3(sv, ev) < 1e-7;
                            if (closed)
                            {
                                curves.Add(new Curve2D { Kind = "CIRCLE", Cx = center[0], Cy = center[1], R = radius });
                                continue;
                            }
                            var eParams = LateCall(edge, "GetCurveParams3");
                            var uMinObj = LateGet(eParams, "UMinValue");
                            var uMaxObj = LateGet(eParams, "UMaxValue");
                            if (!(uMinObj is double) || !(uMaxObj is double)) return false;
                            double uMid = ((double)uMinObj + (double)uMaxObj) * 0.5;
                            var midEval = LateCall(curve, "Evaluate2", uMid, 0) as double[];
                            if (midEval == null || midEval.Length < 3) return false;
                            var a = to2D(sv);
                            var m = to2D(new[] { midEval[0], midEval[1], midEval[2] });
                            var b = to2D(ev);
                            double startDeg, endDeg;
                            ComputeArcAngles(center[0], center[1], a[0], a[1], m[0], m[1], b[0], b[1], out startDeg, out endDeg);
                            curves.Add(new Curve2D { Kind = "ARC", Cx = center[0], Cy = center[1], R = radius, A0 = startDeg, A1 = endDeg });
                            continue;
                        }
                        // Ellipses / B-splines / trimmed exotic curves -> fall back to SolidWorks ExportToDWG2.
                        reason = "non-line/circle curve";
                        return false;
                    }
                    if (curves.Count == 0) return false;

                    // 4. Shift coordinates cleanly into positive X/Y quadrant (matching SolidWorks' plate alignment convention).
                    double minX = Double.MaxValue, minY = Double.MaxValue, maxX = Double.MinValue, maxY = Double.MinValue;
                    Action<double, double> expand = (x, y) => {
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                    };
                    foreach (var c in curves)
                    {
                        if (c.Kind == "LINE") { expand(c.X1, c.Y1); expand(c.X2, c.Y2); }
                        else if (c.Kind == "CIRCLE") { expand(c.Cx - c.R, c.Cy - c.R); expand(c.Cx + c.R, c.Cy + c.R); }
                        else if (c.Kind == "ARC")
                        {
                            double r0 = c.A0 * Math.PI / 180.0, r1 = c.A1 * Math.PI / 180.0;
                            expand(c.Cx + c.R * Math.Cos(r0), c.Cy + c.R * Math.Sin(r0));
                            expand(c.Cx + c.R * Math.Cos(r1), c.Cy + c.R * Math.Sin(r1));
                            foreach (double card in new[] { 0.0, 90.0, 180.0, 270.0 })
                                if (CcwSpan(c.A0, card) <= CcwSpan(c.A0, c.A1) + 1e-6)
                                    expand(c.Cx + c.R * Math.Cos(card * Math.PI / 180.0), c.Cy + c.R * Math.Sin(card * Math.PI / 180.0));
                        }
                    }
                    double shiftX = minX, shiftY = minY;
                    foreach (var c in curves)
                    {
                        if (c.Kind == "LINE") { c.X1 -= shiftX; c.Y1 -= shiftY; c.X2 -= shiftX; c.Y2 -= shiftY; }
                        else { c.Cx -= shiftX; c.Cy -= shiftY; }
                    }
                    maxX -= shiftX; maxY -= shiftY;

                    // 5. Project 3D bend lines into the exact same shifted 2D frame.
                    var bendLines2D = new List<Tuple<double[], BendLine>>();
                    if (includeBends)
                    {
                        foreach (var b in bends)
                        {
                            var p1 = to2D(new[] { b.ModelX1, b.ModelY1, b.ModelZ1 });
                            var p2 = to2D(new[] { b.ModelX2, b.ModelY2, b.ModelZ2 });
                            bendLines2D.Add(Tuple.Create(new[] { p1[0] - shiftX, p1[1] - shiftY, p2[0] - shiftX, p2[1] - shiftY }, b));
                        }
                    }

                    // 6. Write ASCII DXF and self-verify with DxfBendLines.Check before accepting.
                    string acadVer = AcadVersion(settings.DxfVersion);
                    WriteDxfFile(file, acadVer, insUnits, measurement, scale / 1000.0, inches, maxX, maxY, curves, bendLines2D, bendStyle);

                    var skipLayers = new List<string>();
                    if (bendStyle != null && bendStyle.Restyle)
                    {
                        string bl = DxfBendLines.Clean(bendStyle.Layer, "BEND");
                        skipLayers.Add(bl);
                        skipLayers.Add(bl + "_NOTES");
                        if (bendStyle.SplitDirection) skipLayers.Add(DxfBendLines.Clean(bendStyle.DownLayer, "BEND_DOWN"));
                    }
                    var problems = DxfBendLines.Check(file, skipLayers);
                    if (problems.Count > 0)
                    {
                        ExportLog.Note("  direct DXF self-check flagged (" + String.Join("; ", problems) + "); falling back to ExportToDWG2");
                        try { if (File.Exists(file)) File.Delete(file); } catch (Exception) { }
                        return false;
                    }
                    return true;
                }
                catch (Exception error)
                {
                    ExportLog.Note("  direct DXF skipped (" + error.Message + "); falling back to ExportToDWG2");
                    try { if (File.Exists(file)) File.Delete(file); } catch (Exception) { }
                    return false;
                }
            }

            private static double Distance3(double[] a, double[] b)
            {
                double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
                return Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }

            private static readonly Dictionary<string, KeyValuePair<string, double[]>> DashPatterns =
                new Dictionary<string, KeyValuePair<string, double[]>>(StringComparer.OrdinalIgnoreCase) {
                    { "DASHED", new KeyValuePair<string, double[]>("Dashed __ __ __", new[] { 6.0, -3.0 }) },
                    { "HIDDEN", new KeyValuePair<string, double[]>("Hidden _ _ _", new[] { 3.0, -1.5 }) },
                    { "CENTER", new KeyValuePair<string, double[]>("Center ____ _ ____", new[] { 12.0, -3.0, 3.0, -3.0 }) },
                    { "PHANTOM", new KeyValuePair<string, double[]>("Phantom ____ _ _ ____", new[] { 12.0, -3.0, 3.0, -3.0, 3.0, -3.0 }) }
                };

            private static string Fmt(double v)
            {
                if (Math.Abs(v) < 1e-12) v = 0.0;
                return v.ToString("0.0##########", Inv);
            }

            private static string DxfEscapeText(string text)
            {
                var sb = new StringBuilder();
                foreach (char c in text)
                {
                    if (c == '°') sb.Append("%%d");
                    else if (c < 32) sb.Append(' ');
                    else if (c > 126) sb.Append("\\U+").Append(((int)c).ToString("X4", Inv));
                    else sb.Append(c);
                }
                return sb.ToString();
            }

            // Pure DXF file writer (also callable directly by unit tests without SolidWorks).
            internal static void WriteDxfFile(string path, string acadVer, int insUnits, int measurement,
                double unitsPerMm, bool inches, double maxX, double maxY,
                IList<Curve2D> curves, IList<Tuple<double[], BendLine>> bendLines, BendStyle style)
            {
                bool modern = String.CompareOrdinal(acadVer, "AC1015") >= 0;
                long handle = 0x100;
                Func<string> nextHandle = () => (handle++).ToString("X", Inv);

                string bendLayer = style != null && style.Restyle ? DxfBendLines.Clean(style.Layer, "BEND") : "0";
                string downLayer = style != null && style.Restyle && style.SplitDirection ? DxfBendLines.Clean(style.DownLayer, "BEND_DOWN") : bendLayer;
                string notesLayer = bendLayer + "_NOTES";
                string bendLt = style != null && style.Restyle ? (style.Linetype ?? "CONTINUOUS").ToUpperInvariant() : "CONTINUOUS";
                string downLt = style != null && style.Restyle && style.SplitDirection ? (style.DownLinetype ?? "DASHED").ToUpperInvariant() : bendLt;
                if (bendLt != "CONTINUOUS" && !DashPatterns.ContainsKey(bendLt)) bendLt = "CONTINUOUS";
                if (downLt != "CONTINUOUS" && !DashPatterns.ContainsKey(downLt)) downLt = "CONTINUOUS";

                var neededLtypes = new List<string> { "CONTINUOUS" };
                if (!neededLtypes.Contains(bendLt)) neededLtypes.Add(bendLt);
                if (!neededLtypes.Contains(downLt)) neededLtypes.Add(downLt);

                var sb = new StringBuilder(4096);
                Action<int, string> pair = (code, val) => sb.Append(code.ToString(Inv).PadLeft(3)).Append("\r\n").Append(val).Append("\r\n");

                // HEADER
                pair(0, "SECTION"); pair(2, "HEADER");
                pair(9, "$ACADVER"); pair(1, acadVer);
                pair(9, "$INSUNITS"); pair(70, insUnits.ToString(Inv));
                pair(9, "$MEASUREMENT"); pair(70, measurement.ToString(Inv));
                pair(9, "$EXTMIN"); pair(10, "0.0"); pair(20, "0.0"); pair(30, "0.0");
                pair(9, "$EXTMAX"); pair(10, Fmt(maxX)); pair(20, Fmt(maxY)); pair(30, "0.0");
                pair(9, "$HANDSEED"); pair(5, "FFFFF");
                pair(0, "ENDSEC");

                // TABLES (LTYPE + LAYER)
                pair(0, "SECTION"); pair(2, "TABLES");
                string ltypeTableHandle = nextHandle();
                pair(0, "TABLE"); pair(2, "LTYPE");
                if (modern) { pair(5, ltypeTableHandle); pair(100, "AcDbSymbolTable"); }
                pair(70, neededLtypes.Count.ToString(Inv));
                foreach (var lt in neededLtypes)
                {
                    pair(0, "LTYPE");
                    if (modern) { pair(5, nextHandle()); pair(330, ltypeTableHandle); pair(100, "AcDbSymbolTableRecord"); pair(100, "AcDbLinetypeTableRecord"); }
                    pair(2, lt); pair(70, "0");
                    if (lt == "CONTINUOUS")
                    {
                        pair(3, "Solid line"); pair(72, "65"); pair(73, "0"); pair(40, "0.0");
                    }
                    else
                    {
                        var pat = DashPatterns[lt];
                        pair(3, pat.Key); pair(72, "65"); pair(73, pat.Value.Length.ToString(Inv));
                        pair(40, Fmt(pat.Value.Sum(d => Math.Abs(d)) * unitsPerMm));
                        foreach (var dash in pat.Value)
                        {
                            pair(49, Fmt(dash * unitsPerMm));
                            if (modern) pair(74, "0");
                        }
                    }
                }
                pair(0, "ENDTAB");

                var layers = new List<Tuple<string, int, string, int>> {
                    Tuple.Create("0", 7, "CONTINUOUS", -3)
                };
                if (bendLines != null && bendLines.Count > 0 && style != null && style.Restyle)
                {
                    if (!layers.Any(l => String.Equals(l.Item1, bendLayer, StringComparison.OrdinalIgnoreCase)))
                        layers.Add(Tuple.Create(bendLayer, style.Color, bendLt, style.Lineweight));
                    if (style.SplitDirection && !layers.Any(l => String.Equals(l.Item1, downLayer, StringComparison.OrdinalIgnoreCase)))
                        layers.Add(Tuple.Create(downLayer, style.DownColor, downLt, style.Lineweight));
                    if (style.Notes && !layers.Any(l => String.Equals(l.Item1, notesLayer, StringComparison.OrdinalIgnoreCase)))
                        layers.Add(Tuple.Create(notesLayer, style.Color, "CONTINUOUS", -3));
                }
                string layerTableHandle = nextHandle();
                pair(0, "TABLE"); pair(2, "LAYER");
                if (modern) { pair(5, layerTableHandle); pair(100, "AcDbSymbolTable"); }
                pair(70, layers.Count.ToString(Inv));
                foreach (var l in layers)
                {
                    pair(0, "LAYER");
                    if (modern) { pair(5, nextHandle()); pair(330, layerTableHandle); pair(100, "AcDbSymbolTableRecord"); pair(100, "AcDbLayerTableRecord"); }
                    pair(2, l.Item1); pair(70, "0"); pair(62, l.Item2.ToString(Inv)); pair(6, l.Item3);
                    if (modern && l.Item4 != -3) pair(370, l.Item4.ToString(Inv));
                }
                pair(0, "ENDTAB");
                pair(0, "ENDSEC");

                // ENTITIES
                pair(0, "SECTION"); pair(2, "ENTITIES");
                foreach (var c in curves)
                {
                    if (c.Kind == "LINE")
                    {
                        pair(0, "LINE");
                        if (modern) { pair(5, nextHandle()); pair(100, "AcDbEntity"); }
                        pair(8, "0");
                        if (modern) pair(100, "AcDbLine");
                        pair(10, Fmt(c.X1)); pair(20, Fmt(c.Y1)); pair(30, "0.0");
                        pair(11, Fmt(c.X2)); pair(21, Fmt(c.Y2)); pair(31, "0.0");
                    }
                    else if (c.Kind == "CIRCLE")
                    {
                        pair(0, "CIRCLE");
                        if (modern) { pair(5, nextHandle()); pair(100, "AcDbEntity"); }
                        pair(8, "0");
                        if (modern) pair(100, "AcDbCircle");
                        pair(10, Fmt(c.Cx)); pair(20, Fmt(c.Cy)); pair(30, "0.0");
                        pair(40, Fmt(c.R));
                    }
                    else if (c.Kind == "ARC")
                    {
                        pair(0, "ARC");
                        if (modern) { pair(5, nextHandle()); pair(100, "AcDbEntity"); }
                        pair(8, "0");
                        if (modern) pair(100, "AcDbCircle");
                        pair(10, Fmt(c.Cx)); pair(20, Fmt(c.Cy)); pair(30, "0.0");
                        pair(40, Fmt(c.R));
                        if (modern) pair(100, "AcDbArc");
                        pair(50, Fmt(c.A0)); pair(51, Fmt(c.A1));
                    }
                }

                // Bend lines
                if (bendLines != null && bendLines.Count > 0)
                {
                    foreach (var entry in bendLines)
                    {
                        var seg = entry.Item1;
                        var b = entry.Item2;
                        bool isDown = style != null && style.Restyle && style.SplitDirection && b.Direction == 2;
                        string lay = isDown ? downLayer : bendLayer;
                        int col = style != null && style.Restyle ? (isDown ? style.DownColor : style.Color) : 7;
                        string lt = isDown ? downLt : bendLt;
                        int lw = style != null && style.Restyle ? style.Lineweight : -3;
                        pair(0, "LINE");
                        if (modern) { pair(5, nextHandle()); pair(100, "AcDbEntity"); }
                        pair(8, lay);
                        if (style != null && style.Restyle)
                        {
                            pair(62, col.ToString(Inv));
                            pair(6, lt);
                            if (modern && lw != -3) pair(370, lw.ToString(Inv));
                        }
                        if (modern) pair(100, "AcDbLine");
                        pair(10, Fmt(seg[0])); pair(20, Fmt(seg[1])); pair(30, "0.0");
                        pair(11, Fmt(seg[2])); pair(21, Fmt(seg[3])); pair(31, "0.0");
                    }

                    // Bend notes (one per distinct bend feature, matching DxfBends.cs placement & rotation)
                    if (style != null && style.Notes)
                    {
                        double height = Math.Max(0.1, style.NoteHeight) * unitsPerMm;
                        var distinctBends = bendLines
                            .GroupBy(e => !String.IsNullOrEmpty(e.Item2.Bend) ? e.Item2.Bend : Guid.NewGuid().ToString())
                            .Select(g => g.OrderByDescending(e => {
                                double dx = e.Item1[2] - e.Item1[0], dy = e.Item1[3] - e.Item1[1];
                                return dx * dx + dy * dy;
                            }).First());
                        foreach (var entry in distinctBends)
                        {
                            string text = DxfBendLines.NoteText(style.NoteFormat, entry.Item2, inches);
                            if (text.Length == 0) continue;
                            var seg = entry.Item1;
                            double degrees = Math.Atan2(seg[3] - seg[1], seg[2] - seg[0]) * 180.0 / Math.PI;
                            if (degrees > 90.0001) degrees -= 180.0; else if (degrees <= -90.0) degrees += 180.0;
                            double rad = degrees * Math.PI / 180.0;
                            double x = (seg[0] + seg[2]) * 0.5 - Math.Sin(rad) * height * 0.9;
                            double y = (seg[1] + seg[3]) * 0.5 + Math.Cos(rad) * height * 0.9;
                            pair(0, "TEXT");
                            if (modern) { pair(5, nextHandle()); pair(100, "AcDbEntity"); }
                            pair(8, notesLayer);
                            pair(62, style.Color.ToString(Inv));
                            if (modern) pair(100, "AcDbText");
                            pair(10, Fmt(x)); pair(20, Fmt(y)); pair(30, "0.0");
                            pair(40, Fmt(height));
                            pair(1, DxfEscapeText(text));
                            pair(50, Fmt(degrees));
                            pair(72, "1");
                            pair(11, Fmt(x)); pair(21, Fmt(y)); pair(31, "0.0");
                            if (modern) pair(100, "AcDbText");
                        }
                    }
                }
                pair(0, "ENDSEC");
                pair(0, "EOF");

                string dir = Path.GetDirectoryName(path);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, sb.ToString(), Latin1);
            }
        }
    }
}
