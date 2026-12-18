# COAX Automation — Primary 回合 AOT 校验闸门
#
# 用法：
#   pwsh -File scripts\automation\turn-aot-verify.ps1
#   由 automation 作业（trigger=turn）调用；手动运行不需要先设环境变量。
#
# 输入（AutomationService 注入，缺省时手动运行会从 turn-history 的 state.json 反查）：
#   CHATACP_WORKSPACE            工作区绝对路径
#   CHATACP_TURN_HISTORY_ROOT    影子仓库根目录
#   CHATACP_SHADOW_GIT           shadow.git
#   CHATACP_SHADOW_INDEX         shadow.index
#   CHATACP_SHADOW_STATE         state.json
#   CHATACP_SHADOW_AVAILABLE     1 / 0：0 = 非 Git 工作区或影子仓库尚未建立，必须 SKIP
#
# 行为：
#   1. 只读影子仓库：git --git-dir=<shadow.git> for-each-ref，取最新 refs/turns/*-end 的 commit/tree；
#      不 commit-tree / update-ref / gc，不写 shadow.index。
#   2. 指纹 = tree listing 去掉 .chatacp/validation/ 之后的 SHA256。脚本自己的日志 / 指纹文件
#      因此不会让每个回合都误判成「有变更」。
#   3. 指纹相同 → 打印 SKIP unchanged，exit 0。
#   4. 指纹不同 → 同步调用 desktop\build-aot-stage.ps1 -Runtime win-x64；成功才更新指纹，
#      失败保留旧指纹，下个回合重试。
#      同步执行沿用作业 ValidationSettings.TimeoutMs（默认 600s）；作业超时被杀时指纹不更新。
#   5. 不自动传 -Elevate（会弹 UAC）；产物被占用时如实记录退出码 3。
#
# 输出：
#   .chatacp/validation/aot-verify/last-fingerprint.txt
#   .chatacp/validation/aot-verify/last.md + <stamp>.md + index.ndjson
#   .chatacp/validation/aot-verify/build-<stamp>.log
#
# 退出码（沿用 build-aot.ps1）：
#   0 成功（含 SKIP）；1 发布 / 单测失败；2 缺工程；3 产物被占用。

$ErrorActionPreference = 'Stop'

$utf8 = [System.Text.UTF8Encoding]::new($false)
$workspace = $env:CHATACP_WORKSPACE
if ([string]::IsNullOrWhiteSpace($workspace)) {
    $workspace = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
}
$workspace = [System.IO.Path]::GetFullPath($workspace)

$verifyDir = Join-Path $workspace '.chatacp\validation\aot-verify'
[System.IO.Directory]::CreateDirectory($verifyDir) | Out-Null
$fingerprintPath = Join-Path $verifyDir 'last-fingerprint.txt'
$summaryPath = Join-Path $verifyDir 'last.md'
$indexPath = Join-Path $verifyDir 'index.ndjson'

function Write-Summary {
    param(
        [string]$Status,
        [string]$Detail,
        [string]$Ref,
        [string]$Tree,
        [string]$Fingerprint,
        [string]$Stage,
        [string]$LogPath,
        [string]$ExitCode
    )
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
    $lines = @(
        '# AOT verify',
        '',
        "- status: $Status",
        "- detail: $Detail",
        "- ref: $Ref",
        "- tree: $Tree",
        "- fingerprint: $Fingerprint",
        "- stage: $Stage",
        "- log: $LogPath",
        "- exitCode: $ExitCode",
        "- utc: $((Get-Date).ToUniversalTime().ToString('o'))"
    )
    $text = ($lines -join "`n") + "`n"
    [System.IO.File]::WriteAllText($summaryPath, $text, $utf8)
    # SKIP 每回合都会发生：只更新 last.md / index，不再堆一份 summary 归档。
    if ($Status -ne 'skip') {
        [System.IO.File]::WriteAllText((Join-Path $verifyDir "summary-$stamp.md"), $text, $utf8)
    }
    $entry = [ordered]@{
        ts          = (Get-Date).ToUniversalTime().ToString('o')
        status      = $Status
        detail      = $Detail
        ref         = $Ref
        tree        = $Tree
        fingerprint = $Fingerprint
        stage       = $Stage
        log         = $LogPath
        exitCode    = $ExitCode
    } | ConvertTo-Json -Compress
    [System.IO.File]::AppendAllText($indexPath, $entry + "`n", $utf8)
}

# 手动运行时没有注入：按 state.json 里的 workspace 找影子仓库，避免复制 WorkspaceKey 的哈希算法。
$historyRoot = $env:CHATACP_TURN_HISTORY_ROOT
$gitDir = $env:CHATACP_SHADOW_GIT
$statePath = $env:CHATACP_SHADOW_STATE
if ([string]::IsNullOrWhiteSpace($historyRoot)) {
    $baseDir = Join-Path $env:LOCALAPPDATA 'Coax\turn-history'
    if (Test-Path -LiteralPath $baseDir) {
        foreach ($dir in Get-ChildItem -LiteralPath $baseDir -Directory) {
            $candidate = Join-Path $dir.FullName 'state.json'
            if (-not (Test-Path -LiteralPath $candidate)) { continue }
            try {
                $state = [System.IO.File]::ReadAllText($candidate, $utf8) | ConvertFrom-Json
                if ($state.workspace) {
                    $stateWorkspace = [System.IO.Path]::GetFullPath($state.workspace).TrimEnd([char[]]@('\', '/'))
                    $targetWorkspace = $workspace.TrimEnd([char[]]@('\', '/'))
                    if ([string]::Equals($stateWorkspace, $targetWorkspace,
                            [StringComparison]::OrdinalIgnoreCase)) {
                        $historyRoot = $dir.FullName
                        break
                    }
                }
            } catch {
                # 损坏的 state.json 跳过，继续找下一份。
            }
        }
    }
}
if ([string]::IsNullOrWhiteSpace($historyRoot)) {
    $historyRoot = ''
} else {
    # 环境变量给了根目录时，派生其它路径；单独的 SHADOW_GIT / STATE 仍然优先。
    $historyRoot = [System.IO.Path]::GetFullPath($historyRoot)
    if ([string]::IsNullOrWhiteSpace($gitDir)) { $gitDir = Join-Path $historyRoot 'shadow.git' }
    if ([string]::IsNullOrWhiteSpace($statePath)) { $statePath = Join-Path $historyRoot 'state.json' }
}

$available = $env:CHATACP_SHADOW_AVAILABLE
if ([string]::IsNullOrWhiteSpace($available)) {
    $available = if ($historyRoot -and (Test-Path -LiteralPath $gitDir) -and
        (Test-Path -LiteralPath $statePath)) { '1' } else { '0' }
}
if ($available -ne '1' -or [string]::IsNullOrWhiteSpace($gitDir) -or
    -not (Test-Path -LiteralPath $gitDir)) {
    $detail = if ($historyRoot) { "shadow repo unavailable: $gitDir" } else { 'shadow repo not found for workspace' }
    Write-Output ("SKIP shadow-unavailable {0}" -f $detail)
    Write-Summary -Status 'skip' -Detail $detail -Ref '' -Tree '' -Fingerprint '' -Stage '' -LogPath '' -ExitCode '0'
    exit 0
}

# ── 只读影子仓库：最新 end ref 的 commit / tree ─────────────────────────────
$refs = @(& git "--git-dir=$gitDir" for-each-ref --sort=-refname `
        --format='%(refname)%09%(objectname)' refs/turns 2>&1)
if ($LASTEXITCODE -ne 0) {
    $detail = "for-each-ref failed exit=$LASTEXITCODE"
    Write-Output ("SKIP shadow-unreadable {0}" -f $detail)
    Write-Summary -Status 'skip' -Detail $detail -Ref '' -Tree '' -Fingerprint '' -Stage '' -LogPath '' -ExitCode '0'
    exit 0
}

$endRef = ''
$commit = ''
foreach ($line in $refs) {
    $text = [string]$line
    $parts = $text.Split([char]9)
    if ($parts.Count -lt 2) { continue }
    if (-not $parts[0].EndsWith('-end', [StringComparison]::Ordinal)) { continue }
    $endRef = $parts[0]
    $commit = $parts[1].Trim()
    break
}
if ([string]::IsNullOrWhiteSpace($commit)) {
    Write-Output 'SKIP no-turn-refs'
    Write-Summary -Status 'skip' -Detail 'no refs/turns/*-end' -Ref '' -Tree '' -Fingerprint '' -Stage '' -LogPath '' -ExitCode '0'
    exit 0
}

$tree = (& git "--git-dir=$gitDir" rev-parse "$commit^{tree}" 2>&1 | ForEach-Object { [string]$_ })
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($tree)) {
    $detail = "rev-parse tree failed exit=$LASTEXITCODE"
    Write-Output ("SKIP shadow-unreadable {0}" -f $detail)
    Write-Summary -Status 'skip' -Detail $detail -Ref $endRef -Tree '' -Fingerprint '' -Stage '' -LogPath '' -ExitCode '0'
    exit 0
}
$tree = $tree.Trim()

# 指纹：tree listing 排除 .chatacp/validation/（本脚本与验证日志的输出目录）。
$listing = @(& git "--git-dir=$gitDir" ls-tree -r $tree 2>&1)
if ($LASTEXITCODE -ne 0) {
    $detail = "ls-tree failed exit=$LASTEXITCODE"
    Write-Output ("SKIP shadow-unreadable {0}" -f $detail)
    Write-Summary -Status 'skip' -Detail $detail -Ref $endRef -Tree $tree -Fingerprint '' -Stage '' -LogPath '' -ExitCode '0'
    exit 0
}
$codeLines = New-Object System.Collections.Generic.List[string]
foreach ($line in $listing) {
    $text = [string]$line
    if ($text.Length -eq 0) { continue }
    $tab = $text.IndexOf([char]9)
    $path = if ($tab -ge 0) { $text.Substring($tab + 1) } else { $text }
    if ($path.StartsWith('.chatacp/validation/', [StringComparison]::Ordinal)) { continue }
    $codeLines.Add($text)
}
$sha = [System.Security.Cryptography.SHA256]::Create()
try {
    $bytes = $utf8.GetBytes(($codeLines -join "`n"))
    $fingerprint = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
} finally {
    $sha.Dispose()
}

# ── 指纹相同：不改任何东西，直接 SKIP ─────────────────────────────────────
$lastFingerprint = ''
if (Test-Path -LiteralPath $fingerprintPath) {
    $raw = [System.IO.File]::ReadAllText($fingerprintPath, $utf8)
    $first = ($raw -split "`n")[0]
    if ($first) { $lastFingerprint = $first.Trim() }
}
if ($lastFingerprint -eq $fingerprint) {
    Write-Output ("SKIP unchanged ref={0} tree={1} fingerprint={2}" -f $endRef, $tree, $fingerprint)
    Write-Summary -Status 'skip' -Detail 'unchanged' -Ref $endRef -Tree $tree -Fingerprint $fingerprint `
        -Stage '' -LogPath '' -ExitCode '0'
    exit 0
}

# ── 有变更：同步跑 AOT stage 发布 ──────────────────────────────────────────
$buildScript = Join-Path $workspace 'desktop\build-aot-stage.ps1'
if (-not (Test-Path -LiteralPath $buildScript)) {
    $detail = "missing project/build script: $buildScript"
    Write-Output ("AOT-VERIFY MISSING {0}" -f $detail)
    Write-Summary -Status 'missing' -Detail $detail -Ref $endRef -Tree $tree -Fingerprint $fingerprint `
        -Stage '' -LogPath '' -ExitCode '2'
    exit 2
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$buildLog = Join-Path $verifyDir "build-$stamp.log"
$stageLine = ''
$exitCode = 1
$output = @()
try {
    # 同步执行：作业预算由 ValidationSettings.TimeoutMs 控制，超时被杀时旧指纹保留。
    $output = @(& $buildScript -Runtime 'win-x64' 2>&1 | ForEach-Object { [string]$_ })
    $exitCode = $LASTEXITCODE
    [System.IO.File]::WriteAllLines($buildLog, $output, $utf8)
    foreach ($line in $output) { Write-Output $line }
    foreach ($line in $output) {
        $trim = $line.Trim()
        if ($trim.StartsWith('STAGE ', [StringComparison]::Ordinal)) {
            $stageLine = $trim
            break
        }
    }
} catch {
    $exitCode = 1
    $message = "STAGE-ERROR $($_.Exception.Message)"
    $output = @($message)
    [System.IO.File]::WriteAllLines($buildLog, $output, $utf8)
    Write-Output $message
}

if ($exitCode -eq 0) {
    [System.IO.File]::WriteAllText($fingerprintPath, $fingerprint + "`n", $utf8)
    Write-Output ("AOT-VERIFY PASSED ref={0} tree={1} fingerprint={2} stage='{3}' log={4}" -f `
            $endRef, $tree, $fingerprint, $stageLine, $buildLog)
    Write-Summary -Status 'passed' -Detail 'build-aot-stage.ps1' -Ref $endRef -Tree $tree `
        -Fingerprint $fingerprint -Stage $stageLine -LogPath $buildLog -ExitCode ([string]$exitCode)
} else {
    Write-Output ("AOT-VERIFY FAILED exit={0} ref={1} tree={2} fingerprint={3} stage='{4}' log={5}" -f `
            $exitCode, $endRef, $tree, $fingerprint, $stageLine, $buildLog)
    Write-Summary -Status 'failed' -Detail 'fingerprint kept for retry' -Ref $endRef -Tree $tree `
        -Fingerprint $fingerprint -Stage $stageLine -LogPath $buildLog -ExitCode ([string]$exitCode)
}
exit $exitCode
