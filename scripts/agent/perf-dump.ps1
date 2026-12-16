#requires -Version 7.0
<#
.SYNOPSIS
  One-shot diagnostic snapshot for a running Coax.Desktop process (P1-4).

.DESCRIPTION
  Collects, inside a ~10 s budget:
    * EX2 memory counters (ws / pwsp / private commit / page faults),
    * per-thread CPU time, state and optional thread description,
    * optional MemAttrib native/managed attribution (CLRMD; IL builds),
    * optional dotnet-stack managed stacks (IL builds; AOT has no diagnostics).
  Writes one report next to the default temp directory unless -OutDir is given.

.PARAMETER ProcessId
  Target process id. Defaults to the newest Coax.Desktop process.

.PARAMETER OutDir
  Directory for the report. Defaults to %TEMP%.

.PARAMETER BudgetSeconds
  Soft time budget; steps that would exceed it are skipped and reported as skipped.

.EXAMPLE
  pwsh -File scripts/agent/perf-dump.ps1
  pwsh -File scripts/agent/perf-dump.ps1 -ProcessId 1234 -OutDir artifacts/perf
#>
param(
    [int]$ProcessId = 0,
    [string]$OutDir = "",
    [int]$BudgetSeconds = 10
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$clock = [System.Diagnostics.Stopwatch]::StartNew()
$budgetMs = [Math]::Max(3, $BudgetSeconds) * 1000

if ($ProcessId -eq 0) {
    $candidate = Get-Process -Name 'Coax.Desktop' -ErrorAction SilentlyContinue |
        Sort-Object -Property StartTime -Descending | Select-Object -First 1
    if (-not $candidate) { Write-Error 'Coax.Desktop is not running (pass -ProcessId).'; exit 2 }
    $ProcessId = $candidate.Id
}
$process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
if (-not $process) { Write-Error "process $ProcessId not found"; exit 2 }

if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = $env:TEMP }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$reportPath = Join-Path $OutDir "coax-perf-dump-$ProcessId-$stamp.txt"

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class CoaxPerfNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Ex2
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
        public UIntPtr PrivateWorkingSetSize;
        public UIntPtr SharedCommitUsage;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool GetProcessMemoryInfo(IntPtr process, ref Ex2 counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern int GetThreadDescription(IntPtr handle, out IntPtr description);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr LocalFree(IntPtr memory);

    public static Ex2 Read(IntPtr process)
    {
        var counters = new Ex2();
        counters.cb = (uint)Marshal.SizeOf<Ex2>();
        if (!GetProcessMemoryInfo(process, ref counters, counters.cb))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return counters;
    }

    public static string ThreadName(uint threadId)
    {
        var handle = OpenThread(0x0040 /* QUERY_LIMITED_INFORMATION */, false, threadId);
        if (handle == IntPtr.Zero) return "";
        try
        {
            if (GetThreadDescription(handle, out var buffer) != 0 && buffer != IntPtr.Zero)
            {
                try { return Marshal.PtrToStringUni(buffer) ?? ""; }
                finally { LocalFree(buffer); }
            }
            return "";
        }
        finally { CloseHandle(handle); }
    }
}
'@

function Mb([UIntPtr]$value) { return [Math]::Round($value.ToUInt64() / 1MB, 1) }

$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add("# COAX perf dump")
$lines.Add("time=$((Get-Date).ToString('O')) pid=$ProcessId budget=${BudgetSeconds}s")
$lines.Add("process=$($process.ProcessName) start=$($process.StartTime.ToString('O')) threads=$($process.Threads.Count)")

try {
    $counters = [CoaxPerfNative]::Read($process.Handle)
    $lines.Add(("memory ws={0}MB pwsp={1}MB private={2}MB pagefile={3}MB faults={4}" -f `
        (Mb $counters.WorkingSetSize), (Mb $counters.PrivateWorkingSetSize), `
        (Mb $counters.PrivateUsage), (Mb $counters.PagefileUsage), $counters.PageFaultCount))
}
catch {
    $lines.Add("memory error=$($_.Exception.Message)")
}

$lines.Add("")
$lines.Add("## threads (cpu=total processor time)")
$threads = @($process.Threads | Sort-Object -Property TotalProcessorTime -Descending)
foreach ($thread in $threads) {
    $name = ""
    try { $name = [CoaxPerfNative]::ThreadName([uint32]$thread.Id) } catch { $name = "" }
    $state = ""
    try { $state = $thread.ThreadState.ToString() } catch { $state = "?" }
    $wait = ""
    try { $wait = $thread.WaitReason.ToString() } catch { $wait = "?" }
    $cpu = if ($null -ne $thread.TotalProcessorTime) { [Math]::Round($thread.TotalProcessorTime.TotalMilliseconds, 1) } else { -1 }
    $lines.Add(("thread id={0} cpu={1}ms state={2} wait={3} name='{4}'" -f `
        $thread.Id, $cpu, $state, $wait, $name))
}

$memAttrib = Join-Path $repo 'docs\evidence\2026-12-03-pwsp\mem-attrib\bin\Release\net10.0\MemAttrib.exe'
$lines.Add("")
$lines.Add("## mem-attrib")
if (Test-Path -LiteralPath $memAttrib) {
    if ($clock.ElapsedMilliseconds -lt $budgetMs) {
        try {
            $output = & $memAttrib $ProcessId 'perf-dump' 2>&1 | Out-String
            $lines.Add($output.Trim())
        }
        catch { $lines.Add("error=$($_.Exception.Message)") }
    }
    else { $lines.Add("skipped=budget") }
}
else { $lines.Add("missing=$memAttrib") }

$lines.Add("")
$lines.Add("## dotnet-stack (managed only; empty for AOT)")
$shim = Join-Path $env:USERPROFILE '.dotnet\tools\dotnet-stack.exe'
$stack = if (Test-Path -LiteralPath $shim) { $shim } else { (Get-Command dotnet-stack -ErrorAction SilentlyContinue)?.Source }
if ($stack) {
    if ($clock.ElapsedMilliseconds -lt $budgetMs) {
        try {
            $output = & $stack report -p $ProcessId 2>&1 | Out-String
            $lines.Add($output.Trim())
        }
        catch { $lines.Add("error=$($_.Exception.Message)") }
    }
    else { $lines.Add("skipped=budget") }
}
else { $lines.Add("missing=dotnet-stack") }

$lines.Add("")
$lines.Add("elapsed=$($clock.ElapsedMilliseconds)ms")
[System.IO.File]::WriteAllLines($reportPath, $lines, [System.Text.UTF8Encoding]::new($false))
Write-Output $reportPath
exit 0
