using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using SolidWorks.Interop.sldworks;

namespace RRay.Export
{
    // Export options for the 3D formats (STL, 3MF, AMF, Parasolid, IGES, STEP) that Settings can set, instead of using
    // whatever SolidWorks' Tools > Options > Export says. Each starts at "SolidWorks' setting"; a chosen one is set for
    // the export only and put back afterwards, as the STEP protocol and DXF version are.
    //
    // SolidWorks' setting names and their values (STL quality, Parasolid versions, IGES representations, ...) differ
    // between versions, and some aren't documented in full. So they're read from SolidWorks' own constants library
    // (SolidWorks.Interop.swconst.dll) when the window opens, and only the options this SolidWorks has are offered.
    public sealed partial class AddIn
    {
        internal sealed class FormatOption
        {
            public string Key = "", Group = "", Label = "", Hint = "";
            // The format keys it applies to.
            public string[] Formats = new string[0];
            // A toggle (true/false, offered as two choices) or an integer setting.
            public bool Toggle;
            public int Preference;
            public List<KeyValuePair<int, string>> Choices = new List<KeyValuePair<int, string>>();
        }

        // What an option is, before it's looked up: the setting's possible names (exact names first, then words the
        // name must contain), and its choices (fixed, or the members of an enumeration).
        private sealed class OptionDefinition
        {
            public string Key, Group, Label, Hint;
            public string[] Formats;
            public bool Toggle;
            public string[] Names = new string[0];
            public string[] Words = new string[0];
            public KeyValuePair<int, string>[] Fixed;
            public string ChoicesEnum;
            public Func<string, string> ChoiceLabel;
        }

        private static readonly KeyValuePair<int, string>[] Units = {
            new KeyValuePair<int, string>(0, "Millimeters"), new KeyValuePair<int, string>(1, "Centimeters"),
            new KeyValuePair<int, string>(2, "Meters"), new KeyValuePair<int, string>(3, "Inches"), new KeyValuePair<int, string>(4, "Feet")
        };

        private static KeyValuePair<int, string>[] Choice(string on, string off)
        {
            return new[] { new KeyValuePair<int, string>(1, on), new KeyValuePair<int, string>(0, off) };
        }

        private static readonly OptionDefinition[] OptionDefinitions = {
            new OptionDefinition { Key = "stl.binary", Group = "STL", Label = "Output", Formats = new[] { "stl" }, Toggle = true,
                Names = new[] { "swSTLBinaryFormat" }, Fixed = Choice("Binary", "ASCII") },
            new OptionDefinition { Key = "stl.units", Group = "STL", Label = "Units", Formats = new[] { "stl" },
                Names = new[] { "swExportStlUnits", "swExportSTLUnits" }, Words = new[] { "Export", "Stl", "Unit" }, Fixed = Units },
            new OptionDefinition { Key = "stl.quality", Group = "STL, 3MF and AMF", Label = "Resolution", Formats = new[] { "stl", "3mf", "amf" },
                Names = new[] { "swSTLQuality", "swExportSTLQuality" }, Words = new[] { "STL", "Quality" }, ChoicesEnum = "swSTLQuality_e",
                ChoiceLabel = name => Words(Strip(name, "swSTLQuality_")),
                Hint = "Coarse makes small files; Fine follows curves closely. Custom uses the deviation and angle set in SolidWorks." },
            new OptionDefinition { Key = "stl.position", Group = "STL", Label = "Position", Formats = new[] { "stl" }, Toggle = true,
                Names = new[] { "swSTLDontTranslateToPositive" }, Fixed = Choice("Keep the model's coordinates", "Move into positive space") },
            new OptionDefinition { Key = "3mf.units", Group = "3MF", Label = "Units", Formats = new[] { "3mf" },
                Names = new[] { "sw3MFUnits", "swExport3MFUnits" }, Words = new[] { "3MF", "Unit" }, Fixed = Units },
            new OptionDefinition { Key = "amf.units", Group = "AMF", Label = "Units", Formats = new[] { "amf" },
                Names = new[] { "swAMFUnits", "swExportAMFUnits" }, Words = new[] { "AMF", "Unit" }, Fixed = Units },
            new OptionDefinition { Key = "parasolid.version", Group = "Parasolid", Label = "Version", Formats = new[] { "x_t", "x_b" },
                Names = new[] { "swParasolidOutputVersion" }, ChoicesEnum = "swParasolidOutputVersion_e", ChoiceLabel = ParasolidVersion,
                Hint = "Older CAM and CAD programs may need an older version." },
            new OptionDefinition { Key = "parasolid.flatten", Group = "Parasolid", Label = "Assemblies", Formats = new[] { "x_t", "x_b" }, Toggle = true,
                Names = new[] { "swXTAssemSaveFormat" }, Fixed = Choice("Flatten the hierarchy", "Keep the structure") },
            new OptionDefinition { Key = "iges.representation", Group = "IGES", Label = "Surfaces", Formats = new[] { "iges" },
                Names = new[] { "swIGESRepresentation" }, ChoicesEnum = "swIGESRepresentation_e", ChoiceLabel = name => Words(Strip(name, "swIGES")) },
            new OptionDefinition { Key = "iges.trim", Group = "IGES", Label = "High trim curve accuracy", Formats = new[] { "iges" }, Toggle = true,
                Names = new[] { "swIGESHighTrimCurveAccuracy" }, Words = new[] { "IGES", "Trim" }, Fixed = Choice("On", "Off") },
            new OptionDefinition { Key = "iges.flatten", Group = "IGES", Label = "Assemblies", Formats = new[] { "iges" }, Toggle = true,
                Names = new[] { "swIGESFlattenAssemHierarchy" }, Fixed = Choice("Flatten the hierarchy", "Keep the structure") },
            new OptionDefinition { Key = "step.appearances", Group = "STEP", Label = "Appearances", Formats = new[] { "step" }, Toggle = true,
                Names = new[] { "swStepExportAppearances" }, Words = new[] { "Step", "Appearance" }, Fixed = Choice("Export them", "Leave them out") },
            new OptionDefinition { Key = "step.faceedge", Group = "STEP", Label = "Face and edge properties", Formats = new[] { "step" }, Toggle = true,
                Names = new[] { "swStepExportFaceEdgeProps" }, Words = new[] { "Step", "FaceEdge" }, Fixed = Choice("Export them", "Leave them out") },
            new OptionDefinition { Key = "step.split", Group = "STEP", Label = "Split periodic faces", Formats = new[] { "step" }, Toggle = true,
                Names = new[] { "swStepExportSplitPeriodic" }, Fixed = Choice("On", "Off") },
            new OptionDefinition { Key = "step.curves", Group = "STEP", Label = "3D curve features", Formats = new[] { "step" }, Toggle = true,
                Names = new[] { "swStepExport3DCurveFeatures" }, Words = new[] { "Step", "3DCurve" }, Fixed = Choice("Export them", "Leave them out") }
        };

        // Looked up once per add-in load.
        private static List<FormatOption> formatOptions;
        private static Assembly constants;

        private static string Strip(string name, string prefix)
        {
            return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name.Substring(prefix.Length) : name;
        }

        // "FineQuality" or "Fine_Quality" as "Fine quality".
        internal static string Words(string name)
        {
            string spaced = Regex.Replace(name.Replace('_', ' '), "(?<=[a-z])(?=[A-Z0-9])", " ").Trim();
            if (spaced.Length == 0) return name;
            return spaced.Substring(0, 1).ToUpperInvariant() + spaced.Substring(1).ToLowerInvariant();
        }

        // swParasolidOutputVersion_290 as "29.0", _latest as "Latest".
        internal static string ParasolidVersion(string name)
        {
            string suffix = Strip(name, "swParasolidOutputVersion_");
            var digits = Regex.Match(suffix, @"^(\d+)(\d)$");
            if (digits.Success) return digits.Groups[1].Value + "." + digits.Groups[2].Value;
            return Words(suffix);
        }

        // SolidWorks' constants library: already loaded (when the add-in was built against it), next to SolidWorks, or
        // in the global assembly cache. Null when it can't be found.
        private Assembly Constants()
        {
            if (constants != null) return constants;
            constants = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == "SolidWorks.Interop.swconst");
            if (constants != null) return constants;
            var folders = new List<string>();
            var executable = LateCall(app, "GetExecutablePath") as string;
            if (!String.IsNullOrEmpty(executable))
            {
                string folder = File.Exists(executable) ? Path.GetDirectoryName(executable) : executable;
                folders.Add(folder);
                folders.Add(Path.Combine(folder, @"api\redist"));
            }
            foreach (var folder in folders)
            {
                string path = Path.Combine(folder, "SolidWorks.Interop.swconst.dll");
                try { if (File.Exists(path)) return constants = Assembly.LoadFrom(path); } catch (Exception) { }
            }
#pragma warning disable 618
            try { constants = Assembly.LoadWithPartialName("SolidWorks.Interop.swconst"); } catch (Exception) { constants = null; }
#pragma warning restore 618
            return constants;
        }

        private Type ConstantsType(string name)
        {
            var assembly = Constants();
            return assembly == null ? null : assembly.GetType("SolidWorks.Interop.swconst." + name, false);
        }

        // A setting's number in one of SolidWorks' enumerations: by an exact name, or by the first name holding every word.
        private int? Constant(string enumeration, string[] names, string[] words)
        {
            var type = ConstantsType(enumeration);
            if (type == null || !type.IsEnum) return null;
            var all = Enum.GetNames(type);
            string found = names.FirstOrDefault(name => all.Contains(name));
            if (found == null && words.Length > 0)
                found = all.FirstOrDefault(name => words.All(word => name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0));
            return found == null ? (int?)null : Convert.ToInt32(Enum.Parse(type, found));
        }

        private List<FormatOption> FormatOptions()
        {
            if (formatOptions != null) return formatOptions;
            var list = new List<FormatOption>();
            foreach (var definition in OptionDefinitions)
            {
                try
                {
                    int? preference = Constant(definition.Toggle ? "swUserPreferenceToggle_e" : "swUserPreferenceIntegerValue_e",
                        definition.Names, definition.Words);
                    if (preference == null) continue;
                    var option = new FormatOption {
                        Key = definition.Key, Group = definition.Group, Label = definition.Label, Hint = definition.Hint ?? "",
                        Formats = definition.Formats, Toggle = definition.Toggle, Preference = preference.Value
                    };
                    if (definition.Fixed != null) option.Choices.AddRange(definition.Fixed);
                    else
                    {
                        var type = ConstantsType(definition.ChoicesEnum);
                        if (type == null || !type.IsEnum) continue;
                        foreach (var name in Enum.GetNames(type))
                            option.Choices.Add(new KeyValuePair<int, string>(Convert.ToInt32(Enum.Parse(type, name)), definition.ChoiceLabel(name)));
                        option.Choices = option.Choices.GroupBy(choice => choice.Key).Select(group => group.First()).ToList();
                    }
                    if (option.Choices.Count > 0) list.Add(option);
                }
                catch (Exception) { }
            }
            return formatOptions = list;
        }

        private object FormatOptionsJson()
        {
            return FormatOptions().Select(option => new {
                key = option.Key, group = option.Group, label = option.Label, hint = option.Hint, formats = option.Formats,
                choices = option.Choices.Select(choice => new { value = choice.Key, label = choice.Value }).ToList()
            }).ToList();
        }

        private static readonly HashSet<string> FastStepOffKeys = new HashSet<string>(StringComparer.Ordinal) {
            "step.appearances", "step.faceedge", "step.split", "step.curves"
        };

        // Sets the chosen options that apply to what's being exported, and returns what puts SolidWorks' own back.
        private Action ApplyFormatOptions(Session current, Output[] outputs, ExportSettings settings)
        {
            var restore = new List<Action>();
            var chosen = settings.FormatOptions ?? new Dictionary<string, int>();
            var formats = new HashSet<string>(outputs.Where(output => output.Kind == "model" || output.Kind == "body").Select(output => output.Format ?? ""));
            foreach (var option in FormatOptions())
            {
                if (!option.Formats.Any(formats.Contains)) continue;
                int value;
                bool hasChosen = chosen.TryGetValue(option.Key, out value);
                if (!hasChosen)
                {
                    if (settings.FastStep && option.Toggle && FastStepOffKeys.Contains(option.Key)) value = 0;
                    else continue;
                }
                if (!option.Choices.Any(choice => choice.Key == value)) continue;
                var target = option;
                try
                {
                    if (target.Toggle)
                    {
                        bool old = app.GetUserPreferenceToggle(target.Preference);
                        app.SetUserPreferenceToggle(target.Preference, value != 0);
                        if (app.GetUserPreferenceToggle(target.Preference) != (value != 0))
                            current.Warnings.Add("SolidWorks wouldn't change " + target.Group + " " + target.Label.ToLowerInvariant() + ", so its own setting was used.");
                        restore.Add(() => app.SetUserPreferenceToggle(target.Preference, old));
                    }
                    else
                    {
                        int old = app.GetUserPreferenceIntegerValue(target.Preference);
                        if (!app.SetUserPreferenceIntegerValue(target.Preference, value))
                            current.Warnings.Add("SolidWorks wouldn't change " + target.Group + " " + target.Label.ToLowerInvariant() + ", so its own setting was used.");
                        restore.Add(() => app.SetUserPreferenceIntegerValue(target.Preference, old));
                    }
                }
                catch (Exception) { }
            }
            return () => {
                foreach (var action in Enumerable.Reverse(restore)) try { action(); } catch (Exception) { }
            };
        }

        // The SolidWorks setting that writes an assembly as one IGES file (as for STL and VRML), when it has one.
        private int? IgesOneFileSetting()
        {
            try { return Constant("swUserPreferenceToggle_e", new[] { "swIGESComponentsIntoOneFile" }, new string[0]); }
            catch (Exception) { return null; }
        }
    }
}
