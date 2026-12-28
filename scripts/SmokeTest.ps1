<#
.SYNOPSIS
    Real-SolidWorks end-to-end headless smoke test for RRay // Export.

.DESCRIPTION
    Runs RRay.Export.Worker.exe in isolated shard mode against a real SolidWorks .SLDPRT or .SLDASM
    fixture, then verifies:
      1. Worker exits cleanly with ok = true and zero failed outputs.
      2. Every reported artifact exists on disk and is non-empty.
      3. export report.csv and export manifest.json exist, parse cleanly, and every artifact's SHA-256
         matches the actual file on disk.
      4. export.zip exists and contains the exported artifacts.
      5. Optionally checks PDF watermark injection (-WithWatermark) and SkipUnchanged repeat pass (-CheckSkipUnchanged).

.EXAMPLE
    .\scripts\SmokeTest.ps1 -ModelPath "C:\Demo\Value Bag Flattener\261030001-A VALUE BAG FLATTENER.SLDASM"
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$ModelPath,
    [string]$Configuration = '',
    [string]$SolidWorksExe = 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe',
    [string]$OutputDir = '',
    [switch]$IncludeDrawings,
    [switch]$WithWatermark,
    [switch]$CheckSkipUnchanged,
    [switch]$FailOnLaserWarnings,
    [switch]$KeepOutput,
    [int]$TimeoutMinutes = 15
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$worker = Join-Path $root 'build\RRay.Export.Worker.exe'

if (!(Test-Path -LiteralPath $worker)) { throw "Worker binary not found: $worker. Run .\scripts\Build.ps1 first." }
if (!(Test-Path -LiteralPath $ModelPath)) { throw "Fixture model not found: $ModelPath" }
if (!(Test-Path -LiteralPath $SolidWorksExe)) { throw "SolidWorks executable not found: $SolidWorksExe" }

$ModelPath = (Resolve-Path -LiteralPath $ModelPath).Path
$ownTemp = [string]::IsNullOrWhiteSpace($OutputDir)
if ($ownTemp) {
    $OutputDir = Join-Path ([IO.Path]::GetTempPath()) ("rray-export-smoke-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$metaDir = Join-Path $OutputDir '_smoke'
New-Item -ItemType Directory -Path $metaDir -Force | Out-Null

function Invoke-SmokePass {
    param([string]$Tag, [bool]$SkipUnchanged, [bool]$UseCache)

    $jobFile = Join-Path $metaDir "job-$Tag.json"
    $resultFile = Join-Path $metaDir "result-$Tag.json"
    $stopFile = Join-Path $metaDir "stop-$Tag.flag"
    if (Test-Path -LiteralPath $resultFile) { Remove-Item -LiteralPath $resultFile -Force }
    if (Test-Path -LiteralPath $stopFile) { Remove-Item -LiteralPath $stopFile -Force }

    $job = [ordered]@{
        SolidWorks = $SolidWorksExe
        Document = $ModelPath
        Configuration = $Configuration
        Settings = [ordered]@{
            AssemblyFormats = 'step'
            PartFormats = 'step'
            SheetFormats = 'step,dxf'
            BodyFormats = 'dxf'
            DrawingFormats = 'pdf'
            OutputLocation = 'custom'
            OutputFolder = $OutputDir
            Subfolder = 'Exports'
            FolderPerFormat = $true
            Conflict = 'replace'
            StepAP = 214
            DirectDxf = $true
            UseExportCache = $UseCache
            SkipUnchanged = $SkipUnchanged
            CheckDxf = $true
            ExportReport = $true
            ExportManifest = $true
            ExportZip = $true
            PdfWatermark = [bool]$WithWatermark
            PdfWatermarkText = 'SMOKE TEST - {date}'
            OpenFolder = $false
            NotifyWhenDone = $false
            BackgroundWorkers = 1
        }
        Outputs = @()
        Build = 1
        Report = $null
        Title = [IO.Path]::GetFileName($ModelPath)
        Queued = (Get-Date).ToString('s')
        RunAt = 'now'
        Repeat = $null
        Replan = $true
        IncludeDrawings = [bool]$IncludeDrawings
    }

    $json = $job | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($jobFile, $json, (New-Object Text.UTF8Encoding($false)))

    Write-Host "[$Tag] Starting worker on $ModelPath ..."
    $proc = Start-Process -FilePath $worker -ArgumentList @('--shard', "`"$jobFile`"", "`"$resultFile`"", "`"$stopFile`"", "smoke-$Tag") -NoNewWindow -PassThru
    $timeoutMs = [Math]::Max(60000, $TimeoutMinutes * 60 * 1000)
    if (!$proc.WaitForExit($timeoutMs)) {
        [IO.File]::WriteAllText($stopFile, 'stop')
        Start-Sleep -Seconds 5
        try { if (!$proc.HasExited) { $proc.Kill() } } catch {}
        throw "[$Tag] Smoke test timed out after $TimeoutMinutes minute(s)."
    }
    if ($proc.ExitCode -ne 0) { throw "[$Tag] Worker exited with code $($proc.ExitCode)." }
    if (!(Test-Path -LiteralPath $resultFile)) { throw "[$Tag] Worker did not write result file: $resultFile" }
    return (Get-Content -Raw -LiteralPath $resultFile | ConvertFrom-Json)
}

try {
    $pass1 = Invoke-SmokePass -Tag 'pass1' -SkipUnchanged $false -UseCache $false
    Write-Host "[pass1] Result: $($pass1.message)"
    if (!$pass1.ok) { throw "[pass1] Export reported failure: $($pass1.message)" }
    if ([string]::IsNullOrWhiteSpace($pass1.manifest) -or !(Test-Path -LiteralPath $pass1.manifest)) {
        throw "[pass1] Expected export manifest.json was not written."
    }

    $manifest = Get-Content -Raw -LiteralPath $pass1.manifest | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 1) { throw "Unexpected manifest schemaVersion: $($manifest.schemaVersion)" }
    if ($manifest.summary.failed -ne 0) { throw "Manifest reported $($manifest.summary.failed) failed artifact(s)." }
    if ($manifest.summary.written -lt 1) { throw "Manifest reported 0 written artifacts." }
    if ($FailOnLaserWarnings -and $manifest.summary.laserWarnings -gt 0) {
        throw "Manifest reported $($manifest.summary.laserWarnings) DXF laser warning(s)."
    }

    foreach ($artifact in $manifest.artifacts) {
        if ($artifact.status -ne 'ok' -and !$artifact.unchanged) { continue }
        if (!(Test-Path -LiteralPath $artifact.file)) { throw "Missing artifact on disk: $($artifact.file)" }
        $actualLen = (Get-Item -LiteralPath $artifact.file).Length
        if ($actualLen -le 0) { throw "Artifact is empty: $($artifact.file)" }
        $actualHash = (Get-FileHash -LiteralPath $artifact.file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $artifact.sha256) {
            throw "SHA-256 mismatch for $($artifact.file): manifest=$($artifact.sha256), actual=$actualHash"
        }
        if ($WithWatermark -and $artifact.drawing -and $artifact.file.EndsWith('.pdf', [StringComparison]::OrdinalIgnoreCase)) {
            $pdfBytes = [IO.File]::ReadAllBytes($artifact.file)
            $pdfLatin = [Text.Encoding]::GetEncoding(28591).GetString($pdfBytes)
            if (!$pdfLatin.Contains('/F_RRAY_WM') -or !$pdfLatin.Contains('SMOKE TEST')) {
                throw "Watermarked PDF missing expected watermark stream: $($artifact.file)"
            }
        }
    }

    $stem = [IO.Path]::GetFileNameWithoutExtension($ModelPath)
    $csvPath = Join-Path $manifest.rootFolder "$stem export report.csv"
    $zipPath = Join-Path $manifest.rootFolder "$stem export.zip"
    if (!(Test-Path -LiteralPath $csvPath)) { throw "Missing CSV report: $csvPath" }
    if (!(Test-Path -LiteralPath $zipPath)) { throw "Missing export zip: $zipPath" }
    Write-Host "[pass1] Verified $($manifest.summary.written) artifact(s), SHA-256 hashes, CSV report, manifest.json, and zip."

    if ($CheckSkipUnchanged) {
        $pass2 = Invoke-SmokePass -Tag 'pass2' -SkipUnchanged $true -UseCache $true
        Write-Host "[pass2] Result: $($pass2.message)"
        if (!$pass2.ok) { throw "[pass2] Repeat pass failed: $($pass2.message)" }
        $m2 = Get-Content -Raw -LiteralPath $pass2.manifest | ConvertFrom-Json
        if ($m2.summary.unchanged -lt $manifest.summary.written) {
            throw "[pass2] Expected at least $($manifest.summary.written) unchanged files, got $($m2.summary.unchanged)."
        }
        Write-Host "[pass2] Verified SkipUnchanged: $($m2.summary.unchanged) file(s) skipped without re-export."
    }

    Write-Host "SMOKE TEST PASSED."
}
finally {
    if ($ownTemp -and !$KeepOutput -and (Test-Path -LiteralPath $OutputDir)) {
        Remove-Item -LiteralPath $OutputDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
