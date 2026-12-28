// File names and folders: templates, cleaning, unique names, and where files go.
const test = require("node:test");
const assert = require("node:assert/strict");
const {openWindow, row, flat, body, scanOf} = require("./harness");
const {assembly, multibody} = require("./fixtures");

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
    const files = app.$$("#rows tr").slice(1).map(tr =>
        app.window.eval(`(() => { const row = rows.find(r => r.key === ${JSON.stringify(tr.dataset.key)}); return outputsFor(row).map(o => o.name + o.extension).join(""); })()`));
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

test("{pdm:...} tokens are accepted in templates and resolve when PDM metadata is present", async () => {
    const app = await openWindow({scan: scanOf([row("Bracket", {top: true, pdmMetadata: {Revision: "B", State: "Released"}})])});
    app.type(app.$("#name-template"), "{name}_REV-{pdm:Revision}_{pdm:EcoNumber}");
    assert.equal(app.$("#name-template").classList.contains("invalid"), false);
    assert.equal(app.$("#status").textContent, "");
    // Present PDM token fills in; missing PDM token drops cleanly with its separator.
    assert.deepEqual(app.files("Bracket"), ["Bracket_REV-B.step"]);
});
