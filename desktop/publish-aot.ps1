<#
NativeAOT 发布脚本：产出 win-x64 自包含 AOT 合规包（默认 artifacts\win-x64-aot）。

用法：
    pwsh -File desktop\publish-aot.ps1                          # 默认：Release / win-x64 / artifacts\win-x64-aot
    pwsh -File desktop\publish-aot.ps1 -Configuration Debug     # Debug AOT（带更多断言）
    pwsh -File desktop\publish-aot.ps1 -Runtime win-arm64       # 指定 RID
    pwsh -File desktop\publish-aot.ps1 -OutputDir D:\coax-aot   # 指定输出目录
    pwsh -File desktop\publish-aot.ps1 -NoClean                 # 保留上次输出目录
    pwsh -File desktop\publish-aot.ps1 -MaxSizeMB 160           # 体积闸门（默认 160 MiB）

产物：<OutputDir>\Coax.Desktop.exe（原生单文件）+ 随包原生库 + Coax.MockAgent.exe（AOT，--mock 用）。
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
    [switch]$SkipSpike
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
$project = Join-Path $desktop 'Coax.Desktop\Coax.Desktop.csproj'
$mockProject = Join-Path $desktop 'Coax.MockAgent\Coax.MockAgent.csproj'
$out = if ($OutputDir) { $OutputDir } else { Join-Path $repo "artifacts\$Runtime-aot" }

# 随包 ConPTY 二进制不入库：发布前补齐（失败不阻断，运行期回退 kernel32）。
$conptyDll = Join-Path $desktop "Coax.Desktop\conpty\$Runtime\conpty.dll"
if (-not (Test-Path -LiteralPath $conptyDll)) {
    & (Join-Path $desktop 'fetch-conpty.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Output 'CONPTY-MISSING 发布包不含随包 ConPTY，运行期回退 kernel32' }
}

if (-not (Test-Path $project)) { Write-Output "MISSING-PROJECT $project"; exit 2 }
if ((Test-Path $out) -and -not $NoClean) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force -Path $out | Out-Null

# NativeAOT 参数集中在 desktop\Directory.Build.props（Condition PublishAot=true）。
# 这里显式再传一次，保证直接调用本脚本也不依赖调用方的命令行状态。
$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:PublishAot=true',
    '-p:PublishTrimmed=true',
    '-p:TrimMode=full',
    '-p:InvariantGlobalization=true',
    '-p:JsonSerializerIsReflectionEnabledByDefault=false',
    '-p:EnableTrimAnalyzer=true',
    '-p:EnableAotAnalyzer=true',
    '-p:DebugType=none',
    '-p:StripSymbols=true',
    '-p:GenerateDocumentationFile=false',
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
        '-p:PublishAot=true',
        '-p:PublishTrimmed=true',
        '-p:TrimMode=full',
        '-p:InvariantGlobalization=true',
        '-p:JsonSerializerIsReflectionEnabledByDefault=false',
        '-p:DebugType=none',
        '-p:StripSymbols=true',
        '-p:GenerateDocumentationFile=false',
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

# Coax.Spike 是 IL/AOT 对比的效率运行器：单独目录，不进主包（否则它的依赖会计入包体）。
if (-not $SkipSpike) {
    $spikeProject = Join-Path $desktop 'Coax.Spike\Coax.Spike.csproj'
    $spikeOut = "$out-spike"
    if ((Test-Path $spikeOut) -and -not $NoClean) { Remove-Item $spikeOut -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $spikeOut | Out-Null
    $spikeArgs = @(
        'publish', $spikeProject,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'true',
        '-p:PublishAot=true',
        '-p:PublishTrimmed=true',
        '-p:TrimMode=full',
        '-p:InvariantGlobalization=true',
        '-p:JsonSerializerIsReflectionEnabledByDefault=false',
        '-p:EnableTrimAnalyzer=true',
        '-p:EnableAotAnalyzer=true',
        '-p:DebugType=none',
        '-p:StripSymbols=true',
        '-p:GenerateDocumentationFile=false',
        '-o', $spikeOut
    )
    dotnet @spikeArgs
    if ($LASTEXITCODE -ne 0) { Write-Output "SPIKE-PUBLISH-FAILED exit=$LASTEXITCODE"; exit 1 }
    Get-ChildItem $spikeOut -Recurse -File -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force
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
