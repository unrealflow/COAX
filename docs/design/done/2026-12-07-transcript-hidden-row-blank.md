# 会话流隐藏行残留 12px 行距（2026-12-07）

> 状态：已按 §3.1 实施并在真实会话（`--load-session`，隐藏桌面）取证；实现与读数见 §3.4。
> 用户原话：「执行后会莫名留下空白，排查问题」（`coax-paste-154127047.png`，895×639）；
> 本轮用户再次反馈「似乎还是不均匀」。
> 结论：被折叠组吞并的思考行 `IsVisible=false`，但承载它的 `ContentPresenter` 仍保留 12px 行距；
> 每个隐藏思考留下 12px 空白，截图处约 9 条 ≈ 107px，落在工具批摘要与下一条运行中思考之间。

## 1. 现象量测

截图 OCR 行位（裁图像素，自上而下）：

| 内容 | y 范围 |
|---|---|
| 上一条助手正文结尾「确认走哪条后我直接开始实现。」 | 199–221 |
| 用户气泡「说一下代码中shadow git的工作逻辑…」 | 245–338 |
| 工具批摘要「搜索 7 个模式，读取 7 个文件，执行 4 条命令」 | 352–370 |
| 空白 | 376–484 |
| 「思考中」表头 | 488–506 |
| 思考尾部预览正文 | 532–616 |

逐行像素核对：

- y=384–478 区间没有任何亮度 > 60 的像素；左侧竖轨 x=17 只出现在 372–383 与 479–488，即空白区既没有珠子也没有轨道。
- 因此空白不是一个被拉高的 spine 行，而是两行之间的空隙。
- 脊柱行节拍：内容 24px + 容器 12px + 行内 `-9px` = 27px（`App.axaml:299/340/465/547`，`MainWindow.axaml:536`）。
- 批行珠子顶 354、思考行珠子顶 488，两行网格顶相差约 134px；一条可见脊柱行容器 27px，其余 107px ≈ 9 × 12px。

## 2. 根因

1. 行距挂在容器上：`Views/MainWindow.axaml:533-537`（主会话）与 `:2605-2610`（worker 会话）给每个
   `ContentPresenter` 设 `Margin="0,0,0,12"`。
2. 行可以只隐藏自身：`ThoughtRow.IsVisibleInTranscript`（`ViewModels/Rows.cs:594-595`）在被动词组吞并、
   且宿主批行收起时返回 false；模板根的 `IsVisible` 绑定它（`App.axaml:298-299`）。
3. 吞并发生在每次重整：`AbsorbCollapsedThoughts`（`ViewModels/MainWindowViewModel.cs:4246-4275`）把已结束
   （`FoldMode.Collapsed` 且非运行中）的思考挂到最近的批行；`Rows.cs:599-625` 在宿主开合时只切换
   `IsVisibleInTranscript`，行本身仍留在 `DisplayRows`（顺序是回放 / 锚定的依据）。
4. 隐藏行的高度：根 Grid 隐藏后，自身 `Margin="0,0,0,-9"` 不参与测量，但外层 `ContentPresenter` 的 12px
   边距照常参与布局 → 每个隐藏思考贡献 12px 空白，既不归零也不降到 3px。
5. 触发链：一轮里每个思考段结束后收起，被相邻工具批行吞并；批行默认收起后这些思考全部隐藏。
   截图所在回合约有 9 个这样的思考段，全部落在工具批摘要与下一条运行中思考之间，叠成约 107px 的空白。

补充：同一容器主题也用于 worker transcript，缺陷同样成立；可见脊柱行不受影响，仍是 27px 节拍，
消息气泡间仍是 12px。

## 3. 修复（已实施）

### 3.1 推荐：行距由行提供

- `ViewModels/Rows.cs` 的 `TranscriptRow` 增加

  ```csharp
  public virtual Thickness RowContainerMargin => new(0, 0, 0, 12);
  ```

- `ThoughtRow` 覆盖：

  ```csharp
  public override Thickness RowContainerMargin =>
      IsVisibleInTranscript ? new Thickness(0, 0, 0, 12) : default;
  ```

  并在 `Absorb` / `ReleaseHost` / `OnHostPropertyChanged` / `OnFoldModeChanged` 里与
  `IsVisibleInTranscript` 一起通知 `RowContainerMargin`（`Rows.cs:597-625`、`:684-693`）。
- 两处容器主题改成 `<Setter Property="Margin" Value="{Binding RowContainerMargin}" />`
  （`MainWindow.axaml:536`、`:2609`）。
- 可行性：本机 `Avalonia.Base.dll` 12.1.4 的 `Avalonia.Styling.Setter` 带
  `ISetterInstance SetBinding(StyleInstance, AvaloniaObject, BindingBase)`（反射核实），
  主题 setter 可以承载绑定；若编译绑定报缺少 `x:DataType`，改用 `{ReflectionBinding RowContainerMargin}`。
- 12 与 `CoaxSpaceLg` 保持同步：当前两处容器主题已硬编码 12，注释也写明 Thickness 内不能嵌 DynamicResource。

### 3.2 备选：行距下沉到模板

- 容器 Margin 改 0；`App.axaml` 四类脊柱行根 Grid 的 `Margin="0,0,0,-9"` 改 `3`；
  用户 / 助手气泡根 Border 加 12；`SystemRow` / `LogRow` / `ErrorRow` / `PlanRow` / 权限卡 / elicitation 卡
  按各自样式补 12（`Border.card`、`Border.planRow` 已有 Margin，需要本地覆盖）。
- 行隐藏时随根元素一起消失；改动面大，需要逐模板回归。

### 3.3 不推荐：从 `DisplayRows` 摘除隐藏行

- 宿主展开时要按原位置插回，涉及索引维护与重入；`DisplayRows` 的顺序同时被回放、锚定和历史窗口使用。

### 3.4 实施与验收（2026-12-07）

- `TranscriptRow.ContainerMargin` 虚属性（默认 `0,0,0,12`）在 `ViewModels/Rows.cs:77`；
  `ThoughtRow` 在 `IsVisibleInTranscript == false` 时返回 `default`（`Rows.cs:626-627`），
  并在 `Absorb` / `ReleaseHost` / `OnHostPropertyChanged` / `OnFoldModeChanged` 一起通知。
- 两处容器主题改为 `Setter Property="Margin" Value="{ReflectionBinding ContainerMargin}"`
  （`Views/MainWindow.axaml:536`、`:2609`）。编译绑定按最近 `x:DataType` 解析，因此用 `ReflectionBinding`。
- 布局树（`coax-hist13/83d-load-earlier.tree.txt`）：会话流 29 个行容器，28 个相邻步长里 25 个为 27px；
  其余 3 个为 0，都是隐藏思考行与下一可见行落在同一 `y`
  （高 0、行距 0；例：`ContentPresenter [0,27 408x0]` 后紧跟 `ContentPresenter [0,27 408x15]`）。
- 截图 OCR（`coax-hist13/83-replay-top.png`）：前 10 行行顶 y = 129、157、184、210、238、265、290、319、347、372，
  相邻差 25–29，均值 26.9。
- 用户截图（945×639）的脊柱珠子中心步长 38/28 交替；与「可见行 27 + 隐藏行 12」的 39/27 同量级
  （±1px 采样误差）。即修复前的可见症状。
- `build.ps1 -Tests`：551 passed / 0 failed；`build.ps1 -Dev -Fast`：0 Warning / 0 Error。
- 未做：worker transcript 的截图 A/B（两处容器主题同源，结构相同）。

## 4. 验收口径

- 复现场景：思考 → 工具 run → 回合结束（思考 Collapsed 且被批行吞并）→ 收起批行。
  批行与下一可见行之间应为 27px 脊柱节拍；布局树里不应出现高度 12、子 Grid 隐藏的 `ContentPresenter`；
  隐藏思考行的容器槽高应为 0。
- 截图像素：两珠之间不再出现「只有左轨、没有内容」的空白带。
- 主会话与 worker 会话各验一次。
- 回归：可见脊柱行间距仍 27（24 内容 + 3），消息气泡间 12；滚动锚定、真实末尾判定、历史窗口不受影响
  （虚拟化 extent 只减少隐藏行的 12px/行）。
- 现有 `COAX_PROBE_FOLD=1` 的 mock 场景复现不了：它唯一的思考停在 Preview 且未被吞并
  （`70-fold.probe.txt:6` `visible=True`）。需要新增「思考 → 工具 run → 关批行 → 思考收起」探针场景，
  或用 `-LoadSession` 回放含思考 / 工具交替的真实会话。

## 5. 未验证

- 截图中隐藏思考的精确条数按 107px / 12px 推为 9 条，未从该会话的行模型直接核对。
- 真实 Grok 回合里思考段与工具批的分组细节（哪些思考会被同一批行吞并）未逐事件回放。
- worker transcript 的同类空白未用截图取证。
- 修复后的视觉差异（12px → 0）未做改动前后同位置像素对照，本轮按要求未改代码。

## 6. 落点清单

| 文件 | 位置 | 现有行为 |
|---|---|---|
| `desktop/Coax.Desktop/Views/MainWindow.axaml` | 533–537 | 主会话行容器 `ContentPresenter` Margin 12 |
| `desktop/Coax.Desktop/Views/MainWindow.axaml` | 2605–2610 | worker 会话行容器 Margin 12 |
| `desktop/Coax.Desktop/ViewModels/Rows.cs` | 33–65 | `TranscriptRow` 基类，无行距属性 |
| `desktop/Coax.Desktop/ViewModels/Rows.cs` | 594–625 / 684–693 | `IsVisibleInTranscript` 与吞并 / 收合通知 |
| `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.cs` | 4246–4275 | 折叠思考吞并到批行 |
| `desktop/Coax.Desktop/App.axaml` | 298–299 / 340 / 465 / 547 | 四类脊柱行根 Grid 的 `-9` 行内边距 |
