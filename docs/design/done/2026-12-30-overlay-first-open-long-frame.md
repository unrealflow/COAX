# 浮层首开 2 秒长帧：根因（`25f7663` 回归）与修复

## 0. 契约

- 目标：按 `perf` skill 复核 HEAD 的帧耗时与内存口径，定位可复现长帧的根因并修复；结论写入本文。
- 非目标：不调 GC 旋钮、不切换渲染后端、不裁动效 / 内容。
- 口径：`priv` = EX2 `PrivateUsage`（验收口径）；帧耗时来自 `COAX_PROBE_PERF=1 COAX_PROBE_FAST=0` 的
  `72-perf-scenes`；探针走影子产物 `artifacts\probe\bin`；全程 mock，零 LLM 额度。
- 允许放宽：AOT release 未编译 `COAX_PROBE`，本轮只在 IL 产物取证；真实大会话回放与 8 h 长跑未跑。

## 1. 基线（HEAD `95df173`，ANGLE，1440×900，mock）

| 场景 | actMs | fmax | gt100 | allocMB | gcpauseMs |
|---|---:|---:|---:|---:|---:|
| `settings-scroll` | 3394.9 | **2133.2** | 2 | 101.6 | 345.8 |
| `font-switch` | 973.7 | **255.3** | 4 | 31.1 | 87.9 |
| `multi-session` | 2189.6 | **368.4** | 1 | 62.8 | 528.5 |
| `stream-append` | 5.6 | 120.0 | 1 | 6.3 | 47.6 |
| `code-block` | 4.5 | 78.1 | 0 | 4.6 | 0.0 |
| `overlay-open` | 1487.2 | 42.4 | 0 | 2.8 | 0.0 |
| `image-attach` | 289.1 | 36.0 | 0 | 92.0 | 11.3 |
| `splitter` | 508.2 | 41.9 | 0 | 4.5 | 0.0 |
| `session-switch` | 734.4 | 36.4 | 0 | 9.3 | 0.0 |

收尾内存：`wsMB=529.6 privMB=465.7 heapMB=213.1 liveHeapMB=212.3 threads=125`。

`settings-scroll` 的 2133 ms 长帧落在设置首开；分段计时 `openMs … band:1.0 layout:2082.6 total:2305.4`，
即整段都在「打开 → 第一次 `LayoutUpdated`」之间。`settings-scroll.deferred` 的挂载计时本身很小
（`auth` 2.6/13.3、`wallpaper` 4.0/14.1、`font` 13.4/43.4），不是延迟挂载的锅。

## 2. 历史对照与提交二分

同一份 `MainWindow.PerfProbe.cs`、同一套场景脚本，逐个提交构建到 `artifacts\probe\bin-*` 后实测：

| 构建 | 提交 / 形态 | settings fmax | font-switch fmax | settings allocMB |
|---|---|---:|---:|---:|
| 12-23 归档 | `eb9a146` 同代（文档记录） | 242.5 | 40.3 | — |
| 12-28 | `9b562ea` | **229.9** | 43.5 | 29.1 |
| 12-29 体感动效 | `b2a9416` | **168.0** | 38.3 | 30.0 |
| 12-29 八批次 | `25f7663` | **2051.3** | 242.8 | 102.6 |
| 12-30 升级前 | `3fbeab3`（.NET 10） | 1942.5 | 584.0 | 102.3 |
| HEAD | `95df173`（.NET 11） | 2133.2 | 255.3 | 101.6 |

结论：回归由 `25f7663` 引入，**不是 .NET 11**。`3fbeab3` 仍在 .NET 10 上复现 1.94 s。

排除项（同一 HEAD）：

| 变量 | settings fmax |
|---|---:|
| `COAX_MAIL_DISABLE=1` | 2059.4 |
| `COAX_AB_NO_BLUR=1;COAX_AB_NO_ART=1` | 2228.8 |
| `COAX_RENDER=software` | 1831.1 |
| `DOTNET_TieredCompilation=0` | 1205.1 |

邮箱、模糊 / 壁纸、软件光栅都不是主因；JIT 约贡献 1 s，剩余 ~1.2 s 是首帧布局本身。

## 3. 根因：首次装载时整条浮层带都在布局

`25f7663` 把浮层的 `IsVisible="{Binding X}"` 换成了 `svc:OverlayExit.IsOpen`。`IsOpen` 附加属性默认 `false`，
装载期绑定求值为 `false` 与默认值相等，Avalonia `ValueStore.SetAndRaiseCore` 判定值未变、不触发
`Changed`，`OverlayExit.Close()` 从未被调用，于是 11 个浮层根默认 `IsVisible=true` 参与首帧测量。
（即使 `Close()` 被调到，动效开启下也要等 200 ms 计时器才隐藏，同样覆盖首帧布局。）

### 3.1 现场诊断（临时 trace）

浮层带装载后立即打点：

```
overlays.state loaded n=11
  scrim:vis=True:shown=True SettingsCard:vis=True:shown=True
  overlayCard:vis=True:shown=False ×7
  LeaderSessionsPopover:vis=True:shown=False HistoryPopover:vis=True:shown=False
  SuperHistoryPopover:vis=True:shown=False
```

11 张卡 `IsVisible` 全为 true，只有设置卡真正入场；其余 10 张只是 `opacity` 为 0，仍参与测量。

### 3.2 堆对象与栈

| 指标（冻结时刻堆快照） | 健康构建 `9b562ea` | 回归构建 HEAD |
|---|---:|---:|
| `StyleClassActivator` | 99,535 | **193,293** |
| `StyleInstance` | 33,322 | **65,490** |
| `DynamicResourceExpression` | 29,183 | 47,441 |
| `CompositionDrawListVisual` | 2,510 | 4,374 |

两份 `dotnet-dump` 栈采样分别落在：

- `Selector.MatchUntilCombinator → Style.TryAttach → ApplyStyle → ApplyStyles → OnAttachedToLogicalTree`；
- `HarfBuzzTextShaper.ShapeText → TextFormatterImpl.FormatLine → TextLayout → TextBlock.MeasureOverride`。

这与「整条覆盖层带一次测量」一致：100 MB 级别的样式 / 模板 / 文本对象在首帧集中创建。

## 4. 修复

1. `Views/MainWindow.axaml`：11 个浮层根显式声明 `IsVisible="False"`（遮罩、命令面板、快捷键、设置、
   agent 配置、Diff、工具输出、回合快照、Leader 会话、历史、Super 历史），保证装载期不参与布局，
   不依赖附加属性是否触发变化通知。
2. `desktop/Coax.Desktop.Tests/OverlayExitTests.cs`：入场置 `shown`；对全新控件设 `IsOpen=false`
   不触发处理器；动效开 / 关下的退场可见性；并断言 `MainWindow.axaml` 11 处浮层根均带
   `IsVisible="False"`。

## 5. 验证（来自 perf 复核记录，需在 Windows 本机重跑）

### 5.1 构建与单测

- `build.ps1 -Dev -Fast -NoKill`：0 warning / 0 error。
- `B4bDesignTokenTests` / `UiContractTests` / `OverlayExitTests`：18/19（来自 perf 复核记录，
  当时修复含 `OverlayExit.cs` 改动）；唯一红是
  `X11_View_FontSize_Literals_Move_To_Theme_Tokens_And_Small_Floors_Hold`，命中
  `TodoPageView.axaml:186 / 258` 的 `FontSize="12" / "13"`，属既有红。本轮把修复收敛为
  `MainWindow.axaml` 11 处 `IsVisible="False"` 后，本机无 dotnet，尚未重跑。

### 5.2 性能场景（同构建、同脚本）

| 场景 | actMs 改前 → 改后 | fmax 改前 → 改后 | gt100 改前 → 改后 | allocMB 改前 → 改后 |
|---|---:|---:|---:|---:|
| `settings-scroll` | 3394.9 → **1525.7** | 2133.2 → **350.7** | 2 → 3 | 101.6 → **24.4** |
| `font-switch` | 973.7 → **371.8** | 255.3 → **55.8** | 4 → **0** | 31.1 → **6.6** |
| `multi-session` | 2189.6 → 2290.5 | 368.4 → **49.7** | 1 → **0** | 62.8 → **34.9** |
| `stream-append` | 5.6 → 5.7 | 120.0 → 84.2 | 1 → 0 | 6.3 → 6.5 |
| `code-block` | 4.5 → 10.6 | 78.1 → 88.3 | 0 → 0 | 4.6 → 4.5 |

- `settings-scroll` 分段计时：`openMs … layout:138.4 total:256.8`（改前 2082.6 / 2305.4），
  与 12-28 健康构建的 127.1 / 262.2 同档。
- 收尾内存：`wsMB=435.1 privMB=375.1 heapMB=156.1 liveHeapMB=148.7`（改前 529.6 / 465.7 / 213.1 / 212.3）。
- `multi-session` 的 GC 暂停同步从 528.5 降到 58.1 ms。

### 5.3 浮层开合回归

`probe.ps1 shot ui-surface -Full -NoBuild`：**31/31、exit 0、124.2 s、png=5、err 0 B**
（`artifacts\probe\perf-fix-ui`），覆盖设置卡开合 / 过滤 / 诊断、快捷键浮层、命令面板、右键菜单、
危险动作确认与删除确认条；产物内设置断言：

```
[UI] settings card=True size=800x560 scroll=True filter=True autoApprove=True toggles=9 sections=7 diagCollapsed=True ok=True
[UI] settings-filter hit=True empty=True ok=True
[UI] settings-diagnostics expanded=True collapsed=True ok=True
```

未验证：200 ms 退场动画的逐帧目视（静态截图无法定帧），只证明开合后的可见性、焦点与内容断言。

## 6. 未收口项（登记 BACKLOG §2.30）

| 项 | 现状 | 下一步 |
|---|---|---|
| 生产内存峰值 | 12-30 的 `memory-20261230.log`（pid 104240）在 12:10–13:10 出现 `privPeak=1289`、`privMax=1252`，`heap=806`、`ledgerBytes=19.4 MB`、`gc=2117/1474/859`、`gcPause=57.5 s`；13:20 压缩后回落到 825 → 623 MB；新实例（pid 156232）稳态 486–577 MB | 用真实 `updates.jsonl` 回放复现该窗口，再拆 `ledger` / `mdRebuilds` / `layouts` 的增量 |
| 首开剩余长帧 | 修复后 `settings-scroll` 仍有 351 ms（12-28 为 230 ms）；覆盖层带首次 inflate 仍为 227–300 ms | 视需要把整带 inflate 拆为按浮层延迟加载 |
| `font-switch` 冷整形 | 4 次改字号各 200 ms 级（改后 55.8 ms，仍属长帧来源） | 只在可见行重整形，或把派生资源键分批 |
| AOT 口径 | release 不编译 `COAX_PROBE`，本轮未取 AOT 帧耗 | 需要时用 `build-aot-stage.ps1 -WithMock` 造带探针的 AOT 产物 |
| JIT 冷路径 | 关分层编译后设置首开 1205 ms vs 2133 ms | 生产走 AOT；IL 迭代下不为此加开关注释 |

## 7. 证据路径

- 基线：`%TEMP%\coax-renderdoc\perf\perf-20261230-base`（`72-perf-scenes.txt`）。
- 对照构建：`perf-20261230-old`（`3fbeab3`）、`perf-20261230-mid2`（`9b562ea`）、
  `perf-20261230-sm`（`b2a9416`）、`perf-20261230-mid`（`25f7663`）。
- 排除项：`perf-20261230-nomail`、`perf-20261230-noblur`、`perf-20261230-sw`、`perf-20261230-nojit`。
- 修复后：`perf-20261230-fix`；浮层回归：`artifacts\probe\perf-fix-ui`。
- 浮层可见性现场：`%TEMP%\coax-state-*\trace.txt`（`overlays.state loaded / 250ms`）。
- 栈采样：`%TEMP%\coax-settings-dump-*`（mini dump + `clrstack -all`）；堆快照：`%TEMP%\coax-heap-*`。
