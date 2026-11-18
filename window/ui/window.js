const invoke = window.__TAURI__.core.invoke;
const $ = selector => document.querySelector(selector);
const $$ = selector => [...document.querySelectorAll(selector)];

// ---------------------------------------------------------------------------------------------------------------
// State
// ---------------------------------------------------------------------------------------------------------------

let input;                    // everything the add-in sent when the window opened
let settings;                 // the settings as shown, saved or not
let savedSettings = "";       // the settings as last saved (JSON), to tell whether Save settings has anything to do
let scan = {document: "", documentTitle: "", documentFolder: "", documentKind: ""};
let documents = [];           // parts and assemblies open in SolidWorks: {key, title, kind}
let rows = [];                // what the scan found: one row per part or assembly and configuration
const checked = new Set();    // row keys to export
let filter = "all";           // rows shown: all, assembly, part or sheet
let focusedKey = null;        // the row shown in the details pane
let busy = false;
let rescanNeeded = false;     // a scanning setting changed on the Settings page
let lastFolder = "";          // where the last export wrote, for Open folder
const previews = new Map();   // row key -> PNG data URL ("" for none)
const previewsAsked = new Set();
let results = new Map();      // lower-cased file path -> {status, file, message} from the last export
let planned = {outputs: [], errors: []};

const formatKeys = () => input.formats.map(format => format.key);
// Settings a preset keeps: everything except the window's look.
const presetKeys = ["Formats", "FlatFormat", "NameTemplate", "FlatNameTemplate", "OutputLocation", "OutputFolder", "Subfolder",
    "FolderPerFormat", "FlatGrouping", "Conflict", "StepAP", "DxfVersion", "FlatOptions", "UncheckToolbox", "UncheckExcluded",
    "IncludeSubassemblies", "AllConfigurations", "OpenFolder"];

// ---------------------------------------------------------------------------------------------------------------
// File names
// ---------------------------------------------------------------------------------------------------------------

const invalidCharacters = /[<>:"/\\|?*\u0000-\u001f]/g;
const commonFields = ["name", "config", "qty", "material", "description"];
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

// The values a template can use for a row, or for one of its flat patterns.
function fieldValues(row, flat) {
    const values = {
        name: row.name, config: row.configuration, qty: String(row.quantity ?? 1), material: row.material ?? "",
        description: property(row.properties, "Description")
    };
    if (flat) {
        values.item = (row.flats?.length ?? 0) > 1 ? flat.item : "";
        values.thickness = property(flat.properties, "Sheet Metal Thickness");
        values.length = property(flat.properties, "Bounding Box Length");
        values.width = property(flat.properties, "Bounding Box Width");
        values.material = property(flat.properties, "Material") || values.material;
        values.description = property(flat.properties, "Description") || values.description;
        values.qty = String((flat.bodies || 1) * (row.quantity ?? 1));
    }
    return values;
}

// The fields in a template this kind of file doesn't have, for the error message.
function unknownFields(template, flat) {
    const allowed = flat ? [...commonFields, ...flatFields] : commonFields;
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
        if (/^prop:/i.test(field)) value = property(flat?.properties, field.slice(5)) || property(row.properties, field.slice(5));
        else value = values[field.toLowerCase()];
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

function flatFolder(row, flat) {
    if (settings.FlatGrouping === "none") return "";
    const values = fieldValues(row, flat);
    const thickness = cleanValue(values.thickness) || "Unknown thickness";
    if (settings.FlatGrouping === "thickness") return thickness;
    return [cleanValue(values.material) || "No material", thickness].join(" ");
}

function enabledFormats() {
    const wanted = String(settings.Formats ?? "").split(",").map(key => key.trim());
    return input.formats.filter(format => wanted.includes(format.key));
}

// Every file the export would write, in order, with names made unique, and anything stopping the export.
function plan() {
    const errors = [];
    const outputs = [];
    const badModel = unknownFields(settings.NameTemplate, false);
    const badFlat = unknownFields(settings.FlatNameTemplate, true);
    if (badModel.length) errors.push("File names: " + badModel.map(field => "{" + field + "}").join(" ") +
        (badModel.every(field => flatFields.includes(field.toLowerCase())) ? " can only be used in flat-pattern names." : " isn't a field."));
    if (badFlat.length && settings.FlatFormat !== "none")
        errors.push("Flat-pattern names: " + badFlat.map(field => "{" + field + "}").join(" ") + " isn't a field.");
    const root = exportRoot();
    if (root.error) errors.push(root.error);
    const folder = root.folder ?? "";
    const formats = enabledFormats();
    const flatFormat = input.flatFormats.find(format => format.key === settings.FlatFormat);
    for (const row of rows) {
        if (!checked.has(row.key)) continue;
        for (const format of formats) {
            outputs.push({row, kind: "model", format: format.key, item: "", label: format.name,
                folder: joinPath(folder, settings.FolderPerFormat ? format.folder : ""),
                name: renderName(settings.NameTemplate, row), extension: row.kind === "assembly" ? format.assembly : format.part});
        }
        if (flatFormat && row.kind === "part") {
            for (const flat of row.flats ?? []) {
                outputs.push({row, kind: "flat", format: flatFormat.key, item: flat.item, flat, label: flatFormat.name,
                    folder: joinPath(folder, settings.FolderPerFormat ? flatFormat.name : "", flatFolder(row, flat)),
                    name: renderName(settings.FlatNameTemplate, row, flat), extension: flatFormat.extension});
            }
        }
    }
    // Two files with one name: the later one gets its configuration added, and failing that a number.
    const used = new Set();
    for (const output of outputs) {
        const path = name => joinPath(output.folder, name + output.extension);
        let name = output.name;
        if (used.has(path(name).toLowerCase()) && output.row.configuration) name = output.name + "_" + cleanValue(output.row.configuration);
        for (let number = 2; used.has(path(name).toLowerCase()); number++) name = output.name + " (" + number + ")";
        output.name = name;
        output.file = path(name);
        used.add(output.file.toLowerCase());
    }
    return {outputs, errors};
}

// ---------------------------------------------------------------------------------------------------------------
// The table
// ---------------------------------------------------------------------------------------------------------------

const filterKeys = ["all", "assembly", "part", "sheet"];
const filterLabels = {all: "All", assembly: "Assemblies", part: "Parts", sheet: "Sheet metal"};
const filterIcons = {all: "all.svg", assembly: "assembly.svg", part: "part.svg", sheet: "sheet-metal.svg"};

function matchesFilter(row, key) {
    if (key === "assembly") return row.kind === "assembly";
    if (key === "part") return row.kind === "part";
    if (key === "sheet") return (row.flats?.length ?? 0) > 0;
    return true;
}

function outputsFor(row) {
    return planned.outputs.filter(output => output.row === row);
}

function visibleRows() {
    const words = $("#search").value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const checkedOnly = $("#checked-only").checked;
    return rows.filter(row => {
        if (!matchesFilter(row, filter)) return false;
        if (checkedOnly && !checked.has(row.key)) return false;
        if (!words.length) return true;
        const text = [row.title, row.name, row.configuration, row.path, row.material,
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
    if (row.kind === "assembly") return tag(row.top ? "Assembly" : "Sub-assembly", "", "assembly.svg");
    if (row.flats?.length) return tag("Sheet metal", "", "sheet-metal.svg");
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

function renderRows() {
    const body = $("#rows");
    const shown = visibleRows();
    body.replaceChildren(...shown.map(row => {
        const tr = document.createElement("tr");
        tr.dataset.key = row.key;
        tr.classList.toggle("focused", row.key === focusedKey);
        tr.classList.toggle("unchecked", !checked.has(row.key));

        const select = document.createElement("td");
        const box = document.createElement("input");
        box.type = "checkbox";
        box.checked = checked.has(row.key);
        box.setAttribute("aria-label", "Export " + row.title);
        box.addEventListener("click", event => event.stopPropagation());
        box.addEventListener("change", () => {
            if (box.checked) checked.add(row.key); else checked.delete(row.key);
            update();
        });
        select.append(box);

        const name = document.createElement("td");
        const title = document.createElement("span");
        title.className = "item-name";
        title.textContent = row.name;
        title.title = row.path || row.title;
        name.append(title);

        const kind = document.createElement("td");
        kind.append(kindTag(row));
        const configuration = document.createElement("td");
        configuration.textContent = row.configuration;
        const quantity = document.createElement("td");
        quantity.className = "numeric";
        quantity.textContent = row.quantity;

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

        tr.append(select, name, kind, configuration, quantity, files, notes);
        tr.addEventListener("click", () => focusRow(row.key));
        return tr;
    }));

    const empty = $("#empty-note");
    empty.hidden = shown.length > 0;
    empty.textContent = rows.length ? "Nothing matches the filters." : emptyText();

    const shownChecked = shown.filter(row => checked.has(row.key)).length;
    const all = $("#select-all");
    all.checked = shown.length > 0 && shownChecked === shown.length;
    all.indeterminate = shownChecked > 0 && shownChecked < shown.length;
    all.disabled = shown.length === 0;
    const checkedRows = rows.filter(row => checked.has(row.key)).length;
    $("#selection-count").textContent = rows.length ? checkedRows + " of " + rows.length + " checked" : "";
}

function emptyText() {
    if (scan.document) return scan.documentTitle + " has nothing to export.";
    return documents.length ? "Choose a part or assembly from the list, or click Refresh to load the active one."
        : "No parts or assemblies are open. Open one in SolidWorks, then click Refresh.";
}

function renderFilters() {
    const container = $("#kind-filters");
    container.replaceChildren(...filterKeys.map(key => {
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

    fact(facts, "File", row.path || "Not saved yet");
    fact(facts, "Configuration", row.configurations > 1 ? row.configuration + " (one of " + row.configurations + ")" : row.configuration);
    fact(facts, "Quantity", String(row.quantity));
    fact(facts, "Material", row.material);
    fact(facts, "Description", property(row.properties, "Description"));
    fact(facts, "Sheet metal", row.flats?.length ? row.flats.length + (row.flats.length === 1 ? " flat pattern" : " flat patterns") : "");

    if (row.flats?.length) {
        $("#details-flats").hidden = false;
        $("#flat-rows").replaceChildren(...row.flats.map(flat => {
            const tr = document.createElement("tr");
            for (const [text, numeric] of [[flat.item || "(whole part)", false],
                [property(flat.properties, "Sheet Metal Thickness"), false], [String((flat.bodies || 1) * row.quantity), true]]) {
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
                note.textContent = {ok: "\u2713 Exported" + (result.file.toLowerCase() !== output.file.toLowerCase() ? " as " + result.file : ""),
                    skipped: "Skipped: " + result.message, failed: "\u2717 " + result.message, canceled: "Not exported (stopped)"}[result.status] ?? result.message;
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

// The preview saved in the file, asked for once per row.
async function showPreview(row) {
    const image = $("#preview");
    const none = $("#no-preview");
    const show = url => {
        image.hidden = !url;
        none.hidden = Boolean(url);
        if (url) image.src = url; else image.removeAttribute("src");
        none.textContent = row ? "No preview" : "";
    };
    if (!row) { show(""); return; }
    if (previews.has(row.key)) { show(previews.get(row.key)); return; }
    show("");
    none.textContent = "Loading preview...";
    if (previewsAsked.has(row.key)) return;
    previewsAsked.add(row.key);
    const reply = await request("preview", {RowKey: row.key});
    previewsAsked.delete(row.key);
    const url = reply?.type === "preview" && reply.image ? "data:image/png;base64," + reply.image : "";
    if (reply?.type === "preview") previews.set(row.key, url);
    if (focusedKey === row.key) show(previews.get(row.key) ?? "");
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
    exportButton.textContent = count ? "Export " + count + (count === 1 ? " file" : " files") : "Export";
    exportButton.disabled = busy || !scan.document || count === 0 || planned.errors.length > 0;
    const status = $("#status");
    status.textContent = scan.document ? planned.errors.join(" ") : "";
    if (!planned.errors.length && scan.document && rows.length && count === 0)
        $("#status").textContent = checked.size === 0 ? "" : "Choose a 3D format or flat patterns to export.";
    $("#name-template").classList.toggle("invalid", unknownFields(settings.NameTemplate, false).length > 0);
    $("#flat-template").classList.toggle("invalid", unknownFields(settings.FlatNameTemplate, true).length > 0);
    $("#flat-template").disabled = settings.FlatFormat === "none";
    const custom = settings.OutputLocation === "custom";
    $("#output-folder").disabled = !custom;
    $("#browse").disabled = busy || !custom;
    for (const control of ["#refresh", "#all-configurations", "#open-folder"]) $(control).disabled = busy;
    $("#document-select").disabled = busy || documents.length === 0;
    $("#save").disabled = busy || JSON.stringify(settings) === savedSettings;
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
    if (message.type === "progress") {
        const progress = $("#progress");
        progress.hidden = false;
        progress.max = message.total;
        progress.value = message.done;
        setHostStatus("Exported " + message.done + " of " + message.total + (message.file ? ": " + message.file.split("\\").pop() : ""));
        restartStopTimer();
        return;
    }
    if (message.type !== "documents") return;
    const wasFocused = document.activeElement === $("#document-select");
    documents = message.documents ?? [];
    if (message.closed) {
        scan = {document: "", documentTitle: "", documentFolder: "", documentKind: ""};
        rows = [];
        checked.clear();
        focusedKey = null;
    }
    renderDocuments();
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

function defaultChecked(row) {
    return !(settings.UncheckToolbox && row.toolbox) && !(settings.UncheckExcluded && row.excluded);
}

// A new scan replaces the rows. Rescanning the same document keeps what was checked.
function applyScan(message) {
    const same = Boolean(message.document) && message.document === scan.document;
    const previous = same ? new Map(rows.map(row => [row.key, checked.has(row.key)])) : new Map();
    scan = {document: message.document ?? "", documentTitle: message.documentTitle ?? "", documentFolder: message.documentFolder ?? "",
        documentKind: message.documentKind ?? ""};
    documents = message.documents ?? documents;
    rows = message.rows ?? [];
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
    for (const row of visibleRows()) if (on) checked.add(row.key); else checked.delete(row.key);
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

async function exportFiles() {
    if (busy) return;
    planned = plan();
    if (planned.errors.length || !planned.outputs.length) { update(); return; }
    const outputs = planned.outputs;
    const Outputs = outputs.map(output => ({Row: output.row.key, Kind: output.kind, Format: output.format, Item: output.item, File: output.file}));
    const progress = $("#progress");
    progress.max = outputs.length;
    progress.value = 0;
    progress.hidden = false;
    $("#stop-export").hidden = false;
    $("#stop-export").disabled = false;
    try {
        const message = await run("export", {Outputs},
            "Exporting " + outputs.length + (outputs.length === 1 ? " file" : " files") + "... SolidWorks is busy until it finishes.");
        if (message?.type === "exported") {
            results = new Map();
            message.results.forEach((result, index) => { if (Outputs[index]) results.set(Outputs[index].File.toLowerCase(), result); });
            lastFolder = message.folder || lastFolder;
            savedSettings = JSON.stringify(settings);
            setHostStatus([message.message, message.warning].filter(Boolean).join(" "), !message.ok || Boolean(message.warning));
        }
    } finally {
        progress.hidden = true;
        $("#stop-export").hidden = true;
        update();
    }
}

$("#export").addEventListener("click", exportFiles);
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

function buildFormatChoices() {
    $("#format-choices").replaceChildren(...input.formats.map(format => {
        const label = document.createElement("label");
        label.className = "check";
        const box = document.createElement("input");
        box.type = "checkbox";
        box.dataset.format = format.key;
        box.addEventListener("change", () => {
            const wanted = new Set(String(settings.Formats ?? "").split(",").filter(Boolean));
            if (box.checked) wanted.add(format.key); else wanted.delete(format.key);
            settings.Formats = formatKeys().filter(key => wanted.has(key)).join(",");
            update();
        });
        label.append(box, format.name);
        label.title = format.part === format.assembly ? format.part : format.part + " for parts, " + format.assembly + " for assemblies";
        return label;
    }));
}

const textSettings = {"#name-template": "NameTemplate", "#flat-template": "FlatNameTemplate", "#output-folder": "OutputFolder", "#subfolder": "Subfolder"};
for (const [selector, key] of Object.entries(textSettings))
    $(selector).addEventListener("input", () => { settings[key] = $(selector).value; update(); });
$("#flat-format").addEventListener("change", () => { settings.FlatFormat = $("#flat-format").value; update(); });
$("#output-location").addEventListener("change", () => { settings.OutputLocation = $("#output-location").value; update(); });
$("#all-configurations").addEventListener("change", () => {
    settings.AllConfigurations = $("#all-configurations").checked;
    run("refresh", {}, "Scanning...");
});
$("#reset").addEventListener("click", () => {
    for (const key of ["Formats", "FlatFormat", "NameTemplate", "FlatNameTemplate", "OutputLocation", "OutputFolder", "Subfolder"])
        settings[key] = input.defaults[key];
    syncControls();
    update();
});

// Puts every control in step with `settings`.
function syncControls() {
    const formats = String(settings.Formats ?? "").split(",");
    for (const box of $$("#format-choices input")) box.checked = formats.includes(box.dataset.format);
    $("#flat-format").value = settings.FlatFormat;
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
    applyTheme(settings.Theme);
    applyFont(settings.Font);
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
$("#include-subassemblies").addEventListener("change", () => {
    settings.IncludeSubassemblies = $("#include-subassemblies").checked;
    rescanNeeded = true;
    update();
});
// Unchecking Toolbox parts or BOM-excluded components applies to the rows already listed.
for (const [selector, key, flag] of [["#uncheck-toolbox", "UncheckToolbox", "toolbox"], ["#uncheck-excluded", "UncheckExcluded", "excluded"]]) {
    $(selector).addEventListener("change", () => {
        settings[key] = $(selector).checked;
        for (const row of rows) if (row[flag]) { if (defaultChecked(row)) checked.add(row.key); else checked.delete(row.key); }
        update();
    });
}
$("#open-folder-after").addEventListener("change", () => { settings.OpenFolder = $("#open-folder-after").checked; update(); });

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
    if (rescanNeeded && scan.documentKind === "assembly") { rescanNeeded = false; run("refresh", {}, "Scanning..."); }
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
    buildFormatChoices();
    presets = (input.presets ?? []).map(validatePreset).filter(Boolean);
    activePreset = input.activePreset ?? "";
    syncControls();
    applyScan(input.scan ?? {});
    setHostStatus(input.scan?.message, input.scan ? !input.scan.ok : false);
    update();
    listenToHost();
})();
