// Format options, drawings, settings and the window's requests.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static partial class AddInTests
{
    static void OptionLabels()
    {
        Equal("29.0", Call("ParasolidVersion", "swParasolidOutputVersion_290"));
        Equal("12.1", Call("ParasolidVersion", "swParasolidOutputVersion_121"));
        Equal("Latest", Call("ParasolidVersion", "swParasolidOutputVersion_latest"));
        Equal("Fine", Call("Words", "Fine"));
        Equal("Trimmed surfaces", Call("Words", "TrimmedSurfaces"));
        Equal("Manifold solid", Call("Words", "Manifold_Solid"));
    }

    static void DrawingMatches()
    {
        string root = Path.Combine(Path.GetTempPath(), "rray-export-tests-" + Guid.NewGuid().ToString("N"));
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

    static void ViewDxfDwgFormats()
    {
        var type = Nested("ExportSettings");
        var raw = Activator.CreateInstance(type, true);
        Set(raw, "AssemblyFormats", "step,3dpdf,view_dxf,view_dwg");
        Set(raw, "PartFormats", "3dpdf,view_dxf,view_dwg");
        Set(raw, "SheetFormats", "step,3dpdf,view_dxf,dxf");
        Set(raw, "BodyFormats", "3dpdf,view_dwg,dxf");
        var clean = Invoke(raw, "Clean");
        Equal("step,3dpdf,view_dxf,view_dwg", Get(clean, "AssemblyFormats"));
        Equal("3dpdf,view_dxf,view_dwg", Get(clean, "PartFormats"));
        Equal("step,3dpdf,view_dxf,dxf", Get(clean, "SheetFormats"));
        Equal("3dpdf,view_dwg,dxf", Get(clean, "BodyFormats"));

        var outputType = Nested("Output");
        var rowType = Nested("Row");
        var asmRow = Activator.CreateInstance(rowType, true);
        SetField(asmRow, "Kind", "assembly");
        SetField(asmRow, "Title", "Frame.SLDASM");
        var partRow = Activator.CreateInstance(rowType, true);
        SetField(partRow, "Kind", "part");
        SetField(partRow, "Title", "Bracket.SLDPRT");

        var dxfOut = Activator.CreateInstance(outputType, true);
        Set(dxfOut, "Kind", "model");
        Set(dxfOut, "Format", "view_dxf");
        Set(dxfOut, "File", @"C:\Jobs\Exports\2D DXF\Frame.dxf");
        Equal(@"C:\Jobs\Exports\2D DXF\Frame.dxf", Call("ValidateOutput", dxfOut, asmRow));

        var dwgOut = Activator.CreateInstance(outputType, true);
        Set(dwgOut, "Kind", "body");
        Set(dwgOut, "Format", "view_dwg");
        Set(dwgOut, "Item", "Body1");
        Set(dwgOut, "File", @"C:\Jobs\Exports\2D DWG\Bracket_Body1.dwg");
        Equal(@"C:\Jobs\Exports\2D DWG\Bracket_Body1.dwg", Call("ValidateOutput", dwgOut, partRow));

        var badOut = Activator.CreateInstance(outputType, true);
        Set(badOut, "Kind", "model");
        Set(badOut, "Format", "view_dxf");
        Set(badOut, "File", @"C:\Jobs\Exports\2D DXF\Frame.dwg");
        Throws(() => Call("ValidateOutput", badOut, asmRow), "wrong extension");

        var pdfOut = Activator.CreateInstance(outputType, true);
        Set(pdfOut, "Kind", "model");
        Set(pdfOut, "Format", "3dpdf");
        Set(pdfOut, "File", @"C:\Jobs\Exports\3D PDF\Frame.pdf");
        Equal(@"C:\Jobs\Exports\3D PDF\Frame.pdf", Call("ValidateOutput", pdfOut, asmRow));
    }

    // ---------- DXF ----------

    // An outline (a 6 x 4 rectangle) and, in the "with" file, two bend lines across it at x = 2 and x = 4.
    static readonly double[][] Outline = { new[] { 0.0, 0, 6, 0 }, new[] { 6.0, 0, 6, 4 }, new[] { 6.0, 4, 0, 4 }, new[] { 0.0, 4, 0, 0 } };
    static readonly double[][] BendLines = { new[] { 2.0, 0, 2, 4 }, new[] { 4.0, 0, 4, 4 } };
}
