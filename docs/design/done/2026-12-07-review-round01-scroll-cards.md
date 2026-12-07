# 会话流滚动复核整改（review round-01，2026-12-07）

> 状态：已实现，并在真实宿主（隐藏桌面、mock 会话）取证。复审 `round-01-for-primary.md` 的 P1-A / P1-B 已核实并修改。
> 范围：`desktop/Coax.Desktop` 会话流自动交互内容的落点、真实末尾判定与折叠探针。
> 背景文档：`2026-12-07-transcript-scroll-anchor.md`（点击 / 滚轮锚定的首轮实现）。

## 1. 复审意见对照

| 编号 | 复审意见 | 核实 | 处置 | 证据 |
|---|---|---|---|---|
| P1-A | 浏览态收到权限卡 / elicitation 卡时仍被强制拽到底部 | 属实。三处卡片落点直接 `ScrollRequested?.Invoke()`，视图把它映射成 `force:true` → `Follow` → `SetMode(Following)` | 删除三处强制滚动，交给 `Rows.CollectionChanged` → `OnRowsChanged` → `RequestNewTail`：跟随态追底，浏览态只累计未读 | `card.browse offset=420→420 mode=Browsing→Browsing unread=0→1 jump=0.0`；`card.follow offset=964→1045 mode=Following→Following atEnd=True` |
| P1-B | 下滚 / End / PageDown 到达真实末尾后要恢复 Following，包括末行高于视口的展开工具结果 | 属实。旧判定同时要求末行上沿 `>= -1` 且下沿 `<= viewport + 1`，高于视口的末行永远无法同时满足 | 改为只认末行底边：`TranscriptEndContract.IsAtEnd(lastBottom, viewport)`；末行高度为 0（刚入列未测高）不判末尾 | `end.tall rowHeight=3195 bottom=595.0 viewport=625 mode=Browsing→Following trueEnd=True→True` |
| P2 | 点击探针用 `RaiseEvent(Button.ClickEvent)`，未走完整指针 / 焦点链；滚轮是合成路由事件；`wheel.edge` 没进到预期状态 | 属实。`wheel.edge` 实际读数是 `estAtBottom=False`，旧文档把它当成覆盖点属于口径错误 | 新增 `estimate.edge` 场景，用高末行把「估算底距 < 48」与「真实末尾未到」分开；点击 / OS 级滚轮仍按未验证记录 | `estimate.edge scenario=ok offset=4568 extent=5227 viewport=625 mode=Browsing estAtBottom=True trueEnd=False` |

## 2. 代码改动

- `ViewModels/MainWindowViewModel.cs`：`ShowPermissionCard`、自动 elicitation、普通 elicitation 三处删除 `ScrollRequested?.Invoke()`；后台会话仍 `runtime.Unread++`，不再影响当前会话的滚动。
- `Views/MainWindow.axaml.cs`：`IsTranscriptAtTrueEnd()` 改成「按索引取末行容器 → 底边 `TranslatePoint` → 底边进入视口底部即到底」，去掉上沿条件。
- `Coax.Acp/TranscriptEndContract.cs`（新增）：`IsAtEnd(lastBottom, viewport) => lastBottom > 0 && lastBottom <= viewport + 1`；纯函数，供单测与宿主共用。
- `server/ChatACP.WorkerServer.Tests/Scroll/TranscriptEndContractTests.cs`（新增）：625 视口下 `625/600/614` 判到底、`627/1100/0` 判未到底；另加「高末行滚到自己的末尾算到底」。
- `Views/MainWindow.FoldProbe.cs`：新增 2b/2c/2d 场景（高末行落尾、滚到末行底边、估算底距与真实末尾分离、卡片浏览 / 跟随落点）。

## 3. 真实宿主证据

命令（隐藏桌面，零额度）：

```text
COAX_PROBE_FOLD=1
pwsh -File run.ps1 -Dev -NoBuild -Configuration Release -Cwd D:\SDK\COAX `
  -AutoRun "请演示折叠和工具行" -Shot <dir> -ShotExit -Quiet -Wait
```

本轮 `coax-review-r1f`：exit 0，17 张 PNG，56 个文件，`err.txt` 0 字节。

| 场景 | 读数 | 结论 |
|---|---|---|
| 生产值回读 | `focus.production bringIntoViewOnFocusChange=False` | 首轮 XAML 设置仍在 |
| 中段上滚 3 格 | `wheel.up offset=900→750 witnessΔ=150.0 mode=Browsing→Browsing` | 内容位移等于滚轮位移 |
| 中段下滚 3 格 + 流式 + 新尾行 | `wheel.down offset=900→1050→1050 followJump=0.0` | 浏览态不被尾行拽走 |
| 高末行落尾 | `end.tall.diag fold=Expanded last=ToolRow presenters=[3195,20] extent=2020→5227` | 新增行成为末行，展开高度 3195px |
| 滚到高末行底边再下滚一格 | `end.tall rowHeight=3195 bottom=595.0 viewport=625 mode=Browsing→Following trueEnd=True` | 末行高于视口仍判定到底并恢复 Following |
| 末尾回退 34px | `estimate.edge offset=4568 extent=5227 estAtBottom=True trueEnd=False mode=Browsing` | 估算在底部、真实没到底时保持浏览态 |
| 浏览态收权限卡 | `card.browse offset=420→420 mode=Browsing→Browsing unread=0→1 jump=0.0` | 不拽底，只累计未读 |
| 跟随态收权限卡 | `card.follow offset=964→1045 extent=1589→1670 mode=Following→Following atEnd=True` | 正常追底 |

回归：

- `build.ps1 -Dev -Fast`：0 Warning / 0 Error，产物 14:23:26。
- `dotnet test ... --filter Fold`：121/121 通过。
- `dotnet test ... --filter Scroll`：7/7 通过。

## 4. 限制与未验证

- 点击探针仍用 `button.Focus(NavigationMethod.Pointer)` 复现聚焦链，没有合成 `PointerPressed` 的完整「命中 → FocusManager → GotFocus」路径；真实鼠标点击未验证。
- 滚轮从 `TranscriptList` 抛 `PointerWheelEventArgs`，与用户滚轮共用同一条路由，但不是 OS 级注入；物理滚轮未验证。
- `estimate.edge` 的「估算底部 / 真实末尾分离」是在高末行已实现后回退 34px 构造的；真实滚动中这层分离窗口更短，本次探针只证明该状态下三态不被估算几何改写。
- 探针临时行 `probe_tall_end` 在场景结束后移除，截图与行清单在移除前落盘。