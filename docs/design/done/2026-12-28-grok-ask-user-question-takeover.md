# Grok 原生 ask_user_question 接管（2026-12-28）

## 1. 结论

COAX 之前只登记了 `x.ai/ask_user_question` 常量，反向请求落进 vendor 兜底软 ack `{}`：grok 按
`AskUserQuestionExtResponse` 反序列化时报 `missing field outcome`，工具直接失败。本轮按 ChatACP
`grokAskUser.ts` 完整接管：两种 wire 形态都解析、复用会话流提问卡作答、回强类型 outcome、10 分钟超时。

## 2. 落点

| 位置 | 改动 |
|---|---|
| `Coax.Acp/Grok/GrokSessionState.cs` | 新增 `AskUserQuestionHandler`；`x.ai/ask_user_question` 与网关包裹 `_x.ai/ask_user_question` 两个 case 走 `RunInteractionAsync`（沿用 `interaction_resolved` 接管）；未接线回 `{outcome:"cancelled"}` |
| `Coax.Acp/GrokSession.cs` | handler 代理属性 |
| `Services/GrokAskUserQuestions.cs`（新） | 参数解析（网关包裹 / 平铺）、问题 → elicitation `requestedSchema`、卡片结果 → `AskUserQuestionExtResponse` |
| `ViewModels/MainWindowViewModel.Session.cs` | `RequestAskUserQuestionAsync` 接线；`RequestElicitationAsync` 增可选超时，超时把卡片标 `Timed out` 并回 `cancel`；`COAX_ASK_TIMEOUT_MS` 供测试 / 取证缩短 |
| `ViewModels/MainWindowViewModel.Agent.cs` | `Hook` 里接线与解绑 |
| `ViewModels/Rows.cs`、`App.axaml` | 提问卡补第三键 **Cancel**（ChatACP 提交 / 拒绝 / 取消三键）；Reject 恢复普通按钮样式 |
| `Coax.MockAgent`、`scripts/agent/probe.ps1` | `GROK_MOCK_ASK_USER=1` 时依次投递两种形态；新增 `ask-user` 探针场景 |

## 3. 与 ChatACP 的体验对照

| 维度 | ChatACP | COAX |
|---|---|---|
| 卡片面 | 侧栏 elicitation 卡（表单追问） | 会话流提问卡（Form follow-up），字段渲染复用 MCP ask_user 同一套 |
| 单题文案 | `message` = 问题正文 | 同口径（字段标题同为问题正文） |
| 多题文案 | `请回答以下 N 个问题`（grok 路径不带必填提示） | `Answer the following N questions`（界面文案英文） |
| 选项 | 平铺行：label + description 两行、圆形选中标记 | 同形（`elicOption` 两行 + `elicMarker`） |
| 多选 | checkbox 组 | 同形（`elicCheck`） |
| 自由文本 | `自定义…` 行 + 输入框；答案回 `["Other"]` + notes | `Custom / Other` 选项 + 输入框；同回包口径（多选该行也会进数组，COAX 既有超集） |
| 分页 / 进度 | 题号点 + `第 x / N 题 · 已答 M` | 同形（Question x / N · M answered） |
| 动作 | 提交 / 拒绝 / 取消 | 同三键（Submit / Reject / Cancel） |
| 超时 | 10 min 后 cancel | 同 10 min（`COAX_ASK_TIMEOUT_MS` 可覆盖），卡片标 `Timed out` |
| 回包 | accepted（answers 键=问题正文、preview → annotations、自由文本 Other+notes）；plan Skip → skip_interview + partial_answers；其余 cancelled | 同口径；空答案按 cancelled 收尾 |
| 无 handler | cancelled | cancelled（不再软 ack 空对象） |

## 4. 验证

- `build.ps1 -Dev -Fast` 与探针产物构建：0 warning / 0 error。
- 新增单测：`GrokAskUserQuestionTests` 8 例（两形态解析、字段映射、重复问题、label/preview、自由文本、空答案、plan Skip、默认拒绝/取消）；
  `AskUserQuestionTakeoverTests` 4 例（网关包裹 accepted、平铺 accepted、80 ms 超时 cancelled + Timed out、无 handler cancelled）；
  `ElicitationCardTests` 增 Cancel 例。合计 17/17；ask 相关回归 47/47。
- `pwsh -File scripts/agent/probe.ps1 shot ask-user -Full`：**7/7 通过**，mock 正文回显
  `ask_wrapped=accepted/UI; ask_flat=accepted/Core`，无 `missing field outcome`；截图
  `artifacts/probe/last/80a-ask-wrapped.png`、`80b-ask-flat.png`、`80c-ask-done.png`。

## 5. 未验证 / 限制

- 真实 grok 会话未触发一次原生提问（需要模型决定调用该工具）：协议两侧都是替身（mock 走真实 ACP 反向请求通道），
  字段漂移留给真机对照。
- ACP `elicitation/create` 与 exit_plan_mode 仍未接正式超时（本轮的 10 min 只挂在原生提问卡上，对应审计 A4 的提问半边）。
- 多选字段的 `Custom / Other` 行是 COAX 既有扩展；ChatACP 多选只渲染选项。回包按标签数组直传，与 grok 语义兼容。
