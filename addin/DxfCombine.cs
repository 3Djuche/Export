using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RRay.Export
{
    // One DXF for every flat pattern of a part: the files laid out side by side, each labeled underneath.
    internal static partial class DxfBendLines
    {
        // Lays the finished flat-pattern files of one part out side by side, in rows, without overlapping, and writes
        // them as one DXF. The first file is the base; the others' layers, line types and text styles are added to it,
        // and their entities are moved into place with new handles. Each pattern can be labeled underneath.
        internal static List<string> Combine(IList<string> paths, IList<string> labels, string output)
        {
            var messages = new List<string>();
            var documents = paths.Select(path => Read(path)).ToList();
            // Combine mutates documents[0] in place; clear the single-entry cache before modifying it.
            lastDoc = null;
            lastDocPath = null;
            if (documents.Any(document => Entities(document).Any(placed => placed.Item.Type == "INSERT")))
                throw new InvalidOperationException("SolidWorks wrote these flat patterns with blocks, which can't be combined into one file.");
            var target = documents[0];
            if (documents.Skip(1).Any(document => (HeaderValue(document, "$ACADVER") ?? "") != (HeaderValue(target, "$ACADVER") ?? "")))
                throw new InvalidOperationException("The flat patterns came out in different DXF versions, so they can't be combined.");
            var boxes = documents.Select(document => Box(document)).ToList();
            var sizes = boxes.Where(box => box != null).Select(box => Math.Max(box[2] - box[0], box[3] - box[1])).ToList();
            if (sizes.Count == 0) throw new InvalidOperationException("The flat patterns are empty.");
            double largest = Math.Max(sizes.Max(), 1e-6);
            // Spacing and label size follow the parts, so they suit inch and millimeter files alike.
            double gap = largest * 0.1;
            bool labeled = labels != null && labels.Any(label => !String.IsNullOrWhiteSpace(label));
            double textHeight = Math.Max(largest * 0.025, gap * 0.2);
            double labelSpace = labeled ? textHeight * 2.5 : 0;
            // Each pattern gets a slot as wide as its label when the label is wider, centered on it, so labels can't
            // run into each other.
            var slots = boxes.Select((box, i) => {
                if (box == null || !labeled || String.IsNullOrWhiteSpace(labels[i])) return box;
                double half = Math.Max(box[2] - box[0], LabelWidth(labels[i].Trim(), textHeight)) / 2, middle = (box[0] + box[2]) / 2;
                return new[] { middle - half, box[1], middle + half, box[3] };
            }).ToList();
            var offsets = Layout(slots, gap, labelSpace);

            var handles = new Handles(target);
            var entities = target.Find("ENTITIES").Items;
            string owner = entities.Select(item => item.Get(330)).FirstOrDefault(value => value != null);
            double curSign = 1;
            foreach (var item in entities)
            {
                if (item.Type == "POLYLINE") curSign = Sign(item, entities);
                double itemSign = item.Type == "VERTEX" || item.Type == "SEQEND" ? curSign : Sign(item, entities);
                Translate(item, offsets[0][0], offsets[0][1], itemSign);
                if (item.Type == "SEQEND") curSign = 1;
            }
            for (int i = 1; i < documents.Count; i++)
            {
                if (boxes[i] == null) continue;
                MergeTables(target, documents[i], handles);
                var copied = new List<Item>();
                var renumbered = new Dictionary<string, string>();
                foreach (var item in documents[i].Find("ENTITIES").Items)
                {
                    var copy = new Item();
                    bool reactors = false;
                    foreach (var pair in item.Pairs)
                    {
                        // Reactors and extension dictionaries point into the other file's objects; they're left behind.
                        if (pair.Code == 102) { reactors = pair.Text.StartsWith("{", StringComparison.Ordinal); continue; }
                        if (reactors || pair.Code == 360) continue;
                        copy.Pairs.Add(new Pair(pair.RawCode, pair.Code, pair.Value));
                    }
                    var handle = copy.Pairs.FirstOrDefault(pair => pair.Code == 5);
                    if (handle != null)
                    {
                        if (handles.Enabled) { string fresh = handles.Next(); renumbered[handle.Text] = fresh; handle.Value = fresh; }
                        else copy.Pairs.Remove(handle);
                    }
                    copied.Add(copy);
                }
                // Owners: a polyline's vertices belong to the polyline (renumbered with it), everything else to model space.
                foreach (var copy in copied)
                    foreach (var pair in copy.Pairs.Where(pair => pair.Code == 330))
                    {
                        string mapped;
                        pair.Value = renumbered.TryGetValue(pair.Text, out mapped) ? mapped : owner ?? pair.Value;
                    }
                double copySign = 1;
                foreach (var copy in copied)
                {
                    if (copy.Type == "POLYLINE") copySign = Sign(copy, copied);
                    double itemSign = copy.Type == "VERTEX" || copy.Type == "SEQEND" ? copySign : Sign(copy, copied);
                    Translate(copy, offsets[i][0], offsets[i][1], itemSign);
                    if (copy.Type == "SEQEND") copySign = 1;
                }
                entities.AddRange(copied);
            }
            if (labeled)
            {
                EnsureLayer(target, handles, "LABELS", 7, "CONTINUOUS", -3);
                for (int i = 0; i < documents.Count; i++)
                {
                    if (boxes[i] == null || String.IsNullOrWhiteSpace(labels[i])) continue;
                    double x = boxes[i][0] + offsets[i][0] + (boxes[i][2] - boxes[i][0]) / 2;
                    double y = boxes[i][1] + offsets[i][1] - textHeight * 1.6;
                    entities.Add(Text(target, handles, owner, "LABELS", 7, x, y, textHeight, 0, labels[i].Trim()));
                }
            }
            if (boxes.Count(box => box == null) > 0) messages.Add((boxes.Count(box => box == null)) + " flat pattern file(s) were empty and left out.");
            // The drawing's extents, which viewers use to fit it on screen when they open it, now that it holds every pattern.
            var all = Box(target);
            if (all != null)
            {
                SetHeaderPoint(target, "$EXTMIN", all[0], all[1]);
                SetHeaderPoint(target, "$EXTMAX", all[2], all[3]);
            }
            Write(target, output);
            return messages;
        }

        // About how wide a label is: the STANDARD style's characters are up to about as wide as they are tall.
        internal static double LabelWidth(string text, double height)
        {
            return text.Length * height;
        }

        // Where each pattern goes: left to right in rows about as wide as the whole set is tall, top-aligned, with a
        // gap between patterns and room for a label under each. Returns the move (x, y) for each file.
        internal static List<double[]> Layout(IList<double[]> boxes, double gap, double labelSpace)
        {
            var present = boxes.Where(box => box != null).ToList();
            double area = present.Sum(box => (box[2] - box[0] + gap) * (box[3] - box[1] + gap + labelSpace));
            double limit = Math.Max(present.Max(box => box[2] - box[0]), Math.Sqrt(area) * 1.3);
            var offsets = new List<double[]>();
            double x = 0, top = 0, rowHeight = 0;
            foreach (var box in boxes)
            {
                if (box == null) { offsets.Add(new[] { 0.0, 0.0 }); continue; }
                double width = box[2] - box[0], height = box[3] - box[1];
                if (x > 0 && x + width > limit)
                {
                    x = 0;
                    top -= rowHeight + gap;
                    rowHeight = 0;
                }
                offsets.Add(new[] { x - box[0], top - height - box[1] });
                x += width + gap;
                rowHeight = Math.Max(rowHeight, height + labelSpace);
            }
            return offsets;
        }

        // Entities drawn in their own coordinate system (OCS). With the extrusion pointing down (0, 0, -1), which
        // SolidWorks writes for some arcs, the OCS x axis is the world's -x.
        private static readonly HashSet<string> OcsTypes = new HashSet<string> { "ARC", "CIRCLE", "LWPOLYLINE", "TEXT", "INSERT", "POLYLINE", "SOLID", "TRACE", "HATCH" };

        // Point codes that are directions or offsets, not places, so they don't move.
        private static bool Vector(string type, int code)
        {
            if (type == "ELLIPSE" || type == "MTEXT") return code == 11 || code == 21;
            if (type == "SPLINE") return code == 12 || code == 22 || code == 13 || code == 23;
            return false;
        }

        private static double Sign(Item item, IList<Item> siblings)
        {
            var holder = item;
            // A vertex follows its polyline's extrusion.
            if (item.Type == "VERTEX" || item.Type == "SEQEND")
            {
                int index = siblings.IndexOf(item);
                for (int i = index - 1; i >= 0; i--)
                    if (siblings[i].Type == "POLYLINE") { holder = siblings[i]; break; }
            }
            if (!OcsTypes.Contains(holder.Type)) return 1;
            double z = Parse(holder.Get(230) ?? "1");
            return z < 0 ? -1 : 1;
        }

        private static void Translate(Item item, double dx, double dy, double sign)
        {
            if (dx == 0 && dy == 0) return;
            foreach (var pair in item.Pairs)
            {
                if (pair.Code < 10 || pair.Code > 28 || (pair.Code > 18 && pair.Code < 20) || Vector(item.Type, pair.Code)) continue;
                double value = Parse(pair.Text);
                if (Double.IsNaN(value)) continue;
                pair.Value = Number(pair.Code < 20 ? value + sign * dx : value + dy);
            }
        }

        // The extent of a file's drawing: minimum x, y, maximum x, y; null when it has nothing in it.
        private static double[] Box(Document document)
        {
            double minX = Double.MaxValue, minY = Double.MaxValue, maxX = Double.MinValue, maxY = Double.MinValue;
            Action<double, double> add = (x, y) => {
                if (Double.IsNaN(x) || Double.IsNaN(y)) return;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            };
            var items = document.Find("ENTITIES").Items;
            // An old-style POLYLINE's vertices, with each one's bulge, until its SEQEND.
            var vertices = new List<double[]>();
            bool closedPolyline = false;
            double polylineSign = 1;
            foreach (var item in items)
            {
                if (item.Type == "POLYLINE")
                {
                    vertices.Clear();
                    closedPolyline = (ParseInt(item.Get(70)) & 1) != 0;
                    polylineSign = Sign(item, items);
                }
                if (item.Type == "SEQEND")
                {
                    AddBulges(vertices, closedPolyline, polylineSign, add);
                    vertices.Clear();
                    polylineSign = 1;
                    continue;
                }
                if (item.Type == "HATCH") continue;
                double sign = item.Type == "VERTEX" ? polylineSign : Sign(item, items);
                if (item.Type == "LWPOLYLINE") AddBulges(LightVertices(item), (ParseInt(item.Get(70)) & 1) != 0, sign, add);
                if (item.Type == "VERTEX")
                    vertices.Add(new[] { Parse(item.Get(10) ?? "NaN"), Parse(item.Get(20) ?? "NaN"), Parse(item.Get(42) ?? "0") });
                double radius = item.Type == "CIRCLE" || item.Type == "ARC" ? Parse(item.Get(40) ?? "0") : 0;
                if (item.Type == "ELLIPSE")
                {
                    double ax = Parse(item.Get(11) ?? "0"), ay = Parse(item.Get(21) ?? "0");
                    radius = Math.Sqrt(ax * ax + ay * ay);
                }
                var pending = new double?[9];
                foreach (var pair in item.Pairs)
                {
                    if (pair.Code >= 10 && pair.Code <= 18 && !Vector(item.Type, pair.Code)) pending[pair.Code - 10] = Parse(pair.Text);
                    else if (pair.Code >= 20 && pair.Code <= 28 && pending[pair.Code - 20].HasValue)
                    {
                        double x = sign * pending[pair.Code - 20].Value, y = Parse(pair.Text);
                        pending[pair.Code - 20] = null;
                        if (radius > 0) { add(x - radius, y - radius); add(x + radius, y + radius); }
                        else add(x, y);
                    }
                }
            }
            return minX == Double.MaxValue ? null : new[] { minX, minY, maxX, maxY };
        }

        private static int ParseInt(string text)
        {
            int value;
            return Int32.TryParse((text ?? "").Trim(), NumberStyles.Integer, Invariant, out value) ? value : 0;
        }

        // A lightweight polyline's vertices in order: x, y and the bulge of the segment that starts there.
        private static List<double[]> LightVertices(Item item)
        {
            var list = new List<double[]>();
            foreach (var pair in item.Pairs)
            {
                if (pair.Code == 10) list.Add(new[] { Parse(pair.Text), Double.NaN, 0 });
                else if (pair.Code == 20 && list.Count > 0) list[list.Count - 1][1] = Parse(pair.Text);
                else if (pair.Code == 42 && list.Count > 0) list[list.Count - 1][2] = Parse(pair.Text);
            }
            return list;
        }

        // A polyline segment with a bulge is an arc that can reach past its two ends; points along each such arc are
        // added to the extent. The bulge is the tangent of a quarter of the arc's angle, positive counterclockwise.
        private static void AddBulges(List<double[]> vertices, bool closed, double sign, Action<double, double> add)
        {
            int count = vertices.Count;
            for (int i = 0; i < count; i++)
            {
                if (i == count - 1 && !closed) break;
                var a = vertices[i];
                var b = vertices[(i + 1) % count];
                double bulge = a[2];
                if (Double.IsNaN(bulge) || Math.Abs(bulge) < 1e-12 || a.Take(2).Concat(b.Take(2)).Any(Double.IsNaN)) continue;
                double dx = b[0] - a[0], dy = b[1] - a[1], chord = Math.Sqrt(dx * dx + dy * dy);
                if (chord == 0) continue;
                // The center, off the chord's midpoint to its left (right for a clockwise arc).
                double offset = chord / 2 * (1 - bulge * bulge) / (2 * bulge);
                double cx = (a[0] + b[0]) / 2 - dy / chord * offset, cy = (a[1] + b[1]) / 2 + dx / chord * offset;
                double radius = Math.Sqrt((a[0] - cx) * (a[0] - cx) + (a[1] - cy) * (a[1] - cy));
                double start = Math.Atan2(a[1] - cy, a[0] - cx), sweep = 4 * Math.Atan(bulge);
                for (int step = 1; step < 32; step++)
                {
                    double angle = start + sweep * step / 32;
                    add(sign * (cx + radius * Math.Cos(angle)), cy + radius * Math.Sin(angle));
                }
            }
        }

        // Adds the other file's layers, line types and text styles that the target doesn't have yet.
        private static void MergeTables(Document target, Document source, Handles handles)
        {
            bool modern = Modern(target);
            foreach (var table in new[] { "LTYPE", "STYLE", "LAYER" })
            {
                int end;
                if (Table(target, table, out end) == null || Table(source, table, out end) == null) continue;
                var head = Table(source, table, out end);
                var items = source.Find("TABLES").Items;
                for (int i = items.IndexOf(head) + 1; i < end; i++)
                {
                    var record = items[i];
                    string name = record.Get(2);
                    if (record.Type != table || name == null || Record(target, table, name) != null) continue;
                    var copy = new Item();
                    bool reactors = false;
                    foreach (var pair in record.Pairs)
                    {
                        if (pair.Code == 102) { reactors = pair.Text.StartsWith("{", StringComparison.Ordinal); continue; }
                        if (reactors || pair.Code == 360 || pair.Code == 390 || pair.Code == 347 || pair.Code == 348) continue;
                        copy.Pairs.Add(new Pair(pair.RawCode, pair.Code, pair.Value));
                    }
                    int targetEnd;
                    var targetTable = Table(target, table, out targetEnd);
                    var handle = copy.Pairs.FirstOrDefault(pair => pair.Code == 5);
                    if (handle != null) { if (handles.Enabled) handle.Value = handles.Next(); else copy.Pairs.Remove(handle); }
                    foreach (var pair in copy.Pairs.Where(pair => pair.Code == 330)) pair.Value = targetTable.Get(5) ?? pair.Value;
                    if (modern && table == "LAYER")
                    {
                        var zero = Record(target, "LAYER", "0");
                        if (zero != null && zero.Get(390) != null) copy.Pairs.Add(new Pair(390, zero.Get(390)));
                    }
                    AddRecord(target, table, copy);
                }
            }
        }

        // A layer name DXF accepts.
        internal static string Clean(string name, string fallback)
        {
            var text = new string((name ?? "").Where(c => c > 31 && c < 127 && "<>/\\\":;?*|=,`".IndexOf(c) < 0).ToArray()).Trim();
            return text.Length == 0 ? fallback : text.Length > 64 ? text.Substring(0, 64) : text;
        }
    }
}
