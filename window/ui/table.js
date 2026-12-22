// The table of rows, with each row's Formats checklist.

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

// Format category columns integrated into the table header. Each column shows a
// Select All checkbox, the category label, and a dropdown to switch which format
// in that category the column's row checkboxes control.
const formatTabDefs = [
    {id: "cad", label: "3D CAD", columns: [
        {kind: "model", key: "step", label: "STEP"},
        {kind: "model", key: "iges", label: "IGES"},
        {kind: "model", key: "x_t", label: "x_t"},
        {kind: "model", key: "x_b", label: "x_b"},
        {kind: "model", key: "sat", label: "SAT"}
    ]},
    {id: "mesh", label: "Mesh & View", columns: [
        {kind: "model", key: "stl", label: "STL"},
        {kind: "model", key: "3mf", label: "3MF"},
        {kind: "model", key: "amf", label: "AMF"},
        {kind: "model", key: "wrl", label: "VRML"},
        {kind: "model", key: "3dxml", label: "3D XML"},
        {kind: "model", key: "edrawings", label: "eDrawings"},
        {kind: "model", key: "3dpdf", label: "3D PDF"}
    ]},
    {id: "flats", label: "2D & Flats", columns: [
        {kind: "flat", key: "dxf", label: "Flat DXF"},
        {kind: "flat", key: "dwg", label: "Flat DWG"},
        {kind: "flat", key: "drw", label: "Flat Drw"},
        {kind: "flat", key: "dxfall", label: "DXF (1 file)"},
        {kind: "flat", key: "dwgall", label: "DWG (1 file)"},
        {kind: "model", key: "view_dxf", label: "2D DXF"},
        {kind: "model", key: "view_dwg", label: "2D DWG"}
    ]},
    {id: "drawings", label: "Drawings", columns: [
        {kind: "drawing", key: "pdf", label: "PDF"},
        {kind: "drawing", key: "dxf", label: "DXF"},
        {kind: "drawing", key: "dwg", label: "DWG"},
        {kind: "drawing", key: "edrw", label: "eDrawings"}
    ]}
];

const tabSelection = new Map(); // tab id -> "kind:key"

function findFormatMeta(col) {
    if (!input) return null;
    if (col.kind === "drawing") return (input.drawingFormats ?? []).find(format => format.key === col.key) ?? null;
    if (col.kind === "flat") return (input.flatFormats ?? []).find(format => format.key === col.key) ?? null;
    return (input.formats ?? []).find(format => format.key === col.key) ?? null;
}

function colToken(col) {
    return col.kind + ":" + col.key;
}

function availableCols(tab) {
    return tab.columns.filter(col => findFormatMeta(col));
}

function activeFormatTabs() {
    return formatTabDefs.filter(tab => availableCols(tab).length > 0);
}

function selectedColFor(tab) {
    const cols = availableCols(tab);
    if (!cols.length) return null;
    const saved = tabSelection.get(tab.id);
    const match = saved && cols.find(col => colToken(col) === saved);
    if (match) return match;
    tabSelection.set(tab.id, colToken(cols[0]));
    return cols[0];
}

function colApplies(row, col) {
    if (col.kind === "drawing") return row.kind === "drawing" && formatsFor(row).includes(col.key);
    if (row.kind === "drawing") return false;
    return formatsFor(row).includes(col.key);
}

function renderTableHeader(shown) {
    const headRow = $("#table-head-row");
    if (!headRow) return;
    const tabs = activeFormatTabs();
    // Keep header DOM nodes stable per tab so focus on a <select> isn't lost on update().
    for (const old of headRow.querySelectorAll(".col-format-tab")) {
        if (!tabs.some(tab => tab.id === old.dataset.tabId)) old.remove();
    }
    for (const tab of tabs) {
        const cols = availableCols(tab);
        const col = selectedColFor(tab);
        if (!col) continue;
        let th = headRow.querySelector(`.col-format-tab[data-tab-id="${tab.id}"]`);
        if (!th) {
            th = document.createElement("th");
            th.className = "col-format-tab";
            th.dataset.tabId = tab.id;

            const top = document.createElement("label");
            top.className = "format-tab-head";
            const box = document.createElement("input");
            box.type = "checkbox";
            box.dataset.colSelectAll = tab.id;
            box.addEventListener("change", () => {
                const active = selectedColFor(tab);
                if (!active) return;
                const on = box.checked;
                for (const row of visibleRows().filter(candidate => colApplies(candidate, active))) {
                    const keys = new Set(formatsOf(row));
                    if (on) keys.add(active.key); else keys.delete(active.key);
                    setRowFormats(row, [...keys]);
                }
                update();
            });
            const label = document.createElement("span");
            label.textContent = tab.label;
            top.append(box, label);

            const select = document.createElement("select");
            select.className = "format-tab-select";
            select.dataset.colPicker = tab.id;
            select.setAttribute("aria-label", tab.label + " format");
            select.addEventListener("change", () => {
                tabSelection.set(tab.id, select.value);
                update();
            });

            th.append(top, select);
            headRow.append(th);
        }

        const box = th.querySelector(`input[data-col-select-all="${tab.id}"]`);
        const meta = findFormatMeta(col);
        const fullName = meta?.name ?? col.label;
        const eligible = shown.filter(row => colApplies(row, col));
        const onCount = eligible.filter(row => formatsOf(row).includes(col.key)).length;
        box.checked = eligible.length > 0 && onCount === eligible.length;
        box.indeterminate = onCount > 0 && onCount < eligible.length;
        box.disabled = eligible.length === 0;
        box.setAttribute("aria-label", "Toggle " + fullName + " for all visible rows");
        box.title = fullName + " — toggle all visible rows that support it";
        th.querySelector(".format-tab-head").title = tab.label + ": " + fullName;

        const select = th.querySelector(`select[data-col-picker="${tab.id}"]`);
        const chosenToken = colToken(col);
        select.replaceChildren(...cols.map(candidate => {
            const option = document.createElement("option");
            option.value = colToken(candidate);
            const count = rows.filter(row => colApplies(row, candidate) && formatsOf(row).includes(candidate.key)).length;
            option.textContent = count > 0 ? candidate.label + " (" + count + ")" : candidate.label;
            option.title = findFormatMeta(candidate)?.name ?? candidate.label;
            return option;
        }));
        select.value = chosenToken;
        select.title = tab.label + " format: " + fullName;
    }
}

// Everything a row's line in the table shows, as text: when it's the same as last time, the line is kept as it was.
// Only lines that changed are built again, so a click in a big assembly doesn't redraw every row.
let rowCache = new Map();     // row -> {signature, tr}
let shownRows = [];
function rowSignature(row) {
    const tabs = activeFormatTabs();
    const chosen = formatsOf(row);
    return JSON.stringify([checked.has(row.key), formatsText(row), rowFormats.has(row.key), buildQuantity,
        tabs.map(tab => {
            const col = selectedColFor(tab);
            if (!col) return "";
            return colToken(col) + ":" + (colApplies(row, col) ? (chosen.includes(col.key) ? 1 : 0) : -1);
        })]);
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

    const tabCells = activeFormatTabs().map(tab => {
        const col = selectedColFor(tab);
        const td = document.createElement("td");
        td.className = "format-check-cell";
        td.dataset.tabId = tab.id;
        if (!col || !colApplies(row, col)) {
            td.textContent = "\u2014";
            td.classList.add("na");
            td.title = "Not available for this row";
            return td;
        }
        const meta = findFormatMeta(col);
        const formatBox = document.createElement("input");
        formatBox.type = "checkbox";
        formatBox.dataset.rowFormat = col.key;
        formatBox.dataset.rowFormatKind = col.kind;
        formatBox.dataset.rowTab = tab.id;
        formatBox.checked = chosen.includes(col.key);
        formatBox.setAttribute("aria-label", (meta?.name ?? col.label) + " for " + row.title);
        formatBox.title = meta?.name ?? col.label;
        formatBox.addEventListener("click", event => event.stopPropagation());
        formatBox.addEventListener("change", () => {
            const keys = new Set(formatsOf(row));
            if (formatBox.checked) keys.add(col.key); else keys.delete(col.key);
            setRowFormats(row, [...keys]);
            update();
        });
        td.append(formatBox);
        return td;
    });

    tr.append(select, name, kind, configuration, quantity, formatsCell, ...tabCells);
    tr.addEventListener("click", () => focusRow(row.key));
    return tr;
}

function renderRows() {
    const body = $("#rows");
    const shown = visibleRows();
    renderTableHeader(shown);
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
