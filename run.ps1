<#
一键启动脚本（仓库根目录直接运行）。

用法：
    pwsh -File run.ps1                                  # 零额度：--mock + 工作目录=<仓库根>（默认 Release）
    pwsh -File run.ps1 -Configuration Debug             # 用 Debug 产物
    pwsh -File run.ps1 -Live                            # 实发 agent（消耗额度）
    pwsh -File run.ps1 -Live -Agent <id>                # 用 ~/.chatacp/agents.json 里的预设
    pwsh -File run.ps1 -AgentPath <exe>                 # 指定 agent 可执行文件（实发）
    pwsh -File run.ps1 -Cwd D:\some\project             # 指定工作目录
    pwsh -File run.ps1 -AutoRun "你好"                  # 启动后自动发一轮
    pwsh -File run.ps1 -Shot $env:TEMP\coax-shot -ShotWait 30 -ShotExit -Wait
    pwsh -File run.ps1 -NoBuild                         # 跳过自动编译

源码（desktop/、server/ChatACP.WorkerServer.Core/ 下的 .cs/.axaml）比产物新时会自动调用 build.ps1。
默认后台启动并打印 STARTED pid=…；加 -Wait 则前台等待，脚本退出码即应用退出码。
取证运行（-Shot）把 stdout/stderr 收进 <Shot>\out.txt、<Shot>\err.txt；判据为 exit=0、36 张 PNG、err.txt 0 字节。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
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
    [switch]$NoBuild,
    [switch]$Wait
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $repo "desktop\Coax.Desktop\bin\$Configuration\net9.0\Coax.Desktop.exe"
$mockExe = Join-Path $repo "desktop\Coax.MockAgent\bin\$Configuration\net9.0\Coax.MockAgent.exe"

# --agent-path 优先于 --mock（见 Program.cs），因此显式给了 agent 就不再挂 mock。
$useMock = (-not $Live) -and (-not $AgentPath)

$shotFull = $null
if ($Shot) {
    New-Item -ItemType Directory -Force -Path $Shot | Out-Null
    $shotFull = (Resolve-Path -LiteralPath $Shot).Path
    # 取证运行使用独立 CHATACP_HOME：agents.json / 置顶 / auto-continue 等写入都落在证据目录，
    # 不改用户的 ~/.chatacp（B3 需要在隔离 home 里真实选中预设）。
    $env:CHATACP_HOME = Join-Path $shotFull 'home'
    New-Item -ItemType Directory -Force -Path $env:CHATACP_HOME | Out-Null
}

# --mock 依赖 Coax.MockAgent.exe：桌面工程并未引用它，靠整个解决方案一起编出来。
$needBuild = (-not (Test-Path $exe)) -or ($useMock -and -not (Test-Path $mockExe))
if ((-not $needBuild) -and (-not $NoBuild)) {
    # 以 Coax.Desktop.dll 为准：增量编译会重写 dll，但不会重写 apphost exe。
    $stamp = Get-Item $exe, (Join-Path $repo "desktop\Coax.Desktop\bin\$Configuration\net9.0\Coax.Desktop.dll") -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    $roots = @((Join-Path $repo 'desktop'), (Join-Path $repo 'server\ChatACP.WorkerServer.Core'))
    $newest = Get-ChildItem $roots -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.cs', '.axaml' -and $_.FullName -notmatch '\\(bin|obj|bin-zombie-locked)\\' } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if ($newest -and $stamp -and $newest.LastWriteTimeUtc -gt $stamp.LastWriteTimeUtc) {
        Write-Output "STALE $($newest.FullName)"
        $needBuild = $true
    }
}
if ($needBuild -and (-not $NoBuild)) {
    & (Join-Path $repo 'build.ps1') -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) { Write-Output "RUN-BUILD-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
}
if (-not (Test-Path $exe)) { Write-Output "MISSING-EXE $exe  （先跑 pwsh -File build.ps1）"; exit 2 }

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

Write-Output ("MODE {0}  {1}" -f $(if ($useMock) { 'mock（零额度）' } else { 'live（实发 agent）' }), $exe)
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
            Write-Output "SHOT-CHECK-FAILED 判据为 exit=0、36 张 PNG、err.txt 0 字节"
        }
    }
    exit $proc.ExitCode
}

$proc = Start-Process @launch
Write-Output "STARTED pid=$($proc.Id)"
exit 0
