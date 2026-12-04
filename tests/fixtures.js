// Sample scans shared by the window tests.
const {row, flat, body, drawing, scanOf} = require("./harness");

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

// A weldment with two cut-list items, and a multibody sheet-metal part.
const multibody = () => [
    row("Frame", {kind: "assembly", top: true}),
    row("Base", {quantity: 2, material: "A500", bodies: [
        body("TUBE 2 X 2 X 0.25 <1>", {bodies: 4, properties: {Description: "TUBE 2 X 2 X 0.25", LENGTH: "36"}}),
        body("PLATE <2>", {properties: {Description: "PLATE 0.5 X 6 X 6"}})]}),
    row("Enclosure", {flats: [flat("Side", "0.06"), flat("Top", "0.12")], bodies: [
        body("Side", {sheet: true, properties: {"Sheet Metal Thickness": "0.06"}}), body("Top", {sheet: true})]})
];

// Frame and Bracket have drawings with their names; Enclosure's drawing also shows Bracket.
const withDrawings = () => {
    const rows = assembly();
    const key = name => rows.find(row => row.name === name).key;
    return scanOf(rows, {drawings: [drawing("Frame", [key("Frame")]), drawing("Bracket", [key("Bracket")]),
        drawing("Panel layout", [key("Panel"), key("Bracket")])]});
};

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

module.exports = {assembly, multibody, withDrawings, nested, sheetAssembly, plates};
