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
    // Scanning a part or assembly: its rows, bodies, flat patterns, cut lists and properties.
    public sealed partial class AddIn
    {
        // One thing that can be exported: a part or assembly in one configuration, with how many the scanned
        // document uses. Sheet-metal parts also list their flat patterns (one per sheet-metal cut-list item), and
        // multibody parts their bodies.
        private sealed class Row
        {
            public IModelDoc2 Model;
            // A Toolbox part, or one in a library folder (Settings): bought, not made, so it has no flat patterns.
            public bool Purchased;
            public string Key;
            public string Path = "";
            public string Title = "";
            public string Name = "";
            public string Kind = "part";
            public string Configuration = "";
            public int Configurations;
            public int Quantity;
            public bool Top;
            public bool Toolbox;
            public bool Excluded;
            public bool Virtual;
            public int SheetBodies;
            public int Bodies;
            public string Material = "";
            public Dictionary<string, string> Properties = new Dictionary<string, string>();
            public List<Flat> Flats = new List<Flat>();
            // A part with more than one solid body: its bodies, by cut-list item when it has a cut list.
            public List<BodyItem> BodyItems = new List<BodyItem>();
            public string Problem = "";
            // The keys of the listed assemblies this row is a component of directly (a sub-assembly that isn't listed
            // passes its components up to the one above it).
            public List<string> Within = new List<string>();
        }

        // One body of a multibody part that can be exported on its own: a cut-list item (with how many identical
        // bodies it holds and its properties) or, in a part with no cut list, one solid body.
        private sealed class BodyItem
        {
            public string Item = "";
            public int Bodies;
            public bool Sheet;
            // Not sheet metal, but a plate given a flat pattern (Plates.cs).
            public bool Plate;
            public string Material = "";
            public Dictionary<string, string> Properties = new Dictionary<string, string>();
        }

        private sealed class Flat
        {
            public string Item = "";
            public int Bodies;
            // A plate's face rather than a sheet-metal flat pattern (Plates.cs).
            public bool Plate;
            public Dictionary<string, string> Properties = new Dictionary<string, string>();
        }

        private object EmptyScan(Session current, string message, bool ok)
        {
            RestoreLightweight(current);
            current.Document = null;
            current.DocumentTitle = "";
            current.Rows.Clear();
            current.Drawings.Clear();
            current.Previews.Clear();
            return new {
                type = "scan", ok, message, document = "", documentTitle = "", documentFolder = "", documentKind = "",
                documents = OpenDocuments(), rows = new object[0], drawings = new object[0]
            };
        }

        private object Scan(Session current, IModelDoc2 document, ExportSettings settings)
        {
            RestoreLightweight(current);
            CutListsBuilt.Clear();
            PlatesWanted = settings.PlateFlats;
            FixedBodyNames.Clear();
            LibraryFolders = settings.LibraryFolders ?? new List<string>();
            current.Document = document;
            current.DocumentTitle = document.GetTitle();
            current.Rows.Clear();
            current.Drawings.Clear();
            current.Previews.Clear();
            var rows = new List<Row>();
            int resolved = 0;
            if (document is IAssemblyDoc) rows = ScanAssembly(current, document, settings, out resolved);
            else rows = ScanPart(current, document, settings);
            foreach (var row in rows) current.Rows[row.Key] = row;
            if (current.ScanProgress != null) current.ScanProgress("Read " + Plural(rows.Count, "row") + "; looking for their drawings...");
            var drawings = current.DrawingMap != null && current.DrawingMap.Count > 0
                ? DrawingsFromMap(rows, current.DrawingMap)
                : FindDrawings(rows, settings.FindOtherDrawings, settings.DrawingFolders, settings.DrawingSubfolders);
            foreach (var drawing in drawings) current.Drawings[drawing.Key] = drawing;

            int parts = rows.Count(row => row.Kind == "part"), assemblies = rows.Count(row => row.Kind == "assembly");
            int flats = rows.Sum(row => row.Flats.Count);
            int bodies = rows.Sum(row => row.BodyItems.Count);
            string summary = document is IAssemblyDoc
                ? "Found " + Plural(parts, "unique part") + (assemblies > 1 ? " and " + Plural(assemblies - 1, "sub-assembly", "sub-assemblies") : "") +
                  Extras(bodies, flats) + " in " + current.DocumentTitle + "."
                : "Loaded " + current.DocumentTitle + (rows.Count > 1 ? " (" + Plural(rows.Count, "configuration") + ")" : "") +
                  Extras(bodies, flats) + ".";
            if (drawings.Count > 0) summary = summary.Substring(0, summary.Length - 1) + " " + Plural(drawings.Count, "drawing was", "drawings were") + " found.";
            if (resolved > 0) summary += " " + Plural(resolved, "lightweight component was", "lightweight components were") +
                " resolved to read them; they go back to lightweight when this window closes or scans something else.";
            if (CutListsBuilt.Count > 0)
                summary += " The cut list of " + String.Join(", ", CutListsBuilt) + " had never been updated, so it was updated to read it; " +
                    "SolidWorks will offer to save " + (CutListsBuilt.Count == 1 ? "that part" : "those parts") + " when it's closed.";

            string path = SafePath(document);
            return new {
                type = "scan", ok = true, message = summary, document = DocumentKey(document), documentTitle = current.DocumentTitle,
                documentFolder = path.Length > 0 ? System.IO.Path.GetDirectoryName(path) : "",
                documentKind = document is IAssemblyDoc ? "assembly" : "part",
                documents = OpenDocuments(), rows = rows.Select(RowJson).ToList(),
                drawings = drawings.Select(drawing => new { key = drawing.Key, path = drawing.Path, title = drawing.Title, name = drawing.Name,
                    models = drawing.Models, problem = drawing.Problem }).ToList()
            };
        }

        // ", with 4 bodies and 2 flat patterns" for the scan summary.
        private static string Extras(int bodies, int flats)
        {
            var parts = new List<string>();
            if (bodies > 0) parts.Add(Plural(bodies, "body", "bodies"));
            if (flats > 0) parts.Add(Plural(flats, "flat pattern"));
            return parts.Count == 0 ? "" : ", with " + String.Join(" and ", parts);
        }

        private static string Plural(int count, string one, string many = null)
        {
            return count + " " + (count == 1 ? one : many ?? one + "s");
        }

        private static object RowJson(Row row)
        {
            return new {
                key = row.Key, path = row.Path, title = row.Title, name = row.Name, kind = row.Kind, configuration = row.Configuration,
                configurations = row.Configurations, quantity = row.Quantity, top = row.Top, toolbox = row.Toolbox,
                excluded = row.Excluded, within = row.Within, isVirtual = row.Virtual, sheetBodies = row.SheetBodies, material = row.Material,
                purchased = row.Purchased,
                properties = row.Properties, problem = row.Problem,
                flats = row.Flats.Select(flat => new { item = flat.Item, bodies = flat.Bodies, plate = flat.Plate, properties = flat.Properties }).ToList(),
                bodies = row.BodyItems.Select(body => new {
                    item = body.Item, bodies = body.Bodies, sheet = body.Sheet, plate = body.Plate, material = body.Material, properties = body.Properties
                }).ToList()
            };
        }

        private static string SafePath(IModelDoc2 model)
        {
            try { return model.GetPathName() ?? ""; } catch (COMException) { return ""; }
        }

        private static string RowKey(string path, string title, string configuration)
        {
            return (String.IsNullOrEmpty(path) ? "title:" + title : path).ToLowerInvariant() + "|" + configuration;
        }

        // A part: its active configuration, or every configuration when asked.
        private List<Row> ScanPart(Session current, IModelDoc2 part, ExportSettings settings)
        {
            var rows = new List<Row>();
            string active = ActiveConfiguration(part);
            var names = ConfigurationNames(part);
            var wanted = settings.AllConfigurations && names.Count > 1 ? names : new List<string> { active };
            try
            {
                foreach (var configuration in wanted)
                {
                    var row = NewRow(part, configuration, names.Count);
                    row.Top = true;
                    row.Quantity = 1;
                    try
                    {
                        if (!Activate(part, configuration))
                            throw new InvalidOperationException("SolidWorks couldn't switch to this configuration to read it.");
                        ReadDetails(row, part);
                    }
                    catch (Exception error) { row.Problem = error.Message; }
                    rows.Add(row);
                }
            }
            finally { SwitchBack(current, part, active); }
            return rows;
        }

        private Row NewRow(IModelDoc2 model, string configuration, int configurations)
        {
            string path = SafePath(model);
            string title = model.GetTitle();
            var row = new Row {
                Model = model, Path = path, Title = title, Configuration = configuration, Configurations = configurations,
                Kind = model is IAssemblyDoc ? "assembly" : "part", Key = RowKey(path, title, configuration)
            };
            row.Name = FileStem(path.Length > 0 ? path : title);
            return row;
        }

        // A file's name without its folder or extension. Virtual components are named "Part1^Assembly", shown as "Part1".
        private static string FileStem(string path)
        {
            string name = path;
            try { name = Path.GetFileName(path); } catch (ArgumentException) { }
            foreach (var extension in new[] { ".sldprt", ".sldasm" })
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - extension.Length);
            int caret = name.IndexOf('^');
            return caret > 0 ? name.Substring(0, caret) : name;
        }

        // An assembly: itself, then every unique part (and sub-assembly) it uses, in the configuration it uses, with how
        // many there are in all. Suppressed components and envelopes are left out, with everything under them.
        private List<Row> ScanAssembly(Session current, IModelDoc2 assembly, ExportSettings settings, out int resolved)
        {
            resolved = 0;
            var top = NewRow(assembly, ActiveConfiguration(assembly), ConfigurationNames(assembly).Count);
            top.Top = true;
            top.Quantity = 1;
            try { ReadDetails(top, assembly); } catch (Exception error) { top.Problem = error.Message; }
            var rows = new List<Row> { top };
            var byKey = new Dictionary<string, Row>();

            var components = ((IAssemblyDoc)assembly).GetComponents(false) as object[] ?? new object[0];
            var skipped = new HashSet<string>();
            var excluded = new HashSet<string>();
            // Each component's name to the key of the nearest listed assembly at or above it.
            var assemblyOf = new Dictionary<string, string>();
            // Parents come before their children, so a component can check whether something above it was skipped.
            int reached = 0;
            foreach (var item in components)
            {
                var component = item as IComponent2;
                reached++;
                if (component == null) continue;
                string name = SafeName(component);
                if (current.ScanProgress != null)
                    current.ScanProgress("Reading " + current.DocumentTitle + ": component " + reached + " of " + components.Length + " (" + name + ")...");
                var parent = SafeParent(component);
                string parentName = parent == null ? "" : SafeName(parent);
                if (parentName.Length > 0 && skipped.Contains(parentName)) { skipped.Add(name); continue; }
                int state = component.GetSuppression2();
                if (state == (int)swComponentSuppressionState_e.swComponentSuppressed || SafeEnvelope(component)) { skipped.Add(name); continue; }
                bool isExcluded = (parentName.Length > 0 && excluded.Contains(parentName)) || SafeExcluded(component);
                if (isExcluded) excluded.Add(name);

                if (state == (int)swComponentSuppressionState_e.swComponentLightweight ||
                    state == (int)swComponentSuppressionState_e.swComponentFullyLightweight)
                {
                    try
                    {
                        component.SetSuppression2((int)swComponentSuppressionState_e.swComponentFullyResolved);
                        current.Resolved.Add(new KeyValuePair<IComponent2, int>(component, state));
                        resolved++;
                    }
                    catch (COMException) { }
                }
                var model = component.GetModelDoc2() as IModelDoc2;
                if (model == null) { skipped.Add(name); continue; }
                bool isAssembly = model is IAssemblyDoc;
                string within;
                if (parentName.Length == 0 || !assemblyOf.TryGetValue(parentName, out within)) within = top.Key;
                if (isAssembly && !settings.IncludeSubassemblies) { assemblyOf[name] = within; continue; }

                string path = SafeComponentPath(component, model);
                string configuration = component.ReferencedConfiguration ?? "";
                bool isVirtual = false;
                try { isVirtual = component.IsVirtual; } catch (COMException) { }
                string key = isVirtual
                    ? "virtual:" + model.GetTitle().ToLowerInvariant() + "|" + configuration
                    : RowKey(path, model.GetTitle(), configuration);
                if (isAssembly) assemblyOf[name] = key;
                Row row;
                if (byKey.TryGetValue(key, out row))
                {
                    if (!row.Within.Contains(within)) row.Within.Add(within);
                    row.Quantity++;
                    row.Excluded = row.Excluded && isExcluded;
                    continue;
                }
                row = NewRow(model, configuration, ConfigurationNames(model).Count);
                row.Path = path;
                row.Key = key;
                row.Name = FileStem(path.Length > 0 ? path : model.GetTitle());
                row.Quantity = 1;
                row.Within.Add(within);
                row.Excluded = isExcluded;
                row.Virtual = isVirtual;
                try { row.Toolbox = model.Extension.ToolboxPartType != 0; } catch (COMException) { }
                row.Purchased = row.Toolbox || InLibrary(path);
                if (!isAssembly)
                {
                    try
                    {
                        object bodyInfo;
                        var solids = component.GetBodies3((int)swBodyType_e.swSolidBody, out bodyInfo) as object[];
                        row.Bodies = solids == null ? 0 : solids.Length;
                        // A purchased part (Toolbox, or in a library folder) has no flat patterns, sheet metal or not.
                        row.SheetBodies = row.Purchased ? 0 : SheetBodies(solids);
                        // A one-body part needs no configuration switch to be read as a plate (its body's shape is
                        // the same in the assembly); a multibody part's plates are read with its bodies below.
                        if (PlatesWanted && !row.Purchased && row.SheetBodies == 0 && row.Bodies == 1) row.Flats = PlateFlats(model, solids);
                    }
                    catch (COMException) { }
                }
                try { ReadComponentDetails(current, row, model); } catch (Exception error) { row.Problem = error.Message; }
                byKey.Add(key, row);
                rows.Add(row);
            }
            // The assembly first, then sub-assemblies, then parts, each by name.
            return rows.Take(1).Concat(rows.Skip(1).OrderBy(row => row.Kind == "assembly" ? 0 : 1)
                .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(row => row.Configuration, StringComparer.CurrentCultureIgnoreCase)).ToList();
        }

        private static string SafeName(IComponent2 component)
        {
            try { return component.Name2 ?? ""; } catch (COMException) { return ""; }
        }

        // Puts the components the last scan resolved back to lightweight, as they were. A component whose assembly
        // has been closed since is skipped.
        private static void RestoreLightweight(Session current)
        {
            foreach (var pair in current.Resolved)
            {
                try
                {
                    if (pair.Key.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentFullyResolved)
                        pair.Key.SetSuppression2(pair.Value);
                }
                catch (Exception) { }
            }
            current.Resolved.Clear();
        }

        private static IComponent2 SafeParent(IComponent2 component)
        {
            try { return component.GetParent() as IComponent2; } catch (COMException) { return null; }
        }

        private static bool SafeEnvelope(IComponent2 component)
        {
            try { return component.IsEnvelope(); } catch (COMException) { return false; }
        }

        private static bool SafeExcluded(IComponent2 component)
        {
            try { return component.ExcludeFromBOM; } catch (COMException) { return false; }
        }

        private static string SafeComponentPath(IComponent2 component, IModelDoc2 model)
        {
            try
            {
                string path = component.GetPathName();
                if (!String.IsNullOrEmpty(path)) return path;
            }
            catch (COMException) { }
            return SafePath(model);
        }

        private static int SheetBodies(object[] bodies)
        {
            if (bodies == null) return 0;
            return bodies.Count(body => body is IBody2 && ((IBody2)body).IsSheetMetal());
        }

        // A component's model, read in the configuration the assembly uses. Only sheet-metal and multibody parts need
        // that configuration active (their cut list and bodies are read from the model); SolidWorks is switched back.
        private void ReadComponentDetails(Session current, Row row, IModelDoc2 model)
        {
            ReadProperties(row, model);
            var part = model as IPartDoc;
            if (part == null || (row.SheetBodies == 0 && row.Bodies <= 1)) return;
            string active = ActiveConfiguration(model);
            if (!Activate(model, row.Configuration))
                throw new InvalidOperationException("SolidWorks couldn't switch " + row.Title + " to configuration " + row.Configuration +
                    " to read its bodies and flat patterns.");
            try
            {
                if (row.SheetBodies > 0)
                {
                    row.Flats = ReadFlats(model, row.SheetBodies);
                    row.Problem = UnmatchedFlats(model, row.Flats);
                }
                if (PlatesWanted && !row.Purchased) row.Flats.AddRange(PlateFlats(model, part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[]));
                if (row.Bodies > 1) row.BodyItems = ReadBodies(model, part, row.Configuration);
                MarkPlates(row);
            }
            finally { SwitchBack(current, model, active); }
        }

        // A document in its active configuration (the row's): properties, material, bodies and flat patterns.
        private static void ReadDetails(Row row, IModelDoc2 model)
        {
            ReadProperties(row, model);
            var part = model as IPartDoc;
            if (part == null) return;
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            row.Bodies = bodies == null ? 0 : bodies.Length;
            bool toolbox = false;
            try { toolbox = model.Extension.ToolboxPartType != 0; } catch (COMException) { }
            row.Purchased = toolbox || InLibrary(row.Path);
            row.SheetBodies = row.Purchased ? 0 : SheetBodies(bodies);
            if (row.SheetBodies > 0)
            {
                row.Flats = ReadFlats(model, row.SheetBodies);
                row.Problem = UnmatchedFlats(model, row.Flats);
            }
            if (PlatesWanted && !row.Purchased) row.Flats.AddRange(PlateFlats(model, bodies));
            if (row.Bodies > 1) row.BodyItems = ReadBodies(model, part, row.Configuration);
            MarkPlates(row);
        }

        // Folders of purchased, vendor or library parts (Settings), for this scan.
        private static List<string> LibraryFolders = new List<string>();

        // Whether a part's file is in one of the library folders, or a folder under one.
        internal static bool InLibrary(string path)
        {
            return InFolders(path, LibraryFolders);
        }

        internal static bool InFolders(string path, IEnumerable<string> folders)
        {
            if (String.IsNullOrEmpty(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); } catch (Exception) { return false; }
            foreach (var folder in folders)
            {
                if (String.IsNullOrWhiteSpace(folder)) continue;
                string root, trimmed = folder.Trim();
                // A drive alone ("D:") is its root, not its current folder.
                if (trimmed.EndsWith(":")) trimmed += Path.DirectorySeparatorChar;
                try { root = Path.GetFullPath(trimmed).TrimEnd('\\', '/') + Path.DirectorySeparatorChar; } catch (Exception) { continue; }
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // A body listed under a part is a plate when one of the part's flat patterns is that plate.
        private static void MarkPlates(Row row)
        {
            foreach (var body in row.BodyItems)
            {
                if (row.Purchased) body.Sheet = false;
                body.Plate = !body.Sheet && row.Flats.Any(flat => flat.Plate && flat.Item == body.Item);
            }
        }

        // File properties, overridden by the configuration's own, and the part's material.
        private static void ReadProperties(Row row, IModelDoc2 model)
        {
            foreach (var scope in new[] { "", row.Configuration })
            {
                ICustomPropertyManager manager = null;
                try { manager = model.Extension.CustomPropertyManager[scope]; } catch (COMException) { }
                foreach (var pair in ReadAll(manager)) row.Properties[pair.Key] = pair.Value;
            }
            var part = model as IPartDoc;
            if (part != null)
            {
                try
                {
                    string database;
                    row.Material = part.GetMaterialPropertyName2(row.Configuration, out database) ?? "";
                }
                catch (COMException) { }
            }
        }

        private static Dictionary<string, string> ReadAll(ICustomPropertyManager manager)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (manager == null) return values;
            var names = new List<string>();
            try
            {
                var raw = manager.GetNames() as Array;
                if (raw != null) foreach (var item in raw) if (item != null) names.Add(item.ToString());
            }
            catch (COMException) { }
            foreach (var name in names.Take(200))
            {
                if (name.Length == 0) continue;
                try
                {
                    string expression, evaluated;
                    bool wasResolved, linked;
                    manager.Get6(name, false, out expression, out evaluated, out wasResolved, out linked);
                    values[name] = evaluated ?? expression ?? "";
                }
                catch (COMException) { }
            }
            return values;
        }

        // One flat pattern per cut-list item that holds sheet-metal bodies, with the item's properties (SolidWorks
        // fills in Sheet Metal Thickness, Bounding Box Length and Width, and Material; Auto Cut List adds Description).
        private static List<Flat> ReadFlats(IModelDoc2 model, int sheetBodies)
        {
            var flats = new List<Flat>();
            foreach (var item in SheetMetalItems(model))
            {
                var flat = new Flat { Item = item.Feature.Name, Bodies = item.Bodies.Length };
                IFeature feature = item.Feature;
                ICustomPropertyManager manager = null;
                try { manager = feature.CustomPropertyManager; } catch (COMException) { }
                flat.Properties = ReadAll(manager);
                flats.Add(flat);
            }
            // A sheet-metal part with no cut list yet still has one flat pattern to export.
            if (flats.Count == 0 && sheetBodies > 0) flats.Add(new Flat { Item = "", Bodies = sheetBodies });
            return flats;
        }

        // In a part with several flat patterns (or several sheet-metal cut-list items), the cut-list items whose
        // flat pattern can't be found (they couldn't be exported), for the row's problem note.
        private static string UnmatchedFlats(IModelDoc2 model, List<Flat> flats)
        {
            var flatPatterns = FlatPatternFeatures(model);
            var items = SheetMetalItems(model);
            if (flatPatterns.Count < 2 && items.Count < 2) return "";
            var missing = items.Where(item => FlatPatternFor(model, flatPatterns, item.Bodies) == null)
                .Select(item => item.Feature.Name).ToList();
            return missing.Count == 0 ? "" : "No flat pattern was found for " + String.Join(", ", missing) +
                ", so " + (missing.Count == 1 ? "it" : "they") + " can't be exported as DXF or DWG.";
        }

        // The bodies of a multibody part: one per cut-list item, or, when the part has no cut list, one per solid body.
        private static List<BodyItem> ReadBodies(IModelDoc2 model, IPartDoc part, string configuration)
        {
            var list = new List<BodyItem>();
            foreach (var item in CutListItems(model, false))
            {
                ICustomPropertyManager manager = null;
                try { manager = item.Feature.CustomPropertyManager; } catch (COMException) { }
                var properties = ReadAll(manager);
                string material;
                properties.TryGetValue("Material", out material);
                list.Add(new BodyItem { Item = item.Feature.Name, Bodies = item.Bodies.Length, Sheet = SheetBodies(item.Bodies) > 0,
                    Material = material ?? "", Properties = properties });
            }
            if (list.Count > 0) return list;
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[] ?? new object[0];
            foreach (var body in bodies.OfType<IBody2>())
            {
                string material = "";
                try
                {
                    string database;
                    material = body.GetMaterialPropertyName(configuration, out database) ?? "";
                }
                catch (COMException) { }
                list.Add(new BodyItem { Item = body.Name ?? "", Bodies = 1, Sheet = body.IsSheetMetal(), Material = material });
            }
            return list;
        }

        private sealed class CutListItem
        {
            public IFeature Feature;
            public object[] Bodies;
        }

        // Cut-list items with sheet-metal bodies, in tree order.
        private static List<CutListItem> SheetMetalItems(IModelDoc2 model)
        {
            return CutListItems(model, true);
        }

        // Cut-list items that hold bodies (only sheet-metal ones when asked), in tree order. The cut list is updated
        // first if it has never been.
        private static List<CutListItem> CutListItems(IModelDoc2 model, bool sheetOnly)
        {
            var items = new List<CutListItem>();
            for (var root = model.FirstFeature() as IFeature; root != null; root = root.GetNextFeature() as IFeature)
            {
                if (root.GetTypeName2() != "SolidBodyFolder") continue;
                try
                {
                    var folder = root.GetSpecificFeature2() as IBodyFolder;
                    // Only a scan updates a cut list. During an export the part has just been flattened and folded
                    // (and rebuilt) for its flat patterns, and updating its cut list then is a large change made
                    // in the middle of SolidWorks' exports; the items the scan found are used as they are.
                    if (Exporting && folder != null && folder.GetAutomaticCutList() && !HasPopulatedCutList(root))
                        ExportLog.Note("    the cut list needs updating; it's read as it is during an export");
                    else if (folder != null && folder.GetAutomaticCutList() && !HasPopulatedCutList(root))
                    {
                        // Updating the cut list changes the part; the scan says so when the part had no changes before.
                        bool unchanged = !model.GetSaveFlag();
                        folder.UpdateCutList();
                        if (unchanged && model.GetSaveFlag()) CutListsBuilt.Add(model.GetTitle());
                    }
                }
                catch (COMException) { }
                for (var item = root.GetFirstSubFeature() as IFeature; item != null; item = item.GetNextSubFeature() as IFeature)
                {
                    if (item.GetTypeName2() != "CutListFolder") continue;
                    var folder = item.GetSpecificFeature2() as IBodyFolder;
                    if (folder == null || folder.GetBodyCount() == 0) continue;
                    var bodies = folder.GetBodies() as object[];
                    if (bodies == null || bodies.Length == 0 || (sheetOnly && SheetBodies(bodies) == 0)) continue;
                    items.Add(new CutListItem { Feature = item, Bodies = bodies });
                }
            }
            return items;
        }

        // Whether an export is running (cut lists aren't updated then).
        private static bool Exporting;

        // Parts whose cut list was updated (and so changed) to read it, during the current scan, for its summary.
        private static readonly SortedSet<string> CutListsBuilt = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);

        private static bool HasPopulatedCutList(IFeature solidBodies)
        {
            for (var item = solidBodies.GetFirstSubFeature() as IFeature; item != null; item = item.GetNextSubFeature() as IFeature)
                if (item.GetTypeName2() == "CutListFolder" && ((IBodyFolder)item.GetSpecificFeature2()).GetBodyCount() > 0)
                    return true;
            return false;
        }
    }
}
