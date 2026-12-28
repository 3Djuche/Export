// One DXF of a part's flat patterns: laid out without overlapping, labeled, and its extents.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static partial class AddInTests
{
    // A flat pattern file: a rectangle (w x h, its corner at x, y), on `layer`, with an extra layer in the table.
    static string FlatFile(double x, double y, double w, double h, string layer, int firstHandle, string arc = null)
    {
        var lines = new[] { new[] { x, y, x + w, y }, new[] { x + w, y, x + w, y + h }, new[] { x + w, y + h, x, y + h }, new[] { x, y + h, x, y } };
        string text = DxfFile(true, lines, firstHandle).Replace("  8\r\n0\r\n100\r\nAcDbLine", "  8\r\n" + layer + "\r\n100\r\nAcDbLine");
        if (layer != "0")
            text = text.Replace("  0\r\nENDTAB\r\n  0\r\nENDSEC", "  0\r\nLAYER\r\n  5\r\n11\r\n330\r\n2\r\n100\r\nAcDbSymbolTableRecord\r\n100\r\nAcDbLayerTableRecord\r\n  2\r\n" +
                layer + "\r\n 70\r\n0\r\n 62\r\n3\r\n  6\r\nCONTINUOUS\r\n  0\r\nENDTAB\r\n  0\r\nENDSEC");
        if (arc != null) text = text.Replace("  0\r\nENDSEC\r\n  0\r\nEOF", arc + "  0\r\nENDSEC\r\n  0\r\nEOF");
        return text;
    }

    static double[] BoxOf(IEnumerable<DxfEntity> lines)
    {
        var list = lines.ToList();
        Func<DxfEntity, int, double> value = (line, code) => Double.Parse(line.Get(code), CultureInfo.InvariantCulture);
        return new[] { list.Min(line => Math.Min(value(line, 10), value(line, 11))), list.Min(line => Math.Min(value(line, 20), value(line, 21))),
            list.Max(line => Math.Max(value(line, 10), value(line, 11))), list.Max(line => Math.Max(value(line, 20), value(line, 21))) };
    }

    static List<DxfEntity> CombineFiles(string[] files, string[] labels)
    {
        string folder = Path.Combine(Path.GetTempPath(), "rray-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var paths = new List<string>();
        for (int i = 0; i < files.Length; i++) { string path = Path.Combine(folder, i + ".dxf"); File.WriteAllText(path, files[i]); paths.Add(path); }
        string output = Path.Combine(folder, "all.dxf");
        addIn.GetType("RRay.Export.DxfBendLines", true).GetMethod("Combine", Any).Invoke(null, new object[] { paths, labels.ToList(), output });
        return Items(output);
    }

    static void CombinesFlatPatterns()
    {
        // Three patterns SolidWorks wrote in the same place, the second with its own ETCH layer.
        var items = CombineFiles(new[] { FlatFile(0, 0, 6, 4, "0", 0x20), FlatFile(0, 0, 3, 8, "ETCH", 0x20), FlatFile(-1, -1, 5, 2, "0", 0x20) },
            new[] { "SIDE  QTY 2", "TOP  QTY 1", "" });
        var lines = items.Where(item => item.Type == "LINE").ToList();
        Equal(12, lines.Count);
        var boxes = new[] { BoxOf(lines.Take(4)), BoxOf(lines.Skip(4).Take(4)), BoxOf(lines.Skip(8)) };
        // Sizes are kept, and no two patterns touch.
        Equal(6.0, boxes[0][2] - boxes[0][0], 1e-9); Equal(8.0, boxes[1][3] - boxes[1][1], 1e-9); Equal(5.0, boxes[2][2] - boxes[2][0], 1e-9);
        for (int a = 0; a < 3; a++)
            for (int b = a + 1; b < 3; b++)
                True(boxes[a][2] < boxes[b][0] || boxes[b][2] < boxes[a][0] || boxes[a][3] < boxes[b][1] || boxes[b][3] < boxes[a][1],
                    "patterns " + a + " and " + b + " overlap");
        // Every handle is different, and copied entities belong to model space.
        var handles = items.Where(item => item.Has(5)).Select(item => item.Get(5)).ToList();
        Equal(handles.Count, handles.Distinct().Count());
        True(lines.All(line => line.Get(330) == "1F"), "owned by model space");
        True(lines.Skip(4).Take(4).All(line => line.Get(8) == "ETCH"), "the second pattern keeps its layer");
        True(items.Any(item => item.Type == "LAYER" && item.Get(2) == "ETCH"), "its layer was added");
        var labels = items.Where(item => item.Type == "TEXT").ToList();
        Equal(2, labels.Count);
        Equal("SIDE  QTY 2", labels[0].Get(1));
        Equal("LABELS", labels[0].Get(8));
        // Centered under its pattern.
        Equal((boxes[0][0] + boxes[0][2]) / 2, Double.Parse(labels[0].Get(11), CultureInfo.InvariantCulture), 1e-9);
        True(Double.Parse(labels[0].Get(21), CultureInfo.InvariantCulture) < boxes[0][1], "below it");
    }

    static void CombinesMirroredArcs()
    {
        // An arc centered at world (2, 2), written with a downward extrusion, so its own x is -2.
        string arc = "  0\r\nARC\r\n  5\r\n90\r\n330\r\n1F\r\n100\r\nAcDbEntity\r\n  8\r\n0\r\n100\r\nAcDbCircle\r\n 10\r\n-2.0\r\n 20\r\n2.0\r\n 30\r\n0.0\r\n 40\r\n1.0\r\n210\r\n0.0\r\n220\r\n0.0\r\n230\r\n-1.0\r\n100\r\nAcDbArc\r\n 50\r\n0.0\r\n 51\r\n90.0\r\n";
        var items = CombineFiles(new[] { FlatFile(0, 0, 6, 4, "0", 0x20), FlatFile(0, 0, 4, 4, "0", 0x20, arc) }, new[] { "", "" });
        var lines = items.Where(item => item.Type == "LINE").Skip(4).ToList();
        var box = BoxOf(lines);
        var moved = items.Single(item => item.Type == "ARC");
        // Still at the square's center, (2, 2) from its corner, in world terms.
        Equal(box[0] + 2, -Double.Parse(moved.Get(10), CultureInfo.InvariantCulture), 1e-9);
        Equal(box[1] + 2, Double.Parse(moved.Get(20), CultureInfo.InvariantCulture), 1e-9);
        Equal(0, items.Count(item => item.Type == "TEXT"));
    }

    static void CombinesBulges()
    {
        // Closed lightweight polylines: a 4 x 2 rectangle whose right side is a half circle bulging out to x = 5, and
        // the same shape drawn clockwise with its left side bulging out to x = -1.
        Func<string, string> polyline = vertices => "  0\r\nLWPOLYLINE\r\n  5\r\n90\r\n330\r\n1F\r\n100\r\nAcDbEntity\r\n  8\r\n0\r\n" +
            "100\r\nAcDbPolyline\r\n 90\r\n4\r\n 70\r\n1\r\n" + vertices;
        string right = polyline(" 10\r\n0.0\r\n 20\r\n0.0\r\n 10\r\n4.0\r\n 20\r\n0.0\r\n 42\r\n1.0\r\n 10\r\n4.0\r\n 20\r\n2.0\r\n 10\r\n0.0\r\n 20\r\n2.0\r\n");
        string left = polyline(" 10\r\n0.0\r\n 20\r\n0.0\r\n 42\r\n-1.0\r\n 10\r\n0.0\r\n 20\r\n2.0\r\n 10\r\n4.0\r\n 20\r\n2.0\r\n 10\r\n4.0\r\n 20\r\n0.0\r\n");
        var dxf = addIn.GetType("RRay.Export.DxfBendLines", true);
        foreach (var test in new[] { new { Shape = right, Box = new[] { 0.0, 0.0, 5.0, 2.0 } }, new { Shape = left, Box = new[] { -1.0, 0.0, 4.0, 2.0 } } })
        {
            string path = Path.Combine(Path.GetTempPath(), "rray-export-tests-" + Guid.NewGuid().ToString("N") + ".dxf");
            File.WriteAllText(path, FlatFile(1, 0, 1, 1, "0", 0x20, test.Shape));
            try
            {
                var document = dxf.GetMethod("Read", Any).Invoke(null, new object[] { path });
                var box = (double[])dxf.GetMethod("Box", Any).Invoke(null, new[] { document });
                for (int i = 0; i < 4; i++) Equal(test.Box[i], box[i], 0.01);
            }
            finally { File.Delete(path); }
        }
    }

    static void LabelsDontOverlap()
    {
        // Three narrow strips with long labels, as a shelf's brackets would have.
        var labels = new[] { "BRACKET 0.060 X 1.250 X 4.000  QTY 12", "BRACKET 0.060 X 1.250 X 6.000  QTY 8", "GUSSET 0.060  QTY 24" };
        var items = CombineFiles(new[] { FlatFile(0, 0, 1, 4, "0", 0x20), FlatFile(0, 0, 1, 6, "0", 0x20), FlatFile(0, 0, 1, 2, "0", 0x20) }, labels);
        var texts = items.Where(item => item.Type == "TEXT").ToList();
        Equal(3, texts.Count);
        var width = addIn.GetType("RRay.Export.DxfBendLines", true).GetMethod("LabelWidth", Any);
        Func<DxfEntity, double[]> span = text => {
            double x = Double.Parse(text.Get(11), CultureInfo.InvariantCulture), y = Double.Parse(text.Get(21), CultureInfo.InvariantCulture);
            double height = Double.Parse(text.Get(40), CultureInfo.InvariantCulture);
            double half = (double)width.Invoke(null, new object[] { text.Get(1), height }) / 2;
            return new[] { x - half, y, x + half, y + height };
        };
        var spans = texts.Select(span).ToList();
        for (int a = 0; a < spans.Count; a++)
            for (int b = a + 1; b < spans.Count; b++)
                True(spans[a][2] < spans[b][0] || spans[b][2] < spans[a][0] || spans[a][3] < spans[b][1] || spans[b][3] < spans[a][1],
                    "labels " + a + " and " + b + " overlap");
        // And no label runs into another pattern.
        var lines = items.Where(item => item.Type == "LINE").ToList();
        var boxes = new[] { BoxOf(lines.Take(4)), BoxOf(lines.Skip(4).Take(4)), BoxOf(lines.Skip(8)) };
        for (int a = 0; a < 3; a++)
            for (int b = 0; b < 3; b++)
                if (a != b)
                    True(spans[a][2] < boxes[b][0] || boxes[b][2] < spans[a][0] || spans[a][3] < boxes[b][1] || boxes[b][3] < spans[a][1],
                        "label " + a + " runs into pattern " + b);
    }

    static void CombinedExtents()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rray-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var paths = new List<string>();
        var files = new[] { FlatFile(0, 0, 6, 4, "0", 0x20), FlatFile(0, 0, 3, 8, "0", 0x20) };
        for (int i = 0; i < files.Length; i++) { string path = Path.Combine(folder, i + ".dxf"); File.WriteAllText(path, files[i]); paths.Add(path); }
        string output = Path.Combine(folder, "all.dxf");
        addIn.GetType("RRay.Export.DxfBendLines", true).GetMethod("Combine", Any).Invoke(null, new object[] { paths, new List<string> { "", "" }, output });
        var lines = File.ReadAllLines(output);
        Func<string, int, double> header = (name, code) => {
            int at = Array.IndexOf(lines, name);
            for (int i = at + 1; i + 1 < lines.Length; i += 2)
                if (lines[i].Trim() == code.ToString()) return Double.Parse(lines[i + 1], CultureInfo.InvariantCulture);
            return Double.NaN;
        };
        var box = BoxOf(Items(output).Where(item => item.Type == "LINE"));
        Equal(box[0], header("$EXTMIN", 10), 1e-9);
        Equal(box[1], header("$EXTMIN", 20), 1e-9);
        Equal(box[2], header("$EXTMAX", 10), 1e-9);
        Equal(box[3], header("$EXTMAX", 20), 1e-9);
    }

    static void LaysOutRows()
    {
        var layout = addIn.GetType("RRay.Export.DxfBendLines", true).GetMethod("Layout", Any);
        var boxes = Enumerable.Range(0, 9).Select(i => new[] { 0.0, 0, 10, 10 }).ToList();
        var offsets = (List<double[]>)layout.Invoke(null, new object[] { boxes, 1.0, 2.0 });
        // Nine equal squares with labels come out four to a row (43 wide, 39 tall: about square), rows 13 apart
        // (10 + label 2 + gap 1), columns 11 apart.
        var xs = offsets.Select(offset => offset[0]).Distinct().OrderBy(x => x).ToList();
        var ys = offsets.Select(offset => offset[1]).Distinct().OrderByDescending(y => y).ToList();
        Equal(4, xs.Count);
        Equal(3, ys.Count);
        Equal(11.0, xs[1] - xs[0], 1e-9);
        Equal(13.0, ys[0] - ys[1], 1e-9);
    }

    // ---------- Helpers ----------
}
