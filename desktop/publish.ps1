<#
发布脚本：产出单包自包含的 Coax.Desktop.exe（plan §4/#7「单包体」）。

用法：
    pwsh -File publish.ps1                 # 默认 Release / win-x64 / 自包含单文件
    pwsh -File publish.ps1 -Runtime linux-x64
    pwsh -File publish.ps1 -NoClean        # 保留上次输出目录

产物：<repo>/artifacts/<runtime>/Coax.Desktop.exe （单文件；不含 PDB，便于做「单包」验收）
#>
param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [switch]$NoClean
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
$project = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$out = Join-Path $repo "artifacts\$Runtime"

if (-not (Test-Path $project)) { Write-Output "MISSING-PROJECT $project"; exit 2 }
if ((Test-Path $out) -and -not $NoClean) { Remove-Item $out -Recurse -Force }

# DebugType=none：单包验收只应看到 1 个 exe（PDB 是调试附属物，不进发布包）。
dotnet publish $project -c $Configuration -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none -p:GenerateDocumentationFile=false `
    -o $out
if ($LASTEXITCODE -ne 0) { Write-Output "PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }

# SkiaSharp / HarfBuzzSharp 会把自己包内的 .pdb 带进发布目录；单包验收只留 1 个 exe。
Get-ChildItem $out -File -Filter *.pdb | Remove-Item -Force

$files = Get-ChildItem $out -File
Write-Output ("OUT {0}" -f $out)
foreach ($f in $files) { Write-Output ("  {0}  {1:N1} MB" -f $f.Name, ($f.Length / 1MB)) }
Write-Output ("FILE-COUNT {0}" -f $files.Count)
exit 0
