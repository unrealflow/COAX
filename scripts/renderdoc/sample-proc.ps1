param(
    [string]$Name = 'Coax.Desktop.exe',
    [int]$Seconds = 30,
    [string]$Out = '',
    [string]$StopWhenExited = '1'
)
$ErrorActionPreference = 'SilentlyContinue'
if (-not $Out) {
    $Out = Join-Path (Join-Path $env:TEMP 'coax-renderdoc') 'sample.csv'
}
$outDir = Split-Path -Parent $Out
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}
$clock = [Diagnostics.Stopwatch]::StartNew()
$rows = New-Object System.Collections.Generic.List[string]
$rows.Add('t,cpu_single_pct,ws_mb,priv_mb,threads,gpu3d_pct,gpu_total_pct,gpu_ded_mb,gpu_shared_mb,gpu_commit_mb')
$prevCpu = @{}
$prevT = $clock.Elapsed.TotalSeconds
$tick = 0
$procName = $Name -replace '\.exe$', ''
while ($clock.Elapsed.TotalSeconds -lt $Seconds) {
    $procs = @(Get-Process -Name $procName -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -eq $procName })
    if ($procs.Count -eq 0) {
        if ($StopWhenExited -eq '1') { break }
        Start-Sleep -Milliseconds 500
        continue
    }
    $p = $procs | Sort-Object StartTime -Descending | Select-Object -First 1
    $t = $clock.Elapsed.TotalSeconds
    $dt = [Math]::Max(0.001, $t - $prevT)
    $cpu = $p.TotalProcessorTime.TotalSeconds
    $cpuPct = 0.0
    if ($prevCpu.ContainsKey($p.Id)) { $cpuPct = ($cpu - $prevCpu[$p.Id]) / $dt * 100.0 }
    $prevCpu[$p.Id] = $cpu
    $prevT = $t
    $ws = $p.WorkingSet64 / 1MB
    $priv = 0.0
    try { $priv = $p.PrivateMemorySize64 / 1MB } catch {}
    $g3d = 0.0; $gtot = 0.0; $ded = 0.0; $sh = 0.0; $commit = 0.0
    $pidToken = 'pid_' + $p.Id + '_'
    if (($tick % 2) -eq 0) {
        $eng = Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -ErrorAction SilentlyContinue
        foreach ($e in $eng) {
            if ($e.Name.StartsWith($pidToken, [StringComparison]::OrdinalIgnoreCase)) {
                $v = [double]$e.UtilizationPercentage
                $gtot += $v
                if ($e.Name -match 'engtype_3D') { $g3d += $v }
            }
        }
    }
    $mem = Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -ErrorAction SilentlyContinue
    foreach ($m in $mem) {
        if ($m.Name.StartsWith($pidToken, [StringComparison]::OrdinalIgnoreCase)) {
            $ded += [double]$m.DedicatedUsage / 1MB
            $sh += [double]$m.SharedUsage / 1MB
            $commit += [double]$m.TotalCommitted / 1MB
        }
    }
    $rows.Add(("{0:0.00},{1:0.0},{2:0.0},{3:0.0},{4},{5:0.0},{6:0.0},{7:0.00},{8:0.00},{9:0.00}" -f $t,$cpuPct,$ws,$priv,$p.Threads.Count,$g3d,$gtot,$ded,$sh,$commit))
    $traceRow = $rows[$rows.Count-1]
    if (($tick % 4) -eq 0) { Write-Output $traceRow }
    $tick++
    Start-Sleep -Milliseconds 500
}
$rows | Set-Content -LiteralPath $Out -Encoding UTF8
Write-Output ("SAMPLED rows={0} -> {1}" -f ($rows.Count - 1), $Out)
