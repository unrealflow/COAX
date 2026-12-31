# 终端破坏性命令门禁（2026-12-29）

## 背景

一次 PowerShell 探针脚本把临时目录变量命名为 `$home`。`$home` 是只读自动变量，赋值在默认
`$ErrorActionPreference = 'Continue'` 下只报非终止错误，脚本继续执行；随后的
`Remove-Item -LiteralPath $home -Recurse -Force` 对真实用户目录执行了递归删除。

本设计把“预执行语义门禁 + 宿主绝对禁止线”落到 Coax 的两条终端路径上，原则是只检查可判定的
语言事实、命中即拒绝、fail-closed、不产生审批弹窗。

## 第一层：PSReadLine AST 门禁（交互式 PowerShell）

`TerminalGuardScript.Build()` 生成脚本，与 shell 集成脚本拼接后经 `-EncodedCommand` 注入；
**与 `terminal.history` 开关解耦**，关掉历史也注入。

关键事实（本机实测）：

- PSReadLine 默认把 Enter 绑在 `AcceptLine`，不会执行 `CommandValidationHandler`；
  脚本必须 `Set-PSReadLineKeyHandler -Chord Enter -Function ValidateAndAcceptLine`。
- handler 收到每个 `CommandAst`；`throw` 即拒绝提交，PSReadLine 打印消息并保留缓冲区。
- 校验处理会先调用用户已有的 handler，再执行本门禁。

判定项：

1. 同一提交里给只读自动变量赋值（`$home = …`、`Set-Variable -Name home …`）→ 拒绝。
2. 命令名是 `Remove-Item` 或别名（`rm/rmdir/del/erase/rd/ri`），且操作数是：
   - 只读自动变量（`$home`、`$HOME`）；
   - `~`、`%USERPROFILE%`、`C:\Users`、盘符根；
   - `"$HOME"` / `"$env:USERPROFILE"` 这类整值展开（子目录不放行判定，`~/scratch`、`"$HOME\out"` 放行）。

## 第二层：宿主绝对禁止线（`run_terminal` / `terminal_send`）

（2026-12-31 迁至 `desktop/Coax.AgentProtocol/DestructiveCommandPolicy.cs`，namespace `Coax.AgentProtocol`；宿主 `HostSession` 的 `CommandGuard` 也调用它。）
`DestructiveCommandPolicy.TryFindViolation(hostRules: true)` 在 `HostToolBridge` 里先于
`Process.Start` 执行，命中抛 `AcpException("COAX 终止规则：…", "DESTRUCTIVE_COMMAND_BLOCKED")`，
命令不执行、不弹审批。之后追加用户 `agents.json` 的 `confirmPatterns` 里的 `deny` 结论；
命令类工具没有审批通道，`ask` / `allow` 在这里不生效。

文本规则（命令动词必须在行首或分隔符之后，避免路径片段误判）：

- `Remove-Item` × 只读自动变量；
- `Remove-Item` × 受保护位置：`~`、`$env:USERPROFILE`、`%USERPROFILE%`、`C:\Users`、`C:\`、`/`；
- 给只读自动变量赋值。

## 第三层：PTY 写入兜底（`TerminalInputGuard`）

`TerminalHost` 对 PowerShell 会话在 `SendAsync` 与控件写端（`InputQueueStream`）统一过一道
文本门禁：粘贴按整段判定，逐键输入按当前行累积、回车前判定；ANSI / 括号粘贴标记 / 鼠标上报先剔除。
命中时丢弃该段输入，行里已有未提交内容就先发 Ctrl+C，再回写一行红色错误。
规则只认“删除命令的整值受保护操作数”（`~`、`~/`、`$HOME`、`$PSHOME`、`$env:USERPROFILE`、
`%USERPROFILE%`、`C:\Users`、盘符根）与“给只读自动变量赋值”；`~/scratch`、`"$HOME\out"`
这类子目录放行，更细的 AST 判定在 shell 层完成。

## 只读自动变量清单（证据）

`Get-Variable | Where-Object { $_.Options -band ReadOnly|Constant }`：

- pwsh 7（20 个）：`? ConsoleFileName` 之外为 `EnabledExperimentalFeatures Error ExecutionContext false
  HOME Host IsCoreCLR IsLinux IsMacOS IsWindows PID PSCulture PSEdition PSHOME PSStyle PSUICulture
  PSVersionTable ShellId true`。
- Windows PowerShell 5.1（15 个）：`? ConsoleFileName Error ExecutionContext false HOME Host PID
  PSCulture PSEdition PSHOME PSUICulture PSVersionTable ShellId true`。
- 并集 21 个即 `DestructiveCommandPolicy.ReadOnlyAutomaticVariables`，大小写不敏感。

赋值实测（`pwsh -NoProfile -Command`）：

- `$home = 'C:\x'` → `Cannot overwrite variable HOME because it is read-only or constant.`，随后
  输出 `continue-after-assign:C:\Users\Administrator`，退出码 0；
- 加 `$ErrorActionPreference='Stop'` 后同一赋值可被 `catch` 捕获。

排除项：`$PWD`、`$profile`、`$args`、`$input`、`$_`、`$MyInvocation` 实测可赋值或不是只读
（`Set-Variable` 成功），不纳入“只读自动变量”规则。

## 验证

- `TerminalDestructiveGuardTests`：策略用例（普通变量 / 子目录放行、只读变量 / 受保护位置拦截、
  别名、赋值）、字节层拦截与放行、ANSI 剔除、脚本注入条件。
- `InputGuard_Applies_To_ControlMode_Writer_Stream`：走 Coax 默认的控件写端，`$home = …` 被拦截，
  错误行出现在 PTY 输出。
- `ShellGuard_Rejects_Protected_Operand_Before_Execution`：真实 ConPTY + pwsh，程序化输入
  `Remove-Item ~ -Recurse -WhatIf` 被 PSReadLine 校验拒绝，输出包含
  `COAX 终端拦截：删除操作数 '~' …`，命令没有提交执行（带 `-WhatIf` 兜底，即使门禁失效也无删除）。
- `HostToolBridgeTerminalTests`：`run_terminal` / `terminal_send` 在启动进程前拒绝，用户 deny 规则生效。
- 生成脚本经 `Parser::ParseFile` 校验无语法错误；handler 对样例命令的判定与上述一致。
- 最终一轮策略细化（受保护操作数收紧为整值匹配）后：三个新文件独立编译通过，
  策略矩阵（终端 21 例 + 宿主 12 例）在独立运行程序里全部符合预期。
  该轮的全量构建被工作区里并行的 Mail 重构（`MailCommands` / `MailPageViewModel` 半成品）阻塞，
  重跑命令：`dotnet test desktop\Coax.Desktop.Tests\Coax.Desktop.Tests.csproj --filter "FullyQualifiedName~TerminalDestructiveGuardTests|FullyQualifiedName~HostToolBridgeTerminalTests"`。

## 已知边界

- 只做命令文本判定，不读取 `pwsh -File` 指向的 `.ps1` 文件内容。
- 只对 `pwsh` / `powershell` 会话生效；cmd 与其它 shell 不套用。
- 交互式终端里 `Remove-Item "C:\Users\…\项目\out" -Recurse` 属于带作用域的子路径，AST 层放行；
  粗粒度的 `C:\Users` 禁止线只作用于 agent 的 `run_terminal` / `terminal_send`。
- 依赖 PSReadLine 与默认 Enter 绑定被改成 `ValidateAndAcceptLine`；Vi 模式下的实际触发未单独实测。
- 用户 `confirmPatterns` 的 `ask` 在命令类工具上没有审批通道，不生效。
- `MailCommands` 等并行改动的编译状态不在本设计范围。
