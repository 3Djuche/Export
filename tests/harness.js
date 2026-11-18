// Loads the window (window/ui) in jsdom with a simulated add-in in place of SolidWorks.
const {JSDOM} = require("jsdom");
const fs = require("fs");
const path = require("path");

const ui = path.join(__dirname, "..", "window", "ui");

const formats = [
    {key: "step", name: "STEP", part: ".step", assembly: ".step", folder: "STEP"},
    {key: "iges", name: "IGES", part: ".igs", assembly: ".igs", folder: "IGES"},
    {key: "x_t", name: "Parasolid (x_t)", part: ".x_t", assembly: ".x_t", folder: "Parasolid"},
    {key: "stl", name: "STL", part: ".stl", assembly: ".stl", folder: "STL"},
    {key: "edrawings", name: "eDrawings", part: ".eprt", assembly: ".easm", folder: "eDrawings"}
];

function defaults() {
    return {
        Formats: "step", FlatFormat: "dxf", NameTemplate: "{name}", FlatNameTemplate: "{name}_{item}",
        OutputLocation: "document", OutputFolder: "", Subfolder: "Exports", FolderPerFormat: true,
        FlatGrouping: "none", Conflict: "replace", StepAP: 214, DxfVersion: "R2000", FlatOptions: 5,
        UncheckToolbox: true, UncheckExcluded: true, IncludeSubassemblies: true, AllConfigurations: false,
        OpenFolder: false, Theme: "white", Font: "Segoe UI"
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
        isVirtual: false, sheetBodies: 0, material: "", properties: {}, problem: "", flats: [], ...extra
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
    const dom = new JSDOM(html, {runScripts: "outside-only", pretendToBeVisual: true, url: "http://localhost/"});
    const window = dom.window;
    const data = {
        version: "0.1.0", settings: {...defaults(), ...settings}, defaults: defaults(), formats,
        flatFormats: [{key: "dxf", name: "DXF", extension: ".dxf"}, {key: "dwg", name: "DWG", extension: ".dwg"}],
        dxfVersions: [{key: "R12", name: "R12"}, {key: "R2000", name: "R2000-2002"}, {key: "R2018", name: "R2018 and later"}],
        presets, activePreset, scan: scan ?? scanOf([])
    };
    const sent = [];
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
        if (command === "send_to_host") {
            const message = JSON.parse(JSON.stringify(args.message));
            sent.push(message);
            let reply = respond?.(message);
            if (!reply && message.Action === "preview") reply = {type: "preview", key: message.RowKey, image: ""};
            if (reply) setTimeout(() => push({requestId: message.RequestId, ...reply}), 2);
        }
    }}};
    window.eval(fs.readFileSync(path.join(ui, "window.js"), "utf8"));
    const $ = selector => window.document.querySelector(selector);
    const $$ = selector => [...window.document.querySelectorAll(selector)];
    const fire = (element, type) => element.dispatchEvent(new window.Event(type, {bubbles: true}));
    const tick = (ms = 30) => new Promise(resolve => setTimeout(resolve, ms));
    await tick();
    const rowElement = name => $$("#rows tr").find(tr => tr.cells[1].textContent === name);
    return {
        window, $, $$, fire, tick, sent, push,
        isClosed: () => closed,
        last: action => sent.filter(message => !action || message.Action === action).at(-1),
        names: () => $$("#rows tr").map(tr => tr.cells[1].textContent),
        row: rowElement,
        files: name => [...rowElement(name).cells[5].querySelectorAll(".row-files:not(.more)")].map(span => span.textContent),
        check: (name, on) => { const box = rowElement(name).cells[0].querySelector("input"); box.checked = on; fire(box, "change"); },
        type: (element, value) => { element.value = value; fire(element, "input"); },
        choose: (name, value) => { const radio = $(`input[name="${name}"][value="${value}"]`); radio.checked = true; fire(radio, "change"); },
        select: (element, value) => { element.value = value; fire(element, "change"); },
        toggle: (element, on) => { element.checked = on; fire(element, "change"); },
        format: (key, on) => { const box = $(`#format-choices input[data-format="${key}"]`); box.checked = on; fire(box, "change"); },
        filter: key => $$("#kind-filters button").find(button => button.dataset.filter === key).click()
    };
}

module.exports = {openWindow, row, flat, scanOf, defaults};
