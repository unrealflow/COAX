<#
产物解锁函数库（只定义函数，不执行动作）：build.ps1 与 run.ps1 共用。

分工：
    build.ps1  只解锁自己要写的产物（发布走 stage 目录、dev 走 bin）。
    run.ps1    只解锁最终目录 artifacts\win-x64，复制 stage 产物之前调用。

占用判据是「以读写方式独占打开失败」：只有真正持有句柄的实例才会挡住写入，
比按进程名判断更准。结束实例先按产物所在目录精确匹配，取不到 Path 的残留进程
留到第二轮兜底；普通权限结束不掉时按调用方授权走提权 taskkill。
#>

function Test-OutputLocked {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    try {
        $handle = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $handle.Dispose()
        return $false
    }
    catch [System.UnauthorizedAccessException] {
        # 只读 / 权限问题交给写入阶段报错，不当作「被实例占用」。
        return $false
    }
    catch {
        return $true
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

function Stop-Instance {
    param($Instance, [bool]$AllowElevate)
    try {
        Stop-Process -Id $Instance.Id -Force -ErrorAction Stop
        return "STOPPED pid=$($Instance.Id) name=$($Instance.ProcessName)"
    }
    catch {
        $firstError = $_.Exception.Message
    }
    # 提权启动的实例（早期 -Shot / 手工 run 的高权限进程）普通权限结束不掉：走 UAC 提权 taskkill。
    if (-not $AllowElevate) {
        return "STOP-FAILED pid=$($Instance.Id) name=$($Instance.ProcessName) err=$firstError"
    }
    try {
        $taskkill = Join-Path $env:SystemRoot 'System32\taskkill.exe'
        $helper = Start-Process -FilePath $taskkill -Verb RunAs -PassThru -Wait -WindowStyle Hidden `
            -ArgumentList '/F', '/PID', "$($Instance.Id)" -ErrorAction Stop
        return "STOPPED-ELEVATED pid=$($Instance.Id) name=$($Instance.ProcessName) taskkill=$($helper.ExitCode)"
    }
    catch {
        return "STOP-FAILED pid=$($Instance.Id) name=$($Instance.ProcessName) err=$firstError（提权失败：$($_.Exception.Message)）"
    }
}

# 结束之后句柄还会短暂存活（渲染线程收尾、映射文件延迟释放）：以「产物可写」为判据重试。
function Wait-OutputsUnlocked {
    param([string[]]$TargetFiles, [int]$Seconds)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        if (@($TargetFiles | Where-Object { Test-OutputLocked $_ }).Count -eq 0) {
            return $timer.Elapsed.TotalSeconds
        }
        if ($timer.Elapsed.TotalSeconds -ge $Seconds) { return -1 }
        Start-Sleep -Milliseconds 250
    }
}

<#
解锁一组产物路径。返回对象：
    Status    free（本来没被占用）/ unlocked（已结束占用者）/ blocked（-NoKill 或超时）
    Waited    等待解锁的实际秒数；blocked 为 -1
    Locked    blocked 时仍被占用的路径
    Messages  供调用方原样打印的进度行
- KillAll 无条件结束所有 Coax.Desktop / Coax.MockAgent（build.ps1 -Kill 的语义）。
#>
function Unlock-Outputs {
    param(
        [string[]]$Paths = @(),
        [switch]$NoKill,
        [switch]$NoElevate,
        [switch]$KillAll,
        [int]$WaitSeconds = 20
    )
    $messages = [System.Collections.Generic.List[string]]::new()
    $targetFiles = @($Paths | Where-Object { $_ -and (Test-Path -LiteralPath $_) })
    $locked = @($targetFiles | Where-Object { Test-OutputLocked $_ })
    if ($locked.Count -eq 0 -and (-not $KillAll)) {
        return [pscustomobject]@{ Status = 'free'; Waited = 0.0; Locked = @(); Messages = $messages }
    }
    if ($NoKill) {
        $messages.Add(("BUILD-BLOCKED locked={0}  （-NoKill：不自动结束实例）" -f (Format-LockedList $locked)))
        return [pscustomobject]@{ Status = 'blocked'; Waited = -1.0; Locked = $locked; Messages = $messages }
    }

    $allowElevate = -not $NoElevate.IsPresent
    $firstRound = [Math]::Max(1, [Math]::Min(8, $WaitSeconds))
    $lockedDirs = @($locked | ForEach-Object { Split-Path $_ -Parent } | Sort-Object -Unique)
    $fallback = @()
    foreach ($proc in @(Get-Process -Name 'Coax.Desktop', 'Coax.MockAgent' -ErrorAction SilentlyContinue)) {
        $exe = $null
        try { $exe = $proc.Path } catch { }
        if (-not $exe) { $fallback += $proc; continue }
        if ($KillAll -or ($lockedDirs -contains (Split-Path $exe -Parent))) {
            $messages.Add((Stop-Instance -Instance $proc -AllowElevate $allowElevate))
        }
    }
    $waited = Wait-OutputsUnlocked -TargetFiles $targetFiles -Seconds $firstRound
    if ($waited -lt 0) {
        foreach ($proc in $fallback) {
            $messages.Add((Stop-Instance -Instance $proc -AllowElevate $allowElevate))
        }
        $waited = Wait-OutputsUnlocked -TargetFiles $targetFiles -Seconds ([Math]::Max(1, $WaitSeconds - $firstRound))
    }
    if ($waited -lt 0) {
        $still = @($targetFiles | Where-Object { Test-OutputLocked $_ })
        $messages.Add(("BUILD-BLOCKED locked={0}  （{1} s 内未解锁，可能被其它进程占用）" -f (Format-LockedList $still), $WaitSeconds))
        return [pscustomobject]@{ Status = 'blocked'; Waited = -1.0; Locked = $still; Messages = $messages }
    }
    $messages.Add(("UNLOCKED waited={0:N1}s" -f $waited))
    return [pscustomobject]@{ Status = 'unlocked'; Waited = $waited; Locked = @(); Messages = $messages }
}
