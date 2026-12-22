<#
一键启动脚本（仓库根目录直接运行）。

用法：
    pwsh -File run.ps1                                  # 默认：启动合规包（artifacts\win-x64，纯 IL）+ --mock（零额度）
    pwsh -File run.ps1 -Live                            # 实发 agent（消耗额度）
    pwsh -File run.ps1 -Live -NoLeader                  # 实发并禁共享 leader（验证独立宿主通道）
    pwsh -File run.ps1 -Live -Agent <id>                # 用 ~/.chatacp/agents.json 里的预设
    pwsh -File run.ps1 -AgentPath <exe>                 # 指定 agent 可执行文件（实发）
    pwsh -File run.ps1 -Dev                             # 用开发编译产物（bin\<cfg>\<tfm>），保留 PDB、免解压
    pwsh -File run.ps1 -Dev -Configuration Debug         # 用 Debug 产物（自动按开发模式）
    pwsh -File run.ps1 -Cwd D:\some\project             # 指定工作目录
    pwsh -File run.ps1 -AutoRun "你好"                  # 启动后自动发一轮
    pwsh -File run.ps1 -LoadSession <id> -Shot $env:TEMP\coax-load -ShotExit -Quiet -Wait   # 回放历史会话取证
    pwsh -File run.ps1 -Shot $env:TEMP\coax-shot -ShotWait 30 -ShotExit -Wait
    pwsh -File run.ps1 -Shot $env:TEMP\coax-shot -ShotExit -Quiet -Wait   # 静默取证：不弹窗、不抢鼠标
    取证链路（--shot / --shot-exit / --shot-timeline / --shot-quiet）只在探针构建（COAX_PROBE）内：
    -Shot 会自动以 -Probe 构建探针产物（未显式给 -OutDir 时落到 artifacts\probe\bin）；
    -NoBuild 或显式 -OutDir 时必须已经是探针构建，否则启动前以退出码 2 快速失败（SHOT-NEEDS-PROBE）。
    pwsh -File run.ps1 -NoBuild                         # 跳过自动发布/编译
    pwsh -File run.ps1 -Dev -OutDir <dir>                # 跑影子产物（build.ps1 -OutDir 编出来的那份）
    pwsh -File run.ps1 -Live -StageDir <dir>             # 从中间目录（默认 artifacts\win-x64-stage）复制最新包到发布区
    pwsh -File run.ps1 -Live -NoStage                    # 不读中间目录，按发布区自身判断

默认使用 `artifacts\win-x64\Coax.Desktop.exe`（无 PDB、纯 IL 的合规包）；源码比包体新、或包体形态
不是 IL（例如手工放了别的产物）时会自动调用 build.ps1 重新发布。
默认后台启动并打印 STARTED pid=…；加 -Wait 则前台等待，脚本退出码即应用退出码。
取证运行（-Shot）把 stdout/stderr 收进 <Shot>\out.txt、<Shot>\err.txt；判据为 exit=0、err.txt 0 字节，png 张数随构建与场景打印（不参与失败判定）。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Dev,
    [switch]$Live,
    [string]$Agent,
    [string]$AgentPath,
    [string]$Cwd,
    [string]$AutoRun,
    [string]$Wire,
    [string]$Attach,
    [string]$LoadSession,
    [string]$GrokHome,
    [int]$AutoElicit = 0,
    [int]$ExitAfter = 0,
    [string]$Shot,
    [int]$ShotWait = 0,
    [switch]$ShotExit,
    [switch]$Quiet,
    [switch]$NoBuild,
    [switch]$NoLeader,
    [switch]$Wait,
    [switch]$NoStage,
    [string]$StageDir = '',
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
# U-01：取证链路只编进探针构建（COAX_PROBE）。-Shot / -ShotExit 未显式给 -OutDir 时默认落到探针影子目录，
# 既不覆盖 bin / 合规包，也避免把非探针产物当作取证产物复用。
$needsProbe = [bool]$Shot -or $ShotExit.IsPresent
if ($needsProbe -and (-not $OutDir) -and (-not $NoBuild)) {
    $OutDir = Join-Path $repo 'artifacts\probe\bin'
}
$isDev = $Dev.IsPresent -or $Configuration -eq 'Debug' -or $OutDir
$tfm = 'net10.0'
$pkgExe = Join-Path $repo 'artifacts\win-x64\Coax.Desktop.exe'
$devExe = Join-Path $repo "desktop\Coax.Desktop\bin\$Configuration\$tfm\Coax.Desktop.exe"
$shadowExe = if ($OutDir) { Join-Path ([IO.Path]::GetFullPath($OutDir)) 'Coax.Desktop.exe' } else { $null }
$exe = if ($shadowExe) { $shadowExe } elseif ($isDev) { $devExe } else { $pkgExe }
# 探针构建检测：ProbeBuildMarker 只在 -Probe（COAX_PROBE）构建里编译，旧版 / 生产产物不含它（U-01）。
# 判定读取同目录 Coax.Desktop.dll；AOT / 单文件产物无同目录 dll 时视为非探针（当前无探针版 AOT 产物，只会触发强制重编）。
function Test-ProbeBinary([string]$ExePath) {
    $assembly = [IO.Path]::ChangeExtension($ExePath, '.dll')
    if (-not (Test-Path -LiteralPath $assembly)) { return $false }
    $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($assembly))
    return $text.Contains('ProbeBuildMarker')
}
$mockExe = Join-Path $repo "desktop\Coax.MockAgent\bin\Release\$tfm\Coax.MockAgent.exe"
# publish.ps1 写的发布形态标记：默认纯 IL，与标记不符就重发（-NoBuild 时跳过）。
$formTagPath = Join-Path $repo 'artifacts\.publish-form-win-x64.txt'

# 中间目录（合规包 IL）：agent 先跑 build.ps1 -Stage 发到这里，run.ps1 只把更新且新鲜的包复制到
# artifacts\win-x64 再启动；与 desktop\run-aot.ps1 的 stage 流程一致。-Dev / 探针影子产物不参与。
$stage = ''
if ((-not $NoStage.IsPresent) -and (-not $isDev) -and (-not $needsProbe)) {
    $stageRaw = if ($StageDir) { $StageDir } else { Join-Path $repo 'artifacts\win-x64-stage' }
    $stage = [IO.Path]::GetFullPath($stageRaw).TrimEnd([char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar))
    $pkgFull = [IO.Path]::GetFullPath((Split-Path -Parent $pkgExe)).TrimEnd([char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar))
    if ([string]::Equals($stage, $pkgFull, [StringComparison]::OrdinalIgnoreCase)) { $stage = '' }
}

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

# 默认走合规包：包体或 --mock 依赖缺失、源码比包体新时重新发布；-Dev 只比开发产物。
$needBuild = (-not (Test-Path $exe)) -or ($useMock -and -not (Test-Path $mockExe))
# -Shot / -ShotExit 需要探针产物：产物存在但不是探针构建时强制重编（-NoBuild 由启动前检查快速失败）。
if ($needsProbe -and (-not $needBuild) -and (-not (Test-ProbeBinary $exe))) { $needBuild = $true }
# stage 比发布区新时要走 build.ps1：它会判断 stage 是否新鲜并只复制到发布区，不重发。
if ((-not $needBuild) -and $stage) {
    $stageExe = Join-Path $stage 'Coax.Desktop.exe'
    if (Test-Path -LiteralPath $stageExe) {
        $stageStamp = (Get-Item -LiteralPath $stageExe).LastWriteTimeUtc
        if ($stageStamp -gt (Get-Item -LiteralPath $exe).LastWriteTimeUtc) { $needBuild = $true }
    }
}
if ((-not $needBuild) -and (-not $isDev) -and (-not $NoBuild)) {
    $wantForm = 'il'
    $haveForm = if (Test-Path -LiteralPath $formTagPath) { (Get-Content -LiteralPath $formTagPath -Raw).Trim() } else { '' }
    if ($haveForm -ne $wantForm) {
        Write-Output ("FORM-MISMATCH want={0} have={1}" -f $wantForm, $(if ($haveForm) { $haveForm } else { '(none)' }))
        $needBuild = $true
    }
}
if ((-not $needBuild) -and (-not $NoBuild)) {
    # 增量编译会重写 dll，但不会重写 apphost exe；取两者里最新的那个当时间基线。
    $stampCandidates = @($exe)
    if ($shadowExe) { $stampCandidates += Join-Path (Split-Path $shadowExe -Parent) 'Coax.Desktop.dll' }
    elseif ($isDev) { $stampCandidates += Join-Path $repo "desktop\Coax.Desktop\bin\$Configuration\$tfm\Coax.Desktop.dll" }
    $stamp = Get-Item $stampCandidates -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    $roots = @((Join-Path $repo 'desktop'), (Join-Path $repo 'server\ChatACP.WorkerServer.Core'))
    $newest = Get-ChildItem $roots -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.cs', '.axaml', '.config', '.nupkg' -and $_.FullName -notmatch '\\(bin|obj|bin-zombie-locked)\\' } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    # 根 NuGet.config 与本地 Avalonia 补丁包同样决定产物是否已打补丁，时间基线要算上它们。
    foreach ($extra in @((Join-Path $repo 'NuGet.config'))) {
        $item = Get-Item -LiteralPath $extra -ErrorAction SilentlyContinue
        if ($item -and (-not $newest -or $item.LastWriteTimeUtc -gt $newest.LastWriteTimeUtc)) { $newest = $item }
    }
    if ($newest -and $stamp -and $newest.LastWriteTimeUtc -gt $stamp.LastWriteTimeUtc) {
        Write-Output "STALE $($newest.FullName)"
        $needBuild = $true
    }
}
if ($needBuild -and (-not $NoBuild)) {
    # 哈希表 splat：数组 splat 在脚本调用里会被拼成单个字符串，-Dev 会被当成 -Configuration 的值。
    $buildArgs = @{ Configuration = $(if ($isDev) { $Configuration } else { 'Release' }) }
    if ($isDev) { $buildArgs.Dev = $true }
    if ($needsProbe) { $buildArgs.Probe = $true }
    if ($shadowExe) { $buildArgs.OutDir = $OutDir; $buildArgs.Fast = $true }
    if ($stage -and (-not $isDev)) { $buildArgs.StageDir = $stage }
    & (Join-Path $repo 'build.ps1') @buildArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "RUN-BUILD-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
}
if (-not (Test-Path $exe)) {
    Write-Output "MISSING-EXE $exe  （先跑 pwsh -File build.ps1；或加 -Dev 用开发产物）"
    exit 2
}
if ($needsProbe -and (-not (Test-ProbeBinary $exe))) {
    Write-Output "SHOT-NEEDS-PROBE  $exe 不是探针构建（未定义 COAX_PROBE）：去掉 -NoBuild 让脚本自动构建，或先跑 build.ps1 -Dev -Fast -Probe -OutDir artifacts\probe\bin 并用 -OutDir 指向它（或改用 probe.ps1 shot <场景>）"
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
if ($LoadSession) { $tokens.Add('--load-session'); $tokens.Add((Quote-Arg $LoadSession)) }
if ($GrokHome) { $tokens.Add('--grok-home'); $tokens.Add((Quote-Arg $GrokHome)) }
if ($AutoElicit -gt 0) { $tokens.Add('--auto-elicit'); $tokens.Add("$AutoElicit") }
if ($ExitAfter -gt 0) { $tokens.Add('--exit-after'); $tokens.Add("$ExitAfter") }
if ($NoLeader) { $tokens.Add('--no-leader') }
if ($shotFull) {
    $tokens.Add('--shot'); $tokens.Add((Quote-Arg $shotFull))
    if ($ShotWait -gt 0) { $tokens.Add('--shot-wait'); $tokens.Add("$ShotWait") }
}
if ($ShotExit) { $tokens.Add('--shot-exit') }
# 静默取证只在有 --shot 时有意义：窗口停放屏外、不进任务栏、不抢焦点、不注入鼠标。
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

Write-Output ("MODE {0}  {1}  {2}" -f $(if ($useMock) { 'mock（零额度）' } else { 'live（实发 agent）' }),
    $(if ($isDev) { 'dev' } else { 'package' }), $exe)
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
            Write-Output "SHOT-CHECK-FAILED 判据为 exit=0、err.txt 0 字节（png 仅打印）"
        }
    }
    exit $proc.ExitCode
}

$proc = Start-Process @launch
Write-Output "STARTED pid=$($proc.Id)"
exit 0
