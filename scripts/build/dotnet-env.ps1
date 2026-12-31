<#
构建脚本共用的 dotnet 解析：被 build.ps1 / run.ps1 / desktop\publish.ps1 / desktop\build-aot.ps1 /
desktop\publish-aot.ps1 / scripts\agent\probe.ps1 在调用 dotnet 前点源。

Windows 的 PATH 总是系统项在前：C:\Program Files\dotnet 的版本可能低于 global.json 锁定的 SDK，
又因无写权限装不进新 SDK；仓库约定把用户级 SDK 装在 %LOCALAPPDATA%\Microsoft\dotnet。
这里按候选目录检索可用的 dotnet：
  1. %COAX_DOTNET_DIR%（显式指定，可选）
  2. 当前 PATH 解析到的 dotnet（已满足 global.json 就不改动）
  3. %DOTNET_ROOT%
  4. %LOCALAPPDATA%\Microsoft\dotnet
  5. %ProgramFiles%\dotnet、%ProgramFiles(x86)%\dotnet、%USERPROFILE%\.dotnet
  6. PATH 中其余装有 dotnet.exe 的目录
对每个候选执行 `dotnet --list-sdks`，取第一个满足 global.json（sdk.version + sdk.rollForward）的安装，
把它的目录前置到本进程 PATH（只影响当前脚本及子进程）；都不满足时保持原样，由 dotnet 自己报错。
#>
if (-not $global:CoaxDotnetEnvReady) {
    $global:CoaxDotnetEnvReady = $true

    function Initialize-CoaxDotnetEnv {
        param([string]$Repo)

        $want = $null
        $rollForward = 'latestPatch'
        $globalJson = Join-Path $Repo 'global.json'
        if (Test-Path -LiteralPath $globalJson -PathType Leaf) {
            try {
                $cfg = Get-Content -LiteralPath $globalJson -Raw | ConvertFrom-Json
                if ($cfg.sdk -and $cfg.sdk.version) {
                    $want = ([string]$cfg.sdk.version).Trim()
                    if ($cfg.sdk.rollForward) { $rollForward = ([string]$cfg.sdk.rollForward).Trim() }
                }
            }
            catch { $want = $null }
        }
        # latestPatch / latestFeature / latestMinor / latestMajor → patch / feature / minor / major
        $rollMode = ($rollForward -replace '^latest', '').ToLowerInvariant()

        function ConvertTo-NumericVersion([string]$Text) {
            $core = ($Text -split '[-+]', 2)[0]
            $parts = $core -split '\.'
            if ($parts.Count -lt 3) { return $null }
            $nums = @()
            foreach ($part in $parts) {
                $n = 0
                if (-not [int]::TryParse($part, [ref]$n)) { return $null }
                $nums += $n
            }
            return ,$nums
        }

        function Test-VersionSatisfies([string]$Candidate, [string]$Required, [string]$Mode) {
            if (-not $Required) { return $true }
            if ($Candidate -eq $Required) { return $true }
            if ($Mode -eq 'disable') { return $false }
            # 预发布版只在完全相等时命中
            if ($Candidate.Contains('-') -or $Required.Contains('-')) { return $false }
            $c = ConvertTo-NumericVersion $Candidate
            $r = ConvertTo-NumericVersion $Required
            if (-not $c -or -not $r) { return $false }
            $cmp = 0
            $len = [Math]::Max($c.Count, $r.Count)
            for ($i = 0; $i -lt $len; $i++) {
                $cv = if ($i -lt $c.Count) { $c[$i] } else { 0 }
                $rv = if ($i -lt $r.Count) { $r[$i] } else { 0 }
                if ($cv -ne $rv) { $cmp = if ($cv -lt $rv) { -1 } else { 1 }; break }
            }
            if ($cmp -lt 0) { return $false }
            switch ($Mode) {
                'major' { return $true }
                'minor' { return ($c[0] -eq $r[0]) }
                'feature' { return (($c[0] -eq $r[0]) -and ($c[1] -eq $r[1])) }
                default {
                    # patch：同一 feature band（第三段百位）内补丁 >= 请求值
                    return (($c[0] -eq $r[0]) -and ($c[1] -eq $r[1]) -and
                        ([Math]::Floor($c[2] / 100) -eq [Math]::Floor($r[2] / 100)))
                }
            }
        }

        function Get-InstalledSdks([string]$Dir) {
            $exe = Join-Path $Dir 'dotnet.exe'
            if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { return @() }
            try { $output = & $exe '--list-sdks' 2>$null }
            catch { return @() }
            $versions = @()
            foreach ($line in @($output)) {
                if (([string]$line) -match '^\s*(\d+\.\d+\.\d+[^\s\[]*)') { $versions += $Matches[1] }
            }
            return $versions
        }

        $candidates = [System.Collections.Generic.List[string]]::new()
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $addCandidate = {
            param([string]$Dir)
            if ([string]::IsNullOrWhiteSpace($Dir)) { return }
            $clean = $Dir.Trim().Trim('"')
            if (-not $clean) { return }
            try { $full = [IO.Path]::GetFullPath($clean) } catch { return }
            if ($seen.Add($full)) { [void]$candidates.Add($full) }
        }

        if ($env:COAX_DOTNET_DIR) { & $addCandidate $env:COAX_DOTNET_DIR }
        $pathDotnetDirs = @()
        foreach ($cmd in @(Get-Command dotnet -All -ErrorAction SilentlyContinue)) {
            if ($cmd.CommandType -eq 'Application' -and $cmd.Source) {
                $dir = Split-Path -Parent $cmd.Source
                $pathDotnetDirs += $dir
                & $addCandidate $dir
            }
        }
        if ($env:DOTNET_ROOT) { & $addCandidate $env:DOTNET_ROOT }
        if ($env:LOCALAPPDATA) { & $addCandidate (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet') }
        if ($env:ProgramFiles) { & $addCandidate (Join-Path $env:ProgramFiles 'dotnet') }
        if (${env:ProgramFiles(x86)}) { & $addCandidate (Join-Path ${env:ProgramFiles(x86)} 'dotnet') }
        if ($env:USERPROFILE) { & $addCandidate (Join-Path $env:USERPROFILE '.dotnet') }
        if ($env:Path) {
            foreach ($entry in ($env:Path -split ';')) { & $addCandidate $entry }
        }

        $selected = $null
        foreach ($dir in $candidates) {
            if (-not (Test-Path -LiteralPath (Join-Path $dir 'dotnet.exe') -PathType Leaf)) { continue }
            if (-not $want) { $selected = $dir; break }
            $matched = $false
            foreach ($version in @(Get-InstalledSdks $dir)) {
                if (Test-VersionSatisfies -Candidate $version -Required $want -Mode $rollMode) { $matched = $true; break }
            }
            if ($matched) { $selected = $dir; break }
        }
        if (-not $selected) { return }

        $firstPathDir = $null
        if ($pathDotnetDirs.Count -gt 0) {
            try { $firstPathDir = [IO.Path]::GetFullPath($pathDotnetDirs[0].Trim().Trim('"')) } catch { $firstPathDir = $null }
        }
        if (-not $firstPathDir -or -not [string]::Equals($firstPathDir, $selected, [StringComparison]::OrdinalIgnoreCase)) {
            $env:Path = "$selected;$env:Path"
        }
    }

    try {
        Initialize-CoaxDotnetEnv -Repo (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
    }
    catch { }
}
