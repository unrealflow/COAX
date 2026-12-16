# Chat 输入栏 REASONING EFFORT 取值域改由 ACP 会话配置项驱动

> 状态：已完成（2026-12-15）

## 1. 现象与根因

`session/new` 已经返回完整配置项，真实抓包里 `reasoning_effort` 就在其中：

```json
{"id":"reasoning_effort","name":"Reasoning Effort","category":"thought_level","type":"select",
 "currentValue":"high",
 "options":[{"value":"minimal","name":"Minimal"},{"value":"low","name":"Low"},
            {"value":"medium","name":"Medium"},{"value":"high","name":"High"},
            {"value":"xhigh","name":"X-High"}]}
```

来源：`docs/evidence/2026-10-14-grok-acp-spike/spike-wire.ndjson` 第 18 条（`session/new` 结果）。

旧实现的取值域只读模型元数据 `_meta.reasoningEfforts`。同一份抓包里，grok 自营模型
（`grok-4.7` / `4.6` / `4.5`）带这个字段，而桥接 / 自带 key 的模型
（`myflickerbridge-*`、`GLM-5-3-Flash`、`deepseek-v4-1-flash` 等，当前会话常常正是这些）
`reasoningEfforts` 为空。于是 `HasReasoningEffort=false`，composer 上 REASONING EFFORT 整组被隐藏
——用户看到的就是「只有 MODEL，没有 REASONING EFFORT」。

ChatACP 的同类控件走 ACP `configOptions`（`webview-ui/src/components/SessionPickers.tsx`：
`configOptions` 过滤掉 `model` / `mode` 后按 `configPriority` 排序，`select` 用 `options[].name || value`，
改动发 `onSelectConfig(id, value)`）。本次把主输入卡的取值域切到同源，模型元数据只做兜底。

## 2. 落点

| 文件 | 改动 |
|---|---|
| `desktop/Coax.Desktop/ViewModels/Composer/ComposerViewModel.cs` | `SyncModelMeta` 先读 `session.ConfigOptions` 里的 `reasoning_effort`（兼容旧 ACP 的 `thought_level` 分类 / id）；新增 `_effortOptionId` 与 `_effortIds`（标签 → ACP 取值 id）；`ApplyReasoningEffortAsync` 按映射下发；`ClearModels` 一并清映射 |
| `desktop/Coax.Acp/GrokSession.cs` | `SetConfigOptionAsync` 把响应里的 `configOptions` 落进 `ConfigOptions` 并广播 `SessionConfigChanged`（响应本来就是完整列表） |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Agent.cs` | `Hook` 订阅 `SessionConfigChanged`：活动会话的配置项漂移（其它端改动 / 切换后落定）时重同步下拉 |

下拉本身的控件、标签、间距、折叠（`ComposerCompact` / `ComposerModelInline` / `ComposerEffortInline`
与「更多配置」抽屉）沿用既有实现，未改 XAML。

取值链路（三条都走真实请求）：

1. 切换：`session/set_config_option {sessionId, configId:"reasoning_effort", value:{value:"<id>"}}`；
2. 新会话拉起：`Composer.EffortId` 进 `GrokSessionOptions.ReasoningEffort`，grok 预设拼 `--reasoning-effort <id>`；
3. leader 通道：会话创建 / 载入后补发一次 `set_config_option(reasoning_effort)`（`GrokSession.ApplyLeaderSessionOptionsAsync`）。

## 3. 验证

- `pwsh -File build.ps1 -Dev -Fast`：0 warning / 0 error。
- `dotnet test desktop\Coax.Desktop.Tests --filter FullyQualifiedName~ComposerViewModelTests`：11 通过。
- mock 全量快探针（`Coax.Desktop.exe --mock --cwd D:\SDK\COAX --autorun ... --shot artifacts\probe\effort-2026-12-15 --shot-quiet`）：
  - `00-main.tree.txt`：`Grid#ComposerPickers [62,0 168x28]` 内 `ComboBox#ComposerModelSelect [0,0 76x28]` +
    `ComboBox#ComposerEffortSelect [0,0 52x28]`，`Button#ComposerConfigMore` 为 `hidden`（两组都内联，没有折进抽屉）；
  - `00-main.style.txt`：MODEL `sel=Grok 4.7 items=3`、REASONING EFFORT `sel=high items=5`；
    标签值是小写 `high`，说明取值域来自配置项（配置项在 mock 里只给了 value、没给 name），不是模型元数据；
  - `00-main.png`：输入栏底部从左到右 = 附件 / 图片 / `Grok 4.7` / `high` / 用量环 / 停止 / 发送。
- 窗口 1440×900、右栏打开时中栏 400、输入卡 360：两个下拉仍同排且右缘未越过工具条
  （`ComposerPickers` 右缘 230，右簇从 260 起），`ClipToBounds` 没有吃掉任何一半。

## 4. 未验证

- 没有在真实 agent 会话里点选下拉（会改动用户正在用的会话配置），所以「点击 → set_config_option 报文」
  只核对了代码路径与该方法的既有实测（`set_config_option` 的报文形状见上引抓包），未做本轮真机抓包。
- Super agent 表面的推理强度仍按原设计隐藏（命令面未定义），本次未扩展。
- Worker 卡片的 THINKING 下拉仍只读模型元数据，存在同样的空取值域问题，作为后续项记入 BACKLOG。
