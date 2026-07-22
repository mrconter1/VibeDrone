<#
.SYNOPSIS
    Build and run the OpenDrone performance benchmark, then store the result per git commit and
    regenerate an HTML dashboard (bench/report.html) of performance over time.

.DESCRIPTION
    Runs two passes by default:
      * CPU  pass - headless (dummy renderer): simulation/script cost only, GPU NOT included.
      * GPU  pass - windowed real renderer with vsync off: includes GPU render time.
    Each pass flies a scripted route (godot/Benchmark.cs) and prints a report + a [BENCH_JSON] line.
    This script captures both, tags them with the current commit, appends to bench/results.json, and
    rewrites bench/report.html (self-contained; open it in any browser).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File Benchmark.ps1
    powershell -ExecutionPolicy Bypass -File Benchmark.ps1 -CpuOnly -Seconds 20
    powershell -ExecutionPolicy Bypass -File Benchmark.ps1 -Level corkscrew
#>
[CmdletBinding()]
param(
    [string]$Level   = "maelstrom",
    [ValidateSet("race","free")] [string]$Mode = "race",
    [double]$Seconds = 15,
    [double]$Warmup  = 3,
    [int]$Fps        = 0,      # cap the loop (0 = uncapped); a cap shows vsync-paced worst-case, not
                              # the present-queue stalls a weak GPU hits when the CPU races ahead uncapped
    [switch]$CpuOnly,          # headless pass only
    [switch]$GpuOnly,          # windowed pass only
    [switch]$NoTear,           # windowed pass: use mailbox vsync (no tearing) instead of vsync-off.
                               # Tear-free to watch, but the iGPU downclocks so GPU numbers read ~2x high.
    [switch]$NoStore,          # run + print, but don't write results.json / report.html
    [string]$Godot
)

$ErrorActionPreference = "Stop"
$Root = $PSScriptRoot
$GodotDir = Join-Path $Root "godot"
$BenchDir = Join-Path $Root "bench"

if (-not $Godot) {
    $Godot = Get-ChildItem "$env:USERPROFILE\tools\godot", "$env:USERPROFILE\Downloads" -Recurse `
        -Filter "Godot_v*_mono_win64.exe" -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notmatch "console" } | Sort-Object Name -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $Godot -or -not (Test-Path $Godot)) {
    throw "Godot .NET executable not found. Pass -Godot '<path to Godot_v*_mono_win64.exe>'."
}

Write-Host "Building C# ..." -ForegroundColor Cyan
Push-Location $GodotDir
try { dotnet build | Out-Host; if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." } }
finally { Pop-Location }

# Benign D3D12 chatter + the harmless headless dummy-renderer mesh warning.
$Noise = @('PSO caching','pipeline_cache_create','Pages in use','PagedAllocator','mesh_get_surface_count','Parameter "m" is null')

# Run one pass; stream Godot's output (minus noise) to the host and return the parsed [BENCH_JSON] object.
function Invoke-Pass([bool]$Windowed) {
    $env:OPENDRONE_BENCH         = "1"
    $env:OPENDRONE_BENCH_LEVEL   = $Level
    $env:OPENDRONE_BENCH_MODE    = $Mode
    $env:OPENDRONE_BENCH_SECONDS = $Seconds
    $env:OPENDRONE_BENCH_WARMUP  = $Warmup
    $env:OPENDRONE_BENCH_VSYNC   = if ($NoTear) { "mailbox" } else { "off" }
    $env:OPENDRONE_BENCH_FPS     = $Fps

    $gargs = @('--path', $GodotDir)
    if (-not $Windowed) { $gargs = @('--headless') + $gargs }
    Write-Host ("`n---- {0} pass ----" -f ($(if ($Windowed) { "GPU (windowed)" } else { "CPU (headless)" }))) -ForegroundColor Green

    $json = $null
    $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try {
        & $Godot @gargs 2>&1 | ForEach-Object {
            $line = if ($_ -is [System.Management.Automation.ErrorRecord]) { $_.ToString() } else { "$_" }
            if ($line -match '^\[BENCH_JSON\] ') { $json = $line -replace '^\[BENCH_JSON\] ', ''; return }
            if (-not ($Noise | Where-Object { $line -like "*$_*" })) { Write-Host $line }
        }
    } finally { $ErrorActionPreference = $prev }

    if (-not $json) { Write-Host "  (no [BENCH_JSON] captured for this pass)" -ForegroundColor Yellow; return $null }
    return ($json | ConvertFrom-Json)
}

$cpu = $null; $gpu = $null
if (-not $GpuOnly) { $cpu = Invoke-Pass $false }
if (-not $CpuOnly) { $gpu = Invoke-Pass $true }

if ($NoStore) { return }

# --- git metadata for the run record ---
Push-Location $Root
function GitOrEmpty([string[]]$a) { try { $v = (& git @a 2>$null); if ($LASTEXITCODE -eq 0) { return $v } } catch {} return "" }
$commit  = GitOrEmpty @('rev-parse','--short','HEAD')
$subject = GitOrEmpty @('log','-1','--pretty=%s')
$cdate   = GitOrEmpty @('log','-1','--pretty=%cI')
$dirty   = [bool](GitOrEmpty @('status','--porcelain'))
Pop-Location
if (-not $commit) { $commit = "nogit" }

$record = [ordered]@{
    timestamp   = (Get-Date).ToUniversalTime().ToString("s") + "Z"
    commit      = $commit
    subject     = $subject
    commit_date = $cdate
    dirty       = $dirty
    machine     = $env:COMPUTERNAME
    level       = $Level
    mode        = $Mode
    seconds     = $Seconds
    cpu         = $cpu
    gpu         = $gpu
}

if (-not (Test-Path $BenchDir)) { New-Item -ItemType Directory -Path $BenchDir | Out-Null }
$resultsPath = Join-Path $BenchDir "results.json"
$prev = @()
if (Test-Path $resultsPath) {
    # TrimStart the BOM (ConvertFrom-Json throws on a leading BOM). Also: ConvertFrom-Json emits an
    # array as ONE pipeline object, so we must assign it first and THEN @()-wrap - @(pipe) would make
    # the whole array a single element and silently drop history.
    try {
        $parsed = ((Get-Content $resultsPath -Raw).TrimStart([char]0xFEFF)) | ConvertFrom-Json
        $prev = @($parsed)
    } catch { $prev = @() }
}
# Build the array by serializing each record on its own, then joining - PS 5.1's ConvertTo-Json on a
# whole array wraps single elements as {"value":..,"Count":..}, so we avoid that entirely. Also drop any
# such wrapper junk from earlier runs (real records always have a timestamp).
$items = @()
foreach ($e in $prev) {
    if ($e -and ($e.PSObject.Properties.Name -contains 'timestamp')) { $items += (ConvertTo-Json $e -Depth 8 -Compress) }
}
$items += (ConvertTo-Json ([pscustomobject]$record) -Depth 8 -Compress)
# Write UTF-8 WITHOUT a BOM (Out-File -Encoding utf8 adds one in PS 5.1, which breaks the next read + the report embed).
[System.IO.File]::WriteAllText($resultsPath, ("[`n" + ($items -join ",`n") + "`n]"), (New-Object System.Text.UTF8Encoding($false)))
Write-Host "`nStored run for commit $commit$(if($dirty){' (dirty)'}) -> $resultsPath" -ForegroundColor Cyan

& (Join-Path $BenchDir "Write-Report.ps1") -ResultsPath $resultsPath -OutPath (Join-Path $BenchDir "report.html")
Write-Host "Report -> $(Join-Path $BenchDir 'report.html')" -ForegroundColor Cyan
