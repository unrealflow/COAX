# Markdown 渲染对齐 ChatACP（2026-12-28）

把 `MarkdownView` 的行内 / 块级渲染口径对齐 ChatACP 参考端（`D:\SDK\ChatACP_Git\media\acp-chat\shared\markdown.js` +
`messages.css`），并修掉文件页签里「标识符被吃成斜体」的内容损坏。

## 目标与口径

- 内容保真优先：单词内的 `_` 永远按字面输出。ChatACP 的行内强调只认 `*`，不把 `_` 当强调标记；
  `create_session` / `TODO_UNKNOWN_ID` / `snake_case_name` 必须原样显示。
- 关键词高亮口径：正文不做自动关键词高亮；高亮来源只有反引号代码 span（12% 前景 chip + 等宽）。
  与参考端一致，避免对普通英文 / 标识符做猜测性着色。
- 视觉对齐：标题、段落 / 列表间距、链接、行内代码、表格、代码围栏按参考端 CSS 取值。

## 参考端取值（messages.css）

- `code`：`font-size: 0.9em`、`background: color-mix(foreground 12%)`、`padding: 1px 5px`、`border-radius: 3px`；
  颜色走 VS Code webview 默认的 `textPreformat` 暖色（参考端未覆盖 `color`），不是正文白。
- `a`：链接色、无下划线，`hover` 才加下划线。
- 标题：1.28 / 1.14 / 1.06 / 1.0 / 0.96 / 0.92 em，`font-weight: 600`，`margin: 0.65em 0 0.3em`，
  h2 加底部分隔线；h5/h6 不再降成灰色。
- 段落 / 列表：`p { margin: 0.4em 0 }`、`ul/ol { margin: 0.4em 0; padding-left: 1.6em }`、`li { margin: 0.15em 0 }`。
- 表格：外框 + `border-radius: 6px`；单元格 `padding: 5px 10px`；表头 10% 前景底、600 字重；
  分隔行 `:?-+:?`（1 个以上短横线）并映射左 / 中 / 右对齐。
- 代码围栏：表头 4px 内边距 + 24px 复制按钮、语言标签大写 0.78em；正文 10px 12px 内边距。

## 实现

- `Services/MarkdownParser.cs`
  - 行内扫描器重写：`*` 支持 1 / 2 / 3 个分隔符与嵌套（`**a *b* c**`、`***x***` 不再漏星号）；
    `_` 不参与强调；`~~` 删除线保留；反斜杠转义、行尾 `\` 硬换行、普通换行都产 `LineBreak`；
    行内代码不跨行，路径形态仍标记为文件引用。
  - ATX 标题要求 `#` 后有空格，去掉结尾闭合井号；`##标题` 退回段落。
  - GFM 表格：分隔行放宽到 1+ 短横线，`MdTable` 新增 `Alignments`（Left / Center / Right）。
  - 连续 `>` 行合并成一个 `MdQuote`（行间 `LineBreak`），左竖条连续。
- `Controls/MarkdownView.cs`
  - 行内代码：等宽 + 0.9em 字号 + textPreformat 暖色（`CoaxInlineCodeFg #cc9962`）+ 12% 前景圆角 chip
    （`HitTestTextRange` 取字形区域，左右各 4px、上下按字号收窄）；文件引用形态不加 chip，保持链接蓝。
  - 链接：默认无下划线，命中悬停时给整段 run 画下划线（`_hoverLink`）；文件引用同样走悬停。
  - 标题：全部 600 字重、前景色；h2 下方 1px 分隔线。
  - 表格：列对齐落到 `TextAlignment`，表头底 12%、单元格左右内边距 10px、表头 / 正文 11.5 / 11.7px。
  - 列表：标记列按实际标记宽 + 6px 计算，`1.` / `☑` 与正文不再贴死。
  - 代码围栏表头 28px，语言标签与复制按钮按参考端留白。
- `Controls/Markdown/MarkdownHeadingLayout.cs`：标题边距统一上 6 / 下 3（h4+ 4 / 2），权重全部 600。

## 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- 新增 `desktop/Coax.Desktop.Tests/MarkdownAlignmentParserTests.cs`（9 条）：下划线字面、星号嵌套、转义、
  硬换行、标题空格、表格对齐 / 单短横线、引用合并、行内代码不跨行。
  `dotnet test --filter FullyQualifiedName~Markdown`：74/74 通过（含既有 MarkdownView 用例）。
- 真实宿主（隐藏桌面，Release 产物，mock）：`~/.chatacp/AGENT.md`、标识符样例、行内样例、块级样例、
  折行样例各截一张；修复前 `listrecentsessions` / `createsession`（斜体、下划线被吞）→
  修复后原样显示；行内代码 chip、h2 分隔线、表格右对齐、引用连续竖条均已目视确认。
  证据目录 `%TEMP%\coax-md-review\`（`final-agent-md.png`、`v4-blocks.png`、`v3-line1.png` 等）。

## 已知限制

- 悬停链接下划线已实现，隐藏桌面不能注入鼠标移动，未做目视确认（样式已编译进产物）。
- 标题 `letter-spacing: -0.02em` 未实现：Avalonia `TextLayout` 不提供逐段字距。
- 行内代码 chip 用自绘圆角矩形，不能像 HTML 一样把 padding 参与换行；超长 token 的折行位置仍由 `TextLayout` 决定。
- ChatACP 没有引用块 / 任务列表 / 删除线 / 嵌套强调，这些是 Coax 保留的 GFM 能力，样式沿用现有主题。
- 文件页签的自动文件引用仍按 `FileRefParser` 规则着色（蓝色），与链接同色系；这是既有交互，未改分派逻辑。
