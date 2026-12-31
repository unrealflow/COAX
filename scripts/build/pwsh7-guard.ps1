<#
PowerShell 7 入口守卫：被 build.ps1 / run.ps1 / publish.ps1 在点源 package-integrity.ps1 之前点源。

这些脚本依赖 .NET Core 才有的 API（System.Reflection.Metadata、[Convert]::ToHexString、
[IO.Path]::GetRelativePath），在 Windows PowerShell 5.1 下无法运行。检测到低于 7 的版本时，
用 pwsh 7 透传全部已绑定参数重新执行同一脚本，并沿用其退出码；找不到 pwsh 时打印明确提示后退出 1。

点源方须传入自己的 $PSCommandPath 与 $PSBoundParameters，并在点源后立即用 `exit $LASTEXITCODE` 结束脚本
（点源脚本里的 exit 只退出守卫自身，不会终止调用方）：
    . (Join-Path $repo 'scripts\build\pwsh7-guard.ps1') -ScriptPath $PSCommandPath -BoundParameters $PSBoundParameters -UnboundArguments $args
    exit $LASTEXITCODE
#>
param(
    [Parameter(Mandatory)][string]$ScriptPath,
    [System.Collections.IDictionary]$BoundParameters = @{},
    [object[]]$UnboundArguments = @()
)

if ($PSVersionTable.PSVersion.Major -ge 7) { return }

$pwsh = Get-Command pwsh -ErrorAction SilentlyContinue | Where-Object { $_.CommandType -eq 'Application' } | Select-Object -First 1
if (-not $pwsh) {
    Write-Output "NEED-PWSH7  $ScriptPath 需要 PowerShell 7（pwsh）运行，当前是 PowerShell $($PSVersionTable.PSVersion)；请安装 PowerShell 7 后重试"
    $global:LASTEXITCODE = 1
    return
}

$cli = [System.Collections.Generic.List[string]]::new()
$cli.Add('-NoProfile')
$cli.Add('-File')
$cli.Add($ScriptPath)
foreach ($entry in $BoundParameters.GetEnumerator()) {
    $value = $entry.Value
    if ($value -is [System.Management.Automation.SwitchParameter]) {
        if ($value.IsPresent) { $cli.Add("-$($entry.Key)") }
    }
    elseif ($null -ne $value) {
        $cli.Add("-$($entry.Key)")
        $cli.Add([string]$value)
    }
}
foreach ($arg in @($UnboundArguments)) {
    if ($null -ne $arg) { $cli.Add([string]$arg) }
}

# 点源执行时 exit 只会退出守卫本身：透传退出码后把终止交给调用方的 `exit $LASTEXITCODE`。
& $pwsh.Source @cli
$global:LASTEXITCODE = $LASTEXITCODE
return
