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
        Test("file names drop the extension and a virtual component's assembly", FileStems);
        Test("Stop requests are recognized on the reader thread", CancelRequests);
        Test("replies carry the request number and any warnings", RepliesCarryRequest);
        Test("pushes never carry a request number", PushesCarryNothing);
        Test("only Save, Export and presets save settings", SavingActions);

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

    static void CleansSettings()
    {
        var type = Nested("ExportSettings");
        var raw = Activator.CreateInstance(type, true);
        Set(raw, "Formats", "stl, step,nonsense,step");
        Set(raw, "FlatFormat", "pdf");
        Set(raw, "Conflict", "number");
        Set(raw, "StepAP", 999);
        Set(raw, "DxfVersion", "R2018");
        Set(raw, "FlatOptions", 64 | 4096);
        Set(raw, "Theme", "neon");
        Set(raw, "Font", "Comic; Sans");
        var clean = Invoke(raw, "Clean");
        Equal("stl,step", Get(clean, "Formats"));
        Equal("dxf", Get(clean, "FlatFormat"));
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
        foreach (var action in new[] { "refresh", "selectDocument", "preview", "browse", "openFolder", "presetExport", "presetImport" })
            True(!(bool)Call("SavesSettings", action), action + " doesn't save");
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
