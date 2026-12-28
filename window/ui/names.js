// File names and folders: the values a name template can use, and the list of every file an export would write.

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
        .filter(field => !/^(prop|pdm):.+$/i.test(field) && !allowed.includes(field.toLowerCase()));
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
        if (/^pdm:/i.test(field)) {
            const name = field.slice(4);
            value = property(row.pdmMetadata, name) || property(scan.pdmMetadata, name);
        } else if (/^prop:/i.test(field)) {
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

// The four kinds of row with their own default formats (Settings), and the setting that holds each.
const kinds = [
    {key: "assembly", name: "Assemblies", setting: "AssemblyFormats", flats: false},
    {key: "part", name: "Parts", setting: "PartFormats", flats: false},
    {key: "sheet", name: "Sheet-metal parts", setting: "SheetFormats", flats: true},
    {key: "body", name: "Bodies", setting: "BodyFormats", flats: true}
];
const shortNames = {x_t: "x_t", x_b: "x_b", sat: "SAT", wrl: "VRML", "3dxml": "3D XML", "3dpdf": "3D PDF", view_dxf: "2D DXF", view_dwg: "2D DWG", dxfall: "DXF (1 file)", dwgall: "DWG (1 file)", drw: "Drawing", drwall: "Drawing (1 file)"};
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
    const flats = !hasFlat(row) ? [] : multibody(row) ? input.flatFormats.filter(format => format.combined ? canCombine(row) : row.flats.some(flat => !flat.item))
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
