# start-server.ps1 - one-shot launcher for ChatACP.WorkerServer (v3 standalone).
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-server.ps1            # start (default port 8900)
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-server.ps1 -Port 8920 # custom port
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-server.ps1 -Build     # force rebuild (server + web + wwwroot sync)
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-server.ps1 -Status    # show runtime state
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-server.ps1 -Stop      # stop instance
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-server.ps1 -Restart   # stop + detect changes + rebuild + start
#   scripts\start-server.cmd                                                                # double-click entry
#
# Behavior:
#   - start: skips if an instance is already healthy; spawns dotnet in background,
#     waits for /health, prints panel URL with #token= (panel auto-login).
#   - rebuild (P0-4): before starting, compares source mtimes vs built artifacts
#     (server .cs/.csproj/.props vs dll; web src/vite/tsconfig/package.json vs dist)
#     and rebuilds what changed: npm install if node_modules is missing, npm run
#     build + sync to wwwroot (and bin\wwwroot) for the web UI, dotnet build for
#     the server. -Build forces a full rebuild.
#   - logs:  ~/.chatacp/worker-server/server.log / server.err.log
#   - runtime: ~/.chatacp/worker-server/runtime.json (pid/port/url/token/secret)

[CmdletBinding()]
param(
    [int]$Port = 8900,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$Build,
    [switch]$Stop,
    [switch]$Restart,
    [switch]$Status,
    [switch]$NoOpen
)

$ErrorActionPreference = 'Stop'

$Repo    = Split-Path -Parent $PSScriptRoot
$Tfm     = 'net9.0'
$propsFile = Join-Path $Repo 'server\Directory.Build.props'
if (Test-Path $propsFile) {
    $tfmMatch = Select-String -Path $propsFile -Pattern '<TargetFramework>([^<]+)</TargetFramework>' | Select-Object -First 1
    if ($tfmMatch) { $Tfm = $tfmMatch.Matches[0].Groups[1].Value }
}
$BinDir  = Join-Path $Repo "server\ChatACP.WorkerServer\bin\$Configuration\$Tfm"
$Dll     = Join-Path $BinDir 'ChatACP.WorkerServer.dll'
$WsDir   = Join-Path $env:USERPROFILE '.chatacp\worker-server'
$Runtime = Join-Path $WsDir 'runtime.json'
$LogOut  = Join-Path $WsDir 'server.log'
$LogErr  = Join-Path $WsDir 'server.err.log'

function Read-Runtime {
    if (-not (Test-Path $Runtime)) { return $null }
    try { return Get-Content $Runtime -Raw | ConvertFrom-Json } catch { return $null }
}

function Test-ProcAlive([int]$ProcessId) {
    if ($ProcessId -le 0) { return $false }
    return [bool](Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)
}

function Test-Health([string]$BaseUrl) {
    if (-not $BaseUrl) { return $false }
    try {
        $r = Invoke-RestMethod -Uri "$BaseUrl/health" -TimeoutSec 2
        return ($r.ok -eq $true)
    } catch { return $false }
}

function Get-HealthyRuntime {
    $rt = Read-Runtime
    if ($null -eq $rt) { return $null }
    if (-not (Test-ProcAlive $rt.pid)) { return $null }
    if (-not (Test-Health $rt.url)) { return $null }
    return $rt
}

function Show-Info($rt) {
    $panel = "$($rt.url)/#token=$($rt.token)"
    Write-Host ""
    Write-Host "  server : $($rt.url)   (pid $($rt.pid))"
    Write-Host "  health : $(Test-Health $rt.url)"
    Write-Host "  panel  : $panel"
    Write-Host "  token  : $($rt.token)"
    Write-Host "  cli    : chatacp-worker-cli state   (reads runtime.json automatically)"
    Write-Host "  logs   : $LogOut"
    Write-Host ""
}

function Open-Panel($rt) {
    if ($NoOpen) { return }
    $panel = "$($rt.url)/#token=$($rt.token)"
    try { Start-Process $panel | Out-Null; Write-Host "panel opened in browser." }
    catch { Write-Host "open panel manually: $panel" }
}

# ── 构建辅助（P0-4：源码变更检测 + 编译 server/web + 同步 wwwroot）────────

function Ensure-NuGetEnv {
    # NuGet XPlatMachineWideSetting does Path.Combine(ProgramFiles, ...) and
    # throws ArgumentNullException when ProgramFiles* env vars are missing.
    $map = @{
        'ProgramFiles'    = 'C:\Program Files'
        'ProgramW6432'    = 'C:\Program Files'
        'ProgramFiles(x86)' = 'C:\Program Files (x86)'
    }
    foreach ($name in $map.Keys) {
        if ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($name))) {
            $envVal = $map[$name]
            if (Test-Path $envVal) {
                [Environment]::SetEnvironmentVariable($name, $envVal, 'Process')
                Write-Host "nuget env: set $name=$envVal (was empty)"
            }
        }
    }
}

function Get-NewestWriteTime([string]$Path) {
    if (-not (Test-Path $Path)) { return [DateTime]::MinValue }
    $item = Get-Item $Path
    if (-not $item.PSIsContainer) { return $item.LastWriteTime }
    $latest = Get-ChildItem $Path -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\(bin|obj|node_modules|dist|wwwroot)\\' } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($null -ne $latest) { return $latest.LastWriteTime }
    return $item.LastWriteTime
}

function Resolve-Npm {
    $cmd = Get-Command npm.cmd -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $cmd = Get-Command npm -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

function Test-WebDeps {
    $webDir = Join-Path $Repo 'server\web'
    $pkgFile = Join-Path $webDir 'package.json'
    $nmDir = Join-Path $webDir 'node_modules'
    if (-not (Test-Path $pkgFile)) { return $false }
    try { $pkg = Get-Content $pkgFile -Raw | ConvertFrom-Json } catch { return $false }
    $declared = @()
    if ($pkg.PSObject.Properties.Name -contains 'dependencies') {
        $declared += $pkg.dependencies.PSObject.Properties.Name
    }
    if ($pkg.PSObject.Properties.Name -contains 'devDependencies') {
        $declared += $pkg.devDependencies.PSObject.Properties.Name
    }
    if ($declared.Count -eq 0) { return $false }
    # every declared package must exist under node_modules (catches partial installs)
    foreach ($name in $declared) {
        if (-not (Test-Path (Join-Path $nmDir $name))) { return $false }
    }
    # also require the CLIs invoked by "npm run build"
    $binDir = Join-Path $nmDir '.bin'
    foreach ($cli in @('vue-tsc.cmd', 'vite.cmd')) {
        if (-not (Test-Path (Join-Path $binDir $cli))) { return $false }
    }
    return $true
}

function Ensure-WebDeps {
    if (Test-WebDeps) { return }
    $webDir = Join-Path $Repo 'server\web'
    $npm = Resolve-Npm
    if (-not $npm) {
        Write-Error 'npm not found in PATH. Install Node.js, then retry.'
        exit 1
    }
    Write-Host "web node_modules missing - installing dependencies ..."
    Push-Location $webDir
    try {
        $ok = $false
        for ($attempt = 1; $attempt -le 3; $attempt++) {
            & $npm install --no-audit --no-fund --registry https://registry.npmjs.org/
            if ($LASTEXITCODE -eq 0) { $ok = $true; break }
            Write-Host "npm install failed (attempt $attempt/3)."
            if ($attempt -lt 3) { Start-Sleep -Seconds 3 }
        }
        if (-not $ok) { Write-Error 'npm install failed'; exit 1 }
    } finally { Pop-Location }
    if (-not (Test-WebDeps)) {
        Write-Error 'web dependencies still missing after npm install (tsc/vite not found).'
        exit 1
    }
}

function Test-ServerNeedsBuild {
    if (-not (Test-Path $Dll)) { return $true }
    $latest = Get-ChildItem (Join-Path $Repo 'server') -Recurse -File -Include *.cs,*.csproj,*.props -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    $srcTime = if ($null -ne $latest) { $latest.LastWriteTime } else { [DateTime]::MinValue }
    return ($srcTime -gt (Get-Item $Dll).LastWriteTime)
}

function Test-WebNeedsBuild {
    $webDir = Join-Path $Repo 'server\web'
    $distIndex = Join-Path $webDir 'dist\index.html'
    if (-not (Test-Path $distIndex)) { return $true }
    $latestSrc = @(
        (Get-NewestWriteTime (Join-Path $webDir 'src')),
        (Get-NewestWriteTime (Join-Path $webDir 'index.html')),
        (Get-NewestWriteTime (Join-Path $webDir 'vite.config.ts')),
        (Get-NewestWriteTime (Join-Path $webDir 'tsconfig.json')),
        (Get-NewestWriteTime (Join-Path $webDir 'package.json'))
    ) | Sort-Object -Descending | Select-Object -First 1
    return ($latestSrc -gt (Get-Item $distIndex).LastWriteTime)
}

function Sync-WebToBin {
    $dist = Join-Path $Repo 'server\web\dist'
    $wwwroot = Join-Path $Repo 'server\ChatACP.WorkerServer\wwwroot'
    $binWwwroot = Join-Path $BinDir 'wwwroot'
    Write-Host "syncing web/dist -> wwwroot (+ bin\wwwroot) ..."
    New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
    Remove-Item (Join-Path $wwwroot 'assets\*') -Force -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $dist '*') $wwwroot -Recurse -Force
    if (Test-Path $binWwwroot) {
        Remove-Item (Join-Path $binWwwroot 'assets\*') -Force -ErrorAction SilentlyContinue
        Copy-Item (Join-Path $dist '*') $binWwwroot -Recurse -Force
    }
}

function Ensure-Build {
    Ensure-NuGetEnv
    $serverNeeds = if ($Build) { $true } else { Test-ServerNeedsBuild }
    $webNeeds = if ($Build) { $true } else { Test-WebNeedsBuild }

    if ($webNeeds) {
        Ensure-WebDeps
        $webDir = Join-Path $Repo 'server\web'
        $npm = Resolve-Npm
        Write-Host "web sources changed - building web UI ..."
        Push-Location $webDir
        try {
            & $npm run build
            if ($LASTEXITCODE -ne 0) { Write-Error 'web build failed'; exit 1 }
        } finally { Pop-Location }
        Sync-WebToBin
    }

    if ($serverNeeds) {
        $proj = Join-Path $Repo 'server\ChatACP.WorkerServer\ChatACP.WorkerServer.csproj'
        Write-Host "server sources changed - building $proj ($Configuration) ..."
        dotnet build $proj -c $Configuration --nologo -v q
        if ($LASTEXITCODE -ne 0) { Write-Error 'build failed'; exit 1 }
    }

    if (-not (Test-Path $Dll)) { Write-Error "server dll not found: $Dll"; exit 1 }
    if (-not (Test-Path (Join-Path $BinDir 'wwwroot\index.html'))) {
        Write-Host "note: bin\wwwroot\index.html missing - panel will show a placeholder."
        Write-Host "      build the web UI first:  cd server\web; npm install; npm run build"
    }
}

# ── -Status ──────────────────────────────────────────────────────────────
if ($Status) {
    $rt = Get-HealthyRuntime
    if ($null -eq $rt) {
        $stale = Read-Runtime
        if ($null -ne $stale) {
            Write-Host "not running (stale runtime.json: pid $($stale.pid) url $($stale.url))"
        } else {
            Write-Host "not running (no runtime.json)"
        }
        exit 1
    }
    Show-Info $rt
    exit 0
}

# ── -Stop / -Restart ─────────────────────────────────────────────────────
if ($Stop -or $Restart) {
    $rt = Read-Runtime
    if ($null -ne $rt -and (Test-ProcAlive $rt.pid)) {
        Write-Host "stopping server pid $($rt.pid) ..."
        try { Stop-Process -Id $rt.pid -Force -ErrorAction Stop } catch { Write-Host "stop failed: $_" }
        # wait until the single-instance lock is released (health dead)
        $deadline = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $deadline -and (Test-Health $rt.url)) { Start-Sleep -Milliseconds 300 }
        Write-Host "stopped."
    } else {
        Write-Host "no running instance."
    }
    if (-not $Restart) { exit 0 }
}

# ── start (skip if already healthy) ─────────────────────────────────────
$running = Get-HealthyRuntime
if ($null -ne $running) {
    Write-Host "already running."
    Show-Info $running
    Open-Panel $running
    exit 0
}

# ── 构建（P0-4：源码变更自动重编译 server + web + 同步 wwwroot）─────────
Ensure-Build

New-Item -ItemType Directory -Force -Path $WsDir | Out-Null
Write-Host "starting ChatACP.WorkerServer on port $Port ..."
# Allow net9.0 builds to start on a newer shared framework when 9.0 is absent.
if (-not $env:DOTNET_ROLL_FORWARD) { $env:DOTNET_ROLL_FORWARD = 'Major' }
$proc = Start-Process -FilePath 'dotnet' `
    -ArgumentList "`"$Dll`" --port $Port" `
    -WorkingDirectory $BinDir `
    -WindowStyle Hidden `
    -RedirectStandardOutput $LogOut `
    -RedirectStandardError $LogErr `
    -PassThru

# wait for /health (fresh start rewrites runtime.json with the final pid/port)
$deadline = (Get-Date).AddSeconds(60)
$rt = $null
while ((Get-Date) -lt $deadline) {
    if ($proc.HasExited) {
        Write-Host "server exited during startup (exit code $($proc.ExitCode)). last log lines:"
        if (Test-Path $LogErr) { Get-Content $LogErr -Tail 20 }
        if (Test-Path $LogOut) { Get-Content $LogOut -Tail 20 }
        exit 1
    }
    Start-Sleep -Milliseconds 500
    $rt = Get-HealthyRuntime
    if ($null -ne $rt) { break }
}

if ($null -eq $rt) {
    Write-Error "server did not become healthy within 60s. logs: $LogOut / $LogErr"
    exit 1
}

Write-Host "server is up."
Show-Info $rt
Open-Panel $rt
exit 0
