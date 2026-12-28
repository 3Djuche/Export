// Flat-pattern DXF files: finishing them, and bend lines and notes.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static partial class AddInTests
{
    static string DxfFile(bool modern, IEnumerable<double[]> lines, int firstHandle, string arcRadius = null)
    {
        var text = new StringBuilder();
        Action<int, string> pair = (code, value) => text.Append(code.ToString().PadLeft(3)).Append("\r\n").Append(value).Append("\r\n");
        pair(0, "SECTION"); pair(2, "HEADER");
        pair(9, "$ACADVER"); pair(1, modern ? "AC1015" : "AC1009");
        if (modern) { pair(9, "$HANDSEED"); pair(5, "100"); }
        pair(9, "$INSUNITS"); pair(70, "1");
        pair(0, "ENDSEC");
        pair(0, "SECTION"); pair(2, "TABLES");
        pair(0, "TABLE"); pair(2, "LTYPE"); if (modern) pair(5, "5"); pair(70, "1");
        pair(0, "LTYPE"); if (modern) { pair(5, "14"); pair(330, "5"); pair(100, "AcDbSymbolTableRecord"); pair(100, "AcDbLinetypeTableRecord"); }
        pair(2, "CONTINUOUS"); pair(70, "0"); pair(3, "Solid line"); pair(72, "65"); pair(73, "0"); pair(40, "0.0");
        pair(0, "ENDTAB");
        pair(0, "TABLE"); pair(2, "LAYER"); if (modern) pair(5, "2"); pair(70, "1");
        pair(0, "LAYER"); if (modern) { pair(5, "10"); pair(330, "2"); pair(100, "AcDbSymbolTableRecord"); pair(100, "AcDbLayerTableRecord"); }
        pair(2, "0"); pair(70, "0"); pair(62, "7"); pair(6, "CONTINUOUS"); if (modern) { pair(370, "-3"); pair(390, "F"); }
        pair(0, "ENDTAB");
        pair(0, "ENDSEC");
        pair(0, "SECTION"); pair(2, "ENTITIES");
        int handle = firstHandle;
        foreach (var line in lines)
        {
            pair(0, "LINE");
            if (modern) { pair(5, (handle++).ToString("X")); pair(330, "1F"); pair(100, "AcDbEntity"); }
            pair(8, "0");
            if (modern) pair(100, "AcDbLine");
            pair(10, line[0].ToString(CultureInfo.InvariantCulture)); pair(20, line[1].ToString(CultureInfo.InvariantCulture)); pair(30, "0.0");
            pair(11, line[2].ToString(CultureInfo.InvariantCulture)); pair(21, line[3].ToString(CultureInfo.InvariantCulture)); pair(31, "0.0");
        }
        if (arcRadius != null)
        {
            // A rounded corner, its radius written to the last digit as SolidWorks does.
            pair(0, "ARC");
            if (modern) { pair(5, (handle++).ToString("X")); pair(330, "1F"); pair(100, "AcDbEntity"); }
            pair(8, "0");
            if (modern) pair(100, "AcDbCircle");
            pair(10, "6.0"); pair(20, "4.0"); pair(30, "0.0"); pair(40, arcRadius);
            if (modern) pair(100, "AcDbArc");
            pair(50, "0.0"); pair(51, "90.0");
        }
        pair(0, "ENDSEC");
        pair(0, "EOF");
        return text.ToString();
    }

    sealed class DxfEntity
    {
        public string Type;
        public List<KeyValuePair<int, string>> Pairs = new List<KeyValuePair<int, string>>();
        public string Get(int code) { var found = Pairs.FirstOrDefault(pair => pair.Key == code); return found.Value; }
        public bool Has(int code) { return Pairs.Any(pair => pair.Key == code); }
    }

    // Every item (entity or table record) in a DXF file, in order.
    static List<DxfEntity> Items(string path)
    {
        var lines = File.ReadAllText(path).Replace("\r\n", "\n").Split('\n');
        var items = new List<DxfEntity>();
        DxfEntity item = null;
        for (int i = 0; i + 1 < lines.Length; i += 2)
        {
            int code = Int32.Parse(lines[i].Trim());
            string value = lines[i + 1].Trim();
            if (code == 0) { item = new DxfEntity { Type = value }; items.Add(item); }
            else if (item != null) item.Pairs.Add(new KeyValuePair<int, string>(code, value));
        }
        return items;
    }

    // Runs the add-in's DxfBendLines.Finish on two files made here; returns the output path and its messages.
    static KeyValuePair<string, List<string>> Finish(bool modern, Action<object> setStyle, IEnumerable<object> bends, double[][] bendLines = null,
        bool withBendLines = true)
    {
        string folder = Path.Combine(Path.GetTempPath(), "rray-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string without = Path.Combine(folder, "without.dxf"), with = Path.Combine(folder, "with.dxf"), output = Path.Combine(folder, "out.dxf");
        File.WriteAllText(without, DxfFile(modern, Outline, 0x20));
        File.WriteAllText(with, DxfFile(modern, withBendLines ? Outline.Concat(bendLines ?? BendLines) : Outline, 0x40));
        var type = addIn.GetType("RRay.Export.DxfBendLines", true);
        var style = Activator.CreateInstance(addIn.GetType("RRay.Export.BendStyle", true), true);
        if (setStyle != null) setStyle(style);
        var lineType = addIn.GetType("RRay.Export.BendLine", true);
        var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType));
        if (bends != null) foreach (var bend in bends) list.Add(bend);
        var messages = (List<string>)type.GetMethod("Finish", Any).Invoke(null, new object[] { without, with, output, style, bends == null ? null : list });
        return new KeyValuePair<string, List<string>>(output, messages);
    }

    // Runs FinishSingle on one file made here (inches); returns the output path and its messages (null: export twice).
    static KeyValuePair<string, List<string>> Single(IEnumerable<double[]> fileLines, Action<object> setStyle, IEnumerable<object> bends)
    {
        string folder = Path.Combine(Path.GetTempPath(), "rray-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string with = Path.Combine(folder, "with.dxf"), output = Path.Combine(folder, "out.dxf");
        File.WriteAllText(with, DxfFile(true, fileLines, 0x40));
        var type = addIn.GetType("RRay.Export.DxfBendLines", true);
        var style = Activator.CreateInstance(addIn.GetType("RRay.Export.BendStyle", true), true);
        if (setStyle != null) setStyle(style);
        var lineType = addIn.GetType("RRay.Export.BendLine", true);
        var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType));
        foreach (var bend in bends) list.Add(bend);
        var messages = (List<string>)type.GetMethod("FinishSingle", Any).Invoke(null, new object[] { with, output, style, list });
        return new KeyValuePair<string, List<string>>(output, messages);
    }

    static void FinishesSingle()
    {
        var bends = new[] {
            Bend(2 * Inch, 0, 2 * Inch, 4 * Inch, 1, 90, 0.03 * Inch, "Bend1"),
            Bend(4 * Inch, 0, 4 * Inch, 4 * Inch, 2, 45, 0.03 * Inch, "Bend2") };
        var result = Single(Outline.Concat(BendLines), style => SetField(style, "Notes", true), bends);
        True(result.Value != null, "one export was enough");
        Equal(0, result.Value.Count);
        var lines = Items(result.Key).Where(item => item.Type == "LINE").ToList();
        Equal(2, lines.Count(line => line.Get(8) == "BEND"));
        Equal(4, lines.Count(line => line.Get(8) == "0"));
        var notes = Items(result.Key).Where(item => item.Type == "TEXT").ToList();
        Equal("UP 90%%d R0.030", notes[0].Get(1));
        Equal("DOWN 45%%d R0.030", notes[1].Get(1));
    }

    static void FinishesSingleTurned()
    {
        // The model's bend lines (one short, one long, so only one placement fits), and the file: turned 90 degrees and moved.
        var bends = new[] {
            Bend(1 * Inch, 0, 1 * Inch, 2 * Inch, 1, 90, 0.03 * Inch, "Bend1"),
            Bend(3 * Inch, 0, 3 * Inch, 4 * Inch, 1, 90, 0.03 * Inch, "Bend2") };
        Func<double, double, double[]> map = (x, y) => new[] { -y + 10, x + 5 };
        Func<double[], double[]> turn = line => { var a = map(line[0], line[1]); var b = map(line[2], line[3]); return new[] { a[0], a[1], b[0], b[1] }; };
        var outline = new[] { new[] { 0.0, 0, 6, 0 }, new[] { 6.0, 0, 6, 4 }, new[] { 6.0, 4, 0, 4 }, new[] { 0.0, 4, 0, 0 } }.Select(turn);
        var file = outline.Concat(new[] { new[] { 1.0, 0, 1, 2 }, new[] { 3.0, 0, 3, 4 } }.Select(turn)).ToList();
        var result = Single(file, null, bends);
        True(result.Value != null, "one export was enough");
        Equal(2, Items(result.Key).Count(item => item.Type == "LINE" && item.Get(8) == "BEND"));
    }

    static void SingleFallsBack()
    {
        // One bend line as long as the outline's sides, in a file moved from the model: it could be any of them.
        var bends = new[] { Bend(2 * Inch, 0, 2 * Inch, 4 * Inch, 1, 90, 0.03 * Inch, "Bend1") };
        var file = Outline.Concat(new[] { new[] { 2.0, 0, 2, 4 } }).Select(line => new[] { line[0] + 7, line[1] + 3, line[2] + 7, line[3] + 3 });
        var result = Single(file, null, bends);
        True(result.Value == null, "asks for a second export");
    }

    // ---------- Plates: a body and its faces as SolidWorks gives them, read late bound ----------

    static void BendsByPlace()
    {
        // Two bend strips across a flat plate (meters), and a big box around the whole part.
        var boxes = new List<double[]> {
            new[] { 0.10, 0.0, 0.0, 0.11, 0.2, 0.002 },
            new[] { 0.30, 0.0, 0.0, 0.31, 0.2, 0.002 },
            new[] { 0.0, 0.0, 0.0, 0.5, 0.2, 0.002 },
            null };
        Equal(0, Call("BendAt", boxes, new[] { 0.105, 0.1, 0.001 }, 1e-4));
        Equal(1, Call("BendAt", boxes, new[] { 0.305, 0.05, 0.002 }, 1e-4));
        // On the strip's edge, within the tolerance.
        Equal(1, Call("BendAt", boxes, new[] { 0.31005, 0.05, 0.001 }, 1e-4));
        Equal(2, Call("BendAt", boxes, new[] { 0.2, 0.1, 0.001 }, 1e-4));
        Equal(-1, Call("BendAt", boxes, new[] { 0.7, 0.1, 0.001 }, 1e-4));
    }

    static object Bend(double x1, double y1, double x2, double y2, int direction, double angle, double radius, string name)
    {
        var bend = Activator.CreateInstance(addIn.GetType("RRay.Export.BendLine", true), true);
        SetField(bend, "X1", x1); SetField(bend, "Y1", y1); SetField(bend, "X2", x2); SetField(bend, "Y2", y2);
        SetField(bend, "Direction", direction); SetField(bend, "Angle", angle); SetField(bend, "Radius", radius); SetField(bend, "Bend", name);
        return bend;
    }

    const double Inch = 0.0254;

    static void RestylesBendLines()
    {
        var result = Finish(true, null, null);
        Equal(0, result.Value.Count);
        var items = Items(result.Key);
        var lines = items.Where(item => item.Type == "LINE").ToList();
        Equal(6, lines.Count);
        var bends = lines.Where(line => line.Get(8) == "BEND").ToList();
        Equal(2, bends.Count);
        foreach (var bend in bends)
        {
            Equal("1", bend.Get(62));
            Equal("25", bend.Get(370));
            Equal("CONTINUOUS", bend.Get(6));
        }
        Equal("2", bends[0].Get(10));
        True(lines.Where(line => line.Get(8) == "0").All(line => !line.Has(370) && !line.Has(62)), "the outline is left as it was");
        var layer = items.FirstOrDefault(item => item.Type == "LAYER" && item.Get(2) == "BEND");
        True(layer != null, "a BEND layer was added");
        Equal("1", layer.Get(62));
        Equal("25", layer.Get(370));
        Equal("F", layer.Get(390));
        Equal("2", layer.Get(330));
        Equal("100", layer.Get(5));
        True(File.ReadAllText(result.Key).Contains("$HANDSEED\r\n  5\r\n101"), "the next handle moved on");
    }

    static void AddsLinetype()
    {
        var result = Finish(true, style => { SetField(style, "Linetype", "CENTER"); SetField(style, "Layer", "Bend lines"); SetField(style, "Lineweight", 50); }, null);
        var items = Items(result.Key);
        var center = items.FirstOrDefault(item => item.Type == "LTYPE" && item.Get(2) == "CENTER");
        True(center != null, "CENTER was added");
        Equal("4", center.Get(73));
        // 12 mm dash in an inch file.
        Equal(12 / 25.4, Double.Parse(center.Get(49), CultureInfo.InvariantCulture), 1e-9);
        var bend = items.First(item => item.Type == "LINE" && item.Get(8) == "Bend lines");
        Equal("CENTER", bend.Get(6));
        Equal("50", bend.Get(370));
    }

    static void OldDxfHasNoLineweight()
    {
        var result = Finish(false, null, null);
        var bends = Items(result.Key).Where(item => item.Type == "LINE" && item.Get(8) == "BEND").ToList();
        Equal(2, bends.Count);
        True(bends.All(bend => !bend.Has(370) && bend.Get(62) == "1"), "color but no line weight");
        True(result.Value.Any(message => message.Contains("R2000")), "says why there's no line weight");
        True(Items(result.Key).Any(item => item.Type == "LAYER" && item.Get(2) == "BEND" && !item.Has(370)), "an R12 layer");
    }

    static void PlacesNotes()
    {
        var bends = new[] {
            Bend(2 * Inch, 0, 2 * Inch, 4 * Inch, 1, 90, 0.03 * Inch, "Bend1"),
            Bend(4 * Inch, 0, 4 * Inch, 4 * Inch, 2, 45, 0.03 * Inch, "Bend2") };
        var result = Finish(true, style => SetField(style, "Notes", true), bends);
        Equal(0, result.Value.Count);
        var notes = Items(result.Key).Where(item => item.Type == "TEXT").ToList();
        Equal(2, notes.Count);
        Equal("UP 90%%d R0.030", notes[0].Get(1));
        Equal("DOWN 45%%d R0.030", notes[1].Get(1));
        Equal("BEND_NOTES", notes[0].Get(8));
        // Beside the line, turned to run along it, 3 mm tall.
        Equal(90.0, Double.Parse(notes[0].Get(50), CultureInfo.InvariantCulture), 1e-9);
        Equal(2.0, Double.Parse(notes[0].Get(11), CultureInfo.InvariantCulture), 0.2);
        Equal(2.0, Double.Parse(notes[0].Get(21), CultureInfo.InvariantCulture), 1e-9);
        Equal(3 / 25.4, Double.Parse(notes[0].Get(40), CultureInfo.InvariantCulture), 1e-9);
        Equal("1F", notes[0].Get(330));
        True(Items(result.Key).Any(item => item.Type == "LAYER" && item.Get(2) == "BEND_NOTES"), "a notes layer");
    }

    static void FindsPlacements()
    {
        var find = addIn.GetType("RRay.Export.DxfBendLines", true).GetMethod("FindPlacements", Any);
        // Three bend lines of different lengths, in meters.
        var model = new List<double[]> { new[] { 0.0, 0.01, 0.05, 0.01 }, new[] { 0.0, 0.03, 0.08, 0.03 }, new[] { 0.01, 0.06, 0.04, 0.06 } };
        // The file: millimeters, turned 90 degrees, mirrored and moved, with the longest line split in two by a cut.
        Func<double, double, double[]> map = (x, y) => new[] { -y * 1000 + 100, -x * 1000 + 50 };
        var file = new List<double[]>();
        foreach (var line in model)
        {
            var a = map(line[0], line[1]); var b = map(line[2], line[3]);
            if (line[2] == 0.08)
            {
                var middle = map(0.03, 0.03); var after = map(0.035, 0.03);
                file.Add(new[] { a[0], a[1], middle[0], middle[1] });
                file.Add(new[] { after[0], after[1], b[0], b[1] });
            }
            else file.Add(new[] { a[0], a[1], b[0], b[1] });
        }
        var found = (System.Collections.IList)find.Invoke(null, new object[] { model, file, new[] { 39.37007874015748, 1000.0 } });
        Equal(1, found.Count);
        var placement = found[0];
        Equal(1000.0, (double)placement.GetType().GetField("Scale").GetValue(placement));
        var point = (double[])placement.GetType().GetMethod("Map").Invoke(placement, new object[] { 0.02, 0.06 });
        Equal(map(0.02, 0.06)[0], point[0], 1e-6);
        Equal(map(0.02, 0.06)[1], point[1], 1e-6);
        // Lines that don't match anything give nothing.
        var none = (System.Collections.IList)find.Invoke(null, new object[] { model, new List<double[]> { new[] { 0.0, 0, 1, 1 } }, new[] { 1000.0 } });
        Equal(0, none.Count);
    }

    static void SkipsAmbiguousNotes()
    {
        // Two equal, parallel bends that differ, in a file turned 90 degrees from the model: either bend could be either line.
        var bends = new[] {
            Bend(0, 2 * Inch, 4 * Inch, 2 * Inch, 1, 90, 0.03 * Inch, "Bend1"),
            Bend(0, 4 * Inch, 4 * Inch, 4 * Inch, 2, 90, 0.03 * Inch, "Bend2") };
        var result = Finish(true, style => SetField(style, "Notes", true), bends);
        Equal(0, Items(result.Key).Count(item => item.Type == "TEXT"));
        True(result.Value.Any(message => message.Contains("symmetric")), "says why: " + String.Join(" ", result.Value));
        // The bend lines are still restyled.
        Equal(2, Items(result.Key).Count(item => item.Type == "LINE" && item.Get(8) == "BEND"));
    }

    static void NoBendLines()
    {
        var result = Finish(true, null, null, null, false);
        True(result.Value.Any(message => message.Contains("no bend lines")), "says so");
        Equal(4, Items(result.Key).Count(item => item.Type == "LINE" && item.Get(8) == "0"));
    }

    static void NoteTexts()
    {
        var text = addIn.GetType("RRay.Export.DxfBendLines", true).GetMethod("NoteText", Any);
        string format = "{direction} {angle}\u00B0 R{radius}";
        Equal("UP 90\u00B0 R0.030", text.Invoke(null, new object[] { format, Bend(0, 0, 1, 0, 1, 90, 0.03 * Inch, ""), true }));
        Equal("DOWN 120.5\u00B0 R1.50", text.Invoke(null, new object[] { format, Bend(0, 0, 1, 0, 2, 120.5, 0.0015, ""), false }));
        Equal("UP", text.Invoke(null, new object[] { format, Bend(0, 0, 1, 0, 1, Double.NaN, Double.NaN, ""), true }));
        Equal("90\u00B0 R0.030", text.Invoke(null, new object[] { format, Bend(0, 0, 1, 0, 0, 90, 0.03 * Inch, ""), true }));
    }

    static void DescribesBends()
    {
        var infoType = Nested("BendInfo");
        var listType = typeof(List<>).MakeGenericType(infoType);
        var infos = (System.Collections.IList)Activator.CreateInstance(listType);
        foreach (var bend in new[] { new[] { 90.0, 0.000762 }, new[] { 90.0, 0.000762 }, new[] { 45.0, 0.001524 }, new[] { 90.0, Double.NaN } })
        {
            var info = Activator.CreateInstance(infoType, true);
            SetField(info, "Angle", bend[0]);
            SetField(info, "Radius", bend[1]);
            infos.Add(info);
        }
        Equal("90° R0.03 x2, 45° R0.06, 90° R?", Call("Describe", infos));
    }

    static void PlacesLinesByBendAxis()
    {
        var infoType = Nested("BendInfo");
        var listType = typeof(List<>).MakeGenericType(infoType);
        // A bend (folded) with its round faces along y: inner radius 1/8" around x 0, z 1/8", 11 GA thick, 0.25 m long.
        Func<string, double, double, double, object> bend = (name, angle, x, z) => {
            var info = Activator.CreateInstance(infoType, true);
            SetField(info, "Name", name); SetField(info, "Angle", angle); SetField(info, "Radius", 0.003175);
            SetField(info, "Axes", new List<double[]> { new[] { x, 0, z, 0, 1, 0, 0.003175 }, new[] { x, 0, z, 0, 1, 0, 0.006213 } });
            SetField(info, "Boxes", new List<double[]> { new[] { x, 0, z - 0.006213, x + 0.006213, 0.25, z + 0.006213 } });
            return info;
        };
        Func<object[], System.Collections.IList> listOf = items => {
            var list = (System.Collections.IList)Activator.CreateInstance(listType);
            foreach (var item in items) list.Add(item);
            return list;
        };
        Func<List<double[]>, System.Collections.IList, string> place = (given, bends) => {
            var arguments = new object[] { given, bends, null };
            var placed = (int[])Method(main, "PlaceLines", 3).Invoke(null, arguments);
            return String.Join(",", placed) + " (" + arguments[2] + ")";
        };
        // A side frame: the 90° bend beside the fixed face; the 30° lip bend, flattened 3" further out, isn't where it was.
        var frame = listOf(new[] { bend("EdgeBend3", 90, 0, 0.003175), bend("EdgeBend4", 30, 0.05, 0.08) });
        var lines = new List<double[]> {
            new[] { -0.0762, 0, 0, -0.0762, 0.25, 0 },     // the lip's line, out in the flat
            new[] { -0.0037, 0.25, 0, -0.0037, 0, 0 } };   // beside the 90° bend's axis (either way round)
        Equal("1,0 (1 of 2 by axis, 1 as the bend left)", place(lines, frame));
        // Neither line near a bend: nothing is guessed.
        Equal("-1,-1 (0 of 2 by axis, 2 not told)", place(new List<double[]> { lines[0], new[] { -0.2, 0, 0, -0.2, 0.25, 0 } }, frame));
        // A line across the axis, not along it: not that bend.
        Equal("-1,-1 (0 of 2 by axis, 2 not told)", place(new List<double[]> { lines[0], new[] { -0.0037, 0.1, 0, 0.1, 0.1, 0 } }, frame));
        // Three lines, two bends: the two left aren't one bend's, so they're left.
        Equal("-1,0,-1 (1 of 3 by axis, 2 not told)",
            place(new List<double[]> { lines[0], lines[1], new[] { -0.3, 0, 0, -0.3, 0.25, 0 } }, frame));
        // A line that can't be placed in the part (null) stays unknown.
        Equal("-1,0 (1 of 2 by axis, 1 not told)", place(new List<double[]> { null, lines[1] }, listOf(new[] { bend("A", 90, 0, 0.003175), bend("B", 30, 0.05, 0.08), bend("C", 45, 0.2, 0.2) })));
    }

    static void OutlineArcsStayOutline()
    {
        // SolidWorks' two exports of one flat pattern wrote an outline arc's radius differently in its last digits;
        // the arc was taken for a bend line once. Only lines can be bend lines, and numbers are compared rounded.
        string folder = Path.Combine(Path.GetTempPath(), "rray-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string without = Path.Combine(folder, "without.dxf"), with = Path.Combine(folder, "with.dxf"), output = Path.Combine(folder, "out.dxf");
        File.WriteAllText(without, DxfFile(true, Outline, 0x20, "0.4999999999999991"));
        File.WriteAllText(with, DxfFile(true, Outline.Concat(BendLines), 0x40, "0.5000000000000004"));
        var type = addIn.GetType("RRay.Export.DxfBendLines", true);
        var style = Activator.CreateInstance(addIn.GetType("RRay.Export.BendStyle", true), true);
        type.GetMethod("Finish", Any).Invoke(null, new object[] { without, with, output, style, null });
        var items = Items(output);
        Equal("0", items.First(item => item.Type == "ARC").Get(8));
        Equal(2, items.Count(item => item.Type == "LINE" && item.Get(8) == "BEND"));
    }

    static List<string> CheckCuts(double[][] lines, double[][] arcs)
    {
        return (List<string>)addIn.GetType("RRay.Export.DxfBendLines", true).GetMethod("CheckCuts", Any)
            .Invoke(null, new object[] { lines, arcs, 0.001, 0.02, " in" });
    }

    static void ChecksForLaser()
    {
        // A 6 x 4 plate with a rounded corner (R0.5 at the top right) and a 1" hole.
        var plate = new[] { new[] { 0.0, 0, 6, 0 }, new[] { 6.0, 0, 6, 3.5 }, new[] { 5.5, 4, 0, 4 }, new[] { 0.0, 4, 0, 0 } };
        var corner = new[] { new[] { 5.5, 3.5, 0.5, 0, 90 } };
        var hole = new[] { new[] { 3.0, 2, 0.5, 0, 360, 1 } };
        Equal(0, CheckCuts(plate, corner.Concat(hole).ToArray()).Count);
        // A bend line ending on the outline's edges isn't a loose end.
        Equal(0, CheckCuts(plate.Concat(new[] { new[] { 2.0, 0, 2, 4 } }).ToArray(), corner).Count);
        // The corner arc missing (put on another layer): two loose ends.
        var open = CheckCuts(plate, new double[0][]);
        Equal(1, open.Count);
        Equal("the outline doesn't close: 2 loose ends (at 6, 3.5 in)", open[0]);
        // A gap under a thousandth closes; a bigger one doesn't.
        Equal(0, CheckCuts(new[] { new[] { 0.0, 0, 6, 0 }, new[] { 6.0005, 0, 6, 3.5 }, new[] { 5.5, 4, 0, 4 }, new[] { 0.0, 4, 0, 0 } }, corner).Count);
        True(CheckCuts(new[] { new[] { 0.0, 0, 6, 0 }, new[] { 6.01, 0, 6, 3.5 }, new[] { 5.5, 4, 0, 4 }, new[] { 0.0, 4, 0, 0 } }, corner)[0].StartsWith("the outline doesn't close"), "a gap");
        // An edge drawn twice (one reversed and shorter), and the hole twice.
        var twice = CheckCuts(plate.Concat(new[] { new[] { 4.0, 0, 1, 0 } }).ToArray(), corner.Concat(hole).Concat(hole).ToArray());
        Equal("2 lines or arcs are drawn twice, so cut twice (at 2.5, 0 in)", twice.Single());
        // A speck: a tiny circle, and a line shorter than a thousandth.
        var tiny = CheckCuts(plate.Concat(new[] { new[] { 1.0, 1, 1.0004, 1 } }).ToArray(), corner.Concat(new[] { new[] { 4.0, 1, 0.005, 0, 360, 1 } }).ToArray());
        True(tiny.Any(problem => problem.StartsWith("2 tiny pieces (under 0.02 in)")), String.Join(" / ", tiny));
    }

    // A small PDF of `pages` pages, each saying its text; `packed` puts its objects in a compressed object stream with
    // a cross-reference stream, as newer PDF writers do.
    static byte[] PdfFile(string[] pages, bool packed)
    {
        var objects = new List<string>();
        int count = pages.Length;
        // 1 catalog, 2 pages (holding the page size and font for its pages), 3 font, then page and content pairs.
        objects.Add("<</Type /Catalog /Pages 2 0 R>>");
        objects.Add("<</Type /Pages /Count " + count + " /Kids [" + String.Join(" ", Enumerable.Range(0, count).Select(i => (4 + 2 * i) + " 0 R")) +
            "] /MediaBox [0 0 612 792] /Resources <</Font <</F1 3 0 R>>>>>>");
        objects.Add("<</Type /Font /Subtype /Type1 /BaseFont /Helvetica>>");
        var contents = new List<string>();
        for (int i = 0; i < count; i++)
        {
            objects.Add("<</Type /Page /Parent 2 0 R /Contents " + (5 + 2 * i) + " 0 R>>");
            objects.Add(null);
            contents.Add("BT /F1 24 Tf 72 700 Td (" + pages[i] + ") Tj ET");
        }
        var latin = Encoding.GetEncoding(28591);
        var text = new StringBuilder("%PDF-1.5\n");
        var offsets = new List<int>();
        Func<int> at = () => latin.GetByteCount(text.ToString());
        if (!packed)
        {
            for (int n = 1; n <= objects.Count; n++)
            {
                offsets.Add(at());
                string body = objects[n - 1] ?? "<</Length " + contents[(n - 5) / 2].Length + ">>\nstream\n" + contents[(n - 5) / 2] + "\nendstream";
                text.Append(n + " 0 obj\n" + body + "\nendobj\n");
            }
            int xref = at();
            text.Append("xref\n0 " + (objects.Count + 1) + "\n0000000000 65535 f\r\n");
            foreach (int offset in offsets) text.Append(offset.ToString("D10") + " 00000 n\r\n");
            text.Append("trailer\n<</Size " + (objects.Count + 1) + " /Root 1 0 R>>\nstartxref\n" + xref + "\n%%EOF\n");
            return latin.GetBytes(text.ToString());
        }
        // Packed: the dictionaries go in object stream N+1 (compressed); the content streams stay plain.
        var packedNumbers = Enumerable.Range(1, objects.Count).Where(n => objects[n - 1] != null).ToList();
        var head = new StringBuilder();
        var data = new StringBuilder();
        foreach (int n in packedNumbers) { head.Append(n + " " + data.Length + " "); data.Append(objects[n - 1] + "\n"); }
        string raw = head.ToString() + data.ToString();
        byte[] compressed;
        using (var memory = new MemoryStream())
        {
            memory.WriteByte(0x78); memory.WriteByte(0x9C);
            using (var deflate = new System.IO.Compression.DeflateStream(memory, System.IO.Compression.CompressionMode.Compress, true))
            { var bytes = latin.GetBytes(raw); deflate.Write(bytes, 0, bytes.Length); }
            compressed = memory.ToArray();
        }
        int stream = objects.Count + 1;
        for (int n = 1; n <= objects.Count; n++)
        {
            if (objects[n - 1] != null) continue;
            text.Append(n + " 0 obj\n<</Length " + contents[(n - 5) / 2].Length + ">>\nstream\n" + contents[(n - 5) / 2] + "\nendstream\nendobj\n");
        }
        text.Append(stream + " 0 obj\n<</Type /ObjStm /N " + packedNumbers.Count + " /First " + head.Length + " /Filter /FlateDecode /Length " + compressed.Length + ">>\nstream\n");
        text.Append(latin.GetString(compressed)).Append("\nendstream\nendobj\n");
        // A cross-reference stream (its table isn't read; the catalog is named in it).
        text.Append((stream + 1) + " 0 obj\n<</Type /XRef /Size " + (stream + 2) + " /Root 1 0 R /W [1 2 1] /Length 0>>\nstream\n\nendstream\nendobj\nstartxref\n0\n%%EOF\n");
        return latin.GetBytes(text.ToString());
    }

    static void CombinesPdfs()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rray-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string first = Path.Combine(folder, "A.pdf"), second = Path.Combine(folder, "B.pdf"), output = Path.Combine(folder, "all.pdf");
        File.WriteAllBytes(first, PdfFile(new[] { "Frame sheet 1", "Frame sheet 2" }, false));
        File.WriteAllBytes(second, PdfFile(new[] { "Guide" }, true));
        var combine = addIn.GetType("RRay.Export.PdfCombine", true).GetMethod("Combine", Any);
        Equal("2,1", String.Join(",", (int[])combine.Invoke(null, new object[] { new[] { first, second }, new List<string> { "Frame", "Guide (Ø 12)" }, output })));
        string result = Encoding.GetEncoding(28591).GetString(File.ReadAllBytes(output));
        // The pages in order, each with the page size and font it took from its old page tree.
        True(result.IndexOf("(Frame sheet 1)") < result.IndexOf("(Frame sheet 2)") && result.IndexOf("(Frame sheet 2)") < result.IndexOf("(Guide)"), "pages in order");
        Equal(3, System.Text.RegularExpressions.Regex.Matches(result, @"/Type /Page\b").Count);
        Equal(3, System.Text.RegularExpressions.Regex.Matches(result, @"/MediaBox \[0 0 612 792\]").Count);
        True(result.Contains("/Count 3 /Kids ["), "one page tree of 3");
        True(result.Contains("/Title (Frame)") && result.Contains("/Title <FEFF"), "a bookmark per file");
        True(result.TrimEnd().EndsWith("%%EOF"), "a whole file");
        // Not a PDF: a plain error.
        File.WriteAllText(first, "hello");
        Throws(() => combine.Invoke(null, new object[] { new[] { first, second }, new List<string>(), output }), "a file that isn't a PDF");
    }

    static void SplitsBendDirectionLayers()
    {
        var bends = new[] {
            Bend(2 * Inch, 0, 2 * Inch, 4 * Inch, 1, 90, 0.03 * Inch, "Bend1"),
            Bend(4 * Inch, 0, 4 * Inch, 4 * Inch, 2, 45, 0.03 * Inch, "Bend2") };
        var result = Finish(true, style => {
            SetField(style, "SplitDirection", true);
            SetField(style, "DownLayer", "BEND_DOWN");
            SetField(style, "DownColor", 2);
            SetField(style, "DownLinetype", "DASHED");
        }, bends);
        Equal(0, result.Value.Count);
        var up = Items(result.Key).Where(item => item.Type == "LINE" && item.Get(8) == "BEND").ToList();
        var down = Items(result.Key).Where(item => item.Type == "LINE" && item.Get(8) == "BEND_DOWN").ToList();
        Equal(1, up.Count);
        Equal(1, down.Count);
        Equal("1", up[0].Get(62));
        Equal("CONTINUOUS", up[0].Get(6));
        Equal("2", down[0].Get(62));
        Equal("DASHED", down[0].Get(6));
        True(Items(result.Key).Any(item => item.Type == "LAYER" && item.Get(2) == "BEND_DOWN" && item.Get(62) == "2" && item.Get(6) == "DASHED"), "down layer");
        var check = addIn.GetType("RRay.Export.DxfBendLines", true).GetMethod("Check", Any, null, new[] { typeof(string), typeof(IEnumerable<string>) }, null);
        var problems = (IList<string>)check.Invoke(null, new object[] { result.Key, new[] { "BEND", "BEND_NOTES", "BEND_DOWN" } });
        Equal(0, problems.Count);
    }
}
