# Export user guide

Export writes the files a part or assembly needs to leave the building: STEP and other 3D formats for every
part, and DXF or DWG flat patterns for every piece of sheet metal.

## Contents

- [Open the window](#open-the-window)
- [The window](#the-window)
- [What a scan finds](#what-a-scan-finds)
- [Bodies](#bodies)
- [Drawings](#drawings)
- [Choosing what to export](#choosing-what-to-export)
- [File names](#file-names)
- [Folders](#folders)
- [Exporting](#exporting)
- [Batch export](#batch-export)
- [Exports in the background](#exports-in-the-background)
- [Settings](#settings)
- [Presets](#presets)
- [Troubleshooting](#troubleshooting)

## Open the window

Open a part or assembly in SolidWorks and choose **Tools > Export > Export Files** (or **Export** on the **RRay Tools**
tab if the RRay Tools host is installed). The window scans the active
document. With nothing open it starts empty: open a part or assembly, then click **Refresh**.

The window stays open while you work. Running the command again on another document offers to switch to it; the list
at the top switches between every part and assembly open in SolidWorks.

The window stays on top of other windows, SolidWorks included (turn that off in Settings > Appearance > **Keep this
window on top**), except while exporting, as SolidWorks' flat-pattern export misbehaves with a window kept above it.
It opens where you last left it, at the size you left it. If that screen is gone, it opens centered.

## The window

![The main window with an assembly scanned: its parts, sub-assemblies and drawings, each with the formats it will be exported in](images/main-window.png)

- **Toolbar:** the document being exported, **Refresh** (scan it again), **Every configuration** (parts only), **Open
  folder** and **Settings**.
- **Filters:** All, Assemblies, Parts, Bodies, Sheet metal and Drawings, with **Checked only** and a search box.
- **Table:** one row per part or assembly and configuration, with each multibody part's bodies indented under it: its
  type, configuration, quantity, the formats it's exported in, the files it will write, and notes (Toolbox, Not in BOM, Virtual, problems and,
  after an export, how it went).
- **Details:** a preview, then the row's path, material and Description, its flat patterns and the full path of every
  file it will write. A body is shown on its own in 3D (drag to rotate, scroll to zoom, right-drag to pan,
  double-click to reset); a part or assembly shows the preview saved in its file.
- **Export bar:** the file names and the folder, for the whole export.

## What a scan finds

**An assembly** lists itself, then every unique part and sub-assembly it uses, each in the configuration the assembly
uses, with the total quantity across every level. The same part in two configurations is two rows.

- Suppressed components and envelopes are left out, with everything under them.
- Toolbox parts and components excluded from the bill of materials are listed but left unchecked (see
  [Settings](#settings) to change that). A sub-assembly excluded from the BOM counts its parts as excluded too.
- Lightweight components are resolved so they can be read; the status line says how many. They go back to lightweight
  when you close the Export window or scan something else.
- Sub-assemblies are listed so they can be exported as a whole. Turn off **List sub-assemblies** in Settings to see only
  parts.

**A part** lists its active configuration, or every configuration with **Every configuration** checked.

**Sheet metal:** for each sheet-metal part, the scan reads its cut list. Each cut-list item holding sheet-metal bodies
is one flat pattern, with the thickness, bounding box and material SolidWorks records for it, and the Description that
CutList writes. A part whose cut list SolidWorks has never filled in is updated first; that changes the part, so the status line names
it and SolidWorks will offer to save it when you close it.

## Bodies

A part with more than one solid body (a weldment, a multibody sheet-metal part or any other multibody part) lists its
bodies under it:

- With a cut list, there's one body row per cut-list item, with how many identical bodies it holds, times the part's
  quantity. Its cut-list properties are available for the file name: the Description CutList writes, a weldment
  member's Length, Sheet Metal Thickness and so on.
- With no cut list, there's one row per solid body, by name.

A multibody part's checklist has two columns for every format, 3D and flat patterns alike:

- **Each body:** one file per body. Checking it gives every body that can have the format that format, and checks those
  body rows; unchecking it takes the format off them again, and unchecks any body left with nothing to export. For
  DXF and DWG that's each sheet-metal body's flat pattern.
- **One file:** the whole part in one file: one STEP (or other 3D file) of the part, or every flat pattern in one DXF or
  DWG.

So STEP under Each body writes a STEP of every body, and STEP under One file writes one STEP of the part; tick both
for both. A body can still be changed on its own in its own checklist (its part's box then shows as partly checked),
and **Use defaults** on the part puts its bodies back too. Checking or unchecking the part's row does the same to its
bodies that have something to export.

To start with, a multibody part has One file STEP, and its sheet-metal bodies have DXF (one flat pattern each), as set
in Settings for sheet-metal parts and bodies.

Export writes a body on its own by copying it into a new, unsaved part made from SolidWorks' default part
template, exporting that and closing it. The file has the body's shape in the part's coordinates, without the part's
features, colors or material (eDrawings is `.eprt`).

## Drawings

The scan also finds the drawings of what it lists (the assembly or part itself, its sub-assemblies and parts) and
lists each under its model, with "of" and the model's name. They're in the **Drawings** tab too.

- SolidWorks doesn't record which drawings show a model, so Export looks beside each model for the drawing with
  its name (`Bracket.SLDDRW` for `Bracket.SLDPRT`), as SolidWorks names drawings, and lists it when the drawing really
  shows that model: the drawing refers to that file, or to a file of the same name when the model is in the drawing's
  own folder (SolidWorks opens that one, so a copied project folder's drawings show the copied parts) or when the file
  it refers to is gone. A drawing of a same-named part in another folder isn't listed.
- When SolidWorks can't say which model a drawing shows, the drawing with the model's name is still listed, with a
  warning flag; check it before exporting it.
- Drawings named differently are found too with **Find drawings with other names** in Settings. That checks every
  drawing in each model's folder, which takes longer in folders with many drawings.
- Drawings start unchecked. Check them (in the Drawings tab, the checkbox in the heading checks them all) to export them.
- Their formats are PDF (every sheet), DXF, DWG and eDrawings (`.edrw`), PDF to start with. Their defaults are set
  under **Formats rows start with** in Settings, and Copy to checked rows copies only between drawings.
- Drawing DXF and DWG files go in **Drawing DXF** and **Drawing DWG** folders, apart from flat patterns, and follow
  SolidWorks' own option for drawings with several sheets (Tools > Options > System Options > Export).
- Drawings have their own file-name template. `{name}` is the drawing's name; `{config}`, `{qty}`, `{material}`,
  `{description}` and `{prop:...}` come from the model it's listed under.
- To export, each drawing is opened read-only (if it isn't open already), saved and closed again.

## Choosing what to export

Check the rows to export. The checkbox in the table heading checks or unchecks every row shown, so you can filter to
**Sheet metal** and check just those, for example.

Each row has its own formats, in its **Formats** column. Click it for a checklist:

- **3D:** STEP, IGES, Parasolid (x_t, x_b), ACIS, STL, 3MF, AMF, VRML, 3D XML and eDrawings. Assemblies are written as
  one file (eDrawings as `.easm`).
- **Flat pattern:** DXF and DWG, offered only for sheet metal. A sheet-metal part writes one file per flat pattern, at
  1:1, straight from the part; no drawing is made. What goes in the file (bend lines, forming tools and so on) and the
  DXF/DWG version are in Settings.
- **Plates:** with **Give plates a flat pattern too** on (Settings > Flat patterns), a body that isn't sheet metal but
  is flat and of one thickness (a plate or flat bar modeled as an extrude, a weldment gusset) gets DXF and DWG like a
  sheet-metal body. Its file is the outline of its largest face, with its holes, as SolidWorks exports a face, lined up
  with its longest straight side. Its thickness and size (in the part's units) fill `{thickness}`, `{length}` and
  `{width}`, the report and folders by thickness, unless its cut list already has them. A plate has no bend lines. In a
  drawing (Drawing, or DWG and Drawing all in one), a plate is drawn at 1:1 looking straight at its face (a view
  relative to the model, with an end as Right), beside the sheet-metal flat patterns. A body counts as a
  plate when its largest face has a parallel face facing the other way, its volume is that face's area times the
  distance between them (within 5%, for chamfers and countersinks), and it's less than half as thick as it is wide. Toolbox parts are never plates, and neither is a washer
  or spacer (a round face with one round hole). Plates are listed under a **Plates** filter of their own, apart from
  **Sheet metal**.
  Turning the setting on or off scans again.
- **Flat-pattern drawing (Drawing):** a SolidWorks drawing (`.slddrw`) of the flat pattern at 1:1, made from your
  default drawing template (Tools > Options > System Options > Default Templates), on a sheet sized to fit, in the
  `Flat pattern drawings` folder. **Drawing, all in one** puts every flat pattern of a multibody part on one sheet, side
  by side. The drawing refers to the part, so it updates with it like any drawing; export it as PDF or DXF later from
  the Drawings tab after a Refresh, or pick DXF here as well for the cutting file.
- **One file (DXF):** for a part with more than one flat pattern (multibody sheet metal), every flat pattern in a single
  DXF. Each is exported and finished on its own (bend-line layer and notes included), then they're laid out left to
  right in rows, top-aligned, with a gap of a tenth of the largest one between them, so nothing overlaps. Each is
  labeled underneath with its Description (or cut-list item name) and quantity, unless you turn labels off in Settings.
  The file is named with the flat-pattern template, where `{item}` is blank, `{qty}` is the total number of pieces, and
  `{thickness}` or `{material}` say "Mixed" when the flat patterns differ. Tick Each body as well to get both the
  single files and the combined one.
- **One file (DWG):** every flat pattern in a single DWG. SolidWorks' own flat-pattern export writes only one flat
  pattern even when given several, so Export makes a flat-pattern drawing of them all, side by side at 1:1 (as
  Drawing, all in one), and saves it as DWG without the sheet's border and title block; the drawing itself isn't kept.
  Its bend lines and bend notes are SolidWorks' own, as in any flat-pattern drawing; there are no labels, and the
  bend-line settings (layer, color, note text) are for DXF files. Plates are drawn looking straight at their face.

Rows start with their kind's formats, set in **Settings > Export options > Formats rows start with**: STEP for
assemblies and parts, and STEP plus DXF for sheet-metal parts and bodies, until you change them. Changing those
defaults changes every row you haven't changed yourself. A row you've changed has a blue outline on its Formats
button; **Use defaults** in its checklist puts it back.

A multibody part's checklist has **Each body** and **One file** columns; see [Bodies](#bodies).

An assembly's checklist works the same way for 3D formats, with **Each component** and **One file** columns:

- **Each component:** one file per part and sub-assembly in the assembly, at every level. Checking it gives each of
  them the format and checks their rows; unchecking it takes the format off them, and unchecks any left with nothing to
  export. Toolbox and excluded components are left alone when Settings starts them unchecked. A sub-assembly's
  checklist does the same for just what's in it.
- **One file:** the whole assembly in one file.

The Formats button shows both, such as "STEP · components: STEP". A component changed on its own shows the assembly's
box as partly checked. **Use defaults** on the assembly puts it and its components back as they started. Unlike a
part's bodies, an assembly's components keep their own checkboxes when you check or uncheck the assembly, so you can
export the parts without the assembly file.

To give many rows the same formats, check them, open the Formats checklist of one of them, set it up, and click **Copy
to checked rows**. Each row gets the formats that apply to it (flat patterns only where there's sheet metal). It copies between rows of
the same family: parts and assemblies, bodies, or drawings. From a multibody part, its Each body choices go to the other
multibody parts too.

A row's own formats last while the window is open, and through Refresh; the defaults are saved with your settings and
in presets.

The **Export** button says how many files it will write.

## File names

There are four templates: parts and assemblies, bodies, drawings, and flat patterns. The extension is added for you.

![Settings, Field reference page](images/settings-field-reference.png)

| Field | Inserts |
|---|---|
| `{name}` | The file name, without its extension |
| `{config}` | The configuration |
| `{qty}` | How many the assembly uses; for a body or flat pattern, times the bodies in its cut-list item |
| `{material}` | The material |
| `{description}` | The Description property; for a body or flat pattern, its cut-list item's |
| `{rev}` | The Revision property (or Rev): the cut-list item's, then the part's; for a drawing, its model's |
| `{date}` | Today's date, as `2026-11-22` |
| `{prop:Name}` | Any custom property, such as `{prop:Part Number}`; for a body, its cut-list properties first |
| `{item}` | Bodies and flat patterns: the cut-list item's (or body's) name; for flat patterns, blank when the part has only one |
| `{thickness}` | Bodies and flat patterns: Sheet Metal Thickness (or Thickness) |
| `{length}` `{width}` | Bodies: the cut list's Length (a weldment member's cut length) or bounding box; flat patterns: the bounding box |

- A field with nothing to insert is left out with the spaces, hyphens, underscores or dots typed before it. The default
  flat-pattern name, `{name}_{item}`, is `Bracket` for a part with one flat pattern and `Panel_Cut-List-Item2` for a
  multibody part.
- Characters Windows doesn't allow in names (`\ / : * ? " < > |`) become `_`.
- When files would get the same name and they're of different configurations, each gets its configuration added
  (`Leg_Long` and `Leg_Short`); anything still the same gets a number (`Leg (2)`).
- A field the template can't use is marked in red and stops the export until it's fixed.

Every row shows its file names, so you can check them before exporting.

## Folders

**Save to** is either the scanned document's folder or a folder you choose: click **Browse** (Windows' folder picker,
with the address bar and Quick access) or type the path. **Subfolder**
(default `Exports`) is added under it; leave it empty to write straight into the folder. Use `\` for more levels, such as
`Job 12\Laser`.

In Settings you can also:

- **Put each format in its own folder:** `Exports\STEP`, `Exports\DXF` and so on (on by default). Under **Folder names**
  you can rename any of them, such as `Laser` for DXF flat patterns or `3D models` for STEP; leave one blank for the
  usual name.
- **Sort flat patterns** by thickness (`DXF\0.06`) or by material and thickness (`DXF\AISI 304 0.06`).

An unsaved document has no folder, so choose one under Save to.

## Exporting

Click **Export** (or choose a later hour in the list beside it first, see [Later](#later)). If any of the exported
documents have unsaved changes, Export asks whether to **Save & Export**, **Export last saved** (from disk without
saving), or **Cancel** (unless you enable **Auto-save modified documents before background export** in Settings).
It then exports in a SolidWorks of its own, out of sight, so yours stays free: keep working, or scan another document, while it runs.
The progress bar and status line follow it; **Stop** finishes the file being written and stops there. See
[Exports in the background](#exports-in-the-background).

**Skip unchanged** (beside Export) leaves files that would come out the same as last time: the file is still there,
nothing it's made from has been saved since, and the settings that change what's in a file (bend lines and notes, DXF
and STEP versions, flat-pattern options, labels, plates, 3D format options, the build quantity) are the same. A
part's files are made from the part; an assembly's own files (its STEP, its one DXF of every flat pattern) from the
assembly and every file in it; a drawing from itself and its models. A row whose files are all unchanged isn't opened,
which is where the time goes. Unchanged files are listed as "Unchanged since its last export", and still go in the
report and zip. Changing a name or folder makes a new file, which is exported. Export keeps what each file was
made from in `%LOCALAPPDATA%\RRay\Export\exported.json`; it starts recording with this version, so the first export
after updating writes everything.

To export in your own SolidWorks instead, tick Settings > Export options > Where exports run > **Export in my SolidWorks**.
Then SolidWorks is busy until it finishes, and nothing is saved for it. For each row, Export opens the model in its
own window if it isn't already, switches it to the row's configuration, writes its files, switches it back and closes
the window it opened. When it's done, SolidWorks is back on the document you started from.

The table then shows each row's result, and the details list each file with its result. **Open folder** opens the
folder the files went to (or turn on **Open the export folder** in Settings to open it every time).

Exporting keeps the settings it used, the same as Save settings.

**Build** (under Save to) is how many of the assembly you're building. Every quantity is multiplied by it: the table,
`{qty}` in names, the labels in combined DXFs and the report. It starts at 1 each time the window opens.

With **Write a report** on (Settings > After exporting), a CSV file named after the document (`Frame export
report.csv`) goes with the files: one line per file, with its folder, result, kind, format, part, configuration,
cut-list item, Description, quantity, material, thickness, size (flat patterns' bounding box) and how many seconds the
file took. It opens in Excel and
imports into most nesting and quoting software. With **Zip the exported files** on, the files (and the report) are
also put in `Frame export.zip`, each under its folder, ready to send. Both go in the folder that holds everything
exported.

**Check before the laser** (Settings > After exporting, on unless you turn it off): each flat-pattern DXF is read the
way a cutting program reads it (the outline and holes; bend lines, bend notes and combined-file labels left out) and
checked for:

- an outline that doesn't close: a loose end with nothing within a thousandth of an inch of it. A line ending on
  another edge (a bend line, say) isn't a loose end.
- a line or arc drawn twice, so it would be cut twice.
- tiny stray pieces: anything under 0.02" across, or a line or arc shorter than a thousandth.

A file with something to look at still counts as exported, with "Check before cutting: ..." and where it is (in the
file's units) in its result, in the report, and in the summary ("1 DXF to look at before cutting"). Drawings' DXFs
aren't checked.

**One PDF of the drawings** (Settings > After exporting): when two or more drawings are exported as PDF, they go in one
PDF instead of one each, named after the document (`Frame drawings.pdf`) and put where the drawings' PDFs go, in the
list's order, with a bookmark for each drawing. The pages are copied exactly as SolidWorks wrote them. Each drawing's
result (and report line) says which pages are its own. If the PDF can't be put together, the separate PDFs are kept and
the summary says why. With Skip unchanged, drawings are always exported again in this case, since their own PDFs
aren't kept.

### Assemblies and flat patterns

An assembly with sheet-metal parts has DXF, DWG and Drawing in its checklist too:

- **Each component** puts that flat format on every sheet-metal part inside (a multibody part's sheet-metal bodies).
  Toolbox and excluded parts are left alone when Settings starts them unchecked.
- **One file (DXF)** lays every sheet-metal part's flat patterns out in one DXF, each labeled with its Description (or
  part name) and quantity, as for a part's own one file. SolidWorks can't put several parts in one DWG, so that's DXF
  only.

A flat-pattern DXF, with its bend lines on their own layer and a note at each (Settings > Bend lines in DXF files):

![A flat-pattern DXF of a torque arm, with its two bend lines in red and a note at each: DOWN 90° R0.125](images/flat-pattern-dxf.png)

## Batch export

![The Batch export page, with the open documents and a folder to add](images/batch.png)

**Batch...** (top right) exports several documents in one run: tick open parts and assemblies, and/or click **Add a
folder...** to list the parts and assemblies in a folder (with its subfolders if you tick that; the Parts and
Assemblies boxes filter the list). **Export** then takes each in turn: it's scanned, its rows start with the formats in
Settings (choices made in a document's own rows aren't used), and it's added to the exports with the file names,
folders, build quantity, report and zip set in the main window, now or at the time chosen beside Export; they run one
after another in the background, and
**Exports...** shows how they go (with Export in my SolidWorks ticked, each is exported there and then). Files that
weren't open are opened and closed again afterwards.

The progress list shows each document's result. **Stop** finishes the document being exported and stops there. When the
batch is done, the window goes back to the document it was on.

## Settings

Click the gear button. Changes apply straight away; **Save settings** keeps them for next time.

![Settings, Export options page, from the formats rows start with to what happens after exporting](images/settings-export-options.png)

**Export options**

- **Formats rows start with:** a checkbox per kind of row (assemblies, parts, sheet-metal parts, bodies) and format.
- **STEP protocol:** AP203, AP214 (default) or AP242.
- **Flat patterns:** the DXF/DWG version (R2000 by default; older cutting software may need R12), and what to include
  besides the outline and holes: bend lines (on by default), forming tools, library features, sketches, hidden edges,
  and merging coplanar faces; and whether plates (flat bodies that aren't sheet metal) get a flat pattern too (off to
  start with).
- **Purchased, vendor and library parts:** these never get flat patterns, sheet metal or not, and are tagged
  **Purchased** in the table. Toolbox parts always count. Add the folders where you keep bought-in parts (vendor
  downloads, a hardware library) with **Add folder...**: every part in them, or in a folder inside them, counts too.
  Adding or removing a folder scans again.
- **One file for all of a part's flat patterns:** whether each is labeled with its Description (or cut-list item) and
  quantity.
- **Bend lines in DXF files:** bend lines go on their own layer (BEND by default) with the color, line type (continuous,
  dashed, center, phantom or hidden) and line weight you choose (0.25 mm red to start with). Turn on **Add a bend note at
  each bend line** for notes such as `UP 90° R0.030`; the note's wording comes from a template with `{direction}`,
  `{angle}` and `{radius}`, and its height is set in millimeters. Notes go on a layer of their own (BEND_NOTES).
  - SolidWorks itself only writes bend notes in drawings, so Export adds them: it finds the bend lines in the file
    where the flat pattern's own bend lines fall, then reads each bend's direction, angle and radius from the part and
    writes the note beside its line. When the bend lines can't be told from the outline that way, the flat pattern is
    exported a second time without bend lines, and the lines only in the first file are the bend lines.
  - A note is only written when the model's bend lines line up with the file's. If they don't, or a symmetric flat
    pattern could put two different notes on the wrong bends, the file is written without notes and its result says
    why.
  - In a multibody part, each body gets only its own bends' angles and radii. When a body's bends all match, every
    line gets the full note. When they differ (a 90° and a 30° bend, say), each line gets the bend it runs along:
    SolidWorks flattens a body about its fixed face, so a bend next to that face stays where it was, with its line
    beside it. When only one bend is left over, the last line gets that one. A line that can't be told this way keeps
    the direction only (UP or DOWN), with the body's bends listed in the result, rather than risk a wrong angle.
  - A flat body with no bends gets no notes and no message, and is exported once.
  - These apply to DXF files; DWG files are written as SolidWorks makes them. Line weights need DXF R2000 or later.
- **Folders:** a folder per format, and how to sort flat patterns.
- **When a file is already there:** replace it (default), skip it, or keep both.
- **Scanning:** list sub-assemblies, whether Toolbox parts and BOM-excluded components start unchecked, and whether to
  find drawings with other names (slower).
**3D format options:** STL output (binary or ASCII), units and position; STL/3MF/AMF resolution; 3MF and AMF units;
Parasolid version and assembly structure; IGES surfaces, trim accuracy and assembly structure; and STEP appearances,
face/edge properties, split periodic faces and 3D curves. Each starts at **SolidWorks' setting** (its Tools > Options >
System Options > Export). Export reads the options and their choices from your SolidWorks when the window opens,
so you only see what your version has.

Export sets SolidWorks' STEP protocol, DXF version and any 3D format options you chose only while it exports,
then puts back your own. It also turns on "Save all components of an assembly in a single file" for STL, VRML and IGES
while it exports, so an assembly is always one file (one file per part comes from Each component instead). Anything
not set here comes from SolidWorks' **Tools > Options > System Options > Export**.

**After exporting:** open the export folder, write a report, zip the files, put the drawings in one PDF, check the
flat patterns before the laser, and show a notification when a background export finishes.

**Appearance:** the same four themes and fonts as CutList, and the same body preview options: wireframe, shaded
or shaded with edges, shadows, glossy lighting, cartoon, perspective, and the part's SolidWorks colors. The first time
Export opens, it uses CutList's theme, font and preview settings.

![Settings, Appearance page](images/settings-appearance.png)

**Field reference:** the fields above.

## Presets

A preset keeps the default formats, file names, folder and export options under a name, such as "Laser shop" or "Customer
STEP". The Export bar shows the preset in use, and "(changed)" once you change something.

- **Save current settings as preset**, **Load**, **Rename** and **Delete** work on the list.
- **Export to file** and **Import from file** move presets between computers.

![Settings, Presets page](images/settings-presets.png)

## Exports in the background

Export and Batch add exports to one list, which a background program runs one after another, each in a SolidWorks of
its own, out of sight:

- It opens the document you scanned (as saved on disk, in the same configuration), reads it as the window did, and
  writes the same files, with the same names, folders, bend lines and notes, report and zip.
- If any exported document has unsaved changes, Export asks whether to **Save & Export** or **Export last saved** (from
  disk) before queuing, unless **Auto-save modified documents before background export** is enabled in Settings. A
  document open read-only can't be saved, so its changes aren't in the export (the status line says so).
- It starts a fresh SolidWorks after 80 parts or 2.5 GB of private memory, and if that SolidWorks closes, stops responding, or fails inside, it
  starts it again and carries on from the file it was on. A file that fails SolidWorks twice is marked failed and left.
- The first export starts SolidWorks and opens the assembly: a minute or two before the first file. SolidWorks is then
  kept for 15 minutes after the last export, so the next one starts at once.
- SolidWorks needs its documents in windows to export flat patterns, so the background SolidWorks' window can flash up
  as parts and drawings open (for under a quarter second each time; the log notes how many times). That's the
  background SolidWorks, not yours: don't close it if you catch it.
- It's a second SolidWorks session while it runs. That's usually fine with a standalone license; a network license may
  take a second seat. If it can't run, tick **Export in my SolidWorks** (Settings > Export options > Where exports run).

![The Exports page: nothing waiting, and three finished exports, one with Retry 14 failed](images/exports-page.png)

**Exports...** (toolbar) lists what's running (with how far it is, and **Stop**), what's waiting (**Next**, or **At**
its time, each with **Remove**), and how the last exports went: the files written, any that failed and why, and
**Open folder**. **Run now** starts every waiting export straight away, the later ones included. An export with failures
has **Retry N failed**: it exports just the files that failed (and any it didn't reach, if it was stopped) again,
straight away in the background, with the same document, configuration and settings, from the files as they're saved
now. The last 50 exports can be retried.

When an export in the background finishes, a Windows notification says how it went (the same summary as the Exports
page), and clicking it opens the export's folder. It's still in Windows' notification list while the background program
is running (15 minutes after the last export). Long folders are shortened to their last three parts; the export's
summary on the Exports page has the whole path. Turn it off under Settings > After exporting.

![The Windows notification when an export finishes: Exported, with how many files, how long it took and where](images/notification.png)

### Later

The list beside Export says when to export: **Now**, or one of the next 24 whole hours (at 4:15 PM: Now, 5:00 PM,
6:00 PM, and so on; times after midnight say Tomorrow). The button then says the time ("Export 9 files at 5:00 PM").
Clicking it saves what's changed and adds the export to the list for that time; the list goes back to Now.

- At that time Windows starts the background program (a scheduled task, **RRay Export scheduled**, with a trigger for
  each waiting export's time; it's removed when nothing is waiting, and when Export is uninstalled).
- Leave the computer on and stay signed in. A locked screen is fine, and a computer that's asleep is woken for it. An
  export whose time passed while the computer was off runs as soon as it's back on.
- Each export uses the files as they're saved on disk when it runs, so changes you save in the meantime are in it.
- An export set for later always runs in the background, even with Export in my SolidWorks ticked. The report and zip
  are written as usual; the export folder doesn't open on its own.

**Repeat:** with a later time chosen, a second list beside it offers **Once**, **Every day**, **Every weekday** (Monday
to Friday) or **Every week**. A repeating export is added back to the list for its next time each time it runs. The
Exports page shows it as "At Mon 5:00 PM, then every weekday"; **Remove** ends the repeats. **Stop** on a running
repeat stops that run only; its next one is already on the list. If the computer was off through several of its
times, it runs once when it's back, then carries on from the next one. Tick **Skip unchanged** with it, so each run only
exports what's changed since the last.

## Troubleshooting

**SolidWorks closes or stops partway through an export.** Export writes each step of the last export to
`%LOCALAPPDATA%\RRay\Export\export.log` just before doing it, so the last line says what SolidWorks was asked to do when
it stopped. Send that file with the report.

**A body won't export.** Exporting a body on its own needs a default part template: set one in SolidWorks under
**Tools > Options > System Options > Default Templates**.

**A flat pattern of a multibody part fails.** In a part with several sheet-metal bodies, Export finds each cut-list
item's own flat-pattern feature (through its fixed face) and selects it before exporting, as SolidWorks requires. If it
can't find one, that file isn't exported and the row's note says which cut-list item it is. Check that each
sheet-metal body has its own flat pattern and that the cut list is up to date (right-click **Cut list > Update**), then
click Refresh.

**A DXF has no bend notes.** The file's result in the details says why: no bend lines were exported (turn on Bend lines
in Settings), SolidWorks didn't report the bends, the flat pattern is symmetric enough that a note could land on the
wrong bend, or (direction only) the body's bends differ and SolidWorks doesn't say which line is which. A flat body with
no bends simply has none, and says nothing.

**A file failed.** The details list the reason for each file. Files open in another program can't be replaced; close
them or choose **Keep both**.

**SolidWorks wouldn't switch configurations.** The status line says which document was left on which configuration.
Switch it back in SolidWorks.

**The window doesn't open.** Install the Microsoft Edge WebView2 Runtime, then reinstall Export.
