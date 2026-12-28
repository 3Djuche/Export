# RRay Export × RRay PDM — Headless Integration Contract

`RRay.Export.Worker.exe` exposes a first-class headless CLI so **RRay PDM** (or any external release pipeline / build node) can trigger manufacturing exports on workflow transitions without opening the interactive UI.

## Command Line

```powershell
RRay.Export.Worker.exe --run-job <spec.json> [--manifest <out.json>] [--stop <stop.flag>] [--log <tag>]
```

| Flag | Required | Description |
|---|---|---|
| `--run-job <spec.json>` | Yes | Path to the JSON job specification (schema v1 below). |
| `--manifest <out.json>` | No | Where to write the final schema-v1 manifest JSON (defaults to `<outputFolder>\export manifest.json`). Always written—even on gate failure or fatal error. |
| `--stop <stop.flag>` | No | Create this file at any time to request graceful cancellation after the current file finishes. |
| `--log <tag>` | No | Suffix for `%LOCALAPPDATA%\RRay\Export\export-<tag>.log` so parallel PDM jobs never interleave logs. |

## Exit Codes

| Code | Meaning | Typical RRay PDM Action |
|---|---|---|
| `0` | All artifacts succeeded (and `failOnLaserCheck` passed if enabled). | Check in / publish artifacts and advance workflow state. |
| `1` | Completed, but one or more files failed/canceled **or** `failOnLaserCheck: true` detected DXF cut-geometry issues. | Block release transition; display `summary.gateReason` and per-artifact `laserChecks` / `note` from `--manifest`. |
| `2` | Fatal error (invalid args, unreadable `spec.json`, missing document, SolidWorks startup/license failure). | Surface `summary.error` and attach `export-<tag>.log`. |

## Progress Stream (`stdout`)

While running, `RRay.Export.Worker.exe` writes newline-delimited JSON objects to `stdout`:

```json
{"type":"progress","push":true,"done":3,"total":12,"file":"C:\\Staging\\DXF\\Bracket.dxf","status":"ok"}
{"type":"headlessResult","exitCode":0,"ok":true,"gateReason":"","failed":0,"laserWarnings":0,"manifest":"C:\\Staging\\manifest.json"}
```

## Job Spec Schema (`spec.json`, `schemaVersion: 1`)

```json
{
  "schemaVersion": 1,
  "solidWorks": "C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\SLDWORKS.exe",
  "document": "C:\\Vault\\Projects\\Conveyor\\Frame.SLDASM",
  "configuration": "Default",
  "outputFolder": "C:\\Staging\\ECO-0142\\Release",
  "subfolder": "",
  "preset": "Company Release",
  "presetFile": "",
  "settings": {
    "AssemblyFormats": "step",
    "PartFormats": "step",
    "SheetFormats": "step,dxf",
    "BodyFormats": "dxf",
    "DrawingFormats": "pdf",
    "NameTemplate": "{name}_REV-{pdm:Revision}",
    "FlatNameTemplate": "{name}_{item}_REV-{pdm:Revision}",
    "DrawingNameTemplate": "{name}_REV-{pdm:Revision}",
    "CombinePdf": true,
    "PdfWatermark": true,
    "PdfWatermarkText": "{pdm:State} REV {pdm:Revision} - {date}",
    "ExportReport": true,
    "ExportZip": true,
    "KeepPdmAddIn": false
  },
  "includeDrawings": true,
  "buildQuantity": 1,
  "neverSave": true,
  "failOnLaserCheck": true,
  "pdmMetadata": {
    "Revision": "B",
    "State": "RELEASED",
    "PartNumber": "100-4502",
    "Project": "Conveyor-2026",
    "EcoNumber": "ECO-0142"
  },
  "drawingMap": {
    "C:\\Vault\\Projects\\Conveyor\\Frame.SLDASM": [
      "C:\\Vault\\Drawings\\Frame.SLDDRW"
    ],
    "C:\\Vault\\Projects\\Conveyor\\Bracket.SLDPRT": [
      "C:\\Vault\\Drawings\\Bracket.SLDDRW"
    ]
  }
}
```

### Settings Precedence

1. `ExportSettings.Defaults()`
2. `presetFile` (if set) or named `preset` (resolved from user + team presets)
3. Inline `settings` overrides in `spec.json`
4. Headless invariants: `OutputLocation = "custom"`, `OutputFolder = spec.outputFolder`, `OpenFolder = false`, `NotifyWhenDone = false`, `AutoSaveBeforeExport = false`, `ExportManifest = true`, and `CheckDxf = true` whenever `failOnLaserCheck` is `true`.

### `{pdm:Key}` Tokens & `{rev}` Fallback

* Any key in `pdmMetadata` is available in file-name templates and `PdfWatermarkText` as `{pdm:Key}` (case-insensitive).
* Missing/empty tokens drop cleanly along with their adjacent separator, identical to `{prop:...}`.
* If a model or cut-list item has no CAD `Revision`/`Rev` property, `{rev}` automatically falls back to `pdmMetadata.Revision` (or `pdmMetadata.Rev`).

### `drawingMap`

When `drawingMap` is non-empty, `RRay Export` uses it as the authoritative drawing index—skipping filesystem drawing scans entirely. Keys match scanned models by full path (preferred), filename (`Bracket.SLDPRT`), or stem (`Bracket`).

## Output Manifest Schema (`--manifest`, `schemaVersion: 1`)

```json
{
  "schemaVersion": 1,
  "exportVersion": "0.1.0",
  "generatedUtc": "2026-12-28T20:55:00.0000000Z",
  "document": "C:\\Vault\\Projects\\Conveyor\\Frame.SLDASM",
  "documentTitle": "Frame.SLDASM",
  "configuration": "Default",
  "buildQuantity": 1,
  "durationSeconds": 14.2,
  "rootFolder": "C:\\Staging\\ECO-0142\\Release",
  "pdmMetadata": {
    "Revision": "B",
    "State": "RELEASED",
    "EcoNumber": "ECO-0142"
  },
  "summary": {
    "total": 9,
    "written": 9,
    "unchanged": 0,
    "skipped": 0,
    "failed": 0,
    "canceled": 0,
    "laserWarnings": 0,
    "ok": true,
    "exitCode": 0,
    "gateFailed": false,
    "gateReason": ""
  },
  "artifacts": [
    {
      "file": "C:\\Staging\\ECO-0142\\Release\\DXF\\Bracket_REV-B.dxf",
      "relativePath": "DXF/Bracket_REV-B.dxf",
      "fileName": "Bracket_REV-B.dxf",
      "status": "ok",
      "unchanged": false,
      "drawing": false,
      "sizeBytes": 14320,
      "sha256": "e3b0c442...",
      "kind": "Flat pattern",
      "format": "DXF",
      "part": "Bracket",
      "configuration": "Default",
      "item": "Cut-List-Item1",
      "description": "BRACKET",
      "quantity": "4",
      "material": "AISI 304",
      "thickness": "0.06",
      "length": "6.000",
      "width": "4.000",
      "note": "",
      "laserChecks": [],
      "seconds": 0.04
    }
  ]
}
```

## Example Workflow Transitions in RRay PDM

* **In Work → Pending Review:** set `PdfWatermark: true`, `PdfWatermarkText: "FOR REVIEW REV {pdm:Revision} - {date}"`, `CombinePdf: true`, `failOnLaserCheck: false`.
* **Pending Review → Released:** set `PdfWatermark: true`, `PdfWatermarkText: "RELEASED REV {pdm:Revision} ({pdm:EcoNumber}) - {date}"`, `failOnLaserCheck: true`, `ExportZip: true`, `ExportReport: true`. If `exitCode == 1` with `summary.gateFailed == true`, reject the transition and show the exact `laserChecks` coordinates to the engineer.
