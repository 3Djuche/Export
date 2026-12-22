// Drawings: found under their models, their formats, and flat-pattern drawings.
const test = require("node:test");
const assert = require("node:assert/strict");
const {openWindow, row, flat, body, drawing, scanOf} = require("./harness");
const {multibody, withDrawings} = require("./fixtures");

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

test("a drawing SolidWorks couldn't check is flagged with why", async () => {
    const scan = withDrawings();
    scan.drawings[1].problem = "SolidWorks couldn't say which model this drawing shows.";
    const app = await openWindow({scan});
    app.row("Bracketof Bracket").click();
    assert.equal(app.$("#details-problem").hidden, false);
    assert.match(app.$("#details-problem").textContent, /couldn't say which model/);
    app.row("Frameof Frame").click();
    assert.equal(app.$("#details-problem").hidden, true);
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
