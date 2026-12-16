# MarkdownView：纯 TextLayout 单控件 Markdown 渲染（2026-12-16）

> 状态：已完成（2026-12-16 归档）。实现已落地：`Controls/MarkdownView.cs` 单控件自绘，旧 `MarkdownBlock` 已删除，全部宿主改挂 `MarkdownView`。`md-cards` 5/5 与 `selection` 2/2 已留档（§7.5）；内存 A/B 与 `-Live` 目视尚未取证，缺口记入 `docs/design/BACKLOG.md` §3。
> 需求原话：「参考 https://github.com/centwon/AvaloniaRichEditor，写一个 TODO 文档：
> 纯 TextLayout 路线实现 MarkdownView，需要保留现有的所有完整功能」。
> 基线：`D:\SDK\COAX` 工作树（2026-12-16，HEAD `f442961` + 未提交改动），Avalonia 12.1.4 / net10.0。

## 0. 结论摘要

1. **可行**。参考项目用同一套 Avalonia 文本栈写出了完整富文本文档控件：文档模型、每个段落一个 `TextLayout`、
   自建 `ITextSource`、增量排版缓存、块级测量 / 绘制 / 命中 / 选区 / 自动化节点全部自实现。
2. 目标形态：每条输出 / 思考正文是 **一个** `MarkdownView : Control`。文本一律由 `TextLayout` 整形并绘制；
   行内公式以 `DrawableTextRun` 进入排版；代码底、表格网格、图片、块公式、Mermaid、JSON 卡由同一控件
   在 `Render` 里用 `DrawingContext` 画出。**不产生任何子控件**（`SelectableTextBlock` / `Button` /
   `ScrollViewer` / `Border` / `Grid` 全部移除）。
3. 工作重心在控件层：排版缓存、命中、选区、复制、横向 / 纵向内部滚动、代码复制按钮、
   图片灯箱、无障碍都需要重写。解析器可从当前 `MarkdownBlock.cs` 原样抽出，并用现有探针做等价对账。
4. 选区必须升级为「跨目标」模型：`MarkdownView` 内部块与 `SelectableTextBlock`（折叠用户提示、纯文本续段、
   raw markdown）仍是同一会话流里的连续选区，`TranscriptSelection` 改为面向 `ITranscriptTextTarget` 的协调器。
5. 分 M0–M7 八批；每批保留旧 `MarkdownBlock` 路径，开关 `COAX_MARKDOWN_VIEW=0/1`，全部探针 / 单测 /
   内存口径通过后才删旧实现。

## 1. 范围与目标

### 1.1 目标

| 目标 | 判定 |
|---|---|
| 单控件 | 一条输出的视觉树里只有一个 `MarkdownView`，`GetVisualDescendants()` 不再出现文本子控件 |
| 纯 TextLayout | 所有文字（段落、标题、列表、引用、代码、表格单元、JSON 树）都由 `TextLayout` 整形与绘制 |
| 功能保全 | 本文 §5 的现有功能逐项保留，验收方式逐项给出 |
| 交互保全 | 拖选 / Shift 点选 / 双击选词 / 三击选块 / Ctrl+A / Ctrl+C / 右键菜单 / 边缘自动滚动 / 链接与文件引用点击 / 图片灯箱 / 代码复制 / 宽表滚动 |
| 流式保全 | PF4 尾部复用、增量追加、分片解析、取消代际、探针对账 |
| 内存护栏 | 只整形可见块；高度缓存与排版缓存分离；缓存有上限并在每帧回收；不出现视口外 `TextLayout` 常驻 |

### 1.2 非目标

- 不做编辑：无光标、无 IME、无撤销、无输入、无拖拽改块。参考项目的编辑面一律不落地。
- 不做分页 / 打印 / PDF / HTML / RTF / `.flow` 导入导出。
- 不扩 Markdown 语法：只覆盖当前 `MarkdownBlock` 已支持的子集（§2）。
- 不改行模型与流式协议：`Rows.cs` 的 `Text` / `DisplayMarkdown` / `PreviewMarkdown` 切片口径不变。
- 不引入第三方包：参考项目只作架构参考，不 vendoring；其依赖 `HtmlAgilityPack` 与本路线无关。

## 2. 参考项目分析（centwon/AvaloniaRichEditor）

来源：GitHub `main` 分支，2026-12-16 读取（491 commits，MIT，net10.0，Avalonia 12.1.0+）。

| 参考实现 | 位置 | 本路线是否采用 |
|---|---|---|
| 文档模型 `FlowDocument.Blocks`（段落 / 表格 / 图片 / 分隔线） | `src/AvaloniaRichEditor/Documents/` | 采用「解析后的只读块模型」思路，模型更小（§4.1） |
| 每段落一个 `TextLayout`，自建 `ITextSource` 把 `Run` / 行内图片 / 行内表格喂给排版 | `Controls/RichEditor.cs`：`BuildTextLayout` / `CreateTextLayout` / `ParagraphTextSource` / `ImageTextRun` / `TableTextRun` | **核心采用**：行内公式用 `DrawableTextRun` 进入文字流 |
| 排版缓存：段落签名 + 宽度 + 前景色为键，可信通道跳过重哈希，每帧 LRU 回收 | `RichEditor.cs`：`LayoutEntry` / `_layoutCache` / `TrimLayoutCache` / `_trustLayoutCache` | 采用，键改为「块内容签名 + 宽度 + 主题戳」 |
| 高度缓存与排版缓存分离（测量只要高度，不留 `TextLayout`） | `RichEditor.cs`：`HeightEntry` / `_heightCache` / `ParagraphHeight` | 采用 |
| 块起点表 + 二分裁剪：测量 / 绘制 / 命中共享块几何 | `RichEditor.Rendering.cs`：`_blockStarts` / `MeasureContentHeight` / `DrawDocumentBlocks` | 采用 |
| 绘制裁剪：视口外块只推进 y、不产生绘制命令 | 同上 | 采用（行级虚拟化之上的行内裁剪） |
| 选区：`HitTestTextRange` 取矩形后自绘，`SelectionBrush` 半透明填充 | `RichEditor.Rendering.cs`：`DrawSelectionHighlight` 调用点 | 采用 |
| 自动化节点 `RichEditorAutomationPeer`（`IValueProvider`） | `Controls/RichEditor.cs` / `AutomationPeer` | 采用「文本型 peer」思路；选区范围模式 Avalonia 公共模型没有，按参考同样降级 |
| 图片显示缓存 / 插入 / 拖拽改尺寸 | `Controls/Images.cs` / `ImageDisplayCache` | 只借鉴解码缓存；不采用编辑态手柄 |
| 表格：合并单元格、嵌套、行内表、拖拽列宽 | `Controls/Tables.cs` / `LayoutTable` | 只借鉴网格几何；当前 Markdown 表格是简单网格 |
| 光标 / IME / 撤销 / 分页 / 查找替换 / 剪贴板富文本 | 其余 partial | 不采用 |

**参考项目的关键约束**（同样适用于我们）：

- `TextLayout.Draw(DrawingContext, Point)`、`HitTestTextPosition`、`HitTestTextRange` 是自绘文字的全部基础；
  选区不是控件能力，必须自己画。
- 排版是主要成本；缓存必须同时有「宽度键」和「内容签」，并在视口外及时丢弃。
- 自绘控件用 `AutomationPeer` 暴露文本；没有公共文本范围模式可复用。

## 3. 现状基线（工作树核实）

### 3.1 渲染入口

`MarkdownBlock`（`desktop/Coax.Desktop/Controls/MarkdownBlock.cs`，`ContentControl` + `StackPanel`）在一个
`Text` 下按块级语法创建**多个子控件**：

| 内容 | 现有实现 | 锚点 |
|---|---|---|
| 段落 | `SelectableTextBlock` + `Inlines` | `FlushParagraph`：293–328 |
| 标题 H1–H6 | `SelectableTextBlock` + `mdH1..mdH6` | 428–446 |
| 无序 / 有序 / 任务列表 | 符号 `TextBlock` + 正文 `TextBlock`，`indent*4` | `BuildBullet`：778–807 |
| 引用 | `Border.mdQuote` + `SelectableTextBlock.mdQuoteText` | 460–475 |
| 分隔线 | `Border.mdRule`（1px） | 477–482 |
| 代码围栏 | `Border.mdCode` + 头部 `Grid`（语言 + 复制 `Button`）+ 横向 `ScrollViewer`；短围栏 `SelectableTextBlock` 逐 token 着色，长围栏 `CodeText` | 556–672 |
| 表格 | `Border.mdTable` + `Grid` + 每格 `Border.mdTableCellBox` + `SelectableTextBlock`；≥5 列再套横向 `ScrollViewer` | 816–878 |
| 图片 | `Panel` + `AspectImage`（宽高比占位、异步解码、alt 回退、点击灯箱） | 917–1136 |
| 块公式 / 行内公式 | `MathView`（行内用 `InlineUIContainer`） | 1204–1226、586–601 |
| Mermaid | `MermaidView` | 566–585 |
| JSON 卡 | `JsonCard`（头 + 复制 + `JsonTree` + 内部 `ScrollViewer` 340px） | 556–566、`JsonCard.cs` |
| 行内 code / 粗体 / 斜体 / 删除线 / 链接 / 文件引用 | `Run` + 弱表 `FileRefs` / `LinkTargets` | 1192–1366 |

### 3.2 行为与协议

| 能力 | 现状 | 锚点 |
|---|---|---|
| ANSI 剥离 | `AnsiText.Strip` | 200 |
| PF4 尾部复用 | 旧文本是新文本前缀且未封口时，复用末尾段落控件，只重解析尾部 | 203–223 |
| 增量追加 | 旧文本以 `\n\n` 收尾时只解析新增行 | 229–253 |
| 分片解析 | 首装 >2000 行、追加 >400 行走 `UiWorkScheduler.Ui` background 档；20 行 / 5 ms 一片；代际取消 | 48–66、529–553 |
| 计数 | `FullParses` / `AppendedParses`（探针读取） | 89–92 |
| 图片解码 | 共享 `ImageDecoder` 解码到 `AgentContentPolicy.DecodeWidth`；离屏取消并归还租约；灯箱同路径 | 1101–1136 |
| 文件引用 / 链接 | `TextLayout.HitTestPoint` → `Run` 弱表；`FileRefInvoked` 冒泡；http/https/mailto 走 Launcher | 119–142、718–745 |
| 选区 | 宿主级 `TranscriptSelection`：只收集 `SelectableTextBlock`；首尾块 + 中间整块；Shift 点、双击选词、三击选块、边缘自动滚动 | `TranscriptSelection.cs` 全文 |
| 选区外观 | `CoaxTextSelection`（`editor.selectionBackground` 80%），只改底色 | `CoaxControls.axaml` 4633 附近 |
| 右键菜单 | 复制 / 全选 | `TranscriptSelection.BuildMenu` |
| 复制 | 块间 `\n`；代码围栏补三反引号的规则尚未实现（设计 §11-7 承诺） | `SelectedText` 85–95 |
| 折叠预览 | `TailClipHost` 对 `MarkdownBlock` 的测量高度做尾部裁剪；思考切片在 `Rows.cs` 侧完成 | `TailClipHost.cs`、`ThoughtPreviewTests.cs` |

### 3.3 失败面（本路线要消除的）

- 列表正文是 `TextBlock`，跨块选区跳过列表（2026-12-16 用户截图实证）。
- 跨块选区必须自建控制器；块内 `SelectableTextBlock` 与块间控制器两套选中状态。
- 展开行的控件数随块数线性增长（表格每格一个控件；代码每 token 一个 `Run`）。
- 每个块都要走一次 Avalonia 布局 / 样式 / 绑定；行内边距、圆角、背景由容器实现，视觉层级多。

## 4. 目标架构

### 4.1 公共面（drop-in）

```csharp
public sealed class MarkdownView : Control
{
    public static readonly StyledProperty<string?> TextProperty;      // 与 MarkdownBlock 同名同语义
    public static readonly StyledProperty<string?> BasePathProperty;  // 图片相对路径基准
    public static readonly RoutedEvent<FileRefEventArgs> FileRefInvokedEvent; // 事件类型沿用

    // 探针 / 测试读取
    internal int BlockCount { get; }
    internal double ContentHeight { get; }
    internal string SelectedText { get; }
    internal string PlainText { get; }          // 块顺序拼接，供 G3 增量 / 整篇对账
    internal IReadOnlyList<BlockProbe> ProbeBlocks { get; }

    // 选区（供 TranscriptSelection 协调器调用）
    internal int SelectBlockCount { get; }
    internal bool TryHit(Point viewPoint, out TextTargetHit hit);
    internal void ApplySelection(TextTargetHit anchor, TextTargetHit focus);
    internal void ClearSelection();
    internal void SelectAll();
    internal Task<bool> CopyAsync();
}
```

- 7 处 XAML 引用（`App.axaml` 242 / 302 / 306 / 355 / 492 / 691、`FileViewerPanel.axaml` 160）从 M1 起分批切到
  `MarkdownView`，M7 完成全部切换；旧 `MarkdownBlock` 保留到 M7 删除。
- `FileRefEventArgs` 与窗口 `OnMarkdownFileRef` 的接线不变。

### 4.2 解析与模型（`Services/MarkdownParser.cs`，从 MarkdownBlock 抽出）

```text
MarkdownDocument { IReadOnlyList<MdBlock> Blocks; }
MdBlock = Paragraph | Heading(level) | ListItem(marker, indent, taskState) | Quote
        | CodeFence(language, code) | Table(rows) | Image(alt, source) | Rule
        | MathBlock(latex) | MermaidBlock(source) | JsonBlock(raw)
Inline  = TextRun(text, style) | InlineMath(latex) | LineBreak
```

- 语法规则**逐条照搬**当前 `ProcessLines` / `AppendInlines` / `TryParseImage` / `IsBullet` / `IsOrdered` /
  `SplitCells` / `IsSeparatorCell`，不顺手改语义（包括未闭合 `$$` 回退、JSON 卡判定、行内图片降级 alt）。
- 解析产物不可变；流式追加时只替换末尾块或追加块，保留已解析前缀（对齐现 PF4 / 增量路径）。
- 单测：`MarkdownParserTests` 对现有夹具给出块序列快照；与旧实现做同文本对账（探针 `G3`）。

### 4.3 排版

- **一个段落 / 列表正文 / 标题 / 引用 / 表格单元 = 一个 `TextLayout`**；列表符号作为首行 run 或独立前置图形，
  不再拆控件。任务列表符号（☐/☑）作为 run 绘制。
- 自建 `MarkdownTextSource : ITextSource`，由 `LayoutSegment` 列表构造：
  - 文本段 → `TextCharacters` + `GenericTextRunProperties`（字体、字号、粗细、斜体、删除线、颜色、行内 code 背景）。
  - 行内公式 → `InlineMathRun : DrawableTextRun`（长度 1，占位符 `U+FFFC`；`Size` 用 `MathView` 的排版盒；
    `Baseline` 居中；`Draw` 调公式盒的绘制）。这样公式随文字流换行、参与选区矩形。
- `GenericTextParagraphProperties`：`Wrap`、主题行高（13px 字号、1.6 行高 = 20.8px）、对齐左、`FlowDirection` 跟随。
- 标题：字号 / `FontWeight` 由 `mdH1..mdH6` 资源解析到 run 属性；正文 13px。
- 表格：先算列宽（星列或宽表固定 168px 下限），再对每格建 `TextLayout` 取行高，最后得到网格几何。
- 代码围栏：等宽字体、`NoWrap`；横向偏移由控件维护（见 §4.5）；短围栏 token run，长围栏沿用
  `CodeText` 的三层节流算法（`DeferredRebuildChars` / `ChunkedHighlightChars` / `HighlightMaxChars`），
  但产物直接是 run 列表而不是子控件。

### 4.4 缓存与测量

| 缓存 | 键 | 值 | 生命周期 |
|---|---|---|---|
| 解析缓存 | `Text` 前缀 / 代际 | `MarkdownDocument` | 文本变化时增量或重建 |
| 排版缓存 | 块身份 + 内容签名 + 宽度 + 主题戳 | `TextLayout` | 只保留最近使用（LRU 上限，每帧回收） |
| 高度缓存 | 块身份 + 内容签名 + 宽度 | `double` | `ConditionalWeakTable`，块删除即回收 |
| 表格几何 | 表块 + 宽度 + 签名 | 列宽 / 行高 / 单元 origin | 同上 |
| 图片 | 路径 + 解码宽度 | 位图 + 租约 | 与现 `ImageDecoder` 共享 |

- `MeasureOverride` 只走高度缓存与块起点表；除非块进入视口或命中测试，不保留 `TextLayout`。
- 块起点表用于 `Measure` / `Render` / 命中二分；宽度变化重建表。
- 每帧结束按 `renderStamp` 回收排版缓存，上限与参考一致（先用 `LayoutKeep=256`、`TrimSlack=128`，
  实测后按 Coax 行规模调整）。

### 4.5 绘制

`Render(DrawingContext)` 单遍块走：

| 块 | 绘制 |
|---|---|
| 段落 / 标题 / 引用正文 | `TextLayout.Draw`；引用左侧 2px 竖线与内边距 |
| 列表 | 符号 run / 图形 + 正文 layout；嵌套缩进 |
| 代码围栏 | 圆角底、头部条、语言名、复制按钮（命中区 + hover）、代码 `TextLayout`；超宽裁剪 + 横向偏移 |
| 表格 | 外框、表头底色、单元格边框、单元格 `TextLayout`；宽表横向偏移 |
| 图片 | 占位框 / 位图（保持现宽高比、96–420px 高度夹取）；alt 回退 |
| 块公式 / Mermaid | 复用 `MathView` / `MermaidView` 的排版与 `Render` 逻辑（抽成可外部调用的绘制原语） |
| JSON 卡 | 头部条 + 形状元信息 + 复制按钮 + YAML 形状树（run 树）+ 340px 裁剪 + 内部纵向滚动 + 截断提示 |
| 分隔线 | 1px 线 |

- 颜色 / 字号 / 圆角一律读主题资源（`mdText`、`mdH1..H6`、`mdCode`、`mdTable`、`mdQuote`、`mdJson*`、
  `mdBullet`、`mdTask`、`mdImageAlt`、`CoaxTextSelection` 等）；控件内不写死色值。
- 主题切换：资源变化后失效画笔缓存与全部 `TextLayout`（run 前景色 / 字体进入排版）。
- 文字抗锯齿 / hinting：必须与现 `TextBlock` 同口径。M0 用现有像素探针核 `R−B` 标准差（参考 3–6），
  必要时对自绘控件显式设置 `TextOptions`（`CoaxTextRender` 同源）。

### 4.6 命中与交互

| 交互 | 实现 |
|---|---|
| 文件引用 / 链接 | `TextLayout.HitTestPoint` → 字符位置 → run 弱表 → 事件 / Launcher；手型光标按悬停 run 切换 |
| 拖选 | 锚点 / 焦点 = （块号，字符偏移）；跨块时首尾部分选、中间整块 |
| Shift + 点击 | 从既有锚点扩选 |
| 双击 | 选词（沿用现 `IsWordChar` 规则） |
| 三击 | 选整块 |
| 边缘自动滚动 | 视口边缘 28px、步长 18px、40ms；沿用现参数，宿主滚动通道不变 |
| 右键菜单 | 复制 / 全选；`copy.IsEnabled = HasSelection` |
| Ctrl+C / Ctrl+A | 控件获得焦点时接管；复制失败按 `CLIPBRD_E_CANT_OPEN` 返回 false |
| 代码复制按钮 | 绘制按钮 + hover + 按下；成功后文案「已复制」，失败「复制失败」（与现实现一致）；内部虚拟焦点（Tab / Shift+Tab / Enter / Space） |
| 宽表 / 宽公式 | 悬停块内滚轮横向偏移；绘制细滚动条；偏移随宽度重建归零 |
| JSON 卡 | 悬停滚轮纵向偏移，上限 340px；偏移随文本变化归零 |
| 图片 | 点击打开 `ImageLightbox`；命中矩形由绘制阶段登记 |

### 4.7 选区与跨目标协调

新增接口，`TranscriptSelection` 从「直接改 `SelectableTextBlock`」改为协调器：

```csharp
internal interface ITranscriptTextTarget
{
    int BlockCount { get; }
    bool TryHit(Point hostPoint, out TextTargetHit hit);
    void ApplySelection(TextTargetHit anchor, TextTargetHit focus);
    void ClearSelection();
    string GetSelectedText();
    Rect? GetBlockRect(int blockIndex); // 自动滚动与探针用
}
```

- 适配器 1：`MarkdownView`（块序 = 视觉顺序：段落 / 列表正文 / 代码 / 表格单元行优先 / 图片 alt …）。
- 适配器 2：`SelectableTextBlock`（折叠用户提示 `promptPreview`、`TailPlainRest`、`rawMarkdown`）。
- 控件顺序仍由 `TranscriptSelection` 收集（可视树顺序）；首尾目标内部分选、跨目标时中间目标整块。
- 复制：目标间 `\n`；代码围栏被完整覆盖时补带语言标识的三反引号（设计 §11-7，当前缺口，本路线一并实现）。
- 流式追加 / 切会话 / 虚拟化回收时清空选区（沿用现规则）。
- `PointerSelecting` 语义保留：选区拖拽期间抑制文件引用点击。
- 滚动条按下豁免、按钮 / `TextBox` 豁免保留。

### 4.8 无障碍与焦点

- `MarkdownViewAutomationPeer : ControlAutomationPeer`：
  - `AutomationControlType.Text`（或 `Document`，M6 与参考对齐后定）；
  - `GetNameCore` 返回当前块文本的受限摘要（避免 40K 字整体成为 Name）；
  - 复制按钮 / 链接以虚子节点暴露 Invoke（`AutomationPeer.GetChildrenCore`），否则按参考降级为控件级文本。
- 控件本身 `Focusable=true`，仅在存在选区或内部虚拟焦点时显示焦点环；不影响现有键盘路由。
- Tab 顺序：只在本控件内部虚拟焦点（复制按钮）之间移动，不插入真实子控件。

### 4.9 流式

- 解析：保留 PF4 / 增量追加 / 分片解析与代际取消；产物改为模型，尾部复用从「复用控件」变成
  「保留尾部块身份与排版缓存」。
- 排版：新增 / 变化的块在下一帧测量；未变化块直接复用缓存（签名 + 宽度命中）。
- 探针：`FullParses` / `AppendedParses` 等价计数保留；`G3` 的流式 / 一次成型文本对账改用 `PlainText`。
- 选区：内容到达即清空（沿用现规则）；滚动跟随由宿主负责。

### 4.10 图片生命周期

- `MarkdownView` 持有块级图片的位图租约；`Text` 变化 / 离树 / 窗口关闭时取消解码、归还租约。
- 共享 `ImageDecoder` 缓存与 `NoteOffscreenDecode` 口径不变。
- 灯箱路径不变（`ImageLightbox.Show`）。

## 5. 功能保全矩阵

| # | 现有功能 | 新实现 | 验收 |
|---|---|---|---|
| 1 | ANSI 剥离 | 解析前 `AnsiText.Strip` | 单测：含 SGR 的夹具与旧实现同文本 |
| 2 | 段落 / 空行分段 | `Paragraph` 块 + layout | 截图 + `PlainText` 对账 |
| 3 | H1–H6 标题字号 / 字重 / 间距 | 标题 run 属性来自 `mdH*` 资源 | `markdown` 探针读字号；截图 |
| 4 | 无序 / 有序 / 任务列表、嵌套缩进 | `ListItem` 块 + 符号 run | 截图 + 选区覆盖列表 |
| 5 | 引用块竖线 / 文字色 | 块绘制 + run 色 | 截图 + 样式转储 |
| 6 | 分隔线 | 1px 线 | 截图 |
| 7 | 代码围栏：语言头、复制、横向滚动 | 自绘底 / 头 / 命中区 / 偏移 | `md-cards` 截图 + 复制点击探针 |
| 8 | 短围栏 token 着色；长围栏分片 / 跳过着色 | run 列表；沿用 `CodeText` 阈值 | 截图 + 计数探针 |
| 9 | 表格：表头、分隔行、转义竖线、宽表横向滚动、铺满宽度 | 网格几何 + 单元格 layout | `md-cards` 断言（filled / table 宽度） |
| 10 | 块级图片：占位比例、解码宽度、alt 回退、内容策略拒绝、灯箱 | 自绘位图 + 命中矩形 | 截图 + 点击探针 |
| 11 | 行内图片降级 alt | run | 单测 |
| 12 | 行内公式 / 块公式 / 宽公式横向滚动 / 未闭合 `$$` 回退 | `DrawableTextRun` / 块盒 + 偏移 | 公式夹具截图 + layout 摘要 |
| 13 | Mermaid flowchart / sequence | 复用 `MermaidView` 排版与绘制 | 截图 + 节点计数探针 |
| 14 | JSON 卡：头、元信息、复制、树、340px 裁剪、截断提示；裸 JSON 段落 / 空语言围栏判定 | 自绘头 + run 树 + 内部滚动 | `md-cards` + 截图 |
| 15 | 行内 code / 粗体 / 斜体 / 删除线 / 链接 / 文件引用 | run 属性 + 弱表 | 单测 + 点击探针 |
| 16 | 文件引用点击开文件 / 链接开浏览器 | 命中 + 事件 | `selection` 探针扩展 |
| 17 | 跨块拖选、Shift 点、双击、三击、边缘自动滚动 | 自建选区模型 | `selection` 探针全量 |
| 18 | Ctrl+A / Ctrl+C / 右键菜单 / 剪贴板失败处理 | 控件接管 | `selection` 剪贴板 round-trip |
| 19 | 代码块完整覆盖补围栏（设计承诺） | 复制格式 | 单测 + 剪贴板探针 |
| 20 | 选区内点击不打开文件 | `PointerSelecting` | `selection` 探针 |
| 21 | PF4 尾部复用 / 增量追加 / 分片解析 | 模型 + 缓存 | `a11y` 探针 G1 / G2 / G3 |
| 22 | 折叠预览裁剪（`TailClipHost`） | 同测量接口 | `fold` 探针 35 项 |
| 23 | 主题 / 字体 / 反锯齿 | 资源读取 + TextOptions | 截图 + `R−B` 标准差 |
| 24 | 无障碍文本 | `MarkdownViewAutomationPeer` | `a11y` / `AccessibilityNames` 探针 |
| 25 | 所有 Markdown 宿主（输出 / 思考 / 工具正文 / 摘要 / 文件预览 / 用户全文） | 全部替换 | 7 处 XAML + 截图 |

## 6. 分批实施

| 批次 | 内容 | 完成判定 |
|---|---|---|
| M0 spike | 抽解析器；单段落 / 列表 / 引用 / 行内公式 → `TextLayout`；自绘 + 测量 + 命中 + 选区矩形；AA 对照 | 固定夹具可交互；字号 / 行高 / 抗锯齿与现控件一致；记录单行排版成本 |
| M1 核心文本 | 段落 / 标题 / 列表 / 引用 / 分隔线；样式资源；高度缓存；`MarkdownView` 切 3 处简单宿主（助手正文 / 思考 / 文件预览） | `md-cards` 截图与旧实现逐块对照；`PlainText` 相等 |
| M2 行内 | 链接 / 文件引用 / 行内 code / 粗体 / 斜体 / 删除线 / 行内公式；命中与光标 | 点击探针；`selection` 单段拖选 |
| M3 代码围栏 | 自绘头 / 复制 / 横向偏移；`CodeText` 节流算法移植；长围栏回退 | 截图 + 复制点击 + 长围栏探针 |
| M4 表格 | 网格几何、宽表偏移、铺满宽度、单元行优先块序 | `md-cards` 断言全绿 |
| M5 非文本块 | 图片 / 块公式 / Mermaid / JSON 卡；灯箱；解码租约 | 截图 + 节点计数 + 灯箱点击 |
| M6 选区与协调器 | `ITranscriptTextTarget`；`TranscriptSelection` 改写；复制格式；右键；边缘滚动 | `selection` 全量 + worker 会话 + Ctrl+A/C |
| M7 流式与收口 | PF4 / 增量 / 分片；内存 A/B；7 处 XAML 全切；删旧 `MarkdownBlock`；探针 / 单测 / 文档 | 全量探针、单测、内存口径、真实 `-Live` 目视 |

每批默认验证止于 `build.ps1 -Dev -Fast`；探针只在批次验收时跑。M0–M6 期间保留
`COAX_MARKDOWN_VIEW=0` 回退到旧实现，M7 删除开关与旧类。

## 7. 验收

### 7.1 真实宿主探针

| 命令 | 断言 |
|---|---|
| `pwsh -File scripts/agent/probe.ps1 shot selection -Full` | 跨块拖选、中间块整块、列表不再跳过、表格单元顺序、代码块覆盖复制补围栏、剪贴板 round-trip、滚动条豁免、边缘自动滚动；主会话与 worker 会话两处挂载都回归 |
| `pwsh -File scripts/agent/probe.ps1 shot md-cards -Full` | 表格铺满、JSON 卡、图片占位、Mermaid / 公式盒子 |
| `pwsh -File scripts/agent/probe.ps1 shot fold -Full` / `fold-restart` | 35 项折叠 / 滚动时序不回退；标题枚举改走 `MarkdownView.ProbeBlocks` |
| `COAX_PROBE_MARKDOWN`（fold 探针内的文件查看器段落） | H4–H6 字号 / 位置读数改走新 API |
| `pwsh -File scripts/agent/probe.ps1 shot a11y -Full` | G1 长文档分片、G2 调度档次、G3 流式 / 整篇 `PlainText` 相等、G6 字号、G7 无障碍命名 |
| `pwsh -File scripts/agent/probe.ps1 shot compaction -Full` | 压缩卡内的列表 / 代码 / 表格字号与渲染不回退 |
| `pwsh -File scripts/agent/probe.ps1 shot sessions -Full` / `chat-column -Full` | 会话流列宽与消息行宿主全量回归 |

### 7.2 单测

- `MarkdownParserTests`：现有语法逐条快照；与旧 `MarkdownBlock` 文本对账。
- `MarkdownViewLayoutTests`：宽度变化失效；高度缓存与排版缓存一致；LRU 上限；视口外不留 `TextLayout`。
- `MarkdownSelectionTests`：锚点 / 焦点 / 中间整块 / 词 / 块 / 表格单元序 / 复制格式。
- `MarkdownStreamingTests`：前缀追加、尾部复用、代际取消。
- 现有 `ThoughtPreviewTests`（切片输入）与 `MarkdownSyntaxTests` 保持通过。

### 7.3 性能与内存

| 口径 | 要求 |
|---|---|
| 进程内存 | 三条真实 Grok 会话的 agent 运行时峰值专用字节不高于旧实现（同位置 A/B，5 次中位 + MAD），按项目内存验收口径（峰值 private commit，只算 agent 运行时） |
| 首帧 / 展开 | 长行首次展开不出现 >100ms 的整帧；分片解析档位不降 |
| 滚动帧 | 会话流滚动帧耗不高于旧实现；可见块外不整形 |
| 空闲 CPU | 无统计 / 悬停以外的常驻定时器；空闲 CPU 不高于旧实现 |
| 分配 | `Render` 内不逐帧分配画笔 / 笔 / 列表（缓存复用） |

### 7.4 视觉

- 段落 / 标题 / 列表 / 引用 / 代码 / 表格 / 图片 / 公式 / Mermaid / JSON 各一张改动前后同位置对照图。
- 选区色像素采样等于 `CoaxTextSelection`；空白区、列表、表格单元不出现选区断层。
- 字体反锯齿：字素 `R−B` 标准差在参考带（3–6）。
- 真机 `-Live` 长会话目视一轮（含思考折叠 / 展开）。

### 7.5 本轮取证（2026-12-16）

- `pwsh -File scripts/agent/probe.ps1 shot md-cards -Full`：5/5 通过（`artifacts\probe-md-cards-r1`），表格铺满、JSON 卡与图片占位有读数。
- `pwsh -File scripts/agent/probe.ps1 shot selection -Full`：2/2 通过（`artifacts\probe-selection-r3`）。探针自身修了两处：文本目标在自绘 `MarkdownView` 上兜底；`PointerSelecting` 采样移到按下并移动之后（按下瞬间恒为 false）。
- 未跑：`fold` / `a11y` / `compaction` / `sessions` / `chat-column` 全量回归；§7.3 内存 A/B 与 §7.4 `-Live` 视觉对照、像素采样。

## 8. 风险与未决问题

| 风险 | 影响 | 缓解 |
|---|---|---|
| 排版缓存常驻 | 参考实测每个 layout 约 28–39KB；整篇保留会到百 MB | 高度缓存与排版缓存分离；每帧 LRU；只保留视口 / 命中过的块 |
| 长行整形 | 40K 字行整段整形成本 +2.2 MiB 下界 | 视口内块整形；折叠预览已在 `Rows.cs` 切片；超长行窗口化另行评估 |
| 表格 / 代码交互回归 | 横向滚动、复制、hover 都是新代码 | M3/M4 单独探针批次；旧路径开关可回退 |
| 跨目标选区协调器 | 现有 `TranscriptSelection` 依赖 `SelectableTextBlock` | 接口化适配器；M6 前保持旧路径可用 |
| 文字 AA / hinting | 自绘与 `TextBlock` 不一致会显糊 | M0 先做像素对照；必要时显式 `TextOptions` |
| 无障碍 | 自绘后失去内置文本节点；复制按钮不可 Tab | 自建 peer + 内部虚拟焦点；M6 用 `a11y` 探针验收 |
| 虚拟化交互 | 行回收时控件释放位图 / 选区 | 离树归还租约、清选区；沿用 `TranscriptVirtualizingPanel` |
| NativeAOT | 反射 / 序列化新代码 | 只用 POCO 与现有 API；`build.ps1` AOT 门禁 |

未决问题（实施前逐项拍板）：

1. 表格选区复制格式：沿用「单元整块 + `\n`」还是改成制表符对齐？建议先沿用，避免行为变化。
2. 宽表 / 宽公式内部滚动输入：滚轮横向（建议）与拖动自绘滚动条是否都做？
3. JSON 卡「查看全文」入口是否保留现文案与命中区域？
4. 复制按钮的 Tab 焦点与自动化子节点是否纳入 M6 硬门槛？
5. `MarkdownView` 是否需要保留 `MarkdownBlock` 类型别名一个发布周期？
6. 代码围栏复制补三反引号（设计 §11-7）按「补齐」还是「仅记录」？建议 M6 补齐。

## 9. 参考锚点

| 主题 | 参考位置 |
|---|---|
| 核心控件与排版缓存 | `centwon/AvaloniaRichEditor`：`src/AvaloniaRichEditor/Controls/RichEditor.cs`（`BuildTextLayout` / `CreateTextLayout` / `ParagraphTextSource` / `ImageTextRun` / `TableTextRun`） |
| 测量 / 绘制 / 裁剪 | 同上：`Controls/RichEditor.Rendering.cs`（`MeasureContentHeight` / `_blockStarts` / `DrawDocumentBlocks`） |
| 命中和表格几何 | 同上：`Controls/RichEditor.HitTesting.cs`、`Controls/RichEditor.Tables.cs`（`LayoutTable`） |
| 文档模型 | 同上：`Documents/`（`FlowDocument` / `Paragraph` / `TextRange`） |
| 架构说明 | 同上：`docs/ARCHITECTURE.md` |
| 自动化节点 | 同上：`RichEditorAutomationPeer`（`IValueProvider`） |

| 本仓库现状 | 位置 |
|---|---|
| Markdown 渲染 | `desktop/Coax.Desktop/Controls/MarkdownBlock.cs` |
| 解析工具 | `desktop/Coax.Desktop/Services/MarkdownSyntax.cs`、`FileRefParser`、`AnsiText` |
| 选区协调器 | `desktop/Coax.Desktop/Controls/TranscriptSelection.cs` |
| 代码着色 | `desktop/Coax.Desktop/Controls/CodeText.cs` |
| JSON 卡 / 树 | `desktop/Coax.Desktop/Controls/JsonCard.cs`、`JsonTree.cs` |
| 公式 / Mermaid | `desktop/Coax.Desktop/Controls/MathView.cs`、`MermaidView.cs` |
| 图片解码 / 灯箱 | `desktop/Coax.Desktop/Controls/ImageLightbox.cs`、`Services/ImageDecoder.cs` |
| 行内存结论 | `docs/design/done/2026-12-14-avalonia-row-memory-final-report.md` §7.2 / §7.4 / §12 |
| 选区现状 | `docs/design/done/2026-11-27-coax-ui-refactor.md` §5.3 / §5.4 / §11-7 |
