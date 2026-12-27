#Requires -RunAsAdministrator
# Installs what Build.cmd put in build\ (for trying a build on your own PC; releases use the setup program).
# -Uninstall removes it again.
param(
    [switch]$Uninstall,
    [string]$SolidWorksDirectory = 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS'
)

$ErrorActionPreference = 'Stop'
if (-not [Environment]::Is64BitProcess) { throw 'Run this script from 64-bit PowerShell.' }

# The background exporter and the window load AutoExport.dll, which can't be replaced while they run. Ask any idle
# warm worker to exit cleanly first so its hidden SolidWorks closes before we check for SLDWORKS.exe.
$queueDir = Join-Path $env:LOCALAPPDATA 'AutoExport\queue'
$running = Join-Path $queueDir 'running.json'
$workers = @(Get-Process 'AutoExport.Worker' -ErrorAction SilentlyContinue)
if ($workers.Count -gt 0 -and (Test-Path -LiteralPath $running)) {
    throw 'An export is running in the background. Wait for it to finish, or Stop it on the Exports page, then try again.'
}
if ($workers.Count -gt 0) {
    New-Item -ItemType Directory -Path $queueDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $queueDir 'quit'), '')
    foreach ($w in $workers) { $w.WaitForExit(15000) | Out-Null }
}
if (Get-Process SLDWORKS -ErrorAction SilentlyContinue) {
    throw 'Save your work and close SolidWorks before installing or uninstalling.'
}
foreach ($process in (@(Get-Process 'AutoExport.Worker' -ErrorAction SilentlyContinue) + @(Get-Process 'auto-export-window' -ErrorAction SilentlyContinue))) {
    Write-Host "Closing $($process.ProcessName) (process $($process.Id))."
    Stop-Process -Id $process.Id -Force
    $process.WaitForExit(10000) | Out-Null
}

$destination = Join-Path $env:ProgramFiles 'Export for SolidWorks'
$oldDestination = Join-Path $env:ProgramFiles 'Auto Export for SolidWorks'
$dll = Join-Path $destination 'AutoExport.dll'
$regAsm = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe'
$uiName = 'auto-export-window.exe'
$workerName = 'AutoExport.Worker.exe'
$interop = @('sldworks', 'swconst', 'swpublished') | ForEach-Object { "SolidWorks.Interop.$_.dll" }

if ($Uninstall) {
    if (Test-Path -LiteralPath $dll) {
        & $regAsm $dll /unregister
        if ($LASTEXITCODE -ne 0) { throw "Unregistration failed ($LASTEXITCODE)." }
    }
    foreach ($folder in @($destination, $oldDestination)) {
        $iconFolder = Join-Path $folder 'icons'
        if (Test-Path -LiteralPath $iconFolder) {
            Get-ChildItem -LiteralPath $iconFolder -Filter 'export_*.png' -File | Remove-Item
            Get-ChildItem -LiteralPath $iconFolder -Filter 'auto-export_*.png' -File | Remove-Item
            if (-not (Get-ChildItem -LiteralPath $iconFolder -Force)) { Remove-Item -LiteralPath $iconFolder }
        }
        foreach ($name in ($interop + $uiName + $workerName + 'AutoExport.dll')) {
            $path = Join-Path $folder $name
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
        }
        if ((Test-Path -LiteralPath $folder) -and -not (Get-ChildItem -LiteralPath $folder -Force)) { Remove-Item -LiteralPath $folder }
    }
    # The name and icon for Export's notifications (Notify.cs).
    Remove-Item -LiteralPath 'HKCU:\Software\Classes\AppUserModelId\AutoExport.Notifications' -Recurse -ErrorAction SilentlyContinue
    # The scheduled task for exports set for later, if the add-in made one.
    & schtasks.exe /Query /TN 'Auto Export scheduled' *> $null
    if ($LASTEXITCODE -eq 0) { & schtasks.exe /Delete /TN 'Auto Export scheduled' /F | Out-Null }
    Write-Host 'Export was uninstalled.'
    return
}

$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'build\AutoExport.dll'
$ui = Join-Path $root "build\$uiName"
$worker = Join-Path $root "build\$workerName"
foreach ($path in @($source, $ui, $worker, $regAsm)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required file missing: $path (run Build.cmd first)" }
}
# Normally the add-in has SolidWorks' API types built in and needs no interop DLLs. If Build.ps1 had to reference
# them instead, copy just the ones it references; stale copies left by earlier installs are removed below.
$referenced = @([Reflection.Assembly]::ReflectionOnlyLoadFrom($source).GetReferencedAssemblies() |
    Where-Object { $_.Name -like 'SolidWorks.Interop.*' } | ForEach-Object { "$($_.Name).dll" })
$dependencies = @($referenced | ForEach-Object { Join-Path $SolidWorksDirectory $_ })
foreach ($path in $dependencies) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required file missing: $path" }
}

$iconSource = Join-Path $root 'icons\addin'
$icons = @(Get-ChildItem -LiteralPath $iconSource -Filter 'export_*.png' -File -ErrorAction SilentlyContinue)
if ($icons.Count -eq 0) { throw "Required files missing: the add-in icons in $iconSource" }

if (Test-Path -LiteralPath $oldDestination) {
    $oldIcons = Join-Path $oldDestination 'icons'
    if (Test-Path -LiteralPath $oldIcons) {
        Get-ChildItem -LiteralPath $oldIcons -Filter 'auto-export_*.png' -File | Remove-Item
        if (-not (Get-ChildItem -LiteralPath $oldIcons -Force)) { Remove-Item -LiteralPath $oldIcons }
    }
    foreach ($name in ($interop + $uiName + $workerName + 'AutoExport.dll')) {
        $path = Join-Path $oldDestination $name
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    if (-not (Get-ChildItem -LiteralPath $oldDestination -Force)) { Remove-Item -LiteralPath $oldDestination }
}

New-Item -ItemType Directory -Path $destination -Force | Out-Null
foreach ($name in $interop) {
    $path = Join-Path $destination $name
    if (($referenced -notcontains $name) -and (Test-Path -LiteralPath $path)) { Remove-Item -LiteralPath $path }
}
Copy-Item -LiteralPath (@($source, $ui, $worker) + $dependencies) -Destination $destination -Force
$iconDestination = Join-Path $destination 'icons'
New-Item -ItemType Directory -Path $iconDestination -Force | Out-Null
Get-ChildItem -LiteralPath $iconDestination -Filter 'auto-export_*.png' -File -ErrorAction SilentlyContinue | Remove-Item
Copy-Item -LiteralPath $icons.FullName -Destination $iconDestination -Force
# Files extracted from a downloaded ZIP carry a "blocked" mark that can stop SolidWorks loading them.
Get-ChildItem -LiteralPath $destination -File -Recurse | Unblock-File
& $regAsm $dll /codebase
if ($LASTEXITCODE -ne 0) { throw "Registration failed ($LASTEXITCODE)." }
Write-Host 'Installed. Open SolidWorks and enable Export in Tools > Add-Ins.'
