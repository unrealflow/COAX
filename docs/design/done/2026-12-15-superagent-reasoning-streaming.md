# Super agent 思考流式到达与历史回放（2026-12-15）

## 现象与根因

- 现象：Super agent 全局会话里，思考（reasoning / thinking）与正文在回合结束后一次性出现，生成过程中没有增量。
- 渲染层已经支持增量：`SuperagentSession.SendAsync` 走 `_agent.RunStreamingAsync`，对每条 `TextReasoningContent` 调
  `ThoughtRow.AppendStreaming` + `FlushStreaming`，与普通工作区会话共用 `ThoughtRow` / `DisplayRows`。
- 真正断点在传输层：`AnthropicMessagesChatClient.GetStreamingResponseAsync` 只是调用非流式 `GetResponseAsync`，
  把完整 `ChatResponse` 折成一个 `ChatResponseUpdate`，请求体也没有 `stream: true`。
  MAF 只能在整段 HTTP 响应收完后拿到 thinking / text / tool_use，于是全部内容在回合收尾时同时落地。
- 普通工作区会话对照：Grok ACP 的 `agent_thought_chunk` 每来一条事件就 `AppendThought`，Coax 自身不做缓冲。
  Super 会话缺的正是「每个 SSE 分片立即交付」这一层；渲染与折叠逻辑两边一致。

## 改动

### `Services/Superagent/AnthropicMessagesChatClient.cs`

- 请求带 `stream: true`、`Accept: text/event-stream`，响应用 `HttpCompletionOption.ResponseHeadersRead`，边收边解析。
- 解析 Anthropic SSE：`message_start` / `content_block_start` / `thinking_delta` / `text_delta` / `input_json_delta` /
  `content_block_stop` / `message_delta` / `message_stop` / `error` / `ping`。
- `thinking_delta` 立即 yield `TextReasoningContent`，`text_delta` 立即 yield `TextContent`；
  工具调用只在 `content_block_stop` 用累积的 `partial_json` 拼出 `FunctionCallContent` 后 yield，
  thinking → tool_use → text 的到达顺序与模型输出一致。
- usage 合并 `message_start` 的输入 / 缓存字段与 `message_delta` 的最终输出，一次调用只发一份 `UsageContent`，
  避免 `CaptureUsage` 重复计次；`api_duration_ms` 取流全程耗时。
- 网关忽略 `stream` 直接回 `application/json` 时回退到完整解析并吐一个 update；SSE 为空则抛出可读异常，
  由会话落到 `ErrorRow`，不静默显示空白。
- `thinking_delta` 同时接受 `thinking` / `text` / `reasoning` 字段，兼容常见网关改名。

### `Services/Superagent/SuperagentSession.cs`

- 思考分片改为接受任意非空分片（纯空白分片仅在已有行时追加），首个非空分片建 `ThoughtRow`，
  后续 `AppendStreaming` + `FlushStreaming`，增量直接可见。
- 回合内按真实到达顺序收集 `SuperagentSegment`：thought / assistant / tool；
  工具结果回填段文本与失败态，正文遇到工具调用另起一段（沿用既有行切分规则）。
- 每个可见分片落行后回调 `OnSuperStreamed` → `RequestFollow()`：Super 与普通会话共用同一份「跟随到底」节流，
  用户上翻进入浏览态时不会拽回。

### `Services/Superagent/SuperagentStore.cs`

- `SuperagentTurn` 新增可选 `Segments`，schema 升到 v2；每段持久化 `kind` / `text` / `name` / `failed`。
- 刷新恢复按 segments 顺序重建：UserRow → ThoughtRow（历史默认折叠）→ ToolRow → AssistantRow；
  旧 v1 档案没有 segments 时仍按 `[user][tools][reply]` 兜底。
- `TrimTurns` 对 segments 计入行数与字符预算，避免思考段绕过内存上限。

## 验收证据

- 编译：`pwsh -File build.ps1 -Dev -Fast -NoKill -OutDir artifacts/preflight/bin` → 0 warning / 0 error。
- 单测：`dotnet test desktop/Coax.Desktop.Tests/Coax.Desktop.Tests.csproj --filter FullyQualifiedName~Superagent`
  → 146 passed / 0 failed。
- 新增 / 替换的用例：
  - `AnthropicMessagesChatClientTests.Streaming_Emits_Reasoning_And_Text_Deltas_As_They_Arrive`：
    替身端点分段写出 SSE 并在第二段注入 180 ms 停顿；断言两段思考与最终 update 的到达间隔 ≥ 120 ms，
    证明分片在流未结束时交付；同时核对请求 `stream=true`、`Accept` 头、usage 与 finish reason。
  - `Streaming_Assembles_Tool_Use_From_Input_Json_Deltas`：`partial_json` 跨片拼装。
  - `Streaming_Error_Event_Throws_And_Redacts` / `Streaming_Empty_Stream_Fails_With_Visible_Error` /
    `Streaming_Falls_Back_To_Json_When_Endpoint_Ignores_Stream`。
  - `SuperagentSessionTests.Reasoning_Streams_Before_The_Turn_Ends`：回合仍 `Busy=true` 时 `ThoughtRow.Text` 已是
    「先看」，结束后补全为「先看 a.txt」。
  - `SuperagentSessionTests.Restores_Ordered_Segments_Including_Thought`：刷新回放顺序
    `user / thought / tool / thought / assistant`，正文不重复。
  - `SuperagentStoreTests.Segments_Round_Trip_In_Arrival_Order`：segments 落盘与读回。
- 真实宿主：`pwsh -File scripts/agent/probe.ps1 shot superagent -Full -Dir artifacts/probe-superagent`
  → `total=18 pass=18 fail=0`；报告 `artifacts/probe-superagent/90-superagent.probe.txt` 中
  `[SA4/thought-stream].assert.thought-stream pass thoughtWhileBusy=True thoughtRow=True`，
  `[SA4/send]` 仍 pass。

## 与普通工作区会话的差异

| 环节 | 普通会话 | Super 会话（修复后） |
|---|---|---|
| 传输 | Grok ACP `agent_thought_chunk` 事件 | Anthropic Messages SSE `thinking_delta` |
| 消费 | `MainWindowViewModel.ApplyCore` → `AppendThought` | `SuperagentSession.SendAsync` → `ThoughtRow.AppendStreaming` |
| 行模型 | `Rows` / `DisplayRows` / `ThoughtRow` | 同一套 |
| 历史 | Grok 历史档案 | `%LOCALAPPDATA%\Coax\superagent\session.json`（segments） |

## 残余与未验证

- 本会话用本地流式替身覆盖 SSE 解析与增量到达，没有对真实第三方端点跑 token；真实网关的 SSE 帧格式若有额外包装，
  需要按实际响应补字段映射。
- Anthropic thinking 的 `signature` 仍未持久化，工具续轮沿用旧行为；与本项无关。
- 历史思考刷新后默认折叠（`ThoughtRow.MarkDone()`），与普通会话历史回放一致；展开可读全文。
