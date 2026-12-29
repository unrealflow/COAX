<#
Agent AOT 校验发布：产物落到 artifacts\<Runtime>-aot-stage，供 run-aot.ps1 复用。
run-aot.ps1 发现启动目录缺失 / 过期，或 stage 比启动目录新时，只把 stage 复制到启动目录，不再重编。

用法：
    pwsh -File desktop\build-aot-stage.ps1                 # Release / win-x64 / 只发 Desktop + AcpHost + SuperAgent + MailService
    pwsh -File desktop\build-aot-stage.ps1 -Force          # 强制重发（完整校验）
    pwsh -File desktop\build-aot-stage.ps1 -WithMock       # 连 Coax.MockAgent 一起发（mock 运行需要）
    pwsh -File desktop\build-aot-stage.ps1 -WithSpike      # 连 Coax.Spike 一起发
    pwsh -File desktop\build-aot-stage.ps1 -Tests          # 发布后跑 server 单测
    pwsh -File desktop\build-aot-stage.ps1 -Runtime win-arm64

产物与跳过规则完全复用 desktop\build-aot.ps1；本脚本只固定 OutputDir，避免碰启动目录。
退出码同 build-aot.ps1：0 成功（含跳过）；1 发布/单测失败；2 缺工程；3 产物被占用。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [switch]$Force,
    [switch]$WithMock,
    [switch]$WithSpike,
    [switch]$Tests,
    [switch]$Detailed
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent $desktop
$stage = Join-Path $repo "artifacts\$Runtime-aot-stage"

$buildParams = @{
    Configuration = $Configuration
    Runtime       = $Runtime
    OutputDir     = $stage
    SkipMockAgent = -not $WithMock.IsPresent
    SkipSpike     = -not $WithSpike.IsPresent
    Force         = $Force.IsPresent
}
if ($Tests.IsPresent) { $buildParams.Tests = $true }
if ($Detailed.IsPresent) { $buildParams.Detailed = $true }

Write-Output ("STAGE {0}" -f $stage)
& (Join-Path $desktop 'build-aot.ps1') @buildParams
exit $LASTEXITCODE
