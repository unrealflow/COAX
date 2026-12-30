<#
包产物完整性校验（只定义函数，不执行动作）：build.ps1、run.ps1、publish.ps1 共用。

发布物以目录根下的 .coax-package.json 清单为准：清单列出每个文件的相对路径 / 大小 / SHA256。
run.ps1 在复制前与启动前逐项核对，并检查 Coax.Desktop.dll 里的编译 XAML 标记，
避免「死机时只写了一半的 DLL」被增量构建和启动脚本继续当成有效产物。
#>

Add-Type -AssemblyName System.Reflection.Metadata -ErrorAction SilentlyContinue

function Get-CoaxBuildSourceFiles {
    param([string]$Repo)

    $extensions = @('.cs', '.axaml', '.csproj', '.props', '.targets', '.slnx', '.json', '.resx', '.ico', '.png', '.svg', '.ttf', '.ps1', '.config', '.nupkg')
    $files = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
    foreach ($root in @((Join-Path $Repo 'desktop'), (Join-Path $Repo 'server\ChatACP.WorkerServer.Core'))) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File | Where-Object {
                $_.FullName -notmatch '\\(bin|obj)[^\\]*\\' -and $extensions -contains $_.Extension
            }) {
            $files.Add($file)
        }
    }
    foreach ($extra in @((Join-Path $Repo 'NuGet.config'), (Join-Path $Repo 'build.ps1'))) {
        if (Test-Path -LiteralPath $extra) { $files.Add((Get-Item -LiteralPath $extra)) }
    }
    $buildScripts = Join-Path $Repo 'scripts\build'
    if (Test-Path -LiteralPath $buildScripts) {
        foreach ($file in Get-ChildItem -LiteralPath $buildScripts -File -Filter '*.ps1') { $files.Add($file) }
    }
    return @($files | Sort-Object FullName -Unique)
}

function Get-CoaxBuildFingerprint {
    param(
        [string]$Repo,
        [System.IO.FileInfo[]]$SourceFiles,
        [string]$Variant,
        [string]$Configuration,
        [bool]$DevMode,
        [bool]$PackageMode,
        [bool]$SingleFile,
        [bool]$Compress,
        [bool]$Probe,
        [string]$OutDirFull
    )

    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $buffer = New-Object byte[] 65536
        foreach ($file in $SourceFiles) {
            $header = [Text.Encoding]::UTF8.GetBytes("$($file.FullName.Substring($Repo.Length + 1))|$($file.Length)|")
            [void]$sha.TransformBlock($header, 0, $header.Length, $null, 0)
            $stream = [IO.File]::OpenRead($file.FullName)
            try {
                while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    [void]$sha.TransformBlock($buffer, 0, $read, $null, 0)
                }
            }
            finally { $stream.Dispose() }
        }
        $tail = [Text.Encoding]::UTF8.GetBytes("|$Variant|$Configuration|$DevMode|$PackageMode|$SingleFile|$Compress|$Probe|$OutDirFull")
        [void]$sha.TransformBlock($tail, 0, $tail.Length, $null, 0)
        [void]$sha.TransformFinalBlock([byte[]]::new(0), 0, 0)
        return (($sha.Hash | ForEach-Object { $_.ToString('x2') }) -join '')
    }
    finally { $sha.Dispose() }
}

function Get-CoaxFileSha256 {
    param([string]$Path)

    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $stream = [IO.File]::OpenRead($Path)
        try { return ([Convert]::ToHexString($sha.ComputeHash($stream))).ToLowerInvariant() }
        finally { $stream.Dispose() }
    }
    finally { $sha.Dispose() }
}

function Get-CoaxManifestPath {
    param([string]$Dir)
    return (Join-Path $Dir '.coax-package.json')
}

function Test-CoaxCompiledXaml {
    param([string]$AssemblyPath)

    if (-not (Test-Path -LiteralPath $AssemblyPath -PathType Leaf)) { return 'Coax.Desktop.dll 缺失' }
    try {
        $compiledParents = [System.Collections.Generic.HashSet[string]]::new()
        $hasAvaloniaResources = $false
        $stream = [IO.File]::Open($AssemblyPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        try {
            $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
            try {
                if (-not $pe.HasMetadata) { return 'Coax.Desktop.dll 不是有效的托管 PE 文件（可能写了一半）' }
                $md = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
                foreach ($h in $md.ManifestResources) {
                    if ($md.GetString($md.GetManifestResource($h).Name) -eq '!AvaloniaResources') {
                        $hasAvaloniaResources = $true
                    }
                }
                foreach ($h in $md.TypeDefinitions) {
                    $td = $md.GetTypeDefinition($h)
                    $name = $md.GetString($td.Name)
                    if (-not $name.StartsWith('XamlClosure_', [StringComparison]::Ordinal)) { continue }
                    $declaring = $td.GetDeclaringType()
                    if ($declaring.IsNil) { continue }
                    $parent = $md.GetTypeDefinition($declaring)
                    $full = $md.GetString($parent.Namespace) + '.' + $md.GetString($parent.Name)
                    [void]$compiledParents.Add($full)
                }
            }
            finally { $pe.Dispose() }
        }
        finally { $stream.Dispose() }

        if (-not $hasAvaloniaResources) { return 'Coax.Desktop.dll 缺少 !AvaloniaResources 资源（可能写了一半）' }
        $missing = @(@('Coax.Desktop.App', 'Coax.Desktop.Views.MainWindow') | Where-Object { -not $compiledParents.Contains($_) })
        if ($missing.Count -gt 0) {
            return "Coax.Desktop.dll 缺少已编译 XAML 标记：$($missing -join ', ')（发布 DLL 不完整，需要重新编译）"
        }
        $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($AssemblyPath))
        foreach ($needle in @('/App.axaml', '/Views/MainWindow.axaml')) {
            if (-not $text.Contains($needle)) { return "Coax.Desktop.dll 缺少 XAML 资源 $needle（产物不完整）" }
        }
        return $null
    }
    catch {
        return ("Coax.Desktop.dll 无法读取或已损坏：" + $_.Exception.Message)
    }
}

<#
清掉 Coax.Desktop 的 RID 中间产物。只有发布物已被证明不完整/损坏、或显式 -Force 时调用：
正常增量发布依赖 MSBuild 的增量判断，只有「死机留下的半成品」必须绕开缓存。
#>
function Reset-CoaxDesktopRidCache {
    param(
        [string]$Repo,
        [string]$Configuration = 'Release',
        [string]$Tfm = 'net11.0'
    )

    $projectDir = Join-Path $Repo 'desktop\Coax.Desktop'
    foreach ($path in @(
            (Join-Path $projectDir "bin\$Configuration\$Tfm\win-x64"),
            (Join-Path $projectDir "obj\$Configuration\$Tfm\win-x64"))) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force
            Write-Output "CLEAN $path"
        }
    }
}

<#
检查包目录的结构完整性（不读清单）：
- 必需文件存在且非空；
- 目录形态下 Coax.Desktop.dll 的编译 XAML 标记齐全。
#>
function Test-CoaxPackageStructure {
    param(
        [string]$Dir,
        [switch]$SingleFile,
        [switch]$RequireMockAgent,
        [switch]$RequireAcpHost,
        [switch]$RequireSuperAgent,
        [switch]$RequireMailService
    )

    $reasons = [System.Collections.Generic.List[string]]::new()
    if (-not (Test-Path -LiteralPath $Dir -PathType Container)) {
        $reasons.Add("发布目录不存在：$Dir")
        return [pscustomobject]@{ Ok = $false; Reasons = @($reasons) }
    }

    $required = [System.Collections.Generic.List[string]]::new()
    if ($SingleFile) {
        $required.Add('Coax.Desktop.exe')
    }
    else {
        foreach ($name in @('Coax.Desktop.exe', 'Coax.Desktop.dll', 'Coax.Desktop.deps.json', 'Coax.Desktop.runtimeconfig.json')) {
            $required.Add($name)
        }
    }
    if ($RequireAcpHost) {
        foreach ($name in @('Coax.AcpHost.exe', 'Coax.AcpHost.dll', 'Coax.AcpHost.deps.json', 'Coax.AcpHost.runtimeconfig.json')) {
            $required.Add($name)
        }
    }
    if ($RequireSuperAgent) {
        foreach ($name in @('Coax.SuperAgent.exe', 'Coax.SuperAgent.dll', 'Coax.SuperAgent.deps.json', 'Coax.SuperAgent.runtimeconfig.json')) {
            $required.Add($name)
        }
    }
    if ($RequireMockAgent) { $required.Add('Coax.MockAgent.exe') }
    # 邮箱服务自包含单文件：发布时只落一个 exe（压缩单文件不产生旁挂 dll / deps）。
    if ($RequireMailService) { $required.Add('Coax.MailService.exe') }

    foreach ($name in $required) {
        $path = Join-Path $Dir $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            $reasons.Add("必需文件缺失：$name")
            continue
        }
        if ((Get-Item -LiteralPath $path).Length -le 0) {
            $reasons.Add("必需文件为空：$name")
        }
    }

    if (-not $SingleFile) {
        $xamlError = Test-CoaxCompiledXaml -AssemblyPath (Join-Path $Dir 'Coax.Desktop.dll')
        if ($xamlError) { $reasons.Add($xamlError) }
    }

    return [pscustomobject]@{ Ok = ($reasons.Count -eq 0); Reasons = @($reasons) }
}

function Write-CoaxPackageManifest {
    param(
        [string]$Dir,
        [string]$Runtime = 'win-x64',
        [string]$SourceFingerprint = '',
        [string]$FingerprintInputs = ''
    )

    $manifestPath = Get-CoaxManifestPath -Dir $Dir
    if (Test-Path -LiteralPath $manifestPath) { Remove-Item -LiteralPath $manifestPath -Force }

    $base = [IO.Path]::GetFullPath($Dir)
    $entries = [System.Collections.Generic.List[object]]::new()
    foreach ($file in @(Get-ChildItem -LiteralPath $base -Recurse -File | Sort-Object FullName)) {
        $rel = [IO.Path]::GetRelativePath($base, $file.FullName).Replace('\', '/')
        if ($rel -eq '.coax-package.json') { continue }
        $entries.Add([ordered]@{
                path   = $rel
                size   = [int64]$file.Length
                sha256 = (Get-CoaxFileSha256 -Path $file.FullName)
            })
    }

    $inputsObject = $null
    if ($FingerprintInputs) { $inputsObject = $FingerprintInputs | ConvertFrom-Json }
    $manifest = [ordered]@{
        schema            = 1
        createdAt         = [DateTime]::UtcNow.ToString('o')
        runtime           = $Runtime
        sourceFingerprint = $SourceFingerprint
        fingerprintInputs = $inputsObject
        files             = @($entries)
    }
    $json = $manifest | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($manifestPath, $json + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    return $manifestPath
}

<#
完整校验一个发布目录：
- StructuralOk：必需文件、编译 XAML 结构；
- ManifestOk：清单存在、文件无缺失/无多余、大小与 SHA256 全部一致；
- Fresh：清单记录的源码指纹与当前源码一致；
- Ok：以上三项全部通过。
传入 -ExpectedFingerprint 时直接与调用方刚算出的指纹比对；否则可用 -RequireCurrent 按清单里的参数重算。
#>
function Test-CoaxPackageIntegrity {
    param(
        [string]$Repo,
        [string]$Dir,
        [string]$ExpectedFingerprint = '',
        [switch]$RequireCurrent,
        [switch]$SingleFile,
        [switch]$RequireMockAgent,
        [switch]$RequireAcpHost,
        [switch]$RequireSuperAgent,
        [switch]$RequireMailService
    )

    $reasons = [System.Collections.Generic.List[string]]::new()
    $structure = Test-CoaxPackageStructure -Dir $Dir -SingleFile:$SingleFile `
        -RequireMockAgent:$RequireMockAgent -RequireAcpHost:$RequireAcpHost -RequireSuperAgent:$RequireSuperAgent `
        -RequireMailService:$RequireMailService
    foreach ($reason in $structure.Reasons) { $reasons.Add($reason) }

    $manifest = $null
    $manifestProblems = [System.Collections.Generic.List[string]]::new()
    $manifestPath = Get-CoaxManifestPath -Dir $Dir
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        $manifestProblems.Add('缺少发布清单 .coax-package.json')
    }
    else {
        try {
            $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
            if ([int]$manifest.schema -ne 1) { $manifestProblems.Add('发布清单版本不支持') }
            $entries = @($manifest.files)
            if ($entries.Count -eq 0) { $manifestProblems.Add('发布清单没有文件条目') }

            $base = [IO.Path]::GetFullPath($Dir)
            $listed = [System.Collections.Generic.HashSet[string]]::new()
            foreach ($entry in $entries) {
                $rel = ([string]$entry.path).Replace('\', '/')
                if ([string]::IsNullOrWhiteSpace($rel) -or [IO.Path]::IsPathRooted($rel) -or $rel -eq '.coax-package.json' -or
                    $rel -match '(^|/)\.\.(/|$)') {
                    $manifestProblems.Add("发布清单条目非法：$rel")
                    continue
                }
                if (-not $listed.Add($rel)) {
                    $manifestProblems.Add("发布清单条目重复：$rel")
                    continue
                }
                $full = Join-Path $base $rel
                if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
                    $manifestProblems.Add("发布文件缺失：$rel")
                    continue
                }
                $item = Get-Item -LiteralPath $full
                if ([int64]$item.Length -ne [int64]$entry.size) {
                    $manifestProblems.Add("发布文件大小不符：$rel")
                    continue
                }
                $actualSha = Get-CoaxFileSha256 -Path $full
                if ($actualSha -ne ([string]$entry.sha256).ToLowerInvariant()) {
                    $manifestProblems.Add("发布文件哈希不符：$rel")
                }
            }
            if (Test-Path -LiteralPath $base -PathType Container) {
                foreach ($file in @(Get-ChildItem -LiteralPath $base -Recurse -File)) {
                    $rel = [IO.Path]::GetRelativePath($base, $file.FullName).Replace('\', '/')
                    if ($rel -ne '.coax-package.json' -and -not $listed.Contains($rel)) {
                        $manifestProblems.Add("发布目录存在清单外文件：$rel")
                    }
                }
            }
        }
        catch {
            $manifestProblems.Add("发布清单无法解析：" + $_.Exception.Message)
        }
    }
    foreach ($reason in $manifestProblems) { $reasons.Add($reason) }
    $manifestOk = ($manifestProblems.Count -eq 0)

    $fresh = $false
    if ($ExpectedFingerprint) {
        if ($manifest -and ([string]$manifest.sourceFingerprint -eq $ExpectedFingerprint)) {
            $fresh = $true
        }
        else {
            $reasons.Add('产物源码指纹与当前版本不一致（产物已过期）')
        }
    }
    elseif ($RequireCurrent) {
        if ($manifest -and $manifest.fingerprintInputs -and -not [string]::IsNullOrWhiteSpace([string]$manifest.sourceFingerprint)) {
            try {
                $inputs = $manifest.fingerprintInputs
                $sourceFiles = Get-CoaxBuildSourceFiles -Repo $Repo
                $current = Get-CoaxBuildFingerprint -Repo $Repo -SourceFiles $sourceFiles `
                    -Variant ([string]$inputs.variant) -Configuration ([string]$inputs.configuration) `
                    -DevMode ([bool]$inputs.devMode) -PackageMode ([bool]$inputs.packageMode) `
                    -SingleFile ([bool]$inputs.singleFile) -Compress ([bool]$inputs.compress) `
                    -Probe ([bool]$inputs.probe) -OutDirFull ([string]$inputs.outDirFull)
                if ($current -eq [string]$manifest.sourceFingerprint) {
                    $fresh = $true
                }
                else {
                    $reasons.Add('源码已变化，发布物不是当前源码版本')
                }
            }
            catch {
                $reasons.Add("无法核对源码指纹：" + $_.Exception.Message)
            }
        }
        else {
            $reasons.Add('发布清单缺少源码指纹，无法确认是否为当前版本')
        }
    }

    return [pscustomobject]@{
        Ok           = ($structure.Ok -and $manifestOk -and $fresh)
        StructuralOk = $structure.Ok
        ManifestOk   = $manifestOk
        Fresh        = $fresh
        Reasons      = @($reasons)
        Manifest     = $manifest
        ManifestPath = $manifestPath
    }
}
