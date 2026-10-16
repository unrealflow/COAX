# 独立完整 Avalonia 桌面版方案（不依赖原版扩展）

- 日期：2026-10-13
- 状态：待评审（关键决策见 §10）
- 姊妹文档：`docs/design/2026-10-13-chatacp-desktop-avalonia-shell-plan.md`（Avalonia 壳 + 原版扩展包）
- 功能与逻辑基准：`D:\SDK\ChatACP_Git` @ `f6e7111`（chatacp 0.24.6）
- 结论摘要：可行，但需要把 ChatACP 约 2.8 万行非 UI 逻辑重写为 C# 对应物，并把 21,044 行 React UI 重写为 Avalonia 原生 UI。**「各功能逻辑与 ChatACP 完全一致」无法由构造保证**，只能靠 §5 的四层语义对照维持，因此本方案成立的前提是先接受「差异台账」这一验收标准。

---

## 0. 目标与验收基准

本文档的对象是「**不基于原版扩展**」的独立完整 Avalonia 包体：产物内不含 ChatACP 的 `dist/extension.js` 与 `webview-ui` bundle，也不依赖任何 VS Code 相关运行时。

验收基准继承姊妹文档 §0，仅第 4 条（逻辑一致性）的达成方式不同：姊妹文档靠「同一份代码执行」，本文档靠「语义对照测试」。

| # | 需求 | 判定形态 | 验证方式 |
|---|---|---|---|
| 1 | 不依赖 VS Code、不依赖原版扩展包 | 产物清单内无 `dist/extension.js`、无 `media/next`、无 VS Code 安装依赖 | 产物清单与依赖审计；进程树中无 `Code.exe` |
| 2 | 保留 ChatACP 全部功能 | 以 ChatACP 的 contributes 清单（18 命令 / 36 配置项 / 1 视图 + 4 面板）与 13 个源码模块逐项可用 | 功能矩阵逐条走查，每条给出操作步骤与观察结果 |
| 3 | 逻辑与 ChatACP 一致 | 同一 ACP 流量回放、同一会话磁盘产物、同一 UI 状态 | §5 的四层对照机制 + 差异台账 |
| 4 | 单一 AvaloniaUI 包体 | 一个 solution 产出一个可执行程序 | 构建产物检查 |

---

## 1. 与姊妹文档的分工

| 项 | 姊妹文档（壳 + 原版扩展） | 本文档（完整独立） |
|---|---|---|
| 逻辑来源 | 原版 `dist/extension.js`（不改） | 自建 C# 实现 |
| UI 来源 | 原版 `media/next` React bundle 在 WebView2 | 原生 Avalonia XAML |
| 一致性保证 | 由构造保证（同一份代码） | 由对照测试维持（差异台账） |
| 适用前提 | 接受原版扩展包与 WebView 承载 | 不接受原版扩展包，或要求全原生渲染 |
| 共享资产 | ChatACP 实测事实（姊妹文档 §1）、功能清单、验收矩阵、`acp-extensions`（dsh / zcode / myflicker，Node `.mjs`，两条路线都原样复用） | 同左 |

---

## 2. 架构总览

```
Coax.Desktop.exe（Avalonia，单进程）
  ├─ Presentation   Avalonia 原生 UI（XAML + MVVM / CommunityToolkit.Mvvm）
  ├─ Application    会话、workers、workflow、WCI、intelligence、usage、VPN 服务层
  ├─ Host           ACP 客户端 + agent 进程树管理（Windows Job Object）+ 写管线 + 配置/凭据
  ├─ Mcp            内置 MCP server：host_context / tools / wci / workers 四类能力
  └─ 外部进程        ACP agent CLI（grok / dsh / zcode，Node 程序）
                     acp-extensions/*.mjs（Node 程序，保留）
```

数据流：UI → Application 服务 → ACP JSON-RPC（stdio）→ agent 进程 → `session/update` 事件 → 会话记录层 → 进程内事件总线 → UI。

与姊妹文档的形态差异：**取消「HTTP 面板 RPC + SSE」这一层**，UI 直接持有服务对象、用进程内事件（弱引用事件总线）驱动刷新；HTTP 只保留给 MCP 的 host bridge（agent 侧需要 HTTP 入口）。

---

## 3. 模块矩阵（ChatACP → C# 设计）

| ChatACP 模块 | TS 行数 | C# 落地（主要类与职责） | 现有 C# 资产 | 估算新增量 |
|---|---|---|---|---|
| workers | 14,409 | `WorkerService` 按职责分片（Create / Send / Wait / Run / Tool / Notify / Records）+ 双通道通知（CLI + HTTP） | `Core/Workers` 36 文件已对应移植 | 以对齐为主，估 1–2k 行修正 |
| workflow（Rhai） | 含于设计 | Rhai 词法/语法/解释器/引擎/库/校验/DAG | `Core/Workflow` 已完成（纯 C#，无 JS 依赖） | 以对齐为主 |
| acp | 5,502 | `AcpClient`、`AgentManager`、`AgentSpawn`、`AgentType`、SessionDisk（dsh / grok）、`TerminalManager`、dsh sidecar 编排、`promptBuilder`、`protocolHelpers` | `Core/Acp` 9 文件 | 补 9 个模块，估 3–4k 行 |
| bridge | 3,461 | 反向桥：fs / imageFs / terminal / view_image / browser / directTools / hostTool 路由 | `HostBridgeClient` | 估 2.5–3k 行 |
| chat | 6,076 | `SessionController`（会话状态机、发送队列、权限与 elicitation 处理、ask 交互、记录镜像、消息编辑/回退/分叉、历史存储） | 无 | 估 5–6k 行 |
| wci | 4,397 | 工作区缓存索引器、增量日志、查询接口、持久化 | 无 | 估 4k 行 |
| intelligence | 2,888 | 上下文构建、文件建议、git 快照、host 快照、诊断汇聚、验证 oracle、cron 调度 | 无 | 估 2.5–3k 行 |
| vpn | 2,219 | mihomo 进程管理、配置读写、面板逻辑 | 无 | 估 2k 行 |
| mcp | 1,242 | MCP server（stdio + streamable HTTP）、tool schema、传输门 | 无 | 估 1–1.5k 行 |
| extensions | 1,000 | ACP 扩展加载/注册/安装（Node `.mjs` 由宿主以 Node 启动，C# 侧做清单与桥接） | 无 | 估 0.8–1k 行 |
| inspector | 431 | 快照泵 + 视图 | 无 | 估 0.5k 行 |
| usage | 415 | 计费与用量统计、外部接口调用 | 无 | 估 0.4k 行 |
| edits | 357 | 写管线、EditTracker 快照、Keep/Undo | `WritePipeline` / `FsSnapshotStore` 部分对应 | 对齐 + 估 0.3k 行 |
| UI | 21,044（webview-ui） | Avalonia 原生：会话流、输入框、侧栏、历史、设置、命令面板、日志、diff、终端、富文本 | `server/web`（Vue，16,363 行）不可直接复用 | 估 15–20k 行 |

新增总量估算：**40–48k 行**（含 UI，按行数比例推算，非承诺）。

---

## 4. 关键技术选型

| 领域 | 首选 | 备选 | 需满足 | 风险 |
|---|---|---|---|---|
| Markdown 渲染 | Markdig 解析 + 自绘 Avalonia 控件 | `Avalonia.Controls.Markdown`（Avalonia Pro 付费项）；社区 `ProMarkdown` / `LiveMarkdown`（检索到，需 spike） | 流式增量渲染、表格、列表、引用、代码块、图片、复制按钮 | 中高（需实测） |
| 代码高亮 | AvaloniaEdit + `AvaloniaEdit.TextMate`（TextMateSharp 语法与主题） | 自研 tokenizer | 覆盖 ChatACP 已注册的语言子集（js/ts/python/cs/cpp/java/go/rust/json/yaml/xml/css/sql/bash/shell/markdown/diff/ini/powershell） | 中 |
| mermaid | 受控内嵌 WebView 单控件渲染（只出图，不承载交互） | 纯 C# 渲染器（无成熟实现）→ 降级为源码块 | 与 ChatACP 出图一致 | **高（唯一可能被迫保留 WebView 的富文本项）** |
| 数学公式 | AvaloniaMath（WPF-Math 移植，需核实包状态） | 受控 WebView 渲染 / 纯文本降级 | `$…$`、`$$…$$`、`\(…\)` | 中高 |
| diff 视图 | 自绘（双栏 + 内联），复用 `Core/TextDiff` | 调外部 diff 工具 | 与 ChatACP 的 `open_diff` 展示等价 | 低 |
| 终端 | `Terminal.Avalonia` / `Devolutions.Terminal.Control` / `VirtualTerminal.Avalonia`（ConPTY；Unix 用 forkpty） | 只做输出日志视图 | 只读展示 agent 命令输出即可（ChatACP 侧终端本身就是显示层） | 低（首版可只落日志） |
| 主题包 | `theme.json` → Avalonia `ResourceDictionary`（`DynamicResource`） | 解析 `theme.css` 子集（ExCSS）后映射 | `classic` / `nova` / `vscode-dark` + 导入包 | 中（`theme.css` 无法直接复用） |
| 状态管理 | CommunityToolkit.Mvvm + 单例服务 + 弱引用事件总线 | ReactiveUI | 替代 1,788 行 store 与 40 余种 webview 消息类型 | 中 |
| 消息流虚拟化 | 自绘虚拟化（变高项 + 滚动锚定） | 标准 `ItemsControl` 虚拟化 | 流式追加、跳转、搜索 | 中高（体感关键路径） |
| 会话持久化 | JSON / JSONL，对齐 ChatACP 会话磁盘格式 | SQLite | 与 ChatACP 会话文件互认（可直接用于对照验证） | 中 |
| MCP server | C# 实现（stdio + host bridge HTTP） | 保留 `media/mcp/*.mjs`（仍需 Node） | agent 侧看到等价工具与语义 | 中 |
| `acp-extensions`（dsh / zcode / myflicker） | 保留 Node `.mjs`，由宿主以 Node 启动 | 定义 C# 扩展接口（放弃原包兼容） | 与 ChatACP 扩展行为一致 | 中（Node 依赖留存） |
| 诊断（Problems） | 可选 LSP 客户端 | 不实现（登记为功能缺口） | host_context 快照与验证 oracle | 高（成本按语言服务器数量增长） |
| 计费 / 用量 | 调用与 ChatACP 相同的外部接口 | 不实现 | statusBar 配额显示 | 中（依赖外部接口稳定性） |
| VPN | mihomo 进程管理 + 配置读写 | 不实现 | 与 ChatACP VPN 面板等价 | 中 |
| 打包 | Velopack / MSIX + Native AOT | 自包含不裁剪 | 单文件可执行、自动更新 | 中（AOT 与 XAML/反射的兼容需实测） |

---

## 5. 「逻辑一致」的维持机制（可判定）

1. **功能矩阵走查**：以 ChatACP `contributes`（18 命令 / 36 配置项 / 1 视图 + 4 面板）+ 13 个模块能力逐项对照；每项给出操作步骤与观察结果。
2. **ACP 流量回放**：录制同一段真实会话的 ACP 报文，在 C# 宿主中回放，比较会话记录、UI 状态与工具行的呈现。
3. **磁盘产物对照**：会话历史文件、`~/.chatacp` 配置与主题包、`.wci` 索引、写管线快照（Keep/Undo）逐字段比较。
4. **差异台账**：每处不一致登记为「实现差异 / 有意替代 / 缺陷」三类，作为验收输出与后续维护输入。

---

## 6. 阶段划分与判据

| 阶段 | 内容 | 完成判据 |
|---|---|---|
| 0 | 语义提取（不写 UI）：把 13 个模块整理为可判定规格（输入、输出、状态、磁盘副作用、错误码） | 规格清单覆盖 13 模块，且每条规格有对应的 ChatACP 源码位置 |
| 1 | 宿主内核：ACP 客户端、agent 进程树、会话记录、写管线、配置与凭据；先以无头/CLI 驱动 | 能起 agent、跑 prompt、写文件（含 Keep/Undo 与 stale-write 保护），无 UI 参与 |
| 2 | 原生 UI 骨架：会话流、输入框、侧栏、会话历史、设置、命令面板、日志 | 与 ChatACP 面板完成一次同输入的对话，产物与 §5-3 一致 |
| 3 | workers + workflow（复用 Core）+ 双通道通知 | ChatACP 的 8 个 workers MCP mode 全部可用；workflow 脚本可跑通 |
| 4 | WCI、intelligence（上下文/建议/验证/自动化）、inspector、usage | 各模块功能矩阵条目通过 |
| 5 | VPN、主题包、富文本增强（mermaid / 公式）、终端视图、diff 视图 | 富文本选型结论落地；主题包可导入并生效 |
| 6 | 对照验证（§5 四层）、打包与自动更新、无 VS Code 机器验收 | 差异台账清零或全部登记；干净机器全流程通过 |

估算（单人，非承诺）：阶段 0 约 2–3 周；阶段 1 约 6–8 周；阶段 2 约 8–10 周；阶段 3 约 4–5 周；阶段 4 约 6–8 周；阶段 5 约 4–6 周；阶段 6 约 4–6 周。合计约 **8–12 个月**。

---

## 7. 方案横向对比

维度说明：S1 = VS Code + 原版扩展；S2 = Avalonia 壳 + WebView2 + 原版扩展（姊妹文档 A1）；S3 = Electron 壳 + 原版扩展；S4 = Avalonia 完整独立（本文档）；S5 = Avalonia 完整独立 + 受控 WebView 承载富文本；S6 = Electron 完整独立（自研 UI）。

| 维度 | S1 VS Code + 扩展 | S2 Avalonia 壳 + 原版扩展 | S3 Electron 壳 + 原版扩展 | S4 Avalonia 完整独立 | S5 Avalonia 独立 + 受控 WebView | S6 Electron 完整独立 |
|---|---|---|---|---|---|---|
| 功能覆盖 | 100%（基准） | 100% | 100% | 需逐项对齐 | 需逐项对齐 | 需逐项对齐 |
| 逻辑一致性 | 基准 | 逐行一致（除 3 处宿主替代） | 逐行一致（除 3 处宿主替代） | 靠对照维持 | 靠对照维持 | 靠对照维持 |
| 依赖 VS Code | 是（宿主本体） | 否 | 否 | 否 | 否 | 否 |
| 依赖原版扩展包 | 是 | 是 | 是 | **否** | 否 | 否 |
| Node 来源 | VS Code 内置 | 外挂 | 内置（`ELECTRON_RUN_AS_NODE`） | 外挂（agents + acp-extensions） | 外挂 | 内置 |
| 系统 WebView 依赖 | 无（自带 Electron/Chromium） | WebView2（Win11 预装） | 无 | 无（仅富文本处可选） | WebView2（可选） | 无（自带 Chromium） |
| UI 重写量 | 0 | 0 | 0 | 21k 行 React → XAML | 同 S4，富文本项交给 WebView | 21k 行 React → 自研前端 |
| 逻辑重写量 | 0 | 0 | 0 | ≈28k 行 TS → C# | 同 S4 | ≈28k 行 TS → TS（可移植性略高） |
| 包体量级 | 依赖 VS Code（数百 MB） | Avalonia 18–80 MB + 资源 | 80–200 MB + 资源 | 同 S2 | 同 S2 | 80–200 MB |
| 空闲内存量级 | VS Code 本体 | 较低 | 100–400 MB | 最低 | 较低 | 100–400 MB |
| 跨平台一致性 | 由 VS Code 保证 | 三套 WebView 引擎 | 一套 Chromium | 原生渲染，天然一致 | 三套 WebView 引擎 | 一套 Chromium |
| 原生 UX | 无（宿主是 VS Code） | 外壳原生，面板仍是 Web | 外壳需自建，面板是 Web | 全原生 | 大体原生，富文本嵌 Web | 外壳需自建 |
| 上游同步成本 | 装 vsix | 重编译 `dist` | 重编译 `dist` | 每版人工对齐 | 每版人工对齐 | 每版人工对齐 |
| 主要风险 | 用户必须用 VS Code | 假 workbench 语义偏差 | 体积与内存 | 成本最高、体感需打磨 | 富文本嵌 Web 的边界管理 | 成本高且无原生收益 |

**选型建议（判定树）**

- 目标是「尽快可用 + 逻辑逐行一致」：S2（Windows）或 S3（三平台 / 免装 Node）。
- 目标是「全原生桌面产品 + 不接受上游代码作为依赖」：S4；富文本难项（mermaid / 公式）可用 S5 的受控 WebView 折中。
- 目标是「Electron 生态与三平台免装 Node」：S3 或 S6，代价是体积与内存。
- S1 仅作为功能与逻辑的**基准环境**长期保留（对照测试需要它）。

补充一个同类选项：**Tauri**（Rust 宿主 + 系统 WebView）。它在 Windows 上的 WebView 语义与 S2/S5 同类（WebView2），包体与内存接近 OS WebView 类方案（第三方基准约 2–15 MB 安装包、20–100 MB 空闲内存），但需要新增 Rust 技术栈，且 shell 侧要复用本仓库的 C# 资产需要跨 FFI。仅在团队已有 Rust 能力时才有比较价值，否则直接用 S2。

---

## 8. 风险清单（按严重度）

| # | 风险 | 说明 | 缓解 |
|---|---|---|---|
| 1 | UI 体感差距 | 21,044 行 React 的交互细节（流式渲染、滚动锚定、选择复制、快捷键、图片灯箱）在 XAML 里要重新打磨 | 阶段 2 专做体感；建立截图/录屏对照基线 |
| 2 | mermaid / 公式无成熟原生方案 | 检索到的社区 Avalonia Markdown 控件声称支持，但维护度与覆盖度不一；CodeWF.Markdown 已归档 | 允许受控 WebView 承载这两项（S5）；或在阶段 0 就定下降级策略 |
| 3 | 「完全一致」不可构造保证 | 重写必然产生行为差异，只能靠对照测试收敛 | 差异台账 + ACP 流量回放（§5） |
| 4 | 外部耦合能力 | WCI 索引算法、billing 外部接口、mihomo 行为都不在本仓库内 | 阶段 4/5 单独排期；接口不可得时登记为功能缺口 |
| 5 | Native AOT 与 XAML/反射 | 编译绑定、TrimmerRoot、第三方控件兼容需实测 | 先用非 AOT 自包含，AOT 作为阶段 6 的优化项 |
| 6 | Node 依赖仍在 | agent CLI 与 `acp-extensions` 都是 Node 程序 | 与姊妹文档统一：随包分发一个 Node 运行时并固定版本 |
| 7 | 工作量 | 估算 8–12 个月单人，且期间 ChatACP 仍在演进 | 阶段 0 先冻结对照版本（`f6e7111` / 0.24.6），后续按版本对齐 |

---

## 9. 与「Avalonia 壳 + 原版扩展」的取舍判据

先问三个问题，任一为「是」则倾向独立实现，否则倾向壳方案：

1. 是否**不能接受**产品依赖 ChatACP 原版扩展包（许可、审计、需要改上游行为、或希望产物不含第三方代码）？
2. 是否要求**面板本身也是原生渲染**（不接受内容区由 WebView 承载）？
3. 是否要在**同一进程内**完成全部能力，且不接受「假 workbench」这种兼容层？

三个问题都为「否」时，壳方案（姊妹文档 A1）在一致性、工作量、上游同步成本上全面占优，应优先采用。

---

## 10. 决策点

| # | 决策 | 影响 |
|---|---|---|
| 1 | 是否接受「差异台账」作为一致性验收标准（替代姊妹文档的「逐行一致」）？ | 决定本方案是否成立；若不接受，只能走壳方案 |
| 2 | 富文本是否允许一个受控 WebView 控件（仅 mermaid / 公式）？ | 决定 21k 行 UI 重写中的最难题项；不允许则需接受降级 |
| 3 | 是否复用本仓库的 C# 资产（`Core/Workflow` 的 Rhai、`Core/Workers`、`Core/Acp`、`TextDiff`、终端与进程树管理）？ | 直接决定阶段 1/3 的工期；不复用则新增量再增 20k 行以上 |
| 4 | WCI / billing / VPN 三项外部耦合能力是否必须全量？ | 三项是独立成本块（估 4k / 0.4k / 2k 行，不含算法调试） |
| 5 | `acp-extensions`（dsh / zcode / myflicker）保留 Node 执行还是改为 C# 扩展接口？ | 保留则 Node 依赖留存但行为一致；改接口则原包不兼容 |
| 6 | 平台范围与打包形态（Velopack / MSIX / 自包含 / AOT）？ | 决定发布流水线、更新机制与 AOT 是否上马 |

---

## 附录 A：与姊妹文档共享的实测事实

本方案的功能清单、宿主语义替代点、ChatACP 源码结构与本仓库现状，直接引用姊妹文档：

- ChatACP 技术栈与产物：姊妹文档 §1.1
- 功能清单（18 命令 / 36 配置项 / 视图与面板 / 模块规模）：姊妹文档 §1.2
- 宿主 API 依赖面与高频用量：姊妹文档 §1.3
- 七条决定性事实（终端为显示层、编辑器条件同步、无 Copilot 依赖、UI 为单 bundle 等）：姊妹文档 §1.4
- COAX 现状与 ChatACP 模块的对应关系：姊妹文档 §3.1
- 外部事实来源（WebView2 分发、Electron 体积与内存、Avalonia 包体与 WebView 授权、Linux WebView 限制、`ELECTRON_RUN_AS_NODE`）：姊妹文档 附录 D

## 附录 B：本文档中新引入的第三方库（均需 Spike 验证）

| 用途 | 候选 | 备注 |
|---|---|---|
| Markdown 渲染 | Markdig（解析）| 成熟、MIT；渲染控件需自绘或用社区控件 |
| 代码高亮 | `AvaloniaEdit` + `AvaloniaEdit.TextMate` + `TextMateSharp` | 提供 VS Code 风格语法与主题 |
| 终端控件 | `Terminal.Avalonia`、`Devolutions.Terminal.Control`、`VirtualTerminal.Avalonia` | 均为 ConPTY/forkpty 后端，含 VT 解析与滚动缓冲 |
| 数学公式 | AvaloniaMath（WPF-Math 移植） | 需核实包状态与维护度 |
| MVVM | `CommunityToolkit.Mvvm` | 官方工具包 |
| 打包 | Velopack / MSIX | 自动更新与安装体验 |

以上候选来自本次检索（2025–2026 资料），版本与授权需在 Spike 中按官方 NuGet 页逐项复核，不要直接据本文档锁定依赖。
