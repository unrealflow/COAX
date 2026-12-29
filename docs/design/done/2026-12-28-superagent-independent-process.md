# Super Agent 独立进程：模型层拆分、懒启动与免重启重载（2026-12-28）

范围：把 Super Agent 的模型层（Messages 协议实现与请求 / 响应解析）从 `Coax.Desktop` 进程内搬到独立可执行
`desktop/Coax.SuperAgent`，COAX 默认不拉起它，首次点击 Super 入口才启动；替换二进制后执行
`superagent.reload` 即可在 COAX 不重启的前提下生效。会话循环、工具面、记忆、TODO 与自动化监视仍在桌面进程，
因此重载不丢会话历史。

## 1. 为什么边界落在 `IChatClient`

Super Agent 的耦合点有两类：

| 依赖 | 归属 | 原因 |
|---|---|---|
| `ISuperagentToolHost`（15 个方法） | 必须留在 `Coax.Desktop` | 工具要驱动真实工作区会话（`SessionController.CreateAsync` / `SendHostAsync`）、认领 TODO、写 Automation，全部是桌面进程能力 |
| `SessionRuntime`（行模型 / 用量 / 忙碌态） | 必须留在 `Coax.Desktop` | 会话流由 ViewModel 渲染；把行投影搬出去等于重写 `SuperagentSession`（约 88 KB） |
| `AnthropicMessagesChatClient`（约 76 KB） | 可独立 | 只依赖 `SuperagentModel` / `SuperagentConversationContext` / `SuperagentBaseUrl`，不引用 Avalonia 或 ViewModel |

因此本批把**模型请求 → 响应解析**这一段整体搬到子进程，边界就是 `Microsoft.Extensions.AI.IChatClient`：
`FunctionInvokingChatClient` 仍包在桌面侧（工具调用 / 结果在桌面执行），子进程只负责「发请求、把 SSE 解析成
`ChatResponseUpdate`」。这也是唯一一处「换二进制后行为可变」的代码，重载才有真实意义。

## 2. 工程结构

```
desktop/Coax.SuperAgent/           独立 exe（net10.0，纳入 Coax.slnx；不引用 Coax.Desktop 程序集）
  Program.cs                       stdio NDJSON 协议宿主：ready 握手 / chat.stream / chat.complete / cancel / shutdown
  SelfTest.cs                      --selftest：协议往返 + Messages 客户端端到端（本地假 HTTP，不触网）
  Coax.SuperAgent.csproj           按源码链接共享文件（见下），只引 Microsoft.Extensions.AI 11.0.1

desktop/Coax.Desktop/Services/Superagent/
  SuperagentWire.cs                线上格式（两端同源编译，协议只有一处定义）
  SuperagentHostProcess.cs         定位 / 拉起 / 握手 / 重载 / 收尾 / 故障分类
  SuperagentIpcChatClient.cs       IChatClient 的进程外实现
  SuperagentBaseUrl.cs             端点规范化（目录与客户端共用）
```

**独立编译口径**：新工程不引用 `Coax.Desktop.csproj`，只通过 `<Compile Include>` 链接 7 个源文件
（`AnthropicMessagesChatClient` / `SuperagentModel` / `SuperagentConversationContext` / `SuperagentWire` /
`SuperagentBaseUrl` / `SuperagentCacheTrace` / `AtomicFile`）。两端各编一份，源码唯一。

## 3. 协议（协议版本 1）

stdio 上的 NDJSON，stdout 只写协议帧，诊断写 stderr（客户端日志另以 `ev:"log"` 帧回传，归到发起请求的 id）。

握手（子进程启动后第一帧）：

```json
{"coax":"ready","protocol":1,"version":"1.0.0.0","build":"<MVID>","pid":1234,
 "capabilities":["chat.stream","chat.complete","thinking","images","usage","prompt-cache"]}
```

`build` 是程序集 MVID：每次重编都变，是「换二进制后重载生效」的可核对证据。协议版本不一致时桌面侧拒绝连接
（`ProtocolMismatch`），不静默降级。

请求（桌面 → 子进程）：

```json
{"id":"<uuid>","op":"chat.stream","model":{...},"messages":[...],"options":{...},"identity":{...}}
{"id":"<uuid>","op":"chat.complete", ...同上 }
{"id":"<目标 id>","op":"cancel"}
{"id":"<uuid>","op":"shutdown"}
```

响应帧：

```json
{"id":"<uuid>","ev":"update","u":{"role":"assistant","contents":[{"k":"thinking","text":"..."}],"finish":null}}
{"id":"<uuid>","ev":"done","response":{"messages":[...],"finish":"tool_calls","usage":{...}}}
{"id":"<uuid>","ev":"error","kind":"HttpRequestException","message":"..."}
{"id":"<uuid>","ev":"cancelled"}
{"id":"<uuid>","ev":"log","message":"..."}
```

内容块 `k` 取值：`text` / `thinking` / `image`（base64 + media_type）/ `uri` / `call` / `result` / `usage`。
工具结果保留 `json` / `text` / `image` / `parts` 四种载荷，`read_file` 读到的图片（`DataContent`）因此不丢。
工具描述以 `{name, description, schema}` 传输，子进程用 `AIFunctionFactory.CreateDeclaration` 还原——子进程
不执行工具，只需要把 schema 交给模型。

## 4. 生命周期

| 阶段 | 行为 | 失败处理 |
|---|---|---|
| 应用启动 | 不创建 Super 运行时、不拉子进程 | — |
| 首次点击 Super | `EnsureSuperRuntime()` → 装配会话 → `PrewarmSuperagentRuntime()` 拉起并握手 | 只写运行日志；发送时会再试 |
| 首次发送 | 若尚未启动则 `EnsureAsync()` 补齐 | 抛 `InvalidOperationException("Super agent 独立进程…")`，回合失败可见 |
| 重载 | `ReloadAsync()`：先拉起新进程 + 握手，成功后替换并结束旧进程 | 旧进程继续服务，返回 `SUPERAGENT_RELOAD_FAILED` 并写入会话流 |
| 重载时有回合在跑 | 旧进程被结束，在途请求收到 `HostExited`，该回合以可见错误结束 | 会话历史、TODO 绑定与派发队列不受影响；重新发送即可 |
| 退出 | `AppShutdownHooks.ShutdownHostTransport` 收掉；子进程另有父进程守望与闲置自停兜底 | — |

`superagent.enabled` 语义改为「允许懒启动」：默认 `true` 表示允许，`false` 时点击入口只记录一条
`Super agent 未启用`，不创建运行时；启动路径不再调用任何装配函数（原 `StartSuperagentIfEnabled()` 已删除）。

## 5. 与工作区 Grok Agent 的逻辑对应

| Grok agent（工作区） | Super agent（本批） |
|---|---|
| `GrokLocation` 按应用目录 / 开发产物 bin 定位 exe，支持环境变量覆盖 | `SuperagentHostProcess.ResolveExePathFrom`：`COAX_SUPERAGENT_EXE` → 应用目录 → `desktop/Coax.SuperAgent/bin/<cfg>/<tfm>` |
| `Coax.AcpHost` 由桌面拉起，携带父进程 id | `--parent-pid <pid>`，子进程 2 s 轮询父进程，退出即自停 |
| stdio 行协议 + 显式握手 | stdio NDJSON + `ready` 握手（版本 / build / 能力） |
| 版本探测与失败分类（确定性 / 瞬时） | `SuperagentHostException.Kind`：`ExeMissing` / `StartFailed` / `HandshakeFailed` / `ProtocolMismatch` |
| 缺失时回退同进程 stdio 并告警 | 缺 `Coax.SuperAgent.exe` 时会话不可用并显示原因（2026-12-29 起不设进程内回退） |
| leader 复用 / 管道（多会话承载） | 单进程多请求并发（按 `id` 分发），未引入命名管道：单桌面只服务一个 Super 会话，stdio 足够 |

## 6. 发布链路

`desktop/publish.ps1` 新增 `Coax.SuperAgent` 发布并合并进主包根目录（与 `Coax.AcpHost` 同一形态），
`artifacts/win-x64/Coax.Desktop.exe` 旁边的 `Coax.SuperAgent.exe` 直接被解析到。该 exe 是必需件：
`publish.ps1` / `publish-aot.ps1` 找不到 exe 即失败退出，`run.ps1` / `run-aot.ps1` 也不接受缺它的包。
`build.ps1` 的指纹覆盖 `desktop/` 全部源文件，新增工程自动参与增量判断。

## 7. 验收与证据

| 项 | 命令 / 证据 | 结果 |
|---|---|---|
| 独立编译 | `dotnet build desktop/Coax.SuperAgent/Coax.SuperAgent.csproj -c Release` | 0 warning / 0 error |
| 独立发布 | `dotnet publish … -r win-x64 --self-contained true -o artifacts/superagent-publish` | 成功，输出 `Coax.SuperAgent.exe` |
| 协议 + 客户端自检 | `Coax.SuperAgent.exe --selftest` | 16/16 PASS（编译期不触网：假 HTTP 处理器回放 SSE / JSON） |
| 全量构建 | `build.ps1`（stage 发布，含子进程合并） | 通过：`SUPERAGENT-MERGE added=4`，stage 125.5 MiB / 271 文件 / 0 PDB |
| 启动不拉起 | 探针 `SA2/lazy`：进入 Super 前 `SuperagentHostProcess.Current is null` | PASS |
| 首次点击启动 | `artifacts/win-x64` 实测：点击 Super 后出现 `Coax.SuperAgent` 进程 | 已观察到（pid 151140） |
| 免重启重载 | 探针 `SA8/reload`：两次重载 pid 变化、build / capabilities 返回、user+assistant 行数不变、会话流出现 `runtime reloaded` | `probe.ps1 shot superagent -Full` 25/25 PASS（含 SA2/lazy、SA8/reload） |
| 单测 | `dotnet test --filter FullyQualifiedName~Superagent` | 256/256 通过 |
| 换二进制可见 | 三份构建的 `--version`：dev `f34a05…` / 包内 `7be36b…` / 自包含发布 `1bbe2f…` | build id 随二进制变化，重载返回值即新二进制身份 |

## 8. 本批边界（未做）

- 会话循环、工具面、记忆 / TODO 监视仍在桌面进程：它们依赖 `SessionRuntime` 与真实工作区会话，
  整体搬出去需要重写 `SuperagentSession`（约 88 KB）并设计行投影协议，本批未做。
- 子进程按请求新建客户端，`AnthropicMessagesChatClient` 的跨请求诊断（`公共前缀` / `工具变化`）在子进程内
  从零开始；请求体里的 `cache_control` 断点不依赖该状态，缓存命中行为不变。
- AOT 发布子进程未在本批取证（项目继承 `Directory.Build.props` 的 AOT 参数，`-p:PublishAot=true` 可用）。
- 重载入口目前是命令 `superagent.reload`（`CoaxCommandRegistry`，免费域，Super 自身可用 `coax_do` 触发），
  未加独立按钮；会话流会写一条 `Super agent runtime reloaded · build <id>` 系统行作为可见反馈。

## 9. 2026-12-29 修订：取消进程内回退

- 用户决定：Super agent 必须走独立进程，彻底移除桌面进程内的模型客户端。
- `desktop/Coax.Desktop/Services/Superagent/AnthropicMessagesChatClient.cs` 迁入
  `desktop/Coax.SuperAgent/`，桌面程序集不再编译该文件；`SuperagentClientFactory` 只返回
  `SuperagentIpcChatClient`，独立进程不可用时抛 `SuperagentHostException(ExeMissing)`，不返回任何进程内实现。
- 会话（`SuperagentSession`）新增 `HostMissing` / `HostError`：缺 exe 时 `Available=false`，
  发送追加系统行「Super agent 必须通过独立进程运行…」，输入栏占位与页头状态显示
  `Coax.SuperAgent.exe missing`；首次进 Super 表面记一次日志 + toast。
- 脚本取消全部 `-SkipSuperAgent` 开关：`publish.ps1`、`publish-aot.ps1`、`build-aot.ps1`、
  `build-aot-stage.ps1` 不再提供「不带子进程」的发布形态。
- 单测的协议客户端改为直接编译 `Coax.SuperAgent` 源码（`Coax.Desktop.Tests.csproj` 链接该文件）；
  新增「缺进程时会话不可用并解释原因」用例。
- 重载成功后调用 `SuperagentSession.RefreshModel()` 并按新可用性刷新页头 / 占位 / 发送键：
  缺 exe 时把二进制放回应用目录，点页头 `Restart agent` 即可恢复发送，无需重启应用或切换模型
  （`RefreshModel` 保留回合历史，下一轮重新播种模型上下文）。
