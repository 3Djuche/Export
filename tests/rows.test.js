// Rows and their formats: per-row choices, Copy, bodies, Each body and Each component, flat patterns, plates and library parts.
const test = require("node:test");
const assert = require("node:assert/strict");
const {openWindow, row, flat, body, drawing, scanOf} = require("./harness");
const {assembly, multibody, nested, sheetAssembly, plates} = require("./fixtures");

test("Every configuration is offered for parts only and rescans when changed", async () => {
    const app = await openWindow({scan: scanOf([row("Plate", {top: true})]),
        respond: message => message.Action === "refresh" ? scanOf([row("Plate", {top: true}), row("Plate", {top: true, configuration: "Thin"})]) : null});
    assert.equal(app.$("#all-configurations-option").hidden, false);
    app.toggle(app.$("#all-configurations"), true);
    await app.tick();
    assert.equal(app.last("refresh").Settings.AllConfigurations, true);
    assert.deepEqual(app.names(), ["Plate", "Plate"]);
    assert.deepEqual(app.$$("#rows tr").map(tr =>
        app.window.eval(`(() => { const row = rows.find(r => r.key === ${JSON.stringify(tr.dataset.key)}); return outputsFor(row).map(o => o.name + o.extension).join(""); })()`)),
        ["Plate_Default.step", "Plate_Thin.step"]);

    const asm = await openWindow({scan: scanOf(assembly())});
    assert.equal(asm.$("#all-configurations-option").hidden, true);
});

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
    app.row("Washer").click();
    assert.match(app.$("#details-facts").textContent, /library folder/);
    app.row("Bolt").click();
    assert.match(app.$("#details-facts").textContent, /Toolbox part/);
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

test("parts and assemblies can export 2D DXF and DWG projected views without colliding with flat patterns", async () => {
    let exportRequest;
    const app = await openWindow({scan: scanOf(assembly()), respond: message => {
        if (message.Action === "export") exportRequest = message;
        return null;
    }});
    app.setFormat("Frame", "view_dxf", true);
    app.setFormat("Frame", "view_dwg", true);
    app.setFormat("Frame", "3dpdf", true);
    app.setFormat("Bolt", "view_dxf", true);
    app.setFormat("Bracket", "view_dxf", true);
    assert.equal(app.formats("Frame"), "STEP, 3D PDF, 2D DXF, 2D DWG");
    assert.equal(app.formats("Bolt"), "STEP, 2D DXF");
    assert.equal(app.formats("Bracket"), "STEP, 2D DXF, DXF");

    app.$("#export").click();
    await app.tick();
    assert.ok(exportRequest.Outputs.some(o => o.Row === "c:\\jobs\\frame.sldasm|Default" && o.Kind === "model" && o.Format === "3dpdf" && o.File === "C:\\Jobs\\Exports\\3D PDF\\Frame.pdf"));
    assert.ok(exportRequest.Outputs.some(o => o.Row === "c:\\jobs\\frame.sldasm|Default" && o.Kind === "model" && o.Format === "view_dxf" && o.File === "C:\\Jobs\\Exports\\2D DXF\\Frame.dxf"));
    assert.ok(exportRequest.Outputs.some(o => o.Row === "c:\\jobs\\frame.sldasm|Default" && o.Kind === "model" && o.Format === "view_dwg" && o.File === "C:\\Jobs\\Exports\\2D DWG\\Frame.dwg"));
    assert.ok(exportRequest.Outputs.some(o => o.Row === "c:\\jobs\\bracket.sldprt|Default" && o.Kind === "model" && o.Format === "view_dxf" && o.File === "C:\\Jobs\\Exports\\2D DXF\\Bracket.dxf"));
    assert.ok(exportRequest.Outputs.some(o => o.Row === "c:\\jobs\\bracket.sldprt|Default" && o.Kind === "flat" && o.Format === "dxf" && o.File === "C:\\Jobs\\Exports\\DXF\\Bracket.dxf"));
});

test("format category tab columns sit in the table header with dropdown format selectors and Select All", async () => {
    const app = await openWindow({scan: scanOf(assembly())});
    const head = id => app.$(`#table-head-row .col-format-tab[data-tab-id="${id}"]`);
    const selectAll = id => app.$(`#table-head-row input[data-col-select-all="${id}"]`);
    const picker = id => app.$(`#table-head-row select[data-col-picker="${id}"]`);

    // Files and Notes columns are removed, and format tabs live in the table header row.
    assert.equal(app.$("#format-tabs"), null);
    assert.equal(app.$("#table-head-row .col-files"), null);
    assert.equal(app.$("#table-head-row .col-notes"), null);
    assert.ok(head("cad"));
    assert.ok(head("mesh"));
    assert.ok(head("flats"));
    assert.ok(head("drawings"));

    // 3D CAD starts on STEP, which is checked for every row by default.
    assert.equal(picker("cad").value, "model:step");
    assert.equal(selectAll("cad").checked, true);

    // Switch 3D CAD dropdown to Parasolid (x_t): row checkboxes reflect x_t.
    app.select(picker("cad"), "model:x_t");
    assert.equal(selectAll("cad").checked, false);
    for (const name of ["Frame", "Bracket", "Bolt", "Jig", "Panel"]) {
        assert.equal(app.row(name).querySelector('input[data-row-tab="cad"]').checked, false);
    }

    // Select All toggles x_t on for every visible row.
    app.toggle(selectAll("cad"), true);
    assert.equal(selectAll("cad").checked, true);
    for (const name of ["Frame", "Bracket", "Bolt", "Jig", "Panel"]) {
        assert.equal(app.row(name).querySelector('input[data-row-tab="cad"]').checked, true);
    }

    // Unchecking one row makes Select All indeterminate.
    app.toggle(app.row("Bolt").querySelector('input[data-row-tab="cad"]'), false);
    assert.equal(selectAll("cad").indeterminate, true);

    // 2D & Flats defaults to Flat DXF; rows without flat patterns show an em-dash.
    assert.equal(picker("flats").value, "flat:dxf");
    assert.equal(app.row("Bolt").querySelector('input[data-row-tab="flats"]'), null);
    assert.equal(app.row("Bolt").querySelector('.format-check-cell[data-tab-id="flats"]').textContent, "\u2014");
    assert.equal(selectAll("flats").checked, true);

    // Switch 2D & Flats to Flat DWG, filter to Sheet metal, and Select All.
    app.select(picker("flats"), "flat:dwg");
    app.filter("sheet");
    app.toggle(selectAll("flats"), true);
    assert.equal(app.row("Bracket").querySelector('input[data-row-tab="flats"]').checked, true);
    assert.equal(app.row("Panel").querySelector('input[data-row-tab="flats"]').checked, true);

    // All changes are reflected in the Formats summary column.
    app.filter("all");
    assert.equal(app.formats("Frame"), "STEP, x_t");
    assert.equal(app.formats("Bolt"), "STEP");
    assert.equal(app.formats("Bracket"), "STEP, x_t, DXF, DWG");
    assert.equal(app.formats("Panel"), "STEP, x_t, DXF, DWG");

    // Dropdown option labels show counts for formats currently checked.
    assert.match(picker("cad").querySelector('option[value="model:x_t"]').textContent, /\(4\)/);
});
