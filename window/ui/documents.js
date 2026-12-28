// The open documents, and applying a scan's rows.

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
    clearSaveConfirm();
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
