param(
    [Parameter(Mandatory = $true)][string]$Label,
    [string]$EnvSpec = '',
    [string]$Trigger = '1',
    [int]$AtSec = 6,
    [int]$ExitAfter = 10,
    [string]$RenderDocCmd = 'D:\SDK\renderdoc\x64\Release\renderdoccmd.exe',
    [string]$BinDir = '',
    [string]$OutDir = '',
    [string]$WorkDir = '',
    [string]$HomeDir = '',
    [string]$FixtureCwd = '',
    [string]$Render = 'angle',
    [string]$Compose = 'redirection'
)
$ErrorActionPreference = 'Stop'
$ScriptDir = $PSScriptRoot
$ScriptsRoot = Split-Path $ScriptDir -Parent
$RepoRoot = Split-Path $ScriptsRoot -Parent
if (-not $BinDir) { $BinDir = Join-Path $RepoRoot 'artifacts\probe\bin' }
if (-not $OutDir) { $OutDir = Join-Path $RepoRoot 'artifacts\renderdoc' }
if (-not $WorkDir) { $WorkDir = Join-Path (Join-Path $env:TEMP 'coax-renderdoc') ('rdc-' + $Label) }
if (-not $HomeDir) { $HomeDir = Join-Path $RepoRoot 'artifacts\verify\dev2-merge\perf-scenes\home' }
if (-not $FixtureCwd) { $FixtureCwd = Join-Path $RepoRoot '.tmp\perf-fixture' }
if (-not (Test-Path -LiteralPath $RenderDocCmd)) { throw "renderdoccmd not found: $RenderDocCmd" }

function Quote-Arg([string]$Value) {
    if ($Value -match '\s') { return '"' + $Value.Replace('"', '\"') + '"' }
    return $Value
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
if (Test-Path -LiteralPath $WorkDir) { Remove-Item -Recurse -Force -LiteralPath $WorkDir }
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
New-Item -ItemType Directory -Force -Path $FixtureCwd | Out-Null
$homeTarget = Join-Path $WorkDir 'home'
if (Test-Path -LiteralPath $HomeDir) {
    Copy-Item -LiteralPath $HomeDir -Destination $homeTarget -Recurse
} else {
    New-Item -ItemType Directory -Force -Path $homeTarget | Out-Null
    Write-Output "NOTE home fixture not found ($HomeDir); using empty CHATACP_HOME"
}
$env:COAX_RENDERDOC_DIR = $WorkDir
$env:CHATACP_HOME = $homeTarget
$env:COAX_RENDER = $Render
$env:COAX_COMPOSE = $Compose
foreach ($n in 'COAX_AB_NO_ART','COAX_AB_NO_BLUR','COAX_PROBE_PERF','COAX_PROBE_FAST') {
    Remove-Item ('Env:' + $n) -ErrorAction SilentlyContinue
}
foreach ($pair in $EnvSpec.Split(';', [StringSplitOptions]::RemoveEmptyEntries)) {
    $kv = $pair.Split('=', 2)
    if ($kv.Length -eq 2) { Set-Item -Path ('Env:' + $kv[0]) -Value $kv[1] }
}
$exe = Join-Path $BinDir 'Coax.Desktop.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Coax.Desktop.exe not found: $exe" }
$logPath = Join-Path $WorkDir 'rdc.log'
$errPath = Join-Path $WorkDir 'rdc.err'
$capPrefix = Join-Path $WorkDir 'coax'
$captureArgs = @('capture', '-d', (Quote-Arg $RepoRoot), '-c', (Quote-Arg $capPrefix), '-w', (Quote-Arg $exe),
    '--mock', '--cwd', (Quote-Arg $FixtureCwd), '--autorun', '"列出当前目录文件"', '--exit-after', [string]$ExitAfter)
$p = Start-Process -FilePath $RenderDocCmd -ArgumentList $captureArgs -PassThru -RedirectStandardOutput $logPath -RedirectStandardError $errPath -WindowStyle Hidden
Start-Sleep -Seconds $AtSec
Set-Content -LiteralPath (Join-Path $WorkDir 'trigger') -Value $Trigger -Encoding ascii -NoNewline
$p.WaitForExit(30000) | Out-Null
if (-not $p.HasExited) { try { $p.Kill() } catch {} }
$cap = Get-ChildItem -LiteralPath $WorkDir -Filter *.rdc | Select-Object -First 1
if (-not $cap) {
    "CAPTURE-FAIL $Label"
    Get-Content -LiteralPath (Join-Path $WorkDir 'status.txt') -ErrorAction SilentlyContinue
    exit 1
}
$dest = Join-Path $OutDir ('coax-gpu-' + $Label + '.rdc')
Copy-Item -LiteralPath $cap.FullName -Destination $dest -Force
"CAPTURE $Label -> $dest ($($cap.Length) bytes)"
Get-Content -LiteralPath (Join-Path $WorkDir 'status.txt') -ErrorAction SilentlyContinue
