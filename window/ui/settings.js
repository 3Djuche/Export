// The Settings page and presets.

for (const radio of $$('input[name="step-ap"]'))
    radio.addEventListener("change", () => { if (radio.checked) { settings.StepAP = Number(radio.value); update(); } });
$("#fast-step").addEventListener("change", () => {
    settings.FastStep = $("#fast-step").checked;
    for (const radio of $$('input[name="step-ap"]')) radio.disabled = settings.FastStep;
    update();
});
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
// Additional drawing search folders (absolute, or relative to each model's folder). Changing them scans again.
function renderDrawingFolders() {
    const folders = settings.DrawingFolders ?? [];
    $("#drawing-folders-none").hidden = folders.length > 0;
    $("#drawing-folders").replaceChildren(...folders.map((folder, index) => {
        const item = document.createElement("li");
        const text = document.createElement("span");
        text.textContent = folder;
        text.title = folder;
        const remove = document.createElement("button");
        remove.type = "button";
        remove.textContent = "Remove";
        remove.setAttribute("aria-label", "Remove " + folder);
        remove.addEventListener("click", () => {
            settings.DrawingFolders = folders.filter((_, other) => other !== index);
            rescanNeeded = true;
            renderDrawingFolders();
            update();
        });
        item.append(text, remove);
        return item;
    }));
}
function addDrawingFolder(folder) {
    const clean = (folder ?? "").trim().replace(/[\\/]+$/, "");
    if (!clean) return;
    const folders = settings.DrawingFolders ?? [];
    if (!folders.some(existing => existing.toLowerCase() === clean.toLowerCase())) {
        settings.DrawingFolders = [...folders, clean];
        rescanNeeded = true;
    }
    renderDrawingFolders();
    update();
}
$("#add-drawing-folder-text").addEventListener("click", () => {
    const field = $("#drawing-folder-input");
    addDrawingFolder(field.value);
    field.value = "";
});
$("#drawing-folder-input").addEventListener("keydown", event => {
    if (event.key !== "Enter") return;
    event.preventDefault();
    const field = $("#drawing-folder-input");
    addDrawingFolder(field.value);
    field.value = "";
});
$("#browse-drawing-folder").addEventListener("click", async () => {
    const message = await run("browse", {Folder: (settings.DrawingFolders ?? []).at(-1) || scan.documentFolder, Purpose: "drawings"}, "");
    if (message?.type !== "folder" || !message.path) return;
    addDrawingFolder(message.path);
});
$("#drawing-subfolders").addEventListener("change", () => {
    settings.DrawingSubfolders = $("#drawing-subfolders").checked;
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
$("#direct-dxf").addEventListener("change", () => { settings.DirectDxf = $("#direct-dxf").checked; update(); });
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
$("#export-in-my-solidworks").addEventListener("change", () => {
    settings.ExportInMySolidWorks = $("#export-in-my-solidworks").checked;
    $("#background-workers").disabled = settings.ExportInMySolidWorks;
    $("#auto-save-before-export").disabled = settings.ExportInMySolidWorks;
    $("#keep-pdm-addin").disabled = settings.ExportInMySolidWorks;
    update();
});
$("#auto-save-before-export").addEventListener("change", () => { settings.AutoSaveBeforeExport = $("#auto-save-before-export").checked; update(); });
$("#keep-pdm-addin").addEventListener("change", () => { settings.KeepPdmAddIn = $("#keep-pdm-addin").checked; update(); });
$("#use-export-cache").addEventListener("change", () => { settings.UseExportCache = $("#use-export-cache").checked; update(); });
$("#background-workers").addEventListener("change", () => {
    const n = Math.floor(Number($("#background-workers").value));
    settings.BackgroundWorkers = n >= 1 && n <= 4 ? n : 1;
    update();
});
$("#label-combined").addEventListener("change", () => { settings.LabelCombined = $("#label-combined").checked; update(); });
$("#export-report").addEventListener("change", () => { settings.ExportReport = $("#export-report").checked; update(); });
$("#export-manifest").addEventListener("change", () => { settings.ExportManifest = $("#export-manifest").checked; update(); });
$("#export-zip").addEventListener("change", () => { settings.ExportZip = $("#export-zip").checked; update(); });
$("#combine-pdf").addEventListener("change", () => { settings.CombinePdf = $("#combine-pdf").checked; update(); });
$("#pdf-watermark").addEventListener("change", () => {
    settings.PdfWatermark = $("#pdf-watermark").checked;
    $("#pdf-watermark-text").disabled = !settings.PdfWatermark;
    update();
});
$("#pdf-watermark-text").addEventListener("input", () => { settings.PdfWatermarkText = $("#pdf-watermark-text").value; update(); });
$("#check-dxf").addEventListener("change", () => { settings.CheckDxf = $("#check-dxf").checked; update(); });
$("#notify-done").addEventListener("change", () => { settings.NotifyWhenDone = $("#notify-done").checked; update(); });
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
    ["#bend-linetype", "BendLinetype", "text"], ["#bend-lineweight", "BendLineweight", "number"],
    ["#bend-split-direction", "BendSplitDirection", "check"], ["#bend-down-layer", "BendDownLayer", "text"],
    ["#bend-down-color", "BendDownColor", "number"], ["#bend-down-linetype", "BendDownLinetype", "text"],
    ["#bend-notes", "BendNotes", "check"], ["#bend-note-format", "BendNoteFormat", "text"], ["#bend-note-height", "BendNoteHeight", "number"]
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
    for (const selector of ["#bend-layer", "#bend-color", "#bend-linetype", "#bend-lineweight", "#bend-split-direction"])
        $(selector).disabled = !bendLines || !settings.BendStyling;
    for (const selector of ["#bend-down-layer", "#bend-down-color", "#bend-down-linetype"])
        $(selector).disabled = !bendLines || !settings.BendStyling || !settings.BendSplitDirection;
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
$("#save-diagnostics").addEventListener("click", async () => {
    const message = await run("diagnostics", {}, "Collecting diagnostics...");
    const notice = $("#save-status");
    clearTimeout(saveNoticeTimer);
    if (message?.message) notice.textContent = message.message;
});

let presets = [];
let activePreset = "";
let pendingConfirm = null;
const presetList = $("#preset-list");
const presetName = $("#preset-name");
const presetStatus = $("#preset-status");
const sameName = (a, b) => a.trim().toLowerCase() === b.trim().toLowerCase();
const findPreset = name => presets.find(preset => !preset.shared && sameName(preset.name, name)) || presets.find(preset => sameName(preset.name, name));
const findPersonalPreset = name => presets.find(preset => !preset.shared && sameName(preset.name, name));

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
        if (Array.isArray(fallback)) clean[key] = Array.isArray(stored[key]) ? [...stored[key]] : [...fallback];
        else clean[key] = typeof stored[key] === typeof fallback ? stored[key] : fallback;
    }
    return {name: value.name.trim().slice(0, 80), settings: clean, shared: Boolean(value.shared)};
}

function updatePresetIndicator() {
    const preset = activePreset ? findPreset(activePreset) : null;
    const changed = preset && JSON.stringify(pick(settings)) !== JSON.stringify(preset.settings);
    const text = preset ? "Preset: " + preset.name + (changed ? " (changed)" : "") : "";
    $("#preset-indicator").textContent = text;
    $("#preset-active").textContent = preset ? "In use: " + preset.name + (preset.shared ? " [Team]" : "") + (changed ? ", with changes not saved to it." : ".") : "No preset in use.";
}

function renderPresets(selected) {
    const keep = selected ?? presetList.value;
    presetList.replaceChildren(...presets.map(preset => {
        const option = document.createElement("option");
        option.value = preset.shared ? "team:" + preset.name : preset.name;
        option.textContent = preset.name + (preset.shared ? " [Team]" : "") + (sameName(preset.name, activePreset) ? " (in use)" : "");
        return option;
    }));
    const matchOption = keep && [...presetList.options].find(opt => opt.value === keep || opt.value === "team:" + keep);
    if (matchOption) presetList.value = matchOption.value;
    const chosen = selectedPreset();
    const any = Boolean(chosen);
    const isShared = Boolean(chosen?.shared);
    $("#preset-load").disabled = busy || !any;
    $("#preset-export").disabled = busy || !any;
    $("#preset-rename").disabled = busy || !any || isShared;
    $("#preset-delete").disabled = busy || !any || isShared;
    updatePresetIndicator();
}

function selectedPreset() {
    const val = presetList.value;
    if (!val) return null;
    const shared = val.startsWith("team:");
    const name = shared ? val.slice(5) : val;
    return presets.find(preset => Boolean(preset.shared) === shared && sameName(preset.name, name)) || findPreset(name);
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
presetList.addEventListener("change", () => { const p = selectedPreset(); presetName.value = p ? p.name : ""; renderPresets(); });

// Saves the personal preset list (never overwrites shared team presets) and the current settings.
async function storePresets(text, selected) {
    const personal = presets.filter(preset => !preset.shared).map(({name, settings: s}) => ({name, settings: s}));
    const message = await run("presets", {PresetsJson: JSON.stringify(personal), ActivePreset: activePreset}, "");
    if (message?.type === "presets") {
        savedSettings = JSON.stringify(settings);
        presetStatus.textContent = text;
    } else if (message) presetStatus.textContent = message.message ?? "The presets couldn't be saved.";
    renderPresets(selected);
}

function putPreset(preset, text) {
    const clean = {...preset, shared: false};
    const index = presets.findIndex(existing => !existing.shared && sameName(existing.name, clean.name));
    if (index >= 0) presets[index] = clean; else presets.push(clean);
    presets.sort((a, b) => Number(Boolean(a.shared)) - Number(Boolean(b.shared)) || a.name.localeCompare(b.name, undefined, {sensitivity: "base"}));
    return storePresets(text, clean.name);
}

$("#preset-store").addEventListener("click", () => {
    const name = presetName.value.trim();
    if (!name) { presetStatus.textContent = "Type a name for the preset."; return; }
    const save = () => { activePreset = name; putPreset({name, settings: pick(settings)}, "Saved preset " + name + "."); };
    const existing = findPersonalPreset(name);
    if (existing) askPreset("Replace preset " + existing.name + " with the current settings?", save);
    else save();
});
$("#preset-load").addEventListener("click", () => {
    const preset = selectedPreset();
    if (!preset) return;
    // Settings that decide what the scan finds: a preset that changes them rescans when Settings is closed.
    const scanKeys = ["IncludeSubassemblies", "AllConfigurations", "FindOtherDrawings", "DrawingFolders", "DrawingSubfolders", "PlateFlats", "LibraryFolders"];
    const same = (a, b) => Array.isArray(a) || Array.isArray(b) ? JSON.stringify(a ?? []) === JSON.stringify(b ?? []) : Boolean(a) === Boolean(b);
    if (scanKeys.some(key => !same(preset.settings[key], settings[key]))) rescanNeeded = true;
    Object.assign(settings, preset.settings);
    activePreset = preset.name;
    syncControls();
    update();
    storePresets("Loaded preset " + preset.name + (preset.shared ? " [Team]" : "") + ".", preset.shared ? "team:" + preset.name : preset.name);
});
$("#preset-rename").addEventListener("click", () => {
    const preset = selectedPreset();
    const name = presetName.value.trim();
    if (!preset || preset.shared || !name) { presetStatus.textContent = "Choose a personal preset and type its new name."; return; }
    const conflict = findPersonalPreset(name);
    if (conflict && conflict !== preset) { presetStatus.textContent = "There's already a preset called " + name + "."; return; }
    if (sameName(activePreset, preset.name)) activePreset = name;
    const old = preset.name;
    preset.name = name;
    presets.sort((a, b) => Number(Boolean(a.shared)) - Number(Boolean(b.shared)) || a.name.localeCompare(b.name, undefined, {sensitivity: "base"}));
    storePresets("Renamed " + old + " to " + name + ".", name);
});
$("#preset-delete").addEventListener("click", () => {
    const preset = selectedPreset();
    if (!preset || preset.shared) return;
    askPreset("Delete preset " + preset.name + "?", () => {
        presets = presets.filter(existing => existing !== preset);
        if (sameName(activePreset, preset.name)) activePreset = "";
        presetName.value = "";
        storePresets("Deleted preset " + preset.name + ".");
    });
    $("#preset-confirm-yes").textContent = "Delete";
});
$("#preset-export").addEventListener("click", async () => {
    const preset = selectedPreset();
    if (!preset) return;
    const message = await run("presetExport", {PresetName: preset.name, PresetJson: JSON.stringify({name: preset.name, settings: preset.settings}, null, 2)}, "");
    if (message?.message) presetStatus.textContent = message.message;
});
$("#preset-import").addEventListener("click", async () => {
    const message = await run("presetImport", {}, "");
    if (message?.type !== "presetFile") { if (message?.message) presetStatus.textContent = message.message; return; }
    let preset = null;
    try { preset = validatePreset(JSON.parse(message.text)); } catch { preset = null; }
    if (!preset) { presetStatus.textContent = message.file + " isn't an Export preset."; return; }
    const add = () => putPreset(preset, "Imported preset " + preset.name + ".");
    if (findPersonalPreset(preset.name)) {
        askPreset("Replace preset " + findPersonalPreset(preset.name).name + " with the one in " + message.file + "?", add);
        $("#preset-confirm-yes").textContent = "Replace";
    } else add();
});
for (const id of ["#preset-store", "#preset-rename"]) $(id).addEventListener("click", () => { $("#preset-confirm-yes").textContent = "Replace"; });

async function reloadTeamPresets(folder) {
    settings.TeamPresetsFolder = (folder ?? "").trim().replace(/[\\/]+$/, "");
    $("#team-presets-folder").value = settings.TeamPresetsFolder;
    const reply = await run("teamPresets", {}, "");
    if (reply?.type === "teamPresets" && Array.isArray(reply.presets)) {
        presets = reply.presets.map(validatePreset).filter(Boolean);
        presets.sort((a, b) => Number(Boolean(a.shared)) - Number(Boolean(b.shared)) || a.name.localeCompare(b.name, undefined, {sensitivity: "base"}));
        const count = presets.filter(p => p.shared).length;
        presetStatus.textContent = settings.TeamPresetsFolder
            ? (count ? "Loaded " + count + (count === 1 ? " team preset." : " team presets.") : "No preset files found in that folder.")
            : "Cleared team presets folder.";
    }
    renderPresets();
    update();
}
$("#browse-team-presets").addEventListener("click", async () => {
    const chosen = await run("browse", {Folder: settings.TeamPresetsFolder || scan.documentFolder, Purpose: "teamPresets"}, "");
    if (chosen?.type !== "folder" || !chosen.path) return;
    await reloadTeamPresets(chosen.path);
});
$("#clear-team-presets").addEventListener("click", () => reloadTeamPresets(""));
$("#team-presets-folder").addEventListener("change", () => reloadTeamPresets($("#team-presets-folder").value));
