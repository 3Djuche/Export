// Skip unchanged: the settings that change a file's content, file stamps, and the export record.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

static partial class AddInTests
{
    static void ContentSettingsOnly()
    {
        var type = Nested("ExportSettings");
        Func<object> defaults = () => type.GetMethod("Defaults", Any).Invoke(null, null);
        Func<object, int, string> content = (settings, build) => (string)Call("ContentSettings", settings, build);
        var plain = defaults();
        string before = content(plain, 1);
        // Names, folders and the window don't change what's in a file.
        var renamed = defaults();
        Set(renamed, "NameTemplate", "{name}-{rev}");
        Set(renamed, "OutputFolder", @"D:\Elsewhere");
        Set(renamed, "Theme", "dark");
        Set(renamed, "SkipUnchanged", true);
        Equal(before, content(renamed, 1));
        // Bend styling, the DXF version and the build quantity do.
        var styled = defaults();
        Set(styled, "BendColor", 3);
        True(content(styled, 1) != before, "bend color");
        var version = defaults();
        Set(version, "DxfVersion", "R12");
        True(content(version, 1) != before, "DXF version");
        True(content(plain, 2) != before, "build quantity");
    }

    static void FileStampsChange()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ae-stamps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string part = Path.Combine(folder, "Bracket.SLDPRT"), other = Path.Combine(folder, "Frame.SLDASM");
            File.WriteAllText(part, "one");
            File.WriteAllText(other, "two");
            File.SetLastWriteTimeUtc(part, new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
            string first = (string)Call("FileStamps", new List<string> { part, other });
            // The order the files come in doesn't matter; a missing file says so.
            Equal(first, Call("FileStamps", new List<string> { other, part.ToUpperInvariant(), part }));
            True(((string)Call("FileStamps", new List<string> { Path.Combine(folder, "Gone.SLDPRT") })).EndsWith("|missing"), "missing");
            // Saving the part (a new date) changes it.
            File.SetLastWriteTimeUtc(part, new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc));
            True((string)Call("FileStamps", new List<string> { part, other }) != first, "saved again");

            string stamp = (string)Call("Stamp", first, "{}", "flat", "dxf", "Cut-List-Item1", "Short", 1);
            Equal(stamp, Call("Stamp", first, "{}", "flat", "dxf", "Cut-List-Item1", "Short", 1));
            True(stamp != (string)Call("Stamp", first, "{}", "flat", "dxf", "Cut-List-Item2", "Short", 1), "another item");
            True(stamp != (string)Call("Stamp", first, "{}", "flat", "dwg", "Cut-List-Item1", "Short", 1), "another format");
            True(stamp != (string)Call("Stamp", first, "{\"Build\":2}", "flat", "dxf", "Cut-List-Item1", "Short", 1), "other settings");
            True(stamp != (string)Call("Stamp", first, "{}", "flat", "dxf", "Cut-List-Item1", "Long", 1), "another configuration");
            True(stamp != (string)Call("Stamp", first, "{}", "flat", "dxf", "Cut-List-Item1", "Short", 4), "another quantity");
        }
        finally { Directory.Delete(folder, true); }
    }

    static void ExportRecordMerges()
    {
        string file = (string)Call("RecordFile");
        string saved = File.Exists(file) ? File.ReadAllText(file) : null;
        try
        {
            if (File.Exists(file)) File.Delete(file);
            var record = Nested("ExportRecord");
            Func<object> load = () => record.GetMethod("Load", Any).Invoke(null, null);
            // Two exports at once: each adds its own files to what's there.
            var first = load();
            var second = load();
            Invoke(first, "Set", @"C:\Jobs\Exports\DXF\Bracket.dxf", "A");
            Invoke(second, "Set", @"C:\Jobs\Exports\DXF\Panel.dxf", "B");
            Invoke(first, "Save");
            Invoke(second, "Save");
            var reread = load();
            Equal("A", Invoke(reread, "Get", @"c:\jobs\exports\dxf\BRACKET.DXF"));
            Equal("B", Invoke(reread, "Get", @"C:\Jobs\Exports\DXF\Panel.dxf"));
            Equal(null, Invoke(reread, "Get", @"C:\Jobs\Exports\DXF\Other.dxf"));
        }
        finally
        {
            if (saved != null) File.WriteAllText(file, saved);
            else if (File.Exists(file)) File.Delete(file);
        }
    }
}
