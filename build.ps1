<#
一键编译脚本（仓库根目录直接运行）。

用法：
    pwsh -File build.ps1                      # 默认：发布合规包到中间目录 artifacts\win-x64-stage + 编出 MockAgent
    pwsh -File build.ps1 -Stage               # 与默认相同（保留兼容开关）：发布只落中间目录
    pwsh -File build.ps1 -StageDir <dir>      # 中间目录换到指定路径（run.ps1 自动传入）
    pwsh -File build.ps1 -Dev                 # 只做开发编译（desktop/Coax.slnx，保留 bin 下的 PDB）
    pwsh -File build.ps1 -Dev -Fast           # 开发编译的最快路径：只编 Coax.Desktop.csproj
    pwsh -File build.ps1 -Dev -Fast -OutDir <dir>  # 影子产物：编到独立目录，不与运行中的实例争 bin 的句柄
    pwsh -File build.ps1 -Dev -Fast -Probe -OutDir <dir>  # U-01 探针构建：追加 -p:CoaxProbe=true（定义 COAX_PROBE）
    pwsh -File build.ps1 -Kill                # 无条件结束运行中的 Coax.Desktop / Coax.MockAgent
    pwsh -File build.ps1 -NoKill              # 不自动结束实例，产物被占用时以退出码 3 结束
    pwsh -File build.ps1 -NoElevate           # 占用者需要提权才能结束时，不弹 UAC，直接退出码 3
    pwsh -File build.ps1 -Force               # 忽略「源码未变」判断，强制重编 + 重发布
    pwsh -File build.ps1 -Detailed            # 详细日志（-v n）

产物落点：
    artifacts\win-x64-stage\Coax.Desktop.exe  合规包（自包含 win-x64、纯 IL、无 PDB）
    desktop\Coax.MockAgent\bin\<cfg>\<tfm>\   --mock 用的开发期辅助进程
    最终目录 artifacts\win-x64 由 run.ps1 在启动前解锁并复制；build.ps1 不读不写该目录。

源码与构建参数都没变、stage 产物通过完整性校验时直接跳过编译（打印 SKIP unchanged 并返回 0）：
指纹覆盖 desktop/ 与 server/ChatACP.WorkerServer.Core/ 下的源文件内容（排除 bin/obj）、
NuGet.config、本脚本、scripts\build\*.ps1，以及 -Configuration / -Dev / -Fast
这些影响产物的参数；成功后写进 artifacts\.build-stamp-<变体>。
跳过条件还要求 stage 的 .coax-package.json 清单、逐文件哈希和 Coax.Desktop.dll 的编译 XAML 标记全部通过；
清单/结构不通过时打印 CLEAN-REBUILD reason=stage-invalid，清理 Desktop 的 RID 中间产物后重编，-Force 也做同样清理。

解锁范围只含本次写入的产物：stage 目录、Coax.MockAgent、以及 -Dev 时的 bin 产物。
锁住这些文件的实例会被结束并等待句柄释放（最多 20 s）；最终目录里的运行实例不受影响。
普通权限结束不掉的高权限实例（早期测试留下的进程）会用提权 taskkill 再试一次。

退出码：0 成功（含跳过）；1 编译/发布失败；2 缺少工程文件；3 产物被占用且未能在 20 s 内解锁（-NoKill / -NoElevate 时可能提前返回）。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Dev,
    [switch]$Fast,
    [switch]$Kill,
    [switch]$NoKill,
    [switch]$NoElevate,
    [switch]$Force,
    [switch]$Publish,
    [switch]$Detailed,
    [switch]$Probe,
    [switch]$Stage,
    [string]$StageDir = '',
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
# Windows PowerShell 5.1 缺 .NET Core API：改用 pwsh 7 重新执行本脚本（退出码透传）。
if ($PSVersionTable.PSVersion.Major -lt 7) {
    . (Join-Path $repo 'scripts\build\pwsh7-guard.ps1') -ScriptPath $PSCommandPath -BoundParameters $PSBoundParameters -UnboundArguments $args
    exit $LASTEXITCODE
}
# 优先使用用户级 .NET SDK（%LOCALAPPDATA%\Microsoft\dotnet）：系统级 dotnet 在 PATH 里永远排在前面。
. (Join-Path $repo 'scripts\build\dotnet-env.ps1')
# 产物解锁与 run.ps1 共用同一套判定（scripts\build\outputs-unlock.ps1）。
. (Join-Path $repo 'scripts\build\outputs-unlock.ps1')
# 发布物完整性校验（清单、编译 XAML 标记、源码指纹）与 run.ps1 / publish.ps1 共用。
. (Join-Path $repo 'scripts\build\package-integrity.ps1')
$desktop = Join-Path $repo 'desktop'
$tfm = 'net11.0'
$solution = Join-Path $desktop 'Coax.slnx'
$fastProject = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$mockProject = Join-Path $desktop 'Coax.MockAgent\Coax.MockAgent.csproj'
$mailProject = Join-Path $desktop 'Coax.MailService\Coax.MailService.csproj'
$agentHostProject = Join-Path $desktop 'Coax.AgentHost\Coax.AgentHost.csproj'
$acpHostProject = Join-Path $desktop 'Coax.AcpHost\Coax.AcpHost.csproj'
$publishScript = Join-Path $desktop 'publish.ps1'

# 随包 ConPTY 二进制不入库：编译前补齐（下载失败不阻断，运行期回退 kernel32）。
$conptyDll = Join-Path $desktop 'Coax.Desktop\conpty\win-x64\conpty.dll'
if (-not (Test-Path -LiteralPath $conptyDll)) {
    & (Join-Path $desktop 'fetch-conpty.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Output 'CONPTY-MISSING 运行期将回退 kernel32（不阻断编译）' }
}

$devMode = $Dev.IsPresent -or $Fast.IsPresent
$packageMode = (-not $devMode) -or $Publish.IsPresent

if ($devMode -and -not (Test-Path $(if ($Fast) { $fastProject } else { $solution }))) {
    Write-Output "MISSING-PROJECT $solution"; exit 2
}
if ($packageMode -and -not (Test-Path $publishScript)) { Write-Output "MISSING-PROJECT $publishScript"; exit 2 }

# 影子产物目录（-OutDir）：探针编到独立目录，不再与用户正在跑的实例争 bin / artifacts 的句柄。
# 只对开发编译生效：发布包固定落 artifacts\win-x64。-OutDir 隐含 -Fast（-o 只对工程生效，不支持 slnx）。
$outFull = $null
if ($OutDir) {
    if ($packageMode) {
        Write-Output 'OUTDIR-REQUIRES-DEV  -OutDir 只支持 -Dev 开发编译（发布包固定落 artifacts\win-x64）'
        exit 2
    }
    $outFull = [IO.Path]::GetFullPath($OutDir)
}
if ($Stage.IsPresent -and -not $packageMode) {
    Write-Output 'STAGE-REQUIRES-PACKAGE  -Stage 只用于合规包发布（不能与 -Dev / -Fast 同用）'
    exit 2
}
if ($StageDir -and -not $packageMode) {
    Write-Output 'STAGEDIR-REQUIRES-PACKAGE  -StageDir 只用于合规包发布'
    exit 2
}
# 合规包固定发到中间目录：最终目录 artifacts\win-x64 由 run.ps1 在启动前解锁并复制，
# build.ps1 不读不写。-Stage 保留为兼容开关，-StageDir 换中间目录位置。
$publishOut = if ($StageDir) { [IO.Path]::GetFullPath($StageDir) }
              else { Join-Path $repo 'artifacts\win-x64-stage' }

# ── 增量跳过 ──────────────────────────────────────────────────────────────
# 源码与构建参数都没变、产物齐备时直接返回，省掉 dotnet build / publish 的几秒。
# 指纹 = desktop/ 与 server/ChatACP.WorkerServer.Core/ 下源文件内容 + 本脚本 + 变体参数；
# 成功后才把指纹写进 artifacts\.build-stamp-<变体>，失败路径（exit 1）不会写。
$variant = if ($devMode) {
    # -Publish -Dev 同时要开发编译和发布，产物集合与纯 -Dev 不同，单独算一个变体。
    "dev-$Configuration" + $(if ($Fast) { '-fast' } else { '-sln' }) + $(if ($packageMode) { '-pub' } else { '' }) + $(if ($Probe) { '-probe' } else { '' })
}
else {
    "pkg-$Configuration-folder-il-stage"
}
if ($outFull) {
    # 影子目录各算一个变体：不同目录的产物集合互不满足，不能共用一份 stamp。
    $outHash = [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($outFull.ToLowerInvariant()))
    ).Substring(0, 8).ToLowerInvariant()
    $variant += "-out-$outHash"
}
if ($packageMode) {
    # 中间目录也可换位置：不同 stage 目录的产物不能共用一份 stamp。
    $stageHash = [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($publishOut.ToLowerInvariant()))
    ).Substring(0, 8).ToLowerInvariant()
    $variant += "-stage-$stageHash"
}
$stampPath = Join-Path $repo "artifacts\.build-stamp-$variant.txt"

$sourceFiles = @(Get-CoaxBuildSourceFiles -Repo $repo)

$requiredOutputs = @()
$devExePath = if ($outFull) { Join-Path $outFull 'Coax.Desktop.exe' }
              else { Join-Path $desktop "Coax.Desktop\bin\$Configuration\$tfm\Coax.Desktop.exe" }
$mockExePath = Join-Path $desktop "Coax.MockAgent\bin\$Configuration\$tfm\Coax.MockAgent.exe"
if ($devMode) {
    $requiredOutputs += $devExePath
    # 影子目录只编桌面工程：mock 沿用仓库 bin 下已有产物，不重复编。
    if (-not $Fast -and -not $outFull) { $requiredOutputs += $mockExePath }
}
if ($packageMode) {
    $requiredOutputs += Join-Path $publishOut 'Coax.Desktop.exe'
    $requiredOutputs += Join-Path $publishOut 'Coax.Desktop.dll'
    $requiredOutputs += Join-Path $desktop "Coax.MockAgent\bin\$Configuration\$tfm\Coax.MockAgent.exe"
}

$fingerprintInputs = [ordered]@{
    variant       = $variant
    configuration = $Configuration
    devMode       = [bool]$devMode
    packageMode   = [bool]$packageMode
    probe         = [bool]$Probe.IsPresent
    outDirFull    = [string]$outFull
}
$fingerprintInputsJson = $fingerprintInputs | ConvertTo-Json -Compress
$fingerprint = Get-CoaxBuildFingerprint -Repo $repo -SourceFiles $sourceFiles -Variant $variant `
    -Configuration $Configuration -DevMode ([bool]$devMode) -PackageMode ([bool]$packageMode) `
    -Probe ([bool]$Probe.IsPresent) -OutDirFull ([string]$outFull)

# 发布物不能只看 stamp：stage 可能被死机截断、清单缺失/文件被改、DLL 缺编译 XAML。
# 结构或清单不通过时走干净重建；仅源码过期时仍让 MSBuild 做正常增量。
$packageCheck = $null
$packageOutputsOk = $true
if ($packageMode) {
    $packageCheck = Test-CoaxPackageIntegrity -Repo $repo -Dir $publishOut -ExpectedFingerprint $fingerprint `
        -RequireMockAgent -RequireAcpHost -RequireAgentHost -RequireMailService
    $packageOutputsOk = $packageCheck.StructuralOk -and $packageCheck.ManifestOk
    if (-not $packageOutputsOk) {
        Write-Output "STAGE-INVALID $publishOut  $($packageCheck.Reasons -join '；')"
    }
}

$missingOutputs = @($requiredOutputs | Where-Object { -not (Test-Path -LiteralPath $_) })
$stampMatches = $false
if ((-not $Force.IsPresent) -and (-not $Kill.IsPresent) -and (Test-Path -LiteralPath $stampPath)) {
    $stampMatches = ((Get-Content -LiteralPath $stampPath -Raw).Trim() -eq $fingerprint)
}

$skipBuild = $stampMatches -and ($missingOutputs.Count -eq 0) -and $packageOutputsOk -and
    ((-not $packageMode) -or $packageCheck.Fresh)

# 解锁范围只含本次写入的产物：dev bin（仅 -Dev）、MockAgent、stage 目录。
# 最终目录 artifacts\win-x64 属于 run.ps1 的启动路径，这里不读不写。
$targetFiles = @()
if (-not $skipBuild) {
    if ($devMode) {
        $targetFiles += $devExePath
        if (-not $Fast -and -not $outFull) { $targetFiles += $mockExePath }
        if (-not $outFull) {
            $targetFiles += Join-Path $desktop "Coax.AcpHost\bin\$Configuration\$tfm\Coax.AcpHost.exe"
        }
    }
    if ($packageMode) {
        $targetFiles += $mockExePath
        # 发布前会删掉整个 stage 目录：目录里任何一个 exe / dll 还被映射，Remove-Item 就会失败。
        if (Test-Path -LiteralPath $publishOut) {
            $targetFiles += @(Get-ChildItem -LiteralPath $publishOut -File -Recurse |
                Where-Object { $_.Extension -in '.exe', '.dll' } | ForEach-Object { $_.FullName })
        }
    }
    $unlock = Unlock-Outputs -Paths $targetFiles -NoKill:([bool]$NoKill) `
        -NoElevate:([bool]$NoElevate) -KillAll:([bool]$Kill) -WaitSeconds 20
    $unlock.Messages | ForEach-Object { Write-Output $_ }
    if ($unlock.Status -eq 'blocked') { exit 3 }
}

# UseSharedCompilation=false：不驻留 VBCSCompiler 节点，避免它长时间占用 bin 下的文件句柄。
$verbosity = if ($Detailed) { 'n' } else { 'm' }
$started = Get-Date

if ($devMode -and -not $skipBuild) {
    $target = if ($Fast -or $outFull) { $fastProject } else { $solution }
    $label = if ($outFull) { 'Coax.Desktop.csproj → ' + $outFull }
             elseif ($Fast) { 'Coax.Desktop.csproj' }
             else { 'Coax.slnx' }
    Write-Output "BUILD $Configuration $label"
    $buildArgs = @($target, '-c', $Configuration, '-p:UseSharedCompilation=false', '-v', $verbosity)
    if ($Probe) { $buildArgs += '-p:CoaxProbe=true' }
    if ($outFull) { $buildArgs += @('-o', $outFull) }
    dotnet build @buildArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit 1 }

    # --mock 依赖 Coax.MockAgent.exe：开发模式也编一次（增量几乎无耗时），
    # 否则新 clone 直接 `run.ps1 -Dev` 会因缺 agent 反复触发构建。
    if (-not $outFull) {
        dotnet build $mockProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
        if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit 1 }
        # 邮箱服务：桌面只经这个子进程读写邮箱，缺了面板整页不可用（不做进程内回退）。
        dotnet build $mailProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
        if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit 1 }
        # Agent 宿主：桌面以独立子进程运行模型与工具循环，缺了它整条 Agent 面板不可用。
        dotnet build $agentHostProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
        if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit 1 }
        # ACP 宿主：开发产物缺它时 MCP HTTP 监听不下发（agent 收不到 chatacp-* 工具），会话进程隔离也会回退同进程。
        dotnet build $acpHostProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
        if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit 1 }
    }

    $outputs = [ordered]@{
        'Coax.Desktop'   = $devExePath
        'Coax.MockAgent' = $mockExePath
        'Coax.AgentHost' = Join-Path $desktop "Coax.AgentHost\bin\$Configuration\$tfm\Coax.AgentHost.exe"
        'Coax.AcpHost'   = Join-Path $desktop "Coax.AcpHost\bin\$Configuration\$tfm\Coax.AcpHost.exe"
    }
    foreach ($name in $outputs.Keys) {
        $path = $outputs[$name]
        if (Test-Path $path) {
            $item = Get-Item $path
            Write-Output ("OUT {0}  {1:N1} MB  {2:HH:mm:ss}" -f $path, ($item.Length / 1MB), $item.LastWriteTime)
        }
        else {
            Write-Output "OUT-MISSING $path"
        }
    }
    $mailExe = Join-Path $desktop "Coax.MailService\bin\$Configuration\$tfm\Coax.MailService.exe"
    if ((-not $outFull) -and (Test-Path $mailExe)) {
        $item = Get-Item $mailExe
        Write-Output ("OUT {0}  {1:N1} MB  {2:HH:mm:ss}" -f $mailExe, ($item.Length / 1MB), $item.LastWriteTime)
    }
}

if ($packageMode -and -not $skipBuild) {
    if ($Force.IsPresent -or (-not $packageOutputsOk)) {
        Write-Output "CLEAN-REBUILD reason=$(if ($Force.IsPresent) { '-Force' } else { 'stage-invalid' })"
        Reset-CoaxDesktopRidCache -Repo $repo -Configuration $Configuration -Tfm $tfm
    }

    # --mock 依赖 Coax.MockAgent.exe：发布包只有桌面进程，所以这条开发期辅助线单独编。
    Write-Output "BUILD $Configuration Coax.MockAgent.csproj"
    dotnet build $mockProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
    if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit 1 }

    # 发布只落中间目录；最终目录的解锁与复制由 run.ps1 负责（启动前做，避免构建时打断在跑的实例）。
    Write-Output "PUBLISH $Configuration win-x64  (folder il) -> stage"
    $publishArgs = @{
        Configuration     = $Configuration
        Runtime           = 'win-x64'
        OutputDir         = $publishOut
        SourceFingerprint = $fingerprint
        FingerprintInputs = $fingerprintInputsJson
    }
    & $publishScript @publishArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
    # 发布脚本自己会校验并写清单；这里再独立复核一遍，失败绝不写 stamp。
    $afterPublish = Test-CoaxPackageIntegrity -Repo $repo -Dir $publishOut -ExpectedFingerprint $fingerprint `
        -RequireMockAgent -RequireAcpHost -RequireAgentHost -RequireMailService
    if (-not $afterPublish.Ok) {
        Write-Output "PACKAGE-INVALID $publishOut  $($afterPublish.Reasons -join '；')"
        exit 1
    }
    Write-Output "PACKAGE-OK files=$(@($afterPublish.Manifest.files).Count)  source=$($fingerprint.Substring(0, 12))"

    $mockExe = Join-Path $desktop "Coax.MockAgent\bin\$Configuration\$tfm\Coax.MockAgent.exe"
    if (Test-Path $mockExe) {
        $item = Get-Item $mockExe
        Write-Output ("OUT {0}  {1:N1} MB  {2:HH:mm:ss}" -f $mockExe, ($item.Length / 1MB), $item.LastWriteTime)
    }
    else {
        Write-Output "OUT-MISSING $mockExe"
    }
    $publishExeOut = Join-Path $publishOut 'Coax.Desktop.exe'
    if (Test-Path -LiteralPath $publishExeOut) {
        $item = Get-Item -LiteralPath $publishExeOut
        Write-Output ("OUT {0}  {1:N1} MB  {2:HH:mm:ss}" -f $publishExeOut, ($item.Length / 1MB), $item.LastWriteTime)
    }
    else {
        Write-Output "OUT-MISSING $publishExeOut"
    }
    $publishMailOut = Join-Path $publishOut 'Coax.MailService.exe'
    if (Test-Path -LiteralPath $publishMailOut) {
        $item = Get-Item -LiteralPath $publishMailOut
        Write-Output ("OUT {0}  {1:N1} MB  {2:HH:mm:ss}" -f $publishMailOut, ($item.Length / 1MB), $item.LastWriteTime)
    }
    else {
        Write-Output "OUT-MISSING $publishMailOut"
    }
}

if ($skipBuild) {
    Write-Output ("SKIP unchanged variant={0}  sources={1}  stamp={2}" -f $variant, $sourceFiles.Count, $fingerprint.Substring(0, 12))
    if ($packageMode) {
        Write-Output "PACKAGE-OK files=$(@($packageCheck.Manifest.files).Count)  source=$($fingerprint.Substring(0, 12))  validated"
    }
    foreach ($path in $requiredOutputs) {
        if (Test-Path -LiteralPath $path) {
            $item = Get-Item -LiteralPath $path
            Write-Output ("OUT {0}  {1:N1} MB  {2:HH:mm:ss}" -f $path, ($item.Length / 1MB), $item.LastWriteTime)
        }
        else {
            Write-Output "OUT-MISSING $path"
        }
    }
}
else {
    # 只有走到这里才代表构建成功（失败路径都已 exit 1），此时才更新指纹。
    $stampDir = Split-Path $stampPath -Parent
    if (-not (Test-Path -LiteralPath $stampDir)) { New-Item -ItemType Directory -Force -Path $stampDir | Out-Null }
    Set-Content -LiteralPath $stampPath -Value $fingerprint -NoNewline -Encoding ascii
}

Write-Output ("ELAPSED {0:N1}s" -f ((Get-Date) - $started).TotalSeconds)

exit 0
