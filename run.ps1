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
    pwsh -File run.ps1 -Live -NoStage                    # 不读中间目录，解锁最终目录后直接发布

默认使用 `artifacts\win-x64\Coax.Desktop.exe`（无 PDB、纯 IL 的合规包）。启动前先看中间目录
`artifacts\win-x64-stage` 与最终目录：按包内 `.coax-package.json` 逐文件校验大小/SHA256、检查必需的
Desktop / AcpHost / AgentHost / MailService / MockAgent 与运行时文件、检查 Coax.Desktop.dll 的编译 XAML 标记，
并按清单参数对当前源码重算指纹确认不是旧版本。stage 无效/过期/缺 MockAgent 时调用 build.ps1（它只发 stage，
且对损坏的 stage 做干净重编）；最终目录无效或清单与 stage 不一致时解锁最终目录并复制（STAGE-COPY），复制后再校验。
stage 与最终目录都通过校验才启动。`-NoBuild` 仍校验最终目录，无效打印 LAUNCH-INVALID 并退出 2，不启动。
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
    [string]$Ssh,
    [int]$SshPort = 0,
    [string]$SshIdentity,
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
$desktop = Join-Path $repo 'desktop'
# Windows PowerShell 5.1 缺 .NET Core API：改用 pwsh 7 重新执行本脚本（退出码透传）。
if ($PSVersionTable.PSVersion.Major -lt 7) {
    . (Join-Path $repo 'scripts\build\pwsh7-guard.ps1') -ScriptPath $PSCommandPath -BoundParameters $PSBoundParameters -UnboundArguments $args
    exit $LASTEXITCODE
}
# 优先使用用户级 .NET SDK（%LOCALAPPDATA%\Microsoft\dotnet）：系统级 dotnet 在 PATH 里永远排在前面。
. (Join-Path $repo 'scripts\build\dotnet-env.ps1')
# 最终目录的解锁与 build.ps1 共用同一套判定（scripts\build\outputs-unlock.ps1）。
. (Join-Path $repo 'scripts\build\outputs-unlock.ps1')
# 发布物完整性校验（清单、编译 XAML 标记、源码指纹）与 build.ps1 / publish.ps1 共用。
. (Join-Path $repo 'scripts\build\package-integrity.ps1')
# U-01：取证链路只编进探针构建（COAX_PROBE）。-Shot / -ShotExit 未显式给 -OutDir 时默认落到探针影子目录，
# 既不覆盖 bin / 合规包，也避免把非探针产物当作取证产物复用。
$needsProbe = [bool]$Shot -or $ShotExit.IsPresent
if ($needsProbe -and (-not $OutDir) -and (-not $NoBuild)) {
    $OutDir = Join-Path $repo 'artifacts\probe\bin'
}
$isDev = $Dev.IsPresent -or $Configuration -eq 'Debug' -or $OutDir
$tfm = 'net11.0'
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
# 开发布局下桌面按 <desktop>\Coax.MailService\bin\<cfg>\net10.0 解析邮箱服务；缺了要顺带编一次。
$mailDevExe = Join-Path $repo "desktop\Coax.MailService\bin\$Configuration\$tfm\Coax.MailService.exe"
# publish.ps1 写的发布形态标记：默认纯 IL，与标记不符就重发（-NoBuild 时跳过）。
$formTagPath = Join-Path $repo 'artifacts\.publish-form-win-x64.txt'

# 中间目录（合规包 IL）：build.ps1 只发到这里，run.ps1 负责把新鲜产物复制到 artifacts\win-x64；
# 与 desktop\run-aot.ps1 的 stage 流程一致。-Dev / 探针影子产物不参与。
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

# 增量编译会重写 dll，但不会重写 apphost exe；取两者里最新的那个当时间基线。
function Get-NewestStamp {
    param([string[]]$Paths)
    $items = @($Paths | Where-Object { $_ -and (Test-Path -LiteralPath $_) } |
        ForEach-Object { Get-Item -LiteralPath $_ })
    if ($items.Count -eq 0) { return [DateTime]::MinValue }
    return ($items | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1).LastWriteTimeUtc
}

# 把 stage 复制到最终目录：复制前解锁最终目录（结束占用实例），复制后写形态标记。
# 复制失败一律退出 3，与 build.ps1 的「产物被占用」退出码一致。
function Copy-StageToLaunch {
    param([string]$From, [string]$To)
    $targets = @()
    if (Test-Path -LiteralPath $To) {
        $targets = @(Get-ChildItem -LiteralPath $To -File -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in '.exe', '.dll' } | ForEach-Object { $_.FullName })
    }
    $unlock = Unlock-Outputs -Paths $targets -WaitSeconds 20
    $unlock.Messages | ForEach-Object { Write-Output $_ }
    if ($unlock.Status -eq 'blocked') {
        Write-Output ("LAUNCH-BLOCKED locked={0}" -f (Format-LockedList $unlock.Locked))
        exit 3
    }
    try {
        if (Test-Path -LiteralPath $To) { Remove-Item -LiteralPath $To -Recurse -Force -ErrorAction Stop }
        New-Item -ItemType Directory -Force -Path $To | Out-Null
        Copy-Item -Path (Join-Path $From '*') -Destination $To -Recurse -Force -ErrorAction Stop
        Set-Content -LiteralPath $formTagPath -Value 'il' -NoNewline -Encoding ascii
    }
    catch {
        Write-Output ("LAUNCH-COPY-FAILED {0}" -f $_.Exception.Message)
        exit 3
    }
    Write-Output ("STAGE-COPY {0} -> {1}" -f $From, $To)
}

# 源码最新时间：只给开发 / 影子产物用；合规包的新鲜度按发布清单里的源码指纹判断。
$newestSource = $null
if (-not $NoBuild) {
    $roots = @((Join-Path $repo 'desktop'), (Join-Path $repo 'server\ChatACP.WorkerServer.Core'))
    $newestSource = Get-ChildItem $roots -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.cs', '.axaml', '.config', '.nupkg' -and $_.FullName -notmatch '\\(bin|obj|bin-zombie-locked)\\' } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    # 根 NuGet.config 与本地 Avalonia 补丁包同样决定产物是否已打补丁，时间基线要算上它们。
    foreach ($extra in @((Join-Path $repo 'NuGet.config'))) {
        $item = Get-Item -LiteralPath $extra -ErrorAction SilentlyContinue
        if ($item -and (-not $newestSource -or $item.LastWriteTimeUtc -gt $newestSource.LastWriteTimeUtc)) { $newestSource = $item }
    }
}
$newestUtc = if ($newestSource) { $newestSource.LastWriteTimeUtc } else { [DateTime]::MinValue }

$launchDir = Split-Path -Parent $pkgExe
$mockMissing = $useMock -and -not (Test-Path -LiteralPath $mockExe)

function Test-PackageDir {
    param(
        [string]$Dir,
        [string]$ExpectedFingerprint = '',
        [switch]$RequireCurrent,
        [bool]$NeedMock = $false
    )
    return Test-CoaxPackageIntegrity -Repo $repo -Dir $Dir -ExpectedFingerprint $ExpectedFingerprint `
        -RequireCurrent:$RequireCurrent -RequireMockAgent:$NeedMock -RequireAcpHost -RequireAgentHost -RequireMailService
}

function Show-PackageProblems {
    param([string]$Label, [string]$Dir, $Check)
    Write-Output ("{0} {1}  {2}" -f $Label, $Dir, ($Check.Reasons -join '；'))
}

if (-not $NoBuild) {
    if ($isDev -or $needsProbe) {
        # 开发 / 影子 / 探针：沿用原逻辑，产物不在 artifacts\win-x64。
        $needBuild = (-not (Test-Path $exe)) -or $mockMissing -or
            ((-not $shadowExe) -and (-not (Test-Path $mailDevExe)))
        # -Shot / -ShotExit 需要探针产物：产物存在但不是探针构建时强制重编。
        if ($needsProbe -and (-not $needBuild) -and (-not (Test-ProbeBinary $exe))) { $needBuild = $true }
        $stampPaths = @($exe, (Join-Path (Split-Path $exe -Parent) 'Coax.Desktop.dll'))
        if (-not $shadowExe) { $stampPaths += $mailDevExe }
        $stamp = Get-NewestStamp $stampPaths
        if ((-not $needBuild) -and ($newestUtc -gt $stamp)) {
            Write-Output "STALE $($newestSource.FullName)"
            $needBuild = $true
        }
        if ($needBuild) {
            # 哈希表 splat：数组 splat 在脚本调用里会被拼成单个字符串，-Dev 会被当成 -Configuration 的值。
            $buildArgs = @{ Configuration = $Configuration; Dev = $true }
            if ($needsProbe) { $buildArgs.Probe = $true }
            if ($shadowExe) { $buildArgs.OutDir = $OutDir; $buildArgs.Fast = $true }
            & (Join-Path $repo 'build.ps1') @buildArgs
            if ($LASTEXITCODE -ne 0) { Write-Output "RUN-BUILD-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
        }
    }
    elseif ($stage) {
        # 合规包：先验证 stage（结构、清单哈希、编译 XAML、当前源码指纹），再决定是否重编/复制。
        $stageCheck = Test-PackageDir -Dir $stage -RequireCurrent -NeedMock $true
        if ((-not $stageCheck.Ok) -or $mockMissing) {
            if (-not $stageCheck.Ok) { Show-PackageProblems 'STAGE-INVALID' $stage $stageCheck }
            if ($mockMissing) { Write-Output "STAGE-MOCK-MISSING $mockExe" }
            $buildArgs = @{ Configuration = 'Release'; StageDir = $stage }
            & (Join-Path $repo 'build.ps1') @buildArgs
            if ($LASTEXITCODE -ne 0) { Write-Output "RUN-BUILD-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
            $stageCheck = Test-PackageDir -Dir $stage -RequireCurrent -NeedMock $true
        }
        if (-not $stageCheck.Ok) {
            Show-PackageProblems 'STAGE-INVALID' $stage $stageCheck
            Write-Output 'STAGE-INVALID-HINT stage 构建后仍未通过完整性校验，未启动'
            exit 2
        }
        Write-Output ("STAGE-VALID {0}  files={1}  source={2}" -f $stage, @($stageCheck.Manifest.files).Count, ([string]$stageCheck.Manifest.sourceFingerprint).Substring(0, 12))

        $launchCheck = Test-PackageDir -Dir $launchDir -RequireCurrent -NeedMock $useMock
        $stageManifest = Join-Path $stage '.coax-package.json'
        $launchManifest = Join-Path $launchDir '.coax-package.json'
        $stageManifestHash = if (Test-Path -LiteralPath $stageManifest) { (Get-FileHash -LiteralPath $stageManifest -Algorithm SHA256).Hash } else { '' }
        $launchManifestHash = if (Test-Path -LiteralPath $launchManifest) { (Get-FileHash -LiteralPath $launchManifest -Algorithm SHA256).Hash } else { '' }
        $needCopy = (-not $launchCheck.Ok) -or (-not $stageManifestHash) -or ($stageManifestHash -ne $launchManifestHash)
        if ($needCopy) {
            if (-not $launchCheck.Ok) { Show-PackageProblems 'LAUNCH-INVALID' $launchDir $launchCheck }
            elseif ($stageManifestHash -ne $launchManifestHash) { Write-Output "LAUNCH-STALE manifest 与 stage 不一致，重新复制" }
            Copy-StageToLaunch -From $stage -To $launchDir
            $launchCheck = Test-PackageDir -Dir $launchDir -RequireCurrent -NeedMock $useMock
        }
        if (-not $launchCheck.Ok) {
            Show-PackageProblems 'LAUNCH-INVALID' $launchDir $launchCheck
            Write-Output "LAUNCH-INVALID-HINT 复制后仍未通过完整性校验，未启动"
            exit 2
        }
        Write-Output ("LAUNCH-VALID {0}  files={1}  source={2}" -f $launchDir, @($launchCheck.Manifest.files).Count, ([string]$launchCheck.Manifest.sourceFingerprint).Substring(0, 12))
    }
    else {
        # -NoStage：不读中间目录，验证最终目录；不通过时解锁并直接发布（带同一套源码指纹）。
        $launchCheck = Test-PackageDir -Dir $launchDir -RequireCurrent -NeedMock $useMock
        if ((-not $launchCheck.Ok) -or $mockMissing) {
            if (-not $launchCheck.Ok) { Show-PackageProblems 'LAUNCH-INVALID' $launchDir $launchCheck }
            $mockProject = Join-Path $desktop 'Coax.MockAgent\Coax.MockAgent.csproj'
            if ($mockMissing) {
                dotnet build $mockProject -c Release -p:UseSharedCompilation=false -v m
                if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
            }
            if (-not $launchCheck.Ok) {
                $sourceFiles = @(Get-CoaxBuildSourceFiles -Repo $repo)
                $variant = "pkg-$Configuration-folder-il-nostage"
                $fingerprintInputs = [ordered]@{
                    variant       = $variant
                    configuration = $Configuration
                    devMode       = $false
                    packageMode   = $true
                    probe         = $false
                    outDirFull    = ''
                }
                $fingerprint = Get-CoaxBuildFingerprint -Repo $repo -SourceFiles $sourceFiles -Variant $variant `
                    -Configuration $Configuration -DevMode $false -PackageMode $true `
                    -Probe $false -OutDirFull ''
                $fingerprintInputsJson = $fingerprintInputs | ConvertTo-Json -Compress
                $targets = @(Get-ChildItem -LiteralPath $launchDir -File -Recurse -ErrorAction SilentlyContinue |
                    Where-Object { $_.Extension -in '.exe', '.dll' } | ForEach-Object { $_.FullName })
                $unlock = Unlock-Outputs -Paths $targets -WaitSeconds 20
                $unlock.Messages | ForEach-Object { Write-Output $_ }
                if ($unlock.Status -eq 'blocked') {
                    Write-Output ("LAUNCH-BLOCKED locked={0}" -f (Format-LockedList $unlock.Locked))
                    exit 3
                }
                Reset-CoaxDesktopRidCache -Repo $repo -Configuration $Configuration -Tfm $tfm
                & (Join-Path $desktop 'publish.ps1') -Configuration $Configuration `
                    -SourceFingerprint $fingerprint -FingerprintInputs $fingerprintInputsJson
                if ($LASTEXITCODE -ne 0) { Write-Output "RUN-PUBLISH-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
                $launchCheck = Test-PackageDir -Dir $launchDir -ExpectedFingerprint $fingerprint -NeedMock $useMock
                if (-not $launchCheck.Ok) {
                    Show-PackageProblems 'LAUNCH-INVALID' $launchDir $launchCheck
                    Write-Output 'LAUNCH-INVALID-HINT 发布后仍未通过完整性校验，未启动'
                    exit 2
                }
            }
        }
        Write-Output ("LAUNCH-VALID {0}  files={1}  source={2}" -f $launchDir, @($launchCheck.Manifest.files).Count, ([string]$launchCheck.Manifest.sourceFingerprint).Substring(0, 12))
    }
}
elseif (-not $isDev -and -not $needsProbe) {
    # -NoBuild 也必须校验最终包：时间戳/形态标记不能证明 DLL 有编译 XAML 或文件完整。
    $launchCheck = Test-PackageDir -Dir $launchDir -RequireCurrent -NeedMock $useMock
    if (-not $launchCheck.Ok) {
        Show-PackageProblems 'LAUNCH-INVALID' $launchDir $launchCheck
        Write-Output 'LAUNCH-INVALID-HINT 去掉 -NoBuild 重新构建，或先跑 pwsh -File build.ps1'
        exit 2
    }
    Write-Output ("LAUNCH-VALID {0}  files={1}  source={2}" -f $launchDir, @($launchCheck.Manifest.files).Count, ([string]$launchCheck.Manifest.sourceFingerprint).Substring(0, 12))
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

# SSH 模式下 --cwd 是远端工作区路径：未显式给 -Cwd 时不传（应用默认取远端用户主目录），
# 本地进程工作目录仍用仓库根，避免拿远端路径做 Start-Process 的 WorkingDirectory。
$hasCwd = $PSBoundParameters.ContainsKey('Cwd') -and $Cwd
$workDir = $repo
$tokens = New-Object System.Collections.Generic.List[string]
if ($useMock) { $tokens.Add('--mock') }
if ($AgentPath) { $tokens.Add('--agent-path'); $tokens.Add((Quote-Arg $AgentPath)) }
if ($Agent) { $tokens.Add('--agent'); $tokens.Add((Quote-Arg $Agent)) }
if ($hasCwd) { $tokens.Add('--cwd'); $tokens.Add((Quote-Arg $Cwd)) }
elseif (-not $Ssh) { $tokens.Add('--cwd'); $tokens.Add((Quote-Arg $repo)) }
if ($AutoRun) { $tokens.Add('--autorun'); $tokens.Add((Quote-Arg $AutoRun)) }
if ($Wire) { $tokens.Add('--wire'); $tokens.Add((Quote-Arg $Wire)) }
if ($Attach) { $tokens.Add('--attach'); $tokens.Add((Quote-Arg $Attach)) }
if ($LoadSession) { $tokens.Add('--load-session'); $tokens.Add((Quote-Arg $LoadSession)) }
if ($GrokHome) { $tokens.Add('--grok-home'); $tokens.Add((Quote-Arg $GrokHome)) }
if ($Ssh) { $tokens.Add('--ssh'); $tokens.Add((Quote-Arg $Ssh)) }
if ($SshPort -gt 0) { $tokens.Add('--ssh-port'); $tokens.Add("$SshPort") }
if ($SshIdentity) { $tokens.Add('--ssh-identity'); $tokens.Add((Quote-Arg $SshIdentity)) }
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
