<#
NativeAOT 发布脚本：产出 win-x64 自包含 AOT 合规包（默认 artifacts\win-x64-aot）。

用法：
    pwsh -File desktop\publish-aot.ps1                          # 默认：Release / win-x64 / artifacts\win-x64-aot
    pwsh -File desktop\publish-aot.ps1 -Configuration Debug     # Debug AOT（带更多断言）
    pwsh -File desktop\publish-aot.ps1 -Runtime win-arm64       # 指定 RID
    pwsh -File desktop\publish-aot.ps1 -OutputDir D:\coax-aot   # 指定输出目录
    pwsh -File desktop\publish-aot.ps1 -NoClean                 # 保留上次输出目录
    pwsh -File desktop\publish-aot.ps1 -MaxSizeMB 160           # 体积闸门（默认 160 MiB）
    pwsh -File desktop\publish-aot.ps1 -SkipAcpHost             # 不发布 ACP 宿主（MCP 端点随之不可用）

产物：<OutputDir>\Coax.Desktop.exe + 随包原生库 + Coax.MockAgent.exe（AOT，--mock 用）
+ Coax.AcpHost.exe（AOT ACP 宿主）+ Coax.AgentHost.exe（AOT Agent 宿主）
+ Coax.MailService.exe 及同目录随包文件（邮箱服务，NativeAOT，目录形态）。
输出目录里不得有 *.pdb；整包体积超过 -MaxSizeMB 时以退出码 1 失败。
发布成功后把形态写进 artifacts\.publish-form-<Runtime>-aot.txt，run-aot.ps1 据此判断要不要重发。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputDir = '',
    [int]$MaxSizeMB = 160,
    [switch]$NoClean,
    [switch]$SkipMockAgent,
    [switch]$SkipAcpHost,
    [switch]$SkipSpike
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
# 优先使用用户级 .NET SDK（%LOCALAPPDATA%\Microsoft\dotnet）：系统级 dotnet 在 PATH 里永远排在前面。
. (Join-Path $repo 'scripts\build\dotnet-env.ps1')
$project = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$mockProject = Join-Path $desktop 'Coax.MockAgent\Coax.MockAgent.csproj'
$hostProject = Join-Path $desktop 'Coax.AcpHost\Coax.AcpHost.csproj'
$out = if ($OutputDir) { $OutputDir } else { Join-Path $repo "artifacts\$Runtime-aot" }
# AOT 的隐式包（ILCompiler / ILLink）会写进锁文件；让每个工程写到 artifacts 下的独立锁文件，
# 保持 packages.lock.json 只反映 IL 链路的依赖（否则 IL 的 --locked-mode restore 报 NU1004）。
$aotLockDir = Join-Path $repo 'artifacts\aot-lock'
New-Item -ItemType Directory -Force -Path $aotLockDir | Out-Null
$desktopLock = Join-Path $aotLockDir 'Coax.Desktop.lock.json'
$mockLock = Join-Path $aotLockDir 'Coax.MockAgent.lock.json'
$hostLock = Join-Path $aotLockDir 'Coax.AcpHost.lock.json'
$agentLock = Join-Path $aotLockDir 'Coax.AgentHost.lock.json'
$mailLock = Join-Path $aotLockDir 'Coax.MailService.lock.json'
$spikeLock = Join-Path $aotLockDir 'Coax.Spike.lock.json'

# AOT 工具链走 NuGet 运行时包，版本跟随 .NET 11 运行时（11.0.1 为 NuGet 上最新补丁）。
# 之前 .NET 10 固定 10.0.16 是为绕开 ILCompiler 10.0.8 的 GHSA-p3jp-9v83-76w9（NU1903）；
# 11.0.1 是否包含该修复未单独核对，SDK 升到更高补丁后再抬这个值。
$runtimeFrameworkVersion = '11.0.1'

# 随包 ConPTY 二进制不入库：发布前补齐（失败不阻断，运行期回退 kernel32）。
$conptyDll = Join-Path $desktop "Coax.Desktop\conpty\$Runtime\conpty.dll"
if (-not (Test-Path -LiteralPath $conptyDll)) {
    & (Join-Path $desktop 'fetch-conpty.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Output 'CONPTY-MISSING 发布包不含随包 ConPTY，运行期回退 kernel32' }
}

if (-not (Test-Path $project)) { Write-Output "MISSING-PROJECT $project"; exit 2 }

# 上一次实例的进程退出后，它的映射与 ConPTY 子进程的句柄要几秒才真正释放；
# 立刻递归删除会报 Access denied。这里退避重试，锁仍在时按「产物被占用」退出（与 build.ps1 同一码）。
function Remove-PublishedTree([string]$Path) {
    for ($i = 0; ; $i++) {
        try {
            Remove-Item $Path -Recurse -Force -ErrorAction Stop
            return
        }
        catch {
            if ($i -ge 39) {
                $locked = @(Get-ChildItem -LiteralPath $Path -Recurse -File -ErrorAction SilentlyContinue | Where-Object {
                        try {
                            $h = [IO.File]::Open($_.FullName, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                            $h.Dispose(); $false
                        }
                        catch { $true }
                    } | ForEach-Object { $_.FullName })
                Write-Output ("PACKAGE-LOCKED {0} 条文件仍被占用，等待 10 s 后仍无法删除" -f $locked.Count)
                foreach ($f in $locked) { Write-Output "LOCKED $f" }
                Write-Output "提示：占用多为提权实例留下的进程（普通权限结束不掉），可先结束它们再重发"
                exit 3
            }
            Start-Sleep -Milliseconds 250
        }
    }
}

if ((Test-Path $out) -and -not $NoClean) { Remove-PublishedTree $out }
New-Item -ItemType Directory -Force -Path $out | Out-Null

# NativeAOT 参数集中在 desktop\Directory.Build.props（Condition PublishAot=true）。
# 这里显式再传一次，保证直接调用本脚本也不依赖调用方的命令行状态。
$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    # AOT 的隐式包（ILCompiler / ILLink）写进独立锁文件，不污染 IL 链路的 packages.lock.json：
    # 后者一旦多出这两项，IL 的 --locked-mode restore 会报 NU1004。
    "-p:NuGetLockFilePath=$desktopLock",
    "-p:RuntimeFrameworkVersion=$runtimeFrameworkVersion",
    '-p:PublishAot=true',
    '-p:PublishTrimmed=true',
    '-p:TrimMode=full',
    '-p:JsonSerializerIsReflectionEnabledByDefault=false',
    '-p:EnableTrimAnalyzer=true',
    '-p:EnableAotAnalyzer=true',
    '-p:DebugType=none',
    '-p:StripSymbols=true',
    '-p:GenerateDocumentationFile=false',
    '-p:PublishSingleFile=false',
    '-o', $out
)

dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { Write-Output "PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }

if (-not $SkipMockAgent) {
    $mockOut = Join-Path $out 'mock'
    $mockArgs = @(
        'publish', $mockProject,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'true',
        # AOT 的隐式包（ILCompiler / ILLink）写进独立锁文件，不污染 IL 链路的 packages.lock.json：
        # 后者一旦多出这两项，IL 的 --locked-mode restore 会报 NU1004。
        "-p:NuGetLockFilePath=$mockLock",
        "-p:RuntimeFrameworkVersion=$runtimeFrameworkVersion",
        '-p:PublishAot=true',
        '-p:PublishTrimmed=true',
        '-p:TrimMode=full',
        '-p:JsonSerializerIsReflectionEnabledByDefault=false',
        '-p:DebugType=none',
        '-p:StripSymbols=true',
        '-p:GenerateDocumentationFile=false',
        '-p:PublishSingleFile=false',
        '-o', $mockOut
    )
    dotnet @mockArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "MOCK-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
    $mockExe = Join-Path $mockOut 'Coax.MockAgent.exe'
    if (-not (Test-Path -LiteralPath $mockExe)) { Write-Output "MOCK-MISSING $mockExe"; exit 1 }
    # --mock 先查应用目录：把 AOT mock 放到桌面 exe 同一层，避免回退到 bin 下的旧 IL 副本。
    Copy-Item -LiteralPath $mockExe -Destination (Join-Path $out 'Coax.MockAgent.exe') -Force
    Remove-Item -LiteralPath $mockOut -Recurse -Force
}

# ACP 宿主（§4-7）：agent 进程的父进程。AOT 发布同样合并进主包根目录，
# 让 artifacts\win-x64-aot\Coax.Desktop.exe 旁边的 Coax.AcpHost.exe 可直接被解析到。
# 独立开关：-SkipMockAgent 只影响 mock。宿主同时承载 MCP 的 HTTP 监听，
# 一起跳过会让 agent 侧注入的 MCP 端点连不上（2026-12-15 实测）。
if (-not $SkipAcpHost) {
    $hostOut = Join-Path $out 'acphost'
    $hostArgs = @(
        'publish', $hostProject,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'true',
        # AOT 的隐式包写独立锁文件，不污染 IL 链路的 packages.lock.json。
        "-p:NuGetLockFilePath=$hostLock",
        "-p:RuntimeFrameworkVersion=$runtimeFrameworkVersion",
        '-p:PublishAot=true',
        '-p:PublishTrimmed=true',
        '-p:TrimMode=full',
        '-p:JsonSerializerIsReflectionEnabledByDefault=false',
        '-p:EnableTrimAnalyzer=true',
        '-p:EnableAotAnalyzer=true',
        '-p:DebugType=none',
        '-p:StripSymbols=true',
        '-p:GenerateDocumentationFile=false',
        '-p:PublishSingleFile=false',
        '-o', $hostOut
    )
    dotnet @hostArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "ACPHOST-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
    if (-not (Test-Path -LiteralPath (Join-Path $hostOut 'Coax.AcpHost.exe'))) {
        Write-Output "ACPHOST-MISSING $hostOut"; exit 1
    }
    $added = 0
    foreach ($f in Get-ChildItem -LiteralPath $hostOut -Recurse -File) {
        $rel = $f.FullName.Substring($hostOut.Length + 1)
        $dest = Join-Path $out $rel
        if (Test-Path -LiteralPath $dest) { continue }
        $destDir = Split-Path -Parent $dest
        if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
        Copy-Item -LiteralPath $f.FullName -Destination $dest -Force
        $added++
    }
    Remove-Item -LiteralPath $hostOut -Recurse -Force
    Write-Output ("ACPHOST-MERGE added={0}" -f $added)
}
else {
    # 缺宿主是明确的功能降级：MCP 端点没有 HTTP 监听，控制台告警 + 包内告警文件供事后复核。
    $warning = "ACPHOST-MERGE-SKIPPED by -SkipAcpHost：发布包内没有 Coax.AcpHost.exe，MCP 端点不可用"
    Write-Output "WARNING $warning"
    Set-Content -LiteralPath (Join-Path $out 'ACPHOST-MERGE-SKIPPED.txt') -Value $warning -Encoding utf8
}

# Agent 宿主（coax-agent/1）：与 AcpHost 一样合并进主包根目录，让 artifacts\win-x64-aot\Coax.Desktop.exe
# 旁边的 Coax.AgentHost.exe 被懒启动与免重启重载直接解析到。桌面进程没有进程内模型客户端，这个 exe 是必需件。
$agentProject = Join-Path $desktop 'Coax.AgentHost\Coax.AgentHost.csproj'
$agentOut = Join-Path $out 'agenthost'
$agentArgs = @(
    'publish', $agentProject,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    # AOT 的隐式包写独立锁文件，不污染 IL 链路的 packages.lock.json。
    "-p:NuGetLockFilePath=$agentLock",
    "-p:RuntimeFrameworkVersion=$runtimeFrameworkVersion",
    '-p:PublishAot=true',
    '-p:PublishTrimmed=true',
    '-p:TrimMode=full',
    '-p:JsonSerializerIsReflectionEnabledByDefault=false',
    '-p:EnableTrimAnalyzer=true',
    '-p:EnableAotAnalyzer=true',
    '-p:DebugType=none',
    '-p:StripSymbols=true',
    '-p:GenerateDocumentationFile=false',
    '-p:PublishSingleFile=false',
    '-o', $agentOut
)
dotnet @agentArgs
if ($LASTEXITCODE -ne 0) { Write-Output "AGENTHOST-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
if (-not (Test-Path -LiteralPath (Join-Path $agentOut 'Coax.AgentHost.exe'))) {
    Write-Output "AGENTHOST-MISSING $agentOut"; exit 1
}
$added = 0
foreach ($f in Get-ChildItem -LiteralPath $agentOut -Recurse -File) {
    $rel = $f.FullName.Substring($agentOut.Length + 1)
    $dest = Join-Path $out $rel
    if (Test-Path -LiteralPath $dest) { continue }
    $destDir = Split-Path -Parent $dest
    if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
    Copy-Item -LiteralPath $f.FullName -Destination $dest -Force
    $added++
}
Remove-Item -LiteralPath $agentOut -Recurse -Force
Write-Output ("AGENTHOST-MERGE added={0}" -f $added)

# 邮箱服务：MailKit / MimeKit 已通过 NativeAOT 分析（JsonArray.Add 泛型重载改为 JsonNode 重载），
# 与其余 exe 一样原生目录形态发布并合并进主包根目录。
$mailProject = Join-Path $desktop 'Coax.MailService\Coax.MailService.csproj'
$mailOut = Join-Path $out 'mailservice'
$mailArgs = @(
    'publish', $mailProject,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    # AOT 的隐式包写独立锁文件，不污染 IL 链路的 packages.lock.json。
    "-p:NuGetLockFilePath=$mailLock",
    "-p:RuntimeFrameworkVersion=$runtimeFrameworkVersion",
    '-p:PublishAot=true',
    '-p:PublishTrimmed=true',
    '-p:TrimMode=full',
    '-p:JsonSerializerIsReflectionEnabledByDefault=false',
    '-p:EnableTrimAnalyzer=true',
    '-p:EnableAotAnalyzer=true',
    '-p:DebugType=none',
    '-p:StripSymbols=true',
    '-p:GenerateDocumentationFile=false',
    '-p:PublishSingleFile=false',
    '-o', $mailOut
)
dotnet @mailArgs
if ($LASTEXITCODE -ne 0) { Write-Output "MAILSERVICE-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
$mailExe = Join-Path $mailOut 'Coax.MailService.exe'
if (-not (Test-Path -LiteralPath $mailExe)) { Write-Output "MAILSERVICE-MISSING $mailExe"; exit 1 }
$mailHome = Join-Path ([IO.Path]::GetTempPath()) ("coax-mail-selftest-" + [guid]::NewGuid().ToString('N'))
& $mailExe --selftest --home $mailHome
$mailSelfTestExit = $LASTEXITCODE
if (Test-Path -LiteralPath $mailHome) { Remove-Item -LiteralPath $mailHome -Recurse -Force }
if ($mailSelfTestExit -ne 0) { Write-Output "MAILSERVICE-SELFTEST-FAILED exit=$mailSelfTestExit"; exit 1 }
$added = 0
foreach ($f in Get-ChildItem -LiteralPath $mailOut -Recurse -File) {
    $rel = $f.FullName.Substring($mailOut.Length + 1)
    $dest = Join-Path $out $rel
    if (Test-Path -LiteralPath $dest) { continue }
    $destDir = Split-Path -Parent $dest
    if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
    Copy-Item -LiteralPath $f.FullName -Destination $dest -Force
    $added++
}
Remove-Item -LiteralPath $mailOut -Recurse -Force
Write-Output ("MAILSERVICE-MERGE added={0}" -f $added)

# Coax.Spike 是 IL/AOT 对比的效率运行器：单独目录，不进主包（否则它的依赖会计入包体）。
if (-not $SkipSpike) {
    $spikeProject = Join-Path $desktop 'Coax.Spike\Coax.Spike.csproj'
    $spikeOut = "$out-spike"
    if ((Test-Path $spikeOut) -and -not $NoClean) { Remove-PublishedTree $spikeOut }
    New-Item -ItemType Directory -Force -Path $spikeOut | Out-Null
    $spikeArgs = @(
        'publish', $spikeProject,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'true',
        # AOT 的隐式包（ILCompiler / ILLink）写进独立锁文件，不污染 IL 链路的 packages.lock.json：
        # 后者一旦多出这两项，IL 的 --locked-mode restore 会报 NU1004。
        "-p:NuGetLockFilePath=$spikeLock",
        "-p:RuntimeFrameworkVersion=$runtimeFrameworkVersion",
        '-p:PublishAot=true',
        '-p:PublishTrimmed=true',
        '-p:TrimMode=full',
        '-p:JsonSerializerIsReflectionEnabledByDefault=false',
        '-p:EnableTrimAnalyzer=true',
        '-p:EnableAotAnalyzer=true',
        '-p:DebugType=none',
        '-p:StripSymbols=true',
        '-p:GenerateDocumentationFile=false',
        '-p:PublishSingleFile=false',
        '-o', $spikeOut
    )
    dotnet @spikeArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "SPIKE-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
    Get-ChildItem $spikeOut -Recurse -File -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force
    # tc / tcp 场景要跑同目录的桌面宿主与随包 ConPTY：AOT 的桌面 exe 不随 Spike 发布产出，补一份，
    # 否则这两个场景在 AOT 产物目录里只能回退 kernel32 / 找不到 Coax.Desktop.exe。
    $deskExe = Join-Path $out 'Coax.Desktop.exe'
    if ((Test-Path -LiteralPath $deskExe) -and -not (Test-Path -LiteralPath (Join-Path $spikeOut 'Coax.Desktop.exe'))) {
        Copy-Item -LiteralPath $deskExe -Destination $spikeOut -Force
    }
    # host 场景要在 Spike 目录里起 ACP 宿主并拉 mock：同样补这两份 AOT 产物，
    # 否则场景会回退到 bin 下的 IL 副本或直接报 HOST-AVAILABLE 失败。
    foreach ($name in @('Coax.AcpHost.exe', 'Coax.AgentHost.exe', 'Coax.MockAgent.exe')) {
        $src = Join-Path $out $name
        if ((Test-Path -LiteralPath $src) -and -not (Test-Path -LiteralPath (Join-Path $spikeOut $name))) {
            Copy-Item -LiteralPath $src -Destination $spikeOut -Force
        }
    }
    $conptySrc = Join-Path $out 'conpty'
    if ((Test-Path -LiteralPath $conptySrc) -and -not (Test-Path -LiteralPath (Join-Path $spikeOut 'conpty'))) {
        Copy-Item -LiteralPath $conptySrc -Destination $spikeOut -Recurse -Force
    }
    Write-Output ("SPIKE-OUT {0}" -f $spikeOut)
}

# NativeAOT 的原生符号（SkiaSharp / HarfBuzzSharp / 本程序）不属于合规包。
Get-ChildItem $out -Recurse -File -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force

$files = @(Get-ChildItem $out -Recurse -File)
$sizeMb = [math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 1)
$pdbs = @($files | Where-Object { $_.Extension -eq '.pdb' })

Write-Output ("OUT {0}" -f $out)
Write-Output ("FORM aot  runtime={0}  self-contained  trim=full" -f $Runtime)
Write-Output ("SIZE {0:N1} MiB  FILES {1}  PDB {2}  LIMIT {3} MiB" -f $sizeMb, $files.Count, $pdbs.Count, $MaxSizeMB)

if ($pdbs.Count -gt 0) {
    Write-Output "PACKAGE-PDB-FOUND 发布目录仍有 PDB，判为不合规"
    exit 1
}
if ($sizeMb -gt $MaxSizeMB) {
    Write-Output "PACKAGE-TOO-LARGE 整包 $sizeMb MiB 超过上限 $MaxSizeMB MiB"
    exit 1
}

$formPath = Join-Path $repo "artifacts\.publish-form-$Runtime-aot.txt"
New-Item -ItemType Directory -Force -Path (Split-Path $formPath -Parent) | Out-Null
Set-Content -LiteralPath $formPath -Value 'aot' -NoNewline -Encoding ascii
Write-Output "FORM-TAG aot"

exit 0
