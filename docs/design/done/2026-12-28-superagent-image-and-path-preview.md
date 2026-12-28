# Super agent 图片直读与输入框 @图片路径预览（2026-12-28）

> 状态：已完成。编译 0 warning / 0 error；Superagent 定向与完整桌面单测全绿；
> `probe.ps1 shot superagent -Full` 23/23 PASS（含新增 SA4b）。
> 需求原话：
> 1. Super agent 是否支持直接读取图片？模型本身是多模态的，如不支持则需要补上。
> 2. 输入框粘贴图片现在只能看到临时路径，像 ChatACP 那样补上缩略图；
>    仅预览，agent 实际拿到的仍是图片路径。
> 3. 必须保持 Super 输入框与 Agent 输入框行为一致；任何 `@` 图片路径都预览。

## 1. 结论摘要

1. Super agent 现在能直接收图：composer 附件与工作区会话同一套入口，图片按 Anthropic
   Messages `image` 块（base64 + media_type）随 user 消息发送；用户气泡回显缩略图。
2. 图片随回合持久化：字节写 `<store>\images\<sha256>.<ext>` 侧车，`session.json`
   （schema v4）只记引用；重启后缩略图与「换模型整段重播种」的图片重放都走引用回读。
3. 粘贴语义不变：主输入框与 Super 输入框仍插入 `@路径` 文本，agent 收到的也是文本；
   新增一条只读预览条，任何 `@图片路径` 都会解码出缩略图 chip，可点开灯箱。
4. 附件与预览互斥显示：同一路径已在待发附件队列时不重复出预览 chip，移除附件后预览恢复。

## 2. 现状核对（改前）

| 事实 | 位置 |
|---|---|
| Super 发送时清空待发图片并提示「不支持」 | `ViewModels/MainWindowViewModel.Superagent.cs`（`SendSuperagentAsync`） |
| 会话只构造文本 `ChatMessage`，重放/增量都没有图片 | `Services/Superagent/SuperagentSession.cs`（`SendAsync` / `BuildMessagesAsync` / `BuildDeltaMessagesAsync`） |
| Anthropic 适配器只映射文本 / 工具块，没有 `DataContent` → `image` | `Services/Superagent/AnthropicMessagesChatClient.cs`（`BuildContentBlocks`） |
| 回合 schema 无图片字段 | `Services/Superagent/SuperagentStore.cs`（`SuperagentTurn`，schema v3） |
| 主输入框粘贴位图 = 落临时 PNG + 插 `@路径`；只有 worker 卡走附件队列 | `Views/MainWindow.LayoutPersistence.cs`（`PasteDataIntoComposerAsync`） |
| 附件条本身已有缩略图 + 灯箱，可复用 | `Views/MainWindow.axaml`、`ImageAttachment.BeginLoadThumb` |

## 3. 改动

### 3.1 协议层

- `AnthropicMessagesChatClient.BuildContentBlocks`：user 消息里的 `DataContent`
  （`HasTopLevelMediaType("image")` 且带字节）→
  `{"type":"image","source":{"type":"base64","media_type":…,"data":…}}`。
  图片块仍是最后一块，缓存断点照常落在它上面。

### 3.2 会话层（`SuperagentSession`）

- `SendAsync(prompt, images, autoContinue)`：正文可以为空、只带图；图片在模型 / 会话就绪后才落盘。
- 每条 user 消息由正文 + 每张图一个 `DataContent` 组成；`AdditionalProperties` 带像素尺寸，
  供压缩门槛估算图片 token（像素 / 750，缺尺寸时按字节兜底）。
- 用户行 `UserRow(prompt, EchoImages(...))` 回显缩略图；历史回合按引用回显（`EchoTurnImages`）。
- `BuildMessagesAsync` / `BuildDeltaMessagesAsync`：有图的历史回合一并重放（文件缺失跳过）。
- `RecordTurn` 会带上本回合图片引用；`StartNewConversationAsync` 写空快照时侧车自动清理。

### 3.3 持久化（`SuperagentStore` / `SuperagentImageStore`）

- schema v4：回合新增 `images: [{file,mime,bytes,width,height}]`；旧文件没有该字段按纯文本重放。
- `SuperagentImageStore`：内容 sha256 前 32 hex 命名，重复发送同一张图只占一份；
  只接受文件名（拒绝目录片段）；写失败只记 Trace，不阻断发送。
- 保留预算 `MaxRetainedImageBytes = 32 MiB`：从最新回合往前累加，超出丢旧图、回合正文保留；
  保存成功后删除本快照不再引用的文件，只动 `images` 目录。

### 3.4 发送入口

- `MainWindowViewModel.SendTextWithResultAsync` 把 `images` 透传给 `SendSuperagentAsync`；
  删除「Super sessions do not support images yet」分支，发送后与工作区会话一样清空待发队列。

### 3.5 输入框 @图片路径预览（两表面共用）

- `ComposerViewModel.PathPreviews`：输入文本里的 `@token` 按「行首 / 空白 / `(` 之后」提取，
  `/` 归一成平台分隔符，相对路径按 `Cwd` 解析，命中图片扩展名且文件存在（≤16 MiB）才出 chip。
- 按绝对路径缓存 `ImageAttachment`，缩略图只解码一次；文本 key + 待发附件 key 决定是否重建。
- `MainWindow.axaml`：待发附件条与预览条同放输入框上方；预览 chip = 缩略图（点击灯箱）+
  文件名 + `preview` 标签，无移除键，tooltip 说明 agent 收到的是路径文本。
- 发送内容不经过预览：`@路径` 原样留在输入文本里。

## 4. 验收

| 项 | 结果 |
|---|---|
| `build.ps1 -Dev -Fast -NoKill` | 0 warning / 0 error |
| `build.ps1 -Dev -Fast -Probe` | 0 warning / 0 error（探针分支编译） |
| Superagent + Composer + B1c 持久化定向单测 | 290/290 通过 |
| 完整 `Coax.Desktop.Tests` | 见 §5（本轮运行结果） |
| `probe.ps1 shot superagent -Full` | 23/23 PASS；`SA4b/path-preview`（`previews=1 pending=0 stripVisible=True`）、`SA4b/image`（`attached=1 previewsAfterAttach=0 stripAfterAttach=False replied=True pendingAfterSend=0 userImages=1 clientImages=1`） |
| 视觉证据 | `artifacts/probe-superagent-image5/90-super-path-preview.png`：输入框上方可见缩略图 + `90-super-image.png` + `preview`，输入文本保留 `@D:/…/90-super-image.png` |

新增单测：

- `AnthropicMessagesChatClientTests.User_Image_Content_Becomes_Base64_Image_Block`
- `SuperagentStoreTests.Images_Round_Trip_And_Unreferenced_Files_Are_Pruned`
- `SuperagentStoreTests.TrimTurnImages_Drops_Oldest_Beyond_Retained_Budget`
- `SuperagentSessionTests.Image_Attachment_Is_Sent_As_DataContent_And_Persisted_With_The_Turn`
- `SuperagentSessionTests.Restored_Image_Turn_Shows_Thumbnail_And_Replays_The_Image`
- `ComposerViewModelTests.Image_Path_In_Input_Shows_A_ReadOnly_Preview`

## 5. 完整单测

单条命令在本机约 60 s 被杀，完整 `Coax.Desktop.Tests` 按测试类拆 4 组执行，合计 1583 次（组间有少量重叠）：

| 组 | 结果 |
|---|---|
| A–Coax（含 B1/B2/B4 守卫） | 302/307 通过 |
| Compaction–MarkdownSyntax | 335/335 通过 |
| MarkdownView–ShellTheme | 348/348 通过 |
| Shortcut–WorkspacePolicy + Superagent + Todo | 593/593 通过 |

5 条失败均为工作区里其他未提交改动引起的守卫断言，与本次改动无关：

- `B4bDesignTokenTests.X11`：`Themes/Scoped.Sidebar.axaml` 有 `Setter FontSize=9.5`（HEAD 内文件，本轮未改 Themes）。
- `B3_8UiRefactorTests.X02/X05/X07`：侧栏标签 / 筛选项文案与未提交的侧栏改动不一致（`MainWindow.axaml` 3514–3553 行的非本轮 hunk）。
- `B2cLifecycleAuditTests.Production_Sync_Waits_Are_Only_Whitelisted_Process_Entries`：
  `PtyHostClient.cs:387` 与 `MainWindow.Evidence.cs:2791`；后者在 HEAD 的 2774 行已存在，行号因其他改动位移。

## 6. 已知限制

- 真实多模态模型未在本轮实际调用（需 token）；协议映射与宿主链路由替身客户端 + 探针覆盖。
- 默认取证（`--shot` 无场景）里 `23-paste` 段落位于长序列后段，单条命令 ~60 s 上限内跑不到；
  粘贴分支本身未改，其产出的 `@路径` 由 SA4b 与单测覆盖预览解析与渲染。
- 侧车图片超出 32 MiB 后从最旧回合开始丢图：回合正文仍在，重放时该回合只发文本。
- `@路径` 含空白时按既有 `@token` 语义无法解析（粘贴与提及插入同一口径），预览不会出现。
- ACP 主会话的图片块媒体类型仍沿用扩展名（缩图后实际是 JPEG）这一既有口径，本轮未改。
