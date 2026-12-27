param(
    [string]$SolidWorksDirectory = 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS',
    [switch]$AddInOnly
)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$interop = foreach ($name in 'sldworks','swconst','swpublished') {
    $file = Join-Path $SolidWorksDirectory "SolidWorks.Interop.$name.dll"
    if (!(Test-Path -LiteralPath $file)) { throw "SolidWorks API library missing: $file" }
    $file
}
# Everything Build makes goes in build\: the add-in DLL, the window's .exe, build.log and Rust's build cache.
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'build'
New-Item -ItemType Directory -Path $out -Force | Out-Null
$ui = Join-Path $root 'window'
# Every .cs file in addin\ (the add-in's one class, AddIn, split by area; see the README).
$source = @(Get-ChildItem -LiteralPath (Join-Path $root 'addin') -Filter '*.cs' -File | ForEach-Object FullName)
$dll = Join-Path $out 'AutoExport.dll'
$common = @('/nologo', '/target:library', '/platform:x64', '/optimize+', "/out:$dll",
    '/reference:System.Web.Extensions.dll', '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll',
    '/reference:Microsoft.CSharp.dll', '/reference:System.IO.Compression.dll',
    # The finished-export notification's picture (addin\Notify.cs), built into the add-in.
    "/resource:$(Join-Path $root 'icons\notify\export-finished.ico'),AutoExport.export-finished.ico")
# Build SolidWorks' API types into the add-in (/link), so it doesn't depend on one SolidWorks version's interop
# DLLs and keeps working after a SolidWorks upgrade. If this compiler can't, fall back to referencing them; the
# installer then copies the ones the add-in needs next to it.
& $compiler @common ($interop | ForEach-Object { "/link:$_" }) $source
if ($LASTEXITCODE) {
    Write-Warning 'Could not build the SolidWorks API types into the add-in; referencing the interop DLLs instead.'
    & $compiler @common ($interop | ForEach-Object { "/reference:$_" }) $source
    if ($LASTEXITCODE) { throw 'SolidWorks add-in compilation failed.' }
}
# The background export program: a small .exe that runs the export queue in a SolidWorks of its own (addin\Queue.cs).
$worker = Join-Path $out 'AutoExport.Worker.exe'
# Its icon is the app's, so its notifications (addin\Notify.cs) show Auto Export's icon.
& $compiler /nologo /target:winexe /platform:x64 /optimize+ "/win32icon:$(Join-Path $root 'icons\app\icon.ico')" "/out:$worker" "/reference:$dll" ($interop | ForEach-Object { "/reference:$_" }) (Join-Path $root 'worker\Worker.cs')
if ($LASTEXITCODE) { throw 'Background export program compilation failed.' }
if ($AddInOnly) {
    Write-Host 'Skipping Tauri window build (-AddInOnly).'
    return
}
# The window's icons are edited in icons\window. The window can only load files from window\ui, so they're
# copied into window\ui\icons for each build (that folder is build output, emptied first so removed icons don't
# linger). The busy pointer is the loading icon at 32 px, the size Windows uses for pointers.
$iconSource = Join-Path $root 'icons\window'
$iconTarget = Join-Path $ui 'ui\icons'
if (Test-Path -LiteralPath $iconTarget) { Remove-Item -LiteralPath $iconTarget -Recurse -Force }
New-Item -ItemType Directory -Path $iconTarget -Force | Out-Null
foreach ($name in 'rray-tile', 'settings', 'refresh-data', 'warning', 'all', 'sheet-metal', 'folder', 'part', 'assembly', 'body', 'drawing') {
    Copy-Item -LiteralPath (Join-Path $iconSource "$name.svg") -Destination $iconTarget -Force
}
$loading = [IO.File]::ReadAllText((Join-Path $iconSource 'loading.svg'))
$loading = ([regex]'(<svg\b[^>]*?\s)width="[^"]*"').Replace($loading, '${1}width="32"', 1)
$loading = ([regex]'(<svg\b[^>]*?\s)height="[^"]*"').Replace($loading, '${1}height="32"', 1)
[IO.File]::WriteAllText((Join-Path $iconTarget 'loading-cursor.svg'), $loading, (New-Object Text.UTF8Encoding($false)))

$target = Join-Path $out 'target'
# Cargo prints normal progress lines (like "Compiling ...") to stderr; under PowerShell 5.1 with
# $ErrorActionPreference = 'Stop' and 2>&1 redirection (Build.cmd), that would abort as NativeCommandError.
$prevErrorAction = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try {
    & cargo build --locked --release --manifest-path (Join-Path $ui 'Cargo.toml') --target-dir $target 2>&1 | ForEach-Object { "$_" }
    $cargoExit = $LASTEXITCODE
}
finally {
    $ErrorActionPreference = $prevErrorAction
}
if ($cargoExit) { throw 'Tauri build failed.' }
Copy-Item -LiteralPath (Join-Path $target 'release/auto-export-window.exe') -Destination $out -Force
