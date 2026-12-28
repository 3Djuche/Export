// Exporting: in the background (followed by the window), later, in the user's SolidWorks, Batch, and the Exports page.
const test = require("node:test");
const assert = require("node:assert/strict");
const {openWindow, row, flat, scanOf} = require("./harness");
const {assembly} = require("./fixtures");

test("export in my SolidWorks sends every file, shows progress and results, and Stop asks the add-in to stop", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), settings: {ExportInMySolidWorks: true}, respond: message => {
        if (message.Action !== "export") return null;
        exportRequest = message;
        return null;
    }});
    app.setDefault("assembly", "iges", true);
    app.setDefault("sheet", "iges", true);
    assert.equal(app.$("#export").textContent, "Export 9 files");
    app.$("#export").click();
    await app.tick();
    assert.equal(exportRequest.Outputs.length, 9);
    assert.deepEqual(exportRequest.Outputs[0], {Row: "c:\\jobs\\frame.sldasm|Default", Kind: "model", Format: "step", Item: "", File: "C:\\Jobs\\Exports\\STEP\\Frame.step"});
    assert.deepEqual(exportRequest.Outputs.find(output => output.Kind === "flat" && output.Row.includes("panel") && output.Item === "Cut-List-Item2"),
        {Row: "c:\\jobs\\panel.sldprt|Default", Kind: "flat", Format: "dxf", Item: "Cut-List-Item2", File: "C:\\Jobs\\Exports\\DXF\\Panel_Cut-List-Item2.dxf"});
    assert.equal(exportRequest.Settings.SheetFormats, "step,iges,dxf");
    assert.equal(app.$("#export").disabled, true);
    assert.equal(app.$("#stop-export").hidden, false);

    app.push({type: "progress", push: true, done: 3, total: 9, file: "C:\\Jobs\\Exports\\IGES\\Bracket.igs", status: "ok"});
    await app.tick();
    assert.equal(app.$("#progress").value, 3);
    assert.match(app.$("#host-status").textContent, /Exported 3 of 9: Bracket\.igs/);

    app.$("#stop-export").click();
    await app.tick();
    assert.deepEqual(app.sent.at(-1), {Action: "cancelExport"});

    const results = exportRequest.Outputs.map((output, index) => ({status: index === 1 ? "failed" : index > 6 ? "canceled" : "ok", file: output.File,
        message: index === 1 ? "SolidWorks couldn't export Frame.igs." : ""}));
    app.push({type: "exported", requestId: exportRequest.RequestId, ok: false, message: "6 files exported, 1 failed, 2 not exported (stopped).",
        folder: "C:\\Jobs\\Exports", results});
    await app.tick();
    assert.equal(app.$("#host-status").textContent, "6 files exported, 1 failed, 2 not exported (stopped).");
    assert.equal(app.$("#host-status").classList.contains("error"), true);
    assert.equal(app.$("#progress").hidden, true);
    assert.equal(app.$("#stop-export").hidden, true);
    app.row("Frame").click();
    assert.match(app.$("#file-list").textContent, /SolidWorks couldn't export Frame\.igs/);
    app.row("Bracket").click();
    assert.match(app.$("#file-list").textContent, /Exported/);

    app.$("#open-folder").click();
    await app.tick();
    assert.equal(app.last("openFolder").Folder, "C:\\Jobs\\Exports");
});

test("what the add-in says about a finished DXF is shown with the file", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.$("#export").click();
    await app.tick();
    const results = exportRequest.Outputs.map(output => ({status: "ok", file: output.File,
        message: output.Kind === "flat" ? "No bend notes: the flat pattern is symmetric, so which note goes on which bend couldn't be told." : ""}));
    app.push({type: "exported", requestId: exportRequest.RequestId, ok: true, message: "Done.", folder: "C:\\Jobs\\Exports", results});
    await app.tick();
    app.row("Bracket").click();
    const lines = app.$$("#file-list li").map(li => li.textContent);
    assert.match(lines[0], /Exported$/);
    assert.match(lines[1], /Exported\. No bend notes: the flat pattern is symmetric/);
});

test("with the report on, each file's details go with the export", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), settings: {ExportReport: true},
        respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.$("#export").click();
    await app.tick();
    assert.equal(exportRequest.Report.length, exportRequest.Outputs.length);
    const index = exportRequest.Outputs.findIndex(output => output.Kind === "flat" && output.Row.includes("bracket"));
    // Kind, Format, Part, Configuration, Item, Description, Quantity, Material, Thickness, Length, Width
    assert.deepEqual(exportRequest.Report[index].slice(0, 9), ["Flat pattern", "DXF", "Bracket", "Default", "Cut-List-Item1", "", "4", "AISI 304", "0.06"]);
    const step = exportRequest.Outputs.findIndex(output => output.Kind === "model" && output.Row.includes("bracket"));
    assert.deepEqual(exportRequest.Report[step].slice(0, 3), ["3D", "STEP", "Bracket"]);
});

test("with ExportManifest on, each file's details go with the export even when ExportReport is off", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), settings: {ExportReport: false, ExportManifest: true},
        respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    assert.equal(app.$("#export-manifest").checked, true);
    app.$("#export").click();
    await app.tick();
    assert.equal(exportRequest.Settings.ExportManifest, true);
    assert.equal(exportRequest.Report.length, exportRequest.Outputs.length);
});

test("a batch in the background adds each document to the exports directly", async () => {
    const bracket = scanOf([row("Bracket", {top: true})]);
    const app = await openWindow({scan: bracket, respond: message => {
        if (message.Action === "batchQueue") return {type: "batchQueued", added: 1,
            results: [{path: message.Paths[0], title: "Bracket.SLDPRT", ok: true, id: "1"}],
            message: "1 of 1 document added to the exports, which run one after another in the background."};
        return null;
    }});
    app.push({type: "documents", push: true, documents: [{key: "C:\\Jobs\\Bracket.SLDPRT", title: "Bracket.SLDPRT", kind: "part"}], document: "C:\\Jobs\\Bracket.SLDPRT"});
    await app.tick();
    app.$("#open-batch").click();
    const box = app.$$("#batch-open input")[0];
    box.checked = true;
    app.fire(box, "change");
    app.$("#batch-start").click();
    for (let i = 0; i < 20; i++) await app.tick();
    assert.deepEqual(app.last("batchQueue").Paths, ["C:\\Jobs\\Bracket.SLDPRT"]);
    assert.match(app.$("#batch-progress").textContent, /Bracket\.SLDPRT: added to the exports/);
    assert.match(app.$("#batch-status").textContent, /1 of 1 document added to the exports/);
    // Never opens or scans batch documents in the user's SolidWorks.
    assert.equal(app.sent.some(message => message.Action === "openFile" || message.Action === "selectDocument"), false);
    assert.equal(app.$("#stop-export").hidden, true);
});

test("a batch in my SolidWorks scans and exports each document with the Settings defaults, and closes the files it opened", async () => {
    const plate = scanOf([row("Plate", {top: true})]);
    const cover = scanOf([row("Cover", {top: true, flats: [flat("", "0.06")], sheetBodies: 1})]);
    const bracket = scanOf([row("Bracket", {top: true})]);
    const exports = [];
    const app = await openWindow({scan: plate, settings: {ExportInMySolidWorks: true}, respond: message => {
        if (message.Action === "browse") return {type: "folder", path: "C:\\Jobs\\Parts"};
        if (message.Action === "listFolder") return {type: "files", folder: message.Folder, truncated: false, files: [
            {path: "C:\\Jobs\\Parts\\Cover.SLDPRT", title: "Cover.SLDPRT", kind: "part"},
            {path: "C:\\Jobs\\Parts\\Frame.SLDASM", title: "Frame.SLDASM", kind: "assembly"}]};
        if (message.Action === "selectDocument") return bracket;
        if (message.Action === "openFile") return message.Path.endsWith("Cover.SLDPRT") ? cover
            : {type: "scan", ok: false, message: "SolidWorks couldn't open Frame.SLDASM.", document: "", rows: []};
        if (message.Action === "export") {
            exports.push(message);
            return {type: "exported", ok: true, message: message.Outputs.length + " exported.", folder: "C:\\Jobs\\Exports", results: []};
        }
        if (message.Action === "closeFile") return {type: "done", message: ""};
        return null;
    }});
    // A row choice in the window's own document isn't used by the batch.
    app.setFormat("Plate", "stl", true);
    app.push({type: "documents", push: true, documents: [{key: "C:\\Jobs\\Plate.SLDPRT", title: "Plate.SLDPRT", kind: "part"},
        {key: "C:\\Jobs\\Bracket.SLDPRT", title: "Bracket.SLDPRT", kind: "part"}], document: "C:\\Jobs\\Plate.SLDPRT"});
    await app.tick();
    app.$("#open-batch").click();
    assert.equal(app.$("#batch-panel").hidden, false);
    const openBoxes = app.$$("#batch-open input");
    assert.equal(openBoxes.length, 2);
    openBoxes[1].checked = true;
    app.fire(openBoxes[1], "change");
    app.$("#batch-add-folder").click();
    await app.tick();
    await app.tick();
    assert.equal(app.$$("#batch-files input").length, 2);
    assert.equal(app.$("#batch-start").textContent, "Export 3 documents");
    // Parts only: the assembly is left out.
    app.toggle(app.$("#batch-assemblies"), false);
    assert.equal(app.$("#batch-start").textContent, "Export 2 documents");
    app.toggle(app.$("#batch-assemblies"), true);

    app.$("#batch-start").click();
    for (let i = 0; i < 30; i++) await app.tick();
    assert.deepEqual(exports.map(request => request.Outputs.map(output => output.File.split("\\").pop())),
        [["Bracket.step"], ["Cover.step", "Cover.dxf"]]);
    const steps = app.sent.map(message => message.Action).filter(action => ["selectDocument", "openFile", "export", "closeFile"].includes(action));
    assert.deepEqual(steps.slice(0, 7), ["selectDocument", "export", "openFile", "export", "closeFile", "openFile", "selectDocument"]);
    assert.equal(app.last("closeFile").DocumentKey, "C:\\Jobs\\Cover.SLDPRT");
    const progress = app.$$("#batch-progress li").map(li => li.className);
    assert.deepEqual(progress, ["ok", "ok", "failed"]);
    assert.match(app.$("#batch-progress").textContent, /couldn't open Frame/);
    assert.match(app.$("#batch-status").textContent, /2 of 3 documents exported, 1 with problems/);
    // Back to the window's own document at the end.
    assert.equal(app.last("selectDocument").DocumentKey, "C:\\Jobs\\Plate.SLDPRT");
});

test("Keep this window on top is on to start with, and switches the window straight away", async () => {
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})]), respond: message => message.Action === "save" ? {type: "saved"} : null});
    app.$("#open-settings").click();
    app.$('[data-settings-tab="appearance"]').click();
    assert.equal(app.$("#keep-on-top").checked, true);
    app.toggle(app.$("#keep-on-top"), false);
    assert.deepEqual(app.onTop, [false]);
    app.$("#save").click();
    await app.tick();
    assert.equal(app.last("save").Settings.KeepOnTop, false);
});

test("the window isn't kept on top while my SolidWorks exports, and goes back on top after; a background export leaves it", async () => {
    const app = await openWindow({scan: scanOf(assembly()), settings: {ExportInMySolidWorks: true},
        respond: message => message.Action === "export" ? {type: "done", message: "Done."} : null});
    const before = app.onTop.length;
    app.$("#export").click();
    await app.tick();
    await app.tick();
    assert.deepEqual(app.onTop.slice(before), [false, true]);

    const background = await openWindow({scan: scanOf(assembly()),
        respond: message => message.Action === "export" ? {type: "queued", id: "1", message: "Exporting in the background."} : null});
    const was = background.onTop.length;
    background.$("#export").click();
    await background.tick();
    await background.tick();
    assert.deepEqual(background.onTop.slice(was), []);
});

test("Export runs in the background: the window follows it, shows its progress, stops it, and shows its results", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action !== "export") return null;
        exportRequest = message;
        return {type: "queued", id: "20261203-090000-000", message: "Saved Frame.SLDASM. Exporting 5 files in the background. You can keep working in SolidWorks."};
    }});
    assert.equal(app.$("#export-background"), null);
    app.$("#export").click();
    await app.tick();
    assert.ok(exportRequest.Outputs.length > 0);
    assert.match(app.$("#host-status").textContent, /Saved Frame\.SLDASM\. Exporting 5 files in the background/);
    // The window is free while it runs; its progress and Stop show.
    assert.equal(app.$("#export").disabled, false);
    assert.equal(app.$("#stop-export").hidden, false);
    assert.equal(app.$("#progress").hidden, false);

    app.push({type: "progress", push: true, id: "20261203-090000-000", done: 0, total: 0, text: "Starting SolidWorks in the background..."});
    await app.tick();
    assert.equal(app.$("#host-status").textContent, "Starting SolidWorks in the background...");
    // Another export's progress isn't this window's.
    app.push({type: "progress", push: true, id: "someone-else", done: 1, total: 2, text: "Other"});
    await app.tick();
    assert.equal(app.$("#host-status").textContent, "Starting SolidWorks in the background...");
    app.push({type: "progress", push: true, id: "20261203-090000-000", done: 2, total: exportRequest.Outputs.length, text: "Exported 2 of 9: Frame.step"});
    await app.tick();
    assert.equal(app.$("#progress").value, 2);

    app.$("#stop-export").click();
    await app.tick();
    assert.deepEqual(app.sent.at(-1), {Action: "cancelExport"});

    const results = exportRequest.Outputs.map(output => ({status: "ok", file: output.File, message: ""}));
    app.push({type: "finished", push: true, id: "someone-else", answer: {type: "exported", ok: true, message: "Not this one.", results: []}});
    await app.tick();
    assert.equal(app.$("#stop-export").hidden, false);
    app.push({type: "finished", push: true, id: "20261203-090000-000",
        answer: {type: "exported", ok: true, message: "9 files exported in 3 min 2 s.", folder: "C:\\Jobs\\Exports", results}});
    await app.tick();
    assert.equal(app.$("#host-status").textContent, "9 files exported in 3 min 2 s.");
    assert.equal(app.$("#stop-export").hidden, true);
    assert.equal(app.$("#progress").hidden, true);
    app.row("Bracket").click();
    assert.match(app.$("#file-list").textContent, /Exported/);
});

test("a background export that stopped with an error says why", async () => {
    const app = await openWindow({scan: scanOf(assembly()), respond: message => message.Action === "export" ? {type: "queued", id: "7", message: "Exporting."} : null});
    app.$("#export").click();
    await app.tick();
    app.push({type: "finished", push: true, id: "7", answer: {type: "error", message: "The export stopped: SolidWorks wasn't found."}});
    await app.tick();
    assert.equal(app.$("#host-status").textContent, "The export stopped: SolidWorks wasn't found.");
    assert.equal(app.$("#host-status").classList.contains("error"), true);
    assert.equal(app.$("#stop-export").hidden, true);
});

test("Settings > Where exports run is saved with the settings", async () => {
    const app = await openWindow({scan: scanOf(assembly()), respond: message => message.Action === "export" ? {type: "exported", ok: true, message: "Done.", results: []} : null});
    assert.equal(app.$("#export-in-my-solidworks").checked, false);
    app.$("#export-in-my-solidworks").click();
    app.$("#export").click();
    await app.tick();
    assert.equal(app.last("export").Settings.ExportInMySolidWorks, true);
});

test("the time beside Export offers Now and each coming hour for a day, and a later export is set for that time", async () => {
    const app = await openWindow({scan: scanOf(assembly()), respond: message => message.Action === "export"
        ? {type: "queued", id: "9", later: true, message: message.Outputs.length + " files from Frame.SLDASM will export at 5:00 PM, in the background."} : null});
    const select = app.$("#export-when");
    const options = [...select.options];
    assert.equal(options.length, 25);
    assert.equal(options[0].value, "now");
    assert.equal(options[0].textContent, "Now");
    assert.equal(select.value, "now");
    const now = new Date();
    const first = new Date(options[1].value);
    assert.equal(first.getMinutes(), 0);
    assert.ok(first > now && first - now <= 3600000, "the next whole hour");
    for (let i = 2; i < options.length; i++) {
        const time = new Date(options[i].value);
        assert.equal(time - new Date(options[i - 1].value), 3600000, "an hour apart");
        assert.equal(options[i].textContent.startsWith("Tomorrow "), time.getDate() !== now.getDate());
    }
    assert.match(app.$("#export").textContent, /^Export \d+ files$/);

    select.value = options[3].value;
    app.fire(select, "change");
    const label = options[3].textContent.replace(/^Tomorrow /, "tomorrow ");
    assert.equal(app.$("#export").textContent.endsWith(" at " + label), true);
    app.$("#export").click();
    await app.tick();
    assert.equal(app.last("export").When, options[3].value);
    assert.match(app.$("#host-status").textContent, /will export at 5:00 PM/);
    // Not followed (it's for later), and the choice is back to Now.
    assert.equal(app.$("#stop-export").hidden, true);
    assert.equal(select.value, "now");
    assert.match(app.$("#export").textContent, /^Export \d+ files$/);

    app.$("#export").click();
    await app.tick();
    assert.equal(app.last("export").When, "now");
});

test("a later export can repeat every day, weekday or week; Repeat shows only with a later time", async () => {
    const app = await openWindow({scan: scanOf(assembly()), respond: message => message.Action === "export"
        ? {type: "queued", id: "9", later: true, message: "will export at 5:00 PM and then every weekday at that time"} : null});
    const when = app.$("#export-when"), repeat = app.$("#export-repeat");
    assert.equal(repeat.hidden, true);
    when.value = [...when.options][2].value;
    app.fire(when, "change");
    assert.equal(repeat.hidden, false);
    repeat.value = "weekdays";
    app.fire(repeat, "change");
    assert.match(app.$("#export").textContent, /, every weekday$/);
    app.$("#export").click();
    await app.tick();
    assert.equal(app.last("export").Repeat, "weekdays");
    // Back to Now and Once afterwards; Now never repeats.
    assert.equal(when.value, "now");
    assert.equal(repeat.value, "");
    assert.equal(repeat.hidden, true);
    app.$("#export").click();
    await app.tick();
    assert.equal(app.last("export").Repeat, "");
});

test("The Exports page lists running, waiting and finished exports, removes and stops jobs and runs them now", async () => {
    const later = new Date(Date.now() + 3 * 3600000);
    later.setMinutes(0, 0, 0);
    const pad = number => String(number).padStart(2, "0");
    const laterText = later.getFullYear() + "-" + pad(later.getMonth() + 1) + "-" + pad(later.getDate()) + "T" + pad(later.getHours()) + ":00:00";
    let state = {
        type: "queue", scheduled: false, running: null,
        jobs: [{id: "20261202-100000-000", title: "Frame.SLDASM", document: "C:\\Jobs\\Frame.SLDASM", files: 29, queued: "2026-12-02T10:00:00", runAt: laterText, running: false},
               {id: "20261202-110000-000", title: "Cart.SLDASM", document: "C:\\Jobs\\Cart.SLDASM", files: 4, queued: "2026-12-02T11:00:00", runAt: "now", running: false}],
        done: [{Id: "20261201-090000-000", Title: "Stand.SLDASM", Finished: "2026-12-01T23:12:00", Ok: false, Written: 9, Failed: 1,
                Message: "9 files exported in 6 min 2 s, 1 failed.", Folder: "C:\\Jobs\\Exports", Error: null,
                Failures: [{File: "C:\\Jobs\\Exports\\DXF\\Leg.dxf", Message: "SolidWorks closed twice while writing this file, so it was left."}]}]
    };
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action === "queueList") return state;
        if (message.Action === "queueRemove") { state = {...state, jobs: state.jobs.filter(job => job.id !== message.Id), message: "Removed."}; return state; }
        if (message.Action === "queueRunNow") {
            state = {...state, message: "Started.", running: {Id: state.jobs[0].id, Title: "Frame.SLDASM", Done: 3, Total: 29, Text: "Starting SolidWorks in the background..."},
                jobs: state.jobs.map((job, index) => ({...job, running: index === 0}))};
            return state;
        }
        if (message.Action === "openFolder") return {type: "done"};
        return null;
    }});
    app.$("#open-exports").click();
    await app.tick();
    assert.equal(app.$("#main-page").hidden, true);
    assert.equal(app.$("#exports-panel").hidden, false);
    // A later export Windows hasn't scheduled is pointed out.
    assert.equal(app.$("#exports-scheduled").hidden, false);
    assert.match(app.$("#exports-scheduled").textContent, /won't start on their own/);
    const jobs = app.$$("#exports-jobs li");
    assert.equal(jobs.length, 2);
    assert.match(jobs[0].textContent, /Frame\.SLDASM/);
    assert.match(jobs[0].textContent, /At .+\. 29 files, added/);
    assert.match(jobs[1].textContent, /Next\. 4 files, added/);
    assert.equal(app.$("#exports-jobs-none").hidden, true);
    const done = app.$$("#exports-done > li");
    assert.equal(done.length, 1);
    assert.match(done[0].textContent, /9 files exported/);
    assert.match(done[0].textContent, /Leg\.dxf: SolidWorks closed twice/);

    app.$$("#exports-jobs button[data-remove]")[1].click();
    await app.tick();
    assert.equal(app.last("queueRemove").Id, "20261202-110000-000");
    assert.equal(app.$$("#exports-jobs li").length, 1);

    app.$("#exports-run-now").click();
    await app.tick();
    assert.ok(app.last("queueRunNow"));
    assert.match(app.$("#exports-jobs li").textContent, /Exporting now, 3 of 29 files: Starting SolidWorks/);
    assert.equal(app.$("#exports-jobs button[data-remove]").textContent, "Stop");
    assert.equal(app.$("#exports-jobs button[data-remove]").disabled, false);
    assert.equal(app.$("#exports-run-now").disabled, true);

    app.$("#exports-done button[data-folder]").click();
    await app.tick();
    assert.equal(app.last("openFolder").Folder, "C:\\Jobs\\Exports");

    app.$("#close-exports").click();
    assert.equal(app.$("#main-page").hidden, false);
    assert.equal(app.$("#exports-panel").hidden, true);
});

test("Skip unchanged is a checkbox beside Export, kept with the settings, and unchanged files say so", async () => {
    let request;
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action !== "export") return null;
        request = message;
        return {type: "exported", ok: true, message: "1 file exported in 3 s, " + (message.Outputs.length - 1) + " unchanged.", folder: "C:\\Jobs\\Exports",
            results: message.Outputs.map((output, index) => index === 0 ? {status: "ok", file: output.File, message: ""}
                : {status: "skipped", unchanged: true, file: output.File, message: "Unchanged since its last export."})};
    }});
    assert.equal(app.$("#skip-unchanged").checked, false);
    app.$("#skip-unchanged").click();
    app.$("#export").click();
    await app.tick();
    assert.equal(request.Settings.SkipUnchanged, true);
    assert.match(app.$("#host-status").textContent, /unchanged/);
    app.row("Bracket").click();
    assert.match(app.$("#file-list").textContent, /Unchanged since its last export/);

    const again = await openWindow({scan: scanOf(assembly()), settings: {SkipUnchanged: true}});
    assert.equal(again.$("#skip-unchanged").checked, true);
});

test("a finished export with failures offers Retry failed, which starts just those files again", async () => {
    let state = {type: "queue", scheduled: false, running: null, jobs: [],
        done: [{Id: "20261203-220000-000", Title: "Frame.SLDASM", Finished: "2026-12-03T22:05:00", Ok: false, Written: 9, Failed: 2, Retry: 2,
                Message: "9 files exported in 4 min, 2 failed.", Folder: "C:\\Jobs\\Exports", Failures: []},
               {Id: "20261203-210000-000", Title: "Cart.SLDASM", Finished: "2026-12-03T21:05:00", Ok: true, Written: 4, Failed: 0, Retry: 0,
                Message: "4 files exported in 1 min.", Folder: "C:\\Jobs\\Exports", Failures: []}]};
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action === "queueList") return state;
        if (message.Action === "queueRetry") {
            state = {...state, message: "Trying 2 files from Frame.SLDASM again, in the background.",
                jobs: [{id: "20261203-221000-000", title: "Frame.SLDASM", files: 2, queued: "2026-12-03T22:10:00", runAt: "now", running: false}]};
            return state;
        }
        return null;
    }});
    app.$("#open-exports").click();
    await app.tick();
    const retries = app.$$("#exports-done button[data-retry]");
    assert.equal(retries.length, 1);
    assert.equal(retries[0].textContent, "Retry 2 failed");
    retries[0].click();
    await app.tick();
    assert.equal(app.last("queueRetry").Id, "20261203-220000-000");
    assert.match(app.$("#exports-status").textContent, /Trying 2 files from Frame\.SLDASM again/);
    assert.match(app.$("#exports-jobs").textContent, /Next\. 2 files/);
    app.$("#close-exports").click();
});

test("background export asks before saving modified documents and supports Save & Export, Export last saved, and Cancel", async () => {
    const requests = [];
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action !== "export") return null;
        requests.push(message);
        if (!message.SavePolicy) {
            return {type: "confirmSave", files: ["Bracket.SLDPRT"],
                message: "Bracket.SLDPRT has unsaved changes. Background exports read what's saved on disk."};
        }
        return {type: "queued", id: "job-save-1", later: false,
            message: message.SavePolicy === "save" ? "Saved Bracket.SLDPRT. Exporting in the background." : "Bracket.SLDPRT wasn't saved, so the background export uses what's on disk."};
    }});
    assert.equal(app.$("#auto-save-before-export").checked, false);
    app.$("#export").click();
    await app.tick();
    assert.equal(requests.length, 1);
    assert.equal(requests[0].SavePolicy, "");
    assert.equal(app.$("#save-confirm").hidden, false);
    assert.match(app.$("#save-confirm-text").textContent, /Bracket\.SLDPRT has unsaved changes/);

    app.$("#save-confirm-cancel").click();
    assert.equal(app.$("#save-confirm").hidden, true);
    assert.match(app.$("#host-status").textContent, /Export canceled\. Nothing was saved\./);

    app.$("#export").click();
    await app.tick();
    assert.equal(app.$("#save-confirm").hidden, false);
    app.$("#save-confirm-skip").click();
    await app.tick();
    assert.equal(app.$("#save-confirm").hidden, true);
    assert.equal(requests.at(-1).SavePolicy, "skip");
    assert.match(app.$("#host-status").textContent, /uses what's on disk/);

    app.push({type: "finished", push: true, id: "job-save-1", answer: {type: "exported", ok: true, message: "Done.", folder: "C:\\Jobs\\Exports", results: []}});
    await app.tick();

    app.$("#export").click();
    await app.tick();
    app.$("#save-confirm-save").click();
    await app.tick();
    assert.equal(requests.at(-1).SavePolicy, "save");
    assert.match(app.$("#host-status").textContent, /Saved Bracket\.SLDPRT/);
});

test("batch export in the background asks before saving modified documents and honors AutoSaveBeforeExport setting", async () => {
    const bracket = scanOf([row("Bracket", {top: true})]);
    const batchRequests = [];
    const app = await openWindow({scan: bracket, respond: message => {
        if (message.Action !== "batchQueue") return null;
        batchRequests.push(message);
        if (!message.SavePolicy && !message.Settings.AutoSaveBeforeExport) {
            return {type: "confirmSave", files: ["Bracket.SLDPRT"],
                message: "Bracket.SLDPRT has unsaved changes. Background exports read what's saved on disk."};
        }
        return {type: "batchQueued", added: 1,
            results: [{path: message.Paths[0], title: "Bracket.SLDPRT", ok: true, id: "1"}],
            message: "1 of 1 document added to the exports."};
    }});
    app.push({type: "documents", push: true, documents: [{key: "C:\\Jobs\\Bracket.SLDPRT", title: "Bracket.SLDPRT", kind: "part"}], document: "C:\\Jobs\\Bracket.SLDPRT"});
    await app.tick();
    app.$("#open-batch").click();
    const box = app.$$("#batch-open input")[0];
    box.checked = true;
    app.fire(box, "change");
    app.$("#batch-start").click();
    await app.tick();
    assert.equal(app.$("#batch-save-confirm").hidden, false);
    assert.equal(batchRequests[0].SavePolicy, "");

    app.$("#batch-save-confirm-save").click();
    await app.tick();
    assert.equal(app.$("#batch-save-confirm").hidden, true);
    assert.equal(batchRequests[1].SavePolicy, "save");
    assert.match(app.$("#batch-status").textContent, /1 of 1 document added to the exports/);

    app.$("#close-batch").click();
    app.toggle(app.$("#auto-save-before-export"), true);
    app.$("#open-batch").click();
    app.$("#batch-start").click();
    await app.tick();
    assert.equal(app.$("#batch-save-confirm").hidden, true);
    assert.equal(batchRequests[2].Settings.AutoSaveBeforeExport, true);
});
