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
    [switch]$NoClean
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
$project = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$out = Join-Path $repo "artifacts\$Runtime"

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
$formPath = Join-Path $repo "artifacts\.publish-form-$Runtime.txt"
$form = if ($R2R) { 'r2r' } else { 'il' }
Set-Content -LiteralPath $formPath -Value $form -NoNewline -Encoding ascii
Write-Output "FORM-TAG $form"

exit 0
