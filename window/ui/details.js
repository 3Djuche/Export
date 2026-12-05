// The details pane beside the table, with the preview and 3D viewer.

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
                note.className = "result " + result.status + (result.check ? " check" : "");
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
