<#
一键 NativeAOT 编译脚本（与仓库根 build.ps1 的 IL 基线并列）。

用法：
    pwsh -File desktop\build-aot.ps1                      # 默认：Release / win-x64 / artifacts\win-x64-aot
    pwsh -File desktop\build-aot.ps1 -Configuration Debug
    pwsh -File desktop\build-aot.ps1 -Runtime win-arm64
    pwsh -File desktop\build-aot.ps1 -OutputDir D:\coax-aot
    pwsh -File desktop\build-aot.ps1 -Force               # 忽略未变判断，强制重发
    pwsh -File desktop\build-aot.ps1 -SkipMockAgent -SkipSpike  # 只发运行所需：Desktop + AcpHost
    pwsh -File desktop\build-aot.ps1 -Tests               # 发布通过后跑 server 单测
    pwsh -File desktop\build-aot.ps1 -Kill                # 无条件结束运行中的 Coax.Desktop / Coax.MockAgent / Coax.AcpHost
    pwsh -File desktop\build-aot.ps1 -NoKill              # 产物被占用时不结束实例，退出码 3

默认产物（run-aot.ps1 默认消费）：
    artifacts\win-x64-aot\Coax.Desktop.exe      原生 AOT、自包含、无 PDB
    artifacts\win-x64-aot\Coax.MockAgent.exe    AOT mock（--mock 零额度）
    artifacts\win-x64-aot\Coax.AcpHost.exe      AOT ACP 宿主（agent 进程隔离）
    artifacts\win-x64-aot-spike\Coax.Spike.exe  bench 用的无头场景运行器（默认发，-SkipSpike 可跳过）

退出码与 build.ps1 一致：0 成功（含跳过）；1 编译/单测/发布失败；2 缺少工程文件；3 产物被占用。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputDir = '',
    [int]$MaxSizeMB = 160,
    [switch]$SkipMockAgent,
    [switch]$SkipSpike,
    [switch]$Kill,
    [switch]$NoKill,
    [switch]$Force,
    [switch]$Tests,
    [switch]$Detailed
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
$out = if ($OutputDir) { $OutputDir } else { Join-Path $repo "artifacts\$Runtime-aot" }
$exe = Join-Path $out 'Coax.Desktop.exe'
$mockExe = Join-Path $out 'Coax.MockAgent.exe'
$hostExe = Join-Path $out 'Coax.AcpHost.exe'
$appNames = @('Coax.Desktop', 'Coax.MockAgent', 'Coax.AcpHost')
$publishScript = Join-Path $desktop 'publish-aot.ps1'
$testProject = Join-Path $repo 'server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj'

if (-not (Test-Path $publishScript)) { Write-Output "MISSING-PROJECT $publishScript"; exit 2 }

# ── 未变跳过：源码时间戳 + 形态标记 + 产物齐备 ─────────────────────────────
# 宿主恒为必需：MCP 的 HTTP 监听由它承载，缺了 agent 侧注入的端点全部连不上。
# -SkipMockAgent 只决定 mock 是否必需。
$needMock = -not $SkipMockAgent.IsPresent
$required = @($exe, $hostExe)
if ($needMock) { $required += $mockExe }
$missing = @($required | Where-Object { -not (Test-Path -LiteralPath $_) })
$formPath = Join-Path $repo "artifacts\.publish-form-$Runtime-aot.txt"
$haveForm = if (Test-Path -LiteralPath $formPath) { (Get-Content -LiteralPath $formPath -Raw).Trim() } else { '' }

$newest = $null
if ($missing.Count -eq 0 -and -not $Force.IsPresent) {
    $roots = @((Join-Path $repo 'desktop'), (Join-Path $repo 'server\ChatACP.WorkerServer.Core'))
    $newest = Get-ChildItem $roots -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.cs', '.axaml', '.csproj', '.props', '.targets', '.ps1' -and $_.FullName -notmatch '\\(bin|obj)[^\\]*\\' } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    $stamp = (Get-Item -LiteralPath $exe).LastWriteTimeUtc
    if ($newest -and $newest.LastWriteTimeUtc -gt $stamp) { $missing += "stale:$($newest.FullName)" }
    if ($haveForm -ne 'aot') { $missing += "form:$haveForm" }
}
$skipBuild = ($missing.Count -eq 0) -and (-not $Force.IsPresent)

if (-not $skipBuild) {
    # 运行中的实例会锁住输出目录：默认结束本次启动的三个进程，等句柄释放。
    if (Test-Path -LiteralPath $out) {
        $locked = @(Get-ChildItem -LiteralPath $out -File -Filter *.exe -ErrorAction SilentlyContinue |
            Where-Object {
                try {
                    $h = [IO.File]::Open($_.FullName, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                    $h.Dispose(); $false
                }
                catch [System.UnauthorizedAccessException] { $false }
                catch { $true }
            })
        if (-not $Kill.IsPresent -and -not $NoKill.IsPresent -and $locked.Count -eq 0) {
            # exe 未被锁时也可能有实例在跑（只读映射）：按镜像路径结束，避免发布清理失败。
            $locked = @(Get-Process -Name $appNames -ErrorAction SilentlyContinue | ForEach-Object {
                    try { if ($_.Path -and $_.Path.StartsWith($out, [StringComparison]::OrdinalIgnoreCase)) { $_ } } catch { }
                })
        }
        if ($NoKill.IsPresent -and $locked.Count -gt 0) {
            Write-Output ("BUILD-BLOCKED locked={0}（-NoKill：不自动结束实例）" -f $locked.Count)
            exit 3
        }
        foreach ($proc in @(Get-Process -Name $appNames -ErrorAction SilentlyContinue)) {
            try {
                if ($Kill.IsPresent -or ($proc.Path -and $proc.Path.StartsWith($out, [StringComparison]::OrdinalIgnoreCase))) {
                    Stop-Process -Id $proc.Id -Force -ErrorAction Stop
                    Write-Output "STOPPED pid=$($proc.Id) name=$($proc.ProcessName)"
                }
            }
            catch { }
        }
        # 等本次输出目录里的实例退干净：进程退出后才释放 exe 的映射。
        for ($i = 0; $i -lt 40; $i++) {
            $running = @(Get-Process -Name $appNames -ErrorAction SilentlyContinue | Where-Object {
                    try { $_.Path -and $_.Path.StartsWith($out, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
                })
            if ($running.Count -eq 0) { break }
            Start-Sleep -Milliseconds 250
        }
        # 提权实例的 Path 读不到，上面的匹配会漏掉它们；exe 仍被映射时给一条可执行的提示，
        # 否则发布清理会以一串 Access denied 失败。
        if (Test-Path -LiteralPath $exe) {
            try {
                $h = [IO.File]::Open($exe, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                $h.Dispose()
            }
            catch {
                Write-Output "BUILD-BLOCKED $exe 仍被占用（多为提权实例留下的进程）"
                Write-Output "提示：请先手动关闭正在运行的 Coax 窗口（含提权实例）后再试"
                exit 3
            }
        }
    }
}

$verbosity = if ($Detailed) { 'n' } else { 'm' }
$started = Get-Date

if ($skipBuild) {
    Write-Output ("SKIP unchanged runtime={0} output={1}" -f $Runtime, $out)
}
else {
    Write-Output "PUBLISH AOT $Configuration $Runtime -> $out"
    $publishParams = @{
        Configuration  = $Configuration
        Runtime        = $Runtime
        OutputDir      = $out
        MaxSizeMB      = $MaxSizeMB
        SkipMockAgent  = $SkipMockAgent.IsPresent
        SkipSpike      = $SkipSpike.IsPresent
    }
    & $publishScript @publishParams
    if ($LASTEXITCODE -ne 0) { Write-Output "PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
}

foreach ($path in $required) {
    if (Test-Path -LiteralPath $path) {
        $item = Get-Item -LiteralPath $path
        Write-Output ("OUT {0}  {1:N1} MB  {2:HH:mm:ss}" -f $path, ($item.Length / 1MB), $item.LastWriteTime)
    }
    else {
        Write-Output "OUT-MISSING $path"
    }
}
Write-Output ("ELAPSED {0:N1}s" -f ((Get-Date) - $started).TotalSeconds)

if ($Tests) {
    if (-not (Test-Path $testProject)) { Write-Output "MISSING-PROJECT $testProject"; exit 2 }
    dotnet test $testProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
    if ($LASTEXITCODE -ne 0) { Write-Output "TEST-FAILED exit=$LASTEXITCODE"; exit 1 }
    Write-Output 'TESTS-OK'
}

exit 0
