<#
一键 NativeAOT 编译脚本（与仓库根 build.ps1 的 IL 基线并列）。

用法：
    pwsh -File desktop\build-aot.ps1                      # 默认：Release / win-x64 / artifacts\win-x64-aot
    pwsh -File desktop\build-aot.ps1 -Configuration Debug
    pwsh -File desktop\build-aot.ps1 -Runtime win-arm64
    pwsh -File desktop\build-aot.ps1 -OutputDir D:\coax-aot
    pwsh -File desktop\build-aot.ps1 -Force               # 忽略未变判断，强制重发
    pwsh -File desktop\build-aot.ps1 -SkipMockAgent -SkipSpike  # 只发运行所需：Desktop + AcpHost + SuperAgent + MailService
    pwsh -File desktop\build-aot.ps1 -Tests               # 发布通过后跑 server 单测
    pwsh -File desktop\build-aot.ps1 -StageDir artifacts\win-x64-aot-stage  # 中间目录比源码新时只复制，不发布
    pwsh -File desktop\build-aot.ps1 -Kill                # 无条件结束运行中的 Desktop / MockAgent / AcpHost / SuperAgent / MailService
    pwsh -File desktop\build-aot.ps1 -NoKill              # 产物被占用时不结束实例，退出码 3
    pwsh -File desktop\build-aot.ps1 -Elevate             # 普通权限结束不掉时弹 UAC，以管理员权限清理残留进程

自动结束只针对当前输出目录里的实例；同前缀的其它目录（例如 artifacts\win-x64-aot-spike）不受影响。
（-Kill 仍保留“无条件结束所有 Coax.Desktop / Coax.MockAgent / Coax.AcpHost”的旧语义。）
-Elevate 只在普通权限清理后仍被占用时触发；CI / 验证任务不传该开关，不会弹 UAC。

默认产物（run-aot.ps1 默认消费）：
    artifacts\win-x64-aot\Coax.Desktop.exe      原生 AOT、自包含、无 PDB
    artifacts\win-x64-aot\Coax.MockAgent.exe    AOT mock（--mock 零额度）
    artifacts\win-x64-aot\Coax.AcpHost.exe      AOT ACP 宿主（agent 进程隔离）
    artifacts\win-x64-aot\Coax.SuperAgent.exe   AOT Super agent 模型层子进程（懒启动 / 免重启重载）
    artifacts\win-x64-aot\Coax.MailService.exe  邮箱服务（自包含单文件 IL；桌面只经它读写邮箱）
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
    [switch]$Elevate,
    [switch]$ElevatedCleanup,
    [string]$CleanupResult = '',
    [switch]$Force,
    [switch]$Tests,
    [switch]$Detailed,
    [string]$StageDir = ''
)

$ErrorActionPreference = 'Stop'
# 验证任务用 powershell.exe（5.1）跑本脚本；[IO.Path]::TrimEndingDirectorySeparator 只在 .NET Core 有。
function Remove-TrailingDirectorySeparator([string]$Value) {
    if ([string]::IsNullOrEmpty($Value)) { return $Value }
    return $Value.TrimEnd([char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar))
}
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
# 全路径归一化后再做实例归属比较：-OutputDir 可能传相对路径，原样比较会漏掉本目录的实例。
$out = if ($OutputDir) { $OutputDir } else { Join-Path $repo "artifacts\$Runtime-aot" }
$out = Remove-TrailingDirectorySeparator ([IO.Path]::GetFullPath($out))
$exe = Join-Path $out 'Coax.Desktop.exe'
$mockExe = Join-Path $out 'Coax.MockAgent.exe'
$hostExe = Join-Path $out 'Coax.AcpHost.exe'
$superExe = Join-Path $out 'Coax.SuperAgent.exe'
$mailExe = Join-Path $out 'Coax.MailService.exe'
$appNames = @('Coax.Desktop', 'Coax.MockAgent', 'Coax.AcpHost', 'Coax.SuperAgent', 'Coax.MailService')
$scriptPath = $MyInvocation.MyCommand.Path

# ── 输出目录占用处理 ───────────────────────────────────────────────────────
# 归属必须按目录全路径精确比较：StartsWith($out) 会把同前缀的另一个目录也算进来，
# 例如 $out=artifacts\win-x64-aot 会误匹配 artifacts\win-x64-aot-spike（Spike 旁边的
# Coax.Desktop / MockAgent / AcpHost 是别的目录里的实例，不该被关掉）。
function Get-OutputImagePath($Proc) {
    try { return $Proc.Path } catch { return $null }
}
function Test-OutputInstance($Proc) {
    $path = Get-OutputImagePath $Proc
    if ([string]::IsNullOrWhiteSpace($path)) { return $false }
    try {
        $full = [IO.Path]::GetFullPath($path)
        if ($full.StartsWith('\\?\')) { $full = $full.Substring(4) }
        $dir = Remove-TrailingDirectorySeparator ([IO.Path]::GetDirectoryName($full))
        return [string]::Equals($dir, $out, [StringComparison]::OrdinalIgnoreCase)
    }
    catch { return $false }
}
# 输出目录里仍被独占打开的 exe；目录不存在时返回空数组。
function Get-LockedPackageFiles([string]$Dir) {
    if (-not (Test-Path -LiteralPath $Dir)) { return @() }
    return @(Get-ChildItem -LiteralPath $Dir -File -Filter *.exe -ErrorAction SilentlyContinue | Where-Object {
            try {
                $h = [IO.File]::Open($_.FullName, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                $h.Dispose(); $false
            }
            catch [System.UnauthorizedAccessException] { $false }
            catch { $true }
        })
}
function Test-IsElevated {
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object Security.Principal.WindowsPrincipal -ArgumentList $identity
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    catch { return $false }
}
# 提权后只处理「本目录实例」和「无路径、无线程的残留进程」，其它目录的可见实例不动。
# 逐个结束并复查文件锁：一旦解锁就停手，避免误杀仍在工作的实例。
function Get-LockCleanupCandidates {
    $own = @()
    $ghost = @()
    foreach ($proc in @(Get-Process -Name $appNames -ErrorAction SilentlyContinue)) {
        if (Test-OutputInstance $proc) { $own += $proc; continue }
        $threads = -1
        try { $threads = $proc.Threads.Count } catch { }
        if ([string]::IsNullOrWhiteSpace((Get-OutputImagePath $proc)) -and $threads -eq 0) { $ghost += $proc }
    }
    return @(@($own + $ghost) | Sort-Object Id -Unique)
}
function Invoke-LockCleanup {
    $lines = New-Object System.Collections.Generic.List[string]
    $candidates = @(Get-LockCleanupCandidates)
    $lines.Add('ELEVATE-CANDIDATES ' + (($candidates | ForEach-Object { $_.Id }) -join ','))
    foreach ($proc in $candidates) {
        if ((Get-LockedPackageFiles $out).Count -eq 0) { break }
        try {
            Stop-Process -Id $proc.Id -Force -ErrorAction Stop
            $lines.Add(("ELEVATE-STOPPED pid={0} name={1}" -f $proc.Id, $proc.ProcessName))
        }
        catch {
            $lines.Add(("ELEVATE-STOP-FAILED pid={0} {1}" -f $proc.Id, $_.Exception.GetType().Name))
        }
        Start-Sleep -Milliseconds 300
    }
    for ($i = 0; $i -lt 20; $i++) {
        if ((Get-LockedPackageFiles $out).Count -eq 0) { break }
        Start-Sleep -Milliseconds 250
    }
    $locked = @(Get-LockedPackageFiles $out)
    if ($locked.Count -eq 0) { $lines.Add('ELEVATE-UNLOCKED') }
    else { $lines.Add('ELEVATE-STILL-LOCKED ' + (($locked | ForEach-Object { $_.Name }) -join ',')) }
    return $lines
}
# 以管理员权限重新进入本脚本的 -ElevatedCleanup 模式；结果写临时文件回传（UAC 子进程无法重定向 stdout）。
function Invoke-ElevatedLockCleanup {
    $resultPath = Join-Path ([IO.Path]::GetTempPath()) ('coax-aot-cleanup-' + [Guid]::NewGuid().ToString('N') + '.txt')
    $command = "& '" + $scriptPath.Replace("'", "''") + "' -ElevatedCleanup -OutputDir '" +
        $out.Replace("'", "''") + "' -CleanupResult '" + $resultPath.Replace("'", "''") + "'"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    Write-Output 'ELEVATE-REQUEST 输出目录仍被占用；请在弹出的 UAC 窗口确认，以管理员权限结束残留进程'
    try {
        $proc = Start-Process -FilePath 'powershell.exe' `
            -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $encoded) `
            -Verb RunAs -Wait -PassThru -ErrorAction Stop
        Write-Output ("ELEVATE-EXIT {0}" -f $proc.ExitCode)
    }
    catch {
        Write-Output ("ELEVATE-CANCELLED {0}" -f $_.Exception.Message)
        return $false
    }
    if (Test-Path -LiteralPath $resultPath) {
        foreach ($line in @(Get-Content -LiteralPath $resultPath -ErrorAction SilentlyContinue)) {
            Write-Output $line
        }
        Remove-Item -LiteralPath $resultPath -Force -ErrorAction SilentlyContinue
    }
    return ((Get-LockedPackageFiles $out).Count -eq 0)
}

# 提权子进程只做清理，不发布；退出码以文件锁为准。
if ($ElevatedCleanup) {
    $cleanupLines = @(Invoke-LockCleanup)
    if (-not [string]::IsNullOrWhiteSpace($CleanupResult)) {
        try { Set-Content -LiteralPath $CleanupResult -Value $cleanupLines -Encoding UTF8 -ErrorAction Stop }
        catch { }
    }
    foreach ($line in $cleanupLines) { Write-Output $line }
    if ($cleanupLines -contains 'ELEVATE-UNLOCKED') { exit 0 }
    exit 3
}

$publishScript = Join-Path $desktop 'publish-aot.ps1'
$testProject = Join-Path $repo 'server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj'

if (-not (Test-Path $publishScript)) { Write-Output "MISSING-PROJECT $publishScript"; exit 2 }

# ── 未变跳过：源码时间戳 + 形态标记 + 产物齐备 ─────────────────────────────
# 宿主恒为必需：MCP 的 HTTP 监听由它承载，缺了 agent 侧注入的端点全部连不上。
# -SkipMockAgent 只决定 mock 是否必需。
$needMock = -not $SkipMockAgent.IsPresent
$required = @($exe, $hostExe, $superExe, $mailExe)
if ($needMock) { $required += $mockExe }
$missing = @($required | Where-Object { -not (Test-Path -LiteralPath $_) })
$formPath = Join-Path $repo "artifacts\.publish-form-$Runtime-aot.txt"
$haveForm = if (Test-Path -LiteralPath $formPath) { (Get-Content -LiteralPath $formPath -Raw).Trim() } else { '' }

# 源码时间戳只扫一次：启动目录的新鲜度与中间目录的新鲜度用同一份。
$newest = $null
if (-not $Force.IsPresent) {
    $roots = @((Join-Path $repo 'desktop'), (Join-Path $repo 'server\ChatACP.WorkerServer.Core'))
    $newest = Get-ChildItem $roots -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.cs', '.axaml', '.csproj', '.props', '.targets' -and $_.FullName -notmatch '\\(bin|obj)[^\\]*\\' } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
}
if ($missing.Count -eq 0 -and -not $Force.IsPresent) {
    $stamp = (Get-Item -LiteralPath $exe).LastWriteTimeUtc
    if ($newest -and $newest.LastWriteTimeUtc -gt $stamp) { $missing += "stale:$($newest.FullName)" }
    if ($haveForm -ne 'aot') { $missing += "form:$haveForm" }
}

# ── 中间目录：agent 先发到 stage，run-aot 只把最新产物复制到启动目录 ──
# stage 必须产物齐备、比源码新，并且比启动目录新；否则回落到正常发布。
$stage = ''
$copyFromStage = $false
if (-not [string]::IsNullOrWhiteSpace($StageDir)) {
    $stage = Remove-TrailingDirectorySeparator ([IO.Path]::GetFullPath($StageDir))
    if (-not (Test-Path -LiteralPath $stage)) { $stage = '' }
    if ($stage -and -not [string]::Equals($stage, $out, [StringComparison]::OrdinalIgnoreCase)) {
        $stageExe = Join-Path $stage 'Coax.Desktop.exe'
        $stageHost = Join-Path $stage 'Coax.AcpHost.exe'
        $stageMock = Join-Path $stage 'Coax.MockAgent.exe'
        $stageSuper = Join-Path $stage 'Coax.SuperAgent.exe'
        $stageMail = Join-Path $stage 'Coax.MailService.exe'
        $stageRequired = @($stageExe, $stageHost, $stageSuper, $stageMail)
        if ($needMock) { $stageRequired += $stageMock }
        $stageMissing = @($stageRequired | Where-Object { -not (Test-Path -LiteralPath $_) })
        if ($stageMissing.Count -gt 0) {
            Write-Output ("STAGE-INCOMPLETE {0} missing={1}" -f $stage, ($stageMissing -join ','))
        }
        else {
            $stageStamp = (Get-Item -LiteralPath $stageExe).LastWriteTimeUtc
            $stageFresh = (-not $newest) -or ($newest.LastWriteTimeUtc -le $stageStamp)
            if (-not $SkipSpike.IsPresent -and -not (Test-Path -LiteralPath "$stage-spike\Coax.Spike.exe")) {
                $stageFresh = $false
            }
            if ($stageFresh -and -not $Force.IsPresent) {
                $launchStamp = if (Test-Path -LiteralPath $exe) {
                    (Get-Item -LiteralPath $exe).LastWriteTimeUtc
                }
                else { [DateTime]::MinValue }
                if ($missing.Count -gt 0 -or $launchStamp -lt $stageStamp) { $copyFromStage = $true }
            }
        }
    }
}
$skipBuild = ($missing.Count -eq 0) -and (-not $Force.IsPresent) -and (-not $copyFromStage)

if (-not $skipBuild) {
    # 运行中的实例会锁住输出目录：默认只结束「本次输出目录」里的实例，等句柄释放。
    if (Test-Path -LiteralPath $out) {
        $locked = @(Get-LockedPackageFiles $out)
        if (-not $Kill.IsPresent -and -not $NoKill.IsPresent -and $locked.Count -eq 0) {
            # exe 未被锁时也可能有实例在跑（只读映射）：按镜像所在目录精确匹配，避免发布清理失败。
            $locked = @(Get-Process -Name $appNames -ErrorAction SilentlyContinue | Where-Object { Test-OutputInstance $_ })
        }
        if ($NoKill.IsPresent -and $locked.Count -gt 0) {
            Write-Output ("BUILD-BLOCKED locked={0}（-NoKill：不自动结束实例）" -f $locked.Count)
            exit 3
        }
        foreach ($proc in @(Get-Process -Name $appNames -ErrorAction SilentlyContinue)) {
            if (-not ($Kill.IsPresent -or (Test-OutputInstance $proc))) { continue }
            try {
                Stop-Process -Id $proc.Id -Force -ErrorAction Stop
                Write-Output "STOPPED pid=$($proc.Id) name=$($proc.ProcessName)"
            }
            catch { }
        }
        # 等本次输出目录里的实例退干净：进程退出后才释放 exe 的映射。
        for ($i = 0; $i -lt 40; $i++) {
            $running = @(Get-Process -Name $appNames -ErrorAction SilentlyContinue | Where-Object { Test-OutputInstance $_ })
            if ($running.Count -eq 0) { break }
            Start-Sleep -Milliseconds 250
        }
        # 提权实例的 Path 读不到，上面的匹配会漏掉它们；文件仍被映射时先按需申请提权清理，
        # 否则发布清理会以一串 Access denied 失败。
        $locked = @(Get-LockedPackageFiles $out)
        $elevateTried = $false
        if ($locked.Count -gt 0 -and $Elevate.IsPresent -and -not $NoKill.IsPresent) {
            $elevateTried = $true
            if (Test-IsElevated) {
                foreach ($line in @(Invoke-LockCleanup)) { Write-Output $line }
            }
            else {
                $null = Invoke-ElevatedLockCleanup
            }
            $locked = @(Get-LockedPackageFiles $out)
        }
        if ($locked.Count -gt 0) {
            $names = ($locked | ForEach-Object { $_.Name }) -join ','
            Write-Output ("BUILD-BLOCKED {0} 仍被占用（提权实例 / 无窗口残留进程；locked={1}）" -f $names, $locked.Count)
            if ($elevateTried) {
                Write-Output "提示：已尝试提权仍未解除；可手动结束残留进程或重启后再试"
            }
            else {
                Write-Output "提示：加 -Elevate 可请求管理员权限结束占用进程；或手动关闭 Coax 后重试"
            }
            exit 3
        }
    }
}

$verbosity = if ($Detailed) { 'n' } else { 'm' }
$started = Get-Date

if ($skipBuild) {
    Write-Output ("SKIP unchanged runtime={0} output={1}" -f $Runtime, $out)
}
elseif ($copyFromStage) {
    Write-Output ("STAGE-COPY {0} -> {1}" -f $stage, $out)
    try {
        if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force -ErrorAction Stop }
        New-Item -ItemType Directory -Force -Path $out | Out-Null
        Copy-Item -Path (Join-Path $stage '*') -Destination $out -Recurse -Force -ErrorAction Stop
        if (-not $SkipSpike.IsPresent -and (Test-Path -LiteralPath "$stage-spike")) {
            if (Test-Path -LiteralPath "$out-spike") { Remove-Item -LiteralPath "$out-spike" -Recurse -Force -ErrorAction Stop }
            Copy-Item -LiteralPath "$stage-spike" -Destination "$out-spike" -Recurse -Force -ErrorAction Stop
        }
        Set-Content -LiteralPath $formPath -Value 'aot' -NoNewline -Encoding ascii
    }
    catch {
        Write-Output ("STAGE-COPY-FAILED {0}" -f $_.Exception.Message)
        exit 3
    }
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

# MSBuild 增量发布可能复用旧 exe 的时间戳；对齐到本次完成时刻，避免源码扫描永远判过期。
if ((-not $skipBuild) -and (Test-Path -LiteralPath $exe)) {
    (Get-Item -LiteralPath $exe).LastWriteTime = Get-Date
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
