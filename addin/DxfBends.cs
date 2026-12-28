using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RRay.Export
{
    // Bend lines in a flat-pattern DXF: lining up the model's bend lines with the file's, the notes, and the whole job.
    internal static partial class DxfBendLines
    {
        // How model points (meters, sketch coordinates) map into the file: x is mirrored when Flip is -1, then turned
        // and scaled, then moved.
        internal sealed class Placement
        {
            public double Scale, Cos, Sin, Flip, X, Y;
            public double[] Map(double x, double y)
            {
                double px = Flip * x;
                return new[] { Scale * (Cos * px - Sin * y) + X, Scale * (Sin * px + Cos * y) + Y };
            }
        }

        // Every placement that puts each file bend line on a model bend line and each model bend line under at least
        // one file bend line (SolidWorks splits a bend line where a cut crosses it). `scales` are the file units per
        // meter to try: 1000 for millimeters, 39.37 for inches.
        internal static List<Placement> FindPlacements(IList<double[]> model, IList<double[]> file, double[] scales)
        {
            var found = new List<Placement>();
            if (model.Count == 0 || file.Count == 0) return found;
            var longest = model.OrderByDescending(Length).First();
            double extent = Extent(file);
            double tolerance = Math.Max(extent * 2e-4, 1e-6);
            foreach (var scale in scales)
            {
                foreach (var flip in new[] { 1.0, -1.0 })
                {
                    double modelAngle = Math.Atan2(longest[3] - longest[1], flip * (longest[2] - longest[0]));
                    foreach (var line in file)
                    {
                        double fileAngle = Math.Atan2(line[3] - line[1], line[2] - line[0]);
                        foreach (var half in new[] { 0.0, Math.PI })
                        {
                            double turn = fileAngle - modelAngle + half;
                            var trial = new Placement { Scale = scale, Cos = Math.Cos(turn), Sin = Math.Sin(turn), Flip = flip };
                            var start = trial.Map(longest[0], longest[1]);
                            var finish = trial.Map(longest[2], longest[3]);
                            foreach (var corner in new[] { start, finish })
                            {
                                foreach (var end in new[] { new[] { line[0], line[1] }, new[] { line[2], line[3] } })
                                {
                                    var placement = new Placement { Scale = scale, Cos = trial.Cos, Sin = trial.Sin, Flip = flip,
                                        X = end[0] - corner[0], Y = end[1] - corner[1] };
                                    if (!found.Any(other => Same(other, placement, tolerance)) && Fits(placement, model, file, tolerance))
                                        found.Add(placement);
                                }
                            }
                        }
                    }
                }
                if (found.Count > 0) break;
            }
            return found;
        }

        private static bool Same(Placement a, Placement b, double tolerance)
        {
            return a.Scale == b.Scale && a.Flip == b.Flip && Math.Abs(a.Cos - b.Cos) < 1e-9 && Math.Abs(a.Sin - b.Sin) < 1e-9 &&
                Math.Abs(a.X - b.X) < tolerance && Math.Abs(a.Y - b.Y) < tolerance;
        }

        private static bool Fits(Placement placement, IList<double[]> model, IList<double[]> file, double tolerance)
        {
            var mapped = model.Select(line => {
                var a = placement.Map(line[0], line[1]);
                var b = placement.Map(line[2], line[3]);
                return new[] { a[0], a[1], b[0], b[1] };
            }).ToList();
            Func<double[], double[], bool> lies = (segment, on) =>
                Distance(segment[0], segment[1], on) <= tolerance && Distance(segment[2], segment[3], on) <= tolerance;
            return file.All(segment => mapped.Any(line => lies(segment, line))) && mapped.All(line => file.Any(segment => lies(segment, line)));
        }

        private static double Length(double[] line)
        {
            return Math.Sqrt((line[2] - line[0]) * (line[2] - line[0]) + (line[3] - line[1]) * (line[3] - line[1]));
        }

        private static double Extent(IList<double[]> lines)
        {
            double minX = lines.Min(line => Math.Min(line[0], line[2])), maxX = lines.Max(line => Math.Max(line[0], line[2]));
            double minY = lines.Min(line => Math.Min(line[1], line[3])), maxY = lines.Max(line => Math.Max(line[1], line[3]));
            return Math.Max(maxX - minX, maxY - minY);
        }

        // Distance from a point to a line segment.
        private static double Distance(double x, double y, double[] line)
        {
            double dx = line[2] - line[0], dy = line[3] - line[1];
            double length = dx * dx + dy * dy;
            double t = length == 0 ? 0 : Math.Max(0, Math.Min(1, ((x - line[0]) * dx + (y - line[1]) * dy) / length));
            double px = line[0] + t * dx - x, py = line[1] + t * dy - y;
            return Math.Sqrt(px * px + py * py);
        }

        // ---------- Notes ----------

        internal static string NoteText(string format, BendLine bend, bool inches)
        {
            string direction = bend.Direction == 1 ? "UP" : bend.Direction == 2 ? "DOWN" : "";
            string angle = Double.IsNaN(bend.Angle) ? "" : Math.Round(bend.Angle, 1).ToString("0.#", Invariant);
            double radius = bend.Radius * (inches ? 39.37007874015748 : 1000);
            string radiusText = Double.IsNaN(bend.Radius) ? "" : radius.ToString(inches ? "0.000" : "0.00", Invariant);
            // A blank field takes the symbol or letter typed next to it along (R, °).
            string text = format ?? "";
            text = Fill(text, "{direction}", direction);
            text = Fill(text, "{angle}", angle);
            text = Fill(text, "{radius}", radiusText);
            return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        }

        private static string Fill(string text, string field, string value)
        {
            if (value.Length > 0) return text.Replace(field, value);
            // Drop the field with a degree sign after it, or a single letter (R) before it.
            text = System.Text.RegularExpressions.Regex.Replace(text, System.Text.RegularExpressions.Regex.Escape(field) + "°?", "");
            return System.Text.RegularExpressions.Regex.Replace(text, @"(^|\s)[A-Za-z](?=\s|$)", "$1");
        }

        // DXF text: the degree sign as %%d, anything else outside ASCII as \U+XXXX.
        private static string DxfText(string text)
        {
            var result = new StringBuilder();
            foreach (char c in text)
            {
                if (c == '°') result.Append("%%d");
                else if (c < 32) result.Append(' ');
                else if (c > 126) result.Append("\\U+").Append(((int)c).ToString("X4", Invariant));
                else result.Append(c);
            }
            return result.ToString();
        }

        private static Item Text(Document document, Handles handles, string owner, string layer, int color, double x, double y,
            double height, double degrees, string text)
        {
            bool modern = Modern(document);
            var item = new Item();
            item.Pairs.Add(new Pair(0, "TEXT"));
            if (modern && handles.Enabled) item.Pairs.Add(new Pair(5, handles.Next()));
            if (modern && owner != null) item.Pairs.Add(new Pair(330, owner));
            if (modern) item.Pairs.Add(new Pair(100, "AcDbEntity"));
            item.Pairs.Add(new Pair(8, layer));
            item.Pairs.Add(new Pair(62, color.ToString(Invariant)));
            if (modern) item.Pairs.Add(new Pair(100, "AcDbText"));
            item.Pairs.Add(new Pair(10, Number(x)));
            item.Pairs.Add(new Pair(20, Number(y)));
            item.Pairs.Add(new Pair(30, "0.0"));
            item.Pairs.Add(new Pair(40, Number(height)));
            item.Pairs.Add(new Pair(1, DxfText(text)));
            item.Pairs.Add(new Pair(50, Number(degrees)));
            // Centered on the point.
            item.Pairs.Add(new Pair(72, "1"));
            item.Pairs.Add(new Pair(11, Number(x)));
            item.Pairs.Add(new Pair(21, Number(y)));
            item.Pairs.Add(new Pair(31, "0.0"));
            if (modern) item.Pairs.Add(new Pair(100, "AcDbText"));
            return item;
        }

        // ---------- The whole job ----------

        // Writes `output` from SolidWorks' two exports and returns notes on anything it couldn't do.
        internal static List<string> Finish(string withoutBends, string withBends, string output, BendStyle style, IList<BendLine> bends)
        {
            var without = Read(withoutBends);
            var document = Read(withBends);
            return FinishDocument(document, Difference(without, document), null, output, style, bends);
        }

        // Writes `output` from one export (with bend lines), finding the bend lines where the model's own bend lines
        // (from the flat pattern's sketch, in meters) fall in the file. SolidWorks usually writes the flat pattern in
        // its sketch's own coordinates, so that's tried first; otherwise every turn, flip and shift that puts each model
        // bend line on the file's lines is tried, and it's used only when all of them pick out the same lines (and, when
        // the bends differ, there's just one). Returns null when the bend lines can't be told apart for certain, so the
        // caller exports twice and tells them apart with Finish instead. This saves one export of most flat patterns.
        internal static List<string> FinishSingle(string withBends, string output, BendStyle style, IList<BendLine> bends)
        {
            if (bends == null || bends.Count == 0) return null;
            var document = Read(withBends);
            var lines = Entities(document).Where(placed => placed.Item.Type == "LINE").Select(placed => new {
                Placed = placed,
                Line = new[] { Parse(placed.Item.Get(10)), Parse(placed.Item.Get(20)), Parse(placed.Item.Get(11)), Parse(placed.Item.Get(21)) }
            }).Where(entry => entry.Line.All(value => !Double.IsNaN(value)) && Length(entry.Line) > 0).ToList();
            if (lines.Count == 0) return null;
            var model = bends.Select(bend => new[] { bend.X1, bend.Y1, bend.X2, bend.Y2 }).ToList();
            if (model.Any(line => line.Any(Double.IsNaN) || Length(line) <= 0)) return null;
            string units = HeaderValue(document, "$INSUNITS");
            double unitsPerMeter = units == "4" ? 1000 : units == "1" ? 39.37007874015748 : units == "6" ? 1 : units == "5" ? 100 : Double.NaN;
            var scales = Double.IsNaN(unitsPerMeter) ? new[] { 1000, 39.37007874015748 } : new[] { unitsPerMeter };
            var fileLines = lines.Select(entry => entry.Line).ToList();
            double tolerance = Math.Max(Extent(fileLines) * 2e-4, 1e-6);

            // The file lines on the model's bend lines under a placement, when every model bend line has one.
            Func<Placement, List<int>> onBends = placement => {
                var mapped = model.Select(line => {
                    var a = placement.Map(line[0], line[1]);
                    var b = placement.Map(line[2], line[3]);
                    return new[] { a[0], a[1], b[0], b[1] };
                }).ToList();
                Func<double[], double[], bool> lies = (segment, on) =>
                    Distance(segment[0], segment[1], on) <= tolerance && Distance(segment[2], segment[3], on) <= tolerance;
                var found = Enumerable.Range(0, fileLines.Count).Where(i => mapped.Any(line => lies(fileLines[i], line))).ToList();
                return mapped.All(line => found.Any(i => lies(fileLines[i], line))) ? found : null;
            };
            Func<Placement, List<int>, List<string>> finish = (placement, found) =>
                FinishDocument(document, found.Select(i => lines[i].Placed).ToList(), placement, output, style, bends);

            foreach (var scale in scales)
            {
                var straight = new Placement { Scale = scale, Cos = 1, Sin = 0, Flip = 1 };
                var found = onBends(straight);
                if (found != null) return finish(straight, found);
            }

            bool alike = bends.Select(bend => Math.Round(bend.Angle, 3) + "|" + Math.Round(bend.Radius, 7) + "|" + bend.Direction).Distinct().Count() == 1;
            var longest = model.OrderByDescending(Length).First();
            foreach (var scale in scales)
            {
                var placements = new List<Placement>();
                List<int> chosen = null;
                bool ambiguous = false;
                foreach (var flip in new[] { 1.0, -1.0 })
                {
                    double modelAngle = Math.Atan2(longest[3] - longest[1], flip * (longest[2] - longest[0]));
                    foreach (var line in fileLines)
                    {
                        if (Math.Abs(Length(line) - Length(longest) * scale) > tolerance && Length(line) > Length(longest) * scale) continue;
                        double fileAngle = Math.Atan2(line[3] - line[1], line[2] - line[0]);
                        foreach (var half in new[] { 0.0, Math.PI })
                        {
                            double turn = fileAngle - modelAngle + half;
                            var trial = new Placement { Scale = scale, Cos = Math.Cos(turn), Sin = Math.Sin(turn), Flip = flip };
                            foreach (var corner in new[] { trial.Map(longest[0], longest[1]), trial.Map(longest[2], longest[3]) })
                                foreach (var end in new[] { new[] { line[0], line[1] }, new[] { line[2], line[3] } })
                                {
                                    var placement = new Placement { Scale = scale, Cos = trial.Cos, Sin = trial.Sin, Flip = flip,
                                        X = end[0] - corner[0], Y = end[1] - corner[1] };
                                    if (placements.Any(other => Same(other, placement, tolerance))) continue;
                                    var found = onBends(placement);
                                    if (found == null) continue;
                                    placements.Add(placement);
                                    if (chosen == null) chosen = found;
                                    else if (!chosen.SequenceEqual(found)) ambiguous = true;
                                }
                        }
                    }
                }
                if (chosen == null) continue;
                if (ambiguous || (placements.Count > 1 && !alike)) return null;
                return finish(placements[0], chosen);
            }
            return null;
        }

        // Restyles the bend lines (`added`) and adds the notes, then writes `output`. `known` is where the model's bend
        // lines are in the file, when that's already known; otherwise it's worked out from the bend lines found.
        private static List<string> FinishDocument(Document document, List<Placed> added, Placement known, string output, BendStyle style, IList<BendLine> bends)
        {
            var messages = new List<string>();
            if (added.Count == 0)
            {
                messages.Add("SolidWorks wrote no bend lines.");
                Write(document, output);
                return messages;
            }
            bool modern = Modern(document);
            var handles = new Handles(document);
            if (style.Restyle && !modern && style.Lineweight != -3) messages.Add("Line weights need DXF R2000 or later, so this R12-R14 file has none.");

            // Units: from the header when it says, else from how the bend lines lined up (below), else inches.
            string units = HeaderValue(document, "$INSUNITS");
            double unitsPerMeter = units == "4" ? 1000 : units == "1" ? 39.37007874015748 : units == "6" ? 1 : units == "5" ? 100 : Double.NaN;

            // Lines found between the two exports, as segments, for lining up the notes.
            var segments = added.Where(placed => placed.Item.Type == "LINE").Select(placed => new[] {
                Parse(placed.Item.Get(10)), Parse(placed.Item.Get(20)), Parse(placed.Item.Get(11)), Parse(placed.Item.Get(21)) })
                .Where(line => line.All(value => !Double.IsNaN(value))).ToList();

            bool needPlacement = style.Notes || (style.Restyle && style.SplitDirection);
            Placement placement = null;
            if (needPlacement && known != null) placement = known;
            else if (needPlacement)
            {
                if (bends == null || bends.Count == 0) { if (style.Notes) messages.Add("No bend notes: SolidWorks didn't report this flat pattern's bends."); }
                else if (segments.Count == 0) { if (style.Notes) messages.Add("No bend notes: the bend lines in the file aren't straight lines."); }
                else
                {
                    var scales = Double.IsNaN(unitsPerMeter) ? new[] { 1000, 39.37007874015748, 1, 100 } : new[] { unitsPerMeter };
                    var model = bends.Select(bend => new[] { bend.X1, bend.Y1, bend.X2, bend.Y2 }).ToList();
                    var placements = FindPlacements(model, segments, scales);
                    // SolidWorks normally writes the flat pattern in its own sketch coordinates; when that fits, it's the one.
                    double tolerance = Math.Max(Extent(segments) * 2e-4, 1e-6);
                    var exact = placements.FirstOrDefault(candidate => candidate.Flip == 1 && candidate.Cos > 0.999999999 &&
                        Math.Abs(candidate.X) <= tolerance && Math.Abs(candidate.Y) <= tolerance);
                    if (exact != null) placement = exact;
                    else if (placements.Count == 0) { if (style.Notes) messages.Add("No bend notes: the model's bend lines didn't line up with the file's."); }
                    else if (placements.Select(candidate => Labels(candidate, bends, style)).Distinct().Count() > 1)
                    {
                        if (style.Notes) messages.Add("No bend notes: the flat pattern is symmetric, so which note goes on which bend couldn't be told.");
                    }
                    else placement = placements[0];
                }
            }
            if (Double.IsNaN(unitsPerMeter)) unitsPerMeter = placement != null ? placement.Scale : 39.37007874015748;
            double unitsPerMm = unitsPerMeter / 1000;

            string layer = Clean(style.Layer, "BEND");
            if (style.Restyle)
            {
                string linetype = EnsureLinetype(document, handles, style.Linetype, unitsPerMm, messages);
                EnsureLayer(document, handles, layer, style.Color, linetype, style.Lineweight);
                bool split = style.SplitDirection && placement != null && bends != null && bends.Count > 0;
                string downLayer = null, downLinetype = null;
                List<Tuple<double[], int>> mappedBends = null;
                double matchTolerance = 0;
                if (split)
                {
                    downLayer = Clean(style.DownLayer, "BEND_DOWN");
                    downLinetype = EnsureLinetype(document, handles, style.DownLinetype, unitsPerMm, messages);
                    EnsureLayer(document, handles, downLayer, style.DownColor, downLinetype, style.Lineweight);
                    mappedBends = bends.Select(bend => {
                        var a = placement.Map(bend.X1, bend.Y1);
                        var b = placement.Map(bend.X2, bend.Y2);
                        return Tuple.Create(new[] { a[0], a[1], b[0], b[1] }, bend.Direction);
                    }).ToList();
                    matchTolerance = segments.Count > 0 ? Math.Max(Extent(segments) * 2e-4, 1e-6) : 1e-4;
                }
                foreach (var placed in added)
                {
                    bool isDown = false;
                    if (split && placed.Item.Type == "LINE")
                    {
                        double x1 = Parse(placed.Item.Get(10)), y1 = Parse(placed.Item.Get(20));
                        double x2 = Parse(placed.Item.Get(11)), y2 = Parse(placed.Item.Get(21));
                        if (!Double.IsNaN(x1 + y1 + x2 + y2))
                        {
                            double mx = (x1 + x2) / 2, my = (y1 + y2) / 2;
                            var match = mappedBends.FirstOrDefault(entry => Distance(mx, my, entry.Item1) <= matchTolerance);
                            if (match != null && match.Item2 == 2) isDown = true;
                        }
                    }
                    if (isDown) Restyle(placed.Item, downLayer, style.DownColor, downLinetype, style.Lineweight, modern);
                    else Restyle(placed.Item, layer, style.Color, linetype, style.Lineweight, modern);
                }
            }

            if (style.Notes && placement != null)
            {
                string notesLayer = layer + "_NOTES";
                EnsureLayer(document, handles, notesLayer, style.Color, "CONTINUOUS", -3);
                bool inches = Math.Abs(unitsPerMeter - 39.37007874015748) < 1e-6;
                double height = Math.Max(0.1, style.NoteHeight) * unitsPerMm;
                // Notes go where the bend lines are: in ENTITIES, or in the block that holds them.
                var host = added[0].Section;
                var hostItems = host.Items;
                int insertAt = hostItems.IndexOf(added.Last(placed => placed.Section == host).Item) + 1;
                string owner = added[0].Item.Get(330);
                foreach (var bend in Distinct(bends))
                {
                    string text = NoteText(style.NoteFormat, bend, inches);
                    if (text.Length == 0) continue;
                    var a = placement.Map(bend.X1, bend.Y1);
                    var b = placement.Map(bend.X2, bend.Y2);
                    double degrees = Math.Atan2(b[1] - a[1], b[0] - a[0]) * 180 / Math.PI;
                    // Readable: never upside down.
                    if (degrees > 90.0001) degrees -= 180; else if (degrees <= -90) degrees += 180;
                    double radians = degrees * Math.PI / 180;
                    // Just above the line, on its left as read.
                    double x = (a[0] + b[0]) / 2 - Math.Sin(radians) * height * 0.9;
                    double y = (a[1] + b[1]) / 2 + Math.Cos(radians) * height * 0.9;
                    hostItems.Insert(insertAt++, Text(document, handles, owner, notesLayer, style.Color, x, y, height, degrees, text));
                }
            }
            Write(document, output);
            return messages;
        }

        // One note per bend: when SolidWorks splits a bend line, its pieces share the bend's name.
        private static IEnumerable<BendLine> Distinct(IList<BendLine> bends)
        {
            return bends.GroupBy(bend => bend.Bend.Length > 0 ? bend.Bend : Guid.NewGuid().ToString())
                .Select(group => group.OrderByDescending(bend => Length(new[] { bend.X1, bend.Y1, bend.X2, bend.Y2 })).First());
        }

        // Where each note would go, to tell whether two placements put different notes in the same place.
        private static string Labels(Placement placement, IList<BendLine> bends, BendStyle style)
        {
            return String.Join(";", Distinct(bends).Select(bend => {
                var a = placement.Map(bend.X1, bend.Y1);
                var b = placement.Map(bend.X2, bend.Y2);
                return Math.Round((a[0] + b[0]) / 2, 3).ToString(Invariant) + "," + Math.Round((a[1] + b[1]) / 2, 3).ToString(Invariant) + "=" +
                    NoteText(style.NoteFormat, bend, false);
            }).OrderBy(text => text, StringComparer.Ordinal));
        }
    }
}
