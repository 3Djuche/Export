// Tests for the add-in's own logic (AutoExport.dll), run without SolidWorks.
// Build and run with Test.cmd. They call the add-in's private helpers through reflection, so the add-in's code
// doesn't have to change to be testable; anything that needs SolidWorks itself is tested in SolidWorks.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static class AddInTests
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static Assembly addIn;
    static Type main;
    static int failures, passes;

    static int Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AutoExport.dll");
        addIn = Assembly.LoadFrom(path);
        main = addIn.GetType("AutoExport.AddIn", true);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        Test("a full path with the format's extension is accepted", AcceptsPaths);
        Test("relative paths, wrong extensions and bad names are refused", RefusesPaths);
        Test("an existing file is replaced, skipped or kept with a number", Conflicts);
        Test("Open folder opens the deepest folder holding every file", CommonFolders);
        Test("settings from the window are checked and defaults fill the gaps", CleansSettings);
        Test("saved settings missing a newer setting get its default, not off", SavedSettingsKeepDefaults);
        Test("a drawing shows a model by its path, or by its name beside the drawing or when its path is gone", DrawingMatches);
        Test("file names drop the extension and a virtual component's assembly", FileStems);
        Test("Stop requests are recognized on the reader thread", CancelRequests);
        Test("replies carry the request number and any warnings", RepliesCarryRequest);
        Test("pushes never carry a request number", PushesCarryNothing);
        Test("only Save, Export and presets save settings", SavingActions);
        Test("DXF: the bend lines are found and put on their own layer, color, line type and weight", RestylesBendLines);
        Test("DXF: a dashed or center line type is added to the file when it's missing", AddsLinetype);
        Test("DXF: R12 files get the layer and color but no line weight", OldDxfHasNoLineweight);
        Test("DXF: bend notes go at their bend lines when the file is in the model's coordinates", PlacesNotes);
        Test("DXF: a turned, mirrored or millimeter file is lined up with the model", FindsPlacements);
        Test("DXF: notes are left out when a symmetric pattern could put them on the wrong bends", SkipsAmbiguousNotes);
        Test("DXF: a file without bend lines is kept as SolidWorks wrote it", NoBendLines);
        Test("DXF: one export is enough when the model's bend lines show where the file's are", FinishesSingle);
        Test("DXF: one export is enough for a turned file when only one placement fits", FinishesSingleTurned);
        Test("DXF: one export isn't trusted when the bend lines could be outline edges; it asks for two", SingleFallsBack);
        Test("export times read as seconds or minutes", Durations);
        Test("an export's chosen time is read, a time already here is now, and times are said as people say them", ExportTimes);
        Test("the scheduled task starts the background program at each waiting export's time, as the user, waking the computer", ScheduledTask);
        Test("an overnight job's result counts its files and keeps why any failed", OvernightAnswers);
        Test("the overnight program's progress is read line by line, however it's written", LineStreams);
        Test("in the background SolidWorks, a fault inside SolidWorks stops the export for a fresh one", SolidWorksFaults);
        Test("a flat body of one thickness is a plate, with its thickness and size; a block or a stepped body isn't", FindsPlates);
        Test("plate sizes are written in the part's units", PlateLengths);
        Test("a washer (round, with one round hole) isn't a plate; a round plate with bolt holes or a square one is", FindsWashers);
        Test("a part is in a library folder when its file is in it or a folder under it", LibraryFolders);
        Test("DXF: bend note text drops what SolidWorks didn't report", NoteTexts);
        Test("the export report is a CSV with each file's details, safe for spreadsheets", WritesReport);
        Test("the zip holds the files under their folders", WritesZip);
        Test("SolidWorks' option values read as words and Parasolid versions", OptionLabels);
        Test("a batch folder lists its parts and assemblies, with subfolders when asked", ListsModelFiles);
        Test("a bend line belongs to the bend whose faces hold it, the smallest when they nest", BendsByPlace);
        Test("DXF: a part's flat patterns are combined side by side, labeled, without overlapping", CombinesFlatPatterns);
        Test("DXF: combining keeps arcs drawn with a downward extrusion in place", CombinesMirroredArcs);
        Test("DXF: the layout fills rows and never overlaps", LaysOutRows);
        Test("DXF: a polyline's arcs count toward its size, so they don't overlap the next pattern", CombinesBulges);
        Test("DXF: the combined file's extents cover every pattern", CombinedExtents);
        Test("DXF: labels wider than their patterns get room, so they don't run into each other", LabelsDontOverlap);

        Console.WriteLine();
        Console.WriteLine(passes + " passed, " + failures + " failed.");
        return failures == 0 ? 0 : 1;
    }

    // ---------- Tests ----------

    static void AcceptsPaths()
    {
        Equal(@"C:\Jobs\Exports\STEP\Bracket.step", Call("CheckPath", @"C:\Jobs\Exports\STEP\Bracket.step", ".step"));
        Equal(@"C:\Jobs\Exports\Bracket.STEP", Call("CheckPath", @"C:\Jobs\Exports\Bracket.STEP", ".step"));
        Equal(@"C:\Jobs\Laser\Panel.dxf", Call("CheckPath", @"C:\Jobs\Exports\..\Laser\Panel.dxf", ".dxf"));
    }

    static void RefusesPaths()
    {
        Throws(() => Call("CheckPath", @"Exports\Bracket.step", ".step"), "relative path");
        Throws(() => Call("CheckPath", @"C:\Jobs\Bracket.igs", ".step"), "wrong extension");
        Throws(() => Call("CheckPath", @"C:\Jobs\.step\", ".step"), "no file name");
        Throws(() => Call("CheckPath", @"C:\Jobs\" + new string('a', 260) + ".step", ".step"), "too long");
    }

    static void Conflicts()
    {
        string folder = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string file = Path.Combine(folder, "Bracket.step");
            Equal(file, ResolveConflict(file, "skip").Key);
            Equal(false, ResolveConflict(file, "skip").Value);
            File.WriteAllText(file, "");
            Equal(file, ResolveConflict(file, "replace").Key);
            Equal(false, ResolveConflict(file, "replace").Value);
            Equal(true, ResolveConflict(file, "skip").Value);
            Equal(Path.Combine(folder, "Bracket (2).step"), ResolveConflict(file, "number").Key);
            File.WriteAllText(Path.Combine(folder, "Bracket (2).step"), "");
            Equal(Path.Combine(folder, "Bracket (3).step"), ResolveConflict(file, "number").Key);
        }
        finally { Directory.Delete(folder, true); }
    }

    static void CommonFolders()
    {
        Equal("", Call("CommonFolder", new List<string>()));
        Equal(@"C:\Jobs\Exports\STEP", Call("CommonFolder", new List<string> { @"C:\Jobs\Exports\STEP" }));
        Equal(@"C:\Jobs\Exports", Call("CommonFolder", new List<string> { @"C:\Jobs\Exports\STEP", @"C:\Jobs\exports\DXF\0.06" }));
        Equal(@"C:\", Call("CommonFolder", new List<string> { @"C:\Jobs", @"C:\Other" }));
        Equal("", Call("CommonFolder", new List<string> { @"C:\Jobs", @"D:\Jobs" }));
    }

    static void WritesReport()
    {
        string folder = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var results = new List<Dictionary<string, object>> {
                new Dictionary<string, object> { { "status", "ok" }, { "file", Path.Combine(folder, "DXF", "Bracket.dxf") }, { "message", "" }, { "seconds", 2.4 } },
                new Dictionary<string, object> { { "status", "failed" }, { "file", Path.Combine(folder, "STEP", "Odd, name.step") }, { "message", "SolidWorks couldn't export it." } }
            };
            var details = new List<string[]> {
                new[] { "Flat pattern", "DXF", "Bracket", "Default", "Cut-List-Item1", "BRACKET 11 GA", "8", "AISI 304", "0.12", "6.5", "4.25" },
                new[] { "3D", "STEP", "=HYPERLINK(1)", "Default", "", "PLATE 6\" SQ", "-1", "", "", "", "" }
            };
            string path = (string)Call("WriteReport", folder, "Frame.SLDASM", results, details);
            Equal(Path.Combine(folder, "Frame export report.csv"), path);
            var bytes = File.ReadAllBytes(path);
            True(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "starts with a UTF-8 byte-order mark");
            var lines = File.ReadAllLines(path);
            Equal(3, lines.Length);
            Equal("File,Folder,Status,Kind,Format,Part,Configuration,Item,Description,Quantity,Material,Thickness,Length,Width,Note,Seconds", lines[0]);
            Equal("Bracket.dxf," + Path.Combine(folder, "DXF") + ",ok,Flat pattern,DXF,Bracket,Default,Cut-List-Item1,BRACKET 11 GA,8,AISI 304,0.12,6.5,4.25,,2.4", lines[1]);
            // Commas and quotes are quoted, quotes doubled (a file name can't hold quotes on Windows, so a Description
            // does here); a formula is made text; a negative number stays a number.
            True(lines[2].StartsWith("\"Odd, name.step\","), "quoted name: " + lines[2]);
            True(lines[2].Contains(",\"PLATE 6\"\" SQ\","), "quotes doubled: " + lines[2]);
            True(lines[2].Contains(",'=HYPERLINK(1),"), "formula made text: " + lines[2]);
            True(lines[2].Contains(",-1,"), "number kept: " + lines[2]);
        }
        finally { Directory.Delete(folder, true); }
    }

    static void WritesZip()
    {
        string folder = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "DXF"));
        Directory.CreateDirectory(Path.Combine(folder, "STEP"));
        try
        {
            File.WriteAllText(Path.Combine(folder, "DXF", "Bracket.dxf"), "dxf");
            File.WriteAllText(Path.Combine(folder, "STEP", "Frame.step"), "step");
            File.WriteAllText(Path.Combine(folder, "Old.step"), "not this one");
            string path = (string)Call("WriteZip", folder, "Frame.SLDASM",
                new List<string> { Path.Combine(folder, "DXF", "Bracket.dxf"), Path.Combine(folder, "STEP", "Frame.step"), Path.Combine(folder, "Missing.step") });
            Equal(Path.Combine(folder, "Frame export.zip"), path);
            var names = ZipNames(path);
            Equal("DXF/Bracket.dxf,STEP/Frame.step", String.Join(",", names.OrderBy(name => name)));
            True(!File.Exists(path + ".partial"), "no partial file left");
            // Again: replaced, not added to.
            Call("WriteZip", folder, "Frame.SLDASM", new List<string> { Path.Combine(folder, "STEP", "Frame.step") });
            Equal("STEP/Frame.step", String.Join(",", ZipNames(path)));
        }
        finally { Directory.Delete(folder, true); }
    }

    static List<string> ZipNames(string path)
    {
        // Central directory entries: signature 0x02014b50, name length at +28, name at +46.
        var bytes = File.ReadAllBytes(path);
        var names = new List<string>();
        for (int i = 0; i + 46 < bytes.Length; i++)
        {
            if (bytes[i] != 0x50 || bytes[i + 1] != 0x4b || bytes[i + 2] != 0x01 || bytes[i + 3] != 0x02) continue;
            int length = bytes[i + 28] | (bytes[i + 29] << 8);
            names.Add(Encoding.UTF8.GetString(bytes, i + 46, length));
        }
        return names;
    }

    static void ListsModelFiles()
    {
        string folder = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "Sub"));
        try
        {
            foreach (var name in new[] { "Bracket.SLDPRT", "Frame.SLDASM", "Frame.SLDDRW", "~$Bracket.SLDPRT", "notes.txt", Path.Combine("Sub", "Leg.sldprt") })
                File.WriteAllText(Path.Combine(folder, name), "");
            var method = main.GetMethod("ModelFiles", Any);
            var arguments = new object[] { folder, false, null };
            var files = ((List<string>)method.Invoke(null, arguments)).Select(Path.GetFileName).ToList();
            Equal("Bracket.SLDPRT,Frame.SLDASM", String.Join(",", files));
            Equal(false, arguments[2]);
            arguments = new object[] { folder, true, null };
            files = ((List<string>)method.Invoke(null, arguments)).Select(file => file.Substring(folder.Length + 1)).ToList();
            Equal("Bracket.SLDPRT,Frame.SLDASM," + Path.Combine("Sub", "Leg.sldprt"), String.Join(",", files));
        }
        finally { Directory.Delete(folder, true); }
    }

    static void OptionLabels()
    {
        Equal("29.0", Call("ParasolidVersion", "swParasolidOutputVersion_290"));
        Equal("12.1", Call("ParasolidVersion", "swParasolidOutputVersion_121"));
        Equal("Latest", Call("ParasolidVersion", "swParasolidOutputVersion_latest"));
        Equal("Fine", Call("Words", "Fine"));
        Equal("Trimmed surfaces", Call("Words", "TrimmedSurfaces"));
        Equal("Manifold solid", Call("Words", "Manifold_Solid"));
    }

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

    static void DrawingMatches()
    {
        string root = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        string original = Path.Combine(root, "Job 100"), copy = Path.Combine(root, "Job 100 copy"), other = Path.Combine(root, "Library");
        foreach (var folder in new[] { original, copy, other }) Directory.CreateDirectory(folder);
        try
        {
            foreach (var folder in new[] { original, copy, other }) File.WriteAllText(Path.Combine(folder, "Bracket.SLDPRT"), "");
            Func<string, string, string, object> shows = (reference, model, drawing) => Call("Shows", reference, model, drawing);
            string originalPart = Path.Combine(original, "Bracket.SLDPRT");
            // The drawing's own part.
            Equal(true, shows(originalPart, originalPart, Path.Combine(original, "Bracket.SLDDRW")));
            // A copied project folder: its drawing still records the original's path, but SolidWorks opens the copy
            // beside it, so it's the copy's drawing.
            Equal(true, shows(originalPart, Path.Combine(copy, "Bracket.SLDPRT"), Path.Combine(copy, "Bracket.SLDDRW")));
            // A same-named part in some other folder, while the recorded one is still there: a different model.
            Equal(false, shows(originalPart, Path.Combine(other, "Bracket.SLDPRT"), Path.Combine(copy, "Bracket.SLDDRW")));
            // The recorded part is gone (moved): the name decides.
            Equal(true, shows(Path.Combine(root, "Gone", "Bracket.SLDPRT"), Path.Combine(other, "Bracket.SLDPRT"), Path.Combine(copy, "Bracket.SLDDRW")));
            // A different name never matches.
            Equal(false, shows(Path.Combine(original, "Plate.SLDPRT"), originalPart, Path.Combine(original, "Bracket.SLDDRW")));
        }
        finally { Directory.Delete(root, true); }
    }

    static void SavedSettingsKeepDefaults()
    {
        var type = Nested("ExportSettings");
        var fromJson = type.GetMethod("FromJson", Any);
        // Saved by a build that had none of the bend-line, label or folder settings yet, with one setting turned off.
        var saved = fromJson.Invoke(null, new object[] { "{\"PartFormats\":\"step,stl\",\"UncheckToolbox\":false,\"StepAP\":242,\"Unknown\":1}" });
        var clean = Invoke(saved, "Clean");
        Equal("step,stl", Get(clean, "PartFormats"));
        Equal(242, Get(clean, "StepAP"));
        Equal(false, Get(clean, "UncheckToolbox"));
        Equal(true, Get(clean, "LabelCombined"));
        Equal(true, Get(clean, "BendStyling"));
        Equal(true, Get(clean, "IncludeSubassemblies"));
        Equal(true, Get(clean, "FolderPerFormat"));
        Equal(25, Get(clean, "BendLineweight"));
        Equal(1 | 4, Get(clean, "FlatOptions"));
        Equal(3.0, Get(clean, "BendNoteHeight"));
        Equal(null, fromJson.Invoke(null, new object[] { "[1, 2]" }));
    }

    static void CleansSettings()
    {
        var type = Nested("ExportSettings");
        var raw = Activator.CreateInstance(type, true);
        Set(raw, "PartFormats", "stl, step,nonsense,step,dxf");
        Set(raw, "SheetFormats", "dwg,step");
        Set(raw, "BodyFormats", "");
        Set(raw, "Conflict", "number");
        Set(raw, "StepAP", 999);
        Set(raw, "DxfVersion", "R2018");
        Set(raw, "FlatOptions", 64 | 4096);
        Set(raw, "Theme", "neon");
        Set(raw, "Font", "Comic; Sans");
        var clean = Invoke(raw, "Clean");
        Equal("step,stl", Get(clean, "PartFormats"));
        Equal("step,dwg", Get(clean, "SheetFormats"));
        Equal("", Get(clean, "BodyFormats"));
        Equal("step", Get(clean, "AssemblyFormats"));
        Equal("number", Get(clean, "Conflict"));
        Equal(214, Get(clean, "StepAP"));
        Equal("R2018", Get(clean, "DxfVersion"));
        Equal(1 | 64, Get(clean, "FlatOptions"));
        Equal("white", Get(clean, "Theme"));
        Equal("Segoe UI", Get(clean, "Font"));
        Equal("{name}", Get(clean, "NameTemplate"));
        Equal("Exports", Get(clean, "Subfolder"));
        Equal("document", Get(clean, "OutputLocation"));
    }

    static void FileStems()
    {
        Equal("Bracket", Call("FileStem", @"C:\Jobs\Bracket.SLDPRT"));
        Equal("Frame", Call("FileStem", @"C:\Jobs\Frame.sldasm"));
        Equal("Part1", Call("FileStem", @"C:\Temp\Part1^Frame.sldprt"));
        Equal("Part2", Call("FileStem", "Part2"));
    }

    static void CancelRequests()
    {
        True((bool)Call("IsCancelRequest", "{\"Action\":\"cancelExport\"}"), "cancelExport");
        True(!(bool)Call("IsCancelRequest", "{\"Action\":\"export\",\"RequestId\":3}"), "export");
        True(!(bool)Call("IsCancelRequest", (string)null), "null");
    }

    static void RepliesCarryRequest()
    {
        var session = NewSession();
        SetField(session, "RequestId", 7);
        Field<List<string>>(session, "Warnings").Add("Leg.SLDPRT was left on configuration Long.");
        Call("Reply", session, new { type = "done", message = "Exported." });
        string line = Output(session);
        True(line.StartsWith("{\"requestId\":7,\"warning\":\"Leg.SLDPRT was left on configuration Long.\",\"type\":\"done\""),
            "reply was " + line);
    }

    static void PushesCarryNothing()
    {
        var session = NewSession();
        SetField(session, "RequestId", 7);
        Call("Push", session, new { type = "progress", push = true, done = 1, total = 2 });
        Equal("{\"type\":\"progress\",\"push\":true,\"done\":1,\"total\":2}", Output(session));
    }

    static void SavingActions()
    {
        foreach (var action in new[] { "save", "export", "presets" })
            True((bool)Call("SavesSettings", action), action + " saves");
        foreach (var action in new[] { "refresh", "selectDocument", "preview", "browse", "openFolder", "presetExport", "presetImport",
            "queueList", "queueRemove", "queueRunNow", "exportBackground", "queueExport", "queueSchedule" })
            True(!(bool)Call("SavesSettings", action), action + " doesn't save");
    }

    // ---------- DXF ----------

    // An outline (a 6 x 4 rectangle) and, in the "with" file, two bend lines across it at x = 2 and x = 4.
    static readonly double[][] Outline = { new[] { 0.0, 0, 6, 0 }, new[] { 6.0, 0, 6, 4 }, new[] { 6.0, 4, 0, 4 }, new[] { 0.0, 4, 0, 0 } };
    static readonly double[][] BendLines = { new[] { 2.0, 0, 2, 4 }, new[] { 4.0, 0, 4, 4 } };

    static string DxfFile(bool modern, IEnumerable<double[]> lines, int firstHandle)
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
        string folder = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string without = Path.Combine(folder, "without.dxf"), with = Path.Combine(folder, "with.dxf"), output = Path.Combine(folder, "out.dxf");
        File.WriteAllText(without, DxfFile(modern, Outline, 0x20));
        File.WriteAllText(with, DxfFile(modern, withBendLines ? Outline.Concat(bendLines ?? BendLines) : Outline, 0x40));
        var type = addIn.GetType("AutoExport.DxfBendLines", true);
        var style = Activator.CreateInstance(addIn.GetType("AutoExport.BendStyle", true), true);
        if (setStyle != null) setStyle(style);
        var lineType = addIn.GetType("AutoExport.BendLine", true);
        var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType));
        if (bends != null) foreach (var bend in bends) list.Add(bend);
        var messages = (List<string>)type.GetMethod("Finish", Any).Invoke(null, new object[] { without, with, output, style, bends == null ? null : list });
        return new KeyValuePair<string, List<string>>(output, messages);
    }

    // Runs FinishSingle on one file made here (inches); returns the output path and its messages (null: export twice).
    static KeyValuePair<string, List<string>> Single(IEnumerable<double[]> fileLines, Action<object> setStyle, IEnumerable<object> bends)
    {
        string folder = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string with = Path.Combine(folder, "with.dxf"), output = Path.Combine(folder, "out.dxf");
        File.WriteAllText(with, DxfFile(true, fileLines, 0x40));
        var type = addIn.GetType("AutoExport.DxfBendLines", true);
        var style = Activator.CreateInstance(addIn.GetType("AutoExport.BendStyle", true), true);
        if (setStyle != null) setStyle(style);
        var lineType = addIn.GetType("AutoExport.BendLine", true);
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

    public sealed class FakeCurve { public bool Line = true; public bool Circle; public bool IsLine() { return Line; } public bool IsCircle() { return Circle; } }
    public sealed class FakeLoop { public object[] Edges; public object GetEdges() { return Edges; } }
    public sealed class FakeRoundEdge { public bool Round = true; public object GetCurve() { return new FakeCurve { Line = !Round, Circle = Round }; } }
    public sealed class FakeLoopFace { public object[] Loops; public object GetLoops() { return Loops; } }
    public sealed class FakeVertex { public double[] Point; public object GetPoint() { return Point; } }
    public sealed class FakeEdge
    {
        public FakeVertex Start, End;
        public object GetStartVertex() { return Start; }
        public object GetEndVertex() { return End; }
        public object GetCurve() { return new FakeCurve(); }
    }
    public sealed class FakeSurface
    {
        public double[] Parameters;
        public bool IsPlane() { return Parameters != null; }
        public object PlaneParams { get { return Parameters; } }
    }
    public sealed class FakeFace
    {
        public FakeSurface Surface; public double Area; public object[] Edges = new object[0]; public float[] Triangles;
        public object GetSurface() { return Surface; }
        public bool FaceInSurfaceSense() { return true; }
        public double GetArea() { return Area; }
        public object GetEdges() { return Edges; }
        public object GetTessTriangles(bool noConversion) { return Triangles; }
    }
    public sealed class FakeBody
    {
        public object[] Faces; public double Volume; public bool Sheet;
        public bool IsSheetMetal() { return Sheet; }
        public object GetFaces() { return Faces; }
        public object GetMassProperties(double density) { return new[] { 0.0, 0, 0, Volume, 0, 0 }; }
    }

    // A box `x` by `y` by `z`, lying on the XY plane: its top face has edges and a tessellation; the sides are planes too.
    static FakeBody Box(double x, double y, double z, double volume = double.NaN)
    {
        Func<double, double, double, FakeVertex> at = (a, b, c) => new FakeVertex { Point = new[] { a, b, c } };
        var corners = new[] { at(0, 0, z), at(x, 0, z), at(x, y, z), at(0, y, z) };
        var top = new FakeFace {
            Surface = new FakeSurface { Parameters = new[] { 0.0, 0, 1, 0, 0, z } }, Area = x * y,
            Edges = Enumerable.Range(0, 4).Select(i => (object)new FakeEdge { Start = corners[i], End = corners[(i + 1) % 4] }).ToArray(),
            Triangles = new[] { 0f, 0, (float)z, (float)x, 0, (float)z, (float)x, (float)y, (float)z, 0, 0, (float)z, (float)x, (float)y, (float)z, 0, (float)y, (float)z }
        };
        Func<double[], double, FakeFace> side = (parameters, area) => new FakeFace { Surface = new FakeSurface { Parameters = parameters }, Area = area };
        var faces = new object[] {
            top, side(new[] { 0.0, 0, -1, 0, 0, 0 }, x * y),
            side(new[] { 1.0, 0, 0, x, 0, 0 }, y * z), side(new[] { -1.0, 0, 0, 0, 0, 0 }, y * z),
            side(new[] { 0.0, 1, 0, 0, y, 0 }, x * z), side(new[] { 0.0, -1, 0, 0, 0, 0 }, x * z) };
        return new FakeBody { Faces = faces, Volume = double.IsNaN(volume) ? x * y * z : volume };
    }

    static void FindsPlates()
    {
        var plate = Call("Plate", Box(0.15, 0.1, 0.0125));
        True(plate != null, "a 150 x 100 x 12.5 mm plate");
        Equal(0.0125, (double)GetField(plate, "Thickness"), 1e-9);
        // The size comes from SolidWorks' tessellation, which is in single precision.
        Equal(0.15, (double)GetField(plate, "Length"), 1e-6);
        Equal(0.1, (double)GetField(plate, "Width"), 1e-6);
        var origin = (double[])GetField(plate, "Origin");
        Equal(0.0125, origin[2], 1e-9);
        // A long bar on its side reads the same way round: length the longer side.
        var bar = Call("Plate", Box(0.05, 0.9, 0.006));
        Equal(0.9, (double)GetField(bar, "Length"), 1e-6);
        True(Call("Plate", Box(0.05, 0.05, 0.05)) == null, "a cube isn't a plate");
        True(Call("Plate", Box(0.15, 0.1, 0.0125, 0.15 * 0.1 * 0.0125 * 0.8)) == null, "a body with a step or pocket isn't");
        var sheet = Box(0.15, 0.1, 0.0125); sheet.Sheet = true;
        True(Call("Plate", sheet) == null, "sheet metal has its own flat pattern");
    }

    static void FindsWashers()
    {
        Func<bool[][], object> face = loops => new FakeLoopFace {
            Loops = loops.Select(edges => (object)new FakeLoop { Edges = edges.Select(round => (object)new FakeRoundEdge { Round = round }).ToArray() }).ToArray() };
        Equal(true, Call("Washer", face(new[] { new[] { true }, new[] { true } })));
        Equal(true, Call("Washer", face(new[] { new[] { true, true }, new[] { true } })));
        Equal(false, Call("Washer", face(new[] { new[] { true }, new[] { true }, new[] { true }, new[] { true } })));
        Equal(false, Call("Washer", face(new[] { new[] { false, false, false, false }, new[] { true } })));
        Equal(false, Call("Washer", face(new[] { new[] { true } })));
    }

    static void LibraryFolders()
    {
        var folders = new List<string> { Path.Combine(Path.GetTempPath(), "Vendor") + Path.DirectorySeparatorChar, Path.Combine(Path.GetTempPath(), "Lib") };
        Equal(true, Call("InFolders", Path.Combine(Path.GetTempPath(), "Vendor", "McMaster", "91251A540.SLDPRT"), folders));
        Equal(true, Call("InFolders", Path.Combine(Path.GetTempPath(), "Lib", "Washer.sldprt"), folders));
        Equal(false, Call("InFolders", Path.Combine(Path.GetTempPath(), "Library", "Plate.sldprt"), folders));
        Equal(false, Call("InFolders", "", folders));
    }

    static void PlateLengths()
    {
        Equal("0.500", Call("FormatLength", 0.0127, 3, 3));
        Equal("12.70", Call("FormatLength", 0.0127, 0, 2));
        Equal("1.27", Call("FormatLength", 0.0127, 1, 2));
    }

    static void Durations()
    {
        Equal("8.4 s", Call("Duration", 8.44));
        Equal("42 s", Call("Duration", 42.2));
        Equal("3 min 12 s", Call("Duration", 192.0));
    }

    static void ExportTimes()
    {
        var now = new DateTime(2026, 12, 3, 16, 15, 0);
        Equal(null, Call("ChosenTime", "now", now));
        Equal(null, Call("ChosenTime", "", now));
        Equal(null, Call("ChosenTime", "2026-12-03T16:00:00", now));   // already here: now
        Equal(new DateTime(2026, 12, 3, 17, 0, 0), Call("ChosenTime", "2026-12-03T17:00:00", now));
        Equal(new DateTime(2026, 12, 4, 1, 0, 0), Call("ChosenTime", "2026-12-04T01:00:00", now));
        Throws(() => Call("ChosenTime", "2026-12-20T17:00:00", now), "past a week");
        Throws(() => Call("ChosenTime", "five o'clock", now), "not a time");

        Equal(null, Call("RunTime", "now"));
        Equal(null, Call("RunTime", new object[] { null }));
        Equal(new DateTime(2026, 12, 3, 17, 0, 0), Call("RunTime", "2026-12-03T17:00:00"));
        Equal(DateTime.Today.AddHours(22), Call("RunTime", "tonight"));   // an earlier version's Tonight

        Equal("5:00 PM", Call("SpokenWhen", new DateTime(2026, 12, 3, 17, 0, 0), now));
        Equal("tomorrow 1:00 AM", Call("SpokenWhen", new DateTime(2026, 12, 4, 1, 0, 0), now));
        Equal("Sat 9:00 AM", Call("SpokenWhen", new DateTime(2026, 12, 5, 9, 0, 0), now));
    }

    static void ScheduledTask()
    {
        string worker = @"C:\Program Files\Auto Export\AutoExport.Worker.exe";
        var times = new List<DateTime> { new DateTime(2026, 12, 3, 17, 0, 0), new DateTime(2026, 12, 4, 1, 0, 0) };
        var xml = (string)Call("TaskXml", worker, times, @"PC\Jo & <Co>");
        var document = System.Xml.Linq.XDocument.Parse(xml);
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Func<string, string> value = name => document.Descendants(ns + name).Single().Value;
        var starts = document.Descendants(ns + "TimeTrigger").Select(trigger => trigger.Element(ns + "StartBoundary").Value).ToList();
        Equal(2, starts.Count);
        Equal("2026-12-03T17:00:00", starts[0]);
        Equal("2026-12-04T01:00:00", starts[1]);
        Equal(@"PC\Jo & <Co>", value("UserId"));
        Equal("InteractiveToken", value("LogonType"));
        Equal("true", value("WakeToRun"));
        Equal("true", value("StartWhenAvailable"));   // a time missed while the computer was off runs when it's back
        Equal("false", value("DisallowStartIfOnBatteries"));
        Equal(worker, value("Command"));
        Equal("--due", value("Arguments"));
        Equal(Path.GetDirectoryName(worker), value("WorkingDirectory"));
    }

    static void OvernightAnswers()
    {
        var result = Activator.CreateInstance(main.GetNestedType("OvernightResult", Any), true);
        string answer = "{\"type\":\"exported\",\"ok\":false,\"message\":\"1 file exported in 1 min 3 s, 1 skipped (already there), 1 failed to C:\\\\Out.\"," +
            "\"folder\":\"C:\\\\Out\",\"results\":[{\"status\":\"ok\",\"file\":\"C:\\\\Out\\\\A.dxf\",\"message\":\"\"}," +
            "{\"status\":\"skipped\",\"file\":\"C:\\\\Out\\\\B.dxf\",\"message\":\"\"}," +
            "{\"status\":\"failed\",\"file\":\"C:\\\\Out\\\\C.dxf\",\"message\":\"SolidWorks closed twice while writing this file, so it was left.\"}]," +
            "\"warning\":\"The zip couldn't be written: disk full\"}";
        Call("ReadAnswer", answer, result);
        Func<string, object> property = name => result.GetType().GetProperty(name).GetValue(result, null);
        Equal(false, property("Ok"));
        Equal(1, property("Written"));
        Equal(1, property("Skipped"));
        Equal(1, property("Failed"));
        Equal(@"C:\Out", property("Folder"));
        True(((string)property("Message")).StartsWith("1 file exported"), "message");
        True(((string)property("Message")).EndsWith("The zip couldn't be written: disk full"), "warning");
        var failures = (System.Collections.IList)property("Failures");
        Equal(1, failures.Count);
        Equal(@"C:\Out\C.dxf", failures[0].GetType().GetProperty("File").GetValue(failures[0], null));
    }

    static void SolidWorksFaults()
    {
        var sessionType = main.GetNestedType("Session", Any);
        Func<bool, object> session = background => {
            var made = Activator.CreateInstance(sessionType, true);
            sessionType.GetField("StopIfDocumentCloses").SetValue(made, background);
            return made;
        };
        Func<object, bool> faulted = made => (bool)sessionType.GetField("SolidWorksFaulted").GetValue(made);
        string fault = "No bend notes: The server threw an exception. (Exception from HRESULT: 0x80010105 (RPC_E_SERVERFAULT))";

        var inBackground = session(true);
        True(!(bool)Call("NoteFault", inBackground, "SolidWorks didn't report this flat pattern's bends."), "an ordinary note");
        True(!faulted(inBackground), "not faulted by an ordinary note");
        True((bool)Call("NoteFault", inBackground, fault), "a fault");
        True(faulted(inBackground), "faulted");
        True(!(bool)Call("NoteFault", inBackground, fault), "noted once");

        var inSolidWorks = session(false);
        True(!(bool)Call("NoteFault", inSolidWorks, fault), "the user's own SolidWorks carries on as before");
        True(!faulted(inSolidWorks), "not faulted in the user's SolidWorks");
    }

    static void LineStreams()
    {
        var lines = new List<string>();
        var stream = (Stream)Activator.CreateInstance(main.GetNestedType("LineStream", Any), new object[] { new Action<string>(lines.Add) });
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"a\":1");
        stream.Write(bytes, 0, bytes.Length);
        bytes = System.Text.Encoding.UTF8.GetBytes("}\r\n\n\u00B0 two\nthree");
        stream.Write(bytes, 0, bytes.Length);
        Equal(2, lines.Count);
        Equal("{\"a\":1}", lines[0]);
        Equal("\u00B0 two", lines[1]);
    }

    static object Bend(double x1, double y1, double x2, double y2, int direction, double angle, double radius, string name)
    {
        var bend = Activator.CreateInstance(addIn.GetType("AutoExport.BendLine", true), true);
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
        var find = addIn.GetType("AutoExport.DxfBendLines", true).GetMethod("FindPlacements", Any);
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
        var text = addIn.GetType("AutoExport.DxfBendLines", true).GetMethod("NoteText", Any);
        string format = "{direction} {angle}\u00B0 R{radius}";
        Equal("UP 90\u00B0 R0.030", text.Invoke(null, new object[] { format, Bend(0, 0, 1, 0, 1, 90, 0.03 * Inch, ""), true }));
        Equal("DOWN 120.5\u00B0 R1.50", text.Invoke(null, new object[] { format, Bend(0, 0, 1, 0, 2, 120.5, 0.0015, ""), false }));
        Equal("UP", text.Invoke(null, new object[] { format, Bend(0, 0, 1, 0, 1, Double.NaN, Double.NaN, ""), true }));
        Equal("90\u00B0 R0.030", text.Invoke(null, new object[] { format, Bend(0, 0, 1, 0, 0, 90, 0.03 * Inch, ""), true }));
    }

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
        string folder = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var paths = new List<string>();
        for (int i = 0; i < files.Length; i++) { string path = Path.Combine(folder, i + ".dxf"); File.WriteAllText(path, files[i]); paths.Add(path); }
        string output = Path.Combine(folder, "all.dxf");
        addIn.GetType("AutoExport.DxfBendLines", true).GetMethod("Combine", Any).Invoke(null, new object[] { paths, labels.ToList(), output });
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
        var dxf = addIn.GetType("AutoExport.DxfBendLines", true);
        foreach (var test in new[] { new { Shape = right, Box = new[] { 0.0, 0.0, 5.0, 2.0 } }, new { Shape = left, Box = new[] { -1.0, 0.0, 4.0, 2.0 } } })
        {
            string path = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N") + ".dxf");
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
        var width = addIn.GetType("AutoExport.DxfBendLines", true).GetMethod("LabelWidth", Any);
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
        string folder = Path.Combine(Path.GetTempPath(), "auto-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var paths = new List<string>();
        var files = new[] { FlatFile(0, 0, 6, 4, "0", 0x20), FlatFile(0, 0, 3, 8, "0", 0x20) };
        for (int i = 0; i < files.Length; i++) { string path = Path.Combine(folder, i + ".dxf"); File.WriteAllText(path, files[i]); paths.Add(path); }
        string output = Path.Combine(folder, "all.dxf");
        addIn.GetType("AutoExport.DxfBendLines", true).GetMethod("Combine", Any).Invoke(null, new object[] { paths, new List<string> { "", "" }, output });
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
        var layout = addIn.GetType("AutoExport.DxfBendLines", true).GetMethod("Layout", Any);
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

    static void Test(string name, Action body)
    {
        try { body(); passes++; Console.WriteLine("ok      " + name); }
        catch (Exception error)
        {
            failures++;
            var inner = error is TargetInvocationException && error.InnerException != null ? error.InnerException : error;
            Console.WriteLine("FAILED  " + name + ": " + inner.Message);
        }
    }

    static void True(bool condition, string what)
    {
        if (!condition) throw new Exception(what);
    }

    static void Equal(object expected, object actual)
    {
        if (!Equals(expected, actual))
            throw new Exception("expected " + (expected ?? "null") + ", got " + (actual ?? "null"));
    }

    static void Equal(double expected, double actual, double tolerance)
    {
        if (Math.Abs(expected - actual) > tolerance) throw new Exception("expected " + expected + ", got " + actual);
    }

    static void Throws(Action action, string what)
    {
        try { action(); }
        catch (TargetInvocationException) { return; }
        throw new Exception("no error for " + what);
    }

    static MethodInfo Method(Type type, string name, int arguments)
    {
        var method = type.GetMethods(Any).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == arguments);
        if (method == null) throw new Exception("the add-in has no " + name + " with " + arguments + " arguments");
        return method;
    }

    static object Call(string name, params object[] arguments)
    {
        return Method(main, name, arguments.Length).Invoke(null, arguments);
    }

    static object Invoke(object target, string name, params object[] arguments)
    {
        return Method(target.GetType(), name, arguments.Length).Invoke(target, arguments);
    }

    // ResolveConflict(path, policy, out skip): the path, and whether to skip.
    static KeyValuePair<string, bool> ResolveConflict(string path, string policy)
    {
        var arguments = new object[] { path, policy, false };
        var result = (string)Method(main, "ResolveConflict", 3).Invoke(null, arguments);
        return new KeyValuePair<string, bool>(result, (bool)arguments[2]);
    }

    static Type Nested(string name)
    {
        var type = main.GetNestedType(name, Any);
        if (type == null) throw new Exception("the add-in has no " + name);
        return type;
    }

    static FieldInfo FieldOf(object target, string name)
    {
        var field = target.GetType().GetField(name, Any);
        if (field == null) throw new Exception(target.GetType().Name + " has no field " + name);
        return field;
    }

    static T Field<T>(object target, string name) { return (T)FieldOf(target, name).GetValue(target); }
    static void SetField(object target, string name, object value) { FieldOf(target, name).SetValue(target, value); }
    static void Set(object target, string name, object value) { target.GetType().GetProperty(name, Any).SetValue(target, value, null); }
    static object Get(object target, string name) { return target.GetType().GetProperty(name, Any).GetValue(target, null); }
    static object GetField(object target, string name) { return target.GetType().GetField(name, Any).GetValue(target); }

    static object NewSession()
    {
        var session = Activator.CreateInstance(Nested("Session"), true);
        SetField(session, "Input", new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });
        return session;
    }

    static string Output(object session)
    {
        var writer = Field<StreamWriter>(session, "Input");
        return Encoding.UTF8.GetString(((MemoryStream)writer.BaseStream).ToArray()).Trim();
    }
}
