using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace RRay.Export
{
    // Settings and presets, saved per Windows user.
    public sealed partial class AddIn
    {
        internal sealed class ExportSettings
        {
            private const string Key = @"Software\RRay\Export\Settings";
            private const string LegacyKey = @"Software\AutoExport\Settings";
            // CutList's settings, whose theme, font and preview look a first run starts from, so the windows match.
            private const string CutListKey = @"Software\RRay\CutList\Settings\sheet";
            private const string LegacyCutListKey = @"Software\SheetMetalCutList\Settings\sheet";
            private static readonly string[] Themes = { "white", "offwhite", "gray", "black" };

            // The formats each kind of row starts with, by key, comma-separated ("step,stl"). Each row's own choice is
            // made in the window. Flat-pattern formats ("dxf", "dwg") apply to sheet-metal parts and bodies only.
            public string AssemblyFormats { get; set; }
            public string PartFormats { get; set; }
            public string SheetFormats { get; set; }
            public string BodyFormats { get; set; }
            public string NameTemplate { get; set; }
            public string FlatNameTemplate { get; set; }
            public string BodyNameTemplate { get; set; }
            public string DrawingNameTemplate { get; set; }
            // The formats drawings start with (pdf, dxf, dwg, edrw).
            public string DrawingFormats { get; set; }
            // Also look through the other drawings in each model's folder (slower), not just the one with its name.
            public bool FindOtherDrawings { get; set; }
            // Additional folders to search for drawings (absolute paths, or relative to each model's folder like "..\Drawings").
            public List<string> DrawingFolders { get; set; }
            // Also search subfolders under configured DrawingFolders.
            public bool DrawingSubfolders { get; set; }
            // "document" (next to the scanned document) or "custom" (OutputFolder).
            public string OutputLocation { get; set; }
            public string OutputFolder { get; set; }
            public string Subfolder { get; set; }
            public bool FolderPerFormat { get; set; }
            // Flat patterns in folders by "none", "thickness" or "material" (material and thickness).
            public string FlatGrouping { get; set; }
            // Existing files: "replace", "skip" or "number".
            public string Conflict { get; set; }
            public int StepAP { get; set; }
            // Fast STEP: use AP203 geometry-only and skip appearances/face-edge properties/periodic splits for faster export.
            public bool FastStep { get; set; }
            // Reuse cached exports for unchanged parts across folders (%LOCALAPPDATA%\RRay\Export\cache).
            public bool UseExportCache { get; set; }
            // Write flat-pattern and plate DXFs directly from SolidWorks face/curve geometry when safe (falls back to ExportToDWG2).
            public bool DirectDxf { get; set; }
            public string DxfVersion { get; set; }
            public int FlatOptions { get; set; }
            public bool UncheckToolbox { get; set; }
            public bool UncheckExcluded { get; set; }
            public bool IncludeSubassemblies { get; set; }
            public bool AllConfigurations { get; set; }
            public bool OpenFolder { get; set; }
            // Flat-pattern DXF files: bend lines on their own layer, and bend notes (see DxfBendLines).
            public bool BendStyling { get; set; }
            // Label each flat pattern (Description or cut-list item, and quantity) in a part's combined DXF.
            public bool LabelCombined { get; set; }
            // List plates (flat bodies of one thickness that aren't sheet metal) with flat patterns: their face's outline.
            public bool PlateFlats { get; set; }
            // Folders of purchased, vendor or library parts: parts in them (or under them) get no flat patterns, as
            // Toolbox parts don't.
            public List<string> LibraryFolders { get; set; }
            public string BendLayer { get; set; }
            public int BendColor { get; set; }
            public string BendLinetype { get; set; }
            // Hundredths of a millimeter, as DXF has them; -3 leaves SolidWorks' default.
            public int BendLineweight { get; set; }
            public bool BendNotes { get; set; }
            // Millimeters.
            public double BendNoteHeight { get; set; }
            public string BendNoteFormat { get; set; }
            // Optional separate layer, color, and linetype for DOWN bends (UP bends use BendLayer/BendColor/BendLinetype).
            public bool BendSplitDirection { get; set; }
            public string BendDownLayer { get; set; }
            public int BendDownColor { get; set; }
            public string BendDownLinetype { get; set; }
            // After exporting: a CSV report of what was written, a JSON manifest (for PDM/CAM/ERP), and a zip of the files.
            public bool ExportReport { get; set; }
            public bool ExportManifest { get; set; }
            public bool ExportZip { get; set; }
            // Format export options chosen in Settings (see FormatOptions.cs), by key; a missing key means SolidWorks' own.
            public Dictionary<string, int> FormatOptions { get; set; }
            // The folder each format goes in when every format has its own (FolderPerFormat), by the window's format
            // key; a missing key means the usual name (STEP, DXF, ...).
            public Dictionary<string, string> FormatFolders { get; set; }
            // The window stays on top of other windows (SolidWorks included).
            public bool KeepOnTop { get; set; }
            // Export in the user's own SolidWorks instead of one of its own in the background (off: the background).
            public bool ExportInMySolidWorks { get; set; }
            // Save modified writable documents automatically before background export without asking (off: ask first).
            public bool AutoSaveBeforeExport { get; set; }
            // Keep SOLIDWORKS PDM add-in loaded inside background workers (needed when exporting vault-managed files).
            public bool KeepPdmAddIn { get; set; }
            // Number of concurrent background SolidWorks instances for large jobs (1-4; default 1).
            public int BackgroundWorkers { get; set; }
            // Optional read-only shared folder of team preset *.json files (merged with local presets).
            public string TeamPresetsFolder { get; set; }
            // Leave files that would come out the same: still there, and nothing they're made from saved since (ExportRecord.cs).
            public bool SkipUnchanged { get; set; }
            // Check each flat-pattern DXF for what would cut wrong (DxfCheck.cs).
            public bool CheckDxf { get; set; }
            // One PDF of the drawings' PDFs too, in the window's order (PdfCombine.cs).
            public bool CombinePdf { get; set; }
            // Stamp a diagonal watermark across exported drawing PDFs (supports {rev}, {date}, {name}, {config}, {prop:...}).
            public bool PdfWatermark { get; set; }
            public string PdfWatermarkText { get; set; }
            // A Windows notification when a background export finishes (Notify.cs).
            public bool NotifyWhenDone { get; set; }
            public string Theme { get; set; }
            public string Font { get; set; }
            // The body viewer, as in Auto Cut List: "wireframe", "shaded" or "edges", and its lighting options.
            public string DisplayStyle { get; set; }
            public bool Shadows { get; set; }
            public bool Gloss { get; set; }
            public bool Cartoon { get; set; }
            public bool Perspective { get; set; }
            public bool PartColors { get; set; }

            public static ExportSettings Defaults()
            {
                return new ExportSettings {
                    AssemblyFormats = "step", PartFormats = "step", SheetFormats = "step,dxf", BodyFormats = "dxf",
                    NameTemplate = "{name}", FlatNameTemplate = "{name}_{item}",
                    BodyNameTemplate = "{name}_{item}", DrawingNameTemplate = "{name}", DrawingFormats = "pdf", FindOtherDrawings = false,
                    DrawingFolders = new List<string>(), DrawingSubfolders = false,
                    OutputLocation = "document", OutputFolder = "", Subfolder = "Exports", FolderPerFormat = true,
                    FlatGrouping = "none", Conflict = "replace", StepAP = 214, FastStep = false, UseExportCache = true, DirectDxf = true, DxfVersion = "R2000",
                    FlatOptions = FlatGeometry | FlatBendLines, UncheckToolbox = true, UncheckExcluded = true,
                    IncludeSubassemblies = true, AllConfigurations = false, OpenFolder = false, Theme = "white", Font = "Segoe UI",
                    DisplayStyle = "edges", Shadows = false, Gloss = false, Cartoon = false, Perspective = false, PartColors = true,
                    LabelCombined = true, BendStyling = true, BendLayer = "BEND", BendColor = 1, BendLinetype = "CONTINUOUS", BendLineweight = 25,
                    BendNotes = false, BendNoteHeight = 3, BendNoteFormat = "{direction} {angle}° R{radius}",
                    BendSplitDirection = false, BendDownLayer = "BEND_DOWN", BendDownColor = 2, BendDownLinetype = "DASHED",
                    ExportReport = false, ExportManifest = false, ExportZip = false, KeepOnTop = true, AutoSaveBeforeExport = false, KeepPdmAddIn = false, BackgroundWorkers = 1,
                    TeamPresetsFolder = "", CheckDxf = true, CombinePdf = false, PdfWatermark = false, PdfWatermarkText = "PRELIMINARY - {date}",
                    NotifyWhenDone = true, PlateFlats = false, LibraryFolders = new List<string>(),
                    FormatOptions = new Dictionary<string, int>(), FormatFolders = new Dictionary<string, string>()
                };
            }

            // Every value checked, anything missing or unknown replaced by its default.
            public ExportSettings Clean()
            {
                var defaults = Defaults();
                return new ExportSettings {
                    AssemblyFormats = FormatList(AssemblyFormats, defaults.AssemblyFormats, false),
                    PartFormats = FormatList(PartFormats, defaults.PartFormats, false),
                    SheetFormats = FormatList(SheetFormats, defaults.SheetFormats, true),
                    BodyFormats = FormatList(BodyFormats, defaults.BodyFormats, true),
                    NameTemplate = Text(NameTemplate, defaults.NameTemplate),
                    FlatNameTemplate = Text(FlatNameTemplate, defaults.FlatNameTemplate),
                    BodyNameTemplate = Text(BodyNameTemplate, defaults.BodyNameTemplate),
                    DrawingNameTemplate = Text(DrawingNameTemplate, defaults.DrawingNameTemplate),
                    DrawingFormats = DrawingFormats == null ? defaults.DrawingFormats
                        : String.Join(",", AddIn.DrawingFormats.Select(format => format.Key).Where(key => DrawingFormats.Split(',').Select(part => part.Trim()).Contains(key))),
                    FindOtherDrawings = FindOtherDrawings,
                    DrawingFolders = (DrawingFolders ?? new List<string>())
                        .Where(folder => !String.IsNullOrWhiteSpace(folder) && folder.Trim().Length <= 260)
                        .Select(folder => folder.Trim().TrimEnd('\\', '/'))
                        .Where(folder => folder.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList(),
                    DrawingSubfolders = DrawingSubfolders,
                    OutputLocation = OneOf(OutputLocation, defaults.OutputLocation, "document", "custom"),
                    OutputFolder = (OutputFolder ?? "").Trim(),
                    Subfolder = Subfolder == null ? defaults.Subfolder : Subfolder.Trim(),
                    FolderPerFormat = FolderPerFormat,
                    FlatGrouping = OneOf(FlatGrouping, defaults.FlatGrouping, "none", "thickness", "material"),
                    Conflict = OneOf(Conflict, defaults.Conflict, "replace", "skip", "number"),
                    StepAP = StepAP == 203 || StepAP == 214 || StepAP == 242 ? StepAP : defaults.StepAP,
                    FastStep = FastStep, UseExportCache = UseExportCache, DirectDxf = DirectDxf,
                    DxfVersion = DxfVersions.Any(version => version.Key == DxfVersion) ? DxfVersion : defaults.DxfVersion,
                    FlatOptions = (FlatOptions & FlatOptionMask) | FlatGeometry,
                    UncheckToolbox = UncheckToolbox, UncheckExcluded = UncheckExcluded,
                    IncludeSubassemblies = IncludeSubassemblies, AllConfigurations = AllConfigurations, OpenFolder = OpenFolder,
                    Theme = Themes.Contains(Theme) ? Theme : defaults.Theme,
                    Font = SafeFont(Font),
                    DisplayStyle = OneOf(DisplayStyle, defaults.DisplayStyle, "wireframe", "shaded", "edges"),
                    Shadows = Shadows, Gloss = Gloss, Cartoon = Cartoon, Perspective = Perspective, PartColors = PartColors,
                    BendStyling = BendStyling, LabelCombined = LabelCombined,
                    BendLayer = Text(BendLayer, defaults.BendLayer),
                    BendColor = BendColor >= 1 && BendColor <= 256 ? BendColor : defaults.BendColor,
                    BendLinetype = OneOf(BendLinetype, defaults.BendLinetype, "CONTINUOUS", "DASHED", "CENTER", "PHANTOM", "HIDDEN"),
                    BendLineweight = Lineweights.Contains(BendLineweight) ? BendLineweight : defaults.BendLineweight,
                    BendNotes = BendNotes,
                    BendNoteHeight = BendNoteHeight >= 0.5 && BendNoteHeight <= 50 ? BendNoteHeight : defaults.BendNoteHeight,
                    BendNoteFormat = Text(BendNoteFormat, defaults.BendNoteFormat),
                    BendSplitDirection = BendSplitDirection,
                    BendDownLayer = Text(BendDownLayer, defaults.BendDownLayer),
                    BendDownColor = BendDownColor >= 1 && BendDownColor <= 256 ? BendDownColor : defaults.BendDownColor,
                    BendDownLinetype = OneOf(BendDownLinetype, defaults.BendDownLinetype, "CONTINUOUS", "DASHED", "CENTER", "PHANTOM", "HIDDEN"),
                    ExportReport = ExportReport, ExportManifest = ExportManifest, ExportZip = ExportZip, KeepOnTop = KeepOnTop, ExportInMySolidWorks = ExportInMySolidWorks,
                    AutoSaveBeforeExport = AutoSaveBeforeExport, KeepPdmAddIn = KeepPdmAddIn,
                    BackgroundWorkers = BackgroundWorkers >= 1 && BackgroundWorkers <= 4 ? BackgroundWorkers : defaults.BackgroundWorkers,
                    TeamPresetsFolder = (TeamPresetsFolder ?? "").Trim().Length <= 260 ? (TeamPresetsFolder ?? "").Trim().TrimEnd('\\', '/') : "",
                    SkipUnchanged = SkipUnchanged, PlateFlats = PlateFlats,
                    CheckDxf = CheckDxf, CombinePdf = CombinePdf, PdfWatermark = PdfWatermark,
                    PdfWatermarkText = Text(PdfWatermarkText, defaults.PdfWatermarkText), NotifyWhenDone = NotifyWhenDone,
                    LibraryFolders = (LibraryFolders ?? new List<string>())
                        .Where(folder => !String.IsNullOrWhiteSpace(folder) && folder.Trim().Length <= 260)
                        .Select(folder => folder.Trim().TrimEnd('\\', '/'))
                        .Where(folder => folder.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList(),
                    FormatOptions = (FormatOptions ?? new Dictionary<string, int>())
                        .Where(pair => pair.Key != null && Regex.IsMatch(pair.Key, @"^[a-z0-9_.]{1,40}$")).Take(100)
                        .ToDictionary(pair => pair.Key, pair => pair.Value),
                    FormatFolders = (FormatFolders ?? new Dictionary<string, string>())
                        .Where(pair => pair.Key != null && Regex.IsMatch(pair.Key, @"^[a-z0-9_:.]{1,40}$") && !String.IsNullOrWhiteSpace(pair.Value)).Take(100)
                        .ToDictionary(pair => pair.Key, pair => FolderName(pair.Value))
                        .Where(pair => pair.Value.Length > 0).ToDictionary(pair => pair.Key, pair => pair.Value)
                };
            }

            // Known format keys only, each once, in the order the window lists them. Missing (null) means the default;
            // empty means none.
            private static string FormatList(string value, string fallback, bool flats)
            {
                if (value == null) return fallback;
                var known = AddIn.Formats.Select(format => format.Key).ToList();
                if (flats) known.AddRange(new[] { "dxf", "dwg", "drw", "dxfall", "dwgall", "drwall" });
                var wanted = value.Split(',').Select(key => key.Trim()).ToList();
                return String.Join(",", known.Where(key => wanted.Contains(key)));
            }

            // The line weights DXF allows, in hundredths of a millimeter; -3 is the default weight.
            internal static readonly int[] Lineweights = { -3, 0, 5, 9, 13, 15, 18, 20, 25, 30, 35, 40, 50, 53, 60, 70, 80, 90, 100, 106, 120, 140, 158, 200, 211 };

            // A folder name Windows accepts: no path characters, no trailing dots or spaces, at most 80 characters.
            internal static string FolderName(string value)
            {
                string text = Regex.Replace(value ?? "", @"[<>:""/\\|?*\x00-\x1f]", "_").Trim().TrimEnd('.', ' ');
                if (text == "." || text == "..") text = "";
                return text.Length > 80 ? text.Substring(0, 80).TrimEnd('.', ' ') : text;
            }

            private static string OneOf(string value, string fallback, params string[] allowed)
            {
                return allowed.Contains(value) ? value : fallback;
            }

            private static string Text(string value, string fallback)
            {
                return String.IsNullOrWhiteSpace(value) ? fallback : value.Length > 200 ? value.Substring(0, 200) : value;
            }

            private static string SafeFont(string font)
            {
                return !String.IsNullOrWhiteSpace(font) && font.Length <= 64 && Regex.IsMatch(font, @"^[A-Za-z0-9 \-]+$")
                    ? font.Trim() : "Segoe UI";
            }

            public static ExportSettings Load()
            {
                MigrateRegistryKeyIfNeeded(LegacyKey, Key);
                using (var key = Registry.CurrentUser.OpenSubKey(Key))
                {
                    var json = key == null ? null : key.GetValue("Settings") as string;
                    if (!String.IsNullOrEmpty(json))
                    {
                        try
                        {
                            var saved = FromJson(json);
                            if (saved != null) return saved.Clean();
                        }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                    }
                }
                var settings = Defaults();
                using (var key = Registry.CurrentUser.OpenSubKey(CutListKey) ?? Registry.CurrentUser.OpenSubKey(LegacyCutListKey))
                {
                    if (key != null)
                    {
                        var theme = key.GetValue("Theme") as string;
                        if (Themes.Contains(theme)) settings.Theme = theme;
                        settings.Font = SafeFont(key.GetValue("Font") as string);
                        var style = key.GetValue("DisplayStyle") as string;
                        if (style == "wireframe" || style == "shaded" || style == "edges") settings.DisplayStyle = style;
                        settings.Shadows = Flag(key, "Shadows", false);
                        settings.Gloss = Flag(key, "Gloss", false);
                        settings.Cartoon = Flag(key, "Cartoon", false);
                        settings.Perspective = Flag(key, "Perspective", false);
                        settings.PartColors = Flag(key, "PartColors", true);
                    }
                }
                return settings;
            }

            // Settings from JSON, laid over the defaults: settings saved before a setting existed get its default,
            // not false or 0. Null when the text isn't a JSON object.
            internal static ExportSettings FromJson(string json)
            {
                var serializer = Serializer();
                var saved = serializer.DeserializeObject(json) as Dictionary<string, object>;
                if (saved == null) return null;
                var merged = serializer.Deserialize<Dictionary<string, object>>(serializer.Serialize(Defaults()));
                foreach (var pair in saved) if (pair.Value != null) merged[pair.Key] = pair.Value;
                return serializer.ConvertToType<ExportSettings>(merged);
            }

            private static bool Flag(RegistryKey key, string name, bool fallback)
            {
                var value = key.GetValue(name);
                return value is int ? (int)value != 0 : fallback;
            }

            public void Save()
            {
                using (var key = Registry.CurrentUser.CreateSubKey(Key))
                    key.SetValue("Settings", Serializer().Serialize(Clean()));
            }
        }

        private static object ExportPreset(Request message, Session current)
        {
            string name = String.IsNullOrWhiteSpace(message.PresetName) ? "Export preset" : message.PresetName.Trim();
            var safe = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            using (var dialog = new System.Windows.Forms.SaveFileDialog {
                Filter = "Export preset (*.json)|*.json", DefaultExt = "json", AddExtension = true,
                OverwritePrompt = true, FileName = safe + ".json"
            })
            {
                if (ShowOwned(dialog, current) != System.Windows.Forms.DialogResult.OK)
                    return new { type = "done", message = "Export canceled." };
                File.WriteAllText(dialog.FileName, message.PresetJson ?? "", new UTF8Encoding(false));
                return new { type = "done", message = "Saved preset " + name + " to " + dialog.FileName + "." };
            }
        }

        private static object ImportPreset(Session current)
        {
            using (var dialog = new System.Windows.Forms.OpenFileDialog {
                Filter = "Export preset (*.json)|*.json|All files (*.*)|*.*", CheckFileExists = true
            })
            {
                if (ShowOwned(dialog, current) != System.Windows.Forms.DialogResult.OK)
                    return new { type = "done", message = "Import canceled." };
                if (new FileInfo(dialog.FileName).Length > 1000000)
                    throw new InvalidOperationException("That file is too large to be an export preset.");
                return new { type = "presetFile", text = File.ReadAllText(dialog.FileName), file = Path.GetFileName(dialog.FileName) };
            }
        }

        private static void MigrateRegistryKeyIfNeeded(string legacyPath, string newPath)
        {
            try
            {
                using (var existing = Registry.CurrentUser.OpenSubKey(newPath))
                {
                    if (existing != null && (existing.ValueCount > 0 || existing.SubKeyCount > 0)) return;
                }
                using (var legacy = Registry.CurrentUser.OpenSubKey(legacyPath))
                {
                    if (legacy == null) return;
                    using (var dest = Registry.CurrentUser.CreateSubKey(newPath))
                    {
                        if (dest == null) return;
                        foreach (var name in legacy.GetValueNames())
                        {
                            var val = legacy.GetValue(name);
                            if (val != null) dest.SetValue(name, val, legacy.GetValueKind(name));
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        // Named presets, one registry value per preset (its JSON), next to the other settings.
        private static class PresetStore
        {
            private const string PresetKey = @"Software\RRay\Export\Presets";
            private const string LegacyPresetKey = @"Software\AutoExport\Presets";
            private const string SettingsKey = @"Software\RRay\Export\Settings";
            private const string LegacySettingsKey = @"Software\AutoExport\Settings";

            public static List<object> Load(string teamFolder = null)
            {
                MigrateRegistryKeyIfNeeded(LegacyPresetKey, PresetKey);
                var presets = new List<object>();
                var serializer = Serializer();
                using (var key = Registry.CurrentUser.OpenSubKey(PresetKey))
                {
                    if (key != null)
                        foreach (var name in key.GetValueNames().OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase))
                        {
                            var text = key.GetValue(name) as string;
                            if (String.IsNullOrEmpty(text)) continue;
                            try { presets.Add(serializer.DeserializeObject(text)); }
                            catch (ArgumentException) { }
                            catch (InvalidOperationException) { }
                        }
                }
                foreach (var shared in LoadTeam(teamFolder)) presets.Add(shared);
                return presets;
            }

            // Read-only shared presets from a team/network/vault folder (*.json exported by Export to file).
            internal static List<object> LoadTeam(string folder)
            {
                var presets = new List<object>();
                if (String.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return presets;
                var serializer = Serializer();
                string[] files;
                try { files = Directory.GetFiles(folder, "*.json").OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase).Take(100).ToArray(); }
                catch (Exception) { return presets; }
                foreach (var path in files)
                {
                    try
                    {
                        var info = new FileInfo(path);
                        if (!info.Exists || info.Length == 0 || info.Length > 1000000) continue;
                        var parsed = serializer.DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>;
                        object nameObj;
                        if (parsed == null || !parsed.TryGetValue("name", out nameObj) || !(nameObj is string) || String.IsNullOrWhiteSpace((string)nameObj))
                            continue;
                        parsed["shared"] = true;
                        parsed["sourceFile"] = Path.GetFileName(path);
                        presets.Add(parsed);
                    }
                    catch (Exception) { }
                }
                return presets;
            }

            public static string Active()
            {
                MigrateRegistryKeyIfNeeded(LegacySettingsKey, SettingsKey);
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsKey))
                    return key == null ? "" : key.GetValue("ActivePreset") as string ?? "";
            }

            public static void Save(string json, string active)
            {
                var serializer = Serializer();
                var items = serializer.DeserializeObject(String.IsNullOrEmpty(json) ? "[]" : json) as object[];
                if (items == null) throw new InvalidOperationException("The preset list could not be read.");
                var keep = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in items)
                {
                    var preset = item as Dictionary<string, object>;
                    object name, shared;
                    if (preset == null || (preset.TryGetValue("shared", out shared) && shared is bool && (bool)shared)) continue;
                    if (!preset.TryGetValue("name", out name) || !(name is string) || ((string)name).Trim().Length == 0) continue;
                    keep[((string)name).Trim()] = serializer.Serialize(preset);
                }
                using (var key = Registry.CurrentUser.CreateSubKey(PresetKey))
                {
                    foreach (var pair in keep) key.SetValue(pair.Key, pair.Value);
                    foreach (var name in key.GetValueNames())
                        if (!keep.ContainsKey(name)) key.DeleteValue(name, false);
                }
                using (var key = Registry.CurrentUser.CreateSubKey(SettingsKey))
                    key.SetValue("ActivePreset", active ?? "");
            }
        }
    }
}
