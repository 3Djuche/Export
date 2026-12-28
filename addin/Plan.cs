using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RRay.Export
{
    // Plans outputs and report rows on the add-in side from a fresh scan and ExportSettings (used when a repeating
    // background export runs again on a later day so {date}, quantities, and added/changed parts stay current).
    public sealed partial class AddIn
    {
        private sealed class PlannedOutput
        {
            public Output Output;
            public Row Row;
            public DrawingRow Drawing;
            public Flat Flat;
            public BodyItem Body;
            public string Label;
            public string Folder;
            public string Name;
            public string Extension;
        }

        private static readonly string[] FlatKeys = { "dxf", "dwg", "drw", "dxfall", "dwgall", "drwall" };

        private static Output[] PlanOutputs(Session current, ExportSettings settings, int build, bool includeDrawings, out string[][] report)
        {
            settings = (settings ?? ExportSettings.Defaults()).Clean();
            build = Math.Max(1, Math.Min(100000, build));
            string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            string rootBase = settings.OutputLocation == "custom"
                ? (settings.OutputFolder ?? "").Trim()
                : (SafePath(current.Document).Length > 0 ? Path.GetDirectoryName(SafePath(current.Document)) : "");
            string rootFolder = CombinePath(rootBase, CleanSubfolder(settings.Subfolder));

            var assemblyFormats = SplitKeys(settings.AssemblyFormats);
            var partFormats = SplitKeys(settings.PartFormats);
            var sheetFormats = SplitKeys(settings.SheetFormats);
            var bodyFormats = SplitKeys(settings.BodyFormats);
            var drawingFormats = SplitKeys(settings.DrawingFormats);

            var allRows = current.Rows.Values.ToList();
            Func<Row, bool> defaultChecked = row => {
                if (row.Toolbox && settings.UncheckToolbox) return false;
                if (row.Excluded && settings.UncheckExcluded) return false;
                return true;
            };
            Func<Row, List<Row>> componentsOf = assembly => {
                if (assembly.Kind != "assembly") return new List<Row>();
                return allRows.Where(other => other != assembly && IsInsideRow(current, other, assembly)).ToList();
            };
            Func<Row, List<Row>> sheetComponents = assembly =>
                componentsOf(assembly).Where(member => member.Kind == "part" && member.Flats.Count > 0 && defaultChecked(member)).ToList();

            var planned = new List<PlannedOutput>();

            foreach (var row in allRows)
            {
                if (!defaultChecked(row)) continue;
                bool multibody = row.Kind == "part" && row.BodyItems.Count > 0;
                bool hasFlat = row.Kind == "part" && row.Flats.Count > 0;
                bool canCombine = row.Kind == "part" && row.Flats.Count > 1;
                var chosen = row.Kind == "assembly" ? assemblyFormats : hasFlat ? sheetFormats : partFormats;

                foreach (var format in Formats.Where(candidate => chosen.Contains(candidate.Key)))
                {
                    string ext = row.Kind == "assembly" ? format.AssemblyExtension : format.PartExtension;
                    string folder = CombinePath(rootFolder, settings.FolderPerFormat ? FormatFolderName(settings, format.Key, format.Folder) : "");
                    planned.Add(new PlannedOutput {
                        Row = row, Label = format.Name, Folder = folder,
                        Name = RenderTemplate(settings.NameTemplate, row, null, null, null, build, today, current.ExternalMetadata),
                        Extension = ext,
                        Output = new Output { Row = row.Key, Kind = "model", Format = format.Key, Item = "", File = "" }
                    });
                }

                if (row.Kind == "assembly" && chosen.Contains("dxfall"))
                {
                    var parts = sheetComponents(row);
                    if (parts.Count > 0)
                    {
                        var all = AssemblyCombinedFlat(parts);
                        string folder = CombinePath(rootFolder,
                            settings.FolderPerFormat ? FormatFolderName(settings, "flat:dxf", "DXF") : "",
                            FlatGroupingFolder(settings, row, all, null, null, build, today));
                        var pseudoRow = new Row { Name = row.Name, Configuration = row.Configuration, Quantity = 1, Material = row.Material, Properties = row.Properties, Flats = new List<Flat> { all } };
                        planned.Add(new PlannedOutput {
                            Row = row, Flat = all, Label = "DXF (1 file)", Folder = folder,
                            Name = RenderTemplate(settings.FlatNameTemplate, pseudoRow, all, null, null, build, today, current.ExternalMetadata),
                            Extension = ".dxf",
                            Output = new Output { Row = row.Key, Kind = "asmflats", Format = "dxf", Item = String.Join("\n", parts.Select(p => p.Key)), File = "" }
                        });
                    }
                }

                if (row.Kind == "part" && hasFlat)
                {
                    foreach (var key in FlatKeys.Where(chosen.Contains))
                    {
                        bool combined = key == "dxfall" || key == "dwgall" || key == "drwall";
                        if (multibody && !combined) continue;
                        if (combined && !canCombine) continue;
                        string baseKey = key.StartsWith("dxf", StringComparison.Ordinal) ? "dxf" : key.StartsWith("dwg", StringComparison.Ordinal) ? "dwg" : "drw";
                        string ext = FlatExtension(baseKey);
                        string label = FlatLabel(key);
                        string usualFolder = baseKey == "drw" ? "Flat pattern drawings" : baseKey.ToUpperInvariant();
                        if (combined)
                        {
                            var all = PartCombinedFlat(row);
                            string folder = CombinePath(rootFolder,
                                settings.FolderPerFormat ? FormatFolderName(settings, "flat:" + baseKey, usualFolder) : "",
                                FlatGroupingFolder(settings, row, all, null, null, build, today));
                            planned.Add(new PlannedOutput {
                                Row = row, Flat = all, Label = label, Folder = folder,
                                Name = RenderTemplate(settings.FlatNameTemplate, row, all, null, null, build, today, current.ExternalMetadata),
                                Extension = ext,
                                Output = new Output { Row = row.Key, Kind = "flats", Format = baseKey, Item = "", File = "" }
                            });
                        }
                        else
                        {
                            foreach (var flat in row.Flats)
                            {
                                string folder = CombinePath(rootFolder,
                                    settings.FolderPerFormat ? FormatFolderName(settings, "flat:" + baseKey, usualFolder) : "",
                                    FlatGroupingFolder(settings, row, flat, null, null, build, today));
                                planned.Add(new PlannedOutput {
                                    Row = row, Flat = flat, Label = label, Folder = folder,
                                    Name = RenderTemplate(settings.FlatNameTemplate, row, flat, null, null, build, today, current.ExternalMetadata),
                                    Extension = ext,
                                    Output = new Output { Row = row.Key, Kind = "flat", Format = baseKey, Item = flat.Item, File = "" }
                                });
                            }
                        }
                    }
                }

                if (multibody)
                {
                    foreach (var body in row.BodyItems)
                    {
                        foreach (var format in Formats.Where(candidate => bodyFormats.Contains(candidate.Key)))
                        {
                            string folder = CombinePath(rootFolder, settings.FolderPerFormat ? FormatFolderName(settings, format.Key, format.Folder) : "");
                            planned.Add(new PlannedOutput {
                                Row = row, Body = body, Label = format.Name, Folder = folder,
                                Name = RenderTemplate(settings.BodyNameTemplate, row, null, body, null, build, today, current.ExternalMetadata),
                                Extension = format.PartExtension,
                                Output = new Output { Row = row.Key, Kind = "body", Format = format.Key, Item = body.Item, File = "" }
                            });
                        }
                        if (body.Sheet || body.Plate)
                        {
                            var flat = row.Flats.FirstOrDefault(candidate => candidate.Item == body.Item);
                            if (flat != null)
                            {
                                foreach (var key in new[] { "dxf", "dwg", "drw" }.Where(bodyFormats.Contains))
                                {
                                    string usualFolder = key == "drw" ? "Flat pattern drawings" : key.ToUpperInvariant();
                                    string folder = CombinePath(rootFolder,
                                        settings.FolderPerFormat ? FormatFolderName(settings, "flat:" + key, usualFolder) : "",
                                        FlatGroupingFolder(settings, row, flat, null, null, build, today));
                                    planned.Add(new PlannedOutput {
                                        Row = row, Flat = flat, Body = body, Label = FlatLabel(key), Folder = folder,
                                        Name = RenderTemplate(settings.FlatNameTemplate, row, flat, null, null, build, today, current.ExternalMetadata),
                                        Extension = FlatExtension(key),
                                        Output = new Output { Row = row.Key, Kind = "flat", Format = key, Item = flat.Item, File = "" }
                                    });
                                }
                            }
                        }
                    }
                }
            }

            if (includeDrawings)
            {
                foreach (var drawing in current.Drawings.Values)
                {
                    Row model = null;
                    if (drawing.Models.Count > 0) current.Rows.TryGetValue(drawing.Models[0], out model);
                    foreach (var format in DrawingFormats.Where(candidate => drawingFormats.Contains(candidate.Key)))
                    {
                        string folder = CombinePath(rootFolder, settings.FolderPerFormat ? FormatFolderName(settings, "drawing:" + format.Key, format.Folder) : "");
                        planned.Add(new PlannedOutput {
                            Row = model, Drawing = drawing, Label = format.Name, Folder = folder,
                            Name = RenderTemplate(settings.DrawingNameTemplate, model, null, null, drawing, build, today, current.ExternalMetadata),
                            Extension = format.PartExtension,
                            Output = new Output { Row = drawing.Key, Kind = "drawing", Format = format.Key, Item = "", File = "" }
                        });
                    }
                }
            }

            // Disambiguate colliding paths: add _config when configurations differ, then " (2)", " (3)", ...
            var sharing = new Dictionary<string, List<PlannedOutput>>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in planned)
            {
                string key = CombinePath(item.Folder, item.Name + item.Extension);
                List<PlannedOutput> group;
                if (!sharing.TryGetValue(key, out group)) sharing[key] = group = new List<PlannedOutput>();
                group.Add(item);
            }
            foreach (var group in sharing.Values)
            {
                if (group.Count < 2) continue;
                var configs = group.Select(item => item.Row == null ? "" : item.Row.Configuration ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count();
                if (configs < 2) continue;
                foreach (var item in group)
                {
                    string config = item.Row == null ? "" : CleanFileValue(item.Row.Configuration);
                    if (config.Length > 0) item.Name = item.Name + "_" + config;
                }
            }
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in planned)
            {
                string baseName = item.Name;
                string candidate = CombinePath(item.Folder, baseName + item.Extension);
                for (int n = 2; used.Contains(candidate); n++)
                    candidate = CombinePath(item.Folder, baseName + " (" + n + ")" + item.Extension);
                used.Add(candidate);
                item.Output.File = candidate;
            }

            report = (settings.ExportReport || settings.ExportManifest) ? planned.Select(item => PlanReportRow(item, build, today)).ToArray() : null;
            return planned.Select(item => item.Output).ToArray();
        }

        private static bool IsInsideRow(Session current, Row row, Row assembly)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Func<List<string>, bool> walk = null;
            walk = keys => keys != null && keys.Any(key => {
                if (String.Equals(key, assembly.Key, StringComparison.OrdinalIgnoreCase)) return true;
                if (!seen.Add(key)) return false;
                Row parent;
                return current.Rows.TryGetValue(key, out parent) && walk(parent.Within);
            });
            return walk(row.Within);
        }

        private static HashSet<string> SplitKeys(string text)
        {
            return new HashSet<string>((text ?? "").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
        }

        private static string FlatLabel(string key)
        {
            if (key == "dxf") return "DXF";
            if (key == "dwg") return "DWG";
            if (key == "drw") return "Drawing";
            if (key == "dxfall") return "DXF (1 file)";
            if (key == "dwgall") return "DWG (1 file)";
            if (key == "drwall") return "Drawing (1 file)";
            return key.ToUpperInvariant();
        }

        private static string CleanFileValue(string value)
        {
            string text = Regex.Replace(value ?? "", @"[<>:""/\\|?*\x00-\x1f]", "_");
            return Regex.Replace(text, @"\s+", " ").Trim();
        }

        private static string CleanSubfolder(string subfolder)
        {
            var parts = (subfolder ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => CleanFileValue(part).TrimEnd('.', ' '))
                .Where(part => part.Length > 0 && part != "." && part != "..");
            return String.Join("\\", parts);
        }

        private static string CombinePath(params string[] parts)
        {
            var pieces = parts.Select(p => (p ?? "").Trim()).Where(p => p.Length > 0).ToList();
            if (pieces.Count == 0) return "";
            var cleaned = new List<string>();
            for (int i = 0; i < pieces.Count; i++)
            {
                string p = i == 0 ? pieces[i].TrimEnd('/', '\\') : pieces[i].Trim('/', '\\');
                if (p.Length > 0) cleaned.Add(p);
            }
            string joined = String.Join("\\", cleaned);
            if (cleaned.Count == 1 && Regex.IsMatch(cleaned[0], "^[A-Za-z]:$")) joined += "\\";
            return joined;
        }

        private static string FormatFolderName(ExportSettings settings, string key, string usual)
        {
            string chosen;
            if (settings.FormatFolders != null && settings.FormatFolders.TryGetValue(key, out chosen) && !String.IsNullOrWhiteSpace(chosen))
            {
                string clean = ExportSettings.FolderName(chosen);
                if (clean.Length > 0) return clean;
            }
            return usual;
        }

        private static Flat PartCombinedFlat(Row row)
        {
            var flats = row.Flats;
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (flats.Count > 0)
            {
                foreach (var pair in flats[0].Properties)
                    if (flats.All(flat => { string v; return flat.Properties.TryGetValue(pair.Key, out v) && v == pair.Value; }))
                        props[pair.Key] = pair.Value;
            }
            foreach (var name in new[] { "Sheet Metal Thickness", "Thickness", "Material" })
                if (!props.ContainsKey(name) && flats.Any(flat => { string v; return flat.Properties.TryGetValue(name, out v) && !String.IsNullOrEmpty(v); }))
                    props[name] = "Mixed";
            return new Flat { Item = "", Bodies = flats.Sum(f => Math.Max(1, f.Bodies)), Properties = props };
        }

        private static Flat AssemblyCombinedFlat(List<Row> parts)
        {
            var combined = new List<Flat>();
            foreach (var part in parts)
                foreach (var flat in part.Flats)
                {
                    var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (!String.IsNullOrEmpty(part.Material)) props["Material"] = part.Material;
                    foreach (var pair in flat.Properties) props[pair.Key] = pair.Value;
                    combined.Add(new Flat { Item = flat.Item, Bodies = Math.Max(1, flat.Bodies) * Math.Max(1, part.Quantity), Properties = props });
                }
            return PartCombinedFlat(new Row { Flats = combined });
        }

        private static string Prop(Dictionary<string, string> map, string name)
        {
            string value;
            return map != null && map.TryGetValue(name.Trim(), out value) ? value ?? "" : "";
        }

        private static string RevisionOf(params Dictionary<string, string>[] maps)
        {
            foreach (var map in maps)
            {
                string rev = Prop(map, "Revision");
                if (rev.Length > 0) return rev;
                rev = Prop(map, "Rev");
                if (rev.Length > 0) return rev;
            }
            return "";
        }

        private static Dictionary<string, string> FieldValues(Row row, Flat flat, BodyItem body, DrawingRow drawing, int build, string today)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (drawing != null)
            {
                values["name"] = drawing.Name;
                values["config"] = row == null ? "" : row.Configuration ?? "";
                values["qty"] = (Math.Max(1, row == null ? 1 : row.Quantity) * build).ToString(CultureInfo.InvariantCulture);
                values["material"] = row == null ? "" : row.Material ?? "";
                values["description"] = Prop(row == null ? null : row.Properties, "Description");
                values["rev"] = RevisionOf(row == null ? null : row.Properties);
                values["date"] = today;
                return values;
            }
            if (body != null && flat == null)
            {
                values["name"] = row.Name;
                values["config"] = row.Configuration;
                values["qty"] = (Math.Max(1, body.Bodies) * Math.Max(1, row.Quantity) * build).ToString(CultureInfo.InvariantCulture);
                values["material"] = !String.IsNullOrEmpty(body.Material) ? body.Material : row.Material;
                values["item"] = body.Item;
                values["rev"] = RevisionOf(body.Properties, row.Properties);
                values["date"] = today;
                string desc = Prop(body.Properties, "Description");
                values["description"] = desc.Length > 0 ? desc : Prop(row.Properties, "Description");
                string thick = Prop(body.Properties, "Sheet Metal Thickness");
                values["thickness"] = thick.Length > 0 ? thick : Prop(body.Properties, "Thickness");
                string len = Prop(body.Properties, "Length");
                values["length"] = len.Length > 0 ? len : Prop(body.Properties, "Bounding Box Length");
                string wid = Prop(body.Properties, "Width");
                values["width"] = wid.Length > 0 ? wid : Prop(body.Properties, "Bounding Box Width");
                return values;
            }
            values["name"] = row.Name;
            values["config"] = row.Configuration;
            values["qty"] = (Math.Max(1, row.Quantity) * build).ToString(CultureInfo.InvariantCulture);
            values["material"] = row.Material ?? "";
            values["description"] = Prop(row.Properties, "Description");
            values["rev"] = RevisionOf(row.Properties);
            values["date"] = today;
            if (flat != null)
            {
                values["item"] = row.Flats.Count > 1 ? flat.Item : "";
                string thick = Prop(flat.Properties, "Sheet Metal Thickness");
                values["thickness"] = thick.Length > 0 ? thick : Prop(flat.Properties, "Thickness");
                values["length"] = Prop(flat.Properties, "Bounding Box Length");
                values["width"] = Prop(flat.Properties, "Bounding Box Width");
                string mat = Prop(flat.Properties, "Material");
                if (mat.Length > 0) values["material"] = mat;
                string desc = Prop(flat.Properties, "Description");
                if (desc.Length > 0) values["description"] = desc;
                values["qty"] = (Math.Max(1, flat.Bodies) * Math.Max(1, row.Quantity) * build).ToString(CultureInfo.InvariantCulture);
                values["rev"] = RevisionOf(flat.Properties, row.Properties);
            }
            return values;
        }

        private static string RenderTemplate(string template, Row row, Flat flat, BodyItem body, DrawingRow drawing, int build, string today, Dictionary<string, string> externalMetadata = null)
        {
            var values = FieldValues(row, flat, body, drawing, build, today);
            if ((!values.ContainsKey("rev") || String.IsNullOrEmpty(values["rev"])) && externalMetadata != null)
            {
                string extRev = RevisionOf(externalMetadata);
                if (extRev.Length > 0) values["rev"] = extRev;
            }
            string text = template ?? "";
            var literals = new List<string>();
            var vals = new List<string>();
            int last = 0;
            foreach (Match match in Regex.Matches(text, @"\{([^{}]*)\}"))
            {
                literals.Add(text.Substring(last, match.Index - last));
                string field = match.Groups[1].Value.Trim();
                string val = "";
                if (field.StartsWith("pdm:", StringComparison.OrdinalIgnoreCase))
                {
                    val = Prop(externalMetadata, field.Substring(4).Trim());
                }
                else if (field.StartsWith("prop:", StringComparison.OrdinalIgnoreCase))
                {
                    string propName = field.Substring(5).Trim();
                    val = Prop(flat == null ? null : flat.Properties, propName);
                    if (val.Length == 0) val = Prop(body == null ? null : body.Properties, propName);
                    if (val.Length == 0) val = Prop(row == null ? null : row.Properties, propName);
                }
                else values.TryGetValue(field, out val);
                vals.Add(CleanFileValue(val));
                last = match.Index + match.Length;
            }
            literals.Add(text.Substring(last));

            for (int i = 0; i < vals.Count; i++)
            {
                if (vals[i].Length > 0) continue;
                bool before = false;
                for (int j = 0; j < i; j++)
                    if (literals[j].Length > 0 || vals[j].Length > 0) { before = true; break; }
                if (!before && literals[i].Length > 0) before = true;
                if (before) literals[i] = Regex.Replace(literals[i], @"[ _\-.]+$", "");
                else literals[i + 1] = Regex.Replace(literals[i + 1], @"^[ _\-.]+", "");
            }

            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < vals.Count; i++) sb.Append(literals[i]).Append(vals[i]);
            sb.Append(literals[vals.Count]);
            string name = Regex.Replace(CleanFileValue(sb.ToString()), @"\s+", " ").TrimEnd(' ', '.').Trim();
            if (name.Length > 0) return name;
            return drawing != null ? CleanFileValue(drawing.Name) : CleanFileValue(row == null ? "Untitled" : row.Name);
        }

        // Expands template tokens in a PDF watermark string ({rev}, {date}, {name}, {config}, {qty}, {material},
        // {description}, {prop:Name}, {pdm:Key}) while preserving normal punctuation/spaces (unlike file-name cleaning).
        private static string RenderWatermarkText(string template, Row row, DrawingRow drawing, int build, string today, Dictionary<string, string> externalMetadata = null)
        {
            string text = (template ?? "").Trim();
            if (text.Length == 0) return "";
            var values = FieldValues(row, null, null, drawing, Math.Max(1, build), today ?? DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if ((!values.ContainsKey("rev") || String.IsNullOrEmpty(values["rev"])) && externalMetadata != null)
            {
                string extRev = RevisionOf(externalMetadata);
                if (extRev.Length > 0) values["rev"] = extRev;
            }
            var matches = Regex.Matches(text, @"\{([^{}]+)\}");
            if (matches.Count == 0) return text;
            var literals = new List<string>();
            var vals = new List<string>();
            int last = 0;
            foreach (Match match in matches)
            {
                literals.Add(text.Substring(last, match.Index - last));
                string field = match.Groups[1].Value.Trim();
                string val = "";
                if (field.StartsWith("pdm:", StringComparison.OrdinalIgnoreCase))
                {
                    val = Prop(externalMetadata, field.Substring(4).Trim());
                }
                else if (field.StartsWith("prop:", StringComparison.OrdinalIgnoreCase))
                {
                    string propName = field.Substring(5).Trim();
                    val = Prop(row == null ? null : row.Properties, propName);
                }
                else values.TryGetValue(field, out val);
                vals.Add((val ?? "").Trim());
                last = match.Index + match.Length;
            }
            literals.Add(text.Substring(last));
            for (int i = 0; i < vals.Count; i++)
            {
                if (vals[i].Length > 0) continue;
                bool before = false;
                for (int j = 0; j < i; j++)
                    if (literals[j].Length > 0 || vals[j].Length > 0) { before = true; break; }
                if (!before && literals[i].Length > 0) before = true;
                if (before) literals[i] = Regex.Replace(literals[i], @"[\s\-_]+$", "");
                else literals[i + 1] = Regex.Replace(literals[i + 1], @"^[\s\-_]+", "");
            }
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < vals.Count; i++) sb.Append(literals[i]).Append(vals[i]);
            sb.Append(literals[vals.Count]);
            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        private static string FlatGroupingFolder(ExportSettings settings, Row row, Flat flat, BodyItem body, DrawingRow drawing, int build, string today)
        {
            if (settings.FlatGrouping == "none") return "";
            var values = FieldValues(row, flat, body, drawing, build, today);
            string thickness = CleanFileValue(values.ContainsKey("thickness") ? values["thickness"] : "");
            if (thickness.Length == 0) thickness = "Unknown thickness";
            if (settings.FlatGrouping == "thickness") return thickness;
            string material = CleanFileValue(values.ContainsKey("material") ? values["material"] : "");
            if (material.Length == 0) material = "No material";
            return material + " " + thickness;
        }

        private static string[] PlanReportRow(PlannedOutput item, int build, string today)
        {
            string kind = item.Output.Kind == "model" ? "3D"
                : item.Output.Kind == "body" ? "Body"
                : item.Output.Kind == "flat" ? "Flat pattern"
                : item.Output.Kind == "drawing" ? "Drawing"
                : "Flat patterns, one file";
            var values = FieldValues(item.Row, item.Flat, item.Body, item.Drawing, build, today);
            string partName = item.Drawing != null ? item.Drawing.Name : (item.Row == null ? "" : item.Row.Name);
            string config = item.Drawing != null ? "" : (item.Row == null ? "" : item.Row.Configuration);
            string itemCol = item.Output.Kind == "asmflats" ? "" : (item.Output.Item ?? "");
            Func<string, string> get = k => values.ContainsKey(k) ? values[k] ?? "" : "";
            return new[] {
                kind, item.Label ?? item.Output.Format, partName, config, itemCol,
                get("description"), get("qty"), get("material"), get("thickness"), get("length"), get("width")
            };
        }
    }
}
