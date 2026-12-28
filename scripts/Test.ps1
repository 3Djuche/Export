param([string]$SolidWorksDirectory = 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS')
$ErrorActionPreference = 'Stop'
# Runs the add-in's tests (tests\addin\*.cs, against the build\RRay.Export.dll that Build.cmd made) and, when
# Node.js is installed, the window's tests. Neither needs SolidWorks to be running.
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$root = Split-Path -Parent $PSScriptRoot
$dll = Join-Path $root 'build\RRay.Export.dll'
if (!(Test-Path -LiteralPath $dll)) { throw 'Build the add-in first: run Build.cmd.' }
$bin = Join-Path $root 'build\tests'
New-Item -ItemType Directory -Path $bin -Force | Out-Null
Copy-Item -LiteralPath $dll -Destination $bin -Force
# Only needed if Build.ps1 had to reference SolidWorks' interop DLLs instead of building them in.
foreach ($name in 'sldworks', 'swconst', 'swpublished') {
    $file = Join-Path $SolidWorksDirectory "SolidWorks.Interop.$name.dll"
    if (Test-Path -LiteralPath $file) { Copy-Item -LiteralPath $file -Destination $bin -Force }
}
$exe = Join-Path $bin 'AddInTests.exe'
& $compiler /nologo /platform:x64 "/out:$exe" /reference:System.Xml.Linq.dll /reference:System.Xml.dll /reference:System.IO.Compression.dll (Get-ChildItem -LiteralPath (Join-Path $root 'tests\addin') -Filter '*.cs' -File | ForEach-Object FullName)
if ($LASTEXITCODE) { throw 'The add-in tests could not be compiled.' }
& $exe (Join-Path $bin 'RRay.Export.dll')
$failed = [int]($LASTEXITCODE -ne 0)

if (Get-Command npm -ErrorAction SilentlyContinue) {
    Push-Location (Join-Path $root 'tests')
    try {
        if (!(Test-Path -LiteralPath 'node_modules')) { npm install --silent }
        npm test
        if ($LASTEXITCODE) { $failed = 1 }
    }
    finally { Pop-Location }
}
else { Write-Host 'Node.js is not installed, so the window tests were skipped.' }
if ($failed) { throw 'Some tests failed.' }
Write-Host 'All tests passed.'
