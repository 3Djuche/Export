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

    static void SaveConfirmationPolicy()
    {
        var type = Nested("ExportSettings");
        var defaults = type.GetMethod("Defaults", Any).Invoke(null, null);
        Equal(false, Get(defaults, "AutoSaveBeforeExport"));

        Equal("ask", Call("EffectiveSavePolicy", "", false));
        Equal("ask", Call("EffectiveSavePolicy", (string)null, false));
        Equal("save", Call("EffectiveSavePolicy", "", true));
        Equal("save", Call("EffectiveSavePolicy", "save", false));
        Equal("skip", Call("EffectiveSavePolicy", "skip", true));
        Equal("ask", Call("EffectiveSavePolicy", "unknown", false));

        Equal("", Call("FormatDirtyPrompt", new List<string>()));
        Equal("Bracket.SLDPRT has unsaved changes. Background exports read what's saved on disk.",
            Call("FormatDirtyPrompt", new List<string> { "Bracket.SLDPRT" }));
        Equal("2 documents have unsaved changes (Frame.SLDASM, Bracket.SLDPRT). Background exports read what's saved on disk.",
            Call("FormatDirtyPrompt", new List<string> { "Frame.SLDASM", "Bracket.SLDPRT", "frame.sldasm" }));
        Equal("4 documents have unsaved changes (A.SLDPRT, B.SLDPRT, C.SLDPRT, ...). Background exports read what's saved on disk.",
            Call("FormatDirtyPrompt", new List<string> { "A.SLDPRT", "B.SLDPRT", "C.SLDPRT", "D.SLDPRT" }));
    }

    static void DrawingSearchFoldersTest()
    {
        string root = Path.Combine(Path.GetTempPath(), "rray-export-drw-" + Guid.NewGuid().ToString("N"));
        string models = Path.Combine(root, "Models");
        string drawings = Path.Combine(root, "Drawings");
        string sub = Path.Combine(drawings, "SheetMetal");
        string vault = Path.Combine(root, "VaultDrawings");
        foreach (var dir in new[] { models, drawings, sub, vault }) Directory.CreateDirectory(dir);
        try
        {
            string modelPath = Path.Combine(models, "Bracket.SLDPRT");
            File.WriteAllText(modelPath, "");
            File.WriteAllText(Path.Combine(drawings, "Bracket.SLDDRW"), "");
            File.WriteAllText(Path.Combine(drawings, "~$Bracket.SLDDRW"), "");
            File.WriteAllText(Path.Combine(sub, "Panel.SLDDRW"), "");

            var resolved = (List<string>)Call("ResolveDrawingSearchFolders", modelPath,
                new List<string> { @"..\Drawings", vault, @"..\Missing", @"..\Drawings\" });
            Equal(3, resolved.Count);
            Equal(Path.GetFullPath(models), resolved[0]);
            Equal(Path.GetFullPath(drawings), resolved[1]);
            Equal(Path.GetFullPath(vault), resolved[2]);

            var flat = (string[])Call("EnumerateDrawingsInFolder", drawings, false, 500);
            Equal(1, flat.Length);
            Equal("Bracket.SLDDRW", Path.GetFileName(flat[0]));

            var deep = (string[])Call("EnumerateDrawingsInFolder", drawings, true, 500);
            Equal(2, deep.Length);
            True(deep.Any(p => Path.GetFileName(p) == "Panel.SLDDRW"), "recursive found Panel.SLDDRW");
            True(deep.All(p => !Path.GetFileName(p).StartsWith("~$")), "skips SolidWorks temp drawings");
        }
        finally { Directory.Delete(root, true); }
    }

    static void PdfWatermarkTest()
    {
        var rowType = Nested("Row");
        var drwType = Nested("DrawingRow");
        var row = Activator.CreateInstance(rowType, true);
        SetField(row, "Name", "Bracket");
        SetField(row, "Configuration", "Default");
        SetField(row, "Quantity", 2);
        SetField(row, "Material", "AISI 304");
        Field<Dictionary<string, string>>(row, "Properties")["Revision"] = "B";
        Field<Dictionary<string, string>>(row, "Properties")["State"] = "In Work";
        var drw = Activator.CreateInstance(drwType, true);
        SetField(drw, "Name", "Bracket");
        Equal("PRELIMINARY REV B - 2026-12-28 (In Work)",
            Call("RenderWatermarkText", "PRELIMINARY REV {rev} - {date} ({prop:State})", row, drw, 1, "2026-12-28", (Dictionary<string, string>)null));

        var settingsType = Nested("ExportSettings");
        var sOff = settingsType.GetMethod("Defaults", Any).Invoke(null, null);
        var sOn = settingsType.GetMethod("Defaults", Any).Invoke(null, null);
        Set(sOn, "PdfWatermark", true);
        Set(sOn, "PdfWatermarkText", "PRELIMINARY - REV B");
        True(!Equals(Call("ContentSettings", sOff, 1), Call("ContentSettings", sOn, 1)), "watermark changes content stamp");

        string root = Path.Combine(Path.GetTempPath(), "rray-export-wm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string pdf1 = Path.Combine(root, "a.pdf");
            string pdf2 = Path.Combine(root, "b.pdf");
            string combined = Path.Combine(root, "all.pdf");
            WriteTestPdf(pdf1, "Page 1");
            WriteTestPdf(pdf2, "Page 2");

            var pdfCombine = addIn.GetType("RRay.Export.PdfCombine", true);
            pdfCombine.GetMethod("Watermark", Any).Invoke(null, new object[] { pdf1, "PRELIMINARY REV B" });
            pdfCombine.GetMethod("Watermark", Any).Invoke(null, new object[] { pdf2, "PRELIMINARY REV B" });

            string stampedText = Encoding.GetEncoding(28591).GetString(File.ReadAllBytes(pdf1));
            True(stampedText.StartsWith("%PDF-1.7"), "valid PDF header");
            True(stampedText.Contains("/F_RRAY_WM"), "watermark font resource added");
            True(stampedText.Contains("/GS_RRAY_WM"), "watermark transparency state added");
            True(stampedText.Contains("(PRELIMINARY REV B) Tj"), "watermark text stream written");

            var counts = (int[])pdfCombine.GetMethod("Combine", Any).Invoke(null, new object[] {
                new List<string> { pdf1, pdf2 }, new List<string> { "Bracket", "Panel" }, combined });
            Equal(2, counts.Length);
            Equal(1, counts[0]);
            Equal(1, counts[1]);
            True(File.Exists(combined), "watermarked PDFs combine cleanly");
        }
        finally { Directory.Delete(root, true); }
    }

    static void WriteTestPdf(string path, string text)
    {
        var sb = new StringBuilder();
        var offsets = new List<int>();
        Action<string> obj = body => { offsets.Add(sb.Length); sb.Append(offsets.Count).Append(" 0 obj\n").Append(body).Append("\nendobj\n"); };
        sb.Append("%PDF-1.4\n");
        obj("<</Type /Catalog /Pages 2 0 R>>");
        obj("<</Type /Pages /Count 1 /Kids [3 0 R]>>");
        obj("<</Type /Page /Parent 2 0 R /MediaBox [0 0 792 612] /Resources <</Font <</F1 4 0 R>>>> /Contents 5 0 R>>");
        obj("<</Type /Font /Subtype /Type1 /BaseFont /Helvetica>>");
        string stream = "BT /F1 12 Tf 72 540 Td (" + text + ") Tj ET";
        obj("<</Length " + stream.Length + ">>\nstream\n" + stream + "\nendstream");
        int xref = sb.Length;
        sb.Append("xref\n0 ").Append(offsets.Count + 1).Append("\n0000000000 65535 f\r\n");
        foreach (int offset in offsets) sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n\r\n");
        sb.Append("trailer\n<</Size ").Append(offsets.Count + 1).Append(" /Root 1 0 R>>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.GetEncoding(28591).GetBytes(sb.ToString()));
    }

    static void PdmAndStartupDialogGuardrails()
    {
        Equal(true, Call("ShouldUnloadBackgroundAddIn", "SOLIDWORKS PDM", false));
        Equal(false, Call("ShouldUnloadBackgroundAddIn", "SOLIDWORKS PDM", true));
        Equal(true, Call("ShouldUnloadBackgroundAddIn", "SOLIDWORKS Simulation", true));
        Equal(false, Call("ShouldUnloadBackgroundAddIn", "RRay Export", false));

        var snl = Call("ClassifyStartupDialog", "SolidNetWork License Manager") as string;
        True(!String.IsNullOrEmpty(snl) && snl.Contains("license"), "detects SNL dialog");
        var login = Call("ClassifyStartupDialog", "3DEXPERIENCE Sign In") as string;
        True(!String.IsNullOrEmpty(login) && login.Contains("3DEXPERIENCE"), "detects 3DEXPERIENCE sign-in");
        Equal(null, Call("ClassifyStartupDialog", "SOLIDWORKS 2026"));
    }

    static void TeamPresetsAndDiagnosticsZip()
    {
        string root = Path.Combine(Path.GetTempPath(), "rray-export-diag-" + Guid.NewGuid().ToString("N"));
        string teamDir = Path.Combine(root, "team");
        string dataDir = Path.Combine(root, "appdata");
        string doneDir = Path.Combine(dataDir, "queue", "done");
        Directory.CreateDirectory(teamDir);
        Directory.CreateDirectory(doneDir);
        try
        {
            File.WriteAllText(Path.Combine(teamDir, "laser.json"), "{\"name\":\"Shop Laser\",\"settings\":{\"PartFormats\":\"step\"}}");
            File.WriteAllText(Path.Combine(teamDir, "broken.json"), "{not json");
            var storeType = Nested("PresetStore");
            var loaded = (List<object>)storeType.GetMethod("LoadTeam", Any).Invoke(null, new object[] { teamDir });
            Equal(1, loaded.Count);
            var first = (Dictionary<string, object>)loaded[0];
            Equal("Shop Laser", first["name"]);
            Equal(true, first["shared"]);

            File.WriteAllText(Path.Combine(dataDir, "export.log"), "2026-12-28 test log line\r\n");
            File.WriteAllText(Path.Combine(doneDir, "20261228-100000-000.json"),
                "{\"Id\":\"1\",\"Title\":\"Frame.SLDASM\",\"Ok\":true,\"Written\":3,\"Answer\":\"huge-payload\"}");
            var settingsType = Nested("ExportSettings");
            var defaults = settingsType.GetMethod("Defaults", Any).Invoke(null, null);
            string zipPath = Path.Combine(root, "diag.zip");
            Call("WriteDiagnosticsZip", zipPath, defaults, "34.0.0", "Shop Laser", dataDir);
            True(File.Exists(zipPath), "diagnostics zip created");
            using (var fs = File.OpenRead(zipPath))
            using (var archive = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
            {
                var names = archive.Entries.Select(e => e.FullName).ToList();
                True(names.Contains("diagnostics.json"), "contains diagnostics.json");
                True(names.Contains("logs/export.log"), "contains logs/export.log");
                using (var reader = new StreamReader(archive.GetEntry("diagnostics.json").Open()))
                {
                    string json = reader.ReadToEnd();
                    True(json.Contains("34.0.0"), "includes SW revision");
                    True(json.Contains("Shop Laser"), "includes active preset");
                    True(!json.Contains("huge-payload"), "strips bulky Answer payload from recent jobs");
                }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    static void WritesManifest()
    {
        string root = Path.Combine(Path.GetTempPath(), "rray-export-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "DXF"));
        Directory.CreateDirectory(Path.Combine(root, "STEP"));
        try
        {
            string dxfFile = Path.Combine(root, "DXF", "Bracket.dxf");
            string stepFile = Path.Combine(root, "STEP", "Frame.step");
            File.WriteAllText(dxfFile, "0\r\nEOF\r\n");
            File.WriteAllText(stepFile, "ISO-10303-21;");

            var results = new List<Dictionary<string, object>> {
                new Dictionary<string, object> {
                    { "status", "ok" }, { "file", dxfFile }, { "message", "Check before cutting: open outline." },
                    { "check", new List<string> { "open outline" } }, { "seconds", 0.25 }
                },
                new Dictionary<string, object> {
                    { "status", "skipped" }, { "unchanged", true }, { "file", stepFile }, { "message", "Unchanged since its last export." }, { "seconds", 0.0 }
                },
                new Dictionary<string, object> {
                    { "status", "failed" }, { "file", Path.Combine(root, "STEP", "Broken.step") }, { "message", "Save failed." }, { "seconds", 1.2 }
                }
            };
            var details = new List<string[]> {
                new[] { "Flat pattern", "DXF", "Bracket", "Default", "Cut-List-Item1", "BRACKET", "4", "AISI 304", "0.06", "6.000", "4.000" },
                new[] { "3D", "STEP", "Frame", "Default", "", "MAIN FRAME", "1", "A36", "", "", "" },
                new[] { "3D", "STEP", "Broken", "Default", "", "", "1", "", "", "", "" }
            };

            string manifestPath = (string)Call("WriteManifest", root, "Frame.SLDASM", @"C:\Jobs\Frame.SLDASM", "Default", 3, 4.56, results, details);
            Equal(Path.Combine(root, "Frame export manifest.json"), manifestPath);
            True(File.Exists(manifestPath), "manifest file exists");
            True(!File.Exists(manifestPath + ".partial"), "no partial file left");

            string json = File.ReadAllText(manifestPath);
            True(json.Contains("\"schemaVersion\":1"), "schema version 1");
            True(json.Contains("\"buildQuantity\":3"), "build quantity recorded");
            True(json.Contains("\"written\":1"), "written count");
            True(json.Contains("\"unchanged\":1"), "unchanged count");
            True(json.Contains("\"failed\":1"), "failed count");
            True(json.Contains("\"laserWarnings\":1"), "laser warning count");
            True(json.Contains("\"ok\":false"), "ok false when failed > 0");
            True(json.Contains("\"relativePath\":\"DXF/Bracket.dxf\""), "relative path uses forward slashes");
            True(json.Contains("\"laserChecks\":[\"open outline\"]"), "laser checks preserved");

            string expectedHash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = File.OpenRead(dxfFile))
                expectedHash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            True(json.Contains("\"sha256\":\"" + expectedHash + "\""), "SHA-256 matches file bytes");
        }
        finally { Directory.Delete(root, true); }
    }

    static void HeadlessJobSpecAndPresets()
    {
        string root = Path.Combine(Path.GetTempPath(), "rray-export-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string modelPath = Path.Combine(root, "Frame.SLDASM");
            string presetPath = Path.Combine(root, "release.json");
            File.WriteAllText(modelPath, "");
            File.WriteAllText(presetPath, "{\"name\":\"Release\",\"settings\":{\"PartFormats\":\"step,x_t\",\"Subfolder\":\"FromPreset\",\"OpenFolder\":true}}");

            string specJson = "{"
                + "\"schemaVersion\":1,"
                + "\"document\":\"" + modelPath.Replace("\\", "\\\\") + "\","
                + "\"configuration\":\"Default\","
                + "\"outputFolder\":\"" + Path.Combine(root, "Stage").Replace("\\", "\\\\") + "\","
                + "\"subfolder\":\"\","
                + "\"presetFile\":\"" + presetPath.Replace("\\", "\\\\") + "\","
                + "\"settings\":{\"PdfWatermark\":true,\"PdfWatermarkText\":\"RELEASED REV {pdm:Revision}\",\"CheckDxf\":false},"
                + "\"buildQuantity\":4,"
                + "\"failOnLaserCheck\":true,"
                + "\"pdmMetadata\":{\"Revision\":\"C\",\"State\":\"Released\",\"EcoNumber\":\"ECO-99\"},"
                + "\"drawingMap\":{\"Frame.SLDASM\":[\"" + Path.Combine(root, "Frame.SLDDRW").Replace("\\", "\\\\") + "\"]}"
                + "}";

            var buildMethod = main.GetMethod("BuildHeadlessJob", Any);
            var args = new object[] { specJson, null, null, true };
            var job = buildMethod.Invoke(null, args);
            var spec = args[1];

            Equal(Path.GetFullPath(modelPath), Get(job, "Document"));
            Equal(4, Get(job, "Build"));
            Equal(true, Get(job, "Replan"));
            Equal(true, Get(job, "FailOnLaserCheck"));
            var settings = Get(job, "Settings");
            Equal("step,x_t", Get(settings, "PartFormats"));
            Equal("custom", Get(settings, "OutputLocation"));
            Equal("", Get(settings, "Subfolder"));
            Equal(false, Get(settings, "OpenFolder"));
            Equal(false, Get(settings, "NotifyWhenDone"));
            Equal(false, Get(settings, "AutoSaveBeforeExport"));
            Equal(true, Get(settings, "ExportManifest"));
            Equal(true, Get(settings, "CheckDxf"));
            Equal(true, Get(settings, "PdfWatermark"));
            Equal("RELEASED REV {pdm:Revision}", Get(settings, "PdfWatermarkText"));
            var pdm = (Dictionary<string, string>)Get(job, "PdmMetadata");
            Equal("C", pdm["Revision"]);
            Equal("ECO-99", pdm["EcoNumber"]);
            True(spec != null, "parsed spec returned");

            // Invalid schema version rejected.
            Throws(() => buildMethod.Invoke(null, new object[] { "{\"schemaVersion\":9,\"document\":\"" + modelPath.Replace("\\", "\\\\") + "\",\"outputFolder\":\"C:\\\\Out\"}", null, null, true }),
                "unsupported schemaVersion");
            // Missing document rejected.
            Throws(() => buildMethod.Invoke(null, new object[] { "{\"schemaVersion\":1,\"document\":\"C:\\\\Nope\\\\Missing.SLDPRT\",\"outputFolder\":\"C:\\\\Out\"}", null, null, true }),
                "missing document");
        }
        finally { Directory.Delete(root, true); }
    }

    static void HeadlessDrawingMapAndPdmTokens()
    {
        string root = Path.Combine(Path.GetTempPath(), "rray-export-drwmap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string partPath = Path.Combine(root, "Bracket.SLDPRT");
            string drwPath = Path.Combine(root, "Bracket-RevB.SLDDRW");
            File.WriteAllText(partPath, "");
            File.WriteAllText(drwPath, "");

            var rowType = Nested("Row");
            var row = Activator.CreateInstance(rowType, true);
            SetField(row, "Key", partPath.ToLowerInvariant() + "|Default");
            SetField(row, "Path", partPath);
            SetField(row, "Name", "Bracket");
            SetField(row, "Configuration", "Default");
            SetField(row, "Quantity", 2);

            var listType = typeof(List<>).MakeGenericType(rowType);
            var rows = Activator.CreateInstance(listType);
            listType.GetMethod("Add").Invoke(rows, new[] { row });

            var map = new Dictionary<string, List<string>> {
                { partPath, new List<string> { drwPath, Path.Combine(root, "Missing.SLDDRW") } }
            };
            var drws = (System.Collections.IList)Call("DrawingsFromMap", rows, map);
            Equal(1, drws.Count);
            Equal("Bracket-RevB", GetField(drws[0], "Name"));
            Equal(Path.GetFullPath(drwPath), GetField(drws[0], "Path"));

            var pdm = new Dictionary<string, string> {
                { "Revision", "B" }, { "State", "RELEASED" }, { "EcoNumber", "ECO-0142" }
            };
            Equal("Bracket_REV-B_ECO-0142",
                Call("RenderTemplate", "{name}_REV-{rev}_{pdm:EcoNumber}", row, null, null, null, 1, "2026-12-28", pdm));
            Equal("RELEASED REV B - 2026-12-28",
                Call("RenderWatermarkText", "{pdm:State} REV {rev} - {date}", row, drws[0], 1, "2026-12-28", pdm));
        }
        finally { Directory.Delete(root, true); }
    }

    static void HeadlessOutcomeGateAndManifest()
    {
        var evalMethod = main.GetMethod("EvaluateHeadlessOutcome", Any);

        // Clean pass -> exit 0.
        var okArgs = new object[] {
            "{\"ok\":true,\"manifest\":\"\",\"results\":[{\"status\":\"ok\",\"file\":\"a.dxf\"}]}",
            true, 0, null, 0, 0, null
        };
        evalMethod.Invoke(null, okArgs);
        Equal(0, okArgs[2]);
        Equal("", okArgs[3]);

        // Laser check warning with failOnLaserCheck = true -> exit 1 (gate failed).
        string warnJson = "{\"ok\":true,\"manifest\":\"\",\"results\":[{\"status\":\"ok\",\"file\":\"a.dxf\",\"check\":[\"open outline\"]}]}";
        var gateArgs = new object[] { warnJson, true, 0, null, 0, 0, null };
        evalMethod.Invoke(null, gateArgs);
        Equal(1, gateArgs[2]);
        True(((string)gateArgs[3]).Contains("Laser check gate failed"), "gate reason mentions laser check");
        Equal(1, gateArgs[5]);

        // Same laser warning with failOnLaserCheck = false -> exit 0.
        var noGateArgs = new object[] { warnJson, false, 0, null, 0, 0, null };
        evalMethod.Invoke(null, noGateArgs);
        Equal(0, noGateArgs[2]);

        // File export failure -> exit 1.
        var failArgs = new object[] {
            "{\"ok\":false,\"manifest\":\"\",\"results\":[{\"status\":\"failed\",\"file\":\"a.step\"}]}",
            false, 0, null, 0, 0, null
        };
        evalMethod.Invoke(null, failArgs);
        Equal(1, failArgs[2]);
        Equal(1, failArgs[4]);

        // WriteHeadlessManifest enriches fatal/gate failure manifest cleanly.
        string root = Path.Combine(Path.GetTempPath(), "rray-export-hman-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string outManifest = Path.Combine(root, "out-manifest.json");
            var specType = Nested("HeadlessJobSpec");
            var spec = Activator.CreateInstance(specType, true);
            Set(spec, "Document", @"C:\Vault\Frame.SLDASM");
            Set(spec, "OutputFolder", root);
            Set(spec, "BuildQuantity", 2);
            Set(spec, "PdmMetadata", new Dictionary<string, string> { { "Revision", "D" }, { "State", "Pending" } });
            Call("WriteHeadlessManifest", outManifest, (string)null, spec, 1, "Laser check gate failed: 1 flat-pattern DXF reported cut-geometry issues.", (string)null);
            True(File.Exists(outManifest), "headless manifest written");
            string text = File.ReadAllText(outManifest);
            True(text.Contains("\"exitCode\":1"), "exitCode recorded");
            True(text.Contains("\"gateFailed\":true"), "gateFailed recorded");
            True(text.Contains("\"Revision\":\"D\""), "pdmMetadata recorded");
        }
        finally { Directory.Delete(root, true); }
    }

    // ---------- DXF ----------

    // An outline (a 6 x 4 rectangle) and, in the "with" file, two bend lines across it at x = 2 and x = 4.
    static readonly double[][] Outline = { new[] { 0.0, 0, 6, 0 }, new[] { 6.0, 0, 6, 4 }, new[] { 6.0, 4, 0, 4 }, new[] { 0.0, 4, 0, 0 } };
    static readonly double[][] BendLines = { new[] { 2.0, 0, 2, 4 }, new[] { 4.0, 0, 4, 4 } };
}
