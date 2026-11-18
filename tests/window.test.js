const test = require("node:test");
const assert = require("node:assert/strict");
const {openWindow, row, flat, scanOf} = require("./harness");

const assembly = () => {
    const top = row("Frame", {kind: "assembly", top: true});
    return [
        top,
        row("Bracket", {quantity: 4, material: "AISI 304", flats: [flat("Cut-List-Item1", "0.06")], sheetBodies: 1}),
        row("Bolt", {quantity: 12, toolbox: true}),
        row("Jig", {excluded: true}),
        row("Panel", {quantity: 2, sheetBodies: 3, flats: [flat("Cut-List-Item1", "0.12", {bodies: 2}), flat("Cut-List-Item2", "0.06")]})
    ];
};

test("a part opens with STEP checked and its file named after the part, in the document's Exports\\STEP folder", async () => {
    const app = await openWindow({scan: scanOf([row("Bracket", {top: true})])});
    assert.deepEqual(app.names(), ["Bracket"]);
    assert.deepEqual(app.files("Bracket"), ["Bracket.step"]);
    assert.equal(app.$("#export").textContent, "Export 1 file");
    assert.equal(app.$("#export").disabled, false);
    app.$("#refresh").click();
    await app.tick();
    app.$$("#rows tr")[0].click();
    const details = app.$$("#file-list li").map(li => li.textContent);
    assert.deepEqual(details, ["C:\\Jobs\\Exports\\STEP\\Bracket.step"]);
});

test("Toolbox parts and components excluded from the BOM start unchecked, and quantities are shown", async () => {
    const app = await openWindow({scan: scanOf(assembly())});
    assert.deepEqual(app.names(), ["Frame", "Bracket", "Bolt", "Jig", "Panel"]);
    assert.equal(app.row("Bolt").cells[0].querySelector("input").checked, false);
    assert.equal(app.row("Jig").cells[0].querySelector("input").checked, false);
    assert.equal(app.row("Bracket").cells[4].textContent, "4");
    assert.match(app.row("Bolt").cells[6].textContent, /Toolbox/);
    assert.equal(app.$("#selection-count").textContent, "3 of 5 checked");

    app.toggle(app.$("#uncheck-toolbox"), false);
    assert.equal(app.row("Bolt").cells[0].querySelector("input").checked, true);

    app.filter("sheet");
    assert.deepEqual(app.names(), ["Bracket", "Panel"]);
    app.filter("assembly");
    assert.deepEqual(app.names(), ["Frame"]);
    app.filter("all");
    app.toggle(app.$("#checked-only"), true);
    assert.deepEqual(app.names(), ["Frame", "Bracket", "Bolt", "Panel"]);
});

test("flat patterns: one file per cut-list item, {item} dropped when a part has only one", async () => {
    const app = await openWindow({scan: scanOf(assembly())});
    assert.deepEqual(app.files("Bracket"), ["Bracket.step", "Bracket.dxf"]);
    assert.deepEqual(app.files("Panel"), ["Panel.step", "Panel_Cut-List-Item1.dxf", "Panel_Cut-List-Item2.dxf"]);
    // Assemblies have no flat patterns.
    assert.deepEqual(app.files("Frame"), ["Frame.step"]);

    app.type(app.$("#flat-template"), "{name} {thickness} x{qty}");
    assert.deepEqual(app.files("Panel").slice(1), ["Panel 0.12 x4.dxf", "Panel 0.06 x2.dxf"]);
    assert.deepEqual(app.files("Bracket").slice(1), ["Bracket 0.06 x4.dxf"]);

    app.select(app.$("#flat-format"), "none");
    assert.deepEqual(app.files("Panel"), ["Panel.step"]);
    app.select(app.$("#flat-format"), "dwg");
    assert.equal(app.files("Panel")[1].endsWith(".dwg"), true);
});

test("flat patterns can be sorted into folders by material and thickness", async () => {
    const app = await openWindow({scan: scanOf(assembly())});
    app.choose("flat-grouping", "material");
    app.$$("#rows tr")[1].click();
    const files = app.$$("#file-list li").map(li => li.textContent);
    assert.deepEqual(files, ["C:\\Jobs\\Exports\\STEP\\Bracket.step", "C:\\Jobs\\Exports\\DXF\\AISI 304 0.06\\Bracket.dxf"]);
    app.choose("flat-grouping", "thickness");
    app.toggle(app.$("#folder-per-format"), false);
    app.$$("#rows tr")[1].click();
    assert.deepEqual(app.$$("#file-list li").map(li => li.textContent),
        ["C:\\Jobs\\Exports\\Bracket.step", "C:\\Jobs\\Exports\\0.06\\Bracket.dxf"]);
});

test("names are cleaned: forbidden characters, blank fields and their separators, custom properties", async () => {
    const part = row("Plate", {top: true, properties: {Description: 'PLATE 1/4" X 6"', "Part Number": "P-100", Revision: ""}});
    const app = await openWindow({scan: scanOf([part])});
    app.type(app.$("#name-template"), "{prop:part number} - {description} - {prop:Revision}");
    assert.deepEqual(app.files("Plate"), ["P-100 - PLATE 1_4_ X 6_.step"]);
    app.type(app.$("#name-template"), "{prop:Revision}_{name}");
    assert.deepEqual(app.files("Plate"), ["Plate.step"]);
    app.type(app.$("#name-template"), "{prop:Missing}");
    assert.deepEqual(app.files("Plate"), ["Plate.step"]);
});

test("unknown fields stop the export and say why", async () => {
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})])});
    app.type(app.$("#name-template"), "{name}_{thickness}");
    assert.equal(app.$("#export").disabled, true);
    assert.match(app.$("#status").textContent, /\{thickness\} can only be used in flat-pattern names/);
    assert.equal(app.$("#name-template").classList.contains("invalid"), true);
    app.type(app.$("#name-template"), "{nmae}");
    assert.match(app.$("#status").textContent, /\{nmae\} isn't a field/);
    app.type(app.$("#name-template"), "{name}");
    assert.equal(app.$("#export").disabled, false);
    assert.equal(app.$("#status").textContent, "");
});

test("two files with one name get the configuration added, then a number", async () => {
    const rows = [row("Frame", {kind: "assembly", top: true}), row("Leg", {configuration: "Short"}), row("Leg", {configuration: "Long"}),
        row("Leg", {configuration: "Long", key: "other|Long"})];
    const app = await openWindow({scan: scanOf(rows)});
    const files = app.$$("#rows tr").slice(1).map(tr => tr.cells[5].textContent);
    assert.deepEqual(files, ["Leg.step", "Leg_Long.step", "Leg (2).step"]);
});

test("the folder must be known: unsaved documents and relative folders are caught", async () => {
    const unsaved = scanOf([row("Part1", {top: true, path: ""})], {documentFolder: "", document: "title:Part1", documentTitle: "Part1"});
    const app = await openWindow({scan: unsaved});
    assert.equal(app.$("#export").disabled, true);
    assert.match(app.$("#status").textContent, /hasn't been saved yet/);
    app.select(app.$("#output-location"), "custom");
    assert.match(app.$("#status").textContent, /Choose the folder/);
    app.type(app.$("#output-folder"), "Exports");
    assert.match(app.$("#status").textContent, /full folder path/);
    app.type(app.$("#output-folder"), "D:\\Shop\\");
    app.type(app.$("#subfolder"), "Job 12\\..\\Laser");
    assert.equal(app.$("#export").disabled, false);
    app.$$("#rows tr")[0].click();
    assert.deepEqual(app.$$("#file-list li").map(li => li.textContent), ["D:\\Shop\\Job 12\\Laser\\STEP\\Part1.step"]);
});

test("export sends every file, shows progress and results, and Stop asks the add-in to stop", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action !== "export") return null;
        exportRequest = message;
        return null;
    }});
    app.format("iges", true);
    assert.equal(app.$("#export").textContent, "Export 9 files");
    app.$("#export").click();
    await app.tick();
    assert.equal(exportRequest.Outputs.length, 9);
    assert.deepEqual(exportRequest.Outputs[0], {Row: "c:\\jobs\\frame.sldasm|Default", Kind: "model", Format: "step", Item: "", File: "C:\\Jobs\\Exports\\STEP\\Frame.step"});
    assert.deepEqual(exportRequest.Outputs.find(output => output.Kind === "flat" && output.Row.includes("panel") && output.Item === "Cut-List-Item2"),
        {Row: "c:\\jobs\\panel.sldprt|Default", Kind: "flat", Format: "dxf", Item: "Cut-List-Item2", File: "C:\\Jobs\\Exports\\DXF\\Panel_Cut-List-Item2.dxf"});
    assert.equal(exportRequest.Settings.Formats, "step,iges");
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
    assert.match(app.row("Frame").cells[6].textContent, /1 failed/);
    assert.match(app.row("Bracket").cells[6].textContent, /3 exported/);
    app.row("Frame").click();
    assert.match(app.$("#file-list").textContent, /SolidWorks couldn't export Frame\.igs/);

    app.$("#open-folder").click();
    await app.tick();
    assert.equal(app.last("openFolder").Folder, "C:\\Jobs\\Exports");
});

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
    app.format("stl", true);
    app.type(app.$("#subfolder"), "Laser");
    app.$("#open-settings").click();
    app.$('[data-settings-tab="presets"]').click();
    app.type(app.$("#preset-name"), "Laser shop");
    app.$("#preset-store").click();
    await app.tick();
    const stored = JSON.parse(app.last("presets").PresetsJson);
    assert.equal(stored[0].name, "Laser shop");
    assert.equal(stored[0].settings.Formats, "step,stl");
    assert.equal(stored[0].settings.Subfolder, "Laser");
    assert.equal("Theme" in stored[0].settings, false);
    assert.equal(app.last("presets").ActivePreset, "Laser shop");
    assert.equal(app.$("#preset-indicator").textContent, "Preset: Laser shop");

    app.$("#close-settings").click();
    app.format("stl", false);
    assert.equal(app.$("#preset-indicator").textContent, "Preset: Laser shop (changed)");
    app.$("#open-settings").click();
    app.select(app.$("#preset-list"), "Laser shop");
    app.$("#preset-load").click();
    await app.tick();
    assert.equal(app.$('#format-choices input[data-format="stl"]').checked, true);
    assert.equal(app.$("#preset-indicator").textContent, "Preset: Laser shop");
});

test("the add-in can suggest switching documents, and a closed document empties the list", async () => {
    const other = scanOf([row("Cover", {top: true})]);
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})]),
        respond: message => message.Action === "selectDocument" ? other : null});
    app.push({type: "documents", push: true, documents: [{key: "C:\\Jobs\\Plate.SLDPRT", title: "Plate.SLDPRT", kind: "part"},
        {key: "C:\\Jobs\\Cover.SLDPRT", title: "Cover.SLDPRT", kind: "part"}], document: "C:\\Jobs\\Plate.SLDPRT",
        suggest: "C:\\Jobs\\Cover.SLDPRT", suggestTitle: "Cover.SLDPRT"});
    await app.tick();
    assert.equal(app.$("#confirm").hidden, false);
    assert.match(app.$("#confirm-text").textContent, /Cover\.SLDPRT/);
    app.$("#confirm-yes").click();
    await app.tick();
    assert.equal(app.last("selectDocument").DocumentKey, "C:\\Jobs\\Cover.SLDPRT");
    assert.deepEqual(app.names(), ["Cover"]);

    app.push({type: "documents", push: true, documents: [], document: "", closed: true, message: "Cover.SLDPRT was closed."});
    await app.tick();
    assert.deepEqual(app.names(), []);
    assert.equal(app.$("#export").disabled, true);
    assert.equal(app.$("#host-status").textContent, "Cover.SLDPRT was closed.");
});

test("Every configuration is offered for parts only and rescans when changed", async () => {
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})]),
        respond: message => message.Action === "refresh" ? scanOf([row("Plate", {top: true}), row("Plate", {top: true, configuration: "Thin"})]) : null});
    assert.equal(app.$("#all-configurations-option").hidden, false);
    app.toggle(app.$("#all-configurations"), true);
    await app.tick();
    assert.equal(app.last("refresh").Settings.AllConfigurations, true);
    assert.deepEqual(app.names(), ["Plate", "Plate"]);
    assert.deepEqual(app.$$("#rows tr").map(tr => tr.cells[5].textContent), ["Plate.step", "Plate_Thin.step"]);

    const asm = await openWindow({scan: scanOf(assembly())});
    assert.equal(asm.$("#all-configurations-option").hidden, true);
});
