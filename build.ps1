<#
一键编译脚本（仓库根目录直接运行）。

用法：
    pwsh -File build.ps1                      # 默认：发布合规包（自包含 win-x64、纯 IL、无 PDB、<200 MiB）+ 编出 MockAgent
    pwsh -File build.ps1 -Stage               # 只发到中间目录 artifacts\win-x64-stage，供 run.ps1 复制到发布区
    pwsh -File build.ps1 -StageDir <dir>      # 中间目录比源码新且比发布区新时只复制，不重发（run.ps1 自动传入）
    pwsh -File build.ps1 -SingleFile          # 单文件形态（1 个 exe；换包后首次启动多 ~3.5 s 解压）
    pwsh -File build.ps1 -SingleFile -Compress # 单文件 + 压缩（约 47 MiB）
    pwsh -File build.ps1 -Dev                 # 只做开发编译（desktop/Coax.slnx，保留 bin 下的 PDB）
    pwsh -File build.ps1 -Dev -Fast           # 开发编译的最快路径：只编 Coax.Desktop.csproj
    pwsh -File build.ps1 -Dev -Fast -OutDir <dir>  # 影子产物：编到独立目录，不与运行中的实例争 bin 的句柄
    pwsh -File build.ps1 -Dev -Fast -Probe -OutDir <dir>  # U-01 探针构建：追加 -p:CoaxProbe=true（定义 COAX_PROBE）
    pwsh -File build.ps1 -Kill                # 无条件结束运行中的 Coax.Desktop / Coax.MockAgent
    pwsh -File build.ps1 -NoKill              # 不自动结束实例，产物被占用时以退出码 3 结束
    pwsh -File build.ps1 -NoElevate           # 占用者需要提权才能结束时，不弹 UAC，直接退出码 3
    pwsh -File build.ps1 -Force               # 忽略「源码未变」判断，强制重编 + 重发布
    pwsh -File build.ps1 -Tests               # 编译/发布通过后跑 server 单测
    pwsh -File build.ps1 -Detailed            # 详细日志（-v n）

默认产物（run.ps1 默认消费）：
    artifacts\win-x64\Coax.Desktop.exe        目录形态，自包含，无 PDB
    desktop\Coax.MockAgent\bin\<cfg>\$tfm\  --mock 用的开发期辅助进程

源码与构建参数都没变、产物齐备时直接跳过编译（打印 SKIP unchanged 并返回 0）：
指纹覆盖 desktop/ 与 server/ChatACP.WorkerServer.Core/ 下的源文件内容（排除 bin/obj）、本脚本，
以及 -Configuration / -Dev / -Fast / -SingleFile / -Compress 这些影响产物的参数；
成功后写进 artifacts\.build-stamp-<变体>。要强制重编用 -Force。

默认会自动结束占用产物的实例：运行中的 Coax.Desktop / Coax.MockAgent 会锁住自己那份
bin 或 artifacts 下的 exe/dll，结束之后还要等句柄真正释放才开编（最多等 20 s）。
普通权限结束不掉的高权限实例（早期测试留下的进程）会用提权 taskkill 再试一次。

退出码：0 成功（含跳过）；1 编译/单测/发布失败；2 缺少工程文件；3 产物被占用且未能在 20 s 内解锁（-NoKill / -NoElevate 时可能提前返回）。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Dev,
    [switch]$Fast,
    [switch]$Kill,
    [switch]$NoKill,
    [switch]$NoElevate,
    [switch]$Force,
    [switch]$Tests,
    [switch]$Publish,
    [switch]$SingleFile,
    [switch]$Compress,
    [switch]$Detailed,
    [switch]$Probe,
    [switch]$Stage,
    [string]$StageDir = '',
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'
function Remove-TrailingDirectorySeparator([string]$Value) {
    if ([string]::IsNullOrEmpty($Value)) { return $Value }
    return $Value.TrimEnd([char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar))
}
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$desktop = Join-Path $repo 'desktop'
$tfm = 'net10.0'
$solution = Join-Path $desktop 'Coax.slnx'
$fastProject = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$mockProject = Join-Path $desktop 'Coax.MockAgent\Coax.MockAgent.csproj'
$publishScript = Join-Path $desktop 'publish.ps1'
$testProjects = @(
    (Join-Path $repo 'server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj'),
    (Join-Path $desktop 'Coax.Desktop.Tests\Coax.Desktop.Tests.csproj')
)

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
# 合规包发布输出目录：-Stage 发到中间目录 artifacts\win-x64-stage，默认仍发 artifacts\win-x64。
$publishOut = if ($Stage.IsPresent) { Join-Path $repo 'artifacts\win-x64-stage' }
              else { Join-Path $repo 'artifacts\win-x64' }

# ── 增量跳过 ──────────────────────────────────────────────────────────────
# 源码与构建参数都没变、产物齐备时直接返回，省掉 dotnet build / publish 的几秒。
# 指纹 = desktop/ 与 server/ChatACP.WorkerServer.Core/ 下源文件内容 + 本脚本 + 变体参数；
# 成功后才把指纹写进 artifacts\.build-stamp-<变体>，失败路径（exit 1）不会写。
$variant = if ($devMode) {
    # -Publish -Dev 同时要开发编译和发布，产物集合与纯 -Dev 不同，单独算一个变体。
    "dev-$Configuration" + $(if ($Fast) { '-fast' } else { '-sln' }) + $(if ($packageMode) { '-pub' } else { '' }) + $(if ($Probe) { '-probe' } else { '' })
}
else {
    "pkg-$Configuration" + $(if ($SingleFile) { '-single' } else { '-folder' }) + $(if ($Compress) { '-compress' } else { '' }) + '-il' + $(if ($Stage.IsPresent) { '-stage' } else { '' })
}
if ($outFull) {
    # 影子目录各算一个变体：不同目录的产物集合互不满足，不能共用一份 stamp。
    $outHash = [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($outFull.ToLowerInvariant()))
    ).Substring(0, 8).ToLowerInvariant()
    $variant += "-out-$outHash"
}
$stampPath = Join-Path $repo "artifacts\.build-stamp-$variant.txt"

$sourceExtensions = @('.cs', '.axaml', '.csproj', '.props', '.targets', '.slnx', '.json', '.resx', '.ico', '.png', '.svg', '.ttf', '.ps1', '.config', '.nupkg')
$sourceFiles = @()
foreach ($root in @((Join-Path $repo 'desktop'), (Join-Path $repo 'server\ChatACP.WorkerServer.Core'))) {
    if (Test-Path -LiteralPath $root) {
        $sourceFiles += @(Get-ChildItem -LiteralPath $root -Recurse -File | Where-Object {
                $_.FullName -notmatch '\\(bin|obj)[^\\]*\\' -and $sourceExtensions -contains $_.Extension
            })
    }
}
# 根目录的 NuGet.config 决定 Avalonia 本地补丁源是否生效：改了它必须重编，否则会沿用未打补丁的旧产物。
$rootNuGetConfig = Join-Path $repo 'NuGet.config'
if (Test-Path -LiteralPath $rootNuGetConfig) { $sourceFiles += Get-Item -LiteralPath $rootNuGetConfig }
if ($MyInvocation.MyCommand.Path) { $sourceFiles += Get-Item -LiteralPath $MyInvocation.MyCommand.Path }
$sourceFiles = @($sourceFiles | Sort-Object FullName -Unique)
$newestSource = $sourceFiles | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1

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

$fingerprint = ''
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $buffer = New-Object byte[] 65536
    foreach ($file in $sourceFiles) {
        $header = [Text.Encoding]::UTF8.GetBytes("$($file.FullName.Substring($repo.Length + 1))|$($file.Length)|")
        [void]$sha.TransformBlock($header, 0, $header.Length, $null, 0)
        $stream = [IO.File]::OpenRead($file.FullName)
        try {
            while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                [void]$sha.TransformBlock($buffer, 0, $read, $null, 0)
            }
        }
        finally { $stream.Dispose() }
    }
    $tail = [Text.Encoding]::UTF8.GetBytes("|$variant|$Configuration|$devMode|$packageMode|$($SingleFile.IsPresent)|$($Compress.IsPresent)|$($Probe.IsPresent)|$outFull")
    [void]$sha.TransformBlock($tail, 0, $tail.Length, $null, 0)
    [void]$sha.TransformFinalBlock([byte[]]::new(0), 0, 0)
    $fingerprint = (($sha.Hash | ForEach-Object { $_.ToString('x2') }) -join '')
}
finally { $sha.Dispose() }

$missingOutputs = @($requiredOutputs | Where-Object { -not (Test-Path -LiteralPath $_) })
$stampMatches = $false
if ((-not $Force.IsPresent) -and (-not $Kill.IsPresent) -and (Test-Path -LiteralPath $stampPath)) {
    $stampMatches = ((Get-Content -LiteralPath $stampPath -Raw).Trim() -eq $fingerprint)
}
# 发布形态标记也要一致：仅 IL 一个开发基线，AOT 走 desktop\build-aot.ps1。stage 目录不写该标记。
if ($packageMode -and $stampMatches -and (-not $Stage.IsPresent)) {
    $wantForm = 'il'
    $formPath = Join-Path $repo 'artifacts\.publish-form-win-x64.txt'
    $haveForm = if (Test-Path -LiteralPath $formPath) { (Get-Content -LiteralPath $formPath -Raw).Trim() } else { '' }
    if ($haveForm -ne $wantForm) { $stampMatches = $false }
}

# 中间目录：agent 先发到 stage，run.ps1 只把最新产物复制到发布区（与 desktop\build-aot.ps1 同一套规则）。
# stage 须产物齐备、比源码新；发布区缺失或比 stage 旧时复制，否则回落到正常发布。
$copyFromStage = $false
$stageSrc = ''
if ($packageMode -and (-not $Stage.IsPresent) -and (-not [string]::IsNullOrWhiteSpace($StageDir))) {
    $stageSrc = Remove-TrailingDirectorySeparator ([IO.Path]::GetFullPath($StageDir))
    if (Test-Path -LiteralPath $stageSrc) {
        if (-not [string]::Equals($stageSrc, (Remove-TrailingDirectorySeparator ([IO.Path]::GetFullPath($publishOut))), [StringComparison]::OrdinalIgnoreCase)) {
            $stageExe = Join-Path $stageSrc 'Coax.Desktop.exe'
            $stageDll = Join-Path $stageSrc 'Coax.Desktop.dll'
            $stageRequired = @($stageExe, $stageDll)
            $stageMissing = @($stageRequired | Where-Object { -not (Test-Path -LiteralPath $_) })
            if ($stageMissing.Count -gt 0) {
                Write-Output ("STAGE-INCOMPLETE {0} missing={1}" -f $stageSrc, ($stageMissing -join ','))
            }
            else {
                $stageStamp = (Get-Item -LiteralPath $stageExe).LastWriteTimeUtc
                $stageFresh = (-not $newestSource) -or ($newestSource.LastWriteTimeUtc -le $stageStamp)
                if ($stageFresh -and (-not $Force.IsPresent)) {
                    $launchExe = Join-Path $publishOut 'Coax.Desktop.exe'
                    $launchStamp = if (Test-Path -LiteralPath $launchExe) { (Get-Item -LiteralPath $launchExe).LastWriteTimeUtc } else { [DateTime]::MinValue }
                    if ($missingOutputs.Count -gt 0 -or $launchStamp -lt $stageStamp) { $copyFromStage = $true }
                }
            }
        }
    }
    else {
        $stageSrc = ''
    }
}
$skipBuild = $stampMatches -and ($missingOutputs.Count -eq 0) -and (-not $copyFromStage)

# 运行中的实例会锁住产物（开发编译锁 bin\<cfg>\$tfm，发布锁 artifacts\win-x64 整个目录）。
# 产物被占用的判据是「以读写方式独占打开失败」，比按进程名判断更准：只有真正持有句柄的那份
# 实例才会挡住编译。默认自动结束占用者，再等到文件可写才开编；-NoKill 保留旧的报错退出。
function Test-OutputLocked {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    try {
        $handle = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $handle.Dispose()
        return $false
    }
    catch [System.UnauthorizedAccessException] {
        # 只读 / 权限问题交给编译阶段报错，不当作「被实例占用」。
        return $false
    }
    catch {
        return $true
    }
}

$targetFiles = @()
$locked = @()
if (-not $skipBuild) {
    $targetFiles = @(
        $devExePath
        $mockExePath
    )
    if ($packageMode) {
        # 发布前会删掉整个输出目录：目录里任何一个 exe / dll 还被映射，Remove-Item 就会失败。
        if (Test-Path -LiteralPath $publishOut) {
            $targetFiles += @(Get-ChildItem -LiteralPath $publishOut -File |
                Where-Object { $_.Extension -in '.exe', '.dll' } | ForEach-Object { $_.FullName })
        }
    }
    $targetFiles = @($targetFiles | Where-Object { Test-Path -LiteralPath $_ })
    $locked = @($targetFiles | Where-Object { Test-OutputLocked $_ })
}
$allowElevate = -not $NoElevate.IsPresent

function Stop-Instance {
    param($Instance)
    try {
        Stop-Process -Id $Instance.Id -Force -ErrorAction Stop
        Write-Output "STOPPED pid=$($Instance.Id) name=$($Instance.ProcessName)"
        return
    }
    catch {
        $firstError = $_.Exception.Message
    }
    # 提权启动的实例（早期 -Shot / 手工 run 的高权限进程）普通权限结束不掉：走 UAC 提权 taskkill。
    if (-not $allowElevate) {
        Write-Output "STOP-FAILED pid=$($Instance.Id) name=$($Instance.ProcessName) err=$firstError"
        return
    }
    try {
        $taskkill = Join-Path $env:SystemRoot 'System32\taskkill.exe'
        $helper = Start-Process -FilePath $taskkill -Verb RunAs -PassThru -Wait -WindowStyle Hidden `
            -ArgumentList '/F', '/PID', "$($Instance.Id)" -ErrorAction Stop
        Write-Output "STOPPED-ELEVATED pid=$($Instance.Id) name=$($Instance.ProcessName) taskkill=$($helper.ExitCode)"
    }
    catch {
        Write-Output "STOP-FAILED pid=$($Instance.Id) name=$($Instance.ProcessName) err=$firstError（提权失败：$($_.Exception.Message)）"
    }
}

# 结束之后句柄还会短暂存活（渲染线程收尾、映射文件延迟释放）：以「产物可写」为判据重试。
function Wait-OutputsUnlocked {
    param([int]$Seconds)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        if (@($targetFiles | Where-Object { Test-OutputLocked $_ }).Count -eq 0) {
            return $timer.Elapsed.TotalSeconds
        }
        if ($timer.Elapsed.TotalSeconds -ge $Seconds) { return -1 }
        Start-Sleep -Milliseconds 250
    }
}

function Format-LockedList {
    param([string[]]$Paths)
    if ($Paths.Count -eq 0) { return '(none)' }
    # 发布目录里一份实例会同时占住几十个 dll：只列前两个，其余给数量。
    $head = ($Paths | Select-Object -First 2 | ForEach-Object { Split-Path $_ -Leaf }) -join ', '
    if ($Paths.Count -gt 2) { return "$head 等 $($Paths.Count) 个文件" }
    return $head
}

if ($locked.Count -gt 0 -or $Kill) {
    if ($NoKill) {
        Write-Output ("BUILD-BLOCKED locked={0}  （-NoKill：不自动结束实例）" -f (Format-LockedList $locked))
        exit 3
    }
    # 先按镜像所在目录精确匹配；取不到 Path 的实例（旧构建残留、权限受限）留到兜底轮。
    $lockedDirs = @($locked | ForEach-Object { Split-Path $_ -Parent } | Sort-Object -Unique)
    $fallback = @()
    foreach ($proc in @(Get-Process -Name 'Coax.Desktop', 'Coax.MockAgent' -ErrorAction SilentlyContinue)) {
        $exe = $null
        try { $exe = $proc.Path } catch { }
        if (-not $exe) { $fallback += $proc; continue }
        if ($Kill -or ($lockedDirs -contains (Split-Path $exe -Parent))) { Stop-Instance $proc }
    }
    $waited = Wait-OutputsUnlocked 8
    if ($waited -lt 0) {
        foreach ($proc in $fallback) { Stop-Instance $proc }
        $waited = Wait-OutputsUnlocked 12
    }
    if ($waited -lt 0) {
        $still = @($targetFiles | Where-Object { Test-OutputLocked $_ })
        Write-Output ("BUILD-BLOCKED locked={0}  （20 s 内未解锁，可能被其它进程占用）" -f (Format-LockedList $still))
        exit 3
    }
    Write-Output ("UNLOCKED waited={0:N1}s" -f $waited)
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
    }

    $outputs = [ordered]@{
        'Coax.Desktop'   = $devExePath
        'Coax.MockAgent' = $mockExePath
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
}

if ($packageMode -and -not $skipBuild) {
    # --mock 依赖 Coax.MockAgent.exe：发布包只有桌面进程，所以这条开发期辅助线单独编。
    Write-Output "BUILD $Configuration Coax.MockAgent.csproj"
    dotnet build $mockProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
    if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit 1 }

    if ($copyFromStage) {
        Write-Output ("STAGE-COPY {0} -> {1}" -f $stageSrc, $publishOut)
        try {
            if (Test-Path -LiteralPath $publishOut) { Remove-Item -LiteralPath $publishOut -Recurse -Force -ErrorAction Stop }
            New-Item -ItemType Directory -Force -Path $publishOut | Out-Null
            Copy-Item -Path (Join-Path $stageSrc '*') -Destination $publishOut -Recurse -Force -ErrorAction Stop
            Set-Content -LiteralPath (Join-Path $repo 'artifacts\.publish-form-win-x64.txt') -Value 'il' -NoNewline -Encoding ascii
        }
        catch {
            Write-Output ("STAGE-COPY-FAILED {0}" -f $_.Exception.Message)
            exit 3
        }
    }
    else {
        Write-Output "PUBLISH $Configuration win-x64  (single-file=$($SingleFile.IsPresent) il)$(if ($Stage.IsPresent) { ' -> stage' })"
        $publishArgs = @{ Configuration = $Configuration; Runtime = 'win-x64' }
        if ($SingleFile) { $publishArgs.SingleFile = $true }
        if ($Compress) { $publishArgs.Compress = $true }
        if ($Stage.IsPresent) { $publishArgs.OutputDir = $publishOut }
        & $publishScript @publishArgs
        if ($LASTEXITCODE -ne 0) { Write-Output "PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
        # MSBuild 增量发布可能复用旧 exe 的时间戳；对齐到本次完成时刻，run.ps1 与 stage 新鲜度判断才准。
        $publishExe = Join-Path $publishOut 'Coax.Desktop.exe'
        if (Test-Path -LiteralPath $publishExe) { (Get-Item -LiteralPath $publishExe).LastWriteTime = Get-Date }
    }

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
}

if ($skipBuild) {
    Write-Output ("SKIP unchanged variant={0}  sources={1}  stamp={2}" -f $variant, $sourceFiles.Count, $fingerprint.Substring(0, 12))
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

if ($Tests) {
    foreach ($testProject in $testProjects) {
        if (-not (Test-Path $testProject)) { Write-Output "MISSING-PROJECT $testProject"; exit 2 }
        dotnet test $testProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
        if ($LASTEXITCODE -ne 0) { Write-Output "TEST-FAILED $testProject exit=$LASTEXITCODE"; exit 1 }
    }
    Write-Output 'TESTS-OK'
}

exit 0
