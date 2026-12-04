// File paths, existing files, the export folder, reports and zips, and batch folder listing.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static partial class AddInTests
{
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
}
