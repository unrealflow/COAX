<#
探针反馈环统一入口（docs/design/done/2026-12-09-probe-feedback-loop.md）。

用法：
    pwsh -File scripts/agent/probe.ps1 build [-Force]
    pwsh -File scripts/agent/probe.ps1 shot [-Scenario fold] [-Dir <dir>] [-Autorun "文本"] [-Live] [-Full] [-NoBuild]
    pwsh -File scripts/agent/probe.ps1 shot all [-Dir <dir>] [-Full] [-Live] [-NoBuild]
        # all：逐个场景跑断言并汇总成一份 probe.json（total>0 / failed==0 才算全绿）
    pwsh -File scripts/agent/probe.ps1 assert [-Dir <dir>] [-Json]
    pwsh -File scripts/agent/probe.ps1 logs [-Dir <dir>] [-Tail 40]
    pwsh -File scripts/agent/probe.ps1 ps

判据：退出码 0 全绿 / 1 有红 / 2 探针没跑完（应用自己按 probe.json 收口，见 Services/ProbeSummary.cs）。
产物走影子目录 artifacts\probe\bin，不与正在运行的 Coax.Desktop 争 bin 的句柄；证据默认 artifacts\probe\last。
默认快探针档位（COAX_PROBE_FAST=1）：跳过截图 / 布局树 / 样式转储，采样与断言照跑；-Full 跑全量取证。
#>
param(
    [Parameter(Position = 0)][ValidateSet('build', 'shot', 'assert', 'logs', 'ps')][string]$Command = 'shot',
    [Parameter(Position = 1)][string]$Scenario = 'fold',
    [string]$Dir,
    [string]$Autorun,
    [switch]$Live,
    [switch]$Full,
    [string]$GrokHome,
    [string]$Ssh,
    [int]$SshPort = 0,
    [string]$SshIdentity,
    [switch]$NoBuild,
    [switch]$Force,
    [switch]$Json,
    [int]$Tail = 40
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
# 按 global.json 检索可用 .NET SDK（见 scripts\build\dotnet-env.ps1）。
. (Join-Path $repo 'scripts\build\dotnet-env.ps1')
$shadowDir = Join-Path $repo 'artifacts\probe\bin'
if (-not $Dir) { $Dir = Join-Path $repo 'artifacts\probe\last' }
$Dir = [IO.Path]::GetFullPath($Dir)

# 场景表：环境变量 + mock 默认 autorun（fold 探针要等 probe_tail，得先有一轮）。
$scenarios = [ordered]@{
    'fold'             = @{ Env = 'COAX_PROBE_FOLD';                Value = '1'; Autorun = '列出当前目录文件' }
    'fold-restart'     = @{ Env = 'COAX_PROBE_FOLD';                Value = 'restart'; Autorun = '列出当前目录文件' }
    'chat-column'      = @{ Env = 'COAX_PROBE_CHAT_COLUMN';         Value = '1'; Autorun = '列出当前目录文件' }
    'md-cards'         = @{ Env = 'COAX_PROBE_MD_CARDS';           Value = '1'; Autorun = '列出当前目录文件' }
    'compaction'       = @{ Env = 'COAX_PROBE_COMPACTION';         Value = '1'; Autorun = '列出当前目录文件' }
    'goal'             = @{ Env = 'COAX_PROBE_GOAL';                Value = '1'; Autorun = '列出当前目录文件' }
    'selection'        = @{ Env = 'COAX_PROBE_TRANSCRIPT_SELECTION'; Value = '1'; Autorun = '列出当前目录文件' }
    'keys'             = @{ Env = 'COAX_PROBE_KEYS';                Value = '1'; Autorun = '列出当前目录文件' }
    'source-control'   = @{ Env = 'COAX_PROBE_SOURCECONTROL';       Value = '1'; Autorun = '列出当前目录文件' }
    # 文件面板 Git 装饰：临时仓库（改/删/未跟踪）→ 徽章与着色、目录聚合、筛选态、提交后自动刷新、新建行 U。
    'filetree'         = @{ Env = 'COAX_PROBE_FILETREE';            Value = '1'; Autorun = '' }
    'panes'            = @{ Env = 'COAX_PROBE_PANES';              Value = '1'; Autorun = '列出当前目录文件' }
    'attention'        = @{ Env = 'COAX_PROBE_ATTENTION';          Value = '1'; Autorun = '列出当前目录文件' }
    'wallpaper'        = @{ Env = 'COAX_PROBE_WALLPAPER';          Value = '1'; Autorun = '列出当前目录文件' }
    'freeze'           = @{ Env = 'COAX_PROBE_FREEZE';             Value = '1'; Autorun = '列出当前目录文件' }
    'state-tokens'     = @{ Env = 'COAX_PROBE_STATE_TOKENS';       Value = '1'; Autorun = '列出当前目录文件' }
    'diff-5k'          = @{ Env = 'COAX_PROBE_DIFF5K';             Value = '1'; Autorun = '列出当前目录文件' }
    # Diff 覆盖层「Open in Files」：写文件卡片 / 源代码管理两条入口 → 右栏 Files 页签；删除文件时置灰。
    'diff-files'       = @{ Env = 'COAX_PROBE_DIFF_FILES';          Value = '1'; Autorun = '' }
    # grok 原生 ask_user_question：mock 依次投递网关包裹与平铺两种形态 → 提问卡作答 → accepted。
    'ask-user'         = @{ Env = 'COAX_PROBE_ASK_USER';            Value = '1'; Autorun = '列出当前目录文件'
                            ExtraEnv = @{ GROK_MOCK_ASK_USER = '1' } }
    'pty-park'         = @{ Env = 'COAX_PROBE_PTY_PARK';           Value = '1'; Autorun = '列出当前目录文件' }
    'drag'             = @{ Env = 'COAX_PROBE_DRAG';               Value = '1'; Autorun = '列出当前目录文件' }
    'backlog'          = @{ Env = 'COAX_PROBE_BACKLOG';             Value = '1'; Autorun = '列出当前目录文件' }
    'sessions'         = @{ Env = 'COAX_PROBE_SESSIONS';            Value = '1'; Autorun = '列出当前目录文件' }
    'visual'           = @{ Env = 'COAX_PROBE_VISUAL';              Value = '1'; Autorun = '列出当前目录文件' }
    'a11y'             = @{ Env = 'COAX_PROBE_A11Y';                Value = '1'; Autorun = '列出当前目录文件' }
    # 输入框内联斜杠命令：agent 自身命令浮层、不唤起全局命令面板、键盘/过滤/应用/Ctrl+K。
    'slash'            = @{ Env = 'COAX_PROBE_SLASH';             Value = '1'; Autorun = '' }
    'ui-surface'       = @{ Env = 'COAX_PROBE_UI';                  Value = '1'; Autorun = '' }
    'agent-terminals'  = @{ Env = 'COAX_PROBE_AGENT_TERMINALS';     Value = '1'; Autorun = '列出当前目录文件' }
    'terminal-pages'   = @{ Env = 'COAX_PROBE_TERMINAL_PAGES';      Value = '1'; Autorun = '列出当前目录文件' }
    'terminal-soak'    = @{ Env = 'COAX_PROBE_TERMINAL_SOAK';       Value = '10'; Autorun = '列出当前目录文件' }
    'term-parity'      = @{ Env = 'COAX_PROBE_TERM_PARITY';         Value = '1'; Autorun = '列出当前目录文件' }
    # 自动化目标 Super / 全部工作区：channels 落盘、巡检卡片正文、10 分钟门禁、忙时入队。
    'automation-super' = @{ Env = 'COAX_PROBE_AUTOMATION_SUPER';    Value = '1'; Autorun = '' }
    # 输入栏上下文用量 hover 面板（普通会话 + Super 全局会话）。
    'context-panel'    = @{ Env = 'COAX_PROBE_CTXPANEL';          Value = '1'; Autorun = '列出当前目录文件' }
    'mainpanel'        = @{ Env = 'COAX_PROBE_MAINPANEL';          Value = '1'; Autorun = '' }
    # COAX 注入 MCP 工具条目（master / todo / context / tools / workers）折叠与展开展示。
    'mcp-tools'        = @{ Env = 'COAX_PROBE_MCP_TOOLS';          Value = '1'; Autorun = '[mock-mcp]' }
    # TODO 面板跨工作区聚合：临时工作区 + 当前工作区共存，核对归属标签 / 筛选 / 失败提示 / 顺序。
    'todo-aggregate'   = @{ Env = 'COAX_PROBE_TODO_AGGREGATE';     Value = '1'; Autorun = '' }
    # 绑定 TODO 的派发（§3.3.1）：临工作区 + 真实 TodoStore，mock agent 不触网。
    'todo-bound'       = @{ Env = 'COAX_PROBE_TODO_BOUND';          Value = '1'; Autorun = '' }
    # 主从工作区（Master-Worker）：转换 / 槽位与空目录 / 注入 / MCP 工具 / 完成通知 / 历史重开。
    'master-worker'    = @{ Env = 'COAX_PROBE_MASTER_WORKER';       Value = '1'; Autorun = '' }
    # 已完成分区删除入口：造 Done → ⋯ 菜单 → 删一条计数减一 → 全删后整块隐藏。
    'todo'             = @{ Env = 'COAX_PROBE_TODO_DELETE';         Value = '1'; Autorun = '' }
    # Super 审批矩阵策略（R1–R4）：TODO 文档级写入 0 卡、R3 负向对照、自动轮可行动错误、执行点授权。
    'permission-policy' = @{ Env = 'COAX_PROBE_PERMISSION_POLICY'; Value = '1'; Autorun = '' }
}

function Write-SummaryHint {
    $summary = Join-Path $Dir 'probe.json'
    if (-not (Test-Path -LiteralPath $summary)) { return }
    $json = Get-Content -Raw -LiteralPath $summary | ConvertFrom-Json
    Write-Output ("PROBE {0} total={1} pass={2} fail={3} elapsedMs={4}" -f
        $json.probe, $json.total, $json.passed, $json.failed, $json.elapsedMs)
    foreach ($assertion in $json.assertions) {
        if (-not $assertion.ok) { Write-Output ("PROBE-FAIL {0} :: {1}" -f $assertion.stage, $assertion.detail) }
    }
}

# Agent 宿主独立进程（Coax.AgentHost.exe）：影子目录同样要有一份，重载断言才走真实子进程。
# 开发产物是框架依赖的 apphost，连同 runtimeconfig / deps 一起复制；桌面已有同一份 BCL。
function Build-AgentHostInto([string]$TargetDir) {
    $project = Join-Path $repo 'desktop\Coax.AgentHost\Coax.AgentHost.csproj'
    if (-not (Test-Path -LiteralPath $project)) {
        Write-Output "AGENTHOST-PROJECT-MISSING $project"
        return
    }
    dotnet build $project -c Release -p:UseSharedCompilation=false -v q | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Write-Output "AGENTHOST-BUILD-FAILED exit=$LASTEXITCODE"
        return
    }
    $releaseRoot = Join-Path $repo 'desktop\Coax.AgentHost\bin\Release'
    $bin = Get-ChildItem -LiteralPath $releaseRoot -Directory -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if (-not $bin) {
        Write-Output "AGENTHOST-BIN-MISSING $releaseRoot"
        return
    }
    foreach ($name in @('Coax.AgentHost.exe', 'Coax.AgentHost.dll', 'Coax.AgentHost.runtimeconfig.json', 'Coax.AgentHost.deps.json')) {
        $src = Join-Path $bin.FullName $name
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $TargetDir -Force }
    }
    Write-Output "AGENTHOST-COPY -> $TargetDir"
}

# ACP 宿主（Coax.AcpHost.exe）：MCP HTTP 监听与 agent 进程隔离都经它；开发影子目录缺它时
# MCP 端点不会下发（BuildMcpServers 返回空），探针里的 chatacp-* 工具面就形同虚设。
function Build-MockAgent {
    $project = Join-Path $repo 'desktop\Coax.MockAgent\Coax.MockAgent.csproj'
    dotnet build $project -c Release -p:UseSharedCompilation=false -v q | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Write-Output "MOCKAGENT-BUILD-FAILED exit=$LASTEXITCODE"
        exit $LASTEXITCODE
    }
    Write-Output ("MOCKAGENT-BUILD -> {0}" -f (Join-Path $repo 'desktop\Coax.MockAgent\bin\Release\net11.0\Coax.MockAgent.exe'))
}

function Build-AcpHostInto([string]$TargetDir) {
    $project = Join-Path $repo 'desktop\Coax.AcpHost\Coax.AcpHost.csproj'
    if (-not (Test-Path -LiteralPath $project)) {
        Write-Output "ACPHOST-PROJECT-MISSING $project"
        return
    }
    dotnet build $project -c Release -p:UseSharedCompilation=false -v q | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Write-Output "ACPHOST-BUILD-FAILED exit=$LASTEXITCODE"
        return
    }
    $bin = Join-Path $repo 'desktop\Coax.AcpHost\bin\Release\net11.0'
    if (-not (Test-Path -LiteralPath $bin)) {
        Write-Output "ACPHOST-BIN-MISSING $bin"
        return
    }
    Copy-Item -Path (Join-Path $bin '*') -Destination $TargetDir -Recurse -Force
    Write-Output "ACPHOST-COPY -> $TargetDir"
}

# 邮箱服务（Coax.MailService.exe）：桌面端只连这个子进程，影子目录必须有完整依赖（MailKit / MimeKit）才能起来。
function Build-MailServiceInto([string]$TargetDir) {
    $project = Join-Path $repo 'desktop\Coax.MailService\Coax.MailService.csproj'
    if (-not (Test-Path -LiteralPath $project)) {
        Write-Output "MAILSERVICE-PROJECT-MISSING $project"
        return
    }
    dotnet build $project -c Release -p:UseSharedCompilation=false -v q | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Write-Output "MAILSERVICE-BUILD-FAILED exit=$LASTEXITCODE"
        return
    }
    $releaseDir = Join-Path $repo 'desktop\Coax.MailService\bin\Release\net11.0'
    if (-not (Test-Path -LiteralPath $releaseDir)) {
        Write-Output "MAILSERVICE-BIN-MISSING $releaseDir"
        return
    }
    Copy-Item -Path (Join-Path $releaseDir '*') -Destination $TargetDir -Recurse -Force
    Write-Output "MAILSERVICE-COPY -> $TargetDir"
}

switch ($Command) {
    'build' {
        $buildArgs = @{ Dev = $true; Fast = $true; OutDir = $shadowDir; NoKill = $true; NoElevate = $true; Probe = $true }
        if ($Force) { $buildArgs.Force = $true }
        & (Join-Path $repo 'build.ps1') @buildArgs
        if ($LASTEXITCODE -eq 0) { Build-AgentHostInto $shadowDir }
        if ($LASTEXITCODE -eq 0) { Build-AcpHostInto $shadowDir }
        if ($LASTEXITCODE -eq 0) { Build-MailServiceInto $shadowDir }
        if ($LASTEXITCODE -eq 0) { Build-MockAgent }
        exit $LASTEXITCODE
    }

    'shot' {
        if ($Scenario -eq 'all') {
            # 全量探针：逐个场景跑同一套断言，汇总成一份 probe.json（total>0 才算有效证据）。
            if (-not $NoBuild) {
                & (Join-Path $repo 'build.ps1') -Dev -Fast -OutDir $shadowDir -NoKill -NoElevate -Probe
                if ($LASTEXITCODE -ne 0) { Write-Output "PROBE-BUILD-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
                Build-AgentHostInto $shadowDir
                Build-AcpHostInto $shadowDir
                Build-MailServiceInto $shadowDir
                Build-MockAgent
            }
            New-Item -ItemType Directory -Force -Path $Dir | Out-Null
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $total = 0; $passed = 0; $failedCount = 0
            $assertions = @(); $missing = @()
            foreach ($entry in $scenarios.GetEnumerator()) {
                $name = [string]$entry.Key
                $sdir = Join-Path $Dir $name
                $childArgs = @('shot', $name, '-Dir', $sdir, '-NoBuild')
                if ($Full) { $childArgs += '-Full' }
                if ($Live) { $childArgs += '-Live' }
                if ($GrokHome) { $childArgs += @('-GrokHome', $GrokHome) }
                if ($Ssh) { $childArgs += @('-Ssh', $Ssh) }
                if ($SshPort -gt 0) { $childArgs += @('-SshPort', "$SshPort") }
                if ($SshIdentity) { $childArgs += @('-SshIdentity', $SshIdentity) }
                # 同进程 `& $PSCommandPath @childArgs` 会把 '-Dir' 当位置参数（PS 7 解析差异），
                # 起独立 pwsh 才能按名字绑定。
                & pwsh -NoProfile -File $PSCommandPath @childArgs
                $code = $LASTEXITCODE
                if (Test-Path -LiteralPath (Join-Path $sdir 'shot-error.txt')) {
                    $missing += $name
                    Write-Output ("ALL {0}: SHOT-ERROR exit={1}" -f $name, $code)
                }
                $summary = Join-Path $sdir 'probe.json'
                if (Test-Path -LiteralPath $summary) {
                    $j = Get-Content -Raw -LiteralPath $summary | ConvertFrom-Json
                    $total += [int]$j.total
                    $passed += [int]$j.passed
                    $failedCount += [int]$j.failed
                    $assertions += @($j.assertions)
                    Write-Output ("ALL {0}: total={1} pass={2} fail={3} exit={4}" -f
                        $name, $j.total, $j.passed, $j.failed, $code)
                    # 报告存在但没有可识别断言（或已标 incomplete）：按未跑完处理，不能算全绿。
                    if ([int]$j.total -le 0 -or $j.incomplete -eq $true) {
                        $missing += $name
                        Write-Output ("ALL {0}: INCOMPLETE total={1}" -f $name, $j.total)
                    }
                }
                else {
                    $missing += $name
                    Write-Output ("ALL {0}: INCOMPLETE (no probe.json) exit={1}" -f $name, $code)
                }
            }
            $aggregate = [ordered]@{
                probe       = 'all'
                total       = $total
                passed      = $passed
                failed      = $failedCount
                incomplete  = ($missing.Count -gt 0)
                elapsedMs   = [int]$clock.ElapsedMilliseconds
                missing     = $missing
                assertions  = $assertions
            }
            $aggregate | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Dir 'probe.json') -Encoding UTF8
            Write-Output ("PROBE-WALL {0:N1}s scenario=all fast={1} dir={2}" -f
                $clock.Elapsed.TotalSeconds, (-not $Full), $Dir)
            Write-SummaryHint
            if ($missing.Count -gt 0) { exit 2 }
            if ($failedCount -gt 0) { exit 1 }
            exit 0
        }
        if (-not $scenarios.Contains($Scenario)) {
            Write-Output ("UNKNOWN-SCENARIO {0}；可用：{1}" -f $Scenario, ($scenarios.Keys -join ', '))
            exit 2
        }
        $spec = $scenarios[$Scenario]
        # -Dir 整目录清理不能碰影子构建目录：拒绝影子目录本身、其祖先与子目录。
        $probeRoot = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts\probe')).TrimEnd('\')
        $cleanDir = $Dir.TrimEnd('\')
        $shadowClean = [IO.Path]::GetFullPath($shadowDir).TrimEnd('\')
        if ($cleanDir.Equals($shadowClean, [StringComparison]::OrdinalIgnoreCase) -or
            $shadowClean.StartsWith($cleanDir + '\', [StringComparison]::OrdinalIgnoreCase) -or
            $cleanDir.StartsWith($shadowClean + '\', [StringComparison]::OrdinalIgnoreCase)) {
            Write-Output ("PROBE-DIR-REFUSED {0}：-Dir 不能指向影子构建目录 {1} 或其祖先 / 子目录" -f $Dir, $shadowDir)
            exit 2
        }
        if (-not $NoBuild) {
            & (Join-Path $repo 'build.ps1') -Dev -Fast -OutDir $shadowDir -NoKill -NoElevate -Probe
            if ($LASTEXITCODE -ne 0) { Write-Output "PROBE-BUILD-FAILED exit=$LASTEXITCODE"; exit $LASTEXITCODE }
            Build-AgentHostInto $shadowDir
            Build-AcpHostInto $shadowDir
            Build-MailServiceInto $shadowDir
            Build-MockAgent
        }

        # 旧报告必须清掉：assert 只看 probe.json，留着上一轮的绿结果会掩盖本轮没跑完。
        New-Item -ItemType Directory -Force -Path $Dir | Out-Null
        # 证据目录从干净状态开跑：旧 shot-error.txt / parity.txt / 上轮截图不能冒充本轮产物。
        # 只对 artifacts\probe 下的子目录整目录清理；其他位置只删探针固定产物名。
        if ($cleanDir.StartsWith($probeRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
            Get-ChildItem -LiteralPath $Dir -Force -ErrorAction SilentlyContinue |
                Remove-Item -Recurse -Force
        }
        else {
            Get-ChildItem -LiteralPath $Dir -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -like '*.probe.txt' -or $_.Name -in @(
                    'probe.json', 'shot-error.txt', 'parity.txt', 'err.txt', 'out.txt',
                    'ui.tree.txt', 'ui.style.txt') } |
                Remove-Item -Force
        }

        $env:COAX_PROBE_FAST = if ($Full) { '0' } else { '1' }
        Set-Item -Path ("env:" + $spec.Env) -Value $spec.Value
        # 场景可附带额外环境变量。
        if ($spec.ExtraEnv) {
            foreach ($extra in $spec.ExtraEnv.GetEnumerator()) {
                Set-Item -Path ("env:" + $extra.Key) -Value $extra.Value
            }
        }
        if (-not $Autorun) { $Autorun = $spec.Autorun }
        # compaction 探针把会话复制进隔离 grok 根：未显式给 -GrokHome 时建临时目录。
        if (-not $GrokHome -and $Scenario -eq 'compaction') {
            $GrokHome = Join-Path $env:TEMP ("coax-probe-grok-" + [Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Force -Path $GrokHome | Out-Null
        }

        $runArgs = @{
            Dev      = $true
            NoBuild  = $true
            OutDir   = $shadowDir
            Shot     = $Dir
            ShotExit = $true
            Quiet    = $true
            Wait     = $true
        }
        if ($Autorun) { $runArgs.AutoRun = $Autorun }
        if ($Live) { $runArgs.Live = $true }
        if ($GrokHome) { $runArgs.GrokHome = $GrokHome }
        if ($Ssh) { $runArgs.Ssh = $Ssh }
        if ($SshPort -gt 0) { $runArgs.SshPort = $SshPort }
        if ($SshIdentity) { $runArgs.SshIdentity = $SshIdentity }

        $clock = [Diagnostics.Stopwatch]::StartNew()
        & (Join-Path $repo 'run.ps1') @runArgs
        $code = $LASTEXITCODE
        $shotErrorFile = Join-Path $Dir 'shot-error.txt'
        if (Test-Path -LiteralPath $shotErrorFile) {
            Write-Output ("PROBE-SHOT-ERROR {0}" -f $shotErrorFile)
            if ($code -eq 0) { $code = 2 }
        }
        # 探针工作区：应用退出时工作区运行时会再握一次 TODO 写锁、把 .vscode/.wci/todo 重新建出来，
        # 进程内的删除只能清到大部分。这里在退出后按本次命名口径（coax-agent-<8位hex> 等）补一次。
        if ($Scenario -in @('todo-bound', 'mainpanel', 'todo-aggregate', 'todo', 'master-worker')) {
            $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
            # master-worker 只清理本轮报告记录的工作区：其他工作树可能同时在跑同名场景，
            # 按前缀全局删除会误删仍在使用的 coax-mwp-*（旧版 coax-mw-*）临时工作区。
            if ($Scenario -eq 'master-worker') {
                $reportPath = Join-Path $Dir '91-master-worker.probe.txt'
                $own = @()
                if (Test-Path -LiteralPath $reportPath) {
                    $startLine = Get-Content -LiteralPath $reportPath -TotalCount 8 -ErrorAction SilentlyContinue |
                        Where-Object { $_ -match 'probeWorkspace=' } | Select-Object -First 1
                    if ($startLine -and $startLine -match 'probeWorkspace=(\S+)') {
                        $own += $Matches[1]
                    }
                }
                foreach ($candidate in $own) {
                    $probeFull = [IO.Path]::GetFullPath($candidate).TrimEnd('\')
                    if (-not $probeFull.StartsWith($tempRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { continue }
                    if ($probeFull -notmatch '\\coax-mwp-[0-9a-f]{8}$') { continue }
                    if (-not (Test-Path -LiteralPath $probeFull)) { continue }
                    Write-Output ("CLEANUP probe-workspace {0}" -f $probeFull)
                    try { Remove-Item -LiteralPath $probeFull -Recurse -Force -ErrorAction Stop }
                    catch { Write-Output ("CLEANUP-FAILED {0} :: {1}" -f $probeFull, $_.Exception.Message) }
                }
            }
            else {
                foreach ($probeDir in Get-ChildItem -LiteralPath $tempRoot -Directory -ErrorAction SilentlyContinue |
                             Where-Object { $_.Name -match '^coax-(?:agent|mainpanel|todoagg2?|tododel)-(?:[0-9a-f]{8}|probe-store-[0-9a-f]{8})$' }) {
                    # 变量名避开参数 $Dir / $Full（PowerShell 变量名大小写不敏感，且参数带类型约束）。
                    $probeFull = [IO.Path]::GetFullPath($probeDir.FullName).TrimEnd('\')
                    if (-not $probeFull.StartsWith($tempRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { continue }
                    Write-Output ("CLEANUP probe-workspace {0}" -f $probeFull)
                    try { Remove-Item -LiteralPath $probeFull -Recurse -Force -ErrorAction Stop }
                    catch { Write-Output ("CLEANUP-FAILED {0} :: {1}" -f $probeFull, $_.Exception.Message) }
                }
            }
        }
        Write-Output ("PROBE-WALL {0:N1}s scenario={1} fast={2} dir={3} exit={4}" -f
            $clock.Elapsed.TotalSeconds, $Scenario, (-not $Full), $Dir, $code)
        Write-SummaryHint
        exit $code
    }

    'assert' {
        $summary = Join-Path $Dir 'probe.json'
        if (-not (Test-Path -LiteralPath $summary)) {
            Write-Output ("PROBE-INCOMPLETE 没有 {0}（先跑 probe.ps1 shot，或探针没跑完）" -f $summary)
            exit 2
        }
        if ($Json) { Get-Content -Raw -LiteralPath $summary }
        else { Write-SummaryHint }
        # 变量名避开 $Json 开关：参数变量带类型约束，赋 PSCustomObject 会抛转换错误。
        $report = Get-Content -Raw -LiteralPath $summary | ConvertFrom-Json
        if ($report.incomplete -eq $true) { exit 2 }
        if ($report.failed -gt 0) { exit 1 }
        exit 0
    }

    'logs' {
        $summary = Join-Path $Dir 'probe.json'
        if (Test-Path -LiteralPath $summary) { Write-SummaryHint } else { Write-Output "PROBE-INCOMPLETE 没有 probe.json" }
        $errPath = Join-Path $Dir 'err.txt'
        if (Test-Path -LiteralPath $errPath) {
            $errBytes = (Get-Item -LiteralPath $errPath).Length
            Write-Output ("PROBE-STDERR {0} bytes" -f $errBytes)
            if ($errBytes -gt 0) { Get-Content -LiteralPath $errPath -Tail $Tail }
        }
        foreach ($report in @(Get-ChildItem -LiteralPath $Dir -File -Filter '*.probe.txt' -ErrorAction SilentlyContinue)) {
            Write-Output ("── {0} (tail {1}) ──" -f $report.Name, $Tail)
            Get-Content -LiteralPath $report.FullName -Tail $Tail |
                Where-Object { $_ -match 'ok=|\.assert\.|fail|fail（' }
        }
    }

    'ps' {
        $shadowExe = Join-Path $shadowDir 'Coax.Desktop.exe'
        $procs = @(Get-Process -Name 'Coax.Desktop', 'Coax.MockAgent' -ErrorAction SilentlyContinue)
        if ($procs.Count -eq 0) { Write-Output 'PROBE-PS <none>'; exit 0 }
        foreach ($proc in $procs) {
            $exe = ''
            try { $exe = $proc.Path } catch { }
            $kind = if ($exe -and $exe -ieq $shadowExe) { 'shadow' } elseif ($exe) { 'running' } else { 'unknown' }
            Write-Output ("{0} pid={1} kind={2} started={3:HH:mm:ss} path={4}" -f
                $proc.ProcessName, $proc.Id, $kind, $proc.StartTime, $exe)
        }
        exit 0
    }
}
