# Auto Export user guide

Auto Export writes the files a part or assembly needs to leave the building: STEP and other 3D formats for every
part, and DXF or DWG flat patterns for every piece of sheet metal.

## Contents

- [Open the window](#open-the-window)
- [The window](#the-window)
- [What a scan finds](#what-a-scan-finds)
- [Choosing what to export](#choosing-what-to-export)
- [File names](#file-names)
- [Folders](#folders)
- [Exporting](#exporting)
- [Settings](#settings)
- [Presets](#presets)
- [Troubleshooting](#troubleshooting)

## Open the window

Open a part or assembly in SolidWorks and choose **Tools > Auto Export > Export Files**. The window scans the active
document. With nothing open it starts empty: open a part or assembly, then click **Refresh**.

The window stays open while you work. Running the command again on another document offers to switch to it; the list
at the top switches between every part and assembly open in SolidWorks.

## The window

- **Toolbar:** the document being exported, **Refresh** (scan it again), **Every configuration** (parts only), **Open
  folder** and **Settings**.
- **Filters:** All, Assemblies, Parts and Sheet metal, with **Checked only** and a search box.
- **Table:** one row per part or assembly and configuration: its type, configuration, quantity, the files it will
  write, and notes (Toolbox, Not in BOM, Virtual, problems and, after an export, how it went).
- **Details:** the preview saved in the file, its path, material and Description, its flat patterns and the full path
  of every file it will write.
- **Export bar:** the formats, flat patterns, file names and folder.

## What a scan finds

**An assembly** lists itself, then every unique part and sub-assembly it uses, each in the configuration the assembly
uses, with the total quantity across every level. The same part in two configurations is two rows.

- Suppressed components and envelopes are left out, with everything under them.
- Toolbox parts and components excluded from the bill of materials are listed but left unchecked (see
  [Settings](#settings) to change that). A sub-assembly excluded from the BOM counts its parts as excluded too.
- Lightweight components are resolved so they can be read; the status line says how many.
- Sub-assemblies are listed so they can be exported as a whole. Turn off **List sub-assemblies** in Settings to see only
  parts.

**A part** lists its active configuration, or every configuration with **Every configuration** checked.

**Sheet metal:** for each sheet-metal part, the scan reads its cut list. Each cut-list item holding sheet-metal bodies
is one flat pattern, with the thickness, bounding box and material SolidWorks records for it, and the Description that
Auto Cut List writes. A part whose cut list SolidWorks has never filled in is updated first.

## Choosing what to export

Check the rows to export. The checkbox in the table heading checks or unchecks every row shown, so you can filter to
**Sheet metal** and check just those, for example.

In the **Export** bar:

- **3D formats:** any of STEP, IGES, Parasolid (x_t, x_b), ACIS, STL, 3MF, AMF, VRML, 3D XML and eDrawings. Each checked
  row is written in each checked format. Assemblies are written as one file (eDrawings as `.easm`).
- **Flat patterns:** Off, DXF or DWG. Each sheet-metal part writes one file per flat pattern, at 1:1, straight from the
  part; no drawing is made. What goes in the file (bend lines, forming tools and so on) and the DXF/DWG version are in
  Settings.

The **Export** button says how many files it will write.

## File names

There are two templates: one for 3D files and one for flat patterns. The extension is added for you.

| Field | Inserts |
|---|---|
| `{name}` | The file name, without its extension |
| `{config}` | The configuration |
| `{qty}` | How many the assembly uses; for a flat pattern, times the bodies in its cut-list item |
| `{material}` | The material |
| `{description}` | The Description property; for a flat pattern, its cut-list item's |
| `{prop:Name}` | Any custom property, such as `{prop:Part Number}` |
| `{item}` | Flat patterns: the cut-list item's name, blank when the part has only one flat pattern |
| `{thickness}` | Flat patterns: Sheet Metal Thickness |
| `{length}` `{width}` | Flat patterns: the bounding box |

- A field with nothing to insert is left out with the spaces, hyphens, underscores or dots typed before it. The default
  flat-pattern name, `{name}_{item}`, is `Bracket` for a part with one flat pattern and `Panel_Cut-List-Item2` for a
  multibody part.
- Characters Windows doesn't allow in names (`\ / : * ? " < > |`) become `_`.
- When two files would get the same name, the later one gets its configuration added (`Leg_Long`), and failing that a
  number (`Leg (2)`).
- A field the template can't use is marked in red and stops the export until it's fixed.

Every row shows its file names, so you can check them before exporting.

## Folders

**Save to** is either the scanned document's folder or a folder you choose (type it or click **Browse**). **Subfolder**
(default `Exports`) is added under it; leave it empty to write straight into the folder. Use `\` for more levels, such as
`Job 12\Laser`.

In Settings you can also:

- **Put each format in its own folder:** `Exports\STEP`, `Exports\DXF` and so on (on by default).
- **Sort flat patterns** by thickness (`DXF\0.06`) or by material and thickness (`DXF\AISI 304 0.06`).

An unsaved document has no folder, so choose one under Save to.

## Exporting

Click **Export**. SolidWorks is busy until it finishes; the progress bar and status line show each file as it's
written. **Stop** finishes the file being written and stops there.

For each row, Auto Export opens the model in its own window if it isn't already, switches it to the row's configuration,
writes its files, switches it back and closes the window it opened. When it's done, SolidWorks is back on the document
you started from.

The table then shows each row's result, and the details list each file with its result. **Open folder** opens the
folder the files went to (or turn on **Open the export folder** in Settings to open it every time).

Exporting keeps the settings it used, the same as Save settings.

## Settings

Click the gear button. Changes apply straight away; **Save settings** keeps them for next time.

**Export options**

- **STEP protocol:** AP203, AP214 (default) or AP242.
- **Flat patterns:** the DXF/DWG version (R2000 by default; older cutting software may need R12), and what to include
  besides the outline and holes: bend lines (on by default), forming tools, library features, sketches, hidden edges,
  and merging coplanar faces.
- **Folders:** a folder per format, and how to sort flat patterns.
- **When a file is already there:** replace it (default), skip it, or keep both.
- **Scanning assemblies:** list sub-assemblies, and whether Toolbox parts and BOM-excluded components start unchecked.
- **After exporting:** open the export folder.

Auto Export sets SolidWorks' STEP protocol and DXF version only while it exports, then puts back your own. Everything
else (STL resolution and units, IGES surfaces, Parasolid version and so on) comes from SolidWorks' **Tools > Options >
System Options > Export**.

**Appearance:** the same four themes and fonts as Auto Cut List. The first time Auto Export opens, it uses Auto Cut
List's theme and font.

**Field reference:** the fields above.

## Presets

A preset keeps the formats, file names, folder and export options under a name, such as "Laser shop" or "Customer
STEP". The Export bar shows the preset in use, and "(changed)" once you change something.

- **Save current settings as preset**, **Load**, **Rename** and **Delete** work on the list.
- **Export to file** and **Import from file** move presets between computers.

## Troubleshooting

**A flat pattern of a multibody part fails, or comes out as the wrong body.** Auto Export selects the cut-list item's
first body before exporting so SolidWorks flattens that one. Check that the part's cut list is up to date (right-click
**Cut list > Update**), then Refresh and try again.

**A file failed.** The details list the reason for each file. Files open in another program can't be replaced; close
them or choose **Keep both**.

**SolidWorks wouldn't switch configurations.** The status line says which document was left on which configuration.
Switch it back in SolidWorks.

**The window doesn't open.** Install the Microsoft Edge WebView2 Runtime, then reinstall Auto Export.
