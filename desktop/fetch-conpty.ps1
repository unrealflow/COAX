<#
随包 ConPTY 后端下载（winconpty + OpenConsole，MIT，见 conpty\LICENSE.txt）。

仓库只保留 LICENSE.txt，conpty.dll / OpenConsole.exe 不入库：编译前由本脚本按需取到
desktop\Coax.Desktop\conpty\<rid>\。来源是 NuGet 包 Microsoft.Windows.Console.ConPTY
（microsoft/terminal 的官方发布产物），版本固定在 -Version 的默认值。

用法：
    pwsh -File fetch-conpty.ps1                      # 缺失或版本标记不符时下载，齐备则跳过
    pwsh -File fetch-conpty.ps1 -Force               # 无条件重新取一遍（换版本时用）
    pwsh -File fetch-conpty.ps1 -Destination <dir>   # 取到别处（核对产物用）

退出码：0 就绪（含跳过）；1 下载/解包失败。调用方按「运行期回退 kernel32」处理，不阻断编译。
#>
param(
    [string]$Version = '1.25.260930003',
    [string]$Destination,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$desktop = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = if ($Destination) { $Destination } else { Join-Path $desktop 'Coax.Desktop\conpty' }
$markerPath = Join-Path $dest 'version.txt'

# 包内布局：dll 在 runtimes\<rid>\native，host 在 build\native\runtimes\<arch>。
$rids = @(
    @{ Rid = 'win-x64'; Native = 'runtimes/win-x64/native/conpty.dll'; Host = 'build/native/runtimes/x64/OpenConsole.exe' },
    @{ Rid = 'win-arm64'; Native = 'runtimes/win-arm64/native/conpty.dll'; Host = 'build/native/runtimes/arm64/OpenConsole.exe' }
)

$missing = @($rids | Where-Object {
        -not (Test-Path -LiteralPath (Join-Path $dest "$($_.Rid)\conpty.dll")) -or
        -not (Test-Path -LiteralPath (Join-Path $dest "$($_.Rid)\OpenConsole.exe"))
    })
$current = if (Test-Path -LiteralPath $markerPath) { (Get-Content -LiteralPath $markerPath -Raw).Trim() } else { '' }

if (-not $Force -and $missing.Count -eq 0 -and $current -eq $Version) {
    Write-Output "CONPTY-READY $dest  (v$Version)"
    exit 0
}

$packageId = 'microsoft.windows.console.conpty'
$url = "https://api.nuget.org/v3-flatcontainer/$packageId/$Version/$packageId.$Version.nupkg"
$work = Join-Path $env:TEMP ('coax-conpty-' + [guid]::NewGuid().ToString('N'))
if (-not (Test-Path -LiteralPath $work)) { New-Item -ItemType Directory -Path $work | Out-Null }
$nupkg = Join-Path $work 'conpty.nupkg'

function Remove-Work {
    param([string]$Path)
    # 只删本脚本刚建的 GUID 临时目录（白名单：%TEMP% 之下，且不等于 %TEMP% 本身）。
    $tmpRoot = [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\')
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($full.Length -gt $tmpRoot.Length -and
        $full.StartsWith($tmpRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $full -Recurse -Force -ErrorAction SilentlyContinue
    }
}

try {
    Write-Output "CONPTY-FETCH $packageId $Version"
    Invoke-WebRequest -Uri $url -OutFile $nupkg
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
    try {
        foreach ($rid in $rids) {
            $target = Join-Path $dest $rid.Rid
            if (-not (Test-Path -LiteralPath $target)) { New-Item -ItemType Directory -Force -Path $target | Out-Null }
            foreach ($entry in @(
                    @{ Path = $rid.Native; Name = 'conpty.dll' },
                    @{ Path = $rid.Host; Name = 'OpenConsole.exe' })) {
                $item = $zip.GetEntry($entry.Path)
                if ($null -eq $item) { throw "包内缺少 $($entry.Path)" }
                [IO.Compression.ZipFileExtensions]::ExtractToFile($item, (Join-Path $target $entry.Name), $true)
            }
            $dll = Join-Path $target 'conpty.dll'
            $hostExe = Join-Path $target 'OpenConsole.exe'
            Write-Output ("CONPTY {0}  conpty.dll {1:N0} B v{2}  OpenConsole.exe {3:N0} B" -f
                $rid.Rid, (Get-Item -LiteralPath $dll).Length, (Get-Item -LiteralPath $dll).VersionInfo.FileVersion,
                (Get-Item -LiteralPath $hostExe).Length)
        }
    }
    finally { $zip.Dispose() }
    Set-Content -LiteralPath $markerPath -Value $Version -NoNewline -Encoding ascii
}
catch {
    Write-Output "CONPTY-FAILED $($_.Exception.Message)"
    exit 1
}
finally { Remove-Work $work }

Write-Output "CONPTY-READY $dest  (v$Version)"
exit 0
