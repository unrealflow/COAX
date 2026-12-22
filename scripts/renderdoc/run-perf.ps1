param(
    [Parameter(Mandatory = $true)][string]$Label,
    [string]$Render = 'angle',
    [string]$EnvSpec = '',
    [int]$TimeoutSec = 300,
    [string]$BinDir = '',
    [string]$OutRoot = '',
    [string]$HomeDir = '',
    [string]$FixtureCwd = '',
    [string]$SampleScript = ''
)
$ErrorActionPreference = 'Stop'
$ScriptDir = $PSScriptRoot
$ScriptsRoot = Split-Path $ScriptDir -Parent
$RepoRoot = Split-Path $ScriptsRoot -Parent
if (-not $BinDir) { $BinDir = Join-Path $RepoRoot 'artifacts\probe\bin' }
if (-not $OutRoot) { $OutRoot = Join-Path (Join-Path $env:TEMP 'coax-renderdoc') 'perf' }
if (-not $SampleScript) { $SampleScript = Join-Path $ScriptDir 'sample-proc.ps1' }
if (-not $FixtureCwd) { $FixtureCwd = $RepoRoot }
if (-not $HomeDir) { $HomeDir = Join-Path $RepoRoot 'artifacts\verify\dev2-merge\perf-scenes\home' }

function Quote-Arg([string]$Value) {
    if ($Value -match '\s') { return '"' + $Value.Replace('"', '\"') + '"' }
    return $Value
}

$dir = Join-Path $OutRoot $Label
if (Test-Path -LiteralPath $dir) { Remove-Item -Recurse -Force -LiteralPath $dir }
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$homeTarget = Join-Path $dir 'home'
if (Test-Path -LiteralPath $HomeDir) {
    Copy-Item -LiteralPath $HomeDir -Destination $homeTarget -Recurse
} else {
    New-Item -ItemType Directory -Force -Path $homeTarget | Out-Null
    Write-Output "NOTE home fixture not found ($HomeDir); using empty CHATACP_HOME"
}
$env:CHATACP_HOME = $homeTarget
$env:COAX_PROBE_PERF = '1'
$env:COAX_PROBE_FAST = '0'
$env:COAX_RENDER = $Render
foreach ($n in 'COAX_COMPOSE','COAX_AB_NO_ART','COAX_AB_NO_BLUR','COAX_RENDERDOC_DIR') {
    Remove-Item ('Env:' + $n) -ErrorAction SilentlyContinue
}
foreach ($pair in $EnvSpec.Split(';', [StringSplitOptions]::RemoveEmptyEntries)) {
    $kv = $pair.Split('=', 2)
    if ($kv.Length -eq 2) { Set-Item -Path ('Env:' + $kv[0]) -Value $kv[1] }
}
$exe = Join-Path $BinDir 'Coax.Desktop.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Coax.Desktop.exe not found: $exe" }
$outFile = Join-Path $dir 'stdout.txt'
$errFile = Join-Path $dir 'stderr.txt'
$appArgs = @('--mock', '--cwd', (Quote-Arg $FixtureCwd), '--shot', (Quote-Arg $dir), '--shot-exit', '--shot-quiet')
$p = Start-Process -FilePath $exe -ArgumentList $appArgs -WindowStyle Hidden -PassThru -RedirectStandardOutput $outFile -RedirectStandardError $errFile
Start-Sleep -Milliseconds 150
$sampleArgs = @('-NoProfile', '-File', (Quote-Arg $SampleScript), '-Name', (Quote-Arg (Split-Path $exe -Leaf)),
    '-Seconds', ([string]($TimeoutSec + 10)), '-Out', (Quote-Arg (Join-Path $dir 'sample.csv')), '-StopWhenExited', '1')
$sampler = Start-Process -FilePath 'pwsh' -ArgumentList $sampleArgs -WindowStyle Hidden -PassThru
$exited = $p.WaitForExit($TimeoutSec * 1000)
if (-not $exited) { try { $p.Kill($true) } catch {}; 'TIMEOUT' } else { "exit=$($p.ExitCode)" }
$sampler.WaitForExit(15000) | Out-Null
if (-not $sampler.HasExited) { try { $sampler.Kill() } catch {} }
$scenes = Join-Path $dir '72-perf-scenes.txt'
if (Test-Path -LiteralPath $scenes) {
    Get-Content -LiteralPath $scenes | Where-Object { $_ -match '^scene=' -or $_ -match '\.extra |\.diag |\.steps ' } | ForEach-Object { $_ }
} else {
    'NO-PERF-SCENES-FILE'
    Get-Content $errFile -ErrorAction SilentlyContinue | Select-Object -Last 5
}
$csv = Join-Path $dir 'sample.csv'
if (Test-Path -LiteralPath $csv) {
    $rows = Import-Csv -LiteralPath $csv
    if ($rows.Count -gt 0) {
        $stats = [ordered]@{}
        foreach ($c in 'cpu_single_pct','ws_mb','priv_mb','gpu3d_pct','gpu_total_pct','gpu_ded_mb','gpu_shared_mb','gpu_commit_mb') {
            $vals = @($rows | ForEach-Object { [double]$_.$c })
            $m = ($vals | Measure-Object -Maximum).Maximum
            $a = ($vals | Measure-Object -Average).Average
            $stats[$c] = ('max={0:0.0} avg={1:0.0}' -f $m, $a)
        }
        'SAMPLE rows={0} {1}' -f $rows.Count, (($stats.GetEnumerator() | ForEach-Object { "$($_.Key):$($_.Value)" }) -join ' ')
    }
}
"PERF $Label render=$Render dir=$dir"
