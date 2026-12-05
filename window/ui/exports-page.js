// The Exports page: exports running and waiting (now and later), and how the last ones went.

let exportsList = null;
let exportsTimer = 0;

function exportsWhen(text) {
    const date = text ? new Date(text) : null;
    if (!date || Number.isNaN(date.getTime())) return "";
    return date.toLocaleString([], {weekday: "short", hour: "numeric", minute: "2-digit"});
}

function exportsItem(name, details, ...buttons) {
    const li = document.createElement("li");
    const text = document.createElement("div");
    text.className = "grow";
    const title = document.createElement("div");
    title.className = "name";
    title.textContent = name;
    text.append(title, ...details);
    li.append(text, ...buttons.filter(Boolean));
    return li;
}

function exportsDetail(text, className = "detail") {
    const element = document.createElement("div");
    element.className = className;
    element.textContent = text;
    return element;
}

function renderExports() {
    const data = exportsList ?? {jobs: [], done: [], scheduled: false, running: null};
    const unscheduled = !data.scheduled && data.jobs.some(job => job.runAt !== "now" && !job.running && new Date(job.runAt) > new Date());
    $("#exports-scheduled").hidden = !unscheduled;
    $("#exports-scheduled").textContent = unscheduled ? "Windows hasn't scheduled the later exports, so they won't start on their own: choose Run now, or export them again." : "";
    $("#exports-jobs").replaceChildren(...data.jobs.map(job => {
        const details = [];
        if (job.running && data.running) {
            const running = data.running;
            const progress = running.Total ? running.Done + " of " + running.Total + " files" : "";
            details.push(exportsDetail("Exporting now" + (progress ? ", " + progress : "") + (running.Text ? ": " + running.Text : ""), "detail now"));
        } else {
            details.push(exportsDetail((job.runAt === "now" ? "Next. " : "At " + exportsWhen(job.runAt) + (job.repeat ? ", then " + job.repeat : "") + ". ") +
                job.files + (job.files === 1 ? " file" : " files") + (job.queued ? ", added " + exportsWhen(job.queued) : "")));
        }
        const remove = document.createElement("button");
        remove.type = "button";
        remove.textContent = job.running ? "Stop" : "Remove";
        remove.title = job.running ? "Stop after the file being written" + (job.repeat ? " (it still repeats: remove its next run to end it)" : "")
            : job.repeat ? "Take this export off the list, so it doesn't repeat any more" : "Take this export off the list";
        remove.dataset.remove = job.id;
        remove.disabled = busy;
        return exportsItem(job.title, details, remove);
    }));
    $("#exports-jobs-none").hidden = data.jobs.length > 0;
    $("#exports-done").replaceChildren(...data.done.map(result => {
        const details = [exportsDetail((result.Finished ? "Finished " + exportsWhen(result.Finished) + ". " : "") +
            (result.Error ? "Stopped: " + result.Error : result.Message || ""), result.Error || result.Failed ? "detail bad" : "detail")];
        const failures = result.Failures ?? [];
        if (failures.length) {
            const list = document.createElement("ul");
            list.className = "failures";
            for (const failure of failures.slice(0, 5)) {
                const item = document.createElement("li");
                item.textContent = (failure.File || "").split("\\").pop() + (failure.Message ? ": " + failure.Message : "");
                list.append(item);
            }
            if (result.Failed > 5) {
                const more = document.createElement("li");
                more.textContent = "and " + (result.Failed - 5) + " more (see the report or the log)";
                list.append(more);
            }
            details.push(list);
        }
        let open = null;
        if (result.Folder) {
            open = document.createElement("button");
            open.type = "button";
            open.textContent = "Open folder";
            open.dataset.folder = result.Folder;
            open.disabled = busy;
        }
        // The files that failed (or weren't reached), tried again in the background.
        let retry = null;
        if (result.Retry > 0) {
            retry = document.createElement("button");
            retry.type = "button";
            retry.textContent = "Retry " + result.Retry + " failed";
            retry.title = "Export just these files again, now, in the background, with the same settings";
            retry.dataset.retry = result.Id;
            retry.disabled = busy;
        }
        return exportsItem(result.Title || "Export", details, retry, open);
    }));
    $("#exports-done-none").hidden = data.done.length > 0;
    $("#exports-run-now").disabled = busy || !data.jobs.some(job => !job.running);
    $("#exports-refresh").disabled = busy;
}

async function exportsAction(Action, extra = {}) {
    clearTimeout(exportsTimer);
    const message = await run(Action, extra, "");
    if (message?.type === "queue") {
        exportsList = message;
        $("#exports-status").textContent = message.message ?? "";
    } else if (message?.type === "error") {
        $("#exports-status").textContent = message.message;
    }
    renderExports();
    // While exports run (or are starting), the page keeps up with them.
    if (!$("#exports-panel").hidden && (exportsList?.running || exportsList?.jobs?.some(job => job.runAt === "now") || Action === "queueRunNow" || Action === "queueRetry"))
        exportsTimer = setTimeout(function poll() {
            if ($("#exports-panel").hidden) return;
            if (busy) { exportsTimer = setTimeout(poll, 2000); return; }
            exportsAction("queueList");
        }, 3000);
    return message;
}

$("#open-exports").addEventListener("click", () => {
    if (!input || busy) return;
    $("#main-page").hidden = true;
    $("#exports-panel").hidden = false;
    $("#exports-status").textContent = "";
    renderExports();
    $("#close-exports").focus();
    exportsAction("queueList");
});
$("#close-exports").addEventListener("click", () => {
    clearTimeout(exportsTimer);
    $("#exports-panel").hidden = true;
    $("#main-page").hidden = false;
    $("#open-exports").focus();
    update();
});
$("#exports-run-now").addEventListener("click", () => exportsAction("queueRunNow"));
$("#exports-refresh").addEventListener("click", () => exportsAction("queueList"));
$("#exports-jobs").addEventListener("click", event => {
    const button = event.target.closest("button[data-remove]");
    if (button) exportsAction("queueRemove", {Id: button.dataset.remove});
});
$("#exports-done").addEventListener("click", async event => {
    const retry = event.target.closest("button[data-retry]");
    if (retry) { exportsAction("queueRetry", {Id: retry.dataset.retry}); return; }
    const button = event.target.closest("button[data-folder]");
    if (!button) return;
    const message = await run("openFolder", {Folder: button.dataset.folder}, "");
    if (message?.type === "error") $("#exports-status").textContent = message.message;
});
