// Exporting: now (followed here), later, or in the user's own SolidWorks, and the Export bar.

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
function exportRequest(outputs, savePolicy = "") {
    return {
        Outputs: outputs.map(output => ({Row: output.rowKey, Kind: output.kind, Format: output.format, Item: output.item, File: output.file})),
        BuildQuantity: buildQuantity, Report: (settings.ExportReport || settings.ExportManifest) ? outputs.map(reportRow) : null, When: exportWhen(),
        Repeat: exportWhen() === "now" ? "" : $("#export-repeat").value,
        SavePolicy: savePolicy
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
    if (select.value === "now") return "";
    const repeat = $("#export-repeat");
    return (select.selectedOptions[0]?.textContent ?? "") + (repeat.value ? ", " + repeat.selectedOptions[0].textContent.toLowerCase() : "");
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

function clearSaveConfirm() {
    $("#save-confirm").hidden = true;
}

// Export: in a SolidWorks of its own in the background (asking before saving modified documents unless auto-save
// is on), followed here until it's done; or, with Settings > Where exports run, in the user's SolidWorks, which
// is busy until it's done.
async function exportFiles(savePolicy = "") {
    if (busy) return;
    clearSaveConfirm();
    planned = plan();
    if (planned.errors.length || !planned.outputs.length) { update(); return; }
    const outputs = planned.outputs;
    const request = exportRequest(outputs, savePolicy);
    const Outputs = request.Outputs;
    const count = outputs.length + (outputs.length === 1 ? " file" : " files");
    const later = request.When !== "now";
    const inMine = Boolean(settings.ExportInMySolidWorks) && !later;
    const saving = savePolicy === "save" || (!savePolicy && Boolean(settings.AutoSaveBeforeExport));
    const progress = $("#progress");
    progress.max = outputs.length;
    progress.value = 0;
    if (inMine) showExportProgress(true);
    let message = null;
    try {
        message = await run("export", request, inMine
            ? "Exporting " + count + "... SolidWorks is busy until it finishes."
            : later ? (saving ? "Saving changes and setting " : "Setting ") + count + " to export at " + whenLabel() + "..."
            : (saving ? "Saving changes and starting the export of " : "Starting the export of ") + count + " in the background...");
        if (message?.type === "confirmSave") {
            $("#save-confirm-text").textContent = message.message || "Some documents have unsaved changes. Background exports read what's saved on disk.";
            $("#save-confirm").hidden = false;
            $("#save-confirm-save").focus();
            setHostStatus("Choose whether to save modified documents before exporting.");
        } else if (message?.type === "exported") {
            applyExported(message, Outputs);
            savedSettings = JSON.stringify(settings);
        } else if (message?.type === "queued" && message.later) {
            // Set for later: on the Exports page until then; the choice goes back to Now.
            savedSettings = JSON.stringify(settings);
            $("#export-when").value = "now";
            $("#export-repeat").value = "";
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
$("#save-confirm-save").addEventListener("click", () => exportFiles("save"));
$("#save-confirm-skip").addEventListener("click", () => exportFiles("skip"));
$("#save-confirm-cancel").addEventListener("click", () => { clearSaveConfirm(); setHostStatus("Export canceled. Nothing was saved."); });
$("#skip-unchanged").addEventListener("change", () => { settings.SkipUnchanged = $("#skip-unchanged").checked; update(); });
// The hours move on: the list is brought up to date when it's opened, and the button says the time chosen.
for (const event of ["focus", "pointerdown", "keydown"]) $("#export-when").addEventListener(event, () => { if (!busy) renderWhen(); });
$("#export-when").addEventListener("change", update);
$("#export-repeat").addEventListener("change", update);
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

// Collapsible file-name field reference bar: clicking a field pill inserts it into the active template box.
let lastTemplateInput = $("#name-template");
for (const selector of ["#name-template", "#body-template", "#drawing-template", "#flat-template"])
    $(selector).addEventListener("focus", event => { lastTemplateInput = event.target; });
$("#toggle-fields")?.addEventListener("click", () => {
    const drawer = $("#template-help");
    const open = drawer.hidden;
    drawer.hidden = !open;
    $("#toggle-fields").setAttribute("aria-expanded", String(open));
});
for (const pill of $$(".field-pill")) {
    pill.addEventListener("click", () => {
        const field = pill.dataset.field;
        const target = lastTemplateInput || $("#name-template");
        if (!field || !target) return;
        const start = target.selectionStart ?? target.value.length;
        const end = target.selectionEnd ?? target.value.length;
        target.value = target.value.slice(0, start) + field + target.value.slice(end);
        target.focus();
        try { target.setSelectionRange(start + field.length, start + field.length); } catch {}
        target.dispatchEvent(new Event("input", {bubbles: true}));
    });
}

// Puts every control in step with `settings`.
function syncControls() {
    for (const box of $$("#defaults-body input, #defaults-drawings input"))
        box.checked = splitKeys(settings[kindFor(box.dataset.kind).setting]).includes(box.dataset.format);
    $("#find-other-drawings").checked = Boolean(settings.FindOtherDrawings);
    renderDrawingFolders();
    $("#drawing-subfolders").checked = Boolean(settings.DrawingSubfolders);
    for (const [selector, key] of Object.entries(textSettings)) if ($(selector).value !== (settings[key] ?? "")) $(selector).value = settings[key] ?? "";
    $("#output-location").value = settings.OutputLocation;
    $("#all-configurations").checked = Boolean(settings.AllConfigurations);
    for (const radio of $$('input[name="step-ap"]')) {
        radio.checked = Number(radio.value) === settings.StepAP;
        radio.disabled = Boolean(settings.FastStep);
    }
    $("#fast-step").checked = Boolean(settings.FastStep);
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
    $("#auto-save-before-export").checked = Boolean(settings.AutoSaveBeforeExport);
    $("#auto-save-before-export").disabled = Boolean(settings.ExportInMySolidWorks);
    $("#keep-pdm-addin").checked = Boolean(settings.KeepPdmAddIn);
    $("#keep-pdm-addin").disabled = Boolean(settings.ExportInMySolidWorks);
    $("#use-export-cache").checked = settings.UseExportCache !== false;
    const workers = Math.max(1, Math.min(4, Number(settings.BackgroundWorkers) || 1));
    $("#background-workers").value = String(workers);
    $("#background-workers").disabled = Boolean(settings.ExportInMySolidWorks);
    $("#skip-unchanged").checked = Boolean(settings.SkipUnchanged);
    $("#label-combined").checked = Boolean(settings.LabelCombined);
    $("#direct-dxf").checked = settings.DirectDxf !== false;
    $("#plate-flats").checked = Boolean(settings.PlateFlats);
    renderLibraryFolders();
    $("#export-report").checked = Boolean(settings.ExportReport);
    $("#export-manifest").checked = Boolean(settings.ExportManifest);
    $("#export-zip").checked = Boolean(settings.ExportZip);
    $("#combine-pdf").checked = Boolean(settings.CombinePdf);
    $("#pdf-watermark").checked = Boolean(settings.PdfWatermark);
    if (document.activeElement !== $("#pdf-watermark-text")) $("#pdf-watermark-text").value = settings.PdfWatermarkText ?? "";
    $("#pdf-watermark-text").disabled = !settings.PdfWatermark;
    if (document.activeElement !== $("#team-presets-folder")) $("#team-presets-folder").value = settings.TeamPresetsFolder ?? "";
    $("#check-dxf").checked = settings.CheckDxf !== false;
    $("#notify-done").checked = settings.NotifyWhenDone !== false;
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
