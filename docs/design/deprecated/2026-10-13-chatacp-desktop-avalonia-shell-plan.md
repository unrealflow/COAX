# ChatACP 独立桌面版方案（Avalonia 壳 + 原版扩展包）

- 日期：2026-10-13
- 状态：待评审（关键决策见 §6）
- 参照对象：`D:\SDK\ChatACP_Git` @ `f6e7111`（chatacp 0.24.6）
- 本仓库：`D:\SDK\COAX`
- 结论摘要：**壳 + 原版扩展包可行**（无不可实现项），代价是在壳里实现一个约 40 个 API 面的「迷你 workbench」，并接受 3 处宿主语义替代。路线「独立完整实现」可行但无法由构造保证「逻辑完全一致」，建议仅作为壳路线失败时的回退。 壳的运行时可在 Avalonia 与 Electron 之间选（§2.6）；不依赖原版扩展的完整独立实现见 `docs/design/2026-10-13-standalone-avalonia-full-rebuild-plan.md`。

---

## 0. 需求复述与验收基准

| # | 需求（用户原话） | 判定形态 | 验证方式 |
|---|---|---|---|
| 1 | 「基于 AvaloniaUI 的独立桌面版」 | 单个可执行程序，双击启动，窗口为 Avalonia 原生窗口 | 进程树中无 `Code.exe`；窗口可拖拽/最大化/多显示器 DPI 正常 |
| 2 | 「可以不依赖 vscode 启动」 | 未安装 VS Code 的机器上完成全流程 | 干净机器（卸载 VS Code 或全新环境）跑通 §1.2 功能清单 |
| 3 | 「需要保留 ChatACP 的全部功能」 | 以 §1.2 清单逐项可用，含 chat / workers / workflow / WCI / VPN / Inspector / Agent 配置 / 主题包 / 自动化验证 | 功能矩阵逐条走查，每项给出操作步骤与观察结果 |
| 4 | 「各功能逻辑与 ChatACP 完全一致」 | 同一份逻辑代码执行；差异仅限 §2.4 表中的宿主语义替代 | 同一输入下对比面板输出、磁盘产物、协议日志（扩展版 vs 桌面版） |
| 5 | 「先研究能否实现壳程序 + ChatACP 原版扩展包，若不能则改为独立完整的」 | 本文 §2 给出可行性结论与逐项判据；§3 给出回退方案 | §5 阶段 0 的 Go/No-Go 判据逐条判定 |
| 6 | 「彻底重构，不保留任何旧版兼容性，不要有任何历史包袱」 | 不保留 COAX 现有 Vue/浏览器面板与 HTTP 面板契约（`server/web`、`/api/*` 面板 RPC、SSE 下行） | 新工程结构；发布产物不含 web 面板；旧面板代码不参与构建 |
| 7 | 参照对象为 `D:\SDK\ChatACP_Git` | ChatACP 是唯一功能与逻辑基准 | 差异清单以 ChatACP 为「正确」，COAX 侧向 ChatACP 对齐 |

需求 7 的实测前提：`ChatACP_Git` 仓库内**没有**任何 .NET / Avalonia 代码（0 个 `.cs`/`.csproj`/`.axaml`，0 处 `Avalonia` 字样）。它是纯 VS Code 扩展，因此本方案的「参考」指功能与逻辑基准，桌面版是新建工程。

---

## 1. 参考对象实测事实

### 1.1 技术栈与产物

| 项 | 实测值 | 来源 |
|---|---|---|
| 扩展入口 | `main: ./dist/extension.js` | `package.json` |
| 运行环境 | `engines.vscode ^1.95.0`、`engines.node >=20.19.0` | `package.json` |
| 构建 | esbuild `bundle: true`、`format: 'cjs'`、`platform: 'node'`、**`external: ['vscode']`** | `esbuild.config.js:11-14,30-34` |
| 运行时依赖 | 仅 `undici`（被打进 bundle） | `package.json` dependencies |
| 产物 | `dist/extension.js` = 4,588 KB 单文件，除 `vscode` 外无外部模块 | 实测文件大小 |
| UI 形态 | 全部为 webview：1 个 activitybar 视图 + 4 个独立面板 | 见 §1.2 |
| 激活入口 | `activate(ctx)` → `initLog()` / `startMemoryLog()` / `activateAcpModule(ctx)` | `src/extension.ts` |

`activate` 的极简结构是关键：壳只需要提供一个假的 `vscode` 模块和一个 `ExtensionContext` 对象，扩展全量逻辑即可被驱动。

### 1.2 功能清单（`package.json` contributes 实测）

**命令（18 个）**：`openChat`、`openChatAndWorkers`、`restartAgent`、`dsh.stop`、`showLog`、`showTraffic`、`selectModel`、`openAgentConfig`、`vpn.showMenu`、`workers.show`、`inspector.show`、`wci.showStats`、`wci.clearCache`、`wci.seedIndex`、`importThemePack`、`selectTheme`、`selectWorkersTheme`、`reloadExtensions`

**视图**：activitybar 容器 `chatacp`；webview 视图 `chatacp.chatView`（`registerWebviewViewProvider`，`src/acp-module/index.ts:767`）

**独立面板（`createWebviewPanel` 4 处）**：Inspector（`inspector/inspectorPanel.ts:68`）、Agent 配置（`ui/agentConfigEditor.ts:71`）、VPN（`vpn/vpnPanel.ts:32`）、Workers（`workers/workerPanel.ts:118`）

**配置项（36 个 `chatacp.*`）**：agent 启动（command/args/cwd/env/审批模式/defaultModel）、contextWindow、statusBar.showBilling、inspector.devServerUrl/refreshMs、confirmPolicy/confirmPatterns、logLevel/logTraffic/debugAgent/detachedSpawn、uiTheme/themePackPath/theme.imageWeight/chromeOpacity/chromeBlur（含 3 个已废弃键）、pruneToolResultThreshold、autoApprovePermissions、intelligence.enabled、validation.*（timeoutMs/newTaskLabel/maxLogBytes/cron 相关/飞书推送/includeCssAsCode）、agents 表、fs.acpBridge/fs.writeGuard/fs.preserveEol

**菜单**：`view/title` 13 项

**激活事件**：`onStartupFinished`、`onUri`、`onView:chatacp.chatView`、13 个 `onCommand:*`

**模块规模（`src`，排除测试）**：

| 模块 | 文件 | 行数 |
|---|---|---|
| workers | 36 | 14,409 |
| chat | 11 | 6,076 |
| acp | 15 | 5,502 |
| ui | 20 | 4,698 |
| wci | 19 | 4,397 |
| bridge | 7 | 3,461 |
| intelligence | 18 | 2,888 |
| vpn | 9 | 2,219 |
| mcp | 4 | 1,242 |
| extensions | 6 | 1,000 |
| inspector | 2 | 431 |
| usage | 2 | 415 |
| edits | 2 | 357 |
| shared + 入口 | 9 | 4,042（总计 51,137 − 上表和） |
| **合计** | **163** | **51,137** |

**webview-ui（React + Vite）**：81 文件 / 21,044 行。Vite 构建为**单 IIFE bundle** `media/next/next.js` + `next.css`，`target: chrome120`，来源 `webview-ui/vite.config.ts`（`outDir: ../media/next`、`format: 'iife'`）。该 bundle 同时承载 chat / workers / inspector 三个视图（vite.config.ts 注释：「Single-bundle SPA (chat / workers / inspector debug views)」）。`media/next/` 被 `.gitignore` 忽略，仓库内不存在，需 `npm run build:webview` 生成。

**随扩展分发的其它资产**：`media/mcp/`（4 个 MCP server：`context-mcp.mjs`、`tools-mcp.mjs`、`wci-mcp.mjs`、`workers-mcp.mjs`）、`media/acp-chat/`（主题包引擎 `themeApply.js`、`markdown.js`、codicons、vendor 化的 highlight/mathjax/mermaid）、`media/acp-agent-config`、`media/acp-vpn`、`media/acp-workers`、`media/cli`、`fonts/chatacp.ttf`、`acp-extensions/`（dsh / zcode / myflicker —— 这三个是 **ACP 侧**扩展包，与宿主形态无关，两种路线都原样复用）。

### 1.3 宿主（VS Code）依赖面

- 直接 `import ... from 'vscode'` 的文件：**33 / 163**（17,777 / 51,137 行）；即 130 个文件、33,360 行不直接依赖宿主 API。
- 使用到的命名空间/成员：**51 个**（`.Uri`、`.window`、`.workspace`、`.commands`、`.env`、`.languages`、`.tasks`、`.lm`、`.WebviewPanel`、`.WebviewView`、`.Pseudoterminal`、`.EventEmitter`、`.Disposable`、`.WorkspaceEdit`、`.ExtensionContext`、`.SecretStorage`、`.FileSystemWatcher`、`.ThemeColor`、`.MarkdownString`、`.CancellationToken(Source)`、`.StatusBarItem`、`.OutputChannel`、`.QuickPickItem(Kind)`、`.ViewColumn`、`.ProgressLocation`、`.ConfigurationTarget`、`.EndOfLine`、`.Diagnostic(Severity)`、`.Position`、`.Range`、`.RelativePattern`、`.FileType`、`.Task`、`.ShellExecution`、`.ProcessExecution`、`.ExtensionTerminalOptions`、`.WebviewViewProvider`、`.WebviewViewResolveContext`、`.WorkspaceFolder`、`.LanguageModelTextPart` 等）。

高频成员（用量）：

| API | 次数 | API | 次数 |
|---|---|---|---|
| `Uri.file` | 42 | `window.showWarningMessage` | 12 |
| `workspace.workspaceFolders` | 34 | `workspace.openTextDocument` | 11 |
| `Uri.joinPath` | 22 | `window.showTextDocument` | 11 |
| `workspace.fs` | 21 | `workspace.findFiles` | 6 |
| `commands.registerCommand` | 18 | `window.showInputBox` | 6 |
| `workspace.getConfiguration` | 18 | `workspace.textDocuments` | 5 |
| `window.showInformationMessage` | 18 | `window.showQuickPick` | 4 |
| `commands.executeCommand` | 13 | `window.showOpenDialog` | 4 |
| `workspace.onDidChangeConfiguration` | 4 | `window.createWebviewPanel` | 4 |
| `env.openExternal` | 4 | `window.withProgress` | 3 |
| `tasks.fetchTasks` | 3 | `workspace.applyEdit` | 3 |
| `workspace.createFileSystemWatcher` | 3 | `languages.getDiagnostics` | 3 |
| `window.createStatusBarItem` | 3 | `env.shell` / `env.uriScheme` | 3 / 3 |
| `window.activeTextEditor` | 2 | `window.createOutputChannel` | 2 |
| `window.createTerminal` | 1 | `window.registerUriHandler` | 1 |
| `window.registerWebviewViewProvider` | 1 | `workspace.registerTextDocumentContentProvider` | 1 |
| `window.state` | 1 | `env.clipboard` | 1 |

**未出现**的重型 API：`debug`、`notebooks`、`scm`、`authentication`、`createTreeView`、`registerCompletionItemProvider`、编辑器选区/装饰事件、`extensions.*`、`l10n`、`webview.asWebviewPanelSerializer` 等。这决定了一个「迷你 workbench」的规模上限。

`ExtensionContext` 成员用量：`extensionPath` 17、`subscriptions` 16、`extensionUri` 5、`workspaceState` 4、`secrets` 2、`globalStorageUri` 1。

配置根：`~/.chatacp`（全仓 223 处引用），CP 两侧共享同一份 `agents.json` / `theme-packs` / 日志目录。

### 1.4 七条决定性事实

1. **`vscode` 是 CJS external 模块** → 可以在 `require` 解析层用假模块替换（`node_modules/vscode` 或 require hook）。这是壳路线成立的技术前提。
2. **终端只是显示层**：ACP `terminal/*` 的真实执行由扩展自己 `cp.spawn(shell.path, spawnArgs, ...)` 完成（`bridge/terminal.ts:914-918`），进程输出被扩展自己累积成结果（`terminal.ts:921-935`），写入 `Pseudoterminal.onDidWrite` 只为「用户想看你的时候能看到」。而且代码显式不调用 `terminal.show()`（`terminal.ts:833` 注释：「Intentionally do NOT call show() — panel stays closed unless user opens it」）。→ 桌面壳的终端可以是一个纯显示面，甚至第一版先只把输出落到日志。
3. **编辑器耦合是「条件同步」**：写文件仅在该文件恰好被编辑器打开时才走 `WorkspaceEdit` + `doc.save()`（`bridge/fs.ts:309-341`、`chat/sessionController.ts:2081-2096` 与 `3219-3232`），否则走字节级 `workspace.fs` 写盘。代码注释明确把「字节直写」当作 EOL 保真的正确路径（「改为字节直写保真（Keep/Undo 由 EditTracker 快照层负责，不受影响）」）。→ 壳里 `workspace.textDocuments` 恒为空，即恒走 ChatACP 自己文档化认可的路径，语义自洽。
4. **没有 Copilot 依赖**：`vscode.lm.*` 全仓仅 2 处，均在 `bridge/directTools.ts` 的**注释**里。→ 壳路线不存在「原理上无法实现」的 API。
5. **`executeCommand` 的目标命令极少且封闭**：`chatacp.chatView.focus`(2)、`chatacp.workers.show`(2)、`revealFileInOS`(2)、`vscode.open`(2)、`chatacp.openChat`(1)、`vscode.openFolder`(1)。→ 只有 3 个 VS Code 内置命令需要等价实现（OS 文件定位、打开文件、选文件夹）。
6. **UI 是单 bundle 的 React SPA**，通过 postMessage 与扩展通信（webview-ui 侧可见约 40+ 种消息类型）。→ 在 WebView2 中原样承载即可获得全部 UI；反之若要在 Avalonia 原生重写，等于重写 21,044 行 UI + 40 余种消息协议。
7. **`dist/extension.js` 是提交进仓库的产物**（mtime 2026-08-20），可能落后于 `src`（最新 sync 提交 2026-10-13）。壳方案应从 `src` 自行 `npm run compile` 重建，或解包 `build/*.vsix`。

---

## 2. 路线 A：壳程序 + ChatACP 原版扩展包

### 2.1 三种壳形态

| 形态 | 构成 | 改动 ChatACP 源码 | 说明 |
|---|---|---|---|
| **A1（推荐）** | Avalonia 壳（C#）+ Node 侧「迷你 workbench」（假 `vscode` 模块）+ 原版 `dist/extension.js` + WebView2 承载原版 `media/next` + `media/acp-chat` | 不改，只需重新编译 `dist` | 功能与逻辑逐行一致；代价是壳里实现 §2.2 的 API 面 |
| A2 | 把 33 个 `vscode` 耦合文件的调用替换为 host port 接口，其余 130 文件原样复用；C# 直接实现 port | 需要 fork + 持续合并 | 少了「假 workbench」的语义风险，多了上游 rebase 成本 |
| A3 | 内嵌真实 VS Code（openvscode-server / code-server）到 WebView2 | 不改 | 保真度 100%、开发量最低；但整体 UI 就是 VS Code 工作台，且体积与授权条款需单独评估 |

A3 只作为比选项列出：它满足「不依赖本机 VS Code 启动」，但产物不是「成熟桌面端应用」的形态，且引入一整套第三方发行物。

### 2.2 A1 逐项可行性清单

进程拓扑：

```
Coax.Desktop.exe (Avalonia, C#)
   ├─ IPC（stdio JSON-RPC / named pipe）：原生 UX 服务与事件
   └─ chatacp-host (Node，内含假 vscode 模块)
        ├─ 加载 dist/extension.js（activate(ctx)）
        └─ WebView2 宿主：原版 media/next + media/acp-chat，postMessage 透传
```

| # | API 面 | 用量 | 落地方式 | 判定 |
|---|---|---|---|---|
| 1 | 纯数据/工具类：`Uri`、`Position`、`Range`、`Diagnostic(Severity)`、`EventEmitter`、`Disposable`、`MarkdownString`、`ThemeColor`、`CancellationToken(Source)`、`RelativePattern`、`FileType`、`ViewColumn`、`StatusBarAlignment`、`ProgressLocation`、`ConfigurationTarget`、`EndOfLine`、`QuickPickItemKind`、`Task`/`ShellExecution`/`ProcessExecution`、`ExtensionTerminalOptions`/`Pseudoterminal` | 42+22+4+1 … | 直接实现（数据类 + 事件）。`Pseudoterminal` 按 §1.4-2 做成显示面 | 易 |
| 2 | 存储与配置：`getConfiguration`(18) + `onDidChangeConfiguration`(4) + `workspaceState`(4) + `secrets`(2) + `globalStorageUri`(1) + `extensionPath`(17) + `extensionUri`(5) | — | 读 `.vscode/settings.json` + 壳级 user settings JSON；内置 §1.2 的 36 个键默认值；state/secrets 为本地加密或明文 JSON；`extensionPath` 指向解包后的扩展目录 | 易 |
| 3 | 文件系统：`workspace.fs`(21) + `workspaceFolders`(34) + `getWorkspaceFolder`(1) + `findFiles`(6) + `createFileSystemWatcher`(3) | — | `node:fs` + `fs.watch`/递归扫描；`findFiles` 需要 glob（可用 `undici` 之外的极小实现） | 中 |
| 4 | 命令与宿主 UX：`registerCommand`(18) + `executeCommand`(13) + `show*Message`(34) + `showInputBox`(6) + `showQuickPick`(4) + `showOpenDialog`(4) + `withProgress`(3) + `createStatusBarItem`(3) + `createOutputChannel`(2) + `window.state`(1) | — | 命令注册在 Node 侧；交互弹窗/状态栏/日志窗经 IPC 落到 Avalonia 原生控件；3 个内置命令（`revealFileInOS`、`vscode.open`、`vscode.openFolder`）映射为 OS 调用与文件夹选择器 | 中 |
| 5 | Webview 宿主：`registerWebviewViewProvider`(1) + `createWebviewPanel`(4) + `asWebviewUri`/`cspSource`/`onDidReceiveMessage`/`postMessage` | — | WebView2 + 扩展目录静态映射（`SetVirtualHostNameToFolderMapping`）或本地 loopback 静态服务；`postMessage` 双向直连 Node 侧宿主 | 中。**协议无需重写**（A1 透传） |
| 6 | 终端显示：`createTerminal`(1) + `onDidCloseTerminal`(1) + `Pseudoterminal` | — | 第一版：`writeEmitter` 输出汇入日志面板；第二版：Avalonia 终端视图（或 xterm.js in WebView2）。真实命令执行不受影响（§1.4-2） | 中 |
| 7 | 任务：`tasks.fetchTasks`(3) | — | 解析 `.vscode/tasks.json` 并复用同一命令 runner（实现 `Task`/`ShellExecution` 数据类即可） | 中 |
| 8 | 诊断：`languages.getDiagnostics`(3) | — | 桌面壳没有语言服务器 → 返回空集合。影响 host_context 快照里的 Problems 段与验证 oracle 的「前后错误对比」；后续可选挂轻量 LSP 客户端补齐 | **缺口（需决策）** |
| 9 | 编辑器模型：`openTextDocument`(11) + `showTextDocument`(11) + `textDocuments`(5) + `applyEdit`(3) + `activeTextEditor`(2) + `registerTextDocumentContentProvider`(1) | — | 三条替代：① 不提供文档模型 → `textDocuments` 恒空，走 ChatACP 自带字节路径（§1.4-3）；② 「打开文件」= 壳内只读查看器或系统默认编辑器；③ diff 用壳内 diff 视图（COAX Core 已有 `TextDiff.cs` 可复用） | 中，含 3 处语义替代 |
| 10 | 杂项：`env.clipboard`/`openExternal`/`shell`/`uriScheme`、`registerUriHandler`(1) | — | 剪贴板/浏览器/Shell 走 OS；`onUri` 改为壳注册 `chatacp://` 协议做单实例深链 | 易 |

### 2.3 A1 判定结论

**可行。逐项扫描后不存在原理上无法实现的 API**（§1.4-4 排除了最危险的一项）。代价是壳侧要实现约 40 个 API 面，其中 6 类属「要写一个子应用」级别：webview 宿主、终端显示、任务、诊断、编辑器/文档模型、diff 视图。

收益同样是决定性的：**51,137 行 TS 逻辑 + 21,044 行原版 UI 原样执行**，「各功能逻辑与 ChatACP 完全一致」由构造保证；下游升级只是重新编译 `dist/extension.js`。

### 2.4 必须确认的宿主语义替代（3 项）

| 点 | ChatACP（VS Code 内） | 桌面壳 | 影响面 |
|---|---|---|---|
| 文件写入同步 | 文件已打开时经 `WorkspaceEdit` + `doc.save()` 同步编辑器 buffer；未打开时字节直写 | 恒走字节直写（ChatACP 自带分支） | Keep/Undo 由 `EditTracker` 快照层负责，不受影响；差异在于不会「同步到已打开的编辑器」 |
| Problems / 诊断 | `languages.getDiagnostics()` 汇总各语言服务器 | 空集合（除非另挂 LSP） | host_context 快照的 Problems 段为空；验证 oracle 的「写入前后错误变化」退化为不可用 |
| 编辑器内 diff | `registerTextDocumentContentProvider` + 编辑器 diff | 壳内 diff 视图 | 内容一致，呈现位置与操作不同 |

附带三处小差异：`contextBuilder` 的「已打开编辑器」上下文恒为空；`revealInExplorer` / 打开文件走 OS；`onUri` 从 `vscode://chatacp/...` 变为 `chatacp://...`。

### 2.5 A2 / A3 判定

- **A2**：工程上更可控（不存在「假 workbench 行为偏差」的风险），代价是维护一份与上游持续分叉的补丁集。建议作为 A1 的**第一回退**。
- **A3**：保真最高、开发量最低，但产物是「VS Code 套壳」。体积、启动时长与第三方发行物授权条款需单独评估，不作为推荐路线。

### 2.6 WebView2 承载下的 AvaloniaUI vs Electron

前提：两条路线承载同一份原版 `media/next` React bundle、共用同一个假 `vscode` 模块与同一套 §2.2 的 API 面。差异集中在「谁提供窗口、谁提供 WebView、谁提供 Node」。

#### 2.6.1 Electron 的实质优势

1. **单一运行时，且内置 Node。** Electron 自带 Node 运行时，官方文档提供 `ELECTRON_RUN_AS_NODE=1` 把 `electron.exe` 当普通 node 使用（`process.execPath` 可直接执行 `.js`；`child_process.fork()` 会自动设置该变量）。这同时解决三件事：① 壳不需要外挂 Node sidecar；② 用户机器无需安装 Node 也能跑 `media/mcp/*.mjs` 与（若为纯 node 脚本的）agent CLI；③ 假 `vscode` 模块、原版扩展代码、UI 全在同一语言栈，省掉 C#↔Node 的 IPC 与双语文档。需注意打包时的 `runAsNode` fuse：关闭后该能力失效（改用 Utility Process）。
2. **Chromium 版本随包固定。** 渲染与调试环境在所有用户机器上一致。ChatACP 的 UI 明确要求 `target: chrome120`（`webview-ui/vite.config.ts`），Electron 自带的 Chromium 保证满足；WebView2 则取决于用户机器上 Evergreen Runtime 的版本（跟随 Edge Stable 更新，通常较新，但受企业策略与离线环境约束）。
3. **跨平台渲染一致。** 三平台同一引擎、同一套 webview 语义。VS Code 自身就是 Electron，`asWebviewUri` / CSP / nonce 这套语义在 Electron 里最好复刻。
4. **自动化验收生态成熟。** Playwright 可直接驱动 Electron；ChatACP 的 devDependencies 已含 `playwright-core`，`scripts/webview-real-shot.mjs` 已用于真实截图，验收脚本思路可直接迁移。

#### 2.6.2 AvaloniaUI 的实质优势

1. **包体与内存。** 产物不含 Chromium 与 Node：实测参照为 Avalonia self-contained + AOT 约 18–80 MB（最小 18–21 MB，真实应用常见 20–70 MB）；Electron 常见安装包 80–200 MB、空闲内存 100–400 MB，WebView2 类方案空闲内存约 20–100 MB（第三方基准，见附录 D）。
2. **原生外壳能力最全。** 托盘、全局快捷键、文件关联、任务栏进度、多显示器 DPI、Windows Job Object 细节都是 .NET 首选 API；Electron 侧多数要第三方模块或原生模块。
3. **可直接复用本仓库的 C# 资产。** `Core/Workflow` 的 Rhai 解释器、Job Object 进程树强杀、`TextDiff`、`DirBrowser` 已在 C# 侧，Avalonia 壳可直接引用。
4. **依赖面清晰。** Windows 上只需 WebView2 Runtime（Win11 全量预装且通常不可卸载；Win10 自 2022 年起向消费级设备、2023 年起向受管设备批量下发，可用约 2 MB 的 Evergreen 引导器或离线安装包装齐）；Avalonia 与 `Avalonia.Controls.WebView` 11.4+ 均为 MIT。

#### 2.6.3 两条路线各自的代价

- Electron：安装包与内存成本、`runAsNode` fuse 的安全决策、自动更新基建需自建（electron-updater 等）。
- Avalonia 壳：**Node 必须外挂**（sidecar），用户机器需具备 Node 20.19+，否则 `media/mcp/*.mjs` 与 agent 启动链路断裂；若把 Node 随包分发，体积优势收窄而双语言 IPC 成本保留。非 Windows 平台的 WebView 是另一套引擎（macOS WKWebView、Linux WPE WebKit 或回退 WebKitGTK），WebKitGTK 存在 airspace 与 Wayland 已知问题，Linux 上官方建议改用 `NativeWebDialog`（附录 D）。

#### 2.6.4 对照表

| 维度 | Avalonia 壳 + WebView2 | Electron 壳 |
|---|---|---|
| 承载原版扩展 | 同（假 `vscode` 模块 + 原版 bundle） | 同 |
| 语言栈 | C#（外壳与原生）+ TS（迷你 workbench） | 全 TS/JS |
| Node 来源 | 外挂（用户安装或随包分发） | 内置（`ELECTRON_RUN_AS_NODE`） |
| Chromium 来源 | 系统 Edge Evergreen，版本随机 | 随包固定 |
| 跨平台渲染一致性 | 三套引擎，Linux 有明显坑 | 一套引擎 |
| 安装包 | Avalonia 18–80 MB + 扩展与媒体资源；WebView2 通常在系统里 | 80–200 MB + 扩展与媒体资源 |
| 空闲内存 | 通常更低 | 100–400 MB（第三方基准） |
| 原生能力 | .NET 原生 API 最全 | 可用，多依赖第三方或原生模块 |
| 复用本仓库 C# 资产 | 直接引用 | 需另起 .NET 子进程或重写为 TS |
| 自动化验收 | Avalonia Headless + WebView2 CDP | Playwright 直接驱动 |
| 主要风险 | sidecar 与 IPC 复杂度、WebView2 版本差异、Linux WebView 稳定性 | 体积与内存、更新基建、原生细节 |

#### 2.6.5 对本项目的结论

- **仅 Windows、且接受壳外挂 Node**：Avalonia 壳在包体、内存、原生 UX、C# 资产复用上占优，推荐。
- **要求三平台、或要求无 Node 机器开箱即用、或希望假 workbench 与 UI 同语言**：Electron 更省事，代价是体积与内存。
- 两条路线的迷你 workbench 工作量相同（§2.2 的 40 个 API 面）。假 `vscode` 模块以 TS 编写时两条路线可共用，因此该选型可以晚于 Spike S0-1/S0-2 决策，Spike 结论对两者同时有效。

---

## 3. 路线 B：独立完整实现（Avalonia + C#）

> 本节给出「不依赖原版扩展」的对照结论；该路线的完整方案（架构、模块矩阵、技术选型、阶段划分与横向对比）见 `docs/design/2026-10-13-standalone-avalonia-full-rebuild-plan.md`。

### 3.1 可复用边界（COAX Core 现状 vs ChatACP 模块）

| ChatACP 模块 | 行数 | COAX 现状（实测） | 需要新建 |
|---|---|---|---|
| workers | 14,409 | `Core/Workers` 36 文件（WorkerService / Run / Api / Notify / Records / WritePipeline / FsSnapshotStore / TodoDetail / NotifyInbox / TextDiff …）已对应移植 | 逐项对齐校验 |
| workflow（Rhai） | 属 workers/设计 | `Core/Workflow`（Rhai 词法/语法/解释器/校验/引擎/库，纯 C#）已完成 | 对齐校验 |
| acp | 5,502 | `Core/Acp` 9 文件（AgentManager / AgentSpawn / AgentType / EnvSanitize / Dsh+Grok SessionDisk / TerminalManager / AcpClient） | 补 `dshConfig`/`dshSidecarHost`/`dshWorkspaceFlow`/`mcpServers`/`preStart`/`promptBuilder`/`protocolHelpers`/`reasonixConfig`/`sessionConfigHelpers` |
| bridge | 3,461 | 仅 `HostBridgeClient` | 补 `fs`/`imageFs`/`terminal`/`directTools`/`hostTool`/`browser`/`viewImage` |
| chat | 6,076 | 无（仅有 workers 侧会话实现） | 全部新建：`sessionController`/`permission`/`elicitation`/`ask`/`sendQueue`/`sessionState`/`transcriptMirror`/`toolUi`/`terminalRelease`/`clipboardPaths`/`sessionHistoryStore` |
| wci | 4,397 | 无 | 全部新建（19 文件） |
| intelligence | 2,888 | 无 | 全部新建（18 文件，含验证 oracle、cron 调度、git 快照、host 快照、诊断） |
| vpn | 2,219 | 无 | 全部新建（9 文件） |
| mcp | 1,242 | 无 | 全部新建（HTTP tool server、streamable HTTP、tool schema、transport gate） |
| extensions | 1,000 | 无 | 全部新建（ACP 扩展加载/注册/安装） |
| inspector | 431 | 无（COAX web 面板有 SpectatorView 可参考） | 新建 |
| usage | 415 | 无 | 新建（billing / usageStats） |
| edits | 357 | `WritePipeline` / `FsSnapshotStore` 部分对应 | 对齐 |
| ui | 4,698 | COAX `server/web`（Vue，16,363 行） | **两种选择**：原生重写（§3.2）或 WebView2 承载原版（§3.3） |
| webview-ui | 21,044 | COAX `server/web` 与 ChatACP 的 React 面板并非同源 | 同上 |

### 3.2 B 的收益与代价

收益：单进程、原生渲染、无「假 workbench」、可选 AOT、无假模块语义风险。

代价：

1. 需要把约 28,000 行 TS 逻辑（上表「需要新建」的行数总和）重新实现为 C#，再加 UI（原生重写约 +15,000~20,000 行 XAML/C#）。
2. 「逻辑与 ChatACP 完全一致」只能靠人工逐条对照维持；ChatACP 每次同步都是一次人工对齐，没有任何机制能保证一致。
3. Node 运行时无法省掉：ACP agent 本体（grok / dsh / zcode CLI）与 `media/mcp/*.mjs` 都是 Node 程序。B 只是在 UI 与编排层去掉 Node。

### 3.3 B′（C# 宿主 + 原版 React webview）

若选择 B 但用 WebView2 承载原版 `webview-ui` bundle，可省掉 21,044 行 UI 重写，代价是必须在 C# 侧实现 webview 的 40 余种消息协议与全部宿主逻辑——即「重写 chat / wci / vpn / intelligence / mcp / usage 的逻辑本体」。这不是一个省力组合，只是把重写对象从 UI 换成编排逻辑。列出仅为完整比选。

---

## 4. 路线对比与推荐

| 维度 | A1 | A2 | A3 | B |
|---|---|---|---|---|
| 功能覆盖 | 100%（同一份代码） | 100% | 100% | 靠人工对齐，逐版漂移 |
| 「逻辑完全一致」 | 逐行一致（除 §2.4 三项宿主替代） | 逐行一致 | 逐行一致 | 无法由构造保证 |
| UI 呈现 | 原版 React 面板在 WebView2 + Avalonia 原生外壳 | 同 A1 | VS Code 工作台 | 原生重写（或 B′） |
| 开发量 | 中（迷你 workbench ≈ 40 个 API 面 + IPC + Avalonia 外壳） | 中高（fork 化 + 持续合并） | 低（集成与打包） | 最高（≈28k 行逻辑 + UI） |
| 上游跟随成本 | 重新编译 `dist` | rebase / merge 补丁 | 无 | 每版人工对齐 |
| 主要风险 | 假 workbench 语义偏差（需靠双跑对比发现） | 补丁漂移与合并冲突 | 体积、启动时长、授权条款 | 成本与永久性不一致 |
| 壳运行时 | 见 §2.6：Windows-only 取 Avalonia 壳 + WebView2；三平台或免装 Node 取 Electron 壳（同属 A1 形态） | 同 A1 | — | 见 §3 与独立实现方案文档 |
| 定位 | **主路线** | A1 失败后的第一回退 | 仅比选 | 仅在 A1/A2 均不可行时启用 |

**推荐：A1**，用 §5 阶段 0 的 Go/No-Go 判据把关；若判据失败 → 退 A2；A2 也不成立 → 才考虑 B。

「成熟桌面端应用」的形态由 Avalonia 外壳承担：原生窗口与菜单、命令面板、设置编辑器（36 项 + `agents.json`）、工作区切换、diff/变更视图、终端视图、托盘与通知、日志窗口、主题包导入、单实例与深链、自动更新。聊天 / workers / workflow / inspector / VPN 面板沿用原版 UI，与 ChatGPT 桌面版「原生壳 + 内容区 WebView」的形态一致。

---

## 5. 实施计划

### 阶段 0：可行性 Spike（Go/No-Go）

| 编号 | 目标 | 步骤要点 | 通过判据 |
|---|---|---|---|
| S0-1 | 假 `vscode` 模块驱动原版扩展 | 从 `src` 重新编译 `dist/extension.js`；以 `node_modules/vscode` 或 require hook 注入假模块；提供最小 `ExtensionContext` | `activate` 跑完，日志出现「ChatACP fully activated.」；无 `Cannot find module 'vscode'` / 未捕获异常 |
| S0-2 | 原版 UI 在 WebView2 中出图并完成真实对话 | 映射 `media/next` + `media/acp-chat`；实现 `asWebviewUri`/`cspSource`/`postMessage`；拉起一个 ACP agent | 面板渲染出会话列表与输入框；发一条 prompt，流式文本与工具行正常；`~/.chatacp` 下产生会话历史 |
| S0-3 | 文件写入与 diff | 触发 agent 写文件，命中 Keep/Undo 路径 | 磁盘内容与扩展版一致（含 EOL/BOM 策略）；壳内 diff 视图能显示同一差异 |
| S0-4 | 其余面板与能力可用 | 打开 workers / workflow / VPN / Inspector / Agent 配置；跑一个 workflow | 五个入口均可打开且无控制台报错；workflow 能完整跑完一个脚本 |
| S0-5 | 无 VS Code 机器验证 | 在未安装 VS Code 的环境重复 S0-2 | 全流程通过，进程树无 `Code.exe` |

任一判据失败即记录失败面与原因；S0-1 或 S0-2 失败 → 转 A2；S0-3/S0-4/S0-5 失败 → 先定位是壳缺陷还是架构限制，再决定是否转 A2/B。

### 阶段 1：Avalonia 外壳骨架

窗口与多面板布局、原生菜单与快捷键、命令面板（18 命令）、设置编辑器（36 项 + `agents.json` 可视化）、日志窗口、状态栏、托盘与通知、单实例锁、`chatacp://` 深链、Node 侧进程监督与重启、IPC 通道（stdio JSON-RPC / named pipe）。

### 阶段 2：迷你 workbench 全量 API 面

按 §2.2 表逐项落地，优先级：配置与存储 → `workspace.fs` 与 watcher → 对话框/状态栏/输出通道 → webview 宿主 → 终端显示 → 任务 → diff 视图 → 编辑器替代（只读查看器 + 外部打开）。诊断（LSP）按 §6 决策决定是否做。

### 阶段 3：全功能对齐与回归

以 §1.2 清单为验收矩阵逐项走查；与扩展版做「同输入双跑」对比（面板输出、磁盘产物、协议日志）；主题包导入与三套内置主题（`classic` / `nova` / `vscode-dark`）样式对齐。

### 阶段 4：分发

自包含发布与体积/启动优化、安装器、自动更新、崩溃日志、卸载清理。

### 阶段 5：验收

逐条对照 §0 表格，输出验收记录（每条：操作步骤、观察结果、证据文件）。

---

## 6. 待确认的决策点

| # | 决策 | 影响 |
|---|---|---|
| 1 | 聊天 / workers / workflow / inspector / VPN 面板是否允许由 WebView2 承载原版 React bundle？ | 决定工作量量级：允许 = 阶段 2 的迷你 workbench；不允许 = 走 B，需原生重写 21,044 行 UI 及其协议 |
| 2 | §2.4 的三项语义替代是否接受？特别是有「Problems」需求时，是否需要补 LSP 客户端？ | 决定是否能在评测中宣称「完全一致」；补 LSP 是独立工作量（按语言服务器数量线性增长） |
| 3 | 原版扩展包的取得与更新方式：跟 `D:\SDK\ChatACP_Git` 的 `src` 自行编译（推荐，可审计）还是解包 `build/*.vsix`？ | 决定版本升级流程与构建依赖（需要 Node 20.19+ 与 `npm ci`） |
| 4 | COAX 现有代码的去留：Core 的 ACP / workers / workflow(Rhai) / diff / 终端等 C# 实现是否作为壳的可用组件保留？ | A1 路线下 Core 大部分不再需要（逻辑由原版扩展承担），但 `TextDiff`、进程树强杀、Job Object 等 C# 能力可复用于壳侧 |
| 5 | 目标平台：仅 Windows，还是 Windows/macOS/Linux 三平台？ | 决定 WebView 后端（WebView2 / WKWebView / WebKitGTK）、托盘、进程管理（Job Object 为 Windows 专属）、自动更新方案 |
| 6 | 工程与仓库形态：新建独立 solution / 新仓库，还是替换本仓库 `server/`？ | 决定 CI、发布流水线与旧代码清理方式 |
| 7 | 壳运行时选型：Avalonia 壳 + WebView2（需外挂 Node）还是 Electron 壳（内置 Node、体积更大）？ | 见 §2.6；决定进程模型、分发形态与调试链路 |

---

## 附录 A：宿主 API 依赖全表（实测）

按命名空间与成员，供阶段 2 逐项实现与打勾：

```
Uri.file(42) Uri.joinPath(22) Uri.parse(4) Uri.from(1)
workspace.workspaceFolders(34) workspace.fs(21) workspace.getConfiguration(18)
workspace.openTextDocument(11) workspace.findFiles(6) workspace.textDocuments(5)
workspace.onDidChangeConfiguration(4) workspace.applyEdit(3) workspace.createFileSystemWatcher(3)
workspace.getWorkspaceFolder(1) workspace.registerTextDocumentContentProvider(1)
window.showInformationMessage(18) window.showWarningMessage(12) window.showTextDocument(11)
window.showInputBox(6) window.showErrorMessage(4) window.showQuickPick(4) window.showOpenDialog(4)
window.createWebviewPanel(4) window.withProgress(3) window.createStatusBarItem(3)
window.activeTextEditor(2) window.createOutputChannel(2) window.createTerminal(1)
window.onDidCloseTerminal(1) window.registerUriHandler(1) window.registerWebviewViewProvider(1)
window.state(1)
commands.registerCommand(18) commands.executeCommand(13)
env.openExternal(4) env.shell(3) env.uriScheme(3) env.clipboard(1)
languages.getDiagnostics(3)
tasks.fetchTasks(3)
ViewColumn.Active(6) ViewColumn.One(1)
StatusBarAlignment.Right(2) StatusBarAlignment.Left(1)
ConfigurationTarget.Global(3)
ProgressLocation.Notification(2) ProgressLocation.Window(1)
DiagnosticSeverity.Warning(3) DiagnosticSeverity.Error(1) DiagnosticSeverity.Information(1) DiagnosticSeverity.Hint(1)
EndOfLine.CRLF(2) QuickPickItemKind.Separator(2) FileType.Directory(1) lm.tools / lm.invokeTool（仅注释）
Context：extensionPath(17) subscriptions(16) extensionUri(5) workspaceState(4) secrets(2) globalStorageUri(1)
```

对应的 VS Code 内置命令（需壳侧等价实现）：`vscode.open`(2)、`revealFileInOS`(2)、`vscode.openFolder`(1)。

## 附录 B：需要桌面壳提供的原生能力

| 能力 | 对应用户可见功能 |
|---|---|
| 文件夹选择 / 最近工作区 | 新建会话选工作区、`vscode.openFolder` |
| 原生对话框 | 权限确认、破坏性操作确认、`showInformation/Warning/Error`（34 处）、输入框（6）、QuickPick（4）、文件选择（4） |
| 命令面板 | 18 个命令 + view/title 13 项菜单 |
| 设置编辑器 | 36 个 `chatacp.*` 配置项 + `agents.json`（Agent 配置面板已由原版提供，壳侧需提供文件入口） |
| 状态栏 / 托盘 / 通知 | `createStatusBarItem`(3)、billing 配额显示、任务完成通知 |
| 日志窗口 | `createOutputChannel`(2)、`showLog`、`showTraffic`（ACP 协议流量） |
| diff / 变更视图 | `open_diff`、Keep/Undo 变更条、`RevertFile`/`RevertAll` |
| 终端视图 | ACP `terminal/*` 的命令输出（可选，第一版可只落日志） |
| 深链与单实例 | `onUri` 激活事件 |
| 主题 | 三套内置主题 + `~/.chatacp/theme-packs` 导入（`importThemePack` / `selectTheme` / `selectWorkersTheme`） |

## 附录 C：本方案的实测证据（可复现）

| 结论 | 复现方式 |
|---|---|
| ChatACP 无 .NET/Avalonia 代码 | 在 `D:\SDK\ChatACP_Git` 递归查找 `*.cs`/`*.csproj`/`*.axaml` 与 `Avalonia` 字面量 → 0 命中 |
| `vscode` 为 external、CJS 单文件 | `esbuild.config.js:11-14,30-34` |
| 全仓 163 文件 / 51,137 行；33 文件引用 `vscode` | `src/**/*.ts` 排除 `__tests__`/`__integration__` 后统计 |
| 终端由扩展自己 spawn，VS Code 终端仅显示 | `src/acp-module/bridge/terminal.ts:914-918`、`:921-941`、`:833` |
| 写文件的条件同步与字节直写分支 | `src/acp-module/bridge/fs.ts:309-341`、`src/acp-module/chat/sessionController.ts:2081-2096`、`:3219-3232` |
| 无 Copilot LM 运行时依赖 | `vscode.lm.` 全仓 2 处，均在 `bridge/directTools.ts` 注释 |
| `executeCommand` 目标命令清单 | `src/**/*.ts` 正则提取 `executeCommand('...')` |
| UI 为单 IIFE bundle → `media/next` | `webview-ui/vite.config.ts`（`outDir: ../media/next`、`format: 'iife'`、`target: chrome120`）、`.gitignore` 中 `media/next/` |
| 配置根 `~/.chatacp` | 全仓 223 处引用 |

## 附录 D：外部事实来源（本次检索，版本相关项需在 Spike 复核）

| 结论 | 来源 | 性质 |
|---|---|---|
| WebView2 Evergreen 在 Win11 全量预装、通常不可卸载；Win10 分两批下发；提供约 2 MB 引导器与离线安装包；运行时免费可再分发 | Microsoft Learn「Evergreen vs Fixed Version」「Distribution」；Windows Blogs 2022-12-14 | 官方，版本相关 |
| Electron 安装包 80–200 MB、空闲内存 100–400 MB；OS WebView 类方案安装包 2–15 MB、空闲内存 20–100 MB | 第三方对比基准（pkgpulse / gethopp / johal，2025–2026） | 第三方，仅作量级参考 |
| Avalonia self-contained + AOT 约 18–80 MB（最小 18–21 MB）；需注意 SkiaSharp / HarfBuzz / GLES 原生库 | Avalonia 官方 Native AOT 文档；Avalonia GitHub discussions #14219 / #13965 / #9217 | 官方 + 社区实测 |
| `ELECTRON_RUN_AS_NODE=1` 可用 electron 二进制跑 node 脚本，`fork()` 自动设置；`runAsNode` fuse 关闭后失效 | Electron 官方文档「Environment Variables」「Fuses」 | 官方 |
| `Avalonia.Controls.WebView` 11.3.x 需 Accelerate 商业授权，11.4.0+ / 12.0+ 为 MIT | Avalonia 官方博客「The Avalonia WebView is going open source」；NuGet 包页 | 官方 |
| Linux WebView：优先 WPE WebKit，回退 WebKitGTK；WebKitGTK 有 airspace / Wayland / 焦点等已知问题，官方建议改用 NativeWebDialog | Avalonia 官方文档「Embedding web content」 | 官方 |
