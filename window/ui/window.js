// The window's shared state, helpers, and bringing everything up to date after a change. The other scripts
// (index.html loads them in order, start.js last) each hold one part of the window.

const invoke = window.__TAURI__.core.invoke;
// "#id" lookups are kept: those elements are part of the page and never replaced.
const byId = new Map();
const $ = selector => {
    if (!/^#[\w-]+$/.test(selector)) return document.querySelector(selector);
    let element = byId.get(selector);
    if (!element || !element.isConnected) {
        element = document.querySelector(selector);
        if (element) byId.set(selector, element);
    }
    return element;
};
const $$ = selector => [...document.querySelectorAll(selector)];

let input;                    // everything the add-in sent when the window opened
let settings;                 // the settings as shown, saved or not
let savedSettings = "";       // the settings as last saved (JSON), to tell whether Save settings has anything to do
let scan = {document: "", documentTitle: "", documentFolder: "", documentKind: ""};
let documents = [];           // parts and assemblies open in SolidWorks: {key, title, kind}
let rows = [];                // what the scan found: one row per part or assembly and configuration, each multibody
                              // part followed by one row per body, and each model by its drawings
const checked = new Set();    // row keys to export
const rowFormats = new Map(); // row key -> the format keys chosen for that row; rows not here use their kind's defaults
let filter = "all";           // rows shown: all, assembly, part or sheet
let focusedKey = null;        // the row shown in the details pane
let busy = false;
let rescanNeeded = false;     // a scanning setting changed on the Settings page
let lastFolder = "";          // where the last export wrote, for Open folder
const previews = new Map();   // row key -> {image (PNG data URL or ""), and for bodies the mesh for the viewer}
const previewsAsked = new Set();
let results = new Map();      // lower-cased file path -> {status, file, message} from the last export
let planned = {outputs: [], errors: [], byRow: new Map()};
// Worked out once per scan, since the rows don't change between scans: each part's body rows, and each assembly's
// components (its parts and sub-assemblies at every level).
let bodyIndex = new Map();
let componentIndex = new Map();

// Settings a preset keeps: everything except the window's look.
const presetKeys = ["AssemblyFormats", "PartFormats", "SheetFormats", "BodyFormats", "NameTemplate", "FlatNameTemplate", "BodyNameTemplate", "OutputLocation", "OutputFolder", "Subfolder",
    "FolderPerFormat", "FlatGrouping", "Conflict", "StepAP", "DxfVersion", "FlatOptions", "UncheckToolbox", "UncheckExcluded",
    "IncludeSubassemblies", "AllConfigurations", "OpenFolder", "DrawingFormats", "DrawingNameTemplate", "FindOtherDrawings", "DrawingFolders", "DrawingSubfolders",
    "LabelCombined", "BendStyling", "BendLayer", "BendColor", "BendLinetype", "BendLineweight",
    "BendNotes", "BendNoteHeight", "BendNoteFormat", "ExportReport", "ExportManifest", "ExportZip", "FormatOptions", "FormatFolders", "PlateFlats", "LibraryFolders",
    "CombinePdf", "PdfWatermark", "PdfWatermarkText", "CheckDxf"];

function update() {
    planned = plan();
    renderFilters();
    renderRows();
    renderDetails();
    updateControls();
}

function updateControls() {
    const count = planned.outputs.length;
    const exportButton = $("#export");
    const at = whenLabel();
    exportButton.textContent = (count ? "Export " + count + (count === 1 ? " file" : " files") : "Export") + (at ? " at " + at.replace(/^Tomorrow /, "tomorrow ") : "");
    exportButton.disabled = busy || !scan.document || count === 0 || planned.errors.length > 0;
    $("#export-when").disabled = busy;
    // Repeat goes with a later time only.
    const later = $("#export-when").value !== "now";
    $("#export-repeat").hidden = !later;
    $("#export-repeat").disabled = busy;
    if (!later) $("#export-repeat").value = "";
    $("#open-exports").disabled = busy;
    const status = $("#status");
    status.textContent = scan.document ? planned.errors.join(" ") : "";
    if (!planned.errors.length && scan.document && rows.length && count === 0)
        $("#status").textContent = checked.size === 0 ? "" : "The checked rows have no formats chosen. Choose some in the Formats column.";
    $("#name-template").classList.toggle("invalid", unknownFields(settings.NameTemplate, "model").length > 0);
    $("#body-template").classList.toggle("invalid", unknownFields(settings.BodyNameTemplate, "body").length > 0);
    $("#drawing-template").classList.toggle("invalid", unknownFields(settings.DrawingNameTemplate, "model").length > 0);
    $("#flat-template").classList.toggle("invalid", unknownFields(settings.FlatNameTemplate, "flat").length > 0);
    const custom = settings.OutputLocation === "custom";
    $("#output-folder").disabled = !custom;
    $("#browse").disabled = busy;
    for (const control of ["#refresh", "#all-configurations", "#open-folder"]) $(control).disabled = busy;
    $("#document-select").disabled = busy || documents.length === 0;
    $("#save").disabled = busy || JSON.stringify(settings) === savedSettings;
    updateBendControls();
    updatePresetIndicator();
}
