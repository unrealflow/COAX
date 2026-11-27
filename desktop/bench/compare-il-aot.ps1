<#
.SYNOPSIS
    IL 发布包与 NativeAOT 发布包的四维可重复对比（包体 / 启动 / 内存 / 运行效率）。

.DESCRIPTION
    只读取两个发布目录并启动其中的可执行文件，不编译、不改任何产品文件。
    输出 JSON（结构化，含完整命令与原始样本）+ Markdown（汇总表 + 明细表）。

    四个维度：
      1) 包体大小  发布目录总字节、主 exe 字节、单文件形态下的单文件字节。
      2) 启动时间  启动 -Runs 次，优先 WaitForInputIdle 判就绪；失败退固定就绪探针。
                   输出每次样本、最小值、中位数。
      3) 运行内存  进程就绪后稳定运行 -MemorySettleSeconds 秒，再按间隔采样
                   WorkingSet64 / PrivateMemorySize64 / PagedMemorySize64，输出均值与峰值。
      4) 运行效率  调用目标目录里的 Coax.Spike.exe 跑零额度 headless 场景（默认 r1），
                   测总耗时与 CPU 时间。目录里没有 Coax.Spike.exe 时直接失败退出，
                   不产出任何替代数据。

.PARAMETER IlDir
    IL 形态发布目录（例如 artifacts\win-x64）。

.PARAMETER AotDir
    NativeAOT 形态发布目录（例如 artifacts\win-x64-aot）。

.PARAMETER Runs
    启动时间采样次数，默认 5。

.PARAMETER OutFile
    JSON 输出路径；同名 .md 写在旁边。省略时写到
    <repo>\artifacts\bench\compare-il-aot-<时间戳>.json。

.PARAMETER AppExe
    主程序文件名，默认 Coax.Desktop.exe。

.PARAMETER SpikeExe
    headless 场景运行器文件名，默认 Coax.Spike.exe。先在发布目录里找，
    找不到再找 <发布目录>-spike（publish.ps1 / publish-aot.ps1 的默认落点）。

.PARAMETER AppArgs
    启动主程序时追加的参数（空白分隔），默认 --mock（零额度）。
    不想抢前台可传 '--mock --shot-quiet'。

.PARAMETER Scenario
    Coax.Spike 的场景名，默认 r1（28 项本地断言，零额度、无残留进程）。
    r3 / r1r3 覆盖面更大，但 R3 的 leader spawn 用例会留下 Coax.MockAgent 子进程，
    需要手动清理；要用它就在跑完后自己收尾。

.PARAMETER ReadyTimeoutMs
    WaitForInputIdle 的上限，默认 30000。

.PARAMETER ReadyProbeMs
    WaitForInputIdle 失败后的固定就绪探针时长，默认 2000。

.PARAMETER MemorySettleSeconds
    内存采样前的稳定运行时长，默认 10。

.PARAMETER MemorySamples
    内存采样次数，默认 5。

.PARAMETER MemorySampleIntervalMs
    内存采样间隔，默认 1000。

.PARAMETER EfficiencyRuns
    效率场景重复次数，默认 3（每次都是新进程，取中位数）。

.PARAMETER IgnoreRunningInstance
    忽略「已有同名进程在跑」的检查。单实例转发会让启动样本变成「转发退出」，
    数据不可用，所以默认只要有实例在跑就直接失败。

.PARAMETER AllowAnyScenario
    允许 Coax.Spike 使用未知场景名。默认只放行 R 系列（r1 / r2 / r3 / r1r2 / r1r3 / r1r2r3，
    源码注释写明「零额度、不起 agent 进程」）；其它名字可能是真实额度场景，也可能是
    完全不匹配任何分支的拼写错误——后者会让 Spike 什么都不跑却打出 RESULT: PASS，
    把效率数据变成假的，所以默认拦住。

.EXAMPLE
    pwsh -File desktop\bench\compare-il-aot.ps1 `
        -IlDir artifacts\win-x64 -AotDir artifacts\win-x64-aot -Runs 5

.EXAMPLE
    pwsh -File desktop\bench\compare-il-aot.ps1 `
        -IlDir artifacts\win-x64 -AotDir artifacts\win-x64-aot `
        -Runs 3 -AppArgs '--mock --shot-quiet' -OutFile artifacts\bench\pair.json

.NOTES
    退出码：0 成功；2 参数/路径不合法；3 缺主 exe；4 缺 Coax.Spike.exe（无 headless 能力）；
    5 启动无有效样本；6 内存采样失败；7 效率场景失败；8 已有实例在运行；9 未预期异常。
#>
#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$IlDir,
    [Parameter(Mandatory = $true)][string]$AotDir,
    [int]$Runs = 5,
    [string]$OutFile,
    [string]$AppExe = 'Coax.Desktop.exe',
    [string]$SpikeExe = 'Coax.Spike.exe',
    [string]$AppArgs = '--mock',
    [string]$Scenario = 'r1',
    [int]$ReadyTimeoutMs = 30000,
    [int]$ReadyProbeMs = 2000,
    [int]$MemorySettleSeconds = 10,
    [int]$MemorySamples = 5,
    [int]$MemorySampleIntervalMs = 1000,
    [int]$EfficiencyRuns = 3,
    [int]$EfficiencyTimeoutSeconds = 300,
    [switch]$IgnoreRunningInstance,
    [switch]$AllowAnyScenario
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# 失败用异常往上抛，统一在脚本末尾的 trap 里打印并退出，
# 这样无论在哪一步失败，临时目录都能在 finally/清理函数里收回。
class CoaxBenchFailure : System.Exception {
    [int]$Code
    CoaxBenchFailure([int]$code, [string]$message) : base($message) { $this.Code = $code }
}

# 供清理函数使用；真正创建在后面。
$script:traceRoot = $null
$script:spikeCwd = $null

# ───────────────────────────── 基础设施 ─────────────────────────────

function Fail {
    param([int]$Code, [string]$Message)
    throw [CoaxBenchFailure]::new($Code, $Message)
}

function Invoke-BenchCleanup {
    $tempRoot = $null
    try { $tempRoot = (Resolve-Path -LiteralPath $env:TEMP).Path } catch { return }

    foreach ($dir in @($script:traceRoot, $script:spikeCwd)) {
        if ([string]::IsNullOrWhiteSpace($dir)) { continue }
        if (-not (Test-Path -LiteralPath $dir)) { continue }
        try {
            $resolved = (Resolve-Path -LiteralPath $dir).Path
            if ($resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and $resolved -ne $tempRoot) {
                Remove-Item -LiteralPath $resolved -Recurse -Force
            }
        }
        catch { }
    }
}

trap {
    $ex = $_.Exception
    Invoke-BenchCleanup
    if ($ex -is [CoaxBenchFailure]) {
        [Console]::Error.WriteLine("FAIL($($ex.Code)) $($ex.Message)")
        exit $ex.Code
    }
    [Console]::Error.WriteLine("FAIL(9) 未预期异常：$($ex.GetType().Name): $($ex.Message)")
    [Console]::Error.WriteLine($_.ScriptStackTrace)
    exit 9
}

function Write-Step {
    param([string]$Message)
    Write-Host "[bench] $Message"
}

function Get-Median {
    param([double[]]$Values)
    if ($null -eq $Values -or $Values.Count -eq 0) { return $null }
    $sorted = [double[]]($Values | Sort-Object)
    $n = $sorted.Count
    if ($n % 2 -eq 1) { return $sorted[($n - 1) / 2] }
    return ($sorted[$n / 2 - 1] + $sorted[$n / 2]) / 2.0
}

function Get-Mean {
    param([double[]]$Values)
    if ($null -eq $Values -or $Values.Count -eq 0) { return $null }
    $sum = 0.0
    foreach ($v in $Values) { $sum += $v }
    return $sum / $Values.Count
}

function Get-Max {
    param([double[]]$Values)
    if ($null -eq $Values -or $Values.Count -eq 0) { return $null }
    $m = $Values[0]
    foreach ($v in $Values) { if ($v -gt $m) { $m = $v } }
    return $m
}

function Get-Min {
    param([double[]]$Values)
    if ($null -eq $Values -or $Values.Count -eq 0) { return $null }
    $m = $Values[0]
    foreach ($v in $Values) { if ($v -lt $m) { $m = $v } }
    return $m
}

function Format-Ms {
    param($Value)
    if ($null -eq $Value) { return 'n/a' }
    return ('{0:N1}' -f [double]$Value)
}

function Format-MiB {
    param($Bytes)
    if ($null -eq $Bytes) { return 'n/a' }
    return ('{0:N2}' -f ([double]$Bytes / 1MB))
}

function Format-Delta {
    param($A, $B)
    if ($null -eq $A -or $null -eq $B -or [double]$A -eq 0) { return 'n/a' }
    return ('{0:+0.0;-0.0;0.0}%' -f ((($B - $A) / [double]$A) * 100.0))
}

# ───────────────────────────── 目标校验 ─────────────────────────────

function Resolve-Target {
    param([string]$Label, [string]$Dir, [string]$ExeName, [string]$SpikeName)

    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Dir)
    if (-not (Test-Path -LiteralPath $resolved -PathType Container)) {
        Fail 2 "$Label 目录不存在：$resolved"
    }

    $exe = Join-Path $resolved $ExeName
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
        Fail 3 "$Label 目录缺少主程序 $ExeName：$resolved"
    }

    $spike = Join-Path $resolved $SpikeName
    if (-not (Test-Path -LiteralPath $spike -PathType Leaf)) {
        # 发布脚本把 Spike 放在主包外的 <dir>-spike：它的依赖不该计入包体统计。
        $candidate = Join-Path "$resolved-spike" $SpikeName
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $spike = $candidate }
    }
    if (-not (Test-Path -LiteralPath $spike -PathType Leaf)) {
        Fail 4 ("$Label 目录缺少 headless 运行器 $SpikeName：$resolved" +
            "`n        也查过 $resolved-spike。没有它就无法测量运行效率；本脚本不会编造数据。" +
            "`n        请用 publish.ps1 / publish-aot.ps1 发布（会一并产出 -spike 目录）。")
    }

    [pscustomobject]@{
        Label = $Label
        Dir   = $resolved
        Exe   = $exe
        Spike = $spike
    }
}

function Assert-NoRunningInstance {
    param([string]$ExePath)

    if ($IgnoreRunningInstance) { return }

    $name = [System.IO.Path]::GetFileNameWithoutExtension($ExePath)
    $live = @(Get-Process -Name $name -ErrorAction SilentlyContinue)
    if ($live.Count -gt 0) {
        $pids = ($live | ForEach-Object { $_.Id }) -join ','
        Fail 8 ("已有 $name 实例在运行（pid=$pids）。Coax 是单实例程序，" +
            "第二次启动会把参数转发给已有窗口后立刻退出，启动样本会变成转发耗时。" +
            "`n        请先关闭该实例，或用 -IgnoreRunningInstance 明确接受这一偏差。")
    }
}

# ───────────────────────────── 1) 包体大小 ─────────────────────────────

function Measure-Size {
    param([string]$Dir, [string]$ExeName)

    $all = @(Get-ChildItem -LiteralPath $Dir -Recurse -File -ErrorAction Stop)
    if ($all.Count -eq 0) { Fail 5 "目录里没有任何文件：$Dir" }

    $totalBytes = 0L
    foreach ($f in $all) { $totalBytes += $f.Length }

    $rootFiles = @(Get-ChildItem -LiteralPath $Dir -File)
    $rootExes = @($rootFiles | Where-Object { $_.Extension -eq '.exe' })
    $rootDlls = @($rootFiles | Where-Object { $_.Extension -eq '.dll' })

    $exePath = Join-Path $Dir $ExeName
    $exeBytes = (Get-Item -LiteralPath $exePath).Length

    $subdirBytes = 0L
    foreach ($f in $all) {
        if ($f.DirectoryName -ne (Resolve-Path -LiteralPath $Dir).Path) { $subdirBytes += $f.Length }
    }

    # 单文件形态：根目录只有这一个 exe、且根目录没有托管 dll。
    # NativeAOT 的原生单体 exe 天然满足这个判据（副作用目录如 conpty\ 仍在子目录里）。
    $singleFile = ($rootExes.Count -eq 1) -and ($rootDlls.Count -eq 0)
    $singleFileBytes = if ($singleFile) { $exeBytes } else { $null }

    [pscustomobject]@{
        dir            = $Dir
        unit           = 'bytes'
        totalBytes     = $totalBytes
        totalMiB       = [math]::Round($totalBytes / 1MB, 3)
        totalFiles     = $all.Count
        exeName        = $ExeName
        exeBytes       = $exeBytes
        exeMiB         = [math]::Round($exeBytes / 1MB, 3)
        rootExeCount   = $rootExes.Count
        rootDllBytes   = if ($rootDlls.Count -gt 0) { ($rootDlls | Measure-Object -Property Length -Sum).Sum } else { 0 }
        subdirBytes    = $subdirBytes
        singleFile     = $singleFile
        singleFileBytes = $singleFileBytes
    }
}

# ───────────────────────────── 进程启动与就绪 ─────────────────────────────

function Start-TargetProcess {
    param(
        [string]$ExePath,
        [string]$WorkingDirectory,
        [string[]]$Arguments,
        [hashtable]$Environment,
        [bool]$Redirect
    )

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $ExePath
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $false
    foreach ($a in $Arguments) {
        if (-not [string]::IsNullOrWhiteSpace($a)) { $psi.ArgumentList.Add($a) }
    }
    if ($null -ne $Environment) {
        foreach ($key in $Environment.Keys) { $psi.Environment[$key] = [string]$Environment[$key] }
    }
    if ($Redirect) {
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.RedirectStandardInput = $true
    }

    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) { Fail 9 "进程启动返回空：$ExePath" }
    $clock.Stop()
    [pscustomobject]@{
        Process = $proc
        Clock   = [System.Diagnostics.Stopwatch]::StartNew()
        LaunchMs = $clock.Elapsed.TotalMilliseconds
    }
}

function Wait-Ready {
    param(
        [System.Diagnostics.Process]$Process,
        [System.Diagnostics.Stopwatch]$Clock,
        [int]$TimeoutMs,
        [int]$ProbeMs
    )

    $method = 'WaitForInputIdle'
    $idle = $false
    try {
        $idle = $Process.WaitForInputIdle($TimeoutMs)
    }
    catch {
        $idle = $false
    }

    if ($Process.HasExited) {
        $Clock.Stop()
        return [pscustomobject]@{ Ready = $false; Method = 'exited'; Ms = $Clock.Elapsed.TotalMilliseconds }
    }

    if (-not $idle) {
        Start-Sleep -Milliseconds $ProbeMs
        $method = 'fixed-probe'
        if ($Process.HasExited) {
            $Clock.Stop()
            return [pscustomobject]@{ Ready = $false; Method = 'exited-after-probe'; Ms = $Clock.Elapsed.TotalMilliseconds }
        }
    }

    $Clock.Stop()
    [pscustomobject]@{ Ready = $true; Method = $method; Ms = $Clock.Elapsed.TotalMilliseconds }
}

function Stop-TargetProcess {
    param([System.Diagnostics.Process]$Process)

    if ($null -eq $Process) { return }
    try {
        if (-not $Process.HasExited) {
            $Process.Kill($true)
            $null = $Process.WaitForExit(10000)
        }
    }
    catch {
        # 已经退出或没有权限：都不该让测量流程崩掉。
    }
    finally {
        try { $Process.Dispose() } catch { }
    }
}

function Read-StartTrace {
    param([string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }

    $lines = @(Get-Content -LiteralPath $Path -ErrorAction SilentlyContinue)
    if ($lines.Count -eq 0) { return $null }

    $wanted = @('first.frame', 'window.opened', 'window.idle', 'window.content.visible')
    $found = [ordered]@{}
    foreach ($line in $lines) {
        $parts = $line -split "`t"
        if ($parts.Count -lt 3) { continue }
        $ms = 0.0
        if (-not [double]::TryParse($parts[0], [ref]$ms)) { continue }
        $stage = $parts[2]
        if ($wanted -contains $stage -and -not $found.Contains($stage)) { $found[$stage] = $ms }
    }
    if ($found.Count -eq 0) { return $null }
    return $found
}

# ───────────────────────────── 2) 启动时间 ─────────────────────────────

function Measure-Startup {
    param(
        [pscustomobject]$Target,
        [int]$Count,
        [string[]]$AppArgList,
        [int]$TimeoutMs,
        [int]$ProbeMs,
        [string]$TraceRoot
    )

    $samples = [System.Collections.Generic.List[double]]::new()
    $details = [System.Collections.Generic.List[object]]::new()
    $exited = 0

    for ($i = 1; $i -le $Count; $i++) {
        $tracePath = Join-Path $TraceRoot ("start-{0}-{1}.tsv" -f $Target.Label, $i)
        $envs = @{ 'COAX_START_TRACE' = $tracePath }
        $started = $null
        try {
            $started = Start-TargetProcess -ExePath $Target.Exe -WorkingDirectory $Target.Dir `
                -Arguments $AppArgList -Environment $envs -Redirect $false
            $ready = Wait-Ready -Process $started.Process -Clock $started.Clock -TimeoutMs $TimeoutMs -ProbeMs $ProbeMs

            $trace = Read-StartTrace -Path $tracePath
            $firstFrameMs = $null
            if ($null -ne $trace) {
                foreach ($key in @('first.frame', 'window.opened', 'window.idle', 'window.content.visible')) {
                    if ($trace.Contains($key)) { $firstFrameMs = $trace[$key]; break }
                }
            }

            if ($ready.Ready) {
                $samples.Add($ready.Ms)
                $details.Add([ordered]@{
                        index         = $i
                        valid         = $true
                        readyMethod   = $ready.Method
                        startupMs     = [math]::Round($ready.Ms, 3)
                        traceFirstFrameMs = if ($null -ne $firstFrameMs) { [math]::Round([double]$firstFrameMs, 3) } else { $null }
                        note          = ''
                    })
                Write-Step ("{0} 启动样本 #{1}: {2:N1} ms ({3})" -f $Target.Label, $i, $ready.Ms, $ready.Method)
            }
            else {
                $exited++
                $details.Add([ordered]@{
                        index         = $i
                        valid         = $false
                        readyMethod   = $ready.Method
                        startupMs     = $null
                        traceFirstFrameMs = $null
                        note          = '进程在就绪前退出（常见原因：已有实例在跑导致转发后退出）'
                    })
                Write-Step ("{0} 启动样本 #{1}: 无效（{2}）" -f $Target.Label, $i, $ready.Method)
            }
        }
        finally {
            if ($null -ne $started) { Stop-TargetProcess -Process $started.Process }
            Start-Sleep -Milliseconds 400
        }
    }

    if ($samples.Count -eq 0) {
        Fail 5 ("$($Target.Label) 启动测量没有任何有效样本（$exited/$Count 次在就绪前退出）。" +
            "先确认没有其它实例在运行，或放宽 -ReadyTimeoutMs。")
    }

    [pscustomobject]@{
        command = ('"{0}" {1}' -f $Target.Exe, ($AppArgList -join ' ')).Trim()
        unit    = 'ms'
        attempts = $Count
        validSamples = $samples.Count
        samples = $details
        valuesMs = @($samples | ForEach-Object { [math]::Round($_, 3) })
        minMs    = [math]::Round((Get-Min -Values $samples.ToArray()), 3)
        medianMs = [math]::Round((Get-Median -Values $samples.ToArray()), 3)
        maxMs    = [math]::Round((Get-Max -Values $samples.ToArray()), 3)
    }
}

# ───────────────────────────── 3) 运行内存 ─────────────────────────────

function Measure-Memory {
    param(
        [pscustomobject]$Target,
        [string[]]$AppArgList,
        [int]$TimeoutMs,
        [int]$ProbeMs,
        [int]$SettleSeconds,
        [int]$SampleCount,
        [int]$IntervalMs
    )

    $started = Start-TargetProcess -ExePath $Target.Exe -WorkingDirectory $Target.Dir `
        -Arguments $AppArgList -Environment $null -Redirect $false

    try {
        $ready = Wait-Ready -Process $started.Process -Clock $started.Clock -TimeoutMs $TimeoutMs -ProbeMs $ProbeMs
        if (-not $ready.Ready) {
            Fail 6 ("$($Target.Label) 内存采样前进程就在就绪前退出（{0}）。" -f $ready.Method)
        }

        Write-Step ("{0} 稳定运行 {1} s 后开始内存采样…" -f $Target.Label, $SettleSeconds)
        Start-Sleep -Seconds $SettleSeconds

        $rows = [System.Collections.Generic.List[object]]::new()
        for ($i = 1; $i -le $SampleCount; $i++) {
            $started.Process.Refresh()
            if ($started.Process.HasExited) {
                Fail 6 ("$($Target.Label) 内存在第 $i 次采样前进程已退出（exit={0}）。" -f $started.Process.ExitCode)
            }
            $rows.Add([ordered]@{
                    index                = $i
                    workingSet64         = $started.Process.WorkingSet64
                    privateMemorySize64  = $started.Process.PrivateMemorySize64
                    pagedMemorySize64    = $started.Process.PagedMemorySize64
                })
            Write-Step ("{0} 内存样本 #{1}: WS={2:N1} MiB  Private={3:N1} MiB  Paged={4:N1} MiB" -f `
                $Target.Label, $i, ($started.Process.WorkingSet64 / 1MB),
                ($started.Process.PrivateMemorySize64 / 1MB), ($started.Process.PagedMemorySize64 / 1MB))
            if ($i -lt $SampleCount) { Start-Sleep -Milliseconds $IntervalMs }
        }

        $ws = [double[]]@($rows | ForEach-Object { [double]$_.workingSet64 })
        $priv = [double[]]@($rows | ForEach-Object { [double]$_.privateMemorySize64 })
        $paged = [double[]]@($rows | ForEach-Object { [double]$_.pagedMemorySize64 })

        [pscustomobject]@{
            command        = ('"{0}" {1}' -f $Target.Exe, ($AppArgList -join ' ')).Trim()
            unit           = 'bytes'
            settleSeconds  = $SettleSeconds
            sampleIntervalMs = $IntervalMs
            samples        = $rows
            workingSet64   = [ordered]@{
                meanBytes = [math]::Round((Get-Mean -Values $ws), 0)
                peakBytes = [math]::Round((Get-Max -Values $ws), 0)
                meanMiB   = [math]::Round((Get-Mean -Values $ws) / 1MB, 3)
                peakMiB   = [math]::Round((Get-Max -Values $ws) / 1MB, 3)
            }
            privateMemorySize64 = [ordered]@{
                meanBytes = [math]::Round((Get-Mean -Values $priv), 0)
                peakBytes = [math]::Round((Get-Max -Values $priv), 0)
                meanMiB   = [math]::Round((Get-Mean -Values $priv) / 1MB, 3)
                peakMiB   = [math]::Round((Get-Max -Values $priv) / 1MB, 3)
            }
            pagedMemorySize64 = [ordered]@{
                meanBytes = [math]::Round((Get-Mean -Values $paged), 0)
                peakBytes = [math]::Round((Get-Max -Values $paged), 0)
                meanMiB   = [math]::Round((Get-Mean -Values $paged) / 1MB, 3)
                peakMiB   = [math]::Round((Get-Max -Values $paged) / 1MB, 3)
            }
        }
    }
    finally {
        Stop-TargetProcess -Process $started.Process
        Start-Sleep -Milliseconds 400
    }
}

# ───────────────────────────── 4) 运行效率 ─────────────────────────────

function Measure-Efficiency {
    param(
        [pscustomobject]$Target,
        [string]$ScenarioName,
        [int]$Count,
        [string]$WorkingDirectory,
        [int]$TimeoutSeconds
    )

    $totals = [System.Collections.Generic.List[double]]::new()
    $cpus = [System.Collections.Generic.List[double]]::new()
    $details = [System.Collections.Generic.List[object]]::new()

    $argList = @($ScenarioName, $WorkingDirectory)
    $commandText = ('"{0}" {1} "{2}"' -f $Target.Spike, $ScenarioName, $WorkingDirectory)

    for ($i = 1; $i -le $Count; $i++) {
        $started = $null
        try {
            $started = Start-TargetProcess -ExePath $Target.Spike -WorkingDirectory $WorkingDirectory `
                -Arguments $argList -Environment $null -Redirect $true
            $proc = $started.Process
            try { $proc.StandardInput.Close() } catch { }

            $outTask = $proc.StandardOutput.ReadToEndAsync()
            $errTask = $proc.StandardError.ReadToEndAsync()

            $finished = $proc.WaitForExit($TimeoutSeconds * 1000)
            if (-not $finished) {
                try { $proc.Kill($true) } catch { }
                Fail 7 ("$($Target.Label) 效率场景 '$ScenarioName' 超过 $TimeoutSeconds s 未结束。")
            }

            $stdout = $outTask.GetAwaiter().GetResult()
            $stderr = $errTask.GetAwaiter().GetResult()
            $totalMs = $started.Clock.Elapsed.TotalMilliseconds
            $cpuMs = $proc.TotalProcessorTime.TotalMilliseconds
            $exit = $proc.ExitCode

            $pass = $stdout -match '(?m)^RESULT: PASS\s*$'
            $details.Add([ordered]@{
                    index        = $i
                    exitCode     = $exit
                    resultPass   = $pass
                    totalMs      = [math]::Round($totalMs, 3)
                    cpuMs        = [math]::Round($cpuMs, 3)
                    stderrTail   = if ([string]::IsNullOrWhiteSpace($stderr)) { '' } else { $stderr.Trim() }
                })

            if ($exit -ne 0 -or -not $pass) {
                $tail = ($stdout -split "`n" | Select-Object -Last 12) -join "`n"
                Fail 7 ("$($Target.Label) 效率场景 '$ScenarioName' 失败：exit=$exit，RESULT: PASS 未出现。" +
                    "`n        输出尾部：`n$tail" +
                    $(if ([string]::IsNullOrWhiteSpace($stderr)) { '' } else { "`n        stderr：`n$stderr" }))
            }

            $totals.Add($totalMs)
            $cpus.Add($cpuMs)
            Write-Step ("{0} 效率样本 #{1}: 总耗时 {2:N1} ms, CPU {3:N1} ms" -f $Target.Label, $i, $totalMs, $cpuMs)
        }
        finally {
            if ($null -ne $started) { Stop-TargetProcess -Process $started.Process }
        }
    }

    [pscustomobject]@{
        command          = $commandText
        unit             = 'ms'
        scenario         = $ScenarioName
        workingDirectory = $WorkingDirectory
        attempts         = $Count
        samples          = $details
        totalMsValues    = @($totals | ForEach-Object { [math]::Round($_, 3) })
        cpuMsValues      = @($cpus | ForEach-Object { [math]::Round($_, 3) })
        medianTotalMs    = [math]::Round((Get-Median -Values $totals.ToArray()), 3)
        minTotalMs       = [math]::Round((Get-Min -Values $totals.ToArray()), 3)
        maxTotalMs       = [math]::Round((Get-Max -Values $totals.ToArray()), 3)
        medianCpuMs      = [math]::Round((Get-Median -Values $cpus.ToArray()), 3)
        minCpuMs         = [math]::Round((Get-Min -Values $cpus.ToArray()), 3)
        maxCpuMs         = [math]::Round((Get-Max -Values $cpus.ToArray()), 3)
    }
}

# ───────────────────────────── 汇总输出 ─────────────────────────────

function New-SummaryMarkdown {
    param([pscustomobject]$Result)

    $il = $Result.targets.il
    $aot = $Result.targets.aot
    $sb = [System.Text.StringBuilder]::new()

    $null = $sb.AppendLine('# IL vs NativeAOT 对比')
    $null = $sb.AppendLine()
    $null = $sb.AppendLine(('- 生成时间：{0}' -f $Result.generatedAt))
    $null = $sb.AppendLine(('- 启动采样：{0} 次；内存稳定 {1} s 后采样 {2} 次 × {3} ms；效率场景 `{4}` × {5} 次' -f `
                $Result.runs, $Result.options.memorySettleSeconds, $Result.options.memorySamples, `
                $Result.options.memorySampleIntervalMs, $Result.options.scenario, $Result.options.efficiencyRuns))
    $null = $sb.AppendLine(('- 环境：{0} / {1} / {2} 逻辑核' -f $Result.environment.os, $Result.environment.pwsh, $Result.environment.cpuCount))
    $null = $sb.AppendLine()

    $null = $sb.AppendLine('## 汇总')
    $null = $sb.AppendLine()
    $null = $sb.AppendLine('| 指标 | IL | AOT | 差值 | 单位 |')
    $null = $sb.AppendLine('|---|---:|---:|---:|---|')

    $null = $sb.AppendLine(('| 包体总大小 | {0} | {1} | {2} | MiB |' -f `
                (Format-MiB $il.size.totalBytes), (Format-MiB $aot.size.totalBytes), `
                (Format-Delta $il.size.totalBytes $aot.size.totalBytes)))
    $null = $sb.AppendLine(('| 主 exe | {0} | {1} | {2} | MiB |' -f `
                (Format-MiB $il.size.exeBytes), (Format-MiB $aot.size.exeBytes), `
                (Format-Delta $il.size.exeBytes $aot.size.exeBytes)))
    $null = $sb.AppendLine(('| 单文件 | {0} | {1} | {2} | MiB |' -f `
                (Format-MiB $il.size.singleFileBytes), (Format-MiB $aot.size.singleFileBytes), `
                (Format-Delta $il.size.singleFileBytes $aot.size.singleFileBytes)))
    $null = $sb.AppendLine(('| 启动中位数 | {0} | {1} | {2} | ms |' -f `
                (Format-Ms $il.startup.medianMs), (Format-Ms $aot.startup.medianMs), `
                (Format-Delta $il.startup.medianMs $aot.startup.medianMs)))
    $null = $sb.AppendLine(('| 启动最小值 | {0} | {1} | {2} | ms |' -f `
                (Format-Ms $il.startup.minMs), (Format-Ms $aot.startup.minMs), `
                (Format-Delta $il.startup.minMs $aot.startup.minMs)))
    $null = $sb.AppendLine(('| WorkingSet 均值 | {0} | {1} | {2} | MiB |' -f `
                (Format-MiB $il.memory.workingSet64.meanBytes), (Format-MiB $aot.memory.workingSet64.meanBytes), `
                (Format-Delta $il.memory.workingSet64.meanBytes $aot.memory.workingSet64.meanBytes)))
    $null = $sb.AppendLine(('| WorkingSet 峰值 | {0} | {1} | {2} | MiB |' -f `
                (Format-MiB $il.memory.workingSet64.peakBytes), (Format-MiB $aot.memory.workingSet64.peakBytes), `
                (Format-Delta $il.memory.workingSet64.peakBytes $aot.memory.workingSet64.peakBytes)))
    $null = $sb.AppendLine(('| Private 均值 | {0} | {1} | {2} | MiB |' -f `
                (Format-MiB $il.memory.privateMemorySize64.meanBytes), (Format-MiB $aot.memory.privateMemorySize64.meanBytes), `
                (Format-Delta $il.memory.privateMemorySize64.meanBytes $aot.memory.privateMemorySize64.meanBytes)))
    $null = $sb.AppendLine(('| Paged 均值 | {0} | {1} | {2} | MiB |' -f `
                (Format-MiB $il.memory.pagedMemorySize64.meanBytes), (Format-MiB $aot.memory.pagedMemorySize64.meanBytes), `
                (Format-Delta $il.memory.pagedMemorySize64.meanBytes $aot.memory.pagedMemorySize64.meanBytes)))
    $null = $sb.AppendLine(('| 效率总耗时中位数 | {0} | {1} | {2} | ms |' -f `
                (Format-Ms $il.efficiency.medianTotalMs), (Format-Ms $aot.efficiency.medianTotalMs), `
                (Format-Delta $il.efficiency.medianTotalMs $aot.efficiency.medianTotalMs)))
    $null = $sb.AppendLine(('| 效率 CPU 中位数 | {0} | {1} | {2} | ms |' -f `
                (Format-Ms $il.efficiency.medianCpuMs), (Format-Ms $aot.efficiency.medianCpuMs), `
                (Format-Delta $il.efficiency.medianCpuMs $aot.efficiency.medianCpuMs)))
    $null = $sb.AppendLine()

    foreach ($t in @($il, $aot)) {
        $null = $sb.AppendLine(('## {0} 明细' -f $t.label))
        $null = $sb.AppendLine()
        $null = $sb.AppendLine(('- 目录：`{0}`' -f $t.size.dir))
        $null = $sb.AppendLine(('- 文件数：{0}；根目录 exe {1} 个；单文件形态：{2}' -f `
                    $t.size.totalFiles, $t.size.rootExeCount, $(if ($t.size.singleFile) { '是' } else { '否' })))
        $null = $sb.AppendLine(('- 启动命令：`{0}`' -f $t.startup.command))
        $null = $sb.AppendLine(('- 内存命令：`{0}`' -f $t.memory.command))
        $null = $sb.AppendLine(('- 效率命令：`{0}`' -f $t.efficiency.command))
        $null = $sb.AppendLine()
        $null = $sb.AppendLine('### 启动原始样本（ms）')
        $null = $sb.AppendLine()
        $null = $sb.AppendLine('| # | 有效 | 就绪方式 | 启动耗时 | trace 首帧 |')
        $null = $sb.AppendLine('|---:|:---:|---|---:|---:|')
        foreach ($s in $t.startup.samples) {
            $null = $sb.AppendLine(('| {0} | {1} | {2} | {3} | {4} |' -f `
                        $s.index, $(if ($s.valid) { '✓' } else { '✗' }), $s.readyMethod, `
                        $(if ($null -eq $s.startupMs) { 'n/a' } else { (Format-Ms $s.startupMs) }), `
                        $(if ($null -eq $s.traceFirstFrameMs) { 'n/a' } else { (Format-Ms $s.traceFirstFrameMs) })))
        }
        $null = $sb.AppendLine()
        $null = $sb.AppendLine('### 内存原始样本（MiB）')
        $null = $sb.AppendLine()
        $null = $sb.AppendLine('| # | WorkingSet64 | PrivateMemorySize64 | PagedMemorySize64 |')
        $null = $sb.AppendLine('|---:|---:|---:|---:|')
        foreach ($s in $t.memory.samples) {
            $null = $sb.AppendLine(('| {0} | {1} | {2} | {3} |' -f `
                        $s.index, (Format-MiB $s.workingSet64), (Format-MiB $s.privateMemorySize64), (Format-MiB $s.pagedMemorySize64)))
        }
        $null = $sb.AppendLine()
        $null = $sb.AppendLine('### 效率原始样本（ms）')
        $null = $sb.AppendLine()
        $null = $sb.AppendLine('| # | exit | RESULT | 总耗时 | CPU 时间 |')
        $null = $sb.AppendLine('|---:|---:|:---:|---:|---:|')
        foreach ($s in $t.efficiency.samples) {
            $null = $sb.AppendLine(('| {0} | {1} | {2} | {3} | {4} |' -f `
                        $s.index, $s.exitCode, $(if ($s.resultPass) { 'PASS' } else { 'FAIL' }), `
                        (Format-Ms $s.totalMs), (Format-Ms $s.cpuMs)))
        }
        $null = $sb.AppendLine()
    }

    $sb.ToString()
}

# ───────────────────────────── 主流程 ─────────────────────────────

$ilTarget = Resolve-Target -Label 'il' -Dir $IlDir -ExeName $AppExe -SpikeName $SpikeExe
$aotTarget = Resolve-Target -Label 'aot' -Dir $AotDir -ExeName $AppExe -SpikeName $SpikeExe

if ($Runs -lt 1) { Fail 2 "-Runs 必须 >= 1（当前 $Runs）" }
if ($EfficiencyRuns -lt 1) { Fail 2 "-EfficiencyRuns 必须 >= 1（当前 $EfficiencyRuns）" }
if ($MemorySamples -lt 1) { Fail 2 "-MemorySamples 必须 >= 1（当前 $MemorySamples）" }
if ($MemorySettleSeconds -lt 0) { Fail 2 "-MemorySettleSeconds 不能为负" }

# 只放行源码注释写明「零额度、不起 agent 进程」的 R 系列场景。
# 拼错的场景名在 Coax.Spike 里不会跑任何分支，却照样打印 RESULT: PASS —— 那会把效率数据变成假的。
$localScenarios = @('r1', 'r2', 'r3', 'r1r2', 'r1r3', 'r1r2r3')
if (-not $AllowAnyScenario -and ($localScenarios -notcontains $Scenario)) {
    Fail 2 ("场景 '$Scenario' 不在本地零额度白名单里（{0}）。" -f ($localScenarios -join ', ') +
        "`n        如果确认它也是可复现的 headless 场景，加 -AllowAnyScenario 显式放行。")
}

Assert-NoRunningInstance -ExePath $ilTarget.Exe
if ($aotTarget.Exe -ne $ilTarget.Exe) { Assert-NoRunningInstance -ExePath $aotTarget.Exe }

$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ([string]::IsNullOrWhiteSpace($OutFile)) {
    $OutFile = Join-Path $repo ('artifacts\bench\compare-il-aot-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.json')
}
$OutFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutFile)
$outDir = Split-Path -Parent $OutFile
if ([string]::IsNullOrWhiteSpace($outDir)) { Fail 2 "无法解析 -OutFile 的父目录：$OutFile" }
$null = New-Item -ItemType Directory -Force -Path $outDir
$mdFile = [System.IO.Path]::ChangeExtension($OutFile, '.md')

$appArgList = @($AppArgs -split '\s+' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$script:traceRoot = Join-Path $env:TEMP ('coax-bench-trace-' + [guid]::NewGuid().ToString('n').Substring(0, 8))
$null = New-Item -ItemType Directory -Force -Path $script:traceRoot
$script:spikeCwd = Join-Path $env:TEMP ('coax-bench-cwd-' + [guid]::NewGuid().ToString('n').Substring(0, 8))
$null = New-Item -ItemType Directory -Force -Path $script:spikeCwd

Write-Step ("IL  目录：{0}" -f $ilTarget.Dir)
Write-Step ("AOT 目录：{0}" -f $aotTarget.Dir)
Write-Step ("启动参数：{0}；场景：{1}" -f ($appArgList -join ' '), $Scenario)

$result = [ordered]@{
    schemaVersion = 1
    generatedAt   = (Get-Date).ToString('o')
    runs          = $Runs
    options       = [ordered]@{
        appExe           = $AppExe
        spikeExe         = $SpikeExe
        appArgs          = $appArgList
        scenario         = $Scenario
        readyTimeoutMs   = $ReadyTimeoutMs
        readyProbeMs     = $ReadyProbeMs
        memorySettleSeconds = $MemorySettleSeconds
        memorySamples    = $MemorySamples
        memorySampleIntervalMs = $MemorySampleIntervalMs
        efficiencyRuns   = $EfficiencyRuns
    }
    environment   = [ordered]@{
        os        = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        pwsh      = $PSVersionTable.PSVersion.ToString()
        machine   = [System.Environment]::MachineName
        cpuCount  = [System.Environment]::ProcessorCount
        dotnet    = [System.Runtime.InteropServices.RuntimeInformation]::FrameworkDescription
    }
    targets       = [ordered]@{}
}

foreach ($target in @($ilTarget, $aotTarget)) {
    Write-Step ("── {0} ──" -f $target.Label)
    $size = Measure-Size -Dir $target.Dir -ExeName $AppExe
    Write-Step ("{0} 包体：{1:N2} MiB / {2} 个文件 / 主 exe {3:N2} MiB" -f `
            $target.Label, $size.totalMiB, $size.totalFiles, $size.exeMiB)

    $startup = Measure-Startup -Target $target -Count $Runs -AppArgList $appArgList `
        -TimeoutMs $ReadyTimeoutMs -ProbeMs $ReadyProbeMs -TraceRoot $script:traceRoot
    Write-Step ("{0} 启动：中位数 {1:N1} ms，最小 {2:N1} ms（{3}/{4} 有效）" -f `
            $target.Label, $startup.medianMs, $startup.minMs, $startup.validSamples, $startup.attempts)

    $memory = Measure-Memory -Target $target -AppArgList $appArgList `
        -TimeoutMs $ReadyTimeoutMs -ProbeMs $ReadyProbeMs `
        -SettleSeconds $MemorySettleSeconds -SampleCount $MemorySamples -IntervalMs $MemorySampleIntervalMs

    $efficiency = Measure-Efficiency -Target $target -ScenarioName $Scenario -Count $EfficiencyRuns `
        -WorkingDirectory $script:spikeCwd -TimeoutSeconds $EfficiencyTimeoutSeconds
    Write-Step ("{0} 效率：总耗时中位数 {1:N1} ms，CPU 中位数 {2:N1} ms" -f `
            $target.Label, $efficiency.medianTotalMs, $efficiency.medianCpuMs)

    $result.targets[$target.Label] = [ordered]@{
        label      = $target.Label
        size       = $size
        startup    = $startup
        memory     = $memory
        efficiency = $efficiency
    }
}

$json = $result | ConvertTo-Json -Depth 12
$utf8 = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($OutFile, $json + "`n", $utf8)

$markdown = New-SummaryMarkdown -Result $result
[System.IO.File]::WriteAllText($mdFile, $markdown, $utf8)

# 清理临时目录（只删本次自己创建的 GUID 目录；失败路径由 trap 调用同一个函数）。
Invoke-BenchCleanup

Write-Host ''
Write-Host $markdown
Write-Host ''
Write-Step ("JSON -> {0}" -f $OutFile)
Write-Step ("MD   -> {0}" -f $mdFile)
exit 0
