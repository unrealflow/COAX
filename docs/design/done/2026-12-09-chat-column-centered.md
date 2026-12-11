# 2026-12-09 会话内容列居中（右栏关闭时）

> 状态：已实现。mock 真实宿主取证通过；运行中的 COAX 实例与 AOT 发布包均未改动，待用户重启后目视验收。
> 2026-12-11 更新：dsh 安装版的正文列已实测 920、输入卡 952，封顶改由 `2026-12-11-chat-max-width-parity.md` 收口；本文的 877 为当时取值。
> 用户原话（2026-12-09）：右侧栏未打开时，应该像 dsh、zcode 那样，Chat 内容居中显示而非填满整个宽度。
> 范围：只改会话栏内容列的宽度来源与对齐；输入卡原有的 877 封顶与投影、会话流行模板、折叠三态都不动。

## 1. 现状与目标

- 中栏栅格（`MainWindow.axaml` 的 `Grid Grid.Column="1" RowDefinitions="Auto,*,Auto,Auto"`）里，
  输入卡早已收在 `MaxWidth=877` 的居中列里（`ComposerMaxWidth`），而会话流、粘性提示、变更条
  都铺满整个中栏：右栏关闭、窗口 1440 时中栏 1156，正文左右两侧没有留白。
- dsh 截图（2000 宽，侧栏 300、面板宽 1713）里正文列 877、两侧留白各约 418；
  COAX 的输入卡 877 与它是同一列，缺的是让正文跟着这一列。
- 目标形态：会话流 / 粘性提示 / 变更条与输入卡**同宽、同中线**；右侧浮动件
  （回到最新 / Goal 胶囊 / Goal 浮层）贴同一列的右缘；栏宽不足以放下 877 时（右栏打开，
  中栏 ≤ 909）这一列等价于铺满，行为与改动前一致。

## 2. 落地

| 文件 | 改动 |
|---|---|
| `Views/MainWindow.axaml` | 会话流内容列命名 `TranscriptColumn` 并 `HorizontalAlignment=Center`；`TranscriptScroll` 内边距 12/16 → 16/16；粘性提示改居中、去掉 12/16 外边距；变更条玻璃与条体居中；四个浮动件补名字 |
| `Views/MainWindow.axaml.cs` | 新增 `ApplyChatColumnWidths` / `SetMargin`：按中栏实测宽写内容列（与输入卡同一个 `ComposerWidthFor`、同样 24px 量化），并把列外留白补进浮动件的右外边距；`ApplyComposerWidthFor` 与 `SyncComposerWidthFromLayout` 各调一次 |
| `Views/MainWindow.FoldProbe.cs` | `COAX_PROBE_CHAT_COLUMN=1` 专用取证：右栏关到 1440 宽量列宽/中线/浮动件右缘，并留一张整窗截图 |
| `Views/MainWindow.axaml.cs`（取景流程） | 输入卡 resize 段末尾多留一张 `48-chat-column-wide`（右栏关闭 + 1440 宽） |

- 列宽只有一个来源：`ApplyChatColumnWidths` 内部 `ComposerWidthFor(chat) = min(877, chat - 32)`，
  与输入卡共用同一函数；拖动中缝时两者都按 24px 量化，中线不会一边跟一边不跟。
- 内边距取 16/16 的原因：内容列在窄栏时宽度 = 中栏 − 32，左右各 16 正好与输入卡的 16 外边距同值；
  12/16 的不对称会让列中线比中栏中线左偏 2px（第一版实测 `columnMid=886.5 vs paneMid=888`）。

## 3. 取证（mock 真实宿主）

最终一轮 `run.ps1 -Dev -NoBuild -Shot … -ShotExit -Wait -Quiet`：`EXIT 0`、120 张 PNG、`err.txt` 0 字节。

- 右栏关闭、1440 窗宽（`COAX_PROBE_CHAT_COLUMN=1`，会话有真实内容）：

```text
window=1440 pane=1156 column=877 columnMid=858.5 paneMid=858 composer=877 composerLeft=420 columnLeft=420 stickyW=877 changes=877 changesVisible=True planRight=1282 expectedRightEdge=1282
```

- 列宽与输入卡在多档窗口下逐项相等（`48-composer-resize.probe.txt`，`chatErr=0 columnErr=0`）：
  1180 / 1100 / 1024 / 1440 → 804 / 724 / 648 / 877，列中线与面板中线差 ≤ 2px（奇数宽取整）。
- 右栏打开（中栏 700 / 436）：内容列 668 / 404，与输入卡卡宽相等；窄态行为不变。
- 整窗像素旁证：1440×900 宽栏右栏关闭状态下，会话气泡左边界与输入框左边界同为约 x=420，
  两侧留白约 140 / 136；模型目视回答「居中，气泡与输入框左边界基本对齐」。

## 4. 边界

- 右栏打开时中栏 ≤ 909，列宽退化为「中栏 − 32」，即原铺满宽再各收 16px；这是输入卡一直以来的宽度。
- Trajectory 页签保持整幅铺满：它的背景是一整块 `CoaxBg`，收窄成居中列会在两侧露出壁纸，形成硬边。
- 粘贴 / 选区 / 自动跟底等滚动逻辑未改；`TranscriptAutoScroll` 只感知视口变化，列宽改变不影响其判定。
- 运行中的 `artifacts\win-x64-aot` 实例未重启、发布包未重发（用户要求不动正在运行的 COAX）；
  `-Live` 实发验收未做。
