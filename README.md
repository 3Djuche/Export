# Auto-Export

A SolidWorks add-in that exports a part or a whole assembly in one go: every part (and, if you like, every
sub-assembly) to **STEP** or any other 3D format SolidWorks writes, and every sheet-metal part's **flat patterns to
DXF or DWG**, named and filed the way you set up.

It has the same window, themes and settings style as [Auto Cut List](https://github.com/3Djuche/Auto-Cut-List), and the
two work together: flat-pattern file names can use the Description that Auto Cut List writes to each cut-list item.

![The Auto Export window with an assembly scanned](docs/images/main-window.png)

**[Read the user guide](docs/user-guide.md)** for everything it does.

## What it does

- **Scans** the active part or assembly (or any open one): each unique part and sub-assembly, in the configuration the
  assembly uses, with how many there are in all. Toolbox parts and components excluded from the BOM are listed but left
  unchecked; suppressed components and envelopes are left out.
- **Bodies:** each multibody part (weldments included) lists its bodies under it, one per cut-list item, and any of
  them can be exported on its own.
- **Drawings:** each model's drawing is found beside it and listed under it (and in a Drawings tab), ready to save
  as PDF (every sheet), DXF, DWG or eDrawings.
- **Formats per row:** each part, assembly and body has its own formats, chosen in its row: STEP (AP203, AP214 or
  AP242), IGES, Parasolid (x_t and x_b), ACIS, STL, 3MF, AMF, VRML, 3D XML and eDrawings, several at once. Rows start
  from defaults per kind (assemblies, parts, sheet metal, bodies), and one row's formats can be copied to all checked rows.
- **Grouped choices:** a multibody part's checklist has **Each body** and **One file** for every format (a STEP of each
  body and/or one STEP of the whole part; a DXF of each flat pattern and/or one DXF or DWG of them all), and an
  assembly's has **Each component** and **One file** for 3D formats (a file of every part and sub-assembly in it, at
  every level, and/or one of the whole assembly).
- **Flat patterns:** one DXF or DWG per sheet-metal cut-list item, at 1:1 straight from the part (no drawing), with
  bend lines, forming tools, sketches and the rest as you choose, in the DXF/DWG version your cutting software needs.
  Optionally, plates that aren't sheet metal (flat bodies of one thickness) get one too: the outline of their face.
- **Exports in the background:** Export saves what's changed and runs in a hidden SolidWorks of its own, restarted
  if it crashes and carrying on, while your SolidWorks stays free; it's kept warm for the next export. A list beside
  Export sets it for a later hour instead, which Windows starts then (waking the computer); **Exports...** shows
  what's running, waiting and finished. A setting exports in your own SolidWorks instead. **Skip unchanged** leaves
  files whose parts haven't been saved since they were last exported, without opening them.
  Multibody sheet metal exports one file per body, or all of a part's flat patterns in one file: a DXF laid out side by
  side without overlapping and labeled with their quantities, or a DWG made from a flat-pattern drawing of them all. In DXF files, bend lines go on their own layer with your color,
  line type and line weight, and each bend can get a note (UP 90° R0.030).
- **File names** from templates for parts, bodies, flat patterns and drawings (`{name}`, `{config}`, `{qty}`, `{material}`,
  `{description}`, `{prop:Any property}`, and for bodies and flat patterns `{item}`, `{thickness}`, `{length}`,
  `{width}`), shown in the table before anything is written.
- **Folders:** next to the document or in a folder you choose, with a subfolder, a folder per format, and flat patterns
  sorted by thickness or by material and thickness.
- **Flat-pattern drawings:** a 1:1 SLDDRW of a flat pattern (or all of a part's on one sheet), from your drawing
  template, on a sheet sized to fit.
- **Assemblies:** a flat pattern of every sheet-metal part in one checkbox, or all of them in one labeled DXF.
- **Export options** for STL, 3MF, AMF, Parasolid, IGES and STEP, read from your SolidWorks and set only while exporting.
- **Build quantity**, `{rev}` and `{date}` in names, folder names per format, a CSV **export report** and a **zip** of
  the files, ready for quoting, the shop floor or a vendor.
- **Batch export** of several open documents or a folder of parts in one run.
- Replace, skip or keep both when a file is already there; a progress bar and Stop; presets you can share.

## Requirements

- 64-bit SolidWorks 2026
- Windows with the [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (already included in Windows 11)

## Install

1. Download **AutoExport-setup-<version>.exe** from the latest release.
2. Save your work and close SolidWorks, then run the setup program and approve the administrator prompt. The files
   aren't code-signed, so Windows SmartScreen may warn about an unrecognized app; choose **More info > Run anyway**.
3. Leave **Load Auto Export every time SolidWorks starts** checked (or check **Auto Export** under **Tools > Add-Ins** later).
4. Open a part or assembly and choose **Tools > Auto Export > Export Files**.

The add-in is installed to `C:\Program Files\Auto Export for SolidWorks`. IT can install it silently with
`AutoExport-setup-<version>.exe /VERYSILENT`. To uninstall, close SolidWorks and remove **Auto Export** under Windows
**Settings > Apps > Installed apps**. Settings and presets stay in your Windows profile.

## Quick start

1. Open an assembly and choose **Tools > Auto Export > Export Files**.
2. Check the rows to export. Each row's **Formats** column says what it's exported in (STEP, plus DXF flat patterns
   for sheet metal, to start with); click it to change that row. Each row shows the files it will write.
3. To change what every row of a kind starts with, use **Settings > Export options > Formats rows start with**.
4. Click **Export**. The files go to an `Exports` folder next to the assembly unless you choose another.

## Build from source

Requirements: the .NET Framework 4 C# compiler (included with Windows), an x64 Rust MSVC toolchain with the Microsoft
C++ Build Tools and Windows SDK, and SolidWorks installed.

Double-click **Build.cmd** (or run `.\scripts\Build.ps1`). It builds `AutoExport.dll` and `auto-export-window.exe` into
`build`, and saves its output to `build\build.log`. Pass `-SolidWorksDirectory` if SolidWorks is not in the default folder.

To try a build on your own PC, run **Install.cmd** (`.\scripts\Install.ps1 -Uninstall` from an administrator PowerShell
removes it). To make the setup program, install [Inno Setup 6](https://jrsoftware.org/isdl.php)
(`winget install JRSoftware.InnoSetup`) and double-click **Package.cmd**. The version comes from
`window/tauri.conf.json` and must match `Version` in `addin/AutoExport.cs`.

**Repository layout.**

| Folder | What's in it |
|---|---|
| (top) | `Build.cmd`, `Test.cmd`, `Install.cmd` and `Package.cmd` (double-click these) and this README |
| `addin/` | The SolidWorks add-in, built as `AutoExport.dll` (see the add-in's files below) |
| `worker/` | `Worker.cs`, built as `AutoExport.Worker.exe`: the background program that runs the export queue |
| `window/` | The window: the Tauri program (`src/`, `Cargo.toml`, `tauri.conf.json`) and its page (`ui/`, see below) |
| `icons/window/` | The window's icons; Build copies them into `window/ui/icons` |
| `icons/app/` | The program icon: `auto-export.svg` (master) and simplified versions for small sizes (`auto-export-medium.svg` for 30–64 px, `auto-export-small.svg` for 16–24 px), each with a 1024 px `.png`; and `icon.ico`. Regenerate the ICO and add-in PNGs with `scripts/Generate-Icons.ps1` |
| `icons/addin/` | The program icon as PNGs for the SolidWorks menu and Add-Ins list |
| `scripts/` | The PowerShell scripts the .cmd files run |
| `installer/` | The Inno Setup script (`AutoExport.iss`) |
| `tests/` | Add-in tests (`addin/`) and window tests (`*.test.js`, with `harness.js` and `fixtures.js`) |
| `docs/` | The user guide and `ICON-CREDITS.md` |
| `build/` | Everything Build makes (not in git) |

**The add-in's files** (`addin/`, one class, `AddIn`, split by area):

| File | What it does |
|---|---|
| `AutoExport.cs` | Registration, the SolidWorks menu command, the version, and configurations |
| `Session.cs` | Starting the window, its messages to and from the add-in, and the documents open in SolidWorks |
| `Requests.cs` | Each request from the window, and the folder dialog |
| `Scan.cs` | Scanning a part or assembly: rows, bodies, flat patterns, cut lists and properties |
| `Drawings.cs`, `Preview.cs` | The models' drawings; the previews and 3D viewer data |
| `Export.cs` | Exporting each row's files, opening and closing what it needs, and the summary |
| `FlatPatterns.cs`, `Bends.cs` | Flat-pattern files and the SolidWorks calls behind them; reading bend lines and their angles |
| `Plates.cs`, `FlatDrawings.cs` | Plates' flat patterns; flat-pattern drawings |
| `Dxf.cs`, `DxfBends.cs`, `DxfCombine.cs` | Reading and writing DXF files; bend lines and notes in them; one DXF of a part's flat patterns |
| `DxfCheck.cs` | The check before the laser: open outlines, lines or arcs drawn twice, tiny pieces |
| `PdfCombine.cs` | One PDF of the drawings' PDFs, with a bookmark each |
| `Notify.cs` | The Windows notification when a background export finishes |
| `Queue.cs` | The list of exports (now and later), the Windows scheduled task, and the background program's loop |
| `Background.cs` | Running one export in the background SolidWorks: starting, watching and restarting it |
| `Settings.cs`, `FormatOptions.cs` | Settings and presets; the 3D formats' options |
| `ExportRecord.cs` | Skip unchanged: what each exported file was made from |
| `Batch.cs`, `Reports.cs`, `ExportLog.cs` | Batch export's folder listing; the report and zip; the export log |

**The window's page** (`window/ui/`): `index.html` and `style.css`, and its scripts, loaded in this order and sharing
one page: `viewer.js` (the 3D viewer), `window.js` (shared state and updating), `names.js` (file names, folders and
the files to write), `table.js`, `details.js`, `host.js` (talking to the add-in), `documents.js`, `export.js`
(Export and the Export bar), `exports-page.js`, `batch.js`, `settings.js` (with presets) and `start.js` (last).

## Tests

Double-click **Test.cmd** (or run `.\scripts\Test.ps1`) after building. Neither set of tests needs SolidWorks.

- **Add-in tests** (`tests/addin/`, one class split by area, run from `AddInTests.cs`): path checks, what happens to existing files, the Open folder choice, settings
  clean-up, file-name stems, Stop requests, request numbering in replies, and finishing DXF files (finding and restyling
  bend lines, adding layers and line types, lining up and writing bend notes, and combining a part's flat patterns into
  one file) on small R12 and R2000 files.
- **Window tests** (`tests/*.test.js`): the window against a simulated add-in: file names and folders, collisions,
  default checks, export requests, progress, results, settings and presets. They need [Node.js](https://nodejs.org) 20
  or later and are skipped without it. To run them on their own: `cd tests`, `npm install`, `npm test`.

What only SolidWorks can do (scanning assemblies, switching configurations, writing the files) is checked in SolidWorks.

## License

MIT or Apache-2.0, at your option.
