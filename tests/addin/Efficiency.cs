// Tests for export efficiency features: cross-folder ExportCache, DirectDxf writer & arc angles,
// FastStep settings/content stamping, and plate vs sheet-metal flatten detection.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

static partial class AddInTests
{
    static void ExportCacheRoundTripAndPrune()
    {
        var cacheType = addIn.GetType("RRay.Export.ExportCache", true);
        string tempDir = Path.Combine(Path.GetTempPath(), "rray-export-cachetest-" + Guid.NewGuid().ToString("N"));
        string cacheDir = Path.Combine(tempDir, "cache");
        string out1 = Path.Combine(tempDir, "out1", "gear.step");
        string out2 = Path.Combine(tempDir, "out2", "gear.step");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(out1));
            File.WriteAllText(out1, "ISO-10303-21;STEP-DATA;");
            cacheType.GetMethod("SetFolderForTests", Any).Invoke(null, new object[] { cacheDir });

            string stamp = "0123456789ABCDEF0123456789ABCDEF01234567";
            var keyMethod = cacheType.GetMethod("Key", Any);
            string k1 = (string)keyMethod.Invoke(null, new object[] { @"c:\asm\top.sldasm|Default", stamp });
            string k2 = (string)keyMethod.Invoke(null, new object[] { @"c:\asm\sub1.sldasm|Default", stamp });
            True(k1 != k2, "different rows with identical source stamps must not share a cache key");
            True(!(bool)cacheType.GetMethod("TryCopy", Any).Invoke(null, new object[] { k1, out2 }), "miss before put");
            cacheType.GetMethod("Put", Any).Invoke(null, new object[] { k1, out1 });
            True((bool)cacheType.GetMethod("TryCopy", Any).Invoke(null, new object[] { k1, out2 }), "hit after put");
            True(!(bool)cacheType.GetMethod("TryCopy", Any).Invoke(null, new object[] { k2, out2 }), "other assembly must miss");
            Equal("ISO-10303-21;STEP-DATA;", File.ReadAllText(out2));

            // LRU Prune removes oldest files when cache exceeds maxBytes.
            string fOld = Path.Combine(cacheDir, "old.step");
            string fNew = Path.Combine(cacheDir, "new.step");
            File.WriteAllBytes(fOld, new byte[200]);
            File.SetLastWriteTimeUtc(fOld, DateTime.UtcNow.AddDays(-5));
            File.WriteAllBytes(fNew, new byte[200]);
            File.SetLastWriteTimeUtc(fNew, DateTime.UtcNow);
            cacheType.GetMethod("Prune", Any).Invoke(null, new object[] { cacheDir, 300L, 220L });
            True(!File.Exists(fOld), "oldest entry pruned");
            True(File.Exists(fNew), "newest entry kept");
        }
        finally
        {
            cacheType.GetMethod("SetFolderForTests", Any).Invoke(null, new object[] { null });
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    static void DirectDxfArcsAndWriter()
    {
        var directType = main.GetNestedType("DirectDxf", Any);
        var curveType = directType.GetNestedType("Curve2D", Any);
        var bendLineType = addIn.GetType("RRay.Export.BendLine", true);
        var bendStyleType = addIn.GetType("RRay.Export.BendStyle", true);
        var dxfType = addIn.GetType("RRay.Export.DxfBendLines", true);

        // 1. Arc CCW angle determination via midpoint (immune to reversed endpoints or 0° wrap).
        var arcMethod = directType.GetMethod("ComputeArcAngles", Any);
        Action<double, double, double, double, double, double, double, double, double, double> checkArc =
            (cx, cy, ax, ay, mx, my, bx, by, expA0, expA1) => {
                object[] args = { cx, cy, ax, ay, mx, my, bx, by, 0.0, 0.0 };
                arcMethod.Invoke(null, args);
                double a0 = (double)args[8], a1 = (double)args[9];
                True(Math.Abs(a0 - expA0) < 1e-4 && Math.Abs(a1 - expA1) < 1e-4,
                    "expected " + expA0 + "->" + expA1 + ", got " + a0 + "->" + a1);
            };
        checkArc(0, 0, 1, 0, 0.70710678, 0.70710678, 0, 1, 0, 90);
        // Reversed start/end still yields CCW 0 -> 90.
        checkArc(0, 0, 0, 1, 0.70710678, 0.70710678, 1, 0, 0, 90);
        // Wrap around 0° (270° -> 90° through +X).
        checkArc(0, 0, 0, -1, 1, 0, 0, 1, 270, 90);
        // Opposite side (90° -> 270° through -X).
        checkArc(0, 0, 0, -1, -1, 0, 0, 1, 90, 270);

        // 2. End-to-end DXF generation: closed 10x5 plate with rounded corner arc, center hole, UP & DOWN bend lines + notes.
        var curveListType = typeof(List<>).MakeGenericType(curveType);
        var curves = Activator.CreateInstance(curveListType);
        Action<string, Action<object>> addCurve = (kind, init) => {
            var c = Activator.CreateInstance(curveType);
            curveType.GetField("Kind").SetValue(c, kind);
            init(c);
            curveListType.GetMethod("Add").Invoke(curves, new[] { c });
        };
        Action<double, double, double, double> addLine = (x1, y1, x2, y2) => addCurve("LINE", c => {
            curveType.GetField("X1").SetValue(c, x1); curveType.GetField("Y1").SetValue(c, y1);
            curveType.GetField("X2").SetValue(c, x2); curveType.GetField("Y2").SetValue(c, y2);
        });
        // Closed rectangle 0..10 x 0..5 with a R=1 rounded top-right corner (arc from (10,4) to (9,5) centered at (9,4)).
        addLine(0, 0, 10, 0);
        addLine(10, 0, 10, 4);
        addCurve("ARC", c => {
            curveType.GetField("Cx").SetValue(c, 9.0); curveType.GetField("Cy").SetValue(c, 4.0);
            curveType.GetField("R").SetValue(c, 1.0);
            curveType.GetField("A0").SetValue(c, 0.0); curveType.GetField("A1").SetValue(c, 90.0);
        });
        addLine(9, 5, 0, 5);
        addLine(0, 5, 0, 0);
        // Circular hole at (5, 2.5) radius 0.5.
        addCurve("CIRCLE", c => {
            curveType.GetField("Cx").SetValue(c, 5.0); curveType.GetField("Cy").SetValue(c, 2.5);
            curveType.GetField("R").SetValue(c, 0.5);
        });

        var tupleType = typeof(Tuple<,>).MakeGenericType(typeof(double[]), bendLineType);
        var bendListType = typeof(List<>).MakeGenericType(tupleType);
        var bends = Activator.CreateInstance(bendListType);
        Action<double[], int, double, double, string> addBend = (seg, dir, ang, radMeters, name) => {
            var bl = Activator.CreateInstance(bendLineType);
            bendLineType.GetField("Direction").SetValue(bl, dir);
            bendLineType.GetField("Angle").SetValue(bl, ang);
            bendLineType.GetField("Radius").SetValue(bl, radMeters);
            bendLineType.GetField("Bend").SetValue(bl, name);
            var tup = Activator.CreateInstance(tupleType, new object[] { seg, bl });
            bendListType.GetMethod("Add").Invoke(bends, new[] { tup });
        };
        addBend(new[] { 3.0, 0.0, 3.0, 5.0 }, 1, 90.0, 0.125 * 0.0254, "EdgeBend1");
        addBend(new[] { 7.0, 0.0, 7.0, 5.0 }, 2, 45.0, 0.125 * 0.0254, "EdgeBend2");

        var style = Activator.CreateInstance(bendStyleType);
        bendStyleType.GetField("Restyle").SetValue(style, true);
        bendStyleType.GetField("Layer").SetValue(style, "BEND");
        bendStyleType.GetField("Color").SetValue(style, 1);
        bendStyleType.GetField("Linetype").SetValue(style, "CONTINUOUS");
        bendStyleType.GetField("Lineweight").SetValue(style, 25);
        bendStyleType.GetField("SplitDirection").SetValue(style, true);
        bendStyleType.GetField("DownLayer").SetValue(style, "BEND_DOWN");
        bendStyleType.GetField("DownColor").SetValue(style, 2);
        bendStyleType.GetField("DownLinetype").SetValue(style, "DASHED");
        bendStyleType.GetField("Notes").SetValue(style, true);
        bendStyleType.GetField("NoteHeight").SetValue(style, 3.0);
        bendStyleType.GetField("NoteFormat").SetValue(style, "{direction} {angle}° R{radius}");

        string tempFile = Path.Combine(Path.GetTempPath(), "rray-export-directdxf-" + Guid.NewGuid().ToString("N") + ".dxf");
        try
        {
            directType.GetMethod("WriteDxfFile", Any).Invoke(null, new object[] {
                tempFile, "AC1015", 1, 0, 1.0 / 25.4, true, 10.0, 5.0, curves, bends, style
            });
            True(File.Exists(tempFile), "dxf written");
            string content = File.ReadAllText(tempFile);
            True(content.Contains("CIRCLE"), "has circle");
            True(content.Contains("ARC"), "has arc");
            True(content.Contains("BEND_DOWN"), "has split down bend layer");
            True(content.Contains("BEND_NOTES"), "has bend notes layer");
            True(content.Contains("UP 90%%d R0.125"), "has UP bend note");
            True(content.Contains("DOWN 45%%d R0.125"), "has DOWN bend note");

            // Must pass Auto Export's own laser check with 0 problems!
            var checkMethod = dxfType.GetMethod("Check", Any, null, new[] { typeof(string), typeof(IEnumerable<string>) }, null);
            var problems = (List<string>)checkMethod.Invoke(null, new object[] { tempFile, new[] { "BEND", "BEND_NOTES", "BEND_DOWN" } });
            Equal(0, problems.Count);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    static void FastStepAndEfficiencySettings()
    {
        var settingsType = main.GetNestedType("ExportSettings", Any);
        var defaults = settingsType.GetMethod("Defaults", Any).Invoke(null, null);
        Equal(false, settingsType.GetProperty("FastStep").GetValue(defaults, null));
        Equal(true, settingsType.GetProperty("UseExportCache").GetValue(defaults, null));
        Equal(true, settingsType.GetProperty("DirectDxf").GetValue(defaults, null));

        // Toggling FastStep changes ContentSettings so SkipUnchanged & ExportCache never reuse AP214 for FastStep.
        string normalStamp = (string)Call("ContentSettings", defaults, 1);
        settingsType.GetProperty("FastStep").SetValue(defaults, true, null);
        string fastStamp = (string)Call("ContentSettings", defaults, 1);
        True(normalStamp != fastStamp, "FastStep invalidates content stamp");

        // RowNeedsSheetFlatten returns false for plate-only flat outputs and true for sheet-metal flat outputs.
        var rowType = main.GetNestedType("Row", Any);
        var flatType = main.GetNestedType("Flat", Any);
        var outputType = main.GetNestedType("Output", Any);
        var row = Activator.CreateInstance(rowType, true);
        var flats = rowType.GetField("Flats").GetValue(row);
        var plateFlat = Activator.CreateInstance(flatType, true);
        flatType.GetField("Item").SetValue(plateFlat, "Cut-List-Item4");
        flatType.GetField("Plate").SetValue(plateFlat, true);
        flats.GetType().GetMethod("Add").Invoke(flats, new[] { plateFlat });
        var sheetFlat = Activator.CreateInstance(flatType, true);
        flatType.GetField("Item").SetValue(sheetFlat, "Sheet<1>");
        flatType.GetField("Plate").SetValue(sheetFlat, false);
        flats.GetType().GetMethod("Add").Invoke(flats, new[] { sheetFlat });

        Func<string, string, object> mkOut = (kind, item) => {
            var o = Activator.CreateInstance(outputType, true);
            Set(o, "Kind", kind);
            Set(o, "Format", "dxf");
            Set(o, "Item", item);
            return o;
        };
        var outListType = typeof(List<>).MakeGenericType(outputType);
        Func<object[], object> mkList = arr => {
            var l = Activator.CreateInstance(outListType);
            foreach (var x in arr) outListType.GetMethod("Add").Invoke(l, new[] { x });
            return l;
        };
        True(!(bool)Call("RowNeedsSheetFlatten", row, mkList(new[] { mkOut("flat", "Cut-List-Item4") })), "plate-only does not need sheet flatten");
        True((bool)Call("RowNeedsSheetFlatten", row, mkList(new[] { mkOut("flat", "Sheet<1>") })), "sheet-metal flat needs sheet flatten");
        True(!(bool)Call("RowNeedsSheetFlatten", row, mkList(new[] { mkOut("model", "") })), "model step does not need sheet flatten");

        // ShortenOutputPath keeps normal paths untouched and truncates >250-char imported STEP body paths uniquely.
        string normal = @"C:\Exports\STEP\Bracket.step";
        Equal(normal, Call("ShortenOutputPath", normal));
        string longA = @"C:\Users\jerem\Desktop\Exports\STEP\SSPE1-18-56CRD_" + new string('X', 210) + "_M5-1-solid1.step";
        string longB = @"C:\Users\jerem\Desktop\Exports\STEP\SSPE1-18-56CRD_" + new string('X', 210) + "_M5-2-solid1.step";
        string shortA = (string)Call("ShortenOutputPath", longA);
        string shortB = (string)Call("ShortenOutputPath", longB);
        True(shortA.Length < 250 && shortA.EndsWith(".step"), "shortened path fits under MAX_PATH: " + shortA.Length);
        True(shortA != shortB, "two long paths with different suffixes stay unique");
        Equal(shortA, Call("CheckPath", shortA, ".step"));
    }
}
