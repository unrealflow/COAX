<#
发布脚本：产出 win64 自包含、无 PDB 的合规包（默认上限 200 MiB），供 build.ps1 / run.ps1 默认消费。

用法：
    pwsh -File publish.ps1                         # 目录形态（exe + 依赖），自包含 win-x64，无 PDB，纯 IL
    pwsh -File publish.ps1 -NoClean                # 保留上次输出目录
    pwsh -File publish.ps1 -MaxSizeMB 200          # 体积闸门（默认 200，超出即失败）
    pwsh -File publish.ps1 -SkipAcpHost            # 不带 ACP 宿主（运行期回退同进程，会写告警文件）

产物：<repo>/artifacts/<runtime>/（含 Coax.AgentHost.exe：Agent 独立进程宿主，必需；Coax.MailService.exe 与同目录
依赖：邮箱服务，目录形态合并，必需）。输出目录里不得有 *.pdb；整包体积超过 -MaxSizeMB 时以退出码 1 失败。
发布成功前检查必需文件与 Coax.Desktop.dll 的编译 XAML 标记，并在目录根写 .coax-package.json（文件大小/SHA256、
源码指纹与构建参数）；结构或清单校验失败打印 PACKAGE-INVALID 并退出 1。
发布成功后把形态写进 artifacts\.publish-form-<runtime>.txt（固定 il：开发用 IL，发布用 AOT，无 R2R 中间态），
run.ps1 据此判断要不要重发。
#>
param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [int]$MaxSizeMB = 200,
    [switch]$NoClean,
    [switch]$SkipMockAgent,
    [switch]$SkipAcpHost,
    [switch]$SkipSpike,
    [string]$OutputDir = '',
    [string]$SourceFingerprint = '',
    [string]$FingerprintInputs = ''
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
# Windows PowerShell 5.1 缺 .NET Core API：改用 pwsh 7 重新执行本脚本（退出码透传）。
if ($PSVersionTable.PSVersion.Major -lt 7) {
    . (Join-Path $repo 'scripts\build\pwsh7-guard.ps1') -ScriptPath $PSCommandPath -BoundParameters $PSBoundParameters -UnboundArguments $args
    exit $LASTEXITCODE
}
# 优先使用用户级 .NET SDK（%LOCALAPPDATA%\Microsoft\dotnet）：系统级 dotnet 在 PATH 里永远排在前面。
. (Join-Path $repo 'scripts\build\dotnet-env.ps1')
. (Join-Path $repo 'scripts\build\package-integrity.ps1')
$project = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$mockProject = Join-Path $desktop 'Coax.MockAgent\Coax.MockAgent.csproj'
$hostProject = Join-Path $desktop 'Coax.AcpHost\Coax.AcpHost.csproj'
$agentProject = Join-Path $desktop 'Coax.AgentHost\Coax.AgentHost.csproj'
$mailProject = Join-Path $desktop 'Coax.MailService\Coax.MailService.csproj'
$spikeProject = Join-Path $desktop 'Coax.Spike\Coax.Spike.csproj'
$out = if ($OutputDir) {
    # 统一成绝对路径：mock 合批 / spike 旁路目录靠路径前缀截断算相对路径，相对形式会把
    # "artifacts\win-x64-singlefile\mock" 错切进目标目录（实测生成 lefile\mock\...）。
    $full = if ([IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $repo $OutputDir }
    [IO.Path]::GetFullPath($full)
} else { Join-Path $repo "artifacts\$Runtime" }
$spikeOut = "$out-spike"

# 随包 ConPTY 二进制不入库：发布前补齐（失败不阻断，运行期回退 kernel32）。
$conptyDll = Join-Path $desktop 'Coax.Desktop\conpty\win-x64\conpty.dll'
if (-not (Test-Path -LiteralPath $conptyDll)) {
    & (Join-Path $desktop 'fetch-conpty.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Output 'CONPTY-MISSING 发布包不含随包 ConPTY，运行期回退 kernel32' }
}

if (-not (Test-Path $project)) { Write-Output "MISSING-PROJECT $project"; exit 2 }
if ((Test-Path $out) -and -not $NoClean) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force -Path $out | Out-Null

# DebugType=none：不产 managed PDB；GenerateDocumentationFile=false：不产 XML 文档。
# 双轨定稿：IL 只管开发迭代，发布固定走 desktop\build-aot.ps1；这里不再提供 R2R 中间态。
$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:DebugType=none',
    '-p:GenerateDocumentationFile=false',
    '-p:PublishSingleFile=false',
    "-p:PublishReadyToRun=false",
    '-o', $out
)

dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { Write-Output "PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }

# --mock 零额度冒烟要用 MockAgent：目录形态合并进主包根目录（应用目录优先于 bin 回退）。
# 主包已有同一份 BCL，只补缺失文件，子 exe 共享主包运行时。
if (-not $SkipMockAgent) {
    $mockOut = Join-Path $out 'mock'
    $mockArgs = @(
        'publish', $mockProject,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'true',
        '-p:DebugType=none',
        '-p:GenerateDocumentationFile=false',
        '-p:PublishSingleFile=false',
        '-o', $mockOut
    )
    dotnet @mockArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "MOCK-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
    if (-not (Test-Path -LiteralPath (Join-Path $mockOut 'Coax.MockAgent.exe'))) {
        Write-Output "MOCK-MISSING $mockOut"; exit 1
    }
    $added = 0
    foreach ($f in Get-ChildItem -LiteralPath $mockOut -Recurse -File) {
        $rel = $f.FullName.Substring($mockOut.Length + 1)
        $dest = Join-Path $out $rel
        if (Test-Path -LiteralPath $dest) { continue }
        $destDir = Split-Path -Parent $dest
        if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
        Copy-Item -LiteralPath $f.FullName -Destination $dest -Force
        $added++
    }
    Remove-Item -LiteralPath $mockOut -Recurse -Force
    Write-Output ("MOCK-MERGE added={0}" -f $added)
}

# ACP 宿主（§4-7）：agent 进程的父进程。与 MockAgent 同样合并进主包根目录，
# 让 artifacts 里 Coax.Desktop.exe 旁边的 Coax.AcpHost.exe 可直接被解析到。
# 独立开关：-SkipMockAgent 只影响 mock，不再顺带跳过宿主（那是静默降级）。
if (-not $SkipAcpHost) {
    $hostOut = Join-Path $out 'acphost'
    $hostArgs = @(
        'publish', $hostProject,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'true',
        '-p:DebugType=none',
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
    # 发布包缺宿主是明确的功能降级：控制台告警 + 包内告警文件，事后可复核。
    $warning = "ACPHOST-MERGE-SKIPPED by -SkipAcpHost：发布包内没有 Coax.AcpHost.exe，运行时会回退同进程 stdio"
    Write-Output "WARNING $warning"
    Set-Content -LiteralPath (Join-Path $out 'ACPHOST-MERGE-SKIPPED.txt') -Value $warning -Encoding utf8
}

# Agent 宿主独立进程（coax-agent/1）：与 AcpHost 一样合并进主包根目录，
# 让 artifacts 里 Coax.Desktop.exe 旁边的 Coax.AgentHost.exe 被懒启动与免重启重载直接解析到。
$agentOut = Join-Path $out 'agenthost'
$agentArgs = @(
    'publish', $agentProject,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:DebugType=none',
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

# 邮箱服务：桌面只经这个子进程读写邮箱，缺了邮箱面板整页不可用（不做进程内回退）。
# 与其余 exe 一样目录形态发布并合并进主包根目录，共享主包 BCL。
$mailOut = Join-Path $out 'mailservice'
$mailArgs = @(
    'publish', $mailProject,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:PublishSingleFile=false',
    '-p:DebugType=none',
    '-p:GenerateDocumentationFile=false',
    '-o', $mailOut
)
dotnet @mailArgs
if ($LASTEXITCODE -ne 0) { Write-Output "MAILSERVICE-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
$mailExe = Join-Path $mailOut 'Coax.MailService.exe'
if (-not (Test-Path -LiteralPath $mailExe)) { Write-Output "MAILSERVICE-MISSING $mailExe"; exit 1 }
# 产物当场自检（协议协商 / 工具清单 / 凭据加密与迁移 10 项，不联网）；坏包不进发布目录。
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
    if ((Test-Path $spikeOut) -and -not $NoClean) { Remove-Item $spikeOut -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $spikeOut | Out-Null
    $spikeArgs = @(
        'publish', $spikeProject,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'true',
        '-p:DebugType=none',
        '-p:GenerateDocumentationFile=false',
        '-p:PublishSingleFile=false',
        '-p:PublishReadyToRun=false',
        '-o', $spikeOut
    )
    dotnet @spikeArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "SPIKE-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
    Get-ChildItem $spikeOut -Recurse -File -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force
    Write-Output ("SPIKE-OUT {0}" -f $spikeOut)
}

# SkiaSharp / HarfBuzzSharp 会把包内原生 .pdb 复制进发布目录（约 100 MiB），目录形态也不该带。
Get-ChildItem $out -Recurse -File -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force

$files = @(Get-ChildItem $out -Recurse -File)
$sizeMb = [math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 1)
$pdbs = @($files | Where-Object { $_.Extension -eq '.pdb' })

Write-Output ("OUT {0}" -f $out)
Write-Output ("FORM folder  runtime={0}  self-contained" -f $Runtime)
Write-Output ("SIZE {0:N1} MiB  FILES {1}  PDB {2}  LIMIT {3} MiB" -f $sizeMb, $files.Count, $pdbs.Count, $MaxSizeMB)

if ($pdbs.Count -gt 0) {
    Write-Output "PACKAGE-PDB-FOUND 发布目录仍有 PDB，判为不合规"
    exit 1
}
if ($sizeMb -gt $MaxSizeMB) {
    Write-Output "PACKAGE-TOO-LARGE 整包 $sizeMb MiB 超过上限 $MaxSizeMB MiB"
    exit 1
}

# 结构校验在写清单之前：缺宿主/缺 exe/DLL 没有编译 XAML 标记的包不算发布成功。
$structure = Test-CoaxPackageStructure -Dir $out `
    -RequireMockAgent:(-not $SkipMockAgent) -RequireAcpHost:(-not $SkipAcpHost) -RequireAgentHost -RequireMailService
if (-not $structure.Ok) {
    Write-Output "PACKAGE-INVALID $out  $($structure.Reasons -join '；')"
    exit 1
}

$manifestPath = Write-CoaxPackageManifest -Dir $out -Runtime $Runtime `
    -SourceFingerprint $SourceFingerprint -FingerprintInputs $FingerprintInputs
$manifestFiles = @((Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json).files).Count
Write-Output "PACKAGE-MANIFEST $manifestPath  files=$manifestFiles"

if ($SourceFingerprint) {
    $packageCheck = Test-CoaxPackageIntegrity -Repo $repo -Dir $out -ExpectedFingerprint $SourceFingerprint `
        -RequireMockAgent:(-not $SkipMockAgent) `
        -RequireAcpHost:(-not $SkipAcpHost) -RequireAgentHost -RequireMailService
    if (-not $packageCheck.Ok) {
        Write-Output "PACKAGE-INVALID $out  $($packageCheck.Reasons -join '；')"
        exit 1
    }
    Write-Output "PACKAGE-OK files=$manifestFiles  source=$($SourceFingerprint.Substring(0, 12))"
}

# 形态标记放在发布目录外：run.ps1 看到旧标记（或没有标记）就重发。
# 自定义 -OutputDir 是旁路产物（例如对比评测），不能改写默认基线的标记。
$form = 'il'
if ($OutputDir) {
    Write-Output "FORM-TAG skipped  custom-out=$out"
}
else {
    $formPath = Join-Path $repo "artifacts\.publish-form-$Runtime.txt"
    Set-Content -LiteralPath $formPath -Value $form -NoNewline -Encoding ascii
    Write-Output "FORM-TAG $form"
}

exit 0
