# Super Agent 内核迁移 CodeAlta + .NET 11（TODO，2026-12-30）

> 状态：**待实现**（本文件只定范围、顺序与验收口径，不落代码）。
> 进度（2026-12-30）：T1.1 环境已就绪（.NET 11 SDK 11.0.101 安装并验证）；T1.2 全仓 TFM 已升 `net11.0`
> 且解决方案 0 警告 0 错误；T1.3 AOT 验证中（已修 .NET 11 async Main 的 ILC 缺陷）；T2 已落 vendored 内核与宿主骨架。
> 来源：用户 2026-12-30 原话——
> 「1. 当前项目升级到 .net 11，并确保 AOT 编译通过
> 2. 直接复制 CodeAlta 内所需模块的源码，然后按当前 COAX 的配置进行剪枝和修改，确保同一模块共用依赖，
> 不出现多个版本并存的情况，注意保持以独立进程运行
> 3. 清除旧版 SuperAgent 逻辑，不保留回退以及兼容」

## 0. 目标与非目标

**目标**

1. 整个 `desktop/` 解决方案升级到 `net11.0`，桌面与各独立进程的 AOT 发布全部通过。
2. 以源码方式引入 CodeAlta 的 agent 内核（`CodeAlta.Core` / `CodeAlta.Agent` 等），剪枝成 Coax 需要的
   最小集合，统一依赖版本，作为新的独立进程 `Coax.AgentHost` 运行；LLM Provider 仍按现有规则直接读 Grok 与 dsh
   的配置（§3.6）；桌面只负责 UI、会话行投影与工具桥。
3. 删除旧 `Coax.SuperAgent` 的全部代码、脚本开关、探针断言、测试与回退路径；迁移后不存在「旧内核可用」的分支。

**非目标**

- 不引入 CodeAlta 的桌面 / TUI / 前端产物（`CodeAlta` 桌面工程、`CodeAlta.Tui`、`frontend/dist`、`artifact-vendor`）。
- 不保留旧 `AnthropicMessagesChatClient`、旧 `AgentRuntime`、旧压缩管线与旧 `SuperagentWire` 协议。
- 不迁移 CodeAlta 的 Fleet / Server / Node / Automations / Artifacts / Slides / DesignSystem / Browser / Mobile。
- 不改变普通 ACP 会话（Grok / Claude 等外部 agent）的链路。

## 1. 现状基线（2026-12-30 实测）

| 事实 | 证据 |
|---|---|
| 系统 SDK 为 `9.0.201`、`10.0.300`；**2026-12-30 已装 .NET 11 SDK `11.0.101`** 到 `%LOCALAPPDATA%\Microsoft\dotnet`（322 MB 安装包，SHA512 与官方 metadata 一致），用户 PATH 已前置该目录 | `dotnet --list-sdks` 在新进程返回 `11.0.101 [...\Microsoft\dotnet\sdk]` |
| .NET 11 为 STS 渠道，`latest-sdk=11.0.101`、`latest-release=11.0.1` | `release-metadata/11.0/releases.json` |
| 所有桌面工程统一 `net10.0`、`LangVersion=latest` | `desktop/Directory.Build.props:3,6` |
| 解决方案 8 个工程，含 `Coax.SuperAgent` | `desktop/Coax.slnx:2-9` |
| 旧内核体量：`Services/Superagent` 39 个文件、测试 29 个文件、ViewModel 4 个、View 1 个、独立工程 6 个源文件 | `Get-ChildItem *Superagent*` 统计 |
| 旧内核脚本接线：`build.ps1`、`run.ps1`、`desktop/build-aot*.ps1`、`publish.ps1`、`publish-aot.ps1`、`run-aot.ps1`、`scripts/agent/probe.ps1`、`scripts/build/package-integrity.ps1` | 同次检索命中 |
| Coax 现有 SkiaSharp 为 `3.119.4`（经 `Avalonia.Skia` 传递，含 `NativeAssets.Win32`） | `desktop/Coax.Desktop/packages.lock.json` |
| CodeAlta 全部工程 `net11.0`，内核工程 `IsAotCompatible=true` | 各 `CodeAlta.*.csproj` |
| CodeAlta 的 SkiaSharp 钉在 `4.159.0`；`Avalonia.Skia` 12.1.4 与 12.2.2 都只要求 `>= 3.119.4` | CodeAlta `src/Directory.Packages.props`；nuget nuspec |

## 2. 任务 T1：升级 .NET 11 并跑通 AOT

### T1.1 环境（2026-12-30 已完成安装）

- 系统目录 `C:\Program Files\dotnet` 无写权限（`dotnet-install.ps1` 直接报错），改装到用户级
  `%LOCALAPPDATA%\Microsoft\dotnet`：`dotnet-sdk-11.0.101-win-x64.zip`（322.3 MB），SHA512 与
  `release-metadata/11.0/releases.json` 完全一致，用 `tar -xf` 解压。
- 用户 PATH 已前置该目录；新进程中 `dotnet --version` = `11.0.101`，`dotnet --list-sdks` 显示
  `11.0.101 [...\Microsoft\dotnet\sdk]`。系统 SDK 9 / 10 保留，互不覆盖。
- 剩余：`global.json` 尚未新增（待 T1.2 与 TFM 一起改），届时锁定 `rollForward=latestPatch`。
- 验收：`dotnet --list-sdks` 出现 11.x，`dotnet --version` 与 `global.json` 一致。

### T1.2 目标框架

- `desktop/Directory.Build.props`：`net10.0` → `net11.0`。
- 逐个复核 `Coax.Desktop`、`Coax.Acp`、`Coax.AcpHost`、`Coax.Desktop.Tests`、`Coax.MockAgent`、`Coax.Spike`、
  `Coax.MailService` 与 `desktop/Coax.SuperAgent`（后者在 T3 删除，升级期不做无意义改造）。
- server 工程（`../server/...`）只在解决方案里，是否随迁由 T1 评审决定；默认不动，避免与本任务耦合。

### T1.3 AOT

- 入口：`desktop/build-aot-stage.ps1`、`desktop/publish-aot.ps1 -MaxSizeMB 160`、`desktop/run-aot.ps1 -Live`。
- 先记录 `net10.0` 基线的 warning / ILC 告警数量与发布体积，再对照 `net11.0` 结果；新增告警逐条归因，禁止整体压制。
- 已知历史：`Coax.Spike/R3Scenario.cs` 反射触发 ILC `IL2075`，此前靠友元 + 静态反射修掉；升级后先复跑该点。

**验收**

1. `pwsh -File build.ps1 -Dev -Fast` 0 warning / 0 error。
2. `desktop/publish-aot.ps1 -MaxSizeMB 160` 输出 `SIZE` / `FILES` / `LIMIT`，体积不高于 net10 基线 +5%。
3. `desktop/Coax.SuperAgent --selftest`（删除前）与桌面 mock 启动各跑一次，确认 AOT 产物可运行。
4. 记录 net10 与 net11 的体积、告警数与启动耗时，写入提交说明。

## 3. 任务 T2：复制 CodeAlta 内核、剪枝、独立进程

### 3.1 复制范围（依赖闭包已核实）

| 模块 | 依赖 | 说明 |
|---|---|---|
| `CodeAlta.Core` | 无 | 最底层：文件安全操作、进程启动、ConPTY/pty |
| `CodeAlta.Agent` | Core | agent 循环、工具、压缩、缓存断点；`Microsoft.Extensions.AI.Abstractions`、SkiaSharp、DiffPlex、XenoAtom.Glob/Logging |
| `CodeAlta.Agent.Anthropic` | — | **不复制**：会引入 `Anthropic` SDK（13.25.0），Coax AOT 下会出 IL2104/IL3053 且反射序列化被禁（2026-12-15 探针结论）。Provider 由 Coax 现有 Messages 客户端注入，见 §3.6 |
| `CodeAlta.Artifacts.Format` | Core | `Plugins.Abstractions` 的必需依赖，只留格式类型 |
| `CodeAlta.Catalog` | Agent | 模型目录、内置 skills、默认配置；Markdig / Microsoft.Data.Sqlite / SharpYaml / Tomlyn / XenoAtom.Glob |
| `CodeAlta.Plugins.Abstractions` | Agent、Artifacts.Format、Catalog | 插件契约（工具/命令/钩子） |
| `CodeAlta.Plugin.Mcp` | Plugins.Abstractions | MCP 客户端，接桌面工具桥；`ModelContextProtocol.Core`、Tomlyn |

可选（按需再引，默认不引）：`CodeAlta.Plugin.Git`（Git 工具）、`CodeAlta.Acp`（对外提供 ACP）、
`CodeAlta.Orchestration`（子 agent 编排）。`CodeAlta.Hosting` **不引**：它会带入多 provider 工厂与 `~/.alta`
配置发现，与 §3.6 的 Provider 规则冲突。

**不复制**：`CodeAlta`（桌面）、`CodeAlta.Tui`、`CodeAlta.Cli`、`CodeAlta.CodeMode`、`CodeAlta.Browser`、
`CodeAlta.Sandbox`、`CodeAlta.Fleet*`、`CodeAlta.Server`、`CodeAlta.Node`、`CodeAlta.Artifacts*`、`CodeAlta.Plugin.Slides`、
`CodeAlta.Plugin.DesignSystem`、`CodeAlta.Plugin.Mobile`、`CodeAlta.Plugin.Pseudonymizer`、`CodeAlta.Plugin.Statistics`、
`CodeAlta.Plugins.Tui`、`frontend/`、`site/`（docs 除外：如需要用户指南再单独拷 Markdown）。

### 3.2 落地形态

```text
desktop/
  Coax.AgentHost/                 # 新独立进程（net11.0，AOT）
    Program.cs                    # stdio NDJSON 宿主：ready / turn / cancel / compact / shutdown
  third_party/codealta/src/       # 原样拷贝，保留 CodeAlta.* 工程名，便于对照上游
    CodeAlta.Core/
    CodeAlta.Agent/
    ...
  Coax.AgentProtocol/             # 两端共享的线上格式（替代旧 SuperagentWire）
```

- 复制时**保留原文件头与许可证**，新增 `THIRD-PARTY-NOTICES` 与 `third_party/codealta/LICENSE`（BSD-2-Clause 要求保留版权与许可文本）。
- 记录上游 commit SHA 于 `third_party/codealta/UPSTREAM.md`；后续同步按该 SHA 做 diff。
- `Coax.AgentHost` **不得**引用 `Coax.Desktop`；桌面与宿主只通过 stdio NDJSON + 桌面 MCP 服务（工具面）通信。

### 3.3 剪枝规则

1. 删除与 UI、终端渲染、Artifacts、Fleet、Sandbox、Code Mode 相关的类型与工程引用。
2. 删除多 provider 工厂：只保留 Anthropic 协议适配（其余 provider 工程不复制）。
3. 删除遥测 / OpenTelemetry / NuGet 自更新 / 版本检查。
4. 删除 CodeAlta 自己的 provider 发现与配置目录（`~/.alta`、`CodeAlta.Hosting` 的 provider 工厂）：Provider 配置
   **仍按现有规则直接读 `~/.grok` 与 `~/.dsh`**，规则见 §3.6；`~/.chatacp/agents.json` 只保存选中模型与推理强度。
5. 保留：agent 循环、工具调用、压缩阈值、prompt cache 断点、权限/审批回调、会话序列化。

### 3.4 依赖版本纪律

- 整个 `third_party/codealta` 与 `Coax.AgentHost` 共用**一份** `Directory.Packages.props`（或 Coax 现有中央包管理），
  禁止各工程自带 `Version=`。
- 剪枝后执行 `dotnet list desktop/Coax.AgentHost package --include-transitive`，同一 PackageId 只允许一个版本。
- **SkiaSharp 统一到 `3.119.4`**（D1 已定）：把复制进来的 `CodeAlta.Agent` 依赖降到 `3.119.4`，与 Avalonia 一致，
  全仓单一版本。试编译时重点看它用 Skia 做图片检查与缩放的代码是否调用 4.x 专有 API；若编译或运行失败，
  再退回进程隔离（宿主 `4.159.0` / 桌面 `3.119.4`）并在文档与提交说明中登记为唯一例外。

### 3.5 工具面与事件面

- 工具：宿主作为 MCP 客户端连接桌面现有 `Services/McpBridge.cs`（loopback + Bearer），工具来源保持
  `CoaxCommandRegistry.Describe()`（`coax_do` + 别名）与通用工具面；宿主不内置 shell / 文件编辑工具。
- 事件：宿主按行输出 `delta / thinking / tool.call / tool.result / usage / compaction / status / turn.end / error`，
  桌面投影到现有 `SessionRuntime` 行模型；字段与旧 `SuperagentWire` 的差异在 `Coax.AgentProtocol` 中一次性定义。
- 审批：权限请求走宿主 → 桌面 → 审批卡，语义沿用现有 `PERMISSION_REQUIRED`。

**验收**

1. `dotnet build desktop/Coax.AgentHost -c Release` 0 warning / 0 error；随后 AOT 发布通过并记录体积。
2. 单轮：mock 模型端点跑通「发送 → 工具调用 → 结果回流 → turn.end」，探针新增 `AH1/turn`。
3. 缓存：同一前缀连续两轮，usage 事件报告中 `cached input` 非零；探针新增 `AH2/cache`。
4. 压缩：构造超过阈值的历史，触发一次 compaction 事件并可恢复；探针新增 `AH3/compact`。
5. 依赖：`dotnet list package --include-transitive` 无重复版本，`packages.lock.json` 单一 `SkiaSharp` 版本（进程内）。
6. 进程：桌面退出 / 重载后宿主可重启，无残留进程；`AH4/lifecycle`。

### 3.6 模型与 Provider 来源（沿用 grok / dsh 规则）

新 agent 的 LLM Provider 不采用 CodeAlta 的 provider 配置体系，**继续按 Coax 现有规则直接读 Grok 与 dsh 的配置**；
解析实现从旧 `Services/Superagent` 迁入 `Coax.AgentProtocol`（纯逻辑、可单测），桌面调用后经握手把结果交给宿主，
宿主自身不读 `~/.grok` / `~/.dsh`，也不存在 `~/.alta` 路径。

**读取规则（与现实现一致，不得改动口径）**

| 来源 | 规则 |
|---|---|
| Grok | `%USERPROFILE%\.grok\config.toml` 的 `[model.<key>]`：必须同时有 `base_url` 且 `api_backend = "messages"`；只有内置字段的表计 `grok-builtin-override` 跳过 |
| dsh | `%USERPROFILE%\.dsh\settings.yaml` → `settings.yaml.imported` → 最新含 `llm-pi-ai:` 的 `settings.yaml.*`（取第一个能产出 provider 的）；`llm-pi-ai.providers.*` 中 `api = "anthropic-messages"`，展开 `models[]` |
| 凭据 | Grok：`api_key` → `env_key`（字符串或数组，首个非空环境变量）；dsh：`apiKey` → `.credentials.yaml` 的 `refs[apiKeyEnv]` → 同名环境变量 |
| 去重 | 键为 `<identityBaseUrl>\|<modelId>`，`identityBaseUrl` 去掉末尾 `/v1`；Grok 与 dsh 实际配置合并后本机为 25 条、`Source = "grok+dsh"` |
| 地址 | 模型对象的 `BaseUrl` 保留原路径；请求 URL 只在缺 `/v1` 时补，避免 `/v1/v1` |
| 诊断 | `Diagnostics` 记录读到的文件、两来源条目数、`DuplicateMerges` 与跳过原因；`Load` / `TryGet` / `Diagnostics` 均不抛异常 |
| 持久化 | 选中模型写 `agents.json` 的 `superagent.model`（Key 形式同上），推理强度写 `superagent.reasoningEffort`；Grok / dsh 配置只读不回写 |

**协议适配**

- 不引 `CodeAlta.Agent.Anthropic` 与 `Anthropic` SDK（AOT 下 IL2104/IL3053 + 反射序列化被禁，2026-12-15 探针结论）。
- 保留现有自实现 Messages 客户端（`AnthropicMessagesChatClient`：`POST {base}/v1/messages`、`x-api-key`、
  `anthropic-version`、手工 `JsonObject` 组包、`cache_control` 断点、`usage` 含 cache 字段），迁移到新宿主并实现
  `IChatClient` 供 `CodeAlta.Agent` 使用；其流式、重试与脱敏行为保持不变。
- `CodeAlta.Agent` 只依赖 `Microsoft.Extensions.AI.Abstractions`，不感知具体 provider。

**验收**

- `AH5/model-catalog`：在真实 `~/.grok` + `~/.dsh` 上跑解析，条目数、合并数、跳过原因与迁移前 `SuperagentModelCatalog` 基线一致（本机 25 条 / 全部 `grok+dsh`）。
- `AH6/aot-no-anthropic-sdk`：AOT 发布产物中不存在 `Anthropic.dll`，ILC 无 IL2104 / IL3053。

## 4. 任务 T3：清除旧版 SuperAgent（无回退）

### 4.1 删除清单

| 范围 | 内容 |
|---|---|
| 工程 | `desktop/Coax.SuperAgent/`（含 bin / obj）、`desktop/Coax.slnx` 条目 |
| 服务 | `desktop/Coax.Desktop/Services/Superagent/` 39 个文件中除模型层外的全部：`SuperagentWire`、`SuperagentIpcChatClient`、`SuperagentHostProcess`、`SuperagentCapabilityServer`、`SuperagentSession`、工具桥与压缩管线等 |
| **保留并迁移** | `SuperagentModel.cs`、`SuperagentModelCatalog.cs`、`SuperagentBaseUrl.cs`、`SuperagentPolicy.cs`（模型 / 推理强度部分）、`AnthropicMessagesChatClient.cs`：迁往 `Coax.AgentProtocol` 与新宿主（§3.6），路径变化、行为不变；Grok / dsh 读取规则是硬性保留项 |
| ViewModel / View | `MainWindowViewModel.Superagent*.cs`（4 个）、`Views/MainWindow.SuperagentProbe.cs` |
| 测试 | `desktop/Coax.Desktop.Tests/Superagent/` 29 个文件中除模型层外的全部，及引用其类型的共享测试辅助；保留 `SuperagentModelCatalogTests`、`AnthropicMessagesChatClientTests`、`AnthropicMessagesChatClientRetryTests`、`SuperagentPolicyTests` 并随源码迁移 |
| 命令 | `CoaxCommandRegistry` 中 superagent 相关命令（`superagent.reload` 等）与 `agents.json` 中 `superagent.*` 键的读写 |
| 脚本 | `build.ps1`、`run.ps1`、`desktop/build-aot-stage.ps1`、`build-aot.ps1`、`publish-aot.ps1`、`publish.ps1`（含 `-SkipSuperAgent`）、`run-aot.ps1`、`scripts/agent/probe.ps1`（`superagent` 场景与 `SA*` 断言）、`scripts/build/package-integrity.ps1` |
| 数据 | 旧 `~/.chatacp/superagent*` 会话文件：不删用户数据，只删除读写代码；首启不再创建 |

### 4.2 禁止事项

- 不保留 `SuperagentClientFactory.CreateIChatClient` 的进程内回退。
- 不保留「子进程版本过旧」的能力协商分支。
- 不保留旧 wire 的兼容解析、旧压缩管线、旧 `superagent.enabled` 语义。
- 不保留旧探针场景作为跳过项；断言随代码一起删除。

**验收**

1. `rg -i superagent desktop scripts` 仅命中 `third_party` 之外的历史文档与迁移说明，代码零命中。
2. `dotnet build desktop/Coax.slnx` 0 error；`dotnet test desktop/Coax.Desktop.Tests` 全绿（基线 3 个既有失败除外，需先确认）。
3. `probe.ps1 shot superagent` 场景已不存在；`probe.ps1 -List` 不含 `SA*`。
4. 全仓无 `SkipSuperAgent`、`COAX_SUPERAGENT_EXE`、`superagent.reload`。
5. 桌面 mock 启动与真实 AOT 启动各一次，无「子进程缺失 / 版本过旧」提示。

## 5. 顺序与依赖

```text
T1.1 安装 SDK ── T1.2 改 TFM ── T1.3 AOT 基线
                                   │
                                   └─ T2.1 拷贝模块 ─ T2.2 剪枝 ─ T2.3 依赖统一 ─ T2.4 宿主协议
                                                                          │
                                                                          └─ T3 删除旧内核（一次性、最后做）
```

T3 放在 T2 验收通过之后，避免删除后无法对照行为；T3 完成后跑一次全量探针收口。

## 6. 待决事项

| 编号 | 事项 | 建议 |
|---|---|---|
| D1 | SkiaSharp 版本策略 | **已定（2026-12-30）**：把 `CodeAlta.Agent` 的 SkiaSharp 降到 `3.119.4` 试编译，目标是全仓单一版本；本轮只更新文档，试编译未执行。若降级后编译或运行失败，再退回「桌面 3.119.4 / 宿主 4.159.0」的进程隔离方案并记录为例外 |
| D2 | 是否引入 `CodeAlta.Hosting`（多 provider + 遥测） | 不引入；只保留 Anthropic，减少依赖面 |
| D3 | 会话存储位置 | 沿用 `~/.chatacp/` 下新目录，不复用旧 `superagent` 文件 |
| D4 | 命令面映射范围 | 先映射 `/compact`、`/status`、会话类 3–5 条，其余按需 |
| D5 | Provider 配置来源 | **已定（2026-12-30）**：只用 Grok 与 dsh 的配置（规则见 §3.6），不引入 `~/.alta`；`agents.json` 仅保存选中模型与推理强度 |

## 7. 风险

- .NET 11 AOT 对 `Microsoft.Extensions.AI.Abstractions`、`Anthropic`、`Microsoft.Data.Sqlite`、SkiaSharp 的裁剪兼容性未知，T1/T2 各留一次失败排查时间盒。
- CodeAlta 上游按自身节奏演进（`net11.0`、包版本），拷贝后与上游 diff 会持续变大；`UPSTREAM.md` 需记录同步策略。
- 剪枝删错类型会导致工具、审批或压缩链路缺失，验收以「真实一轮回合 + 探针」为准，不以编译通过为准。
- 旧内核删除后没有回退路径，T3 前必须完成 T2 的全部验收。

## 7.1 实施记录（2026-12-30）

| 项 | 结果 |
|---|---|
| .NET 11 | SDK 11.0.101 装在 `%LOCALAPPDATA%\Microsoft\dotnet`；`global.json` 锁 `11.0.101 / latestPatch` |
| TFM | `desktop/Directory.Build.props`、`Coax.MailService.csproj`、`build.ps1` / `run.ps1` / `probe.ps1` / `package-integrity.ps1` 的 `net10.0` 全部改 `net11.0` |
| 编译 | `dotnet build desktop/Coax.slnx -c Release`：8 工程 0 warning / 0 error |
| 入口修复 | .NET 11 的 `async Task<int> Main` 在 NativeAOT 下引用不存在的 `AsyncHelpers.HandleAsyncEntryPoint`；`Coax.SuperAgent`、`Coax.MailService`、`Coax.MockAgent` 改为同步 `Main` 包 `MainAsync` |
| CodeAlta 源码 | 稀疏克隆上游 commit `e00ec753`（2026-12-30），只留 `Core` / `Agent` / `Artifacts.Format` / `Catalog` / `Plugins.Abstractions` / `Plugin.Mcp`，删掉其余 84 个目录 |
| 剪枝第二批（同日） | 进一步只保留 `Core` + `Agent`（272 文件，约 5.5 万行 C#）；`Artifacts.Format` / `Catalog`（470 文件、65.8k 行、含 webp/woff2 资源）/ `Plugins.Abstractions` / `Plugin.Mcp` 暂不落库，需要时按 commit `e00ec753` 重新取回。全仓 Changes 由 897 降到 324 |
| Agent 内剩余大头 | `Data/models_dev_db.json`（7.2 MB 模型元数据快照）：**已替换为 `{}`**（7,541,538 → 3 字节）。依据：`CreateNormalized(null)` 与 `AgentModelMetadataEnricher` 对未命中均有兜底，压缩层有 `DefaultAssumedInputContextLimit = 128_000`；本机 grok/dsh 的模型 id 全是 bridge 别名（`CLAUDE_5`、`CLAUDE-MYFLICKER-*`），本来也匹配不到 models.dev 条目。副作用：上下文上限、价格、推理档位元数据不再从快照富化。`ModelCatalog/` 代码待接上循环后按引用情况再剪 |
| SkiaSharp | vendored `Directory.Packages.props` 降为 `3.119.4`；仅 2 处 4.x API（`DrawBitmap(..., SKSamplingOptions)`）改为 `paint: null`，`dotnet build CodeAlta.Plugins.Abstractions` 0 warning / 0 error |
| 新工程 | `desktop/Coax.AgentProtocol`（NDJSON 事件 + `JsonSerializerContext`）、`desktop/Coax.AgentHost`（stdio 循环）已入 `Coax.slnx` |
| 协议自测 | `ready` / `pong` / `turn→error(not-implemented)` 三类行输出正确；宿主经用户级 `dotnet` 运行 |
| AOT（全量） | `publish-aot.ps1 -OutputDir artifacts\t1-aot -MaxSizeMB 160`：`SIZE 101.0 MiB FILES 16 PDB 0 LIMIT 160`；SuperAgent selftest 在 AOT 产物上全部 PASS（wire / e2e / usage） |
| AOT 告警（已修） | 桌面 ILC 曾报 `Failed to load assembly 'Microsoft.Extensions.DependencyInjection.Abstractions'`；把 `Microsoft.Extensions.DependencyInjection` 从 8.0.1 升到 11.0.0 后消失 |
| AOT 告警（遗留） | `Coax.Spike` 仍是 top-level `await`，ILC 报 `AsyncHelpers.HandleAsyncEntryPoint`（`will always throw`）；Spike 为开发工具，发布用 `-SkipSpike`，待后续改同步入口 |
| AOT 告警（上游） | Avalonia 12.1.4 的 `MicroCom...CreateTargetForHwnd` 两条 `UnmanagedCallersOnly` 告警，属三方代码 |

## 8. 参考

- 选型与证据：`C:\Users\Administrator\.grok\memory-v2\workspaces\coax-0ba23b7e\topics\coax-superagent-opensource-candidates-2026-12-30.md`
- 旧内核实现：`done/` 下 Super agent 相关文档（宿主化、独立进程、对标 Grok Build）
- CodeAlta：<https://github.com/CodeAlta/CodeAlta>（BSD-2-Clause）
