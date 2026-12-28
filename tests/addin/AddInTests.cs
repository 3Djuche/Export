// Tests for the add-in's own logic (RRay.Export.dll), run without SolidWorks.
// Build and run with Test.cmd. They call the add-in's private helpers through reflection, so the add-in's code
// doesn't have to change to be testable; anything that needs SolidWorks itself is tested in SolidWorks.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static partial class AddInTests
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static Assembly addIn;
    static Type main;
    static int failures, passes;

    static int Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RRay.Export.dll");
        addIn = Assembly.LoadFrom(path);
        main = addIn.GetType("RRay.Export.AddIn", true);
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
        Test("DXF: an outline arc written a little differently in the second export stays on the outline", OutlineArcsStayOutline);
        Test("DXF: the laser check finds loose ends, lines cut twice and tiny pieces, and passes a good plate", ChecksForLaser);
        Test("PDF: drawings' PDFs (plain or with compressed objects) combine in order, with a bookmark each", CombinesPdfs);
        Test("a repeating export's next run: the next day, weekday or week, after now", RepeatsAtTheNextTime);
        Test("a notification shows a folder's last three parts", ShortensFoldersForNotifications);
        Test("DXF: one export is enough when the model's bend lines show where the file's are", FinishesSingle);
        Test("DXF: one export is enough for a turned file when only one placement fits", FinishesSingleTurned);
        Test("DXF: one export isn't trusted when the bend lines could be outline edges; it asks for two", SingleFallsBack);
        Test("export times read as seconds or minutes", Durations);
        Test("an export's chosen time is read, a time already here is now, and times are said as people say them", ExportTimes);
        Test("the scheduled task starts the background program at each waiting export's time, as the user, waking the computer", ScheduledTask);
        Test("a job's result counts its files and keeps why any failed", JobAnswers);
        Test("the background program's progress is read line by line, however it's written", LineStreams);
        Test("Skip unchanged: only the settings that change what's in a file count", ContentSettingsOnly);
        Test("Skip unchanged: a file's stamp changes when what it's made from is saved again", FileStampsChange);
        Test("Skip unchanged: the record keeps what two exports at once each wrote", ExportRecordMerges);
        Test("Retry failed takes the files that failed or weren't reached, or all of a job that stopped", RetryChoosesFailed);
        Test("a retry is the same job, run now, with just those files and their report rows", RetryJobKeepsSettings);
        Test("a body's bends are summed up by angle and radius, in inches", DescribesBends);
        Test("a bend line goes to the folded bend whose axis it runs along and lies beside, or to the one bend left", PlacesLinesByBendAxis);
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
        Test("DXF: UP and DOWN bend lines go on separate layers with their own color and line type", SplitsBendDirectionLayers);
        Test("3D models: 2D DXF and DWG views are kept in settings, validated, and planned", ViewDxfDwgFormats);
        Test("background worker uses direct mode only for standalone saved parts and drawings", DirectModeDetection);
        Test("export cache reuses unchanged exports across folders and prunes oldest entries", ExportCacheRoundTripAndPrune);
        Test("direct DXF writer computes CCW arcs and writes laser-clean DXFs with bend lines and notes", DirectDxfArcsAndWriter);
        Test("efficiency settings default cleanly, FastStep updates stamps, and plates skip sheet flatten", FastStepAndEfficiencySettings);
        Test("unsaved document confirmation policy defaults to asking and formats clear prompts", SaveConfirmationPolicy);
        Test("drawing search roots resolve sibling, relative, absolute, and subfolder paths safely", DrawingSearchFoldersTest);
        Test("PDF watermarking stamps every page, expands tokens, and stays combinable", PdfWatermarkTest);
        Test("background worker keeps PDM when requested and classifies startup license dialogs", PdmAndStartupDialogGuardrails);
        Test("team presets load read-only from a shared folder and diagnostics zip bundles logs and metadata", TeamPresetsAndDiagnosticsZip);
        Test("export manifest writes schema v1 JSON with SHA-256 hashes, relative paths, and laser checks", WritesManifest);
        Test("headless PDM job spec merges preset + overrides, forces manifest/laser gate, and validates inputs", HeadlessJobSpecAndPresets);
        Test("headless DrawingMap resolves vault drawings and expands {pdm:*} tokens in names and watermarks", HeadlessDrawingMapAndPdmTokens);
        Test("headless outcome evaluator enforces FailOnLaserCheck release gate and writes enriched manifest", HeadlessOutcomeGateAndManifest);

        Console.WriteLine();
        Console.WriteLine(passes + " passed, " + failures + " failed.");
        return failures == 0 ? 0 : 1;
    }

    // ---------- Tests ----------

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
