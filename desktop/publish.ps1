<#
发布脚本：产出 win64 自包含、无 PDB 的合规包（默认上限 200 MiB），供 build.ps1 / run.ps1 默认消费。

用法：
    pwsh -File publish.ps1                         # 默认：目录形态（exe + 依赖），自包含 win-x64，无 PDB，纯 IL
    pwsh -File publish.ps1 -R2R                    # 同样形态但开 R2R（复合映像，体积更大、冷启动更快）
    pwsh -File publish.ps1 -SingleFile             # 单文件形态（1 个 exe；每次换包后的首次启动多 ~3.5 s 解压）
    pwsh -File publish.ps1 -SingleFile -Compress   # 单文件 + 压缩（约 47 MiB，首次启动更慢）
    pwsh -File publish.ps1 -NoClean                # 保留上次输出目录
    pwsh -File publish.ps1 -MaxSizeMB 200          # 体积闸门（默认 200，超出即失败）

产物：<repo>/artifacts/<runtime>/ 。输出目录里不得有 *.pdb；整包体积超过 -MaxSizeMB 时以退出码 1 失败。
发布成功后把形态写进 artifacts\.publish-form-<runtime>.txt（il / r2r），run.ps1 据此判断要不要重发。
#>
param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [switch]$SingleFile,
    [switch]$Compress,
    [switch]$R2R,
    [int]$MaxSizeMB = 200,
    [switch]$NoClean,
    [switch]$SkipMockAgent,
    [switch]$SkipSpike,
    [string]$OutputDir = ''
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
$project = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$mockProject = Join-Path $desktop 'Coax.MockAgent\Coax.MockAgent.csproj'
$hostProject = Join-Path $desktop 'Coax.AcpHost\Coax.AcpHost.csproj'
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
# 默认纯 IL 发布（PublishReadyToRun=false）：包体小、发布快。加 -R2R 才把 BCL / Avalonia /
# 本程序的 IL 预编译成本机码（目录形态再合成复合映像），冷启动更快。
$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:DebugType=none',
    '-p:GenerateDocumentationFile=false',
    "-p:PublishReadyToRun=$($R2R.IsPresent.ToString().ToLowerInvariant())",
    '-o', $out
)
if ($SingleFile) {
    $publishArgs += '-p:PublishSingleFile=true'
    $publishArgs += '-p:IncludeNativeLibrariesForSelfExtract=true'
    if ($Compress) { $publishArgs += '-p:EnableCompressionInSingleFile=true' }
}
else {
    $publishArgs += '-p:PublishSingleFile=false'
    # 目录形态再合成一张 R2R 复合映像：程序集共享同一份预编译结果，冷启动少一轮
    # 逐程序集装配与 JIT（实测启动到窗口可见 0.90 s → 0.64 s）。
    # 单文件形态不支持复合 R2R，所以只在这里开；默认不开。
    if ($R2R) { $publishArgs += '-p:PublishReadyToRunComposite=true' }
}

dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { Write-Output "PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }

# --mock 零额度冒烟要用 MockAgent：目录形态合并进主包根目录（应用目录优先于 bin 回退）。
# 主包已有同一份 BCL，只补缺失文件；单文件形态会把 70 MB 运行时再打一份。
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
if (-not $SkipMockAgent) {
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

# SkiaSharp / HarfBuzzSharp 会把包内原生 .pdb 复制进发布目录（约 100 MiB），单文件/目录都不该带。
Get-ChildItem $out -Recurse -File -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force

$files = @(Get-ChildItem $out -Recurse -File)
$sizeMb = [math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 1)
$pdbs = @($files | Where-Object { $_.Extension -eq '.pdb' })

Write-Output ("OUT {0}" -f $out)
Write-Output ("FORM {0}  runtime={1}  self-contained" -f $(if ($SingleFile) { 'single-file' } else { 'folder' }), $Runtime)
Write-Output ("SIZE {0:N1} MiB  FILES {1}  PDB {2}  LIMIT {3} MiB" -f $sizeMb, $files.Count, $pdbs.Count, $MaxSizeMB)

if ($pdbs.Count -gt 0) {
    Write-Output "PACKAGE-PDB-FOUND 发布目录仍有 PDB，判为不合规"
    exit 1
}
if ($sizeMb -gt $MaxSizeMB) {
    Write-Output "PACKAGE-TOO-LARGE 整包 $sizeMb MiB 超过上限 $MaxSizeMB MiB"
    exit 1
}

# 形态标记放在发布目录外：run.ps1 默认要纯 IL，看到旧标记（或没有标记）就重发。
# 自定义 -OutputDir 是旁路产物（例如单文件对比），不能改写默认基线的标记。
$form = if ($R2R) { 'r2r' } else { 'il' }
if ($OutputDir) {
    Write-Output "FORM-TAG skipped  custom-out=$out"
}
else {
    $formPath = Join-Path $repo "artifacts\.publish-form-$Runtime.txt"
    Set-Content -LiteralPath $formPath -Value $form -NoNewline -Encoding ascii
    Write-Output "FORM-TAG $form"
}

exit 0
