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

test("two files with one name get the configuration added, then a number", async () => {
    const rows = [row("Frame", {kind: "assembly", top: true}), row("Leg", {configuration: "Short"}), row("Leg", {configuration: "Long"}),
        row("Leg", {configuration: "Long", key: "other|Long"})];
    const app = await openWindow({scan: scanOf(rows)});
    const files = app.$$("#rows tr").slice(1).map(tr => tr.cells[6].textContent);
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
    assert.deepEqual(app.$$("#rows tr").map(tr => tr.cells[6].textContent), ["Plate.step", "Plate_Thin.step"]);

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
    // 3D only: an assembly has no flat patterns of its own.
    assert.equal(app.$('#format-menu input[data-each="dxf"]'), null);
    assert.ok(app.$('#format-menu input[data-each="step"]'));
    assert.match(app.$("#format-menu-note").textContent, /4 components/);
    app.window.document.body.click();
    // To start with everything has STEP, so Each component STEP shows as on.
    assert.equal(app.formats("Frame"), "STEP · components: STEP");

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
    assert.equal(app.formats("Frame"), "STEP · components: STEP");
});
