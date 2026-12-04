const test = require("node:test");
const assert = require("node:assert/strict");
const {openWindow, row, flat, body, drawing, scanOf} = require("./harness");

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
    assert.match(app.row("Bolt").cells[7].textContent, /Toolbox/);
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

    app.setFormat("Panel", "dxf", false);
    assert.deepEqual(app.files("Panel"), ["Panel.step"]);
    app.setFormat("Panel", "dwg", true);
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
    assert.match(app.$("#status").textContent, /\{thickness\} can only be used in body and flat-pattern names/);
    assert.equal(app.$("#name-template").classList.contains("invalid"), true);
    app.type(app.$("#name-template"), "{nmae}");
    assert.match(app.$("#status").textContent, /\{nmae\} isn't a field/);
    app.type(app.$("#name-template"), "{name}");
    assert.equal(app.$("#export").disabled, false);
    assert.equal(app.$("#status").textContent, "");
});

test("files that would share a name each get their configuration added, then a number", async () => {
    const rows = [row("Frame", {kind: "assembly", top: true}), row("Leg", {configuration: "Short"}), row("Leg", {configuration: "Long"}),
        row("Leg", {configuration: "Long", key: "other|Long"}), row("Foot", {key: "foot-a|Default"}), row("Foot", {key: "foot-b|Default"})];
    const app = await openWindow({scan: scanOf(rows)});
    const files = app.$$("#rows tr").slice(1).map(tr => tr.cells[6].textContent);
    // Both configurations are named, not just the second; the same configuration twice gets a number; so do two
    // files with nothing else to tell them apart.
    assert.deepEqual(files, ["Leg_Short.step", "Leg_Long.step", "Leg_Long (2).step", "Foot.step", "Foot (2).step"]);
});

test("Select all leaves out bodies with nothing to export", async () => {
    const app = await openWindow({scan: scanOf(multibody())});
    app.$("#select-all").checked = false;
    app.fire(app.$("#select-all"), "change");
    app.$("#select-all").checked = true;
    app.fire(app.$("#select-all"), "change");
    // The sheet-metal bodies have DXF; the weldment's bodies have no formats to start with.
    assert.equal(app.checked("Sidein Enclosure"), true);
    assert.equal(app.checked("TUBE 2 X 2 X 0.25 <1>in Base"), false);
    assert.equal(app.checked("Base"), true);
    // Everything that can be exported is checked, so the heading's box is fully checked.
    assert.equal(app.$("#select-all").checked, true);
    assert.equal(app.$("#select-all").indeterminate, false);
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
    assert.match(app.row("Frame").cells[7].textContent, /1 failed/);
    assert.match(app.row("Bracket").cells[7].textContent, /3 exported/);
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

test("a change redraws only the rows it changes", async () => {
    const app = await openWindow({scan: scanOf(assembly())});
    const bolt = app.row("Bolt"), panel = app.row("Panel");
    app.check("Bracket", false);
    // Bracket's line was built again; the others are the same elements as before.
    assert.equal(app.row("Bolt"), bolt);
    assert.equal(app.row("Panel"), panel);
    assert.equal(app.row("Bracket").classList.contains("unchecked"), true);
    // A format change for every part rebuilds those lines.
    app.setDefault("part", "stl", true);
    assert.notEqual(app.row("Bolt"), bolt);
    assert.equal(app.formats("Bolt"), "STEP, STL");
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
    assert.deepEqual(app.$$("#rows tr").map(tr => tr.cells[6].textContent), ["Plate_Default.step", "Plate_Thin.step"]);

    const asm = await openWindow({scan: scanOf(assembly())});
    assert.equal(asm.$("#all-configurations-option").hidden, true);
});

// A weldment with two cut-list items, and a multibody sheet-metal part.
const multibody = () => [
    row("Frame", {kind: "assembly", top: true}),
    row("Base", {quantity: 2, material: "A500", bodies: [
        body("TUBE 2 X 2 X 0.25 <1>", {bodies: 4, properties: {Description: "TUBE 2 X 2 X 0.25", LENGTH: "36"}}),
        body("PLATE <2>", {properties: {Description: "PLATE 0.5 X 6 X 6"}})]}),
    row("Enclosure", {flats: [flat("Side", "0.06"), flat("Top", "0.12")], bodies: [
        body("Side", {sheet: true, properties: {"Sheet Metal Thickness": "0.06"}}), body("Top", {sheet: true})]})
];

test("multibody parts list their bodies under them, with a Bodies filter", async () => {
    const app = await openWindow({scan: scanOf(multibody())});
    // A body's name cell holds the body and, underneath, "in" its part.
    assert.deepEqual(app.names(), ["Frame", "Base", "TUBE 2 X 2 X 0.25 <1>in Base", "PLATE <2>in Base",
        "Enclosure", "Sidein Enclosure", "Topin Enclosure"]);
    assert.equal(app.row("TUBE 2 X 2 X 0.25 <1>in Base").cells[0].querySelector("input").checked, false);
    assert.equal(app.row("TUBE 2 X 2 X 0.25 <1>in Base").cells[4].textContent, "8");
    assert.match(app.row("TUBE 2 X 2 X 0.25 <1>in Base").cells[2].textContent, /^Body$/);
    assert.match(app.row("Sidein Enclosure").cells[2].textContent, /Sheet-metal body/);
    app.filter("body");
    assert.equal(app.names().length, 4);
    app.filter("sheet");
    assert.deepEqual(app.names(), ["Enclosure", "Sidein Enclosure", "Topin Enclosure"]);
    app.filter("part");
    assert.deepEqual(app.names(), ["Base", "Enclosure"]);
});

test("a checked body is exported from its part, named by the body template", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(multibody()), respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.check("Base", false);
    app.setFormat("TUBE 2 X 2 X 0.25 <1>in Base", "step", true);
    app.check("TUBE 2 X 2 X 0.25 <1>in Base", true);
    app.type(app.$("#body-template"), "{description} L{length} x{qty}");
    assert.deepEqual(app.files("TUBE 2 X 2 X 0.25 <1>in Base"), ["TUBE 2 X 2 X 0.25 L36 x8.step"]);
    app.$("#export").click();
    await app.tick();
    const output = exportRequest.Outputs.find(candidate => candidate.Kind === "body");
    assert.deepEqual(output, {Row: "c:\\jobs\\base.sldprt|Default", Kind: "body", Format: "step", Item: "TUBE 2 X 2 X 0.25 <1>",
        File: "C:\\Jobs\\Exports\\STEP\\TUBE 2 X 2 X 0.25 L36 x8.step"});
    assert.equal(exportRequest.Settings.BodyNameTemplate, "{description} L{length} x{qty}");
});

test("a multibody sheet-metal part: one STEP of the part, and a DXF of each body's flat pattern, to start with", async () => {
    const app = await openWindow({scan: scanOf(multibody())});
    // The part's own STEP is the whole part; the flat patterns come from its sheet-metal bodies, checked with it.
    assert.deepEqual(app.files("Enclosure"), ["Enclosure.step"]);
    assert.equal(app.checked("Sidein Enclosure"), true);
    assert.equal(app.checked("Topin Enclosure"), true);
    assert.deepEqual(app.files("Sidein Enclosure"), ["Enclosure_Side.dxf"]);
    assert.equal(app.formats("Enclosure"), "STEP \u00B7 bodies: DXF");
    // Bodies that aren't sheet metal have nothing to export to start with, so they stay unchecked.
    assert.equal(app.checked("TUBE 2 X 2 X 0.25 <1>in Base"), false);
    assert.equal(app.formats("Base"), "STEP");
    // Unchecking the part unchecks its bodies; checking it again brings back those with something to export.
    app.check("Enclosure", false);
    assert.equal(app.checked("Sidein Enclosure"), false);
    app.check("Enclosure", true);
    assert.equal(app.checked("Topin Enclosure"), true);
    assert.equal(app.$("#export").textContent, "Export 5 files");
});

test("a body is shown in the 3D viewer with its own geometry; parts show their saved preview", async () => {
    const triangle = [0, 0, 0, 1, 0, 0, 0, 1, 0];
    const app = await openWindow({scan: scanOf(multibody()), respond: message => {
        if (message.Action !== "preview") return null;
        if (message.Item) return {type: "preview", key: message.RowKey, item: message.Item, image: "", mesh: triangle, meshFaces: [1], meshColors: [], color: null};
        return {type: "preview", key: message.RowKey, image: "iVBORw0KGgo="};
    }});
    app.row("PLATE <2>in Base").click();
    await app.tick();
    const asked = app.sent.filter(message => message.Action === "preview").at(-1);
    assert.equal(asked.RowKey, "c:\\jobs\\base.sldprt|Default");
    assert.equal(asked.Item, "PLATE <2>");
    assert.equal(app.$("#viewer").hidden, false);
    assert.equal(app.$("#rotate-hint").hidden, false);
    assert.equal(app.$("#preview").hidden, true);
    assert.equal(app.$("#no-preview").hidden, true);

    app.row("Base").click();
    await app.tick();
    assert.equal(app.sent.filter(message => message.Action === "preview").at(-1).Item, undefined);
    assert.equal(app.$("#viewer").hidden, true);
    assert.equal(app.$("#preview").hidden, false);
    assert.equal(app.$("#preview").getAttribute("src"), "data:image/png;base64,iVBORw0KGgo=");

    // Coming back to the body uses what was already sent.
    const count = app.sent.filter(message => message.Action === "preview").length;
    app.row("PLATE <2>in Base").click();
    await app.tick();
    assert.equal(app.sent.filter(message => message.Action === "preview").length, count);
    assert.equal(app.$("#viewer").hidden, false);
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

test("each row has its own formats, starting from its kind's defaults", async () => {
    const app = await openWindow({scan: scanOf(assembly())});
    assert.equal(app.formats("Frame"), "STEP");
    assert.equal(app.formats("Bracket"), "STEP, DXF");
    assert.equal(app.formats("Bolt"), "STEP");

    // Only that row changes, and it's marked as chosen for the row.
    app.setFormat("Bracket", "stl", true);
    app.setFormat("Bracket", "dxf", false);
    assert.equal(app.formats("Bracket"), "STEP, STL");
    assert.deepEqual(app.files("Bracket"), ["Bracket.step", "Bracket.stl"]);
    assert.deepEqual(app.files("Panel"), ["Panel.step", "Panel_Cut-List-Item1.dxf", "Panel_Cut-List-Item2.dxf"]);
    assert.equal(app.row("Bracket").cells[5].querySelector("button").classList.contains("custom"), true);

    // Flat-pattern formats are offered only for sheet metal.
    app.openFormats("Frame");
    assert.equal(app.$("#format-menu").hidden, false);
    assert.equal(app.$("#format-menu-flats").hidden, true);
    app.window.document.body.click();
    assert.equal(app.$("#format-menu").hidden, true);

    // Changing a kind's defaults changes the rows that haven't been given their own.
    app.setDefault("sheet", "dwg", true);
    assert.equal(app.formats("Panel"), "STEP, DXF, DWG");
    assert.equal(app.formats("Bracket"), "STEP, STL");

    // Use defaults puts the row back.
    app.openFormats("Bracket");
    app.$("#format-menu-defaults").click();
    assert.equal(app.formats("Bracket"), "STEP, DXF, DWG");

    // A row with no formats writes nothing, and says so if nothing at all would be written.
    app.setFormat("Frame", "step", false);
    for (const name of ["Bracket", "Panel"]) for (const key of ["step", "dxf", "dwg"]) app.setFormat(name, key, false);
    assert.equal(app.formats("Frame"), "None");
    assert.equal(app.$("#export").disabled, true);
    assert.match(app.$("#status").textContent, /no formats chosen/);
});

test("Copy to checked rows gives them one row's formats, flat patterns only where there are some", async () => {
    const app = await openWindow({scan: scanOf(assembly())});
    app.setFormat("Panel", "x_t", true);
    app.setFormat("Panel", "dwg", true);
    app.openFormats("Panel");
    assert.equal(app.$("#format-menu-copy").textContent, "Copy to 2 checked rows");
    app.$("#format-menu-copy").click();
    assert.equal(app.formats("Frame"), "STEP, x_t");
    assert.equal(app.formats("Bracket"), "STEP, x_t, DXF, DWG");
    // Unchecked rows are left alone.
    assert.equal(app.formats("Bolt"), "STEP");
    assert.match(app.$("#host-status").textContent, /Copied STEP, x_t, DXF, DWG to 2 checked rows/);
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

test("a part's flat patterns can go in one DXF or DWG, offered only for parts with more than one", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(multibody()), respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.openFormats("Enclosure");
    assert.ok(app.$('#format-menu input[data-format="dxfall"]'));
    assert.ok(app.$('#format-menu input[data-format="dwgall"]'));
    app.window.document.body.click();
    // A body's own checklist has no "all in one".
    app.openFormats("Sidein Enclosure");
    assert.equal(app.$('#format-menu input[data-format="dxfall"]'), null);
    app.window.document.body.click();

    app.setEach("Enclosure", "dxf", false);
    app.setFormat("Enclosure", "dxfall", true);
    app.setFormat("Enclosure", "dwgall", true);
    assert.equal(app.formats("Enclosure"), "STEP, DXF (1 file), DWG (1 file)");
    assert.deepEqual(app.files("Enclosure"), ["Enclosure.step", "Enclosure.dxf", "Enclosure.dwg"]);
    app.type(app.$("#flat-template"), "{name} {thickness} x{qty}");
    assert.deepEqual(app.files("Enclosure").slice(1), ["Enclosure Mixed x2.dxf", "Enclosure Mixed x2.dwg"]);

    app.$("#export").click();
    await app.tick();
    const combined = exportRequest.Outputs.filter(output => output.Kind === "flats");
    assert.deepEqual(combined, [
        {Row: "c:\\jobs\\enclosure.sldprt|Default", Kind: "flats", Format: "dxf", Item: "", File: "C:\\Jobs\\Exports\\DXF\\Enclosure Mixed x2.dxf"},
        {Row: "c:\\jobs\\enclosure.sldprt|Default", Kind: "flats", Format: "dwg", Item: "", File: "C:\\Jobs\\Exports\\DWG\\Enclosure Mixed x2.dwg"}]);
    // The bodies' DXF was turned off, so no single flat patterns.
    assert.equal(exportRequest.Outputs.filter(output => output.Kind === "flat").length, 0);
});

test("one file for all flat patterns can be a default for sheet-metal parts, and labels are a setting", async () => {
    const app = await openWindow({scan: scanOf(multibody())});
    app.$("#open-settings").click();
    assert.ok(app.$('#defaults-body input[data-kind="sheet"][data-format="dxfall"]'));
    assert.ok(app.$('#defaults-body input[data-kind="sheet"][data-format="dwgall"]'));
    assert.equal(app.$('#defaults-body input[data-kind="body"][data-format="dxfall"]'), null);
    assert.equal(app.$('#defaults-body input[data-kind="part"][data-format="dxfall"]'), null);
    app.setDefault("sheet", "dxfall", true);
    app.toggle(app.$("#label-combined"), false);
    app.$("#close-settings").click();
    assert.equal(app.formats("Enclosure"), "STEP, DXF (1 file) \u00B7 bodies: DXF");
});

test("Each body puts a format on every body and checks them; One file is the whole part", async () => {
    const app = await openWindow({scan: scanOf(multibody())});
    // STEP for each body of the weldment: both bodies get STEP and are checked; the part's own STEP stays as it was.
    app.setEach("Base", "step", true);
    assert.equal(app.checked("TUBE 2 X 2 X 0.25 <1>in Base"), true);
    assert.equal(app.checked("PLATE <2>in Base"), true);
    assert.deepEqual(app.files("PLATE <2>in Base"), ["Base_PLATE _2_.step"]);
    assert.equal(app.formats("Base"), "STEP \u00B7 bodies: STEP");
    // One file off: no STEP of the whole part, just the bodies.
    app.setFormat("Base", "step", false);
    assert.equal(app.formats("Base"), "bodies: STEP");
    assert.deepEqual(app.files("Base"), []);
    // Any format: STL for each body too.
    app.setEach("Base", "stl", true);
    assert.deepEqual(app.files("PLATE <2>in Base"), ["Base_PLATE _2_.step", "Base_PLATE _2_.stl"]);
    // Off again: the bodies left with nothing to export are unchecked.
    app.setEach("Base", "step", false);
    app.setEach("Base", "stl", false);
    assert.equal(app.checked("PLATE <2>in Base"), false);
    assert.equal(app.formats("Base"), "None");

    // 2D the same way: DWG for each sheet-metal body; bodies that aren't sheet metal get no flat-pattern box.
    app.setEach("Enclosure", "dwg", true);
    assert.deepEqual(app.files("Sidein Enclosure"), ["Enclosure_Side.dxf", "Enclosure_Side.dwg"]);
    app.openFormats("Base");
    assert.equal(app.$('#format-menu input[data-each="dxf"]'), null);
    assert.match(app.$("#format-menu-note").textContent, /2 bodies/);
    app.window.document.body.click();

    // A body changed on its own shows as partly on in its part's checklist.
    app.setFormat("Topin Enclosure", "dwg", false);
    app.openFormats("Enclosure");
    const dwg = app.$('#format-menu input[data-each="dwg"]');
    assert.equal(dwg.indeterminate, true);
    // Use defaults puts the part and its bodies back.
    app.$("#format-menu-defaults").click();
    assert.equal(app.formats("Enclosure"), "STEP \u00B7 bodies: DXF");
    assert.deepEqual(app.files("Topin Enclosure"), ["Enclosure_Top.dxf"]);
});

test("Browse is always there; choosing a folder switches to it", async () => {
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})]),
        respond: message => message.Action === "browse" ? {type: "folder", path: "D:\\Laser\\Jobs"} : null});
    assert.equal(app.$("#output-location").value, "document");
    assert.equal(app.$("#browse").disabled, false);
    app.$("#browse").click();
    await app.tick();
    assert.equal(app.last("browse").Folder, "C:\\Jobs");
    assert.equal(app.$("#output-location").value, "custom");
    assert.equal(app.$("#output-folder").value, "D:\\Laser\\Jobs");
    app.$$("#rows tr")[0].click();
    assert.deepEqual(app.$$("#file-list li").map(li => li.textContent), ["D:\\Laser\\Jobs\\Exports\\STEP\\Plate.step"]);
});

// Frame and Bracket have drawings with their names; Enclosure's drawing also shows Bracket.
const withDrawings = () => {
    const rows = assembly();
    const key = name => rows.find(row => row.name === name).key;
    return scanOf(rows, {drawings: [drawing("Frame", [key("Frame")]), drawing("Bracket", [key("Bracket")]),
        drawing("Panel layout", [key("Panel"), key("Bracket")])]});
};

test("drawings are listed under their models in a Drawings tab, unchecked, as PDF to start with", async () => {
    const app = await openWindow({scan: withDrawings()});
    assert.deepEqual(app.names(), ["Frame", "Frameof Frame", "Bracket", "Bracketof Bracket", "Bolt", "Jig", "Panel", "Panel layoutof Panel, Bracket"]);
    assert.equal(app.row("Frameof Frame").cells[0].querySelector("input").checked, false);
    assert.match(app.row("Frameof Frame").cells[2].textContent, /Drawing/);
    assert.equal(app.formats("Frameof Frame"), "PDF");
    app.filter("drawing");
    assert.deepEqual(app.names(), ["Frameof Frame", "Bracketof Bracket", "Panel layoutof Panel, Bracket"]);
    assert.match(app.$('#kind-filters button[data-filter="drawing"]').textContent, /Drawings3/);
    app.filter("all");

    // Checked, a drawing is saved in its own formats and folders: PDF, and DXF apart from the flat patterns.
    app.check("Bracketof Bracket", true);
    app.setFormat("Bracketof Bracket", "dxf", true);
    assert.deepEqual(app.files("Bracketof Bracket"), ["Bracket.pdf", "Bracket.dxf"]);
    app.row("Bracketof Bracket").click();
    assert.deepEqual(app.$$("#file-list li").map(li => li.textContent),
        ["C:\\Jobs\\Exports\\PDF\\Bracket.pdf", "C:\\Jobs\\Exports\\Drawing DXF\\Bracket.dxf"]);
    assert.match(app.$("#details-facts").textContent, /Drawing ofBracket/);
    // Its name can use its model's fields.
    app.type(app.$("#drawing-template"), "{name} {description}");
    app.type(app.$("#drawing-template"), "{name} x{qty}");
    assert.deepEqual(app.files("Bracketof Bracket"), ["Bracket x4.pdf", "Bracket x4.dxf"]);
    app.type(app.$("#drawing-template"), "{name}_{item}");
    assert.match(app.$("#status").textContent, /Drawing names: \{item\} isn't a field/);
});

test("exporting a drawing sends it as a drawing, and formats copy only between drawings", async () => {
    let exportRequest;
    const app = await openWindow({scan: withDrawings(), respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.check("Frameof Frame", true);
    app.check("Bracketof Bracket", true);
    app.setFormat("Frameof Frame", "dwg", true);
    app.openFormats("Frameof Frame");
    assert.equal(app.$("#format-menu-models-heading").textContent, "Drawing");
    // Two drawings are checked; the menu's own row is one, so one other.
    assert.equal(app.$("#format-menu-copy").textContent, "Copy to 1 checked row");
    app.$("#format-menu-copy").click();
    assert.equal(app.formats("Bracketof Bracket"), "PDF, DWG");
    assert.equal(app.formats("Frame"), "STEP");
    app.window.document.body.click();

    app.$("#export").click();
    await app.tick();
    const drawings = exportRequest.Outputs.filter(output => output.Kind === "drawing");
    assert.deepEqual(drawings[0], {Row: "c:\\jobs\\frame.slddrw|drawing", Kind: "drawing", Format: "pdf", Item: "",
        File: "C:\\Jobs\\Exports\\PDF\\Frame.pdf"});
    assert.equal(drawings.length, 4);
});

test("drawing defaults and finding drawings with other names are settings; the latter scans again", async () => {
    const app = await openWindow({scan: withDrawings(), respond: message => message.Action === "refresh" ? withDrawings() : null});
    app.$("#open-settings").click();
    assert.equal(app.$('#defaults-drawings input[data-format="pdf"]').checked, true);
    app.toggle(app.$('#defaults-drawings input[data-format="edrw"]'), true);
    app.toggle(app.$("#find-other-drawings"), true);
    app.$("#close-settings").click();
    await app.tick();
    const refresh = app.last("refresh");
    assert.equal(refresh.Settings.FindOtherDrawings, true);
    assert.equal(refresh.Settings.DrawingFormats, "pdf,edrw");
    assert.equal(app.formats("Frameof Frame"), "PDF, eDrawings");
});

// An assembly with a sub-assembly, Toolbox hardware, and a part used both directly and in the sub-assembly.
const nested = () => {
    const frame = row("Frame", {kind: "assembly", top: true});
    const sub = row("Base Weldment", {kind: "assembly", within: [frame.key]});
    return [frame, sub,
        row("Bolt", {quantity: 12, toolbox: true, within: [frame.key]}),
        row("Bracket", {quantity: 4, within: [frame.key], flats: [flat("Cut-List-Item1", "0.06")], sheetBodies: 1}),
        row("Leg", {quantity: 4, within: [sub.key]}),
        row("Plate", {quantity: 3, within: [frame.key, sub.key]})];
};

test("Each component puts a 3D format on an assembly's parts and sub-assemblies; One file is the assembly", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(nested()), respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.openFormats("Frame");
    // Flat patterns too, as it holds a sheet-metal part (see the next test); here, 3D.
    assert.ok(app.$('#format-menu input[data-each="dxf"]'));
    assert.ok(app.$('#format-menu input[data-each="step"]'));
    assert.match(app.$("#format-menu-note").textContent, /4 components/);
    app.window.document.body.click();
    // To start with everything has STEP, so Each component STEP shows as on.
    assert.equal(app.formats("Frame"), "STEP · components: STEP, DXF");

    // Parasolid for every component, at every level; the Toolbox bolt, unchecked by Settings, is left alone.
    app.setEach("Frame", "x_t", true);
    assert.deepEqual(app.files("Leg"), ["Leg.step", "Leg.x_t"]);
    assert.deepEqual(app.files("Base Weldment"), ["Base Weldment.step", "Base Weldment.x_t"]);
    assert.equal(app.checked("Bolt"), false);
    assert.deepEqual(app.files("Bracket"), ["Bracket.step", "Bracket.x_t", "Bracket.dxf"]);
    // A sub-assembly groups only what's in it.
    assert.equal(app.formats("Base Weldment"), "STEP, x_t · components: STEP, x_t");
    app.setEach("Base Weldment", "step", false);
    assert.deepEqual(app.files("Leg"), ["Leg.x_t"]);
    assert.deepEqual(app.files("Bracket"), ["Bracket.step", "Bracket.x_t", "Bracket.dxf"]);
    app.openFormats("Frame");
    assert.equal(app.$('#format-menu input[data-each="step"]').indeterminate, true);
    app.window.document.body.click();

    // One file off: no STEP of the whole assembly. The assembly's own checkbox doesn't change its components.
    app.setFormat("Frame", "step", false);
    assert.deepEqual(app.files("Frame"), []);
    app.check("Frame", false);
    assert.equal(app.checked("Leg"), true);

    // Off for every component: those left with nothing to export are unchecked.
    app.setEach("Frame", "x_t", false);
    // Plate is in the sub-assembly too, so it lost STEP there; Bracket still has STEP and its flat pattern.
    assert.equal(app.checked("Leg"), false);
    assert.equal(app.checked("Plate"), false);
    assert.equal(app.checked("Bracket"), true);

    app.$("#export").click();
    await app.tick();
    assert.deepEqual(exportRequest.Outputs.filter(output => output.Kind === "model").map(output => output.File.split("\\").pop()),
        ["Base Weldment.step", "Bracket.step"]);

    // Use defaults puts the assembly and its components back as they started.
    app.openFormats("Frame");
    app.$("#format-menu-defaults").click();
    assert.equal(app.checked("Leg"), true);
    assert.deepEqual(app.files("Leg"), ["Leg.step"]);
    assert.equal(app.formats("Frame"), "STEP · components: STEP, DXF");
});

test("a drawing SolidWorks couldn't check is flagged with why", async () => {
    const scan = withDrawings();
    scan.drawings[1].problem = "SolidWorks couldn't say which model this drawing shows.";
    const app = await openWindow({scan});
    const flag = app.row("Bracketof Bracket").querySelector(".flag.warning");
    assert.ok(flag);
    assert.match(flag.title, /couldn't say which model/);
    assert.equal(app.row("Frameof Frame").querySelector(".flag.warning"), null);
});

test("{rev} and {date} fill in the revision and today's date", async () => {
    const app = await openWindow({scan: scanOf([row("Bracket", {top: true, properties: {Revision: "C"}})])});
    app.type(app.$("#name-template"), "{name} rev {rev} {date}");
    const now = new Date();
    const date = now.getFullYear() + "-" + String(now.getMonth() + 1).padStart(2, "0") + "-" + String(now.getDate()).padStart(2, "0");
    assert.deepEqual(app.files("Bracket"), ["Bracket rev C " + date + ".step"]);
    assert.equal(app.$("#name-template").classList.contains("invalid"), false);
    // No revision: the field and its separator drop out.
    const other = await openWindow({scan: scanOf([row("Plate", {top: true})])});
    other.type(other.$("#name-template"), "{name}_{rev}");
    assert.deepEqual(other.files("Plate"), ["Plate.step"]);
});

test("each format's folder can be renamed in Settings", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action === "export") { exportRequest = message; return {type: "exported", ok: true, message: "Done.", folder: "", results: []}; }
        return message.Action === "save" ? {type: "saved"} : null;
    }});
    app.$("#open-settings").click();
    app.type(app.$('[data-folder-key="step"]'), "3D models");
    app.type(app.$('[data-folder-key="flat:dxf"]'), "Laser");
    assert.equal(app.$('[data-folder-key="flat:dwg"]').placeholder, "DWG");
    app.$("#close-settings").click();
    app.$("#export").click();
    await app.tick();
    const folders = new Set(exportRequest.Outputs.map(output => output.File.split("\\").slice(0, -1).join("\\")));
    assert.ok(folders.has("C:\\Jobs\\Exports\\3D models"));
    assert.ok(folders.has("C:\\Jobs\\Exports\\Laser"));
    assert.ok(![...folders].some(folder => folder.endsWith("\\STEP") || folder.endsWith("\\DXF")));
    assert.deepEqual(exportRequest.Settings.FormatFolders, {step: "3D models", "flat:dxf": "Laser"});
    // Blank puts the usual name back.
    app.$("#open-settings").click();
    app.type(app.$('[data-folder-key="step"]'), "");
    app.$("#save").click();
    await app.tick();
    assert.deepEqual(app.last("save").Settings.FormatFolders, {"flat:dxf": "Laser"});
});

test("the build quantity multiplies every quantity, and goes to the add-in", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.type(app.$("#flat-template"), "{name} x{qty}");
    app.type(app.$("#build-quantity"), "5");
    assert.equal(app.row("Bracket").cells[4].textContent, "20");
    // Rows whose file names don't show it are redrawn too.
    assert.equal(app.row("Frame").cells[4].textContent, "5");
    assert.equal(app.row("Bolt").cells[4].textContent, "60");
    assert.deepEqual(app.files("Bracket").slice(1), ["Bracket x20.dxf"]);
    // Out of range is ignored.
    app.type(app.$("#build-quantity"), "0");
    assert.equal(app.row("Bracket").cells[4].textContent, "20");
    app.$("#export").click();
    await app.tick();
    assert.equal(exportRequest.BuildQuantity, 5);
    assert.equal(exportRequest.Report, null);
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

// An assembly with sheet metal: a single-pattern part, and a multibody part with two sheet-metal bodies.
const sheetAssembly = () => {
    const frame = row("Frame", {kind: "assembly", top: true});
    return [frame,
        row("Bracket", {quantity: 4, within: [frame.key], material: "AISI 304", flats: [flat("Cut-List-Item1", "0.06")], sheetBodies: 1}),
        row("Enclosure", {quantity: 2, within: [frame.key], flats: [flat("Side", "0.06"), flat("Top", "0.12")], bodies: [
            body("Side", {sheet: true}), body("Top", {sheet: true})]}),
        row("Bolt", {quantity: 12, toolbox: true, within: [frame.key], flats: [flat("", "0.06")]}),
        row("Leg", {quantity: 4, within: [frame.key]})];
};

test("an assembly's flat patterns: Each component and one DXF of every sheet-metal part", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(sheetAssembly()), respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.openFormats("Frame");
    assert.ok(app.$('#format-menu input[data-each="dxf"]'));
    assert.ok(app.$('#format-menu input[data-format="dxfall"]'));
    // DWG can't be one file across parts.
    assert.equal(app.$('#format-menu input[data-format="dwgall"]'), null);
    app.window.document.body.click();
    // To start with, the parts' flat patterns are DXF (the Toolbox bolt is left out), so Each component DXF is on.
    assert.equal(app.formats("Frame"), "STEP \u00B7 components: STEP, DXF");

    // DWG for each: the single-pattern part gets DWG, the multibody one through its bodies.
    app.setEach("Frame", "dwg", true);
    assert.deepEqual(app.files("Bracket"), ["Bracket.step", "Bracket.dxf", "Bracket.dwg"]);
    assert.deepEqual(app.files("Sidein Enclosure"), ["Enclosure_Side.dxf", "Enclosure_Side.dwg"]);
    assert.equal(app.formats("Bolt"), "STEP, DXF");
    app.setEach("Frame", "dwg", false);
    assert.deepEqual(app.files("Topin Enclosure"), ["Enclosure_Top.dxf"]);

    // One DXF of them all, named by the flat-pattern template with every piece counted.
    app.setFormat("Frame", "dxfall", true);
    app.type(app.$("#flat-template"), "{name} all x{qty}");
    assert.deepEqual(app.files("Frame"), ["Frame.step", "Frame all x8.dxf"]);
    app.$("#export").click();
    await app.tick();
    const all = exportRequest.Outputs.find(output => output.Kind === "asmflats");
    assert.equal(all.Format, "dxf");
    assert.equal(all.File, "C:\\Jobs\\Exports\\DXF\\Frame all x8.dxf");
    assert.deepEqual(all.Item.split("\n"), ["c:\\jobs\\bracket.sldprt|Default", "c:\\jobs\\enclosure.sldprt|Default"]);
});

test("a flat-pattern drawing: one per flat pattern, or a part's all on one sheet", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(multibody()), respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    app.openFormats("Enclosure");
    assert.ok(app.$('#format-menu input[data-each="drw"]'));
    assert.ok(app.$('#format-menu input[data-format="drwall"]'));
    app.window.document.body.click();
    app.setEach("Enclosure", "drw", true);
    app.setFormat("Enclosure", "drwall", true);
    assert.deepEqual(app.files("Sidein Enclosure"), ["Enclosure_Side.dxf", "Enclosure_Side.slddrw"]);
    assert.equal(app.formats("Enclosure"), "STEP, Drawing (1 file) \u00B7 bodies: DXF, Drawing");
    app.$("#export").click();
    await app.tick();
    const drawings = exportRequest.Outputs.filter(output => output.Format === "drw");
    assert.deepEqual(drawings.map(output => [output.Kind, output.Item, output.File]), [
        ["flats", "", "C:\\Jobs\\Exports\\Flat pattern drawings\\Enclosure.slddrw"],
        ["flat", "Side", "C:\\Jobs\\Exports\\Flat pattern drawings\\Enclosure_Side.slddrw"],
        ["flat", "Top", "C:\\Jobs\\Exports\\Flat pattern drawings\\Enclosure_Top.slddrw"]]);
});

test("a batch in the background adds each document to the exports", async () => {
    const bracket = scanOf([row("Bracket", {top: true})]);
    const app = await openWindow({scan: bracket, respond: message => {
        if (message.Action === "selectDocument") return bracket;
        if (message.Action === "export") return {type: "queued", id: "1", message: "Exporting 1 file in the background."};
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
    assert.match(app.$("#batch-progress").textContent, /Bracket\.SLDPRT: added to the exports \(1 file\)/);
    assert.match(app.$("#batch-status").textContent, /1 of 1 document added to the exports/);
    // Nothing of the batch's is followed in the main window.
    assert.equal(app.$("#stop-export").hidden, true);
});

test("a batch scans and exports each document with the Settings defaults, and closes the files it opened", async () => {
    const plate = scanOf([row("Plate", {top: true})]);
    const cover = scanOf([row("Cover", {top: true, flats: [flat("", "0.06")], sheetBodies: 1})]);
    const bracket = scanOf([row("Bracket", {top: true})]);
    const exports = [];
    const app = await openWindow({scan: plate, respond: message => {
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

// A weldment with a plate body given a flat pattern, and a one-body part that's a plate (Settings: plates on).
const plates = () => [
    row("Frame", {kind: "assembly", top: true}),
    row("Base", {quantity: 2, material: "A500",
        flats: [{item: "PLATE <2>", bodies: 2, plate: true, properties: {Description: "PLATE 0.5 X 6 X 6", Thickness: "0.500", "Bounding Box Length": "6.000", "Bounding Box Width": "6.000"}}],
        bodies: [
            body("TUBE 2 X 2 X 0.25 <1>", {bodies: 4, properties: {Description: "TUBE 2 X 2 X 0.25", LENGTH: "36"}}),
            body("PLATE <2>", {bodies: 2, plate: true, properties: {Description: "PLATE 0.5 X 6 X 6"}})]}),
    row("Gusset", {quantity: 4, flats: [{item: "Boss-Extrude1", bodies: 1, plate: true, properties: {Thickness: "0.250", "Bounding Box Length": "4.000", "Bounding Box Width": "3.000"}}]})
];

test("plates: a plate body gets a DXF like a sheet-metal body, with its thickness, and can have a drawing too", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(plates()), settings: {PlateFlats: true, FlatGrouping: "thickness"},
        respond: message => { if (message.Action === "export") exportRequest = message; return null; }});
    assert.equal(app.checked("PLATE <2>in Base"), true);
    // The part's only flat pattern, so {item} is left out of its name, as for sheet metal.
    assert.deepEqual(app.files("PLATE <2>in Base"), ["Base.dxf"]);
    assert.equal(app.checked("TUBE 2 X 2 X 0.25 <1>in Base"), false);
    // A one-body plate part starts like a sheet-metal part: STEP and DXF, sorted by its thickness.
    assert.deepEqual(app.files("Gusset"), ["Gusset.step", "Gusset.dxf"]);
    app.openFormats("Gusset");
    assert.ok(app.$('#format-menu input[data-format="dwg"]'));
    assert.ok(app.$('#format-menu input[data-format="drw"]'));
    app.window.document.body.click();
    app.$("#export").click();
    await app.tick();
    const flats = exportRequest.Outputs.filter(output => output.Kind === "flat");
    assert.deepEqual(flats.map(output => [output.Item, output.File]), [
        ["PLATE <2>", "C:\\Jobs\\Exports\\DXF\\0.500\\Base.dxf"],
        ["Boss-Extrude1", "C:\\Jobs\\Exports\\DXF\\0.250\\Gusset.dxf"]]);
});

test("Give plates a flat pattern is a setting that scans again", async () => {
    const app = await openWindow({scan: scanOf(plates()), respond: message => message.Action === "refresh" ? scanOf(plates()) : null});
    app.$("#open-settings").click();
    assert.equal(app.$("#plate-flats").checked, false);
    app.toggle(app.$("#plate-flats"), true);
    app.$("#close-settings").click();
    await app.tick();
    const refresh = app.sent.filter(message => message.Action === "refresh").at(-1);
    assert.equal(refresh.Settings.PlateFlats, true);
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

test("plates are under a Plates filter of their own, not Sheet metal, which shows only when there are some", async () => {
    const app = await openWindow({scan: scanOf(plates()), settings: {PlateFlats: true}});
    const button = key => app.$(`#kind-filters [data-filter="${key}"]`);
    assert.equal(button("sheet").querySelector(".count").textContent, "0");
    assert.equal(button("plate").querySelector(".count").textContent, "3");
    button("plate").click();
    assert.deepEqual(app.names(), ["Base", "PLATE <2>in Base", "Gusset"]);
    const plain = await openWindow({scan: scanOf(assembly())});
    assert.equal(plain.$('#kind-filters [data-filter="plate"]'), null);
});

test("library folders are a setting: adding or removing one scans again, and purchased parts are tagged", async () => {
    let browsed;
    const app = await openWindow({scan: scanOf([row("Frame", {kind: "assembly", top: true}), row("Washer", {purchased: true}), row("Bolt", {toolbox: true, purchased: true})]),
        respond: message => {
            if (message.Action === "browse") { browsed = message; return {type: "folder", path: "C:\\Vendor\\McMaster"}; }
            if (message.Action === "refresh") return scanOf([row("Frame", {kind: "assembly", top: true})]);
            return null;
        }});
    assert.ok(app.row("Washer").textContent.includes("Purchased"));
    assert.ok(app.row("Bolt").textContent.includes("Toolbox"));
    assert.ok(!app.row("Bolt").textContent.includes("Purchased"));
    app.$("#open-settings").click();
    assert.equal(app.$("#library-folders-none").hidden, false);
    app.$("#add-library-folder").click();
    await app.tick();
    assert.equal(browsed.Purpose, "library");
    assert.deepEqual([...app.$$("#library-folders li span")].map(span => span.textContent), ["C:\\Vendor\\McMaster"]);
    app.$("#close-settings").click();
    await app.tick();
    const refresh = app.sent.filter(message => message.Action === "refresh").at(-1);
    assert.deepEqual(refresh.Settings.LibraryFolders, ["C:\\Vendor\\McMaster"]);
    app.$("#open-settings").click();
    app.$("#library-folders li button").click();
    assert.equal(app.$$("#library-folders li").length, 0);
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
    assert.match(app.row("Bracket").cells[7].textContent, /exported/);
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
    app.$("#open-overnight").click();
    await app.tick();
    assert.equal(app.$("#main-page").hidden, true);
    assert.equal(app.$("#overnight-panel").hidden, false);
    // A later export Windows hasn't scheduled is pointed out.
    assert.equal(app.$("#overnight-scheduled").hidden, false);
    assert.match(app.$("#overnight-scheduled").textContent, /won't start on their own/);
    const jobs = app.$$("#overnight-jobs li");
    assert.equal(jobs.length, 2);
    assert.match(jobs[0].textContent, /Frame\.SLDASM/);
    assert.match(jobs[0].textContent, /At .+\. 29 files, added/);
    assert.match(jobs[1].textContent, /Next\. 4 files, added/);
    assert.equal(app.$("#overnight-jobs-none").hidden, true);
    const done = app.$$("#overnight-done > li");
    assert.equal(done.length, 1);
    assert.match(done[0].textContent, /9 files exported/);
    assert.match(done[0].textContent, /Leg\.dxf: SolidWorks closed twice/);

    app.$$("#overnight-jobs button[data-remove]")[1].click();
    await app.tick();
    assert.equal(app.last("queueRemove").Id, "20261202-110000-000");
    assert.equal(app.$$("#overnight-jobs li").length, 1);

    app.$("#overnight-run-now").click();
    await app.tick();
    assert.ok(app.last("queueRunNow"));
    assert.match(app.$("#overnight-jobs li").textContent, /Exporting now, 3 of 29 files: Starting SolidWorks/);
    assert.equal(app.$("#overnight-jobs button[data-remove]").textContent, "Stop");
    assert.equal(app.$("#overnight-jobs button[data-remove]").disabled, false);
    assert.equal(app.$("#overnight-run-now").disabled, true);

    app.$("#overnight-done button[data-folder]").click();
    await app.tick();
    assert.equal(app.last("openFolder").Folder, "C:\\Jobs\\Exports");

    app.$("#close-overnight").click();
    assert.equal(app.$("#main-page").hidden, false);
    assert.equal(app.$("#overnight-panel").hidden, true);
});
