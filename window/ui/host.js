// Talking to the add-in: numbered requests, its answers, and what it pushes unasked.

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
    // While SolidWorks exports, this window isn't kept above it: with it on top, SolidWorks' flat-pattern exports
    // failed and SolidWorks crashed over a long export. It goes back on top when the export is done.
    const dropTop = Action === "export" && settings.ExportInMySolidWorks && settings.KeepOnTop;
    if (dropTop) await invoke("set_on_top", {on: false}).catch(() => {});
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
        if (dropTop && settings.KeepOnTop) invoke("set_on_top", {on: true}).catch(() => {});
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
    if (message.type === "finished") { finishFollowed(message); return; }
    if (message.type === "progress") {
        // A background export's progress is shown only for the export this window follows.
        if (message.id !== undefined && message.id !== following?.id) return;
        const progress = $("#progress");
        progress.hidden = false;
        if (message.total) {
            progress.max = message.total;
            progress.value = message.done;
        } else progress.removeAttribute("value");
        // The background export also says what it's doing between files (starting SolidWorks, carrying on after a crash).
        setHostStatus(message.text ?? "Exported " + message.done + " of " + message.total + (message.file ? ": " + message.file.split("\\").pop() : ""));
        if (busy) restartStopTimer();
        return;
    }
    if (message.type !== "documents") return;
    const wasFocused = document.activeElement === $("#document-select");
    documents = message.documents ?? [];
    if (message.closed) {
        scan = {document: "", documentTitle: "", documentFolder: "", documentKind: ""};
        rows = [];
        indexRows();
        checked.clear();
        focusedKey = null;
    } else if (message.document && scan.document && message.document !== scan.document && !busy) {
        selectDocument(message.document);
        return;
    }
    renderDocuments();
    if (!$("#batch-panel").hidden) renderBatch();
    if (wasFocused) $("#document-select").focus();
    if (message.message) {
        clearConfirm();
        setHostStatus(message.message, true);
    }
    if (message.suggest && message.suggest !== scan.document)
        askConfirm("Switch this window to " + message.suggestTitle + "?", () => selectDocument(message.suggest));
    update();
}
