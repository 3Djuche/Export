// Batch export: several documents, each scanned and exported in turn.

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

$("#batch-start").addEventListener("click", () => runBatch());
$("#batch-save-confirm-save").addEventListener("click", () => runBatch("save"));
$("#batch-save-confirm-skip").addEventListener("click", () => runBatch("skip"));
$("#batch-save-confirm-cancel").addEventListener("click", () => {
    $("#batch-save-confirm").hidden = true;
    $("#batch-status").textContent = "Batch export canceled. Nothing was saved.";
});

// One document after another: in background mode, enqueue file paths directly for the worker so each document is
// opened and scanned once out of sight; in foreground mode, scan and export each document in the user's SolidWorks.
async function runBatch(savePolicy = "") {
    const queue = batchQueue();
    if (!queue.length || batchRunning || busy) return;
    $("#batch-save-confirm").hidden = true;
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

    if (!settings.ExportInMySolidWorks) {
        const paths = queue.map(item => item.path || item.key);
        const reply = await run("batchQueue", {Paths: paths, BuildQuantity: buildQuantity, SavePolicy: savePolicy}, "Adding " + paths.length + (paths.length === 1 ? " document" : " documents") + " to the background exports...");
        batchRunning = false;
        if (reply?.type === "confirmSave") {
            $("#batch-save-confirm-text").textContent = reply.message || "Some documents have unsaved changes. Background exports read what's saved on disk.";
            $("#batch-save-confirm").hidden = false;
            $("#batch-save-confirm-save").focus();
            $("#batch-status").textContent = "Choose whether to save modified documents before exporting.";
        } else if (reply?.type === "batchQueued") {
            const byIndex = reply.results ?? [];
            for (let index = 0; index < queue.length; index++) {
                const one = byIndex[index];
                if (one?.ok) {
                    note(index, "added to the exports (scanned in the background)", "ok");
                    queuedCount++;
                } else {
                    note(index, one?.message ?? "not added", "failed");
                    failed++;
                }
            }
            $("#batch-status").textContent = reply.message || ("Batch done: " + queuedCount + " of " + queue.length + " added to the exports.");
        } else {
            for (let index = 0; index < queue.length; index++) note(index, reply?.message ?? "not added", "failed");
            $("#batch-status").textContent = reply?.message ?? "The batch couldn't be queued.";
        }
        renderBatch();
        return;
    }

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
