using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RRay.Export
{
    // The check before the laser: reads a finished flat-pattern DXF the way a cutting program would (the outline and
    // holes, leaving out bend lines, notes and labels) and says what would cut wrong: an outline that doesn't close,
    // lines or arcs drawn twice (cut twice), and tiny stray pieces.
    internal static partial class DxfBendLines
    {
        // One piece of cut geometry, flat (x, y): a line, an arc (counterclockwise from A0 to A1, radians), a circle,
        // or another curve (an ellipse or spline) known only by its ends, or closed.
        private sealed class Cut
        {
            public int Kind;   // Line, Arc, Circle, Open, Closed
            public double X1, Y1, X2, Y2, Cx, Cy, R, A0, A1;
            public double MinX, MinY, MaxX, MaxY;
        }

        private const int Line = 0, Arc = 1, Circle = 2, Open = 3, Closed = 4;

        // Gaps under a thousandth of an inch are closed, as cutting programs join them; a piece under 0.02" across is
        // a stray.
        private const double JoinInches = 0.001, TinyInches = 0.02;

        // What would cut wrong, in plain words (nothing when it's fine). `skipLayers`: the bend lines' and notes' layers.
        internal static List<string> Check(string path, IEnumerable<string> skipLayers)
        {
            var document = Read(path);
            double perInch = UnitsPerInch(document);
            string unit = perInch == 25.4 ? " mm" : perInch == 1 ? " in" : "";
            var skip = new HashSet<string>((skipLayers ?? new string[0]).Where(name => !String.IsNullOrEmpty(name)), StringComparer.OrdinalIgnoreCase);
            skip.Add("LABELS");
            return Check(Cuts(document, skip), JoinInches * perInch, TinyInches * perInch, unit);
        }

        internal static List<string> Check(string path, string bendLayer)
        {
            return Check(path, new[] { bendLayer, bendLayer + "_NOTES" });
        }

        // The file's drawing units per inch: $INSUNITS, or failing that $MEASUREMENT (metric or not).
        private static double UnitsPerInch(Document document)
        {
            switch (ParseInt(HeaderValue(document, "$INSUNITS")))
            {
                case 1: return 1;
                case 2: return 1 / 12.0;
                case 4: return 25.4;
                case 5: return 2.54;
                case 6: return 0.0254;
                default: return ParseInt(HeaderValue(document, "$MEASUREMENT")) == 1 ? 25.4 : 1;
            }
        }

        private static readonly HashSet<string> NotCut = new HashSet<string> {
            "TEXT", "MTEXT", "DIMENSION", "INSERT", "POINT", "HATCH", "ATTDEF", "ATTRIB", "LEADER", "MLEADER", "SOLID", "TRACE", "VIEWPORT", "IMAGE" };

        private static List<Cut> Cuts(Document document, HashSet<string> skip)
        {
            var cuts = new List<Cut>();
            var items = document.Find("ENTITIES").Items;
            // An old-style POLYLINE's vertices until its SEQEND.
            List<double[]> vertices = null;
            bool closedPolyline = false, skippedPolyline = false;
            double polylineSign = 1;
            foreach (var item in items)
            {
                string type = item.Type;
                bool skipped = skip.Contains(item.Get(8) ?? "0") || NotCut.Contains(type);
                if (type == "POLYLINE")
                {
                    vertices = new List<double[]>();
                    closedPolyline = (ParseInt(item.Get(70)) & 1) != 0;
                    skippedPolyline = skipped;
                    polylineSign = Sign(item, items);
                    continue;
                }
                if (type == "VERTEX")
                {
                    if (vertices != null) vertices.Add(new[] { Parse(item.Get(10) ?? "NaN"), Parse(item.Get(20) ?? "NaN"), Parse(item.Get(42) ?? "0") });
                    continue;
                }
                if (type == "SEQEND")
                {
                    if (vertices != null && !skippedPolyline) AddPolyline(cuts, vertices, closedPolyline, polylineSign);
                    vertices = null;
                    continue;
                }
                if (skipped) continue;
                double sign = Sign(item, items);
                double x = Parse(item.Get(10) ?? "NaN"), y = Parse(item.Get(20) ?? "NaN");
                switch (type)
                {
                    case "LINE":
                        AddLine(cuts, x, y, Parse(item.Get(11) ?? "NaN"), Parse(item.Get(21) ?? "NaN"));
                        break;
                    case "CIRCLE":
                        AddArc(cuts, sign * x, y, Parse(item.Get(40) ?? "0"), 0, 2 * Math.PI, true);
                        break;
                    case "ARC":
                    {
                        double a0 = Parse(item.Get(50) ?? "0") * Math.PI / 180, a1 = Parse(item.Get(51) ?? "0") * Math.PI / 180;
                        // Seen from below (extrusion -z), x turns around and the arc runs the other way.
                        if (sign < 0) { double start = Math.PI - a1; a1 = Math.PI - a0; a0 = start; }
                        AddArc(cuts, sign * x, y, Parse(item.Get(40) ?? "0"), a0, a1, false);
                        break;
                    }
                    case "LWPOLYLINE":
                        AddPolyline(cuts, LightVertices(item), (ParseInt(item.Get(70)) & 1) != 0, sign);
                        break;
                    case "ELLIPSE":
                    {
                        double mx = Parse(item.Get(11) ?? "0"), my = Parse(item.Get(21) ?? "0"), ratio = Parse(item.Get(40) ?? "1");
                        double t0 = Parse(item.Get(41) ?? "0"), t1 = Parse(item.Get(42) ?? (2 * Math.PI).ToString(Invariant));
                        if (Math.Abs(Math.Abs(t1 - t0) - 2 * Math.PI) < 1e-6) { AddClosed(cuts, x - Math.Sqrt(mx * mx + my * my), y, x + Math.Sqrt(mx * mx + my * my), y); break; }
                        Func<double, double[]> at = t => new[] {
                            x + mx * Math.Cos(t) - my * ratio * Math.Sin(t), y + my * Math.Cos(t) + mx * ratio * Math.Sin(t) };
                        var p = at(t0);
                        var q = at(t1);
                        AddOpen(cuts, p[0], p[1], q[0], q[1]);
                        break;
                    }
                    case "SPLINE":
                    {
                        var fit = Points(item, 11, 21);
                        var control = Points(item, 10, 20);
                        var points = fit.Count >= 2 ? fit : control;
                        if (points.Count < 2) break;
                        if ((ParseInt(item.Get(70)) & 1) != 0) AddClosed(cuts, points.Min(p => p[0]), points.Min(p => p[1]), points.Max(p => p[0]), points.Max(p => p[1]));
                        else AddOpen(cuts, points[0][0], points[0][1], points[points.Count - 1][0], points[points.Count - 1][1]);
                        break;
                    }
                }
            }
            return cuts.Where(cut => !Double.IsNaN(cut.MinX + cut.MinY + cut.MaxX + cut.MaxY)).ToList();
        }

        private static List<double[]> Points(Item item, int xCode, int yCode)
        {
            var list = new List<double[]>();
            foreach (var pair in item.Pairs)
            {
                if (pair.Code == xCode) list.Add(new[] { Parse(pair.Text), Double.NaN });
                else if (pair.Code == yCode && list.Count > 0) list[list.Count - 1][1] = Parse(pair.Text);
            }
            return list;
        }

        private static void AddLine(List<Cut> cuts, double x1, double y1, double x2, double y2)
        {
            cuts.Add(new Cut { Kind = Line, X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                MinX = Math.Min(x1, x2), MinY = Math.Min(y1, y2), MaxX = Math.Max(x1, x2), MaxY = Math.Max(y1, y2) });
        }

        private static void AddOpen(List<Cut> cuts, double x1, double y1, double x2, double y2)
        {
            AddLine(cuts, x1, y1, x2, y2);
            cuts[cuts.Count - 1].Kind = Open;
        }

        private static void AddClosed(List<Cut> cuts, double minX, double minY, double maxX, double maxY)
        {
            cuts.Add(new Cut { Kind = Closed, MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, X1 = (minX + maxX) / 2, Y1 = (minY + maxY) / 2 });
        }

        private static void AddArc(List<Cut> cuts, double cx, double cy, double r, double a0, double a1, bool full)
        {
            r = Math.Abs(r);
            if (!full)
            {
                a0 = Normalize(a0);
                a1 = Normalize(a1);
                if (a1 <= a0 + 1e-12) a1 += 2 * Math.PI;
                full = a1 - a0 >= 2 * Math.PI - 1e-9;
            }
            var cut = new Cut { Kind = full ? Circle : Arc, Cx = cx, Cy = cy, R = r, A0 = full ? 0 : a0, A1 = full ? 2 * Math.PI : a1 };
            cut.X1 = cx + r * Math.Cos(cut.A0); cut.Y1 = cy + r * Math.Sin(cut.A0);
            cut.X2 = cx + r * Math.Cos(cut.A1); cut.Y2 = cy + r * Math.Sin(cut.A1);
            // The box: the ends, and each quarter point the arc passes.
            cut.MinX = Math.Min(cut.X1, cut.X2); cut.MaxX = Math.Max(cut.X1, cut.X2);
            cut.MinY = Math.Min(cut.Y1, cut.Y2); cut.MaxY = Math.Max(cut.Y1, cut.Y2);
            for (int quarter = 0; quarter < 8; quarter++)
            {
                double angle = quarter * Math.PI / 2;
                if (angle < cut.A0 || angle > cut.A1) continue;
                double x = cx + r * Math.Cos(angle), y = cy + r * Math.Sin(angle);
                cut.MinX = Math.Min(cut.MinX, x); cut.MaxX = Math.Max(cut.MaxX, x);
                cut.MinY = Math.Min(cut.MinY, y); cut.MaxY = Math.Max(cut.MaxY, y);
            }
            cuts.Add(cut);
        }

        private static double Normalize(double angle)
        {
            angle %= 2 * Math.PI;
            return angle < 0 ? angle + 2 * Math.PI : angle;
        }

        // A polyline's segments: straight, or an arc where the segment has a bulge (the tangent of a quarter of its
        // angle; positive counterclockwise).
        private static void AddPolyline(List<Cut> cuts, List<double[]> vertices, bool closed, double sign)
        {
            int count = vertices.Count;
            for (int i = 0; i < count; i++)
            {
                if (i == count - 1 && !closed) break;
                var a = vertices[i];
                var b = vertices[(i + 1) % count];
                double bulge = Double.IsNaN(a[2]) ? 0 : a[2];
                double ax = sign * a[0], bx = sign * b[0];
                if (sign < 0) bulge = -bulge;
                if (Math.Abs(bulge) < 1e-12) { AddLine(cuts, ax, a[1], bx, b[1]); continue; }
                double dx = bx - ax, dy = b[1] - a[1], chord = Math.Sqrt(dx * dx + dy * dy);
                if (chord == 0) { AddLine(cuts, ax, a[1], bx, b[1]); continue; }
                double offset = chord / 2 * (1 - bulge * bulge) / (2 * bulge);
                double cx = (ax + bx) / 2 - dy / chord * offset, cy = (a[1] + b[1]) / 2 + dx / chord * offset;
                double radius = Math.Sqrt((ax - cx) * (ax - cx) + (a[1] - cy) * (a[1] - cy));
                double start = Math.Atan2(a[1] - cy, ax - cx), end = Math.Atan2(b[1] - cy, bx - cx);
                // Counterclockwise from a to b, or (a clockwise arc) from b to a.
                if (bulge > 0) AddArc(cuts, cx, cy, radius, start, end, false);
                else AddArc(cuts, cx, cy, radius, end, start, false);
            }
        }

        // The check itself, on the cut geometry; `join` and `tiny` in the file's units.
        internal static List<string> CheckCuts(IList<double[]> lines, IList<double[]> arcs, double join, double tiny, string unit)
        {
            var cuts = new List<Cut>();
            foreach (var line in lines ?? new double[0][]) AddLine(cuts, line[0], line[1], line[2], line[3]);
            foreach (var arc in arcs ?? new double[0][]) AddArc(cuts, arc[0], arc[1], arc[2], arc[3] * Math.PI / 180, arc[4] * Math.PI / 180, arc.Length > 5);
            return Check(cuts, join, tiny, unit);
        }

        private static List<string> Check(List<Cut> cuts, double join, double tiny, string unit)
        {
            var problems = new List<string>();
            int n = cuts.Count;
            Func<double, double, string> where = (x, y) => " (at " + Coordinate(x) + ", " + Coordinate(y) + unit + ")";

            // Ends: each line's, arc's and open curve's two ends, joined to any other piece's end within `join`.
            var ends = new List<double[]>();   // x, y, piece
            for (int i = 0; i < n; i++)
                if (cuts[i].Kind == Line || cuts[i].Kind == Arc || cuts[i].Kind == Open)
                {
                    ends.Add(new double[] { cuts[i].X1, cuts[i].Y1, i });
                    ends.Add(new double[] { cuts[i].X2, cuts[i].Y2, i });
                }
            var parent = Enumerable.Range(0, n).ToArray();
            Func<int, int> find = null;
            find = i => parent[i] == i ? i : (parent[i] = find(parent[i]));
            var buckets = new Dictionary<long, List<int>>();
            Func<double, long> cell = v => (long)Math.Floor(v / Math.Max(join, 1e-12));
            Func<long, long, long> key = (cx, cy) => cx * 73856093L ^ cy * 19349663L;
            for (int e = 0; e < ends.Count; e++)
            {
                long k = key(cell(ends[e][0]), cell(ends[e][1]));
                List<int> list;
                if (!buckets.TryGetValue(k, out list)) buckets[k] = list = new List<int>();
                list.Add(e);
            }
            // Sort cuts by MinX once for both the OnPiece fallback and the overlap sweep.
            var order = Enumerable.Range(0, n).OrderBy(idx => cuts[idx].MinX).ToArray();
            var loose = new List<double[]>();
            for (int e = 0; e < ends.Count; e++)
            {
                double x = ends[e][0], y = ends[e][1];
                int piece = (int)ends[e][2];
                bool joined = false;
                long cx = cell(x), cy = cell(y);
                for (long i = cx - 1; i <= cx + 1; i++)
                    for (long j = cy - 1; j <= cy + 1; j++)
                    {
                        List<int> list;
                        if (!buckets.TryGetValue(key(i, j), out list)) continue;
                        foreach (int other in list)
                        {
                            int otherPiece = (int)ends[other][2];
                            if (otherPiece == piece) continue;
                            if (Math.Abs(ends[other][0] - x) <= join && Math.Abs(ends[other][1] - y) <= join)
                            {
                                joined = true;
                                parent[find(piece)] = find(otherPiece);
                            }
                        }
                    }
                // An end on another piece's middle (a line ending on an edge) isn't loose either.
                if (!joined)
                    for (int oi = 0; oi < n && !joined; oi++)
                    {
                        int other = order[oi];
                        if (cuts[other].MinX - join > x) break;
                        if (other != piece && cuts[other].MaxX + join >= x && OnPiece(cuts[other], x, y, join))
                        {
                            joined = true;
                            parent[find(piece)] = find(other);
                        }
                    }
                if (!joined) loose.Add(new[] { x, y });
            }
            if (loose.Count > 0)
                problems.Add("the outline doesn't close: " + loose.Count + " loose " + (loose.Count == 1 ? "end" : "ends") + where(loose[0][0], loose[0][1]));

            // Drawn twice: two lines along each other, or two arcs on one circle, sharing more than `join` of their length.
            // Sweep sorted by MinX so we only compare cuts whose X ranges overlap.
            int twice = 0;
            double[] firstTwice = null;
            for (int oi = 0; oi < n; oi++)
            {
                var a = cuts[order[oi]];
                double aMaxX = a.MaxX + join;
                for (int oj = oi + 1; oj < n; oj++)
                {
                    var b = cuts[order[oj]];
                    if (b.MinX > aMaxX) break;
                    if (a.MinY > b.MaxY + join || b.MinY > a.MaxY + join) continue;
                    double[] at = Overlap(a, b, join);
                    if (at == null) continue;
                    twice++;
                    if (firstTwice == null) firstTwice = at;
                }
            }
            if (twice > 0)
                problems.Add(twice + (twice == 1 ? " line or arc is" : " lines or arcs are") + " drawn twice, so cut twice" + where(firstTwice[0], firstTwice[1]));

            // Tiny pieces: whatever is joined together and fits in a `tiny` box, or a line or arc shorter than `join`.
            var groups = Enumerable.Range(0, n).GroupBy(find).ToList();
            var strays = groups.Where(group => {
                double minX = group.Min(i => cuts[i].MinX), maxX = group.Max(i => cuts[i].MaxX);
                double minY = group.Min(i => cuts[i].MinY), maxY = group.Max(i => cuts[i].MaxY);
                return Math.Sqrt(Math.Pow(maxX - minX, 2) + Math.Pow(maxY - minY, 2)) < tiny;
            }).ToList();
            int stubs = groups.Where(group => !strays.Contains(group)).SelectMany(group => group).Count(i => Length(cuts[i]) < join);
            if (strays.Count + stubs > 0)
            {
                var first = strays.Count > 0 ? cuts[strays[0].First()] : cuts[groups.SelectMany(group => group).First(i => Length(cuts[i]) < join)];
                int count = strays.Count + stubs;
                problems.Add(count + " tiny " + (count == 1 ? "piece" : "pieces") + " (under " + Coordinate(tiny) + unit + ")" + where(first.MinX, first.MinY));
            }
            return problems;
        }

        private static double Length(Cut cut)
        {
            if (cut.Kind == Line || cut.Kind == Open) return Math.Sqrt(Math.Pow(cut.X2 - cut.X1, 2) + Math.Pow(cut.Y2 - cut.Y1, 2));
            if (cut.Kind == Arc || cut.Kind == Circle) return cut.R * (cut.A1 - cut.A0);
            return Double.MaxValue;
        }

        // Whether (x, y) lies on a line or arc, away from its ends.
        private static bool OnPiece(Cut cut, double x, double y, double join)
        {
            if (x < cut.MinX - join || x > cut.MaxX + join || y < cut.MinY - join || y > cut.MaxY + join) return false;
            if (cut.Kind == Line)
            {
                double dx = cut.X2 - cut.X1, dy = cut.Y2 - cut.Y1, length = dx * dx + dy * dy;
                if (length == 0) return false;
                double t = ((x - cut.X1) * dx + (y - cut.Y1) * dy) / length;
                if (t <= 0 || t >= 1) return false;
                return Math.Abs((x - cut.X1) * dy - (y - cut.Y1) * dx) / Math.Sqrt(length) <= join;
            }
            if (cut.Kind == Arc || cut.Kind == Circle)
            {
                if (Math.Abs(Math.Sqrt(Math.Pow(x - cut.Cx, 2) + Math.Pow(y - cut.Cy, 2)) - cut.R) > join) return false;
                return cut.Kind == Circle || Within(Math.Atan2(y - cut.Cy, x - cut.Cx), cut.A0, cut.A1);
            }
            return false;
        }

        private static bool Within(double angle, double a0, double a1)
        {
            angle = Normalize(angle);
            if (angle < a0) angle += 2 * Math.PI;
            return angle <= a1;
        }

        // Where two pieces run along each other for more than `join`, or null.
        private static double[] Overlap(Cut a, Cut b, double join)
        {
            if (a.Kind == Line && b.Kind == Line)
            {
                double dx = a.X2 - a.X1, dy = a.Y2 - a.Y1, length = Math.Sqrt(dx * dx + dy * dy);
                if (length < join) return null;
                double ux = dx / length, uy = dy / length;
                Func<double, double, double> off = (x, y) => Math.Abs((x - a.X1) * uy - (y - a.Y1) * ux);
                if (off(b.X1, b.Y1) > join || off(b.X2, b.Y2) > join) return null;
                double s1 = (b.X1 - a.X1) * ux + (b.Y1 - a.Y1) * uy, s2 = (b.X2 - a.X1) * ux + (b.Y2 - a.Y1) * uy;
                double low = Math.Max(0, Math.Min(s1, s2)), high = Math.Min(length, Math.Max(s1, s2));
                if (high - low <= join) return null;
                double middle = (low + high) / 2;
                return new[] { a.X1 + ux * middle, a.Y1 + uy * middle };
            }
            bool round = (a.Kind == Arc || a.Kind == Circle) && (b.Kind == Arc || b.Kind == Circle);
            if (!round || Math.Abs(a.Cx - b.Cx) > join || Math.Abs(a.Cy - b.Cy) > join || Math.Abs(a.R - b.R) > join) return null;
            // The angle both cover (b's span moved by a turn to line up with a's).
            double best = 0, bestAt = 0;
            foreach (double shift in new[] { -2 * Math.PI, 0, 2 * Math.PI })
            {
                double low = Math.Max(a.A0, b.A0 + shift), high = Math.Min(a.A1, b.A1 + shift);
                if (high - low > best) { best = high - low; bestAt = (low + high) / 2; }
            }
            if (best * Math.Max(a.R, 1e-12) <= join) return null;
            return new[] { a.Cx + a.R * Math.Cos(bestAt), a.Cy + a.R * Math.Sin(bestAt) };
        }

        private static string Coordinate(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
