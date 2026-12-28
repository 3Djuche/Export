using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RRay.Export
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
        // Optional separate layer, color, and linetype for DOWN bends.
        public bool SplitDirection;
        public string DownLayer = "BEND_DOWN";
        public int DownColor = 2;
        public string DownLinetype = "DASHED";
    }

    // One bend line of the flat pattern as SolidWorks reports it: its ends (meters, in the flat pattern's sketch), and
    // its direction (1 up, 2 down, 0 unknown), angle (degrees) and inner radius (meters), NaN when unknown.
    internal sealed class BendLine
    {
        public double X1, Y1, X2, Y2;
        // 3D model-space endpoints (meters), populated via ToModel when available so DirectDxf projects them cleanly.
        public bool HasModelCoords;
        public double ModelX1, ModelY1, ModelZ1, ModelX2, ModelY2, ModelZ2;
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
    internal static partial class DxfBendLines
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

        // Single-entry thread-local cache of the most recently written DXF document so Check/Combine avoid re-parsing it.
        [ThreadStatic] private static string lastDocPath;
        [ThreadStatic] private static Document lastDoc;

        private static Document Read(string path)
        {
            string full = Path.GetFullPath(path);
            if (lastDoc != null && String.Equals(lastDocPath, full, StringComparison.OrdinalIgnoreCase))
                return lastDoc;
            var pairs = new List<Pair>();
            using (var reader = new StreamReader(path, Bytes))
            {
                string codeLine = reader.ReadLine();
                if (codeLine != null && codeLine.StartsWith("AutoCAD Binary DXF", StringComparison.Ordinal))
                    throw new InvalidOperationException("SolidWorks wrote a binary DXF, which can't be finished; turn off binary DXF in its export options.");
                int lineNumber = 1;
                while (codeLine != null)
                {
                    string valueLine = reader.ReadLine();
                    if (valueLine == null) break;
                    int code;
                    if (!Int32.TryParse(codeLine.Trim(), NumberStyles.Integer, Invariant, out code))
                        throw new InvalidOperationException("The DXF couldn't be read (line " + lineNumber + ").");
                    pairs.Add(new Pair(codeLine, code, valueLine));
                    codeLine = reader.ReadLine();
                    lineNumber += 2;
                }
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
            lastDocPath = Path.GetFullPath(path);
            lastDoc = document;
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
                text.Append('|').Append(pair.Code).Append(':').Append(Rounded(pair));
            }
            return text.ToString();
        }

        // A coordinate or size to 8 decimals: SolidWorks' two exports of one flat pattern can differ in the last digits
        // (an arc's radius 0.5000000000000004 in one, 0.4999999999999991 in the other), which once put outline arcs on
        // the bend layer.
        private static string Rounded(Pair pair)
        {
            bool number = (pair.Code >= 10 && pair.Code <= 59) || (pair.Code >= 210 && pair.Code <= 239);
            double value;
            if (!number || !Double.TryParse(pair.Text, NumberStyles.Float, Invariant, out value)) return pair.Text;
            value = Math.Round(value, 8);
            return (value == 0 ? 0.0 : value).ToString("0.########", Invariant);
        }

        // The lines in `with` that aren't in `without`: the bend lines (always straight lines; anything else that differs
        // is the outline written a little differently).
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
                else if (placed.Item.Type == "LINE") added.Add(placed);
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
    }
}
