// Settings and presets: what's kept, saved and put back.
const test = require("node:test");
const assert = require("node:assert/strict");
const {openWindow, row, flat, body, scanOf} = require("./harness");
const {assembly, multibody} = require("./fixtures");

test("export options and appearance are kept in the settings and saved with Save settings", async () => {
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})]), respond: message => message.Action === "save" ? {type: "saved"} : null});
    app.$("#open-settings").click();
    assert.equal(app.$("#save").disabled, true);
    app.choose("step-ap", "242");
    app.select(app.$("#dxf-version"), "R12");
    app.toggle(app.$('[data-flat-option="64"]'), true);
    app.toggle(app.$('[data-flat-option="4"]'), false);
    app.choose("conflict", "number");
    app.choose("theme", "gray");
    assert.equal(app.window.document.documentElement.classList.contains("gray"), true);
    assert.equal(app.$("#save").disabled, false);
    app.$("#save").click();
    await app.tick();
    const saved = app.last("save").Settings;
    assert.equal(saved.StepAP, 242);
    assert.equal(saved.DxfVersion, "R12");
    assert.equal(saved.FlatOptions, 1 + 64);
    assert.equal(saved.Conflict, "number");
    assert.equal(saved.Theme, "gray");
    assert.equal(app.$("#save-status").textContent, "Settings saved.");
    assert.equal(app.$("#save").disabled, true);
});

test("presets store the export settings, and loading one puts them back", async () => {
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})]),
        respond: message => message.Action === "presets" ? {type: "presets"} : null});
    app.setDefault("part", "stl", true);
    app.type(app.$("#subfolder"), "Laser");
    app.$("#open-settings").click();
    app.$('[data-settings-tab="presets"]').click();
    app.type(app.$("#preset-name"), "Laser shop");
    app.$("#preset-store").click();
    await app.tick();
    const stored = JSON.parse(app.last("presets").PresetsJson);
    assert.equal(stored[0].name, "Laser shop");
    assert.equal(stored[0].settings.PartFormats, "step,stl");
    assert.equal(stored[0].settings.Subfolder, "Laser");
    assert.equal("Theme" in stored[0].settings, false);
    assert.equal(app.last("presets").ActivePreset, "Laser shop");
    assert.equal(app.$("#preset-indicator").textContent, "Preset: Laser shop");

    app.$("#close-settings").click();
    app.setDefault("part", "stl", false);
    assert.equal(app.$("#preset-indicator").textContent, "Preset: Laser shop (changed)");
    app.$("#open-settings").click();
    app.select(app.$("#preset-list"), "Laser shop");
    app.$("#preset-load").click();
    await app.tick();
    assert.equal(app.$('#defaults-body input[data-kind="part"][data-format="stl"]').checked, true);
    assert.equal(app.$("#preset-indicator").textContent, "Preset: Laser shop");
});

test("loading a preset that changes what the scan finds rescans when Settings closes", async () => {
    const app = await openWindow({scan: scanOf(assembly()),
        respond: message => message.Action === "presets" ? {type: "presets"} : message.Action === "refresh" ? scanOf(assembly()) : null});
    app.$("#open-settings").click();
    app.$('[data-settings-tab="presets"]').click();
    // Store a preset without sub-assemblies, then put the setting back by hand.
    app.toggle(app.$("#include-subassemblies"), false);
    app.type(app.$("#preset-name"), "Parts only");
    app.$("#preset-store").click();
    await app.tick();
    app.toggle(app.$("#include-subassemblies"), true);
    app.$("#close-settings").click();
    await app.tick();
    const before = app.sent.filter(message => message.Action === "refresh").length;

    // A preset that only changes formats doesn't rescan; this one changes Include sub-assemblies, so it does.
    app.$("#open-settings").click();
    app.select(app.$("#preset-list"), "Parts only");
    app.$("#preset-load").click();
    await app.tick();
    app.$("#close-settings").click();
    await app.tick();
    const refreshes = app.sent.filter(message => message.Action === "refresh");
    assert.equal(refreshes.length, before + 1);
    assert.equal(refreshes.at(-1).Settings.IncludeSubassemblies, false);
});

test("the body preview settings are kept with the other settings", async () => {
    const app = await openWindow({scan: scanOf(multibody()), respond: message => message.Action === "save" ? {type: "saved"} : null});
    app.$("#open-settings").click();
    app.$('[data-settings-tab="appearance"]').click();
    app.select(app.$("#display-style"), "wireframe");
    app.toggle(app.$("#perspective"), true);
    app.toggle(app.$("#part-colors"), false);
    app.$("#save").click();
    await app.tick();
    const saved = app.last("save").Settings;
    assert.equal(saved.DisplayStyle, "wireframe");
    assert.equal(saved.Perspective, true);
    assert.equal(saved.PartColors, false);
});

test("bend lines in DXF files: layer, look and notes are settings, and need bend lines exported", async () => {
    const app = await openWindow({scan: scanOf(assembly()), respond: message => message.Action === "save" ? {type: "saved"} : null});
    app.$("#open-settings").click();
    assert.equal(app.$("#bend-styling").checked, true);
    assert.equal(app.$("#bend-layer").value, "BEND");
    assert.equal(app.$("#bend-lineweight").value, "25");
    // Notes are off to start with, so their fields are too.
    assert.equal(app.$("#bend-notes").checked, false);
    assert.equal(app.$("#bend-note-format").disabled, true);

    app.type(app.$("#bend-layer"), "BENDS");
    app.select(app.$("#bend-color"), "3");
    app.select(app.$("#bend-linetype"), "CENTER");
    app.select(app.$("#bend-lineweight"), "50");
    app.toggle(app.$("#bend-notes"), true);
    assert.equal(app.$("#bend-note-format").disabled, false);
    app.type(app.$("#bend-note-format"), "{direction} {angle}\u00B0");
    app.type(app.$("#bend-note-height"), "4.5");

    // Without bend lines in the export there's nothing to style or note.
    app.toggle(app.$('[data-flat-option="4"]'), false);
    assert.equal(app.$("#bend-styling").disabled, true);
    assert.equal(app.$("#bend-notes").disabled, true);
    assert.equal(app.$("#bend-layer").disabled, true);
    app.toggle(app.$('[data-flat-option="4"]'), true);
    assert.equal(app.$("#bend-layer").disabled, false);

    app.$("#save").click();
    await app.tick();
    const saved = app.last("save").Settings;
    assert.equal(saved.BendLayer, "BENDS");
    assert.equal(saved.BendColor, 3);
    assert.equal(saved.BendLinetype, "CENTER");
    assert.equal(saved.BendLineweight, 50);
    assert.equal(saved.BendNotes, true);
    assert.equal(saved.BendNoteFormat, "{direction} {angle}\u00B0");
    assert.equal(saved.BendNoteHeight, 4.5);
});

test("3D format options start at SolidWorks' setting, and a choice is saved by key", async () => {
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})]), respond: message => message.Action === "save" ? {type: "saved"} : null});
    app.$("#open-settings").click();
    const units = app.$('[data-format-option="stl.units"]');
    assert.equal(units.value, "");
    assert.deepEqual([...units.options].map(option => option.textContent), ["SolidWorks' setting", "Millimeters", "Inches"]);
    assert.match(app.$("#format-options").textContent, /Parasolid/);
    assert.match(app.$("#format-options").textContent, /Older programs/);
    app.select(units, "3");
    app.$("#save").click();
    await app.tick();
    assert.deepEqual(app.last("save").Settings.FormatOptions, {"stl.units": 3});
    app.select(units, "");
    app.$("#save").click();
    await app.tick();
    assert.deepEqual(app.last("save").Settings.FormatOptions, {});
    assert.equal(app.$("#format-options-none").hidden, true);
});

test("drawing search folders, PDF watermark, Keep PDM, and diagnostics zip work in Settings", async () => {
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action === "save") return {type: "saved"};
        if (message.Action === "refresh") return scanOf(assembly());
        if (message.Action === "browse" && message.Purpose === "drawings") return {type: "folder", path: "C:\\Vault\\Drawings"};
        if (message.Action === "diagnostics") return {type: "done", message: "Saved diagnostics to C:\\Temp\\diag.zip."};
        return null;
    }});
    app.$("#open-settings").click();
    app.type(app.$("#drawing-folder-input"), "..\\Drawings");
    app.$("#add-drawing-folder-text").click();
    app.$("#browse-drawing-folder").click();
    await app.tick();
    app.toggle(app.$("#drawing-subfolders"), true);

    assert.equal(app.$("#pdf-watermark-text").disabled, true);
    app.toggle(app.$("#pdf-watermark"), true);
    assert.equal(app.$("#pdf-watermark-text").disabled, false);
    app.type(app.$("#pdf-watermark-text"), "FOR REVIEW REV {rev}");

    assert.equal(app.$("#keep-pdm-addin").disabled, false);
    app.toggle(app.$("#keep-pdm-addin"), true);
    app.toggle(app.$("#export-in-my-solidworks"), true);
    assert.equal(app.$("#keep-pdm-addin").disabled, true);
    app.toggle(app.$("#export-in-my-solidworks"), false);

    app.$("#save").click();
    await app.tick();
    const saved = app.last("save").Settings;
    assert.deepEqual(saved.DrawingFolders, ["..\\Drawings", "C:\\Vault\\Drawings"]);
    assert.equal(saved.DrawingSubfolders, true);
    assert.equal(saved.PdfWatermark, true);
    assert.equal(saved.PdfWatermarkText, "FOR REVIEW REV {rev}");
    assert.equal(saved.KeepPdmAddIn, true);

    app.$("#save-diagnostics").click();
    await app.tick();
    assert.ok(app.last("diagnostics"));
    assert.match(app.$("#save-status").textContent, /Saved diagnostics/);

    // Changing drawing folders triggers a rescan when Settings closes.
    const beforeRefresh = app.sent.filter(m => m.Action === "refresh").length;
    app.$("#close-settings").click();
    await app.tick();
    assert.equal(app.sent.filter(m => m.Action === "refresh").length, beforeRefresh + 1);
});

test("team presets folder loads read-only [Team] presets that can be loaded without overwriting shared files", async () => {
    const teamPreset = {name: "Company Release", shared: true, settings: {PartFormats: "step,x_t", PdfWatermark: true, PdfWatermarkText: "RELEASED"}};
    const app = await openWindow({
        scan: scanOf([row("Plate", {top: true})]),
        respond: message => {
            if (message.Action === "browse" && message.Purpose === "teamPresets") return {type: "folder", path: "Z:\\CAD\\Presets"};
            if (message.Action === "teamPresets") {
                return {type: "teamPresets", presets: message.Settings.TeamPresetsFolder ? [teamPreset] : []};
            }
            if (message.Action === "presets") return {type: "presets"};
            return null;
        }
    });
    app.$("#open-settings").click();
    app.$('[data-settings-tab="presets"]').click();
    app.$("#browse-team-presets").click();
    await app.tick();
    await app.tick();
    assert.equal(app.$("#team-presets-folder").value, "Z:\\CAD\\Presets");
    const options = [...app.$("#preset-list").options];
    assert.equal(options.length, 1);
    assert.match(options[0].textContent, /Company Release \[Team\]/);

    app.select(app.$("#preset-list"), "team:Company Release");
    assert.equal(app.$("#preset-load").disabled, false);
    assert.equal(app.$("#preset-rename").disabled, true);
    assert.equal(app.$("#preset-delete").disabled, true);

    app.$("#preset-load").click();
    await app.tick();
    assert.equal(app.$("#pdf-watermark").checked, true);
    assert.equal(app.$("#pdf-watermark-text").value, "RELEASED");
    // Shared team presets are never persisted into personal HKCU PresetsJson.
    assert.deepEqual(JSON.parse(app.last("presets").PresetsJson), []);

    app.$("#clear-team-presets").click();
    await app.tick();
    assert.equal(app.$("#team-presets-folder").value, "");
    assert.equal(app.$("#preset-list").options.length, 0);
});
