const invoke = window.__TAURI__.core.invoke;
// "#id" lookups are kept: those elements are part of the page and never replaced.
const byId = new Map();
const $ = selector => {
    if (!/^#[\w-]+$/.test(selector)) return document.querySelector(selector);
    let element = byId.get(selector);
    if (!element || !element.isConnected) {
        element = document.querySelector(selector);
        if (element) byId.set(selector, element);
    }
    return element;
};
const $$ = selector => [...document.querySelectorAll(selector)];

// ---------------------------------------------------------------------------------------------------------------
// State
// ---------------------------------------------------------------------------------------------------------------

let input;                    // everything the add-in sent when the window opened
let settings;                 // the settings as shown, saved or not
let savedSettings = "";       // the settings as last saved (JSON), to tell whether Save settings has anything to do
let scan = {document: "", documentTitle: "", documentFolder: "", documentKind: ""};
let documents = [];           // parts and assemblies open in SolidWorks: {key, title, kind}
let rows = [];                // what the scan found: one row per part or assembly and configuration, each multibody
                              // part followed by one row per body, and each model by its drawings
const checked = new Set();    // row keys to export
const rowFormats = new Map(); // row key -> the format keys chosen for that row; rows not here use their kind's defaults
let filter = "all";           // rows shown: all, assembly, part or sheet
let focusedKey = null;        // the row shown in the details pane
let busy = false;
let rescanNeeded = false;     // a scanning setting changed on the Settings page
let lastFolder = "";          // where the last export wrote, for Open folder
const previews = new Map();   // row key -> {image (PNG data URL or ""), and for bodies the mesh for the viewer}
const previewsAsked = new Set();
let results = new Map();      // lower-cased file path -> {status, file, message} from the last export
let planned = {outputs: [], errors: [], byRow: new Map()};
// Worked out once per scan, since the rows don't change between scans: each part's body rows, and each assembly's
// components (its parts and sub-assemblies at every level).
let bodyIndex = new Map();
let componentIndex = new Map();

// Settings a preset keeps: everything except the window's look.
const presetKeys = ["AssemblyFormats", "PartFormats", "SheetFormats", "BodyFormats", "NameTemplate", "FlatNameTemplate", "BodyNameTemplate", "OutputLocation", "OutputFolder", "Subfolder",
    "FolderPerFormat", "FlatGrouping", "Conflict", "StepAP", "DxfVersion", "FlatOptions", "UncheckToolbox", "UncheckExcluded",
    "IncludeSubassemblies", "AllConfigurations", "OpenFolder", "DrawingFormats", "DrawingNameTemplate", "FindOtherDrawings", "LabelCombined", "BendStyling", "BendLayer", "BendColor", "BendLinetype", "BendLineweight",
    "BendNotes", "BendNoteHeight", "BendNoteFormat", "ExportReport", "ExportZip", "FormatOptions", "FormatFolders", "PlateFlats", "LibraryFolders"];

// ---------------------------------------------------------------------------------------------------------------
// File names
// ---------------------------------------------------------------------------------------------------------------

const invalidCharacters = /[<>:"/\\|?*\u0000-\u001f]/g;
const commonFields = ["name", "config", "qty", "material", "description", "rev", "date"];
const flatFields = ["item", "thickness", "length", "width"];

// A value as it may appear in a file name: Windows' forbidden characters become "_".
function cleanValue(value) {
    return String(value ?? "").replace(invalidCharacters, "_").replace(/\s+/g, " ").trim();
}

function property(map, name) {
    if (!map) return "";
    const wanted = name.trim().toLowerCase();
    const key = Object.keys(map).find(candidate => candidate.toLowerCase() === wanted);
    return key === undefined ? "" : String(map[key] ?? "");
}

// How many of the scanned assembly are being built (the Build field); every quantity is multiplied by it.
let buildQuantity = 1;
const built = quantity => (Number(quantity) || 1) * buildQuantity;

// Today's date as 2026-11-22, for {date}.
function today() {
    const now = new Date();
    return now.getFullYear() + "-" + String(now.getMonth() + 1).padStart(2, "0") + "-" + String(now.getDate()).padStart(2, "0");
}

// The revision: the Revision property (or Rev), from the most specific place that has it.
function revision(...maps) {
    for (const map of maps) {
        const value = property(map, "Revision") || property(map, "Rev");
        if (value) return value;
    }
    return "";
}

// The values a template can use for a row, a body row, or one of a part's flat patterns. A drawing has its own
// name and its model's configuration, quantity, material and Description.
function fieldValues(row, flat) {
    if (row.kind === "drawing") {
        const model = row.model;
        return {name: row.name, config: model?.configuration ?? "", qty: String(built(model?.quantity ?? 1)), material: model?.material ?? "",
            description: property(model?.properties, "Description"), rev: revision(row.properties, model?.properties), date: today()};
    }
    if (row.kind === "body") {
        const own = row.properties;
        return {
            name: row.name, config: row.configuration, qty: String(built(row.quantity)), material: row.material ?? "", item: row.item,
            rev: revision(own, row.parent.properties), date: today(),
            description: property(own, "Description") || property(row.parent.properties, "Description"),
            thickness: property(own, "Sheet Metal Thickness") || property(own, "Thickness"),
            length: property(own, "Length") || property(own, "Bounding Box Length"),
            width: property(own, "Width") || property(own, "Bounding Box Width")
        };
    }
    const values = {
        name: row.name, config: row.configuration, qty: String(built(row.quantity ?? 1)), material: row.material ?? "",
        description: property(row.properties, "Description"), rev: revision(row.properties), date: today()
    };
    if (flat) {
        values.item = (row.flats?.length ?? 0) > 1 ? flat.item : "";
        values.thickness = property(flat.properties, "Sheet Metal Thickness") || property(flat.properties, "Thickness");
        values.length = property(flat.properties, "Bounding Box Length");
        values.width = property(flat.properties, "Bounding Box Width");
        values.material = property(flat.properties, "Material") || values.material;
        values.description = property(flat.properties, "Description") || values.description;
        values.qty = String(built((flat.bodies || 1) * (row.quantity ?? 1)));
        values.rev = revision(flat.properties, row.properties);
    }
    return values;
}

// The fields in a template this kind of file doesn't have, for the error message. `kind` is "model", "body" or
// "flat"; bodies and flat patterns have the cut-list fields too.
function unknownFields(template, kind) {
    const allowed = kind === "model" ? commonFields : [...commonFields, ...flatFields];
    return [...String(template ?? "").matchAll(/\{([^{}]*)\}/g)].map(match => match[1].trim())
        .filter(field => !/^prop:.+/i.test(field) && !allowed.includes(field.toLowerCase()));
}

// Fills in a template. A blank field is left out together with the spaces, hyphens, underscores and dots typed
// before it (or after it, at the start), so "{name}_{item}" is just "Bracket" when there's no item.
function renderName(template, row, flat) {
    const values = fieldValues(row, flat);
    const text = String(template ?? "");
    const parts = [];
    let last = 0;
    for (const match of text.matchAll(/\{([^{}]*)\}/g)) {
        parts.push({literal: text.slice(last, match.index)});
        const field = match[1].trim();
        let value;
        if (/^prop:/i.test(field)) {
            const name = field.slice(5);
            value = property(flat?.properties, name) || property(row.properties, name) || property(row.parent?.properties, name) ||
                property(row.model?.properties, name);
        } else value = values[field.toLowerCase()];
        parts.push({value: cleanValue(value)});
        last = match.index + match[0].length;
    }
    parts.push({literal: text.slice(last)});
    const separators = /[ _\-.]+$/;
    parts.forEach((part, index) => {
        if (part.value !== "") return;
        const before = parts.slice(0, index - 1).some(earlier => (earlier.literal ?? earlier.value) !== "");
        if (before) parts[index - 1].literal = parts[index - 1].literal.replace(separators, "");
        else if (parts[index + 1]) parts[index + 1].literal = parts[index + 1].literal.replace(/^[ _\-.]+/, "");
    });
    const name = parts.map(part => part.literal ?? part.value).join("")
        .replace(invalidCharacters, "_").replace(/\s+/g, " ").replace(/[ .]+$/, "").trim();
    return name || cleanValue(row.name) || "Untitled";
}

// ---------------------------------------------------------------------------------------------------------------
// Folders and the list of files to write
// ---------------------------------------------------------------------------------------------------------------

function joinPath(...parts) {
    const pieces = parts.map(part => String(part ?? "").trim()).filter(Boolean);
    return pieces.map((piece, index) => index === 0 ? piece.replace(/[\\/]+$/, "") : piece.replace(/^[\\/]+|[\\/]+$/g, ""))
        .filter(Boolean).join("\\") + (pieces.length === 1 && /^[A-Za-z]:$/.test(pieces[0]) ? "\\" : "");
}

// A subfolder typed by the user: "\" separates folders, and each folder name is cleaned like a file name.
function cleanSubfolder(text) {
    return String(text ?? "").split(/[\\/]+/).map(cleanValue).map(part => part.replace(/[ .]+$/, ""))
        .filter(part => part && part !== "." && part !== "..").join("\\");
}

function isFullPath(path) {
    return /^[A-Za-z]:\\/.test(path) || /^\\\\[^\\]+\\[^\\]+/.test(path);
}

// The folder everything goes in (before format and flat-pattern folders), or an error.
function exportRoot() {
    let base;
    if (settings.OutputLocation === "custom") {
        base = String(settings.OutputFolder ?? "").trim();
        if (!base) return {error: "Choose the folder to export to under Save to."};
        if (!isFullPath(base)) return {error: "Use a full folder path under Save to, like C:\\Exports."};
    } else {
        base = scan.documentFolder;
        if (!base) return {error: scan.document ? scan.documentTitle + " hasn't been saved yet, so it has no folder. Save it, or choose a folder under Save to." : ""};
    }
    return {folder: joinPath(base, cleanSubfolder(settings.Subfolder))};
}

// The folder a format goes in when each format has its own: the name chosen in Settings, or the usual one. Keys are
// a 3D format's own ("step"), "flat:dxf" for flat patterns and "drawing:pdf" for drawings.
function formatFolder(key, usual) {
    const chosen = String(settings.FormatFolders?.[key] ?? "").replace(invalidCharacters, "_").trim().replace(/[ .]+$/, "");
    return chosen && chosen !== "." && chosen !== ".." ? chosen : usual;
}

function flatFolder(row, flat) {
    if (settings.FlatGrouping === "none") return "";
    const values = fieldValues(row, flat);
    const thickness = cleanValue(values.thickness) || "Unknown thickness";
    if (settings.FlatGrouping === "thickness") return thickness;
    return [cleanValue(values.material) || "No material", thickness].join(" ");
}

// ---------------------------------------------------------------------------------------------------------------
// Formats per row
// ---------------------------------------------------------------------------------------------------------------

// The four kinds of row with their own default formats (Settings), and the setting that holds each.
const kinds = [
    {key: "assembly", name: "Assemblies", setting: "AssemblyFormats", flats: false},
    {key: "part", name: "Parts", setting: "PartFormats", flats: false},
    {key: "sheet", name: "Sheet-metal parts", setting: "SheetFormats", flats: true},
    {key: "body", name: "Bodies", setting: "BodyFormats", flats: true}
];
const shortNames = {x_t: "x_t", x_b: "x_b", sat: "SAT", wrl: "VRML", "3dxml": "3D XML", dxfall: "DXF (1 file)", dwgall: "DWG (1 file)", drw: "Drawing", drwall: "Drawing (1 file)"};
const shortName = key => shortNames[key] ?? [...input.formats, ...input.flatFormats, ...input.drawingFormats].find(format => format.key === key)?.name ?? key;
// Drawings have formats of their own (PDF, DXF, DWG, eDrawings), so their defaults are set apart from the table.
const drawingKind = {key: "drawing", name: "Drawings", setting: "DrawingFormats"};
const kindFor = key => kinds.find(kind => kind.key === key) ?? drawingKind;
const splitKeys = text => String(text ?? "").split(",").map(key => key.trim()).filter(Boolean);

function kindOf(row) {
    if (row.kind === "assembly" || row.kind === "body" || row.kind === "drawing") return row.kind;
    return row.flats?.length ? "sheet" : "part";
}

// Whether the row has a flat pattern to write: a sheet-metal part, or a sheet-metal body of one. A plate (a flat body
// of one thickness that isn't sheet metal) has one too when Settings asks for plates: the outline of its face.
function hasFlat(row) {
    if (row.kind === "body") return (row.sheet || row.plate) && Boolean(row.parent.flats?.some(flat => flat.item === row.item));
    return row.kind === "part" && (row.flats?.length ?? 0) > 0;
}

// Whether every flat pattern the row has is a plate's.
function onlyPlates(row) {
    if (row.kind === "body") return Boolean(row.plate);
    return (row.flats?.length ?? 0) > 0 && row.flats.every(flat => flat.plate);
}

// Whether the row can have all its flat patterns in one file: a part with more than one.
function canCombine(row) {
    return row.kind === "part" && (row.flats?.length ?? 0) > 1;
}

// A part with more than one body is listed with its bodies under it. Its own formats are whole-part files (one
// STEP of the part, one DXF or DWG of all its flat patterns); one file per body comes from its body rows.
function multibody(row) {
    return row.kind === "part" && (bodyIndex.get(row)?.length ?? 0) > 0;
}

// An assembly's sheet-metal parts, at every level, that it can export flat patterns of (Toolbox and excluded parts
// only when Settings starts them checked).
function sheetComponents(row) {
    return componentsOf(row).filter(member => member.kind === "part" && (member.flats?.length ?? 0) > 0 && defaultChecked(member));
}

// Formats an assembly can have for all its sheet-metal parts in one file: DXF only (SolidWorks lays out a DWG
// only within one part).
const assemblyCombined = format => format.combined && format.base === "dxf";

// The format keys a row can be exported in, in the order they're listed.
function formatsFor(row) {
    if (row.kind === "drawing") return input.drawingFormats.map(format => format.key);
    if (row.kind === "assembly")
        return [...input.formats.map(format => format.key),
            ...(sheetComponents(row).length ? input.flatFormats.filter(assemblyCombined).map(format => format.key) : [])];
    const flats = !hasFlat(row) ? [] : multibody(row) ? input.flatFormats.filter(format => format.combined && canCombine(row))
        : input.flatFormats.filter(format => !format.combined || canCombine(row));
    return [...input.formats.map(format => format.key), ...flats.map(format => format.key)];
}

// The single-file flat format a combined one is made of (DXF for "DXF, all in one").
function flatBase(format) {
    return input.flatFormats.find(candidate => !candidate.combined && candidate.key === format.base) ?? format;
}

// An assembly's sheet-metal parts' flat patterns as one: what they share, "Mixed" where they differ, and every piece.
function assemblyFlat(parts) {
    const flats = parts.flatMap(part => (part.flats ?? []).map(flat => ({...flat, properties: {Material: part.material, ...flat.properties},
        bodies: (flat.bodies || 1) * (part.quantity ?? 1)})));
    return combinedFlat({flats});
}

// A part's flat patterns as one, for naming and filing its combined file: what they share, "Mixed" where they differ.
function combinedFlat(row) {
    const flats = row.flats ?? [];
    const properties = {};
    for (const [name, value] of Object.entries(flats[0]?.properties ?? {}))
        if (flats.every(flat => property(flat.properties, name) === value)) properties[name] = value;
    for (const name of ["Sheet Metal Thickness", "Thickness", "Material"])
        if (!(name in properties) && flats.some(flat => property(flat.properties, name))) properties[name] = "Mixed";
    return {item: "", bodies: flats.reduce((sum, flat) => sum + (flat.bodies || 1), 0), properties};
}

// The formats a row will be exported in: its own choice, or its kind's defaults.
function formatsOf(row) {
    const chosen = rowFormats.get(row.key) ?? splitKeys(settings[kindFor(kindOf(row)).setting]);
    return formatsFor(row).filter(key => chosen.includes(key));
}

function setRowFormats(row, keys) {
    rowFormats.set(row.key, formatsFor(row).filter(key => keys.includes(key)));
}

// A multibody part's bodies are grouped with it, and an assembly's components (its parts and sub-assemblies, at
// every level) with it. "Each body" or "Each component" for a format puts that format on every member that can have
// it (flat patterns only on sheet-metal bodies; 3D formats only for assemblies) and checks them; turning it off takes
// it off again and unchecks the members left with nothing to export. Checking or unchecking a part does the same to
// its bodies; an assembly's checkbox is its own.
function bodiesOf(row) {
    return row.kind === "part" ? bodyIndex.get(row) ?? [] : [];
}

// Whether a model row is inside the assembly, at any level, by the assemblies each row is directly in.
function isInside(row, assembly) {
    const seen = new Set();
    const walk = keys => (keys ?? []).some(key => {
        if (key === assembly.key) return true;
        if (seen.has(key)) return false;
        seen.add(key);
        return walk(rowByKey.get(key)?.within);
    });
    return walk(row.within);
}

function componentsOf(row) {
    if (row.kind !== "assembly") return [];
    let list = componentIndex.get(row);
    if (!list) {
        list = rows.filter(other => (other.kind === "part" || other.kind === "assembly") && other !== row && isInside(other, row));
        componentIndex.set(row, list);
    }
    return list;
}

// The per-scan indexes, after the rows are replaced.
let rowByKey = new Map();
function indexRows() {
    rowByKey = new Map(rows.map(row => [row.key, row]));
    bodyIndex = new Map();
    for (const row of rows) if (row.kind === "body") {
        if (!bodyIndex.has(row.parent)) bodyIndex.set(row.parent, []);
        bodyIndex.get(row.parent).push(row);
    }
    componentIndex = new Map();
    rowCache = new Map();
}

function membersOf(row) {
    return row.kind === "assembly" ? componentsOf(row) : bodiesOf(row);
}

// Rows whose checklist has Each and One file columns: multibody parts and assemblies with components.
function grouped(row) {
    return multibody(row) || componentsOf(row).length > 0;
}

const isFlatKey = key => input.flatFormats.some(format => !format.combined && format.key === key);

// The members Each changes for a format. Toolbox and excluded components are left alone when Settings starts them
// unchecked, so "Each component" doesn't pull in the hardware. For an assembly's flat patterns, that's its
// sheet-metal parts (a multibody one through its sheet-metal bodies).
function ableMembers(row, key) {
    if (row.kind === "assembly" && isFlatKey(key)) return sheetComponents(row);
    return membersOf(row).filter(member => formatsFor(member).includes(key) && (member.kind === "body" || defaultChecked(member)));
}

// Whether a member has a format, for Each: a multibody part has a flat format when all its sheet-metal bodies do.
function memberHas(member, key) {
    if (!checked.has(member.key)) return false;
    if (multibody(member) && isFlatKey(key)) {
        const state = eachState(member, key);
        return Boolean(state) && state.on === state.of;
    }
    return formatsOf(member).includes(key);
}

// For a format, how many of the row's members that can have it are exported in it: {on, of}; null when none can.
function eachState(row, key) {
    const able = ableMembers(row, key);
    if (!able.length) return null;
    return {on: able.filter(member => memberHas(member, key)).length, of: able.length};
}

function setEach(row, key, on) {
    for (const member of ableMembers(row, key)) {
        if (multibody(member) && isFlatKey(key)) {
            // Through its sheet-metal bodies; the part is checked with them, and unchecked when nothing's left.
            setEach(member, key, on);
            if (on) checked.add(member.key);
            else if (formatsOf(member).length === 0 && !bodiesOf(member).some(body => checked.has(body.key))) checked.delete(member.key);
            continue;
        }
        const keys = new Set(formatsOf(member));
        if (on) keys.add(key); else keys.delete(key);
        setRowFormats(member, [...keys]);
        if (on) checked.add(member.key);
        else if (formatsOf(member).length === 0) checked.delete(member.key);
    }
}

// The formats Each can set: 3D and flat patterns for a part's bodies, 3D for an assembly's components.
function eachFormats(row) {
    const flats = input.flatFormats.filter(format => !format.combined);
    if (row.kind !== "assembly") return [...input.formats, ...flats];
    return sheetComponents(row).length ? [...input.formats, ...flats] : input.formats;
}

// The format keys a row's members are exported in, all or some of them.
function eachKeys(row) {
    return eachFormats(row).map(format => format.key).filter(key => (eachState(row, key)?.on ?? 0) > 0);
}

// A part's bodies follow its checkbox: checked with it when they have something to export, unchecked with it.
function checkBodies(part, on) {
    for (const body of bodiesOf(part)) {
        if (on && formatsOf(body).length) checked.add(body.key); else checked.delete(body.key);
    }
}

// What a row's Formats button says. A multibody part adds what its bodies are exported in, an assembly what its
// components are.
function formatsText(row) {
    const own = formatsOf(row).map(shortName);
    const each = grouped(row) ? eachKeys(row).map(shortName) : [];
    const parts = [];
    if (own.length || !each.length) parts.push(own.length ? own.join(", ") : "None");
    if (each.length) parts.push((row.kind === "assembly" ? "components: " : "bodies: ") + each.join(", "));
    return parts.join(" \u00B7 ");
}

// Every file the export would write, in order, with names made unique, and anything stopping the export.
function plan() {
    const errors = [];
    const outputs = [];
    const badModel = unknownFields(settings.NameTemplate, "model");
    const badBody = unknownFields(settings.BodyNameTemplate, "body");
    const badFlat = unknownFields(settings.FlatNameTemplate, "flat");
    const fields = list => list.map(field => "{" + field + "}").join(" ");
    if (badModel.length) errors.push("Part and assembly names: " + fields(badModel) +
        (badModel.every(field => flatFields.includes(field.toLowerCase())) ? " can only be used in body and flat-pattern names." : " isn't a field."));
    const badDrawing = unknownFields(settings.DrawingNameTemplate, "model");
    if (badDrawing.length && rows.some(row => row.kind === "drawing" && checked.has(row.key)))
        errors.push("Drawing names: " + fields(badDrawing) + " isn't a field.");
    if (badBody.length && rows.some(row => row.kind === "body" && checked.has(row.key)))
        errors.push("Body names: " + fields(badBody) + " isn't a field.");
    if (badFlat.length && rows.some(row => checked.has(row.key) && hasFlat(row) && formatsOf(row).some(key => input.flatFormats.some(format => format.key === key))))
        errors.push("Flat-pattern names: " + fields(badFlat) + " isn't a field.");
    const root = exportRoot();
    if (root.error) errors.push(root.error);
    const folder = root.folder ?? "";
    // A flat pattern of `part` in `format`, shown on `row` (the part, or the sheet-metal body it belongs to).
    const flatOutput = (row, part, flat, format) => ({row, rowKey: part.key, kind: "flat", format: format.key, item: flat.item, flat,
        label: format.name, folder: joinPath(folder, settings.FolderPerFormat ? formatFolder("flat:" + format.key, format.folder ?? format.name) : "", flatFolder(part, flat)),
        name: renderName(settings.FlatNameTemplate, part, flat), extension: format.extension});
    for (const row of rows) {
        if (!checked.has(row.key)) continue;
        const chosen = formatsOf(row);
        const formats = input.formats.filter(format => chosen.includes(format.key));
        const flatFormats = input.flatFormats.filter(format => chosen.includes(format.key));
        if (row.kind === "drawing") {
            // Drawing DXF and DWG files have folders of their own, apart from flat patterns.
            for (const format of input.drawingFormats.filter(candidate => chosen.includes(candidate.key))) {
                outputs.push({row, rowKey: row.key, kind: "drawing", format: format.key, item: "", label: format.name,
                    folder: joinPath(folder, settings.FolderPerFormat ? formatFolder("drawing:" + format.key, format.folder) : ""),
                    name: renderName(settings.DrawingNameTemplate, row), extension: format.extension});
            }
            continue;
        }
        if (row.kind === "body") {
            // A body is exported from its part, in the part formats. A sheet-metal body's flat pattern is left to its
            // part when the part is checked for the same flat format, so it isn't written twice.
            for (const format of formats) {
                outputs.push({row, rowKey: row.parent.key, kind: "body", format: format.key, item: row.item, label: format.name,
                    folder: joinPath(folder, settings.FolderPerFormat ? formatFolder(format.key, format.folder) : ""),
                    name: renderName(settings.BodyNameTemplate, row), extension: format.part});
            }
            const flat = row.parent.flats?.find(candidate => candidate.item === row.item);
            for (const format of flatFormats.filter(candidate => !candidate.combined)) {
                if (!flat || (checked.has(row.parent.key) && formatsOf(row.parent).includes(format.key))) continue;
                outputs.push(flatOutput(row, row.parent, flat, format));
            }
            continue;
        }
        for (const format of formats) {
            outputs.push({row, rowKey: row.key, kind: "model", format: format.key, item: "", label: format.name,
                folder: joinPath(folder, settings.FolderPerFormat ? formatFolder(format.key, format.folder) : ""),
                name: renderName(settings.NameTemplate, row), extension: row.kind === "assembly" ? format.assembly : format.part});
        }
        if (row.kind === "assembly") {
            // Every sheet-metal part's flat patterns in one DXF: the parts go to the add-in, one row key per line.
            for (const format of flatFormats.filter(assemblyCombined)) {
                const parts = sheetComponents(row);
                if (!parts.length) continue;
                const all = assemblyFlat(parts);
                outputs.push({row, rowKey: row.key, kind: "asmflats", format: format.base, item: parts.map(part => part.key).join("\n"), flat: all,
                    label: format.name, folder: joinPath(folder, settings.FolderPerFormat ? formatFolder("flat:" + format.base, flatBase(format).folder ?? format.base.toUpperCase()) : "", flatFolder(row, all)),
                    name: renderName(settings.FlatNameTemplate, {...row, quantity: 1}, all), extension: format.extension});
            }
        }
        if (row.kind === "part") {
            for (const format of flatFormats) {
                if (!format.combined) { for (const flat of row.flats ?? []) outputs.push(flatOutput(row, row, flat, format)); continue; }
                // Every flat pattern in one file: a DXF laid out by the add-in, a DWG by SolidWorks.
                const all = combinedFlat(row);
                outputs.push({row, rowKey: row.key, kind: "flats", format: format.base, item: "", flat: all, label: format.name,
                    folder: joinPath(folder, settings.FolderPerFormat ? formatFolder("flat:" + format.base, flatBase(format).folder ?? format.base.toUpperCase()) : "", flatFolder(row, all)),
                    name: renderName(settings.FlatNameTemplate, row, all), extension: format.extension});
            }
        }
    }
    // Files that would share a name: when they're of different configurations, each gets its configuration added
    // (Leg_Long and Leg_Short, not Leg and Leg_Short); anything still the same gets a number.
    const pathOf = (output, name) => joinPath(output.folder, name + output.extension).toLowerCase();
    const sharing = new Map();
    for (const output of outputs) {
        const key = pathOf(output, output.name);
        if (!sharing.has(key)) sharing.set(key, []);
        sharing.get(key).push(output);
    }
    for (const group of sharing.values()) {
        if (group.length < 2 || new Set(group.map(output => output.row.configuration ?? "")).size < 2) continue;
        for (const output of group) if (output.row.configuration) output.name = output.name + "_" + cleanValue(output.row.configuration);
    }
    const used = new Set();
    for (const output of outputs) {
        const path = name => joinPath(output.folder, name + output.extension);
        let name = output.name;
        for (let number = 2; used.has(path(name).toLowerCase()); number++) name = output.name + " (" + number + ")";
        output.name = name;
        output.file = path(name);
        used.add(output.file.toLowerCase());
    }
    const byRow = new Map();
    for (const output of outputs) {
        if (!byRow.has(output.row)) byRow.set(output.row, []);
        byRow.get(output.row).push(output);
    }
    return {outputs, errors, byRow};
}

// ---------------------------------------------------------------------------------------------------------------
// The table
// ---------------------------------------------------------------------------------------------------------------

const filterKeys = ["all", "assembly", "part", "body", "sheet", "plate", "drawing"];
const filterLabels = {all: "All", assembly: "Assemblies", part: "Parts", body: "Bodies", sheet: "Sheet metal", plate: "Plates", drawing: "Drawings"};
const filterIcons = {all: "all.svg", assembly: "assembly.svg", part: "part.svg", body: "body.svg", sheet: "sheet-metal.svg", plate: "part.svg", drawing: "drawing.svg"};

function matchesFilter(row, key) {
    if (key === "assembly") return row.kind === "assembly";
    if (key === "part") return row.kind === "part";
    if (key === "body") return row.kind === "body";
    if (key === "drawing") return row.kind === "drawing";
    // Sheet metal is sheet metal only; plates given a flat pattern (Settings) are under Plates.
    if (key === "sheet") return row.kind === "body" ? Boolean(row.sheet) : row.kind === "part" && (row.flats ?? []).some(flat => !flat.plate);
    if (key === "plate") return row.kind === "body" ? Boolean(row.plate) : row.kind === "part" && (row.flats ?? []).some(flat => flat.plate);
    return true;
}

function outputsFor(row) {
    return planned.byRow?.get(row) ?? [];
}

function visibleRows() {
    const words = $("#search").value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const checkedOnly = $("#checked-only").checked;
    return rows.filter(row => {
        if (!matchesFilter(row, filter)) return false;
        if (checkedOnly && !checked.has(row.key)) return false;
        if (!words.length) return true;
        const text = [row.title, row.name, row.item, row.configuration, row.path, row.material,
            ...outputsFor(row).map(output => output.name + output.extension)].join(" ").toLowerCase();
        return words.every(word => text.includes(word));
    });
}

function icon(name, className = "category-icon colored") {
    const image = document.createElement("img");
    image.src = "icons/" + name;
    image.alt = "";
    image.className = className;
    return image;
}

function tag(text, className = "", iconName = "") {
    const element = document.createElement("span");
    element.className = "tag " + className;
    if (iconName) element.append(icon(iconName));
    element.append(text);
    return element;
}

function kindTag(row) {
    if (row.kind === "drawing") return tag("Drawing", "", "drawing.svg");
    if (row.kind === "body") return row.sheet ? tag("Sheet-metal body", "", "sheet-metal.svg") : row.plate ? tag("Plate body", "", "body.svg") : tag("Body", "", "body.svg");
    if (row.kind === "assembly") return tag(row.top ? "Assembly" : "Sub-assembly", "", "assembly.svg");
    if (row.flats?.length) return onlyPlates(row) ? tag("Plate", "", "part.svg") : tag("Sheet metal", "", "sheet-metal.svg");
    return tag("Part", "", "part.svg");
}

function resultSummary(row) {
    const counts = {ok: 0, failed: 0, skipped: 0, canceled: 0};
    let any = false;
    for (const output of outputsFor(row)) {
        const result = results.get(output.file.toLowerCase());
        if (!result) continue;
        any = true;
        counts[result.status] = (counts[result.status] ?? 0) + 1;
    }
    if (!any) return null;
    const element = document.createElement("span");
    if (counts.failed) { element.className = "result failed"; element.textContent = "\u2717 " + counts.failed + " failed"; }
    else if (counts.ok) { element.className = "result ok"; element.textContent = "\u2713 " + counts.ok + " exported"; }
    else if (counts.skipped) { element.className = "result skipped"; element.textContent = counts.skipped + " skipped"; }
    else { element.className = "result canceled"; element.textContent = "Not exported"; }
    return element;
}

// Everything a row's line in the table shows, as text: when it's the same as last time, the line is kept as it was.
// Only lines that changed are built again, so a click in a big assembly doesn't redraw every row.
let rowCache = new Map();     // row -> {signature, tr}
let shownRows = [];
function rowSignature(row) {
    const files = outputsFor(row);
    return JSON.stringify([checked.has(row.key), formatsText(row), rowFormats.has(row.key), buildQuantity,
        files.slice(0, 3).map(output => output.name + output.extension), files.length,
        files.map(output => results.get(output.file.toLowerCase())?.status ?? "")]);
}

function rowElement(row) {
    const signature = rowSignature(row);
    const cached = rowCache.get(row);
    if (cached && cached.signature === signature) return cached.tr;
    const tr = buildRow(row);
    rowCache.set(row, {signature, tr});
    return tr;
}

function buildRow(row) {
    const tr = document.createElement("tr");
    tr.dataset.key = row.key;
    tr.classList.toggle("unchecked", !checked.has(row.key));

    const select = document.createElement("td");
    const box = document.createElement("input");
    box.type = "checkbox";
    box.checked = checked.has(row.key);
    box.setAttribute("aria-label", "Export " + row.title);
    box.addEventListener("click", event => event.stopPropagation());
    box.addEventListener("change", () => {
        if (box.checked) checked.add(row.key); else checked.delete(row.key);
        if (multibody(row)) checkBodies(row, box.checked);
        update();
    });
    select.append(box);

    const name = document.createElement("td");
    const title = document.createElement("span");
    title.className = "item-name";
    title.textContent = row.kind === "body" ? row.item : row.name;
    title.title = row.path || row.title;
    name.append(title);
    if (row.kind === "body" || row.kind === "drawing") {
        // Bodies sit under their part and drawings under their model, indented, with it named underneath.
        tr.classList.add(row.kind === "body" ? "body-row" : "drawing-row");
        const parent = document.createElement("span");
        parent.className = "parent-name";
        parent.textContent = row.kind === "body" ? "in " + row.parent.name : "of " + row.modelNames.join(", ");
        name.append(parent);
    }

    const kind = document.createElement("td");
    kind.append(kindTag(row));
    const configuration = document.createElement("td");
    configuration.textContent = row.configuration;
    const quantity = document.createElement("td");
    quantity.className = "numeric";
    quantity.textContent = row.kind === "drawing" ? "" : built(row.quantity);

    const formatsCell = document.createElement("td");
    const button = document.createElement("button");
    button.type = "button";
    button.className = "format-button";
    button.dataset.key = row.key;
    const chosen = formatsOf(row);
    button.textContent = formatsText(row);
    button.classList.toggle("none", button.textContent === "None");
    button.classList.toggle("custom", rowFormats.has(row.key));
    button.title = "Formats to export " + (row.kind === "body" ? row.item : row.name) + " in" +
        (rowFormats.has(row.key) ? " (chosen for this row)" : " (the defaults for " + kindFor(kindOf(row)).name.toLowerCase() + ")");
    button.setAttribute("aria-haspopup", "dialog");
    button.addEventListener("click", event => { event.stopPropagation(); openFormatMenu(row, button); });
    formatsCell.append(button);

    const files = document.createElement("td");
    const list = outputsFor(row);
    for (const output of list.slice(0, 3)) {
        const line = document.createElement("span");
        line.className = "row-files";
        line.textContent = output.name + output.extension;
        files.append(line);
    }
    if (list.length > 3) {
        const more = document.createElement("span");
        more.className = "row-files more";
        more.textContent = "and " + (list.length - 3) + " more";
        files.append(more);
    }

    const notes = document.createElement("td");
    if (row.toolbox) notes.append(tag("Toolbox", "toolbox"));
    else if (row.purchased) notes.append(tag("Purchased", "toolbox"));
    if (row.excluded) notes.append(tag("Not in BOM", "excluded"));
    if (row.isVirtual) notes.append(tag("Virtual", "virtual"));
    if (row.problem) {
        const flag = document.createElement("span");
        flag.className = "flag warning";
        flag.title = row.problem;
        flag.append(icon("warning.svg", ""));
        notes.append(flag);
    }
    const result = resultSummary(row);
    if (result) notes.append(result);

    tr.append(select, name, kind, configuration, quantity, formatsCell, files, notes);
    tr.addEventListener("click", () => focusRow(row.key));
    return tr;
    return tr;
}

function renderRows() {
    const body = $("#rows");
    const shown = visibleRows();
    const elements = shown.map(rowElement);
    const sameRows = shown.length === shownRows.length && shown.every((row, index) => row === shownRows[index]);
    if (sameRows && body.children.length === elements.length) {
        // The same rows in the same order: swap in only the lines that were built again.
        elements.forEach((tr, index) => { if (body.children[index] !== tr) body.children[index].replaceWith(tr); });
    } else body.replaceChildren(...elements);
    shownRows = shown;
    for (const tr of elements) tr.classList.toggle("focused", tr.dataset.key === focusedKey);

    const empty = $("#empty-note");
    empty.hidden = shown.length > 0;
    empty.textContent = rows.length ? "Nothing matches the filters." : emptyText();

    // The heading's checkbox counts the rows Select all would check (not bodies with nothing to export).
    const checkable = shown.filter(row => row.kind !== "body" || formatsOf(row).length > 0 || checked.has(row.key));
    const shownChecked = checkable.filter(row => checked.has(row.key)).length;
    const all = $("#select-all");
    all.checked = checkable.length > 0 && shownChecked === checkable.length;
    all.indeterminate = shownChecked > 0 && shownChecked < checkable.length;
    all.disabled = checkable.length === 0;
    const checkedRows = rows.filter(row => checked.has(row.key)).length;
    $("#selection-count").textContent = rows.length ? checkedRows + " of " + rows.length + " checked" : "";
}

// The Formats checklist for one row, under its Formats button.
let menuRow = null;
function openFormatMenu(row, anchor) {
    menuRow = row;
    const menu = $("#format-menu");
    $("#format-menu-title").textContent = (row.kind === "body" ? row.item + " in " + row.parent.name : row.kind === "drawing" ? row.title : row.name) +
        (row.configurations > 1 ? " [" + row.configuration + "]" : "");
    renderFormatMenu();
    menu.hidden = false;
    // Below the button, kept inside the window.
    const box = anchor.getBoundingClientRect();
    const width = menu.offsetWidth || 240, height = menu.offsetHeight || 200;
    menu.style.left = Math.max(4, Math.min(box.left, window.innerWidth - width - 4)) + "px";
    menu.style.top = (box.bottom + height + 4 > window.innerHeight ? Math.max(4, box.top - height - 2) : box.bottom + 2) + "px";
    menu.querySelector("input")?.focus();
}

function renderFormatMenu() {
    const row = menuRow;
    if (!row) return;
    const chosen = formatsOf(row);
    const box = (format, extension) => {
        const label = document.createElement("label");
        label.className = "check";
        label.title = extension;
        const input_ = document.createElement("input");
        input_.type = "checkbox";
        input_.dataset.format = format.key;
        input_.checked = chosen.includes(format.key);
        input_.addEventListener("change", () => {
            const keys = new Set(formatsOf(row));
            if (input_.checked) keys.add(format.key); else keys.delete(format.key);
            setRowFormats(row, [...keys]);
            update();
            renderFormatMenu();
        });
        label.append(input_, format.name);
        return label;
    };
    const grid = grouped(row);
    $("#format-menu").classList.toggle("grouped", grid);
    $("#format-menu-note").hidden = !grid;
    if (grid) { renderGroupedMenu(row); return; }
    const drawing = row.kind === "drawing";
    $("#format-menu-models").classList.remove("format-grid");
    $("#format-menu-flats").classList.remove("format-grid");
    $("#format-menu-models-heading").textContent = drawing ? "Drawing" : "3D";
    $("#format-menu-models").replaceChildren(...(drawing ? input.drawingFormats.map(format => box(format, format.extension))
        : input.formats.map(format => box(format, row.kind === "assembly" ? format.assembly : format.part))));
    const flats = hasFlat(row);
    $("#format-menu-flats-heading").hidden = !flats;
    $("#format-menu-flats").hidden = !flats;
    $("#format-menu-flats").replaceChildren(...(flats ? input.flatFormats.filter(format => !format.combined || canCombine(row))
        .map(format => box(format, format.combined ? "Every flat pattern of the part in one " + format.extension + ", side by side" : format.extension)) : []));
    renderMenuButtons(row);
}

function renderMenuButtons(row) {
    const members = membersOf(row);
    $("#format-menu-defaults").disabled = !rowFormats.has(row.key) && !members.some(member => rowFormats.has(member.key));
    const others = rows.filter(other => other !== row && checked.has(other.key) && family(other) === family(row)).length;
    const copy = $("#format-menu-copy");
    copy.disabled = others === 0;
    copy.textContent = others ? "Copy to " + others + (others === 1 ? " checked row" : " checked rows") : "Copy to checked rows";
}

// A multibody part's checklist: for each format, "Each body" (one file per body, on its body rows) and "One file"
// (the whole part: one STEP of the part, or every flat pattern in one DXF or DWG). An assembly's: "Each component"
// (one file per part and sub-assembly in it, on their rows) and "One file" (the assembly).
function renderGroupedMenu(row) {
    const assembly = row.kind === "assembly";
    const headings = () => ["", assembly ? "Each component" : "Each body", "One file"].map(text => {
        const cell = document.createElement("span");
        cell.className = "format-grid-heading";
        cell.textContent = text;
        return cell;
    });
    const cell = (control, title) => {
        const span = document.createElement("span");
        span.className = "format-grid-cell";
        if (control) { control.title = title; span.append(control); }
        return span;
    };
    const eachBox = key => {
        const state = eachState(row, key);
        if (!state) return null;
        const box = document.createElement("input");
        box.type = "checkbox";
        box.dataset.each = key;
        box.checked = state.on === state.of;
        box.indeterminate = state.on > 0 && state.on < state.of;
        box.addEventListener("change", () => { setEach(row, key, box.checked); update(); renderFormatMenu(); });
        return box;
    };
    const ownBox = key => {
        if (!formatsFor(row).includes(key)) return null;
        const box = document.createElement("input");
        box.type = "checkbox";
        box.dataset.format = key;
        box.checked = formatsOf(row).includes(key);
        box.addEventListener("change", () => {
            const keys = new Set(formatsOf(row));
            if (box.checked) keys.add(key); else keys.delete(key);
            setRowFormats(row, [...keys]);
            update();
            renderFormatMenu();
        });
        return box;
    };
    const line = (name, each, own, eachTitle, ownTitle) => {
        const label = document.createElement("span");
        label.className = "format-grid-name";
        label.textContent = name;
        return [label, cell(each, eachTitle), cell(own, ownTitle)];
    };
    $("#format-menu-models-heading").textContent = "3D";
    $("#format-menu-models").replaceChildren(...headings(), ...input.formats.flatMap(format =>
        assembly ? line(format.name, eachBox(format.key), ownBox(format.key), "A file of each part and sub-assembly in it", "One " + format.assembly + " of the whole assembly")
            : line(format.name, eachBox(format.key), ownBox(format.key), "A " + format.part + " of each body", "One " + format.part + " of the whole part")));
    const flats = assembly ? sheetComponents(row).length > 0 : hasFlat(row);
    $("#format-menu-flats-heading").hidden = !flats;
    $("#format-menu-flats").hidden = !flats;
    $("#format-menu-flats").replaceChildren(...(flats ? [...headings(), ...input.flatFormats.filter(format => !format.combined)
        .flatMap(format => {
        const combined = input.flatFormats.find(candidate => candidate.combined && candidate.base === format.key);
        return assembly
            ? line(format.name, eachBox(format.key), combined ? ownBox(combined.key) : null,
                "A " + format.extension + " of each sheet-metal part's flat patterns", "Every sheet-metal part's flat patterns in one " + format.extension + ", labeled")
            : line(format.name, eachBox(format.key), combined ? ownBox(combined.key) : null,
                "A " + format.extension + " of each sheet-metal body's flat pattern", "Every flat pattern of the part in one " + format.extension);
    })] : []));
    $("#format-menu-models").classList.add("format-grid");
    $("#format-menu-flats").classList.add("format-grid");
    const members = membersOf(row).filter(member => member.kind === "body" || defaultChecked(member)).length;
    $("#format-menu-note").textContent = assembly
        ? "Each component: one file per part and sub-assembly; its " + members + (members === 1 ? " component is" : " components are") +
          " checked and given the format. One file: the whole assembly."
        : "Each body: one file per body; its " + members + (members === 1 ? " body is" : " bodies are") +
          " checked and given the format. One file: the whole part.";
    renderMenuButtons(row);
}

// Parts and assemblies, bodies, or drawings.
function family(row) {
    return row.kind === "drawing" || row.kind === "body" ? row.kind : "model";
}

function closeFormatMenu() {
    if ($("#format-menu").hidden) return;
    $("#format-menu").hidden = true;
    const key = menuRow?.key;
    menuRow = null;
    [...document.querySelectorAll(".format-button")].find(button => button.dataset.key === key)?.focus();
}

$("#format-menu-defaults").addEventListener("click", () => {
    if (!menuRow) return;
    rowFormats.delete(menuRow.key);
    for (const member of membersOf(menuRow)) rowFormats.delete(member.key);
    if (multibody(menuRow)) checkBodies(menuRow, checked.has(menuRow.key));
    // An assembly's components go back to how they start: checked unless Settings starts them unchecked.
    if (menuRow.kind === "assembly")
        for (const member of membersOf(menuRow)) if (defaultChecked(member)) checked.add(member.key); else checked.delete(member.key);
    update();
    renderFormatMenu();
});
// Every other checked row gets this row's formats, as far as they apply to it (flat patterns only where there are some).
$("#format-menu-copy").addEventListener("click", () => {
    if (!menuRow) return;
    const keys = formatsOf(menuRow);
    // Models, bodies and drawings mean different things by a format, so each copies only within its family.
    const targets = rows.filter(other => other !== menuRow && checked.has(other.key) && family(other) === family(menuRow));
    // From a multibody part, what its bodies are exported in comes along to the other multibody parts' bodies.
    const each = multibody(menuRow) ? eachKeys(menuRow) : null;
    for (const other of targets) {
        setRowFormats(other, keys);
        if (each && multibody(other))
            for (const key of [...input.formats, ...input.flatFormats.filter(format => !format.combined)].map(format => format.key))
                setEach(other, key, each.includes(key));
    }
    setHostStatus("Copied " + (keys.length ? keys.map(shortName).join(", ") : "no formats") + " to " + targets.length +
        (targets.length === 1 ? " checked row." : " checked rows."));
    update();
    renderFormatMenu();
});
$("#format-menu").addEventListener("click", event => event.stopPropagation());
$("#format-menu").addEventListener("keydown", event => { if (event.key === "Escape") { event.preventDefault(); closeFormatMenu(); } });
document.addEventListener("click", closeFormatMenu);
$(".table-scroll").addEventListener("scroll", () => { if (!$("#format-menu").hidden) closeFormatMenu(); });

function emptyText() {
    if (scan.document) return scan.documentTitle + " has nothing to export.";
    return documents.length ? "Choose a part or assembly from the list, or click Refresh to load the active one."
        : "No parts or assemblies are open. Open one in SolidWorks, then click Refresh.";
}

function renderFilters() {
    const container = $("#kind-filters");
    // Plates only when there are some (Settings > Flat patterns > Give plates a flat pattern too).
    const shown = filterKeys.filter(key => key !== "plate" || filter === key || rows.some(row => matchesFilter(row, key)));
    container.replaceChildren(...shown.map(key => {
        const button = document.createElement("button");
        button.type = "button";
        button.dataset.filter = key;
        button.setAttribute("aria-pressed", String(filter === key));
        button.append(icon(filterIcons[key]), filterLabels[key]);
        const count = document.createElement("span");
        count.className = "count";
        count.textContent = rows.filter(row => matchesFilter(row, key)).length;
        button.append(count);
        button.addEventListener("click", () => { filter = key; renderFilters(); renderRows(); });
        return button;
    }));
}

function focusRow(key) {
    focusedKey = key;
    for (const tr of $$("#rows tr")) tr.classList.toggle("focused", tr.dataset.key === key);
    renderDetails();
}

// ---------------------------------------------------------------------------------------------------------------
// The details pane
// ---------------------------------------------------------------------------------------------------------------

function fact(list, term, value) {
    if (value === "" || value == null) return;
    const dt = document.createElement("dt");
    dt.textContent = term;
    const dd = document.createElement("dd");
    dd.textContent = value;
    list.append(dt, dd);
}

function renderDetails() {
    const row = rows.find(candidate => candidate.key === focusedKey);
    $("#details-title").textContent = row ? row.title : "No row selected";
    const facts = $("#details-facts");
    facts.replaceChildren();
    $("#details-flats").hidden = true;
    $("#details-files").hidden = true;
    $("#details-problem").hidden = true;
    showPreview(row);
    if (!row) return;

    if (row.kind === "drawing") {
        fact(facts, "File", row.path);
        fact(facts, "Drawing of", row.modelNames.join(", "));
        fact(facts, "Description", fieldValues(row).description);
    } else if (row.kind === "body") {
        const values = fieldValues(row);
        fact(facts, "Part", row.parent.title);
        fact(facts, "Body", row.item);
        fact(facts, "Configuration", row.configuration);
        fact(facts, "Quantity", row.bodies > 1 ? built(row.quantity) + " (" + row.bodies + " in each part)" : String(built(row.quantity)));
        fact(facts, "Material", row.material);
        fact(facts, "Description", values.description);
        fact(facts, "Length", values.length);
        fact(facts, "Sheet metal", row.sheet ? "Yes; its flat pattern is exported with it unless the whole part is checked" : "");
        fact(facts, "Plate", row.plate ? "Yes; the outline of its face is exported as its flat pattern" : "");
    } else {
    fact(facts, "File", row.path || "Not saved yet");
    fact(facts, "Configuration", row.configurations > 1 ? row.configuration + " (one of " + row.configurations + ")" : row.configuration);
    fact(facts, "Quantity", buildQuantity > 1 ? built(row.quantity) + " (" + row.quantity + " in each, for " + buildQuantity + ")" : String(row.quantity));
    fact(facts, "Material", row.material);
    fact(facts, "Description", property(row.properties, "Description"));
    const sheetFlats = (row.flats ?? []).filter(flat => !flat.plate).length, plateFlats = (row.flats ?? []).filter(flat => flat.plate).length;
    fact(facts, "Sheet metal", sheetFlats ? sheetFlats + (sheetFlats === 1 ? " flat pattern" : " flat patterns") : "");
    fact(facts, "Plates", plateFlats ? plateFlats + (plateFlats === 1 ? " plate, exported by its face's outline" : " plates, exported by their faces' outlines") : "");
    fact(facts, "Bodies", row.bodies?.length ? row.bodies.length + " (listed under it)" : "");
    fact(facts, "Purchased", row.purchased ? (row.toolbox ? "A Toolbox part" : "In a library folder (Settings > Flat patterns)") + ", so it has no flat patterns" : "");
    }

    if (row.kind !== "body" && row.flats?.length) {
        $("#details-flats").hidden = false;
        $("#flat-rows").replaceChildren(...row.flats.map(flat => {
            const tr = document.createElement("tr");
            for (const [text, numeric] of [[flat.item || "(whole part)", false],
                [property(flat.properties, "Sheet Metal Thickness") || property(flat.properties, "Thickness"), false], [String(built((flat.bodies || 1) * row.quantity)), true]]) {
                const td = document.createElement("td");
                td.textContent = text;
                if (numeric) td.className = "numeric";
                tr.append(td);
            }
            return tr;
        }));
    }

    const outputs = outputsFor(row);
    if (outputs.length) {
        $("#details-files").hidden = false;
        $("#file-list").replaceChildren(...outputs.map(output => {
            const li = document.createElement("li");
            li.textContent = output.file;
            const result = results.get(output.file.toLowerCase());
            if (result) {
                const note = document.createElement("span");
                note.className = "result " + result.status;
                note.textContent = {ok: "\u2713 Exported" + (result.file.toLowerCase() !== output.file.toLowerCase() ? " as " + result.file : "") +
                    (result.message ? ". " + result.message : ""),
                    skipped: "Skipped: " + result.message, failed: "\u2717 " + result.message, canceled: "Not exported (stopped)"}[result.status] ?? result.message;
                if (result.status === "ok" && typeof result.seconds === "number") note.textContent += " (" + result.seconds.toFixed(1) + " s)";
                li.append(note);
            }
            return li;
        }));
    }
    if (row.problem) {
        $("#details-problem").hidden = false;
        $("#details-problem").textContent = row.problem;
    }
}

// The 3D viewer for bodies (viewer.js), with the Preview settings.
const viewer = window.BodyViewer.create($("#viewer"), $("#rotate-hint"));
const viewerKeys = ["DisplayStyle", "Shadows", "Gloss", "Cartoon", "Perspective", "PartColors"];
const viewerOptions = () => Object.fromEntries(viewerKeys.map(key => [key, settings[key]]));

// What the details pane shows, asked for once per row: a body's own geometry in the 3D viewer, or for a part or
// assembly the preview saved in its file.
async function showPreview(row) {
    const image = $("#preview");
    const none = $("#no-preview");
    const show = preview => {
        const url = preview?.image ?? "";
        const drawn = row?.kind === "body" && viewer.show(preview, viewerOptions());
        if (!drawn) viewer.show(null);
        image.hidden = drawn || !url;
        if (url && !drawn) image.src = url; else image.removeAttribute("src");
        none.hidden = drawn || Boolean(url);
        none.textContent = row ? "No preview" : "";
    };
    if (!row) { show(null); return; }
    if (previews.has(row.key)) { show(previews.get(row.key)); return; }
    show(null);
    none.textContent = "Loading preview...";
    if (previewsAsked.has(row.key)) return;
    previewsAsked.add(row.key);
    const reply = row.kind === "body" ? await request("preview", {RowKey: row.parent.key, Item: row.item})
        : await request("preview", {RowKey: row.key});
    previewsAsked.delete(row.key);
    if (reply?.type === "preview") previews.set(row.key, {
        image: reply.image ? "data:image/png;base64," + reply.image : "",
        mesh: reply.mesh ?? [], meshFaces: reply.meshFaces ?? [], meshColors: reply.meshColors ?? [], color: reply.color ?? null
    });
    if (focusedKey === row.key) show(previews.get(row.key));
}

// ---------------------------------------------------------------------------------------------------------------
// Updating everything after a change
// ---------------------------------------------------------------------------------------------------------------

function update() {
    planned = plan();
    renderFilters();
    renderRows();
    renderDetails();
    updateControls();
}

function updateControls() {
    const count = planned.outputs.length;
    const exportButton = $("#export");
    const at = whenLabel();
    exportButton.textContent = (count ? "Export " + count + (count === 1 ? " file" : " files") : "Export") + (at ? " at " + at.replace(/^Tomorrow /, "tomorrow ") : "");
    exportButton.disabled = busy || !scan.document || count === 0 || planned.errors.length > 0;
    $("#export-when").disabled = busy;
    $("#open-overnight").disabled = busy;
    const status = $("#status");
    status.textContent = scan.document ? planned.errors.join(" ") : "";
    if (!planned.errors.length && scan.document && rows.length && count === 0)
        $("#status").textContent = checked.size === 0 ? "" : "The checked rows have no formats chosen. Choose some in the Formats column.";
    $("#name-template").classList.toggle("invalid", unknownFields(settings.NameTemplate, "model").length > 0);
    $("#body-template").classList.toggle("invalid", unknownFields(settings.BodyNameTemplate, "body").length > 0);
    $("#flat-template").classList.toggle("invalid", unknownFields(settings.FlatNameTemplate, "flat").length > 0);
    const custom = settings.OutputLocation === "custom";
    $("#output-folder").disabled = !custom;
    $("#browse").disabled = busy;
    for (const control of ["#refresh", "#all-configurations", "#open-folder"]) $(control).disabled = busy;
    $("#document-select").disabled = busy || documents.length === 0;
    $("#save").disabled = busy || JSON.stringify(settings) === savedSettings;
    updateBendControls();
    updatePresetIndicator();
}

// ---------------------------------------------------------------------------------------------------------------
// Talking to the add-in
// ---------------------------------------------------------------------------------------------------------------

// Every request is numbered, and the add-in echoes the number in its answer, so each answer reaches the request
// that asked (previews can be asked for while nothing else is going on, in any order).
const waiting = new Map();
let lastRequestId = 0;
let mainRequest = 0;
const stopWaitingAfter = 20000;
let stopTimer = null;

function setHostStatus(text, isError = false) {
    const status = $("#host-status");
    status.textContent = text ?? "";
    status.classList.toggle("error", isError);
}

async function listenToHost() {
    for (;;) {
        let message = null;
        try { message = await invoke("next_message"); } catch { message = null; }
        if (message == null) {
            // SolidWorks closed or unloaded the add-in.
            invoke("cancel");
            return;
        }
        if (message.push) { handlePush(message); continue; }
        const resolve = waiting.get(message.requestId);
        if (!resolve) continue;
        waiting.delete(message.requestId);
        resolve(message);
    }
}

function request(Action, extra = {}) {
    const RequestId = ++lastRequestId;
    return new Promise(resolve => {
        waiting.set(RequestId, resolve);
        invoke("send_to_host", {message: {Action, RequestId, Settings: settings, ...extra}}).catch(error => {
            waiting.delete(RequestId);
            resolve({type: "error", message: String(error)});
        });
    });
}

function restartStopTimer() {
    clearTimeout(stopTimer);
    $("#stop-waiting").hidden = true;
    stopTimer = setTimeout(() => { $("#stop-waiting").hidden = false; }, stopWaitingAfter);
}

// Runs one action in SolidWorks at a time, with the window showing it's busy. Returns the add-in's answer.
async function run(Action, extra = {}, workingText = "Working in SolidWorks...") {
    if (busy || !input) return null;
    busy = true;
    document.documentElement.classList.add("busy");
    updateControls();
    if (workingText) setHostStatus(workingText);
    restartStopTimer();
    let message = null;
    // While SolidWorks exports, this window isn't kept above it: with it on top, SolidWorks' flat-pattern exports
    // failed and SolidWorks crashed over a long export. It goes back on top when the export is done.
    const dropTop = Action === "export" && settings.ExportInMySolidWorks && settings.KeepOnTop;
    if (dropTop) await invoke("set_on_top", {on: false}).catch(() => {});
    try {
        const reply = request(Action, extra);
        mainRequest = lastRequestId;
        message = await reply;
        if (message.type === "scan") {
            applyScan(message);
            setHostStatus(message.message, !message.ok);
        } else if (message.type === "error") {
            setHostStatus(message.message, true);
        } else if (message.type === "done" && message.message) {
            setHostStatus(message.message);
        }
        if (message.warning) setHostStatus([message.message, message.warning].filter(Boolean).join(" "), true);
    } finally {
        clearTimeout(stopTimer);
        $("#stop-waiting").hidden = true;
        mainRequest = 0;
        busy = false;
        if (dropTop && settings.KeepOnTop) invoke("set_on_top", {on: true}).catch(() => {});
        document.documentElement.classList.remove("busy");
        update();
    }
    return message;
}

$("#stop-waiting").addEventListener("click", () => {
    const resolve = waiting.get(mainRequest);
    if (!resolve) return;
    waiting.delete(mainRequest);
    resolve({type: "error", message: "Stopped waiting for SolidWorks. If it finishes later, its result is ignored; click Refresh to scan again."});
});

function handlePush(message) {
    if (message.type === "finished") { finishFollowed(message); return; }
    if (message.type === "progress") {
        // A background export's progress is shown only for the export this window follows.
        if (message.id !== undefined && message.id !== following?.id) return;
        const progress = $("#progress");
        progress.hidden = false;
        if (message.total) {
            progress.max = message.total;
            progress.value = message.done;
        } else progress.removeAttribute("value");
        // The background export also says what it's doing between files (starting SolidWorks, carrying on after a crash).
        setHostStatus(message.text ?? "Exported " + message.done + " of " + message.total + (message.file ? ": " + message.file.split("\\").pop() : ""));
        if (busy) restartStopTimer();
        return;
    }
    if (message.type !== "documents") return;
    const wasFocused = document.activeElement === $("#document-select");
    documents = message.documents ?? [];
    if (message.closed) {
        scan = {document: "", documentTitle: "", documentFolder: "", documentKind: ""};
        rows = [];
        indexRows();
        checked.clear();
        focusedKey = null;
    }
    renderDocuments();
    if (!$("#batch-panel").hidden) renderBatch();
    if (wasFocused) $("#document-select").focus();
    if (message.message) {
        clearConfirm();
        setHostStatus(message.message, true);
    }
    if (message.suggest && message.suggest !== scan.document)
        askConfirm("Switch this window to " + message.suggestTitle + "?", () => selectDocument(message.suggest));
    update();
}

// ---------------------------------------------------------------------------------------------------------------
// Documents and scans
// ---------------------------------------------------------------------------------------------------------------

// Drawings start unchecked. Bodies start checked with their part when they have something to export (to start with,
// sheet-metal bodies, for their flat patterns).
function defaultChecked(row) {
    if (row.kind === "drawing") return false;
    if (row.kind === "body") return defaultChecked(row.parent) && formatsOf(row).length > 0;
    return !(settings.UncheckToolbox && row.toolbox) && !(settings.UncheckExcluded && row.excluded);
}

// The scan's rows, each multibody part followed by a row for each of its bodies, and each model by its drawings.
function expandRows(scanned, drawings) {
    const list = [];
    const byKey = new Map((scanned ?? []).map(row => [row.key, row]));
    const drawingRows = (drawings ?? []).map(drawing => {
        const models = (drawing.models ?? []).map(key => byKey.get(key)).filter(Boolean);
        return {key: drawing.key, kind: "drawing", name: drawing.name, title: drawing.title, path: drawing.path, model: models[0],
            modelNames: [...new Set(models.map(model => model.name))], configuration: "", configurations: 0, quantity: "",
            properties: {}, problem: drawing.problem ?? "", flats: []};
    });
    for (const row of scanned ?? []) {
        list.push(row);
        const drawingsOf = drawingRows.filter(drawing => drawing.model === row);
        if (row.kind !== "part") { list.push(...drawingsOf); continue; }
        for (const body of row.bodies ?? []) {
            list.push({
                key: row.key + "#" + body.item, kind: "body", parent: row, item: body.item, name: row.name, title: body.item,
                path: row.path, configuration: row.configuration, configurations: row.configurations,
                bodies: body.bodies || 1, quantity: (body.bodies || 1) * (row.quantity ?? 1), sheet: Boolean(body.sheet), plate: Boolean(body.plate),
                material: body.material || row.material || "", properties: body.properties ?? {}, problem: "", flats: []
            });
        }
        list.push(...drawingsOf);
    }
    return list;
}

// A new scan replaces the rows. Rescanning the same document keeps what was checked.
function applyScan(message) {
    const same = Boolean(message.document) && message.document === scan.document;
    const previous = same ? new Map(rows.map(row => [row.key, checked.has(row.key)])) : new Map();
    scan = {document: message.document ?? "", documentTitle: message.documentTitle ?? "", documentFolder: message.documentFolder ?? "",
        documentKind: message.documentKind ?? ""};
    documents = message.documents ?? documents;
    rows = expandRows(message.rows, message.drawings);
    indexRows();
    if (!same) rowFormats.clear();
    checked.clear();
    for (const row of rows) {
        const was = previous.get(row.key);
        if (was === undefined ? defaultChecked(row) : was) checked.add(row.key);
    }
    previews.clear();
    results = new Map();
    if (!rows.some(row => row.key === focusedKey)) focusedKey = rows[0]?.key ?? null;
    $("#all-configurations-option").hidden = scan.documentKind !== "part";
    renderDocuments();
}

function renderDocuments() {
    const select = $("#document-select");
    const options = documents.map(document_ => {
        const option = document.createElement("option");
        option.value = document_.key;
        option.textContent = document_.title;
        return option;
    });
    if (!scan.document) {
        const placeholder = document.createElement("option");
        placeholder.value = "";
        placeholder.textContent = documents.length ? "Choose a part or assembly..." : "No parts or assemblies open";
        options.unshift(placeholder);
    } else if (!documents.some(document_ => document_.key === scan.document)) {
        const option = document.createElement("option");
        option.value = scan.document;
        option.textContent = scan.documentTitle;
        options.unshift(option);
    }
    select.replaceChildren(...options);
    select.value = scan.document;
}

function selectDocument(key) {
    clearConfirm();
    return run("selectDocument", {DocumentKey: key}, "Scanning...");
}

$("#document-select").addEventListener("change", () => {
    const key = $("#document-select").value;
    $("#document-select").value = scan.document;
    if (!key || key === scan.document || busy) return;
    selectDocument(key);
});
$("#refresh").addEventListener("click", () => run("refresh", {}, "Scanning..."));

let confirmAction = null;
function askConfirm(text, action) {
    confirmAction = action;
    $("#confirm-text").textContent = text;
    $("#confirm").hidden = false;
    $("#confirm-yes").focus();
}
function clearConfirm() {
    confirmAction = null;
    $("#confirm").hidden = true;
}
$("#confirm-yes").addEventListener("click", () => { const action = confirmAction; if (action) action(); });
$("#confirm-no").addEventListener("click", clearConfirm);

$("#select-all").addEventListener("change", () => {
    const on = $("#select-all").checked;
    // A body with no formats has nothing to export, so it's left unchecked.
    for (const row of visibleRows()) {
        if (!on) checked.delete(row.key);
        else if (row.kind !== "body" || formatsOf(row).length > 0) checked.add(row.key);
    }
    update();
});
$("#search").addEventListener("input", renderRows);
$("#checked-only").addEventListener("change", renderRows);

// Up and down move through the rows shown.
$(".table-scroll").addEventListener("keydown", event => {
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    const shown = visibleRows();
    if (!shown.length) return;
    const index = shown.findIndex(row => row.key === focusedKey);
    const next = shown[Math.max(0, Math.min(shown.length - 1, index + (event.key === "ArrowDown" ? 1 : -1)))];
    focusRow(next.key);
    event.preventDefault();
});
$(".table-scroll").tabIndex = 0;

// ---------------------------------------------------------------------------------------------------------------
// Exporting
// ---------------------------------------------------------------------------------------------------------------

// What the report says about one file, in the add-in's ReportColumns order from Kind to Width.
const reportKinds = {model: "3D", body: "Body", flat: "Flat pattern", flats: "Flat patterns, one file", asmflats: "Flat patterns, one file",
    drawing: "Drawing"};
function reportRow(output) {
    const row = output.row;
    const source = output.kind === "flat" || output.kind === "flats" ? (row.kind === "body" ? row.parent : row) : row;
    const values = fieldValues(source, output.flat);
    const length = output.flat ? property(output.flat.properties, "Bounding Box Length") : values.length ?? "";
    const width = output.flat ? property(output.flat.properties, "Bounding Box Width") : values.width ?? "";
    return [reportKinds[output.kind] ?? output.kind, output.label ?? output.format, source.name ?? "", source.configuration ?? "",
        output.item ?? (row.kind === "body" ? row.item : ""), values.description ?? "", values.qty ?? "", values.material ?? "",
        values.thickness ?? "", length, width].map(value => String(value ?? ""));
}

// What an export asks the add-in for: each file, the build quantity, and the report's details when it's on.
function exportRequest(outputs) {
    return {
        Outputs: outputs.map(output => ({Row: output.rowKey, Kind: output.kind, Format: output.format, Item: output.item, File: output.file})),
        BuildQuantity: buildQuantity, Report: settings.ExportReport ? outputs.map(reportRow) : null, When: exportWhen()
    };
}

// When to export (beside Export): Now, then each whole hour from the next one, for a day. The values are local times
// ("2026-12-03T17:00:00"); the list is brought up to date whenever it's used.
const pad = number => String(number).padStart(2, "0");
const localTime = date => date.getFullYear() + "-" + pad(date.getMonth() + 1) + "-" + pad(date.getDate()) + "T" +
    pad(date.getHours()) + ":" + pad(date.getMinutes()) + ":00";

function whenChoices(now = new Date()) {
    const choices = [{value: "now", label: "Now"}];
    const hour = new Date(now.getFullYear(), now.getMonth(), now.getDate(), now.getHours() + 1);
    for (let i = 0; i < 24; i++) {
        const time = new Date(hour.getFullYear(), hour.getMonth(), hour.getDate(), hour.getHours() + i);
        const clock = time.toLocaleTimeString("en-US", {hour: "numeric", minute: "2-digit"});
        const day = time.getDate() !== now.getDate() ? "Tomorrow " : "";
        choices.push({value: localTime(time), label: day + clock});
    }
    return choices;
}

function renderWhen() {
    const select = $("#export-when");
    const chosen = select.value;
    const choices = whenChoices();
    select.replaceChildren(...choices.map(choice => {
        const option = document.createElement("option");
        option.value = choice.value;
        option.textContent = choice.label;
        return option;
    }));
    select.value = choices.some(choice => choice.value === chosen) ? chosen : "now";
}

// "now", or the chosen time (a time already here is now).
function exportWhen() {
    const value = $("#export-when").value;
    if (!value || value === "now") return "now";
    return new Date(value) > new Date() ? value : "now";
}

function whenLabel() {
    const select = $("#export-when");
    return select.value === "now" ? "" : select.selectedOptions[0]?.textContent ?? "";
}

// `background`: in a SolidWorks of its own (the add-in's background export program), so the user's SolidWorks stays free.
// The export this window started in the background, followed until it's done: its id and the files it writes.
let following = null;

function showExportProgress(on) {
    $("#progress").hidden = !on;
    $("#stop-export").hidden = !on;
    $("#stop-export").disabled = false;
}

// An export's answer: each file's result (matched by file), the summary, and where the files went.
function applyExported(message, Outputs) {
    results = new Map();
    (message.results ?? []).forEach((result, index) => { if (Outputs[index]) results.set(Outputs[index].File.toLowerCase(), result); });
    lastFolder = message.folder || lastFolder;
    setHostStatus([message.message, message.warning].filter(Boolean).join(" "), !message.ok || Boolean(message.warning));
}

// Export: in a SolidWorks of its own in the background (changed documents saved first), followed here until it's
// done; or, with Settings > Where exports run, in the user's SolidWorks, which is busy until it's done.
async function exportFiles() {
    if (busy) return;
    planned = plan();
    if (planned.errors.length || !planned.outputs.length) { update(); return; }
    const outputs = planned.outputs;
    const request = exportRequest(outputs);
    const Outputs = request.Outputs;
    const count = outputs.length + (outputs.length === 1 ? " file" : " files");
    const later = request.When !== "now";
    const inMine = Boolean(settings.ExportInMySolidWorks) && !later;
    const progress = $("#progress");
    progress.max = outputs.length;
    progress.value = 0;
    if (inMine) showExportProgress(true);
    let message = null;
    try {
        message = await run("export", request, inMine
            ? "Exporting " + count + "... SolidWorks is busy until it finishes."
            : later ? "Saving what's changed and setting " + count + " to export at " + whenLabel() + "..."
            : "Saving what's changed and starting the export of " + count + " in the background...");
        if (message?.type === "exported") {
            applyExported(message, Outputs);
            savedSettings = JSON.stringify(settings);
        } else if (message?.type === "queued" && message.later) {
            // Set for later: on the Exports page until then; the choice goes back to Now.
            savedSettings = JSON.stringify(settings);
            $("#export-when").value = "now";
            setHostStatus([message.message, message.warning].filter(Boolean).join(" "), Boolean(message.warning));
        } else if (message?.type === "queued") {
            savedSettings = JSON.stringify(settings);
            following = {id: message.id, Outputs};
            showExportProgress(true);
            setHostStatus(message.message);
        }
    } finally {
        if (inMine) showExportProgress(Boolean(following));
        update();
    }
}

// The followed export is done (pushed by the add-in): its answer, as an export's.
function finishFollowed(message) {
    if (!following || message.id !== following.id) return;
    const Outputs = following.Outputs;
    following = null;
    showExportProgress(false);
    const answer = message.answer ?? {};
    if (answer.type === "exported") applyExported(answer, Outputs);
    else setHostStatus(answer.message || "The export stopped.", true);
    update();
}

$("#export").addEventListener("click", () => exportFiles());
// The hours move on: the list is brought up to date when it's opened, and the button says the time chosen.
for (const event of ["focus", "pointerdown", "keydown"]) $("#export-when").addEventListener(event, () => { if (!busy) renderWhen(); });
$("#export-when").addEventListener("change", update);
renderWhen();
$("#stop-export").addEventListener("click", () => {
    $("#stop-export").disabled = true;
    setHostStatus("Stopping after the file being written...");
    invoke("send_to_host", {message: {Action: "cancelExport"}}).catch(() => {});
});
$("#cancel").addEventListener("click", () => invoke("cancel"));

$("#open-folder").addEventListener("click", async () => {
    const folder = lastFolder || exportRoot().folder || scan.documentFolder;
    if (!folder) { setHostStatus("There's no export folder yet. Choose one under Save to.", true); return; }
    const message = await run("openFolder", {Folder: folder}, "");
    if (message?.type === "error") setHostStatus(message.message, true);
});

$("#browse").addEventListener("click", async () => {
    const message = await run("browse", {Folder: settings.OutputFolder || scan.documentFolder}, "");
    if (message?.type === "folder" && message.path) {
        settings.OutputFolder = message.path;
        settings.OutputLocation = "custom";
        syncControls();
        update();
    }
});

// ---------------------------------------------------------------------------------------------------------------
// The Export bar
// ---------------------------------------------------------------------------------------------------------------

// Settings > Export options: the formats each kind of row starts with, one checkbox per kind and format.
function buildFormatDefaults() {
    const formats = [...input.formats.map(format => ({...format, flat: false})), ...input.flatFormats.map(format => ({...format, flat: true}))];
    const head = document.createElement("th");
    head.textContent = "Rows";
    $("#defaults-head").replaceChildren(head, ...formats.map(format => {
        const th = document.createElement("th");
        th.textContent = shortName(format.key);
        th.title = format.combined ? "Every flat pattern of a part in one DXF, side by side (parts with more than one)" : format.name + (format.flat ? " flat pattern" : "");
        return th;
    }));
    $("#defaults-body").replaceChildren(...kinds.map(kind => {
        const tr = document.createElement("tr");
        const name = document.createElement("td");
        name.textContent = kind.name;
        tr.append(name);
        for (const format of formats) {
            const td = document.createElement("td");
            if (!format.flat || (kind.flats && (!format.combined || kind.key === "sheet"))) {
                const box = document.createElement("input");
                box.type = "checkbox";
                box.dataset.kind = kind.key;
                box.dataset.format = format.key;
                box.setAttribute("aria-label", kind.name + ": " + format.name);
                box.addEventListener("change", () => {
                    const keys = new Set(splitKeys(settings[kind.setting]));
                    if (box.checked) keys.add(format.key); else keys.delete(format.key);
                    settings[kind.setting] = formats.map(candidate => candidate.key).filter(key => keys.has(key)).join(",");
                    update();
                });
                td.append(box);
            }
            tr.append(td);
        }
        return tr;
    }));
    $("#defaults-drawings").replaceChildren(...input.drawingFormats.map(format => {
        const label = document.createElement("label");
        label.className = "check";
        const box = document.createElement("input");
        box.type = "checkbox";
        box.dataset.kind = "drawing";
        box.dataset.format = format.key;
        box.addEventListener("change", () => {
            const keys = new Set(splitKeys(settings.DrawingFormats));
            if (box.checked) keys.add(format.key); else keys.delete(format.key);
            settings.DrawingFormats = input.drawingFormats.map(candidate => candidate.key).filter(key => keys.has(key)).join(",");
            update();
        });
        label.append(box, format.name);
        return label;
    }));
}

const textSettings = {"#name-template": "NameTemplate", "#body-template": "BodyNameTemplate", "#flat-template": "FlatNameTemplate",
    "#drawing-template": "DrawingNameTemplate", "#output-folder": "OutputFolder", "#subfolder": "Subfolder"};
for (const [selector, key] of Object.entries(textSettings))
    $(selector).addEventListener("input", () => { settings[key] = $(selector).value; update(); });
$("#output-location").addEventListener("change", () => { settings.OutputLocation = $("#output-location").value; update(); });
$("#all-configurations").addEventListener("change", () => {
    settings.AllConfigurations = $("#all-configurations").checked;
    run("refresh", {}, "Scanning...");
});
$("#reset").addEventListener("click", () => {
    for (const key of ["NameTemplate", "BodyNameTemplate", "FlatNameTemplate", "DrawingNameTemplate", "OutputLocation", "OutputFolder", "Subfolder"])
        settings[key] = input.defaults[key];
    syncControls();
    update();
});

// Puts every control in step with `settings`.
function syncControls() {
    for (const box of $$("#defaults-body input, #defaults-drawings input"))
        box.checked = splitKeys(settings[kindFor(box.dataset.kind).setting]).includes(box.dataset.format);
    $("#find-other-drawings").checked = Boolean(settings.FindOtherDrawings);
    for (const [selector, key] of Object.entries(textSettings)) if ($(selector).value !== (settings[key] ?? "")) $(selector).value = settings[key] ?? "";
    $("#output-location").value = settings.OutputLocation;
    $("#all-configurations").checked = Boolean(settings.AllConfigurations);
    for (const radio of $$('input[name="step-ap"]')) radio.checked = Number(radio.value) === settings.StepAP;
    $("#dxf-version").value = settings.DxfVersion;
    for (const box of $$("[data-flat-option]")) box.checked = (settings.FlatOptions & Number(box.dataset.flatOption)) !== 0;
    $("#folder-per-format").checked = Boolean(settings.FolderPerFormat);
    for (const radio of $$('input[name="flat-grouping"]')) radio.checked = radio.value === settings.FlatGrouping;
    for (const radio of $$('input[name="conflict"]')) radio.checked = radio.value === settings.Conflict;
    $("#include-subassemblies").checked = Boolean(settings.IncludeSubassemblies);
    $("#uncheck-toolbox").checked = Boolean(settings.UncheckToolbox);
    $("#uncheck-excluded").checked = Boolean(settings.UncheckExcluded);
    $("#open-folder-after").checked = Boolean(settings.OpenFolder);
    $("#export-in-my-solidworks").checked = Boolean(settings.ExportInMySolidWorks);
    $("#label-combined").checked = Boolean(settings.LabelCombined);
    $("#plate-flats").checked = Boolean(settings.PlateFlats);
    renderLibraryFolders();
    $("#export-report").checked = Boolean(settings.ExportReport);
    $("#export-zip").checked = Boolean(settings.ExportZip);
    for (const select of $$("[data-format-option]")) {
        const value = settings.FormatOptions?.[select.dataset.formatOption];
        select.value = value === undefined || ![...select.options].some(option => option.value === String(value)) ? "" : String(value);
    }
    for (const field of $$("[data-folder-key]")) {
        const value = settings.FormatFolders?.[field.dataset.folderKey] ?? "";
        if (document.activeElement !== field) field.value = value;
    }
    for (const [selector, key, kind] of bendControls) {
        const control = $(selector);
        if (kind === "check") control.checked = Boolean(settings[key]);
        else if (document.activeElement !== control) control.value = String(settings[key] ?? "");
    }
    $("#keep-on-top").checked = settings.KeepOnTop !== false;
    $("#display-style").value = settings.DisplayStyle;
    for (const [selector, key] of previewChecks) $(selector).checked = Boolean(settings[key]);
    applyTheme(settings.Theme);
    applyFont(settings.Font);
}

// ---------------------------------------------------------------------------------------------------------------
// Batch export
// ---------------------------------------------------------------------------------------------------------------

// Documents for a batch: the open ones chosen (by key), and files from folders ({path, title, kind, chosen}).
const batchOpen = new Set();
let batchFiles = [];
let batchRunning = false;
let batchStopping = false;

function batchQueue() {
    const files = batchFiles.filter(file => file.chosen && (file.kind === "assembly" ? $("#batch-assemblies").checked : $("#batch-parts").checked));
    return [...documents.filter(document_ => batchOpen.has(document_.key)).map(document_ => ({key: document_.key, title: document_.title})),
        // A file that's also a chosen open document is exported once, as the open one.
        ...files.filter(file => ![...batchOpen].some(key => key.toLowerCase() === file.path.toLowerCase()))
            .map(file => ({path: file.path, title: file.title}))];
}

// ---------------------------------------------------------------------------------------------------------------
// Exports page: the exports running and waiting (now and later), and how the last ones went (Overnight.cs).

let overnight = null;
let overnightTimer = 0;

function overnightWhen(text) {
    const date = text ? new Date(text) : null;
    if (!date || Number.isNaN(date.getTime())) return "";
    return date.toLocaleString([], {weekday: "short", hour: "numeric", minute: "2-digit"});
}

function overnightItem(name, details, button) {
    const li = document.createElement("li");
    const text = document.createElement("div");
    text.className = "grow";
    const title = document.createElement("div");
    title.className = "name";
    title.textContent = name;
    text.append(title, ...details);
    li.append(text);
    if (button) li.append(button);
    return li;
}

function overnightDetail(text, className = "detail") {
    const element = document.createElement("div");
    element.className = className;
    element.textContent = text;
    return element;
}

function renderOvernight() {
    const data = overnight ?? {jobs: [], done: [], scheduled: false, running: null};
    const unscheduled = !data.scheduled && data.jobs.some(job => job.runAt !== "now" && !job.running && new Date(job.runAt) > new Date());
    $("#overnight-scheduled").hidden = !unscheduled;
    $("#overnight-scheduled").textContent = unscheduled ? "Windows hasn't scheduled the later exports, so they won't start on their own: choose Run now, or export them again." : "";
    $("#overnight-jobs").replaceChildren(...data.jobs.map(job => {
        const details = [];
        if (job.running && data.running) {
            const running = data.running;
            const progress = running.Total ? running.Done + " of " + running.Total + " files" : "";
            details.push(overnightDetail("Exporting now" + (progress ? ", " + progress : "") + (running.Text ? ": " + running.Text : ""), "detail now"));
        } else {
            details.push(overnightDetail((job.runAt === "now" ? "Next. " : "At " + overnightWhen(job.runAt) + ". ") + job.files + (job.files === 1 ? " file" : " files") +
                (job.queued ? ", added " + overnightWhen(job.queued) : "")));
        }
        const remove = document.createElement("button");
        remove.type = "button";
        remove.textContent = job.running ? "Stop" : "Remove";
        remove.title = job.running ? "Stop after the file being written" : "Take this export off the list";
        remove.dataset.remove = job.id;
        remove.disabled = busy;
        return overnightItem(job.title, details, remove);
    }));
    $("#overnight-jobs-none").hidden = data.jobs.length > 0;
    $("#overnight-done").replaceChildren(...data.done.map(result => {
        const details = [overnightDetail((result.Finished ? "Finished " + overnightWhen(result.Finished) + ". " : "") +
            (result.Error ? "Stopped: " + result.Error : result.Message || ""), result.Error || result.Failed ? "detail bad" : "detail")];
        const failures = result.Failures ?? [];
        if (failures.length) {
            const list = document.createElement("ul");
            list.className = "failures";
            for (const failure of failures.slice(0, 5)) {
                const item = document.createElement("li");
                item.textContent = (failure.File || "").split("\\").pop() + (failure.Message ? ": " + failure.Message : "");
                list.append(item);
            }
            if (result.Failed > 5) {
                const more = document.createElement("li");
                more.textContent = "and " + (result.Failed - 5) + " more (see the report or the log)";
                list.append(more);
            }
            details.push(list);
        }
        let open = null;
        if (result.Folder) {
            open = document.createElement("button");
            open.type = "button";
            open.textContent = "Open folder";
            open.dataset.folder = result.Folder;
            open.disabled = busy;
        }
        return overnightItem(result.Title || "Export", details, open);
    }));
    $("#overnight-done-none").hidden = data.done.length > 0;
    $("#overnight-run-now").disabled = busy || !data.jobs.some(job => !job.running);
    $("#overnight-refresh").disabled = busy;
}

async function overnightAction(Action, extra = {}) {
    clearTimeout(overnightTimer);
    const message = await run(Action, extra, "");
    if (message?.type === "queue") {
        overnight = message;
        $("#overnight-status").textContent = message.message ?? "";
    } else if (message?.type === "error") {
        $("#overnight-status").textContent = message.message;
    }
    renderOvernight();
    // While the overnight exports run (or are starting), the page keeps up with them.
    if (!$("#overnight-panel").hidden && (overnight?.running || overnight?.jobs?.some(job => job.runAt === "now") || Action === "queueRunNow"))
        overnightTimer = setTimeout(function poll() {
            if ($("#overnight-panel").hidden) return;
            if (busy) { overnightTimer = setTimeout(poll, 2000); return; }
            overnightAction("queueList");
        }, 3000);
    return message;
}

$("#open-overnight").addEventListener("click", () => {
    if (!input || busy) return;
    $("#main-page").hidden = true;
    $("#overnight-panel").hidden = false;
    $("#overnight-status").textContent = "";
    renderOvernight();
    $("#close-overnight").focus();
    overnightAction("queueList");
});
$("#close-overnight").addEventListener("click", () => {
    clearTimeout(overnightTimer);
    $("#overnight-panel").hidden = true;
    $("#main-page").hidden = false;
    $("#open-overnight").focus();
    update();
});
$("#overnight-run-now").addEventListener("click", () => overnightAction("queueRunNow"));
$("#overnight-refresh").addEventListener("click", () => overnightAction("queueList"));
$("#overnight-jobs").addEventListener("click", event => {
    const button = event.target.closest("button[data-remove]");
    if (button) overnightAction("queueRemove", {Id: button.dataset.remove});
});
$("#overnight-done").addEventListener("click", async event => {
    const button = event.target.closest("button[data-folder]");
    if (!button) return;
    const message = await run("openFolder", {Folder: button.dataset.folder}, "");
    if (message?.type === "error") $("#overnight-status").textContent = message.message;
});

function batchBox(text, title, chosen, onChange) {
    const label = document.createElement("label");
    label.className = "check";
    label.title = title;
    const box = document.createElement("input");
    box.type = "checkbox";
    box.checked = chosen;
    box.disabled = batchRunning;
    box.addEventListener("change", () => { onChange(box.checked); renderBatch(); });
    label.append(box, " " + text);
    return label;
}

function renderBatch() {
    for (const key of [...batchOpen]) if (!documents.some(document_ => document_.key === key)) batchOpen.delete(key);
    $("#batch-open").replaceChildren(...documents.map(document_ => batchBox(document_.title, document_.key, batchOpen.has(document_.key),
        on => { if (on) batchOpen.add(document_.key); else batchOpen.delete(document_.key); })));
    $("#batch-open-none").hidden = documents.length > 0;
    const shown = batchFiles.filter(file => file.kind === "assembly" ? $("#batch-assemblies").checked : $("#batch-parts").checked);
    $("#batch-files").replaceChildren(...shown.map(file => batchBox(file.path, file.path, file.chosen, on => { file.chosen = on; })));
    const count = batchQueue().length;
    const start = $("#batch-start");
    start.textContent = count ? "Export " + count + (count === 1 ? " document" : " documents") : "Export";
    start.disabled = batchRunning || busy || count === 0;
    $("#batch-stop").hidden = !batchRunning;
    $("#close-batch").disabled = batchRunning;
    $("#batch-add-folder").disabled = batchRunning || busy;
}

$("#open-batch").addEventListener("click", () => {
    if (!input || busy) return;
    $("#main-page").hidden = true;
    $("#batch-panel").hidden = false;
    renderBatch();
    $("#close-batch").focus();
});
$("#close-batch").addEventListener("click", () => {
    if (batchRunning) return;
    $("#batch-panel").hidden = true;
    $("#main-page").hidden = false;
    $("#open-batch").focus();
    update();
});
for (const selector of ["#batch-parts", "#batch-assemblies"]) $(selector).addEventListener("change", renderBatch);

$("#batch-add-folder").addEventListener("click", async () => {
    const chosen = await run("browse", {Folder: batchFiles[0]?.path.replace(/\\[^\\]*$/, "") || scan.documentFolder, Purpose: "batch"}, "");
    if (chosen?.type !== "folder" || !chosen.path) { renderBatch(); return; }
    const listed = await run("listFolder", {Folder: chosen.path, Subfolders: $("#batch-subfolders").checked}, "Listing " + chosen.path + "...");
    if (listed?.type !== "files") {
        $("#batch-status").textContent = listed?.message ?? "The folder couldn't be listed.";
        renderBatch();
        return;
    }
    const known = new Set(batchFiles.map(file => file.path.toLowerCase()));
    for (const file of listed.files) if (!known.has(file.path.toLowerCase())) batchFiles.push({...file, chosen: true});
    $("#batch-files-note").textContent = listed.files.length + (listed.files.length === 1 ? " part or assembly" : " parts and assemblies") + " in " +
        chosen.path + (listed.truncated ? " (the first 2000 only)" : "") + ".";
    renderBatch();
});

$("#batch-stop").addEventListener("click", () => {
    batchStopping = true;
    $("#batch-stop").disabled = true;
    $("#batch-status").textContent = "Stopping after the document being exported...";
});

$("#batch-start").addEventListener("click", runBatch);

// One document after another: scan it (opening it first if it's a file), export what the Settings defaults give,
// and close it again if the batch opened it. The window's own document is scanned again at the end.
async function runBatch() {
    const queue = batchQueue();
    if (!queue.length || batchRunning || busy) return;
    batchRunning = true;
    batchStopping = false;
    $("#batch-stop").disabled = false;
    const original = scan.document;
    const lines = queue.map(item => {
        const li = document.createElement("li");
        li.textContent = item.title + ": waiting";
        return li;
    });
    $("#batch-progress").replaceChildren(...lines);
    renderBatch();
    let exported = 0, failed = 0, queuedCount = 0;
    const note = (index, text, status) => { lines[index].textContent = queue[index].title + ": " + text; lines[index].className = status ?? ""; };
    for (let index = 0; index < queue.length; index++) {
        if (batchStopping) { note(index, "not exported (stopped)", "skipped"); continue; }
        const item = queue[index];
        note(index, "scanning...");
        // A fresh scan, with the Settings defaults rather than any row choices.
        scan = {...scan, document: ""};
        const scanned = item.key ? await run("selectDocument", {DocumentKey: item.key}, "Batch: scanning " + item.title + "...")
            : await run("openFile", {Path: item.path}, "Batch: opening " + item.title + "...");
        if (scanned?.type !== "scan" || !scanned.ok || !scanned.document) {
            note(index, scanned?.message ?? "couldn't be scanned", "failed");
            failed++;
            continue;
        }
        rowFormats.clear();
        planned = plan();
        if (planned.errors.length) note(index, planned.errors.join(" "), "failed"), failed++;
        else if (!planned.outputs.length) note(index, "nothing to export with the formats rows start with", "skipped");
        else {
            note(index, "exporting " + planned.outputs.length + (planned.outputs.length === 1 ? " file..." : " files..."));
            const result = await run("export", exportRequest(planned.outputs), "Batch: exporting " + item.title + "...");
            if (result?.type === "exported") {
                note(index, [result.message, result.warning].filter(Boolean).join(" "), result.ok ? "ok" : "failed");
                if (result.ok) exported++; else failed++;
                lastFolder = result.folder || lastFolder;
            } else if (result?.type === "queued") {
                // In the background: it's in the list, exported in turn (Exports shows how it goes).
                note(index, "added to the exports (" + planned.outputs.length + (planned.outputs.length === 1 ? " file" : " files") + ")", "ok");
                queuedCount++;
            } else {
                note(index, result?.message ?? "not exported", "failed");
                failed++;
            }
        }
        if (item.path) await run("closeFile", {DocumentKey: scanned.document}, "");
    }
    batchRunning = false;
    const documentsText = queue.length === 1 ? " document" : " documents";
    $("#batch-status").textContent = (queuedCount
        ? "Batch done: " + queuedCount + " of " + queue.length + documentsText + " added to the exports, which run one after another in the background (Exports shows how they go)"
        : "Batch done: " + exported + " of " + queue.length + documentsText + " exported") +
        (failed ? ", " + failed + " with problems" : "") + ".";
    // Back to the window's own document (the add-in says so if it was closed meanwhile).
    if (original) await selectDocument(original);
    renderBatch();
}

// ---------------------------------------------------------------------------------------------------------------
// Settings page
// ---------------------------------------------------------------------------------------------------------------

for (const radio of $$('input[name="step-ap"]'))
    radio.addEventListener("change", () => { if (radio.checked) { settings.StepAP = Number(radio.value); update(); } });
$("#dxf-version").addEventListener("change", () => { settings.DxfVersion = $("#dxf-version").value; update(); });
for (const box of $$("[data-flat-option]")) {
    box.addEventListener("change", () => {
        const bit = Number(box.dataset.flatOption);
        settings.FlatOptions = box.checked ? (settings.FlatOptions | bit) : (settings.FlatOptions & ~bit);
        update();
    });
}
$("#folder-per-format").addEventListener("change", () => { settings.FolderPerFormat = $("#folder-per-format").checked; update(); });
for (const radio of $$('input[name="flat-grouping"]'))
    radio.addEventListener("change", () => { if (radio.checked) { settings.FlatGrouping = radio.value; update(); } });
for (const radio of $$('input[name="conflict"]'))
    radio.addEventListener("change", () => { if (radio.checked) { settings.Conflict = radio.value; update(); } });
$("#find-other-drawings").addEventListener("change", () => {
    settings.FindOtherDrawings = $("#find-other-drawings").checked;
    rescanNeeded = true;
    update();
});
// Folders of purchased, vendor or library parts: their parts get no flat patterns. Changing the list scans again.
function renderLibraryFolders() {
    const folders = settings.LibraryFolders ?? [];
    $("#library-folders-none").hidden = folders.length > 0;
    $("#library-folders").replaceChildren(...folders.map((folder, index) => {
        const item = document.createElement("li");
        const text = document.createElement("span");
        text.textContent = folder;
        text.title = folder;
        const remove = document.createElement("button");
        remove.type = "button";
        remove.textContent = "Remove";
        remove.setAttribute("aria-label", "Remove " + folder);
        remove.addEventListener("click", () => {
            settings.LibraryFolders = folders.filter((_, other) => other !== index);
            rescanNeeded = true;
            renderLibraryFolders();
            update();
        });
        item.append(text, remove);
        return item;
    }));
}
$("#add-library-folder").addEventListener("click", async () => {
    const message = await run("browse", {Folder: (settings.LibraryFolders ?? []).at(-1) || scan.documentFolder, Purpose: "library"}, "");
    if (message?.type !== "folder" || !message.path) return;
    const folders = settings.LibraryFolders ?? [];
    if (!folders.some(folder => folder.toLowerCase() === message.path.toLowerCase())) {
        settings.LibraryFolders = [...folders, message.path];
        rescanNeeded = true;
    }
    renderLibraryFolders();
    update();
});
$("#plate-flats").addEventListener("change", () => {
    settings.PlateFlats = $("#plate-flats").checked;
    rescanNeeded = true;
    update();
});
$("#include-subassemblies").addEventListener("change", () => {
    settings.IncludeSubassemblies = $("#include-subassemblies").checked;
    rescanNeeded = true;
    update();
});
// Unchecking Toolbox parts or BOM-excluded components applies to the rows already listed.
for (const [selector, key, flag] of [["#uncheck-toolbox", "UncheckToolbox", "toolbox"], ["#uncheck-excluded", "UncheckExcluded", "excluded"]]) {
    $(selector).addEventListener("change", () => {
        settings[key] = $(selector).checked;
        for (const row of rows) if (row.kind !== "body" && row[flag]) { if (defaultChecked(row)) checked.add(row.key); else checked.delete(row.key); }
        update();
    });
}
$("#open-folder-after").addEventListener("change", () => { settings.OpenFolder = $("#open-folder-after").checked; update(); });
$("#export-in-my-solidworks").addEventListener("change", () => { settings.ExportInMySolidWorks = $("#export-in-my-solidworks").checked; update(); });
$("#label-combined").addEventListener("change", () => { settings.LabelCombined = $("#label-combined").checked; update(); });
$("#export-report").addEventListener("change", () => { settings.ExportReport = $("#export-report").checked; update(); });
$("#export-zip").addEventListener("change", () => { settings.ExportZip = $("#export-zip").checked; update(); });
$("#build-quantity").addEventListener("input", () => {
    const value = Math.floor(Number($("#build-quantity").value));
    if (!Number.isFinite(value) || value < 1 || value > 100000) return;
    buildQuantity = value;
    update();
});

// Settings > 3D format options: the options this SolidWorks offers, each starting at SolidWorks' own setting.
function buildFormatOptions() {
    const options = input.formatOptions ?? [];
    $("#format-options-none").hidden = options.length > 0;
    const cells = [];
    let group = null;
    for (const option of options) {
        if (option.group !== group) {
            group = option.group;
            const heading = document.createElement("span");
            heading.className = "format-options-group";
            heading.textContent = group;
            cells.push(heading);
        }
        const id = "format-option-" + option.key.replace(/[^a-z0-9]/gi, "-");
        const label = document.createElement("label");
        label.htmlFor = id;
        label.textContent = option.label;
        const select = document.createElement("select");
        select.id = id;
        select.dataset.formatOption = option.key;
        const own = document.createElement("option");
        own.value = "";
        own.textContent = "SolidWorks' setting";
        select.append(own, ...option.choices.map(choice => {
            const item = document.createElement("option");
            item.value = String(choice.value);
            item.textContent = choice.label;
            return item;
        }));
        select.addEventListener("change", () => {
            const chosen = {...(settings.FormatOptions ?? {})};
            if (select.value === "") delete chosen[option.key]; else chosen[option.key] = Number(select.value);
            settings.FormatOptions = chosen;
            update();
        });
        cells.push(label, select);
        if (option.hint) {
            const hint = document.createElement("p");
            hint.className = "hint";
            hint.textContent = option.hint;
            cells.push(hint);
        }
    }
    $("#format-options").replaceChildren(...cells);
}

// Settings > Folders > Folder names: one per format, blank for the usual name.
function buildFolderNames() {
    const entries = [
        ...input.formats.map(format => ({key: format.key, name: format.name, usual: format.folder})),
        ...input.flatFormats.filter(format => !format.combined).map(format => ({key: "flat:" + format.key, name: format.key === "drw" ? "Flat-pattern drawings" : format.name + " flat patterns", usual: format.folder ?? format.name})),
        ...input.drawingFormats.map(format => ({key: "drawing:" + format.key, name: format.name + " drawings", usual: format.folder}))
    ];
    $("#folder-names").replaceChildren(...entries.flatMap(entry => {
        const id = "folder-name-" + entry.key.replace(/[^a-z0-9]/gi, "-");
        const label = document.createElement("label");
        label.htmlFor = id;
        label.textContent = entry.name;
        const field = document.createElement("input");
        field.id = id;
        field.dataset.folderKey = entry.key;
        field.placeholder = entry.usual;
        field.spellcheck = false;
        field.autocomplete = "off";
        field.addEventListener("input", () => {
            const names = {...(settings.FormatFolders ?? {})};
            if (field.value.trim()) names[entry.key] = field.value; else delete names[entry.key];
            settings.FormatFolders = names;
            update();
        });
        return [label, field];
    }));
}

// Bend lines in DXF files: their layer and look, and bend notes.
const bendControls = [
    ["#bend-styling", "BendStyling", "check"], ["#bend-layer", "BendLayer", "text"], ["#bend-color", "BendColor", "number"],
    ["#bend-linetype", "BendLinetype", "text"], ["#bend-lineweight", "BendLineweight", "number"], ["#bend-notes", "BendNotes", "check"],
    ["#bend-note-format", "BendNoteFormat", "text"], ["#bend-note-height", "BendNoteHeight", "number"]
];
for (const [selector, key, kind] of bendControls) {
    const control = $(selector);
    control.addEventListener(kind === "check" || control.tagName === "SELECT" ? "change" : "input", () => {
        if (kind === "check") settings[key] = control.checked;
        else if (kind === "number") { const value = Number(control.value); if (Number.isFinite(value) && control.value !== "") settings[key] = value; }
        else settings[key] = control.value;
        update();
    });
}
// The bend-line options need bend lines in the export; each part of them needs its own checkbox.
function updateBendControls() {
    const bendLines = (settings.FlatOptions & 4) !== 0;
    $("#bend-styling").disabled = $("#bend-notes").disabled = !bendLines;
    for (const selector of ["#bend-layer", "#bend-color", "#bend-linetype", "#bend-lineweight"]) $(selector).disabled = !bendLines || !settings.BendStyling;
    for (const selector of ["#bend-note-format", "#bend-note-height"]) $(selector).disabled = !bendLines || !settings.BendNotes;
}

const themes = ["white", "offwhite", "gray", "black"];
function applyTheme(theme) {
    const name = themes.includes(theme) ? theme : "white";
    const root = document.documentElement.classList;
    root.toggle("dark", name === "gray" || name === "black");
    root.toggle("gray", name === "gray");
    root.toggle("offwhite", name === "offwhite");
    for (const choice of $$('input[name="theme"]')) choice.checked = choice.value === name;
}
for (const choice of $$('input[name="theme"]')) {
    choice.addEventListener("change", () => {
        if (!choice.checked) return;
        settings.Theme = choice.value;
        applyTheme(choice.value);
        viewer.setOptions(viewerOptions());
        update();
    });
}
const fontChoice = $("#font-family");
const fonts = [...fontChoice.options].map(option => option.value);
for (const option of fontChoice.options) option.style.fontFamily = `"${option.value}"`;
function applyFont(font) {
    const name = fonts.includes(font) ? font : "Segoe UI";
    fontChoice.value = name;
    document.documentElement.style.setProperty("--font", `"${name}", "Segoe UI", system-ui, sans-serif`);
}
fontChoice.addEventListener("change", () => { settings.Font = fontChoice.value; applyFont(fontChoice.value); update(); });
$("#keep-on-top").addEventListener("change", () => {
    settings.KeepOnTop = $("#keep-on-top").checked;
    invoke("set_on_top", {on: settings.KeepOnTop}).catch(() => {});
    update();
});
// The body viewer's look, as in Auto Cut List.
const previewChecks = [["#shadows", "Shadows"], ["#gloss", "Gloss"], ["#cartoon", "Cartoon"], ["#perspective", "Perspective"], ["#part-colors", "PartColors"]];
$("#display-style").addEventListener("change", () => { settings.DisplayStyle = $("#display-style").value; viewer.setOptions(viewerOptions()); update(); });
for (const [selector, key] of previewChecks) {
    $(selector).addEventListener("change", () => { settings[key] = $(selector).checked; viewer.setOptions(viewerOptions()); update(); });
}

$("#open-settings").addEventListener("click", () => {
    if (!input) return;
    renderPresets();
    $("#main-page").hidden = true;
    $("#settings-panel").hidden = false;
    $("#close-settings").focus();
});
$("#close-settings").addEventListener("click", () => {
    $("#settings-panel").hidden = true;
    $("#main-page").hidden = false;
    $("#open-settings").focus();
    if (rescanNeeded && scan.document) { rescanNeeded = false; run("refresh", {}, "Scanning..."); }
    else update();
});
for (const tab of $$("[data-settings-tab]")) {
    tab.addEventListener("click", () => {
        for (const peer of $$("[data-settings-tab]")) peer.setAttribute("aria-pressed", String(peer === tab));
        for (const page of $$("[data-settings-page]")) page.hidden = page.dataset.settingsPage !== tab.dataset.settingsTab;
    });
}

let saveNoticeTimer;
$("#save").addEventListener("click", async () => {
    const message = await run("save", {}, "");
    const notice = $("#save-status");
    clearTimeout(saveNoticeTimer);
    if (message?.type === "saved") {
        savedSettings = JSON.stringify(settings);
        notice.textContent = "Settings saved.";
        saveNoticeTimer = setTimeout(() => { notice.textContent = ""; }, 2000);
    } else if (message?.type === "error") notice.textContent = message.message;
    update();
});

// ---------------------------------------------------------------------------------------------------------------
// Presets
// ---------------------------------------------------------------------------------------------------------------

let presets = [];
let activePreset = "";
let pendingConfirm = null;
const presetList = $("#preset-list");
const presetName = $("#preset-name");
const presetStatus = $("#preset-status");
const sameName = (a, b) => a.trim().toLowerCase() === b.trim().toLowerCase();
const findPreset = name => presets.find(preset => sameName(preset.name, name));

function pick(source) {
    return Object.fromEntries(presetKeys.map(key => [key, source[key]]));
}

// A preset as read from the registry or a file: a name, and settings checked against the defaults' types.
function validatePreset(value) {
    if (!value || typeof value !== "object" || typeof value.name !== "string" || !value.name.trim()) return null;
    const stored = value.settings && typeof value.settings === "object" ? value.settings : {};
    const clean = {};
    for (const key of presetKeys) {
        const fallback = input.defaults[key];
        clean[key] = typeof stored[key] === typeof fallback ? stored[key] : fallback;
    }
    return {name: value.name.trim().slice(0, 80), settings: clean};
}

function updatePresetIndicator() {
    const preset = activePreset ? findPreset(activePreset) : null;
    const changed = preset && JSON.stringify(pick(settings)) !== JSON.stringify(preset.settings);
    const text = preset ? "Preset: " + preset.name + (changed ? " (changed)" : "") : "";
    $("#preset-indicator").textContent = text;
    $("#preset-active").textContent = preset ? "In use: " + preset.name + (changed ? ", with changes not saved to it." : ".") : "No preset in use.";
}

function renderPresets(selected) {
    const keep = selected ?? presetList.value;
    presetList.replaceChildren(...presets.map(preset => {
        const option = document.createElement("option");
        option.value = preset.name;
        option.textContent = preset.name + (sameName(preset.name, activePreset) ? " (in use)" : "");
        return option;
    }));
    if (keep && findPreset(keep)) presetList.value = findPreset(keep).name;
    const any = Boolean(presetList.value);
    for (const id of ["#preset-load", "#preset-rename", "#preset-delete", "#preset-export"]) $(id).disabled = busy || !any;
    updatePresetIndicator();
}

function askPreset(text, action) {
    pendingConfirm = action;
    $("#preset-confirm-text").textContent = text;
    $("#preset-confirm").hidden = false;
}
function clearPresetConfirm() {
    pendingConfirm = null;
    $("#preset-confirm").hidden = true;
}
$("#preset-confirm-yes").addEventListener("click", () => { const action = pendingConfirm; clearPresetConfirm(); if (action) action(); });
$("#preset-confirm-no").addEventListener("click", clearPresetConfirm);
presetList.addEventListener("change", () => { presetName.value = presetList.value; renderPresets(); });

// Saves the preset list (and, as the add-in does for presets, the current settings).
async function storePresets(text, selected) {
    const message = await run("presets", {PresetsJson: JSON.stringify(presets), ActivePreset: activePreset}, "");
    if (message?.type === "presets") {
        savedSettings = JSON.stringify(settings);
        presetStatus.textContent = text;
    } else if (message) presetStatus.textContent = message.message ?? "The presets couldn't be saved.";
    renderPresets(selected);
}

function putPreset(preset, text) {
    const index = presets.findIndex(existing => sameName(existing.name, preset.name));
    if (index >= 0) presets[index] = preset; else presets.push(preset);
    presets.sort((a, b) => a.name.localeCompare(b.name, undefined, {sensitivity: "base"}));
    return storePresets(text, preset.name);
}

$("#preset-store").addEventListener("click", () => {
    const name = presetName.value.trim();
    if (!name) { presetStatus.textContent = "Type a name for the preset."; return; }
    const save = () => { activePreset = name; putPreset({name, settings: pick(settings)}, "Saved preset " + name + "."); };
    if (findPreset(name)) askPreset("Replace preset " + findPreset(name).name + " with the current settings?", save);
    else save();
});
$("#preset-load").addEventListener("click", () => {
    const preset = findPreset(presetList.value);
    if (!preset) return;
    // Settings that decide what the scan finds: a preset that changes them rescans when Settings is closed.
    const scanKeys = ["IncludeSubassemblies", "AllConfigurations", "FindOtherDrawings", "PlateFlats", "LibraryFolders"];
    const same = (a, b) => Array.isArray(a) || Array.isArray(b) ? JSON.stringify(a ?? []) === JSON.stringify(b ?? []) : Boolean(a) === Boolean(b);
    if (scanKeys.some(key => !same(preset.settings[key], settings[key]))) rescanNeeded = true;
    Object.assign(settings, preset.settings);
    activePreset = preset.name;
    syncControls();
    update();
    storePresets("Loaded preset " + preset.name + ".", preset.name);
});
$("#preset-rename").addEventListener("click", () => {
    const preset = findPreset(presetList.value);
    const name = presetName.value.trim();
    if (!preset || !name) { presetStatus.textContent = "Choose a preset and type its new name."; return; }
    if (findPreset(name) && findPreset(name) !== preset) { presetStatus.textContent = "There's already a preset called " + name + "."; return; }
    if (sameName(activePreset, preset.name)) activePreset = name;
    const old = preset.name;
    preset.name = name;
    presets.sort((a, b) => a.name.localeCompare(b.name, undefined, {sensitivity: "base"}));
    storePresets("Renamed " + old + " to " + name + ".", name);
});
$("#preset-delete").addEventListener("click", () => {
    const preset = findPreset(presetList.value);
    if (!preset) return;
    askPreset("Delete preset " + preset.name + "?", () => {
        presets = presets.filter(existing => existing !== preset);
        if (sameName(activePreset, preset.name)) activePreset = "";
        presetName.value = "";
        storePresets("Deleted preset " + preset.name + ".");
    });
    $("#preset-confirm-yes").textContent = "Delete";
});
$("#preset-export").addEventListener("click", async () => {
    const preset = findPreset(presetList.value);
    if (!preset) return;
    const message = await run("presetExport", {PresetName: preset.name, PresetJson: JSON.stringify(preset, null, 2)}, "");
    if (message?.message) presetStatus.textContent = message.message;
});
$("#preset-import").addEventListener("click", async () => {
    const message = await run("presetImport", {}, "");
    if (message?.type !== "presetFile") { if (message?.message) presetStatus.textContent = message.message; return; }
    let preset = null;
    try { preset = validatePreset(JSON.parse(message.text)); } catch { preset = null; }
    if (!preset) { presetStatus.textContent = message.file + " isn't an Auto Export preset."; return; }
    const add = () => putPreset(preset, "Imported preset " + preset.name + ".");
    if (findPreset(preset.name)) {
        askPreset("Replace preset " + findPreset(preset.name).name + " with the one in " + message.file + "?", add);
        $("#preset-confirm-yes").textContent = "Replace";
    } else add();
});
for (const id of ["#preset-store", "#preset-rename"]) $(id).addEventListener("click", () => { $("#preset-confirm-yes").textContent = "Replace"; });

// ---------------------------------------------------------------------------------------------------------------
// Start
// ---------------------------------------------------------------------------------------------------------------

(async () => {
    input = await invoke("read_settings");
    settings = {...input.defaults, ...input.settings};
    savedSettings = JSON.stringify(settings);
    $("#app-version").textContent = "Version " + input.version;
    $("#dxf-version").replaceChildren(...input.dxfVersions.map(version => {
        const option = document.createElement("option");
        option.value = version.key;
        option.textContent = version.name;
        return option;
    }));
    buildFormatDefaults();
    buildFormatOptions();
    buildFolderNames();
    presets = (input.presets ?? []).map(validatePreset).filter(Boolean);
    activePreset = input.activePreset ?? "";
    syncControls();
    applyScan(input.scan ?? {});
    setHostStatus(input.scan?.message, input.scan ? !input.scan.ok : false);
    update();
    listenToHost();
})();
