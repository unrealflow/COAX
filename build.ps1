<#
一键编译脚本（仓库根目录直接运行）。

用法：
    pwsh -File build.ps1                      # 默认 Release，编 desktop/Coax.slnx（含 Coax.MockAgent）
    pwsh -File build.ps1 -Configuration Debug
    pwsh -File build.ps1 -Fast                # 只编 Coax.Desktop.csproj，跳过 MockAgent
    pwsh -File build.ps1 -Kill                # 先结束正在运行的 Coax.Desktop（它会锁住 bin 下的 dll）
    pwsh -File build.ps1 -Tests               # 编译通过后跑 server 单测
    pwsh -File build.ps1 -Publish             # 编译通过后追加发布单包
    pwsh -File build.ps1 -Detailed            # 详细日志（-v n）

退出码：0 成功；1 编译/单测/发布失败；2 缺少工程文件；3 检测到运行中的实例（加 -Kill 处理）。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Fast,
    [switch]$Kill,
    [switch]$Tests,
    [switch]$Publish,
    [switch]$Detailed
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$desktop = Join-Path $repo 'desktop'
$solution = Join-Path $desktop 'Coax.slnx'
$fastProject = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$testProject = Join-Path $repo 'server\ChatACP.WorkerServer.Tests\ChatACP.WorkerServer.Tests.csproj'

$target = if ($Fast) { $fastProject } else { $solution }
if (-not (Test-Path $target)) { Write-Output "MISSING-PROJECT $target"; exit 2 }

# 运行中的实例会锁住 bin\<cfg>\net9.0 下的 dll，编译会以 MSB3027/MSB3021 失败。
$running = @(Get-Process -Name 'Coax.Desktop' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    if (-not $Kill) {
        $pids = ($running | ForEach-Object { $_.Id }) -join ','
        Write-Output "BUILD-BLOCKED running-pid=$pids  （加 -Kill 结束实例后重编，或手动关窗）"
        exit 3
    }
    foreach ($proc in $running) {
        Stop-Process -Id $proc.Id -Force
        Write-Output "KILLED pid=$($proc.Id)"
    }
    Start-Sleep -Milliseconds 500
}

# UseSharedCompilation=false：不驻留 VBCSCompiler 节点，避免它长时间占用 bin 下的文件句柄。
$verbosity = if ($Detailed) { 'n' } else { 'm' }
$label = if ($Fast) { 'Coax.Desktop.csproj' } else { 'Coax.slnx' }
$started = Get-Date
Write-Output "BUILD $Configuration $label"
dotnet build $target -c $Configuration -p:UseSharedCompilation=false -v $verbosity
if ($LASTEXITCODE -ne 0) { Write-Output "BUILD-FAILED exit=$LASTEXITCODE"; exit 1 }

$outputs = [ordered]@{
    'Coax.Desktop'   = Join-Path $desktop "Coax.Desktop\bin\$Configuration\net9.0\Coax.Desktop.exe"
    'Coax.MockAgent' = Join-Path $desktop "Coax.MockAgent\bin\$Configuration\net9.0\Coax.MockAgent.exe"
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
Write-Output ("ELAPSED {0:N1}s" -f ((Get-Date) - $started).TotalSeconds)

if ($Tests) {
    if (-not (Test-Path $testProject)) { Write-Output "MISSING-PROJECT $testProject"; exit 2 }
    dotnet test $testProject -c $Configuration -p:UseSharedCompilation=false -v $verbosity
    if ($LASTEXITCODE -ne 0) { Write-Output "TEST-FAILED exit=$LASTEXITCODE"; exit 1 }
    Write-Output 'TESTS-OK'
}

if ($Publish) {
    & (Join-Path $desktop 'publish.ps1') -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) { Write-Output "PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
}

exit 0
