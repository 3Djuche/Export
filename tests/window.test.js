// The window itself: redrawing, documents, and the details pane.
const test = require("node:test");
const assert = require("node:assert/strict");
const {openWindow, row, body, scanOf} = require("./harness");
const {assembly, multibody} = require("./fixtures");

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
