// Loads the window (window/ui) in jsdom with a simulated add-in in place of SolidWorks.
const {JSDOM, VirtualConsole} = require("jsdom");
const fs = require("fs");
const path = require("path");

const ui = path.join(__dirname, "..", "window", "ui");

const formats = [
    {key: "step", name: "STEP", part: ".step", assembly: ".step", folder: "STEP"},
    {key: "iges", name: "IGES", part: ".igs", assembly: ".igs", folder: "IGES"},
    {key: "x_t", name: "Parasolid (x_t)", part: ".x_t", assembly: ".x_t", folder: "Parasolid"},
    {key: "stl", name: "STL", part: ".stl", assembly: ".stl", folder: "STL"},
    {key: "edrawings", name: "eDrawings", part: ".eprt", assembly: ".easm", folder: "eDrawings"},
    {key: "3dpdf", name: "3D PDF", part: ".pdf", assembly: ".pdf", folder: "3D PDF"},
    {key: "view_dxf", name: "DXF (2D views)", part: ".dxf", assembly: ".dxf", folder: "2D DXF"},
    {key: "view_dwg", name: "DWG (2D views)", part: ".dwg", assembly: ".dwg", folder: "2D DWG"}
];

function defaults() {
    return {
        AssemblyFormats: "step", PartFormats: "step", SheetFormats: "step,dxf", BodyFormats: "dxf", NameTemplate: "{name}", FlatNameTemplate: "{name}_{item}", BodyNameTemplate: "{name}_{item}",
        DrawingNameTemplate: "{name}", DrawingFormats: "pdf", FindOtherDrawings: false, DrawingFolders: [], DrawingSubfolders: false,
        OutputLocation: "document", OutputFolder: "", Subfolder: "Exports", FolderPerFormat: true,
        FlatGrouping: "none", Conflict: "replace", StepAP: 214, DxfVersion: "R2000", FlatOptions: 5,
        UncheckToolbox: true, UncheckExcluded: true, IncludeSubassemblies: true, AllConfigurations: false,
        OpenFolder: false, Theme: "white", Font: "Segoe UI",
        DisplayStyle: "edges", Shadows: false, Gloss: false, Cartoon: false, Perspective: false, PartColors: true,
        LabelCombined: true, BendStyling: true, BendLayer: "BEND", BendColor: 1, BendLinetype: "CONTINUOUS", BendLineweight: 25,
        BendNotes: false, BendNoteHeight: 3, BendNoteFormat: "{direction} {angle}\u00B0 R{radius}",
        ExportReport: false, ExportManifest: false, ExportZip: false, FormatOptions: {}, FormatFolders: {}, KeepOnTop: true,
        AutoSaveBeforeExport: false, KeepPdmAddIn: false, TeamPresetsFolder: "",
        CombinePdf: false, PdfWatermark: false, PdfWatermarkText: "PRELIMINARY - {date}",
        PlateFlats: false, LibraryFolders: []
    };
}

// A row as the add-in's scan reports it.
function row(name, extra = {}) {
    const kind = extra.kind ?? "part";
    const configuration = extra.configuration ?? "Default";
    const file = "C:\\Jobs\\" + name + (kind === "assembly" ? ".SLDASM" : ".SLDPRT");
    return {
        key: file.toLowerCase() + "|" + configuration, path: file, title: name + (kind === "assembly" ? ".SLDASM" : ".SLDPRT"),
        name, kind, configuration, configurations: 1, quantity: 1, top: false, toolbox: false, excluded: false,
        isVirtual: false, sheetBodies: 0, material: "", properties: {}, problem: "", flats: [], bodies: [], ...extra
    };
}

function flat(item, thickness, extra = {}) {
    return {item, bodies: 1, ...extra, properties: {"Sheet Metal Thickness": thickness, ...(extra.properties ?? {})}};
}

function scanOf(rows, extra = {}) {
    const top = rows[0];
    return {
        type: "scan", ok: true, message: "Scanned.", document: top?.path ?? "", documentTitle: top?.title ?? "",
        documentFolder: "C:\\Jobs", documentKind: top?.kind ?? "", rows,
        documents: top ? [{key: top.path, title: top.title, kind: top.kind}] : [], ...extra
    };
}

// Opens the window on `scan`. `respond(message)` may return the add-in's reply to a request.
async function openWindow({scan, respond, settings = {}, presets = [], activePreset = ""} = {}) {
    const html = fs.readFileSync(path.join(ui, "index.html"), "utf8").replace(/<script[^>]*src=[^>]*><\/script>/g, "");
    // Scripts run as the page's own (each its own <script>, sharing the page's global scope), so one that uses another
    // before it has loaded fails here as it would in the window. Their errors fail the test.
    const scriptErrors = [];
    const virtualConsole = new VirtualConsole();
    virtualConsole.on("jsdomError", error => {
        if (/^Uncaught/.test(error.message)) scriptErrors.push(error.detail ?? error);
        else if (!/Not implemented/.test(error.message)) console.error(error);
    });
    const dom = new JSDOM(html, {runScripts: "dangerously", pretendToBeVisual: true, url: "http://localhost/", virtualConsole});
    const window = dom.window;
    // jsdom has no canvas: the viewer falls back to drawing nothing, but still shows and hides.
    window.HTMLCanvasElement.prototype.getContext = () => null;
    const data = {
        version: "0.1.0", settings: {...defaults(), ...settings}, defaults: defaults(), formats,
        flatFormats: [{key: "dxf", name: "DXF", extension: ".dxf", combined: false, base: "dxf", folder: "DXF"},
            {key: "dwg", name: "DWG", extension: ".dwg", combined: false, base: "dwg", folder: "DWG"},
            {key: "drw", name: "Drawing", extension: ".slddrw", combined: false, base: "drw", folder: "Flat pattern drawings"},
            {key: "dxfall", name: "DXF, all in one", extension: ".dxf", combined: true, base: "dxf", folder: "DXF"},
            {key: "dwgall", name: "DWG, all in one", extension: ".dwg", combined: true, base: "dwg", folder: "DWG"},
            {key: "drwall", name: "Drawing, all in one", extension: ".slddrw", combined: true, base: "drw", folder: "Flat pattern drawings"}],
        drawingFormats: [{key: "pdf", name: "PDF", extension: ".pdf", folder: "PDF"}, {key: "dxf", name: "DXF", extension: ".dxf", folder: "Drawing DXF"},
            {key: "dwg", name: "DWG", extension: ".dwg", folder: "Drawing DWG"}, {key: "edrw", name: "eDrawings", extension: ".edrw", folder: "eDrawings"}],
        dxfVersions: [{key: "R12", name: "R12"}, {key: "R2000", name: "R2000-2002"}, {key: "R2018", name: "R2018 and later"}],
        formatOptions: [
            {key: "stl.units", group: "STL", label: "Units", hint: "", formats: ["stl"], choices: [{value: 0, label: "Millimeters"}, {value: 3, label: "Inches"}]},
            {key: "parasolid.version", group: "Parasolid", label: "Version", hint: "Older programs may need an older version.", formats: ["x_t", "x_b"],
                choices: [{value: 0, label: "Latest"}, {value: 30, label: "29.0"}]}],
        presets, activePreset, scan: scan ?? scanOf([])
    };
    const sent = [];
    const onTop = [];
    const queue = [];
    let waiting = null;
    let closed = false;
    const push = message => {
        if (waiting) { const deliver = waiting; waiting = null; deliver(message); }
        else queue.push(message);
    };
    window.__TAURI__ = {core: {invoke: async (command, args) => {
        if (command === "read_settings") return JSON.parse(JSON.stringify(data));
        if (command === "next_message") return queue.length ? queue.shift() : new Promise(resolve => { waiting = resolve; });
        if (command === "cancel") { closed = true; return; }
        if (command === "set_on_top") { onTop.push(args.on); return; }
        if (command === "send_to_host") {
            const message = JSON.parse(JSON.stringify(args.message));
            sent.push(message);
            let reply = respond?.(message);
            if (!reply && message.Action === "preview") reply = {type: "preview", key: message.RowKey, image: ""};
            if (reply) setTimeout(() => push({requestId: message.RequestId, ...reply}), 2);
        }
    }}};
    // The page's scripts, in the order index.html loads them.
    const scripts = [...fs.readFileSync(path.join(ui, "index.html"), "utf8").matchAll(/<script src="([^"]+)"/g)].map(match => match[1]);
    for (const script of scripts) {
        const element = window.document.createElement("script");
        element.textContent = fs.readFileSync(path.join(ui, script), "utf8");
        window.document.head.append(element);
        if (scriptErrors.length) throw new Error(script + ": " + scriptErrors[0]);
    }
    const $ = selector => window.document.querySelector(selector);
    const $$ = selector => [...window.document.querySelectorAll(selector)];
    const fire = (element, type) => element.dispatchEvent(new window.Event(type, {bubbles: true}));
    const tick = (ms = 30) => new Promise(resolve => setTimeout(resolve, ms));
    await tick();
    const rowElement = name => $$("#rows tr").find(tr => tr.cells[1].textContent === name);
    return {
        window, $, $$, fire, tick, sent, push, onTop,
        isClosed: () => closed,
        last: action => sent.filter(message => !action || message.Action === action).at(-1),
        names: () => $$("#rows tr").map(tr => tr.cells[1].textContent),
        row: rowElement,
        files: name => {
            const tr = rowElement(name);
            return tr ? Array.from(window.eval(`(() => { const row = rows.find(r => r.key === ${JSON.stringify(tr.dataset.key)}); return row ? outputsFor(row).map(o => o.name + o.extension) : []; })()`)) : [];
        },
        // The row's Formats button text, and its Formats menu.
        formats: name => rowElement(name).cells[5].querySelector("button").textContent,
        openFormats: name => rowElement(name).cells[5].querySelector("button").click(),
        setFormat: (name, key, on) => {
            rowElement(name).cells[5].querySelector("button").click();
            const box = $(`#format-menu input[data-format="${key}"]`);
            box.checked = on;
            fire(box, "change");
            $("#format-menu").hidden = true;
        },
        // A multibody part's "Each body" box for a format.
        setEach: (name, key, on) => {
            rowElement(name).cells[5].querySelector("button").click();
            const box = $(`#format-menu input[data-each="${key}"]`);
            box.checked = on;
            fire(box, "change");
            $("#format-menu").hidden = true;
        },
        checked: name => rowElement(name).cells[0].querySelector("input").checked,
        // Settings > Export options: the formats a kind of row starts with.
        setDefault: (kind, key, on) => {
            const box = $(`#defaults-body input[data-kind="${kind}"][data-format="${key}"]`);
            box.checked = on;
            fire(box, "change");
        },
        check: (name, on) => { const box = rowElement(name).cells[0].querySelector("input"); box.checked = on; fire(box, "change"); },
        type: (element, value) => { element.value = value; fire(element, "input"); },
        choose: (name, value) => { const radio = $(`input[name="${name}"][value="${value}"]`); radio.checked = true; fire(radio, "change"); },
        select: (element, value) => { element.value = value; fire(element, "change"); },
        toggle: (element, on) => { element.checked = on; fire(element, "change"); },
        format: (key, on) => { const box = $(`#format-choices input[data-format="${key}"]`); box.checked = on; fire(box, "change"); },
        filter: key => $$("#kind-filters button").find(button => button.dataset.filter === key).click()
    };
}

// A drawing as the scan reports it, of the rows with these keys.
function drawing(name, models) {
    const path = "C:\\Jobs\\" + name + ".SLDDRW";
    return {key: path.toLowerCase() + "|drawing", path, title: name + ".SLDDRW", name, models};
}

// A body of a multibody part as the scan reports it: a cut-list item (or a solid body) with its properties.
function body(item, extra = {}) {
    return {item, bodies: 1, sheet: false, material: "", properties: {}, ...extra};
}

module.exports = {openWindow, row, flat, body, drawing, scanOf, defaults};
