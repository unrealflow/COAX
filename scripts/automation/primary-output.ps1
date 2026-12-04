# ChatACP Automation — Primary 输出落盘脚本
# 输入（三选一，按优先级）：
#   1. $env:CHATACP_PRIMARY_OUTPUT_FILE  临时输入文件路径
#   2. $env:CHATACP_PRIMARY_OUTPUT      内联文本（小输出）
#   3. stdin                             管道输入
# 输出：.chatacp/validation/primary-output/<timestamp>.md + last.md + index.ndjson

$ErrorActionPreference = 'Stop'

$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$outDir = Join-Path $root '.chatacp\validation\primary-output'
[System.IO.Directory]::CreateDirectory($outDir) | Out-Null

$text = $null
if ($env:CHATACP_PRIMARY_OUTPUT_FILE -and (Test-Path -LiteralPath $env:CHATACP_PRIMARY_OUTPUT_FILE)) {
    $text = [System.IO.File]::ReadAllText($env:CHATACP_PRIMARY_OUTPUT_FILE, [System.Text.UTF8Encoding]::new($false))
} elseif ($env:CHATACP_PRIMARY_OUTPUT) {
    $text = $env:CHATACP_PRIMARY_OUTPUT
} else {
    $text = [Console]::In.ReadToEnd()
}
if ($null -eq $text) { $text = '' }

$utf8 = [System.Text.UTF8Encoding]::new($false)
$bytes = $utf8.GetByteCount($text)
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$file = Join-Path $outDir "$stamp.md"
[System.IO.File]::WriteAllText($file, $text, $utf8)
[System.IO.File]::WriteAllText((Join-Path $outDir 'last.md'), $text, $utf8)

$entry = [ordered]@{
    ts      = (Get-Date).ToString('o')
    turnId  = $env:CHATACP_TURN_ID
    bytes   = $bytes
    file    = $file
    preview = ($text -replace '\s+', ' ').Substring(0, [Math]::Min(120, $text.Length))
} | ConvertTo-Json -Compress
[System.IO.File]::AppendAllText((Join-Path $outDir 'index.ndjson'), $entry + "`n", $utf8)

Write-Output ("[primary-output] {0} bytes -> {1}" -f $bytes, $file)
