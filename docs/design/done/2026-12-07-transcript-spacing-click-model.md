# 会话流行距 · 点击跳转 · 切工作区模型名（2026-12-07）

> 状态：三项根因均已定位并落地；构建 0 警告 0 错误，Fold/Scroll 单测 128/128。
> 行距与跳转在 mock 会话的隐藏桌面取证；模型名用工作区往返探针判定。
> 用户原话：1、现在工具条目上下不是均匀分布了；2、点击工具条目还是有异常跳转；3、切换工作区后模型没有显示名字。

## 1. 工具条目上下行距均匀化

- 旧实现：上一轮只给工具 / 批 / 截断三种行的根 `Grid.spineRow` 加了 `Margin="0,0,0,-9"`（外层容器 12px − 9 = 3px），`ThoughtRow` 仍保留 12px。思考行与工具行相邻时，行距在 3px / 12px 之间交替。
- 用户截图（`coax-paste-143226221.png`，1024×768）逐行量测：同一列的箭头 glyph 中心步长为 24.5 / 29.5 / 36.5 px 交替，36.5 − 24.5 = 12，正是 12px 档与 3px 档的差。
- 现实现：`ThoughtRow` 根 `Grid.spineRow` 同样加 `Margin="0,0,0,-9"`（`App.axaml:299`）。四种脊柱行（思考 / 工具 / 批 / 截断）统一为 24px 内容 + 3px 视觉间隙；消息气泡保持 12px（与 ChatACP 的 `.virtuoso-row` 分档一致）。
- 证据（布局树）：`coax-fold-r6/70-fold-start.tree.txt` 的脊柱行容器统一 `slot=15`，连续段顶边 y=923、950、977、…、1139，步长 27（24px 内容 + 3px 间隙）；`72-thought-preview.tree.txt` 的 `Grid.spineRow.selected.collapsed`（思考行）`slot=15`，与相邻工具行同为 27px 步长。
- 证据（渲染）：`70-fold-start.png` 中「Tick 24」…「Tick 29」六行视觉间距一致；消息气泡行仍与下一条目留 12px。

## 2. 点击工具条目异常跳转

- 根因：`NormalizeDisplayRuns` 的 `ToolRunSlot` 判定用 `IsMemberBatch(batch)`，而 `IsMemberBatch` 只看成员是否都属 run、是否还有收起态成员，**不区分批行是否已展开**。用户点开一条「执行 N 条命令」组头后，同一次重整又把这个展开态批行判为 run 成员，合并进相邻组头：被点的行整行消失、行序重排，表现为视口跳动。
- 现实现（`MainWindowViewModel.cs`）：
  - `ToolRunSlot` 只把 `!batch.IsOpen` 的批行算 Member；展开的组头算 Break，不再参与 run 合并。
  - `MergeToolEntries` 的批行吸收分支同样加 `!batch.IsOpen`，避免被合并区间带走的展开组头。
- 证据（fold 探针，`coax-fold-r6/70-fold.probe.txt`）：
  - `batch.before open=False rows=50 items=5` → `batch.singleclick click=True mode=Browsing→Browsing offset=0→0 extent=2468→3954 rowTopΔ=0.0` → `batch.after open=True rows=50 inDisplay=True items=5`：展开后行仍在渲染窗口里，行顶不动。
  - 完整指针链收起：`batch.singleclick close pointer=True … rowTopΔ=0.0`，`batch.close.after open=False rows=51 inDisplay=True`。
  - 浏览态反复开合：`anchor.browse expand/restore … rowTopΔ=0.0`。
  - 追底态完整指针链展开：`anchor.following expand pointer=True mode=Following→Following offset=2136→2174 extent=2761→2903 rowTopΔ=0.0`，锚定压过了追底。
  - 跨视口边缘的完整指针链：`focus.straddle.pointer pointer=True offset=919→886 rowTopΔ=0.0`。
- 已知边界（本轮未改）：贴底收起最后一条高行时，extent 收缩后偏移被夹到新的最大值，被点行下移约一个行高（`tool.singleclick collapse … rowTopΔ=104.0 atBottom=True`；`anchor.following restore … rowTopΔ=103.0 atBottom=True`）。这与上一轮记录一致，原因在滚动可达范围本身，不在锚定逻辑。
- 未验证：用户真实会话（含 `c7_memory_merge3` 的那条）在 `~/.chatacp` 下没有存档，无法按原 transcript 回放；隐藏桌面上的实时点击落在 mock 回合尚未结束的时段，画面变化无法与点击因果区分，未作为判据。

## 3. 切换工作区后模型名缺失

- 根因：`ApplyWorkspaceState` 先把工作区快照里的 `SelectedModel` 写进字段并通知，随后 `RestoreSessionSurface` 执行 `Models.Clear()` + 重填。`SelectedItem` 双向绑定在 ItemsSource Reset 时被清空并回写 null；同一拍再按目标模型赋值时，控件还在处理 Reset 的选区状态，赋值被丢弃，控件停在 `SelectedIndex=-1`，于是显示占位文案「模型」。
- 探针证据（修复前，`coax-fix-iso3/out.txt`）：
  - 切回 A 工作区后连续 6 拍（0–1000ms）：`selected='Grok 4.7' combo='' index=-1 items=3 shown=''`——VM 已有值，控件始终没有选中项。
  - 手动重放一次「先置 null 再赋值」：`B3d/reapply-after combo='Grok 4.7' index=0 shown='Grok 4.7'`，说明控件需要的是一次清空后的重新落位，而不是同一个值再通知一遍。
  - 对照：普通会话切换 `A3/model-combo vm='Grok 4.7' combo='Grok 4.7'`，不受影响。
- 现实现（`MainWindowViewModel.cs` `RestoreSessionSurface`）：重填模型列表后仍先 `EnsureModelSelected()`；再 `Dispatcher.UIThread.Post(..., DispatcherPriority.Loaded)` 调 `ReplayModelSelection()`，在布局之后把 `SelectedModel` 置 null 再落回目标值。重放期间用 `_replayingModelSelection` 抑制 `OnSelectedModelChanged`，不会触发一次多余的 `session/set_model`。
- 证据（修复后，`coax-fix-iso6/out.txt`）：`[isoleak] [PASS] B3b/model-restored :: selected='Grok 4.7' combo='Grok 4.7' shown='Grok 4.7' index=0 items=3 sameVm=True`；同一轮其余工作区往返检查全部 PASS。

## 4. 回归与取证

- `build.ps1 -Dev -Fast`：Build succeeded，0 Warning / 0 Error。
- `dotnet test server\ChatACP.WorkerServer.Tests --filter "FullyQualifiedName~Fold|FullyQualifiedName~Scroll"`：Passed 128 / Failed 0。
- fold 探针（`COAX_PROBE_FOLD=1`，`coax-fold-r6`）：21 张 PNG，err.txt 0 字节，`RUNEXIT=0`。
- 工作区往返探针（`COAX_PROBE_SESSIONLEAK=1`）：除已修复的 B3b 外无新增失败。
- 待用户确认：行距改为「所有脊柱行 3px」是视觉判断；如需思考行保留 12px（ChatACP 原样），只需回退 `App.axaml:299`（并同步 `:340` 的注释）。
