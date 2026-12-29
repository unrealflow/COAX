<#
NativeAOT 一键启动脚本（与仓库根 run.ps1 的 IL 基线并列）。

用法：
    pwsh -File desktop\run-aot.ps1                      # 启动 AOT 包（artifacts\win-x64-aot）+ --mock（零额度）
    pwsh -File desktop\run-aot.ps1 -Live                # 实发 agent（消耗额度）
    pwsh -File desktop\run-aot.ps1 -Runtime win-arm64
    pwsh -File desktop\run-aot.ps1 -OutputDir D:\coax-aot
    pwsh -File desktop\run-aot.ps1 -Cwd D:\some\project
    pwsh -File desktop\run-aot.ps1 -AutoRun "你好"
    pwsh -File desktop\run-aot.ps1 -Shot $env:TEMP\coax-aot-shot -ShotWait 30 -ShotExit -Wait
    pwsh -File desktop\run-aot.ps1 -NoBuild             # 跳过自动 AOT 发布
    pwsh -File desktop\run-aot.ps1 -Live -StageDir D:\coax-aot-stage  # 从中间目录取最新包
    pwsh -File desktop\run-aot.ps1 -Live -NoStage       # 不读中间目录，按启动目录自身判断
    pwsh -File desktop\run-aot.ps1 -NoElevate           # 包被提权实例锁住时不弹 UAC（默认会申请提权清理）
    pwsh -File desktop\run-aot.ps1 -Live -WithSpike     # 实发，并连带发 Spike 无头运行器

默认使用 `artifacts\win-x64-aot\Coax.Desktop.exe`（原生 AOT、无 PDB）。包体缺失、源码比包体新、
或形态标记不是 aot 时自动调用 desktop\build-aot.ps1 重新发布。普通权限清理后仍被占用时，
默认申请管理员权限（UAC）结束残留进程；无人值守场景加 -NoElevate 关闭。
`Coax.AcpHost.exe`、`Coax.SuperAgent.exe` 与 `Coax.MailService.exe` 是启动必需件：缺失时先触发重发，
重发后仍缺失即退出 2
（Super agent 只走独立进程，桌面进程不含进程内模型客户端）。
中间目录默认 `artifacts\<Runtime>-aot-stage`：agent 用 desktop\build-aot-stage.ps1 校验发布后，
启动目录缺失 / 过期或 stage 比启动目录新时，build-aot.ps1 只把 stage 复制到启动目录，不再重编；
`-NoStage` 关闭该行为，`-StageDir` 指定其它目录。
自动发布只编本次运行消费的产物：Desktop / AcpHost / SuperAgent / MailService 恒发，MockAgent 仅 `--mock` 时发，
Coax.Spike（bench 用的场景运行器）仅在 `-WithSpike` 时发。
内存记录（memory-yyyyMMdd.log）默认 10 分钟一条；调用方显式给 COAX_MEM_LOG_INTERVAL_MS 时按调用方。
默认后台启动并打印 STARTED pid=…；加 -Wait 则前台等待，脚本退出码即应用退出码。
取证运行（-Shot）把 stdout/stderr 收进 <Shot>\out.txt、<Shot>\err.txt。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputDir = '',
    [switch]$Live,
    [string]$Agent,
    [string]$AgentPath,
    [string]$Cwd,
    [string]$AutoRun,
    [string]$Wire,
    [string]$Attach,
    [int]$AutoElicit = 0,
    [int]$ExitAfter = 0,
    [string]$Shot,
    [int]$ShotWait = 0,
    [switch]$ShotExit,
    [switch]$Quiet,
    [switch]$NoBuild,
    [switch]$NoElevate,
    [switch]$ForceBuild,
    [switch]$WithSpike,
    [string]$StageDir = '',
    [switch]$NoStage,
    [switch]$Wait
)

$ErrorActionPreference = 'Stop'
# 内存记录改为 10 分钟一条：一小时太稀疏，排查峰值 / 分配 churn / 压缩时看不出区间。
# 显式设置 COAX_MEM_LOG_INTERVAL_MS 时以调用方为准。
if ([string]::IsNullOrWhiteSpace($env:COAX_MEM_LOG_INTERVAL_MS)) {
    $env:COAX_MEM_LOG_INTERVAL_MS = '600000'
}
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
$out = if ($OutputDir) { $OutputDir } else { Join-Path $repo "artifacts\$Runtime-aot" }
$exe = Join-Path $out 'Coax.Desktop.exe'
$mockExe = Join-Path $out 'Coax.MockAgent.exe'
$hostExe = Join-Path $out 'Coax.AcpHost.exe'
$superExe = Join-Path $out 'Coax.SuperAgent.exe'
$mailExe = Join-Path $out 'Coax.MailService.exe'
$formTagPath = Join-Path $repo "artifacts\.publish-form-$Runtime-aot.txt"

# 中间目录：agent 的 AOT 校验产物落这里，启动目录只复制不重编。
$stage = if ($NoStage.IsPresent) { '' }
    elseif ($StageDir) { $StageDir }
    else { Join-Path $repo "artifacts\$Runtime-aot-stage" }
if ($stage) {
    $trailing = [char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $stage = [IO.Path]::GetFullPath($stage).TrimEnd($trailing)
    $outFull = [IO.Path]::GetFullPath($out).TrimEnd($trailing)
    if ([string]::Equals($stage, $outFull, [StringComparison]::OrdinalIgnoreCase)) { $stage = '' }
}

# --agent-path 优先于 --mock（见 Program.cs）；显式给了 agent 就不再挂 mock。
$useMock = (-not $Live) -and (-not $AgentPath)

$shotFull = $null
if ($Shot) {
    New-Item -ItemType Directory -Force -Path $Shot | Out-Null
    $shotFull = (Resolve-Path -LiteralPath $Shot).Path
    $env:CHATACP_HOME = Join-Path $shotFull 'home'
    New-Item -ItemType Directory -Force -Path $env:CHATACP_HOME | Out-Null
}

$needBuild = (-not (Test-Path $exe)) -or (-not (Test-Path $hostExe)) -or (-not (Test-Path $superExe)) -or
    (-not (Test-Path $mailExe)) -or
    ($useMock -and -not (Test-Path $mockExe)) -or $ForceBuild.IsPresent
# stage 比启动目录新时也要走 build-aot：它会把 stage 复制过来，不重编。
if ((-not $needBuild) -and $stage) {
    $stageExe = Join-Path $stage 'Coax.Desktop.exe'
    if (Test-Path -LiteralPath $stageExe) {
        $stageStamp = (Get-Item -LiteralPath $stageExe).LastWriteTimeUtc
        if ($stageStamp -gt (Get-Item -LiteralPath $exe).LastWriteTimeUtc) { $needBuild = $true }
    }
}
if ((-not $needBuild) -and (-not $NoBuild)) {
    $haveForm = if (Test-Path -LiteralPath $formTagPath) { (Get-Content -LiteralPath $formTagPath -Raw).Trim() } else { '' }
    if ($haveForm -ne 'aot') {
        Write-Output ("FORM-MISMATCH want=aot have={0}" -f $(if ($haveForm) { $haveForm } else { '(none)' }))
        $needBuild = $true
    }
}
if ((-not $needBuild) -and (-not $NoBuild)) {
    $stamp = (Get-Item -LiteralPath $exe).LastWriteTimeUtc
    $roots = @((Join-Path $repo 'desktop'), (Join-Path $repo 'server\ChatACP.WorkerServer.Core'))
    $newest = Get-ChildItem $roots -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.cs', '.axaml', '.csproj', '.props', '.targets' -and $_.FullName -notmatch '\\(bin|obj)[^\\]*\\' } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if ($newest -and $newest.LastWriteTimeUtc -gt $stamp) {
        Write-Output "STALE $($newest.FullName)"
        $needBuild = $true
    }
}
if ($needBuild -and (-not $NoBuild)) {
    $buildParams = @{
        Configuration = $Configuration
        Runtime       = $Runtime
        OutputDir     = $out
        SkipMockAgent = -not $useMock
        SkipSpike     = -not $WithSpike.IsPresent
        Elevate       = -not $NoElevate.IsPresent
    }
    if ($stage) { $buildParams.StageDir = $stage }
    & (Join-Path $desktop 'build-aot.ps1') @buildParams
    if ($LASTEXITCODE -ne 0) { Write-Output "RUN-BUILD-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
}
if (-not (Test-Path $exe)) {
    Write-Output "MISSING-EXE $exe  （先跑 pwsh -File desktop\build-aot.ps1）"
    exit 2
}
if ($useMock -and -not (Test-Path $mockExe)) {
    Write-Output "MISSING-MOCK $mockExe  （AOT 包需要同目录的 Coax.MockAgent.exe）"
    exit 2
}
if (-not (Test-Path $hostExe)) {
    Write-Output "MISSING-HOST $hostExe  （AOT 包需要同目录的 Coax.AcpHost.exe）"
    exit 2
}
if (-not (Test-Path $superExe) -or (Get-Item -LiteralPath $superExe).Length -le 0) {
    Write-Output "MISSING-SUPERAGENT $superExe  （AOT 包需要同目录的 Coax.SuperAgent.exe；用 desktop\publish-aot.ps1 重发）"
    exit 2
}
if (-not (Test-Path $mailExe) -or (Get-Item -LiteralPath $mailExe).Length -le 0) {
    Write-Output "MISSING-MAILSERVICE $mailExe  （AOT 包需要同目录的 Coax.MailService.exe；用 desktop\publish-aot.ps1 重发）"
    exit 2
}

# Start-Process 把 -ArgumentList 直接拼成命令行，含空格/引号的值要按 MSVCRT 规则自行转义。
function Quote-Arg([string]$Value) {
    if ($Value -notmatch '[\s"]') { return $Value }
    $escaped = $Value -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

$workDir = if ($Cwd) { $Cwd } else { $repo }
$tokens = New-Object System.Collections.Generic.List[string]
if ($useMock) { $tokens.Add('--mock') }
if ($AgentPath) { $tokens.Add('--agent-path'); $tokens.Add((Quote-Arg $AgentPath)) }
if ($Agent) { $tokens.Add('--agent'); $tokens.Add((Quote-Arg $Agent)) }
$tokens.Add('--cwd'); $tokens.Add((Quote-Arg $workDir))
if ($AutoRun) { $tokens.Add('--autorun'); $tokens.Add((Quote-Arg $AutoRun)) }
if ($Wire) { $tokens.Add('--wire'); $tokens.Add((Quote-Arg $Wire)) }
if ($Attach) { $tokens.Add('--attach'); $tokens.Add((Quote-Arg $Attach)) }
if ($AutoElicit -gt 0) { $tokens.Add('--auto-elicit'); $tokens.Add("$AutoElicit") }
if ($ExitAfter -gt 0) { $tokens.Add('--exit-after'); $tokens.Add("$ExitAfter") }
if ($shotFull) {
    $tokens.Add('--shot'); $tokens.Add((Quote-Arg $shotFull))
    if ($ShotWait -gt 0) { $tokens.Add('--shot-wait'); $tokens.Add("$ShotWait") }
}
if ($ShotExit) { $tokens.Add('--shot-exit') }
if ($Quiet -and $shotFull) { $tokens.Add('--shot-quiet') }
$argLine = $tokens -join ' '

$launch = @{
    FilePath         = $exe
    WorkingDirectory = $workDir
    ArgumentList     = $argLine
    PassThru         = $true
}
if ($shotFull) {
    $launch.RedirectStandardOutput = Join-Path $shotFull 'out.txt'
    $launch.RedirectStandardError = Join-Path $shotFull 'err.txt'
}

Write-Output ("MODE {0}  aot  {1}" -f $(if ($useMock) { 'mock（零额度）' } else { 'live（实发 agent）' }), $exe)
Write-Output "ARGS $argLine"

if ($Wait) {
    $proc = Start-Process @launch -Wait
    Write-Output "EXIT $($proc.ExitCode)"
    if ($shotFull) {
        $png = @(Get-ChildItem $shotFull -File -Filter *.png -ErrorAction SilentlyContinue).Count
        $errPath = Join-Path $shotFull 'err.txt'
        $errBytes = if (Test-Path $errPath) { (Get-Item $errPath).Length } else { -1 }
        Write-Output ("SHOT {0}  png={1}  err-bytes={2}" -f $shotFull, $png, $errBytes)
        if ($proc.ExitCode -ne 0 -or $errBytes -gt 0) {
            Write-Output "SHOT-CHECK-FAILED 判据为 exit=0、PNG 齐备、err.txt 0 字节"
        }
    }
    exit $proc.ExitCode
}

$proc = Start-Process @launch
Write-Output "STARTED pid=$($proc.Id)"
exit 0
