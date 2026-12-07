# 会话流点击 / 滚轮锚定（2026-12-07）

> 状态：已实现并在真实宿主（隐藏桌面、mock 会话）取证。
> 范围：`desktop/Coax.Desktop` 会话流的点击定位与三态滚动（`TranscriptAutoScroll`、`MainWindow`）。

## 1. 现象与验收口径

用户原话：点击工具条目或者滑动鼠标滚轮都会导致异常跳转，没有锚定点击和游览位置。

按读者实际体验拆成三条可判定的验收：

1. 点击表头后，被点的行在视口里的位置不变；点击本身不移动会话流。
2. 滚轮只按输入量移动内容，额外位移为 0；浏览态不被估算几何改成跟随态。
3. 浏览态收到流式分片 / 新尾行时，视口不动（由未读浮标提示）。

## 2. 根因

### 2.1 点击：焦点把内容 BringIntoView 了

Avalonia 12.1.4 的 `FocusManager` 在 `PointerPressed`（隧道）里把焦点交给命中的可聚焦控件
（`FocusManager.cs` 的 `OnPreviewPointerEventHandler` → `inputElement.Focus(NavigationMethod.Pointer)`）。
`Button.Focusable` 默认 `true`，所以点击工具表头会让按钮拿到焦点。

`ScrollViewer.OnGotFocus` 在焦点进入任意后代时调用 `c.BringIntoView()`，且
`BringIntoViewOnFocusChange` 默认 `true`（`ScrollViewer.cs`）。表头只要半露在视口边缘，
`ScrollContentPresenter.BringDescendantIntoView` 就会把整段内容滚到按钮完整可见——
这就是「点击工具条目异常跳转，点击位置没有锚定」。

旧探针只用 `button.RaiseEvent(Button.ClickEvent)`，不经过焦点，所以此前读到的 `rowTopΔ=0.0`
覆盖不到这条路径。

### 2.2 滚轮：三态被估算几何改写

`VirtualizingStackPanel` 的 `Extent` 是 `realizedEndU + 剩余条数 × 已实现行平均高度`
（`CalculateDesiredSize`）。`TranscriptList` 用 `CacheLength="0"`，只保留视口内容器；
行被回收后平均值会跳动，本机一次单击里实测 `extent` 在 `12,385 → 6,332 → 1,652` 之间摆动。

旧的 `OnScrollChanged` 用 `AtBottom`（`Extent` 估算底距 < 48px）把 `Browsing` 提升为 `Following`。
读者只是滚到估算底部附近，就被当成「回到底部」；下一片流式分片或新尾行按 `Following` 追帧，
把视口一路拽到新底部。`ReleaseLayoutHoldCore` 同样按估算几何在锚定结束时恢复 `Following`。

ChatACP 的参考实现（`webview-ui/src/chat/useScrollLifecycle.ts`）在 `onScroll` 里只在
`pointerActive` 时因向上拖拽转 `browsing`；恢复 `following` 只由 `atBottomStateChange(true)` 完成。
本轮把同样的意图模型落到 Coax，并把「到底」换成真实几何。

## 3. 修复

| 落点 | 修改 |
|---|---|
| `Views/MainWindow.axaml` | `TranscriptScroll` 设 `BringIntoViewOnFocusChange="False"`：点击聚焦不再触发 `BringIntoView`。 |
| `Controls/TranscriptAutoScroll.cs` | 三态只由用户输入改写：指针拖拽、滚轮、Home/End 等。估算 `Extent` 不再参与模式迁移。 |
| 同上 | 新增 `AtEndProbe` 附加属性与 `AtTrueEnd`：由宿主回答「最后一行是否完整在视口内」。 |
| `Views/MainWindow.axaml.cs` | `IsTranscriptAtTrueEnd()`：按索引取末行容器（`ContainerFromIndex`，O(1)），末行底边进入视口底部即算到底；高于视口的末行不再要求上沿可见（2026-12-07 复核改为 `TranscriptEndContract.IsAtEnd`）。 |
| `Controls/TranscriptAutoScroll.cs` | 滚轮下 / End / PageDown 只记录 `_wheelWantsFollow`；落地那一格（`OffsetDelta.Y > 0.5`）且 `AtTrueEnd` 时才恢复 `Following`。 |
| 同上 | `ReleaseLayoutHoldCore` 不再按 `AtBottom` 恢复 `Following`；跟随态保持跟随，浏览态保持浏览。 |

数据链路：输入意图 → `Offset` 变化 → `OnScrollChanged` →（真实末行可见才）模式迁移 →
`StateChanged` → VM `AtBottom` → 后续 `NotifyStreaming` / `NotifyNewTail` 是否追底。

## 4. 真实宿主证据

命令（隔离 `CHATACP_HOME`，隐藏桌面，零额度）：

```text
COAX_PROBE_FOLD=1
pwsh -File run.ps1 -Dev -NoBuild -Configuration Release -Cwd D:\SDK\COAX `
  -AutoRun "请演示折叠和工具行" -Shot <dir> -ShotExit -Quiet -Wait
```

`coax-scroll-c`：exit 0，20 张 PNG，`err.txt` 0 字节。探针读数在 `70-fold.probe.txt`。

新增 `RunScrollProbeAsync`：

- 滚轮从 `TranscriptList` 抛真实 `PointerWheelEventArgs`：隧道到 `TranscriptAutoScroll.OnWheel`，
  冒泡到 `ScrollContentPresenter.OnPointerWheelChanged`（与用户滚轮同一条路由）。
- 焦点走 `button.Focus(NavigationMethod.Pointer)`，触发与真实点击相同的 `GotFocus` 链路。

| 场景 | 读数 | 结论 |
|---|---|---|
| 生产值回读 | `focus.production bringIntoViewOnFocusChange=False` | XAML 设置已进入运行时 |
| 焦点 A/B（同一行摆在视口底边，开 `BringIntoViewOnFocusChange`） | `focus.straddle.on offset=829→839 rowTopΔ=-10.0` | 复现点击跳：仅聚焦就移动 10px |
| 焦点 A/B（关闭，生产值） | `focus.straddle.off offset=829→829 rowTopΔ=0.0` | 聚焦不再移动视口 |
| 中段上滚 3 格 | `wheel.up offset=900→750 witnessTop=-5→145 witnessΔ=150.0 mode=Browsing→Browsing` | 内容位移 = 滚轮位移，无额外跳动 |
| 中段下滚 3 格 + 流式 + 新尾行 | `wheel.down offset=900→1050→1050 followJump=0.0 mode=Browsing→Browsing→Browsing` | 浏览态不被尾行拽走 |
| 估算底部附近下滚 + 新尾行 | 旧读数 `wheel.edge offset=1378→1378 tailJump=0.0` 实际是 `estAtBottom=False`，未命中目标状态 | 口径作废；由 `2026-12-07-review-round01-scroll-cards.md` 的 `estimate.edge`（`estAtBottom=True / trueEnd=False`）替代 |
| 单击折叠（thought / 工具 / 批 / 截断） | 全部 `mode=Browsing→Browsing`，展开场景 `rowTopΔ=0.0` | 修复前三处为 `Following→…`；现在不再被单击改成跟随 |

回归：

- `build.ps1 -Dev -Fast`：0 Warning / 0 Error。
- `dotnet test server\ChatACP.WorkerServer.Tests -c Release --filter Fold`：121/121 通过。

## 5. 限制与未验证

- 滚轮是真实路由事件，不是 OS 级鼠标滚轮注入（隐藏桌面没有交互式前台）。OS 级滚轮定为未验证。
- 「收起贴近底部的长工具」仍会有一次 `rowTopΔ=104.0`：展开内容收起后文档变短，
  `ScrollViewer` 的 `max offset` 变小并钉到新底部。`74-tool-collapsed.png` 的 OCR 确认
  `Run Run: mock` / `Tail` 等末行仍在视口内；这不是锚点失效，而是文档变短的必然位移。
- 虚拟化 `Extent` 的估算漂移仍在（12k↔1.6k）。本轮让三态不再依赖它；视口内的行几何由
  `ScrollContentPresenter` 的锚点与行锚点共同保持，没有逐帧量化残余抖动。
- 未做物理鼠标滚轮的逐帧录屏对照；结论来自真实控件路由、前后几何读数与截图。
- 复核整改与新增场景见 `2026-12-07-review-round01-scroll-cards.md`。
