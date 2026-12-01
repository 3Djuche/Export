using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AutoExport
{
    // How bend lines look in a flat-pattern DXF, and whether they get notes.
    internal sealed class BendStyle
    {
        // Put the bend lines on their own layer with the color, line type and weight below.
        public bool Restyle = true;
        public string Layer = "BEND";
        // AutoCAD color index (1 red ... 7 white/black); 256 leaves it to the layer.
        public int Color = 1;
        // CONTINUOUS, DASHED, CENTER, PHANTOM or HIDDEN.
        public string Linetype = "CONTINUOUS";
        // In hundredths of a millimeter, from the DXF set (25 = 0.25 mm); -3 leaves SolidWorks' default.
        public int Lineweight = 25;
        public bool Notes;
        // Text height in millimeters, converted to the file's units.
        public double NoteHeight = 3;
        // {direction} {angle} {radius}; "°" is written as the DXF degree code.
        public string NoteFormat = "{direction} {angle}° R{radius}";
    }

    // One bend line of the flat pattern as SolidWorks reports it: its ends (meters, in the flat pattern's sketch), and
    // its direction (1 up, 2 down, 0 unknown), angle (degrees) and inner radius (meters), NaN when unknown.
    internal sealed class BendLine
    {
        public double X1, Y1, X2, Y2;
        public int Direction;
        public double Angle = Double.NaN;
        public double Radius = Double.NaN;
        public string Bend = "";
    }

    // Finishes a flat-pattern DXF that SolidWorks wrote straight from the part. SolidWorks can't be told how to draw
    // bend lines (or add bend notes) without its mapping dialog, so the flat pattern is exported twice, without and
    // with bend lines: whatever is only in the second file is a bend line. Those are put on their own layer with the
    // chosen color, line type and line weight, and, when asked, each bend gets a note (UP 90° R0.030) at its line.
    // Notes are placed only when the model's bend lines can be lined up with the ones in the file, so a note never
    // lands on the wrong bend.
    internal static class DxfBendLines
    {
        private sealed class Pair
        {
            public string RawCode;
            public int Code;
            public string Value;
            public Pair(int code, string value) { Code = code; Value = value; RawCode = code.ToString(CultureInfo.InvariantCulture).PadLeft(3); }
            public Pair(string rawCode, int code, string value) { RawCode = rawCode; Code = code; Value = value; }
            public string Text { get { return Value.Trim(); } }
        }

        // Everything from one code-0 pair to the next: an entity, a table record, a BLOCK or ENDBLK, and so on.
        private sealed class Item
        {
            public List<Pair> Pairs = new List<Pair>();
            public string Type { get { return Pairs.Count > 0 ? Pairs[0].Text : ""; } }
            public string Get(int code)
            {
                var pair = Pairs.FirstOrDefault(candidate => candidate.Code == code);
                return pair == null ? null : pair.Text;
            }
        }

        private sealed class Section
        {
            public string Name = "";
            public List<Pair> Head = new List<Pair>();
            // The HEADER section is kept as pairs; every other section as items.
            public List<Pair> Raw = new List<Pair>();
            public List<Item> Items = new List<Item>();
            public Pair End;
        }

        private sealed class Document
        {
            public List<object> Parts = new List<object>();
            public IEnumerable<Section> Sections { get { return Parts.OfType<Section>(); } }
            public Section Find(string name) { return Sections.FirstOrDefault(section => section.Name == name); }
        }

        // DXF text up to R2006 is in the drawing's code page and later in UTF-8. Reading and writing as Latin-1 keeps
        // every byte as it was; everything added here is plain ASCII.
        private static readonly Encoding Bytes = Encoding.GetEncoding(28591);
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        private static Document Read(string path)
        {
            var text = File.ReadAllText(path, Bytes);
            if (text.StartsWith("AutoCAD Binary DXF", StringComparison.Ordinal))
                throw new InvalidOperationException("SolidWorks wrote a binary DXF, which can't be finished; turn off binary DXF in its export options.");
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var pairs = new List<Pair>();
            for (int i = 0; i + 1 < lines.Length; i += 2)
            {
                int code;
                if (!Int32.TryParse(lines[i].Trim(), NumberStyles.Integer, Invariant, out code))
                    throw new InvalidOperationException("The DXF couldn't be read (line " + (i + 1) + ").");
                pairs.Add(new Pair(lines[i], code, lines[i + 1]));
            }
            var document = new Document();
            int index = 0;
            while (index < pairs.Count)
            {
                var pair = pairs[index];
                if (pair.Code == 0 && pair.Text == "SECTION" && index + 1 < pairs.Count && pairs[index + 1].Code == 2)
                {
                    var section = new Section { Name = pairs[index + 1].Text };
                    section.Head.Add(pair);
                    section.Head.Add(pairs[index + 1]);
                    index += 2;
                    Item item = null;
                    while (index < pairs.Count && !(pairs[index].Code == 0 && pairs[index].Text == "ENDSEC"))
                    {
                        var next = pairs[index++];
                        if (section.Name == "HEADER") { section.Raw.Add(next); continue; }
                        if (next.Code == 0 || item == null)
                        {
                            item = new Item();
                            section.Items.Add(item);
                        }
                        item.Pairs.Add(next);
                    }
                    if (index < pairs.Count) section.End = pairs[index++];
                    document.Parts.Add(section);
                }
                else
                {
                    document.Parts.Add(pair);
                    index++;
                }
            }
            if (document.Find("ENTITIES") == null) throw new InvalidOperationException("The DXF has no ENTITIES section.");
            return document;
        }

        private static void Write(Document document, string path)
        {
            var text = new StringBuilder();
            Action<Pair> add = pair => text.Append(pair.RawCode).Append("\r\n").Append(pair.Value).Append("\r\n");
            foreach (var part in document.Parts)
            {
                var section = part as Section;
                if (section == null) { add((Pair)part); continue; }
                section.Head.ForEach(add);
                section.Raw.ForEach(add);
                foreach (var item in section.Items) item.Pairs.ForEach(add);
                if (section.End != null) add(section.End);
            }
            File.WriteAllText(path, text.ToString(), Bytes);
        }

        private static string HeaderValue(Document document, string variable)
        {
            var header = document.Find("HEADER");
            if (header == null) return null;
            for (int i = 0; i + 1 < header.Raw.Count; i++)
                if (header.Raw[i].Code == 9 && header.Raw[i].Text == variable) return header.Raw[i + 1].Text;
            return null;
        }

        private static void SetHeaderValue(Document document, string variable, string value)
        {
            var header = document.Find("HEADER");
            if (header == null) return;
            for (int i = 0; i + 1 < header.Raw.Count; i++)
                if (header.Raw[i].Code == 9 && header.Raw[i].Text == variable) { header.Raw[i + 1].Value = value; return; }
        }

        // Sets a point variable ($EXTMIN, $EXTMAX) in the header, adding it if the header doesn't have it.
        private static void SetHeaderPoint(Document document, string variable, double x, double y)
        {
            var header = document.Find("HEADER");
            if (header == null) return;
            int index = header.Raw.FindIndex(pair => pair.Code == 9 && pair.Text == variable);
            if (index < 0)
            {
                header.Raw.Add(new Pair(9, variable));
                header.Raw.Add(new Pair(10, Number(x)));
                header.Raw.Add(new Pair(20, Number(y)));
                header.Raw.Add(new Pair(30, "0.0"));
                return;
            }
            for (int i = index + 1; i < header.Raw.Count && header.Raw[i].Code != 9; i++)
            {
                if (header.Raw[i].Code == 10) header.Raw[i].Value = Number(x);
                else if (header.Raw[i].Code == 20) header.Raw[i].Value = Number(y);
            }
        }

        // AC1015 (R2000) and later carry line weights, handles and subclass markers.
        private static bool Modern(Document document)
        {
            var version = HeaderValue(document, "$ACADVER") ?? "AC1009";
            return String.CompareOrdinal(version, "AC1015") >= 0;
        }

        // A drawing entity, with where it sits: in ENTITIES, or inside a block (whose ENDBLK it comes before).
        private sealed class Placed
        {
            public Item Item;
            public Section Section;
        }

        private static readonly HashSet<string> NotEntities = new HashSet<string> { "BLOCK", "ENDBLK", "SECTION", "ENDSEC", "EOF" };

        private static List<Placed> Entities(Document document)
        {
            var list = new List<Placed>();
            foreach (var name in new[] { "BLOCKS", "ENTITIES" })
            {
                var section = document.Find(name);
                if (section == null) continue;
                foreach (var item in section.Items)
                    if (!NotEntities.Contains(item.Type)) list.Add(new Placed { Item = item, Section = section });
            }
            return list;
        }

        // What makes two entities the same drawing, leaving out handles, owners and how they're drawn.
        private static readonly HashSet<int> StyleCodes = new HashSet<int> { 5, 6, 8, 48, 62, 102, 330, 347, 348, 360, 370, 390, 420, 430, 440 };

        private static string Key(Item item)
        {
            var text = new StringBuilder(item.Type);
            bool reactors = false;
            foreach (var pair in item.Pairs.Skip(1))
            {
                if (pair.Code == 102) { reactors = pair.Text.StartsWith("{", StringComparison.Ordinal); continue; }
                if (reactors || StyleCodes.Contains(pair.Code)) continue;
                text.Append('|').Append(pair.Code).Append(':').Append(pair.Text);
            }
            return text.ToString();
        }

        // The entities in `with` that aren't in `without`: the bend lines.
        private static List<Placed> Difference(Document without, Document with)
        {
            var counts = new Dictionary<string, int>();
            foreach (var placed in Entities(without))
            {
                string key = Key(placed.Item);
                int count;
                counts.TryGetValue(key, out count);
                counts[key] = count + 1;
            }
            var added = new List<Placed>();
            foreach (var placed in Entities(with))
            {
                string key = Key(placed.Item);
                int count;
                if (counts.TryGetValue(key, out count) && count > 0) counts[key] = count - 1;
                else added.Add(placed);
            }
            return added;
        }

        private static string Number(double value)
        {
            return value.ToString("0.0##########", Invariant);
        }

        private static double Parse(string text)
        {
            double value;
            return Double.TryParse(text, NumberStyles.Float, Invariant, out value) ? value : Double.NaN;
        }

        // ---------- Handles, layers and line types ----------

        private sealed class Handles
        {
            private readonly Document document;
            private long next;
            public readonly bool Enabled;
            public Handles(Document document)
            {
                this.document = document;
                var seed = HeaderValue(document, "$HANDSEED");
                Enabled = seed != null && Int64.TryParse(seed, NumberStyles.HexNumber, Invariant, out next) && next > 0;
            }
            public string Next()
            {
                string handle = next.ToString("X", Invariant);
                next++;
                SetHeaderValue(document, "$HANDSEED", next.ToString("X", Invariant));
                return handle;
            }
        }

        // The TABLE item for `name` (LAYER, LTYPE) and the index of its ENDTAB, or null.
        private static Item Table(Document document, string name, out int end)
        {
            end = -1;
            var tables = document.Find("TABLES");
            if (tables == null) return null;
            for (int i = 0; i < tables.Items.Count; i++)
            {
                var item = tables.Items[i];
                if (item.Type != "TABLE" || item.Get(2) != name) continue;
                for (int j = i + 1; j < tables.Items.Count; j++)
                    if (tables.Items[j].Type == "ENDTAB") { end = j; return item; }
                return null;
            }
            return null;
        }

        private static Item Record(Document document, string table, string name)
        {
            int end;
            var head = Table(document, table, out end);
            if (head == null) return null;
            var items = document.Find("TABLES").Items;
            int start = items.IndexOf(head);
            for (int i = start + 1; i < end; i++)
                if (items[i].Type == table && String.Equals(items[i].Get(2), name, StringComparison.OrdinalIgnoreCase)) return items[i];
            return null;
        }

        private static void AddRecord(Document document, string table, Item record)
        {
            int end;
            var head = Table(document, table, out end);
            var items = document.Find("TABLES").Items;
            items.Insert(end, record);
            var count = head.Pairs.FirstOrDefault(pair => pair.Code == 70);
            int value;
            if (count != null && Int32.TryParse(count.Text, out value)) count.Value = (value + 1).ToString(Invariant).PadLeft(6);
        }

        // Dash patterns in millimeters (negative: gap), scaled to the file's units.
        private static readonly Dictionary<string, KeyValuePair<string, double[]>> Patterns = new Dictionary<string, KeyValuePair<string, double[]>> {
            { "DASHED", new KeyValuePair<string, double[]>("Dashed __ __ __", new[] { 6.0, -3.0 }) },
            { "HIDDEN", new KeyValuePair<string, double[]>("Hidden _ _ _", new[] { 3.0, -1.5 }) },
            { "CENTER", new KeyValuePair<string, double[]>("Center ____ _ ____", new[] { 12.0, -3.0, 3.0, -3.0 }) },
            { "PHANTOM", new KeyValuePair<string, double[]>("Phantom ____ _ _ ____", new[] { 12.0, -3.0, 3.0, -3.0, 3.0, -3.0 }) }
        };

        // Makes sure the line type exists. CONTINUOUS (and BYLAYER) always do. Returns the name to use.
        private static string EnsureLinetype(Document document, Handles handles, string name, double unitsPerMm, List<string> messages)
        {
            name = (name ?? "CONTINUOUS").ToUpperInvariant();
            if (name == "CONTINUOUS" || name == "BYLAYER" || Record(document, "LTYPE", name) != null) return name;
            KeyValuePair<string, double[]> pattern;
            int end;
            if (!Patterns.TryGetValue(name, out pattern) || Table(document, "LTYPE", out end) == null)
            {
                messages.Add("The " + name + " line type couldn't be added, so bend lines are continuous.");
                return "CONTINUOUS";
            }
            var record = new Item();
            record.Pairs.Add(new Pair(0, "LTYPE"));
            bool modern = Modern(document);
            if (modern && handles.Enabled)
            {
                record.Pairs.Add(new Pair(5, handles.Next()));
                var table = Table(document, "LTYPE", out end);
                if (table.Get(5) != null) record.Pairs.Add(new Pair(330, table.Get(5)));
            }
            if (modern)
            {
                record.Pairs.Add(new Pair(100, "AcDbSymbolTableRecord"));
                record.Pairs.Add(new Pair(100, "AcDbLinetypeTableRecord"));
            }
            record.Pairs.Add(new Pair(2, name));
            record.Pairs.Add(new Pair(70, "0"));
            record.Pairs.Add(new Pair(3, pattern.Key));
            record.Pairs.Add(new Pair(72, "65"));
            record.Pairs.Add(new Pair(73, pattern.Value.Length.ToString(Invariant)));
            record.Pairs.Add(new Pair(40, Number(pattern.Value.Sum(length => Math.Abs(length)) * unitsPerMm)));
            foreach (var length in pattern.Value)
            {
                record.Pairs.Add(new Pair(49, Number(length * unitsPerMm)));
                if (modern) record.Pairs.Add(new Pair(74, "0"));
            }
            AddRecord(document, "LTYPE", record);
            return name;
        }

        // Makes the layer (or updates it) with the color, line type and line weight.
        private static void EnsureLayer(Document document, Handles handles, string name, int color, string linetype, int lineweight)
        {
            bool modern = Modern(document);
            int layerColor = color >= 1 && color <= 255 ? color : 7;
            var existing = Record(document, "LAYER", name);
            if (existing != null)
            {
                SetCode(existing, 62, layerColor.ToString(Invariant), 2);
                SetCode(existing, 6, linetype, 62);
                if (modern && lineweight != -3) SetCode(existing, 370, lineweight.ToString(Invariant), 6);
                return;
            }
            int end;
            if (Table(document, "LAYER", out end) == null) return;
            var record = new Item();
            record.Pairs.Add(new Pair(0, "LAYER"));
            if (modern && handles.Enabled)
            {
                record.Pairs.Add(new Pair(5, handles.Next()));
                var table = Table(document, "LAYER", out end);
                if (table.Get(5) != null) record.Pairs.Add(new Pair(330, table.Get(5)));
            }
            if (modern)
            {
                record.Pairs.Add(new Pair(100, "AcDbSymbolTableRecord"));
                record.Pairs.Add(new Pair(100, "AcDbLayerTableRecord"));
            }
            record.Pairs.Add(new Pair(2, name));
            record.Pairs.Add(new Pair(70, "0"));
            record.Pairs.Add(new Pair(62, layerColor.ToString(Invariant)));
            record.Pairs.Add(new Pair(6, linetype));
            if (modern)
            {
                record.Pairs.Add(new Pair(370, (lineweight == -3 ? -3 : lineweight).ToString(Invariant)));
                // Layer 0's plot style, which a new layer shares.
                var zero = Record(document, "LAYER", "0");
                var plotStyle = zero == null ? null : zero.Get(390);
                if (plotStyle != null) record.Pairs.Add(new Pair(390, plotStyle));
            }
            AddRecord(document, "LAYER", record);
        }

        // Sets `code` on a table record, adding it after the pair with code `after` if it's missing.
        private static void SetCode(Item item, int code, string value, int after)
        {
            var pair = item.Pairs.FirstOrDefault(candidate => candidate.Code == code);
            if (pair != null) { pair.Value = value; return; }
            int index = item.Pairs.FindIndex(candidate => candidate.Code == after);
            item.Pairs.Insert(index < 0 ? item.Pairs.Count : index + 1, new Pair(code, value));
        }

        // Puts an entity on `layer` with its own color, line type and (R2000 and later) line weight.
        private static void Restyle(Item item, string layer, int color, string linetype, int lineweight, bool modern)
        {
            int layerIndex = item.Pairs.FindIndex(pair => pair.Code == 8);
            if (layerIndex < 0)
            {
                layerIndex = Math.Max(1, item.Pairs.FindIndex(pair => pair.Code == 100 && pair.Text == "AcDbEntity") + 1);
                item.Pairs.Insert(layerIndex, new Pair(8, layer));
            }
            else item.Pairs[layerIndex].Value = layer;
            // The common entity codes run until the entity's own subclass marker or its first coordinate.
            int end = layerIndex + 1;
            while (end < item.Pairs.Count)
            {
                int code = item.Pairs[end].Code;
                if (code == 100 || code == 39 || (code >= 10 && code <= 59)) break;
                end++;
            }
            for (int i = end - 1; i > layerIndex; i--)
            {
                int code = item.Pairs[i].Code;
                if (code == 6 || code == 62 || code == 370 || code == 420 || code == 430 || code == 440) item.Pairs.RemoveAt(i);
            }
            var added = new List<Pair> { new Pair(6, linetype), new Pair(62, color.ToString(Invariant)) };
            if (modern && lineweight != -3) added.Add(new Pair(370, lineweight.ToString(Invariant)));
            item.Pairs.InsertRange(layerIndex + 1, added);
        }

        // ---------- Lining up the model's bend lines with the file's ----------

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

            Placement placement = null;
            if (style.Notes && known != null) placement = known;
            else if (style.Notes)
            {
                if (bends == null || bends.Count == 0) messages.Add("No bend notes: SolidWorks didn't report this flat pattern's bends.");
                else if (segments.Count == 0) messages.Add("No bend notes: the bend lines in the file aren't straight lines.");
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
                    else if (placements.Count == 0) messages.Add("No bend notes: the model's bend lines didn't line up with the file's.");
                    else if (placements.Select(candidate => Labels(candidate, bends, style)).Distinct().Count() > 1)
                        messages.Add("No bend notes: the flat pattern is symmetric, so which note goes on which bend couldn't be told.");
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
                foreach (var placed in added) Restyle(placed.Item, layer, style.Color, linetype, style.Lineweight, modern);
            }

            if (placement != null)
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

        // ---------- One file for every flat pattern of a part ----------

        // Lays the finished flat-pattern files of one part out side by side, in rows, without overlapping, and writes
        // them as one DXF. The first file is the base; the others' layers, line types and text styles are added to it,
        // and their entities are moved into place with new handles. Each pattern can be labeled underneath.
        internal static List<string> Combine(IList<string> paths, IList<string> labels, string output)
        {
            var messages = new List<string>();
            var documents = paths.Select(path => Read(path)).ToList();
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
            foreach (var item in entities) Translate(item, offsets[0][0], offsets[0][1], entities);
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
                foreach (var copy in copied) Translate(copy, offsets[i][0], offsets[i][1], copied);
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

        private static void Translate(Item item, double dx, double dy, IList<Item> siblings)
        {
            if (dx == 0 && dy == 0) return;
            double sign = Sign(item, siblings);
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
            foreach (var item in items)
            {
                if (item.Type == "POLYLINE") { vertices.Clear(); closedPolyline = (ParseInt(item.Get(70)) & 1) != 0; }
                if (item.Type == "SEQEND")
                {
                    AddBulges(vertices, closedPolyline, Sign(item, items), add);
                    vertices.Clear();
                    continue;
                }
                if (item.Type == "HATCH") continue;
                double sign = Sign(item, items);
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
        private static string Clean(string name, string fallback)
        {
            var text = new string((name ?? "").Where(c => c > 31 && c < 127 && "<>/\\\":;?*|=,`".IndexOf(c) < 0).ToArray()).Trim();
            return text.Length == 0 ? fallback : text.Length > 64 ? text.Substring(0, 64) : text;
        }
    }
}
