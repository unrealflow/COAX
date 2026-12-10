# 2026-12-04 正文文件引用、Grok 工具结果接管与工作区回合快照

> 状态：已完成（2026-12-10 归档）。需求 1 / 2 已落地；需求 3 的回合快照已按 §8「发送时基线 + 完成时 end」实现，`TurnHistoryServiceTests` 覆盖 base/end 配对、恢复守卫与清理；真机取证缺口见 `BACKLOG.md` §3。
> 范围：`desktop/Coax.Desktop` 会话流 / 文件查看器 / 变更台账，`desktop/Coax.Acp` 工具事件解析与反向文件桥。
> 2026-12-07 修订：快照提交时机由「回合结束」改为「用户发送时基线 + 回合完成时 end」；现状、目标与落点见 §8。
> 参考：ChatACP `D:\SDK\ChatACP_Git`（webview `media/acp-chat/shared/markdown.js`、`src/acp-module/ui/fileRef.ts`、
> `src/acp-module/ui/sidebarProvider.ts`）；Grok 返回形状取自本机
> `~/.grok/sessions/D%3A%5CSDK%5CCOAX/<session>/updates.jsonl` 的实际记录。

## 0. 结论摘要

| 需求 | 结论 | 优先级 |
|---|---|---|
| 1. 正文文件路径可点击跳转 | COAX 已有「行内代码路径」与「工具行路径」两条点击链，但只覆盖窄扩展名、只识别反引号内路径，Markdown 链接按整段首个链接处理，行号不落位，找不到时静默。按 ChatACP 的 `FILE_EXTS` + `looksLikeFileRef` + 裸路径 linkify + `parseFileRef` + 工作区回退搜索对齐。 | P0 |
| 2. 不再通过 ACP 接管 Read/Write，改读 Grok 工具结果 | 关闭 ACP 反向文件桥后，从 `tool_call_update` 的 `content`（`text` / `diff`）与 `rawOutput`（`ReadFile.FileContent`）提取路径、读内容、写前/写后内容；同一份结果同时喂 Quick Open、工具行 Diff、变更台账。 | P0 |
| 3. 每轮用户输入记录一次工作区快照，保留 3 天；关闭 ACP 写桥后由它提供 Keep / Undo 基线 | 独立 `GIT_DIR` 影子仓库 + 每轮无父提交 + `refs/turns/<时间戳>` + 过期 ref 后 `gc --prune=now`。只在 Git 工作区启用；只记录文本文件；内置忽略清单与仓库 `.gitignore` 一起生效；工作区外路径只记录，无 Keep / Undo。真实 `.git` 的 refs / index / objects 均不写。 | P1 |

> 2026-12-07 修订：需求 3 的「回合结束后记录」改为「用户发送时先提交基线，回合完成时用 base→end 展示变更」。§4.5 与 §7 的需求 3 部分按旧口径保留作对照；实现以 §8 为准。

## 1. 现状取证

### 1.1 COAX 已有的点击链

| 位置 | 行为 | 限制 |
|---|---|---|
| `desktop/Coax.Desktop/Controls/MarkdownBlock.cs:38` | `FileRefPattern` 识别行内代码里的 `path[:line[-line]]` | 只作用于反引号代码；扩展名表比 ChatACP 窄；不识别正文裸路径 |
| `MarkdownBlock.cs:110` | 点击时按字符位置命中 `Run`，抛 `FileRefInvoked` | 只对 `mdFileRef` 的 `Run` 生效 |
| `MarkdownBlock.cs:605` | `AttachLinkHandler` 给整个 `TextBlock` 挂点击，取 `FirstLinkOf` | 一段多链接只能开第一个；`[文本](相对路径)` 在会话流没有 `BasePath`，会按进程工作目录解析 |
| `MainWindow.axaml.cs:6750` | `OpenFileReference` 去掉 `:line` 后按 `_vm.Cwd` 解析并 `OpenFile` | 行号/列号被丢弃；文件不存在时什么也不做 |
| `ViewModels/FileViewerViewModel.cs:385` | `Open(string path)` 只激活页签并载入 | 没有「打开到第 N 行 / 选中行范围」的 API |
| `ViewModels/MainWindowViewModel.cs:8901` | 工具行点击：`read` 开文件，`edit/write` 开 Diff | 相对路径只按 `Cwd` 拼接，无 `~`、无根相对 Windows 路径处理、无工作区回退搜索 |
| `MainWindowViewModel.cs:8996` | `ResolveToolPath` 处理 `file://` 与绝对/相对路径 | 不调用 `parseFileRef`，不处理 `#L10` |

### 1.2 ChatACP 的基线

`media/acp-chat/shared/markdown.js`：

- `FILE_EXTS` 覆盖 `ts/tsx/js/jsx/mjs/cjs/json/md/mdx/toml/yml/yaml/css/scss/sass/less/html/htm/xml/svg/py/rb/go/rs/java/kt/kts/swift/c/cc/cpp/cxx/h/hh/hpp/cs/php/lua/sh/bash/zsh/fish/ps1/bat/cmd/txt/lock/env/ini/cfg/conf/gitignore/dockerignore/vue/svelte/astro/sql/prisma/graphql/gql`。
- `looksLikeFileRef`：长度 ≤ 200，去掉行号后缀后不含空白 / 引号 / 反引号 / `<>|&;`，且扩展名在表内。
- `stripLineSuffix`：支持 `#L10`、`#L10-L20`、`:42`、`:10-20`、`:10:4`，并避开 Windows 盘符（`C:\...`）。
- `linkifyBarePaths`：正文裸路径必须含 `/` 或 `\`，可带行号；只在 `<a>` / `<code>` 之外替换。
- 行内代码命中 `looksLikeFileRef` 时保留 `<code>` 外观并包一层 file-ref 链接。
- `[文本](目标)`：目标像文件引用或相对路径时走 file-ref，否则按普通链接。

`src/acp-module/ui/fileRef.ts` 与 `sidebarProvider.ts:666-760`：

- `parseFileRef` 拆出 `path / startLine / endLine / column`。
- `openFile`：先按 agent cwd / 工作区根解析直接路径；不存在时按 Go to File 的方式搜索（先路径 glob，再 basename，应用 `files.exclude` / `search.exclude`，结果按路径段排名）；打开后用 `showTextDocument` 选中行范围。
- 找不到时状态栏提示 `ChatACP: 找不到 <path>`，点击不会「无声无息」。
- 工具行路径点击语义：`read` / `view_image` → openFile；`write` / `edit` → openDiff（`sessionController.ts:368`）。
- 工具行相对路径还有一层 `matchRecordedFsPath`：用宿主实际读 / 写过的绝对路径做后缀匹配（`fileRef.ts`）。COAX 关闭反向 fs 桥后，这一层数据源改为 Grok 工具结果里的 `locations[0].path` / `rawOutput.FileContent.absolute_path`。

### 1.3 Grok 工具结果的实际形状

以下字段来自本机会话记录，不是推测。

`read_file`：

```json
{
  "sessionUpdate": "tool_call_update",
  "kind": "read",
  "title": "Read `C:\\...\\coax-reference-projects.md`",
  "locations": [{ "path": "C:\\...\\coax-reference-projects.md" }],
  "content": [
    { "type": "content", "content": { "type": "text", "text": "1→# ..." } }
  ],
  "rawOutput": {
    "type": "ReadFile",
    "FileContent": {
      "content": "1→# ...",
      "content_concise": "1→# ...",
      "absolute_path": "C:\\...\\coax-reference-projects.md",
      "offset": null,
      "raw_output": "# ...（无行号前缀的原始正文）"
    }
  }
}
```

`search_replace`：

```json
{
  "sessionUpdate": "tool_call_update",
  "kind": "edit",
  "title": "Edit `D:\\SDK\\COAX\\agent.md`",
  "content": [
    {
      "type": "diff",
      "path": "D:\\SDK\\COAX\\agent.md",
      "oldText": "## 1. 目标与参考\n...",
      "newText": "## 1. 目标与参考源\n..."
    }
  ]
}
```

`write`：

```json
{
  "sessionUpdate": "tool_call_update",
  "kind": "edit",
  "title": "Write `C:\\...\\coax-designer-shot.ps1`",
  "locations": [{ "path": "C:\\...\\coax-designer-shot.ps1" }],
  "rawInput": {
    "variant": "Write",
    "file_path": "C:\\...\\coax-designer-shot.ps1",
    "content": "整文件新内容"
  }
}
```

`tool_call` 首帧的 `_meta["x.ai/tool"]` 给出 `name`（`read_file` / `write` / `search_replace`）、`kind`（`read` / `edit` / `write`）、`label`。
`GrokUpdate.Parse` 已能取到 `ToolCallId`、`Title`、`Kind`、`Path`（经由 `ToolPath.Of`），但没有解析 `content` 数组与 `rawOutput`。

### 1.4 当前接管链路

| 位置 | 行为 |
|---|---|
| `GrokSessionOptions.FsBridgeEnabled`（默认 `true`） | 会话构造时创建 `GrokFsBridge`（`GrokSession.cs:208`） |
| `GrokSession.cs:824` | `initialize` 声明 `readTextFile` / `writeTextFile` 能力 |
| `GrokSession.cs:1473` | 反向 `fs/read_text_file` / `fs/write_text_file` 交给 `GrokFsBridge` |
| `GrokFsBridge.cs:72` | 读文件、播种 stale-write 基线 |
| `GrokFsBridge.cs:101` | 写文件走 Core `WritePipeline`（守卫 + EOL/BOM 保真 + 回读校验），触发 `FileWritten` |
| `MainWindowViewModel.cs:6399` | `session.FileWritten` → `ChangeTracker.Record` → 变更条 / Diff |
| `HostToolBridge.cs` | 宿主 MCP 工具面保留目录 / 检索 / 空诊断；`read_file` / `write_file` 已从白名单移除 |

因此关闭 ACP 反向文件桥会同时影响两件事：Grok 的 `fs/*` 反向请求、工具行的写盘变更条。宿主 MCP 不再提供文件读写工具，文件 I/O 由 Grok 自带的 `read_file` / `write` 承担并在 `tool_call_update` 回报结果。

## 2. 需求 1：正文文件路径可点击

### 2.1 目标行为

1. 正文里出现的裸路径（含 `/` 或 `\`、扩展名在表内）可点击；行内代码路径同样可点击。
2. 支持 `#L10`、`:42`、`:10-20`、`:10:4`，打开文件后滚动并选中对应行/范围。
3. `[文本](路径)` 走文件引用；`http(s)` / `mailto` 仍走系统浏览器。
4. 点击位置精确到字符：同一段落里多个链接/路径各自可点，不互相抢占。
5. 相对路径按当前工作区根解析；直接路径不存在时按工作区索引做 Go to File 式回退；仍找不到时给可见提示。
6. 工具行路径与正文引用共用同一个解析器，避免两套扩展名和行号规则。

### 2.2 实施项

| 优先级 | 项 | 落点 | 说明 |
|---|---|---|---|
| P0 | 新增 `FileRefParser`（C#） | `Coax.Desktop/Services/FileRefParser.cs` 或 `Coax.Acp/` | 对齐 `fileRef.ts`：`FILE_EXTS`、`looksLikeFileRef`、`stripLineSuffix`、`parseFileRef`；单测覆盖 `C:\x\a.ts`、`C:\x\a.ts:12`、`C#/foo.ts#L10`、`src/a.ts:10:4`、UNC、超长串 |
| P0 | `MarkdownBlock` 裸路径 linkify | `Controls/MarkdownBlock.cs` | 在 `AppendInlines` 增加路径扫描；跳过已有链接/代码；`Run` 挂 `mdFileRef` 与原文；光标改为手型 |
| P0 | 链接点击改为按字符命中 | `MarkdownBlock.cs` | 复用 `FileRefs` 弱表；`mdLink` 的 `Run` 也记录目标；去掉 `AttachLinkHandler` 的「整段第一个链接」逻辑，保留外部链接兼容 |
| P0 | 行号落位 | `FileViewerViewModel.cs`、`FileViewerPanel.axaml` | 新增 `OpenAt(path, startLine, endLine?, column?)`；载入后滚动到目标行并高亮；Markdown/图片文件只打开不选行 |
| P0 | 解析与回退统一 | `MainWindow.axaml.cs:6750`、`MainWindowViewModel.cs:8996` | 改用 `FileRefParser`；相对路径先 `Cwd`，再工作区根；直接不存在时用 `QuickOpenService` 的索引做「路径段顺序 + basename」排名；命中后打开并缓存 |
| P1 | 找不到的可见反馈 | `MainWindow.axaml.cs` | 复用 `ShowToast` / 状态栏，文案含原引用；不阻塞会话流 |
| P1 | 工具行复用同一解析器 | `MainWindowViewModel.cs` | `read` 打开到 `rawInput.line/limit`（如有）；`write/edit` 继续开 Diff；`QuickOpenService.Touch` 扩展到 `file_search` / `grep_search` 命中的路径 |
| P2 | 目录引用 | `FileRefParser` | ChatACP 的 `FILE_EXTS` 只认文件；目录（以 `/` 结尾）是否可点、点到文件树还是列表，留待确认 |

### 2.3 验收

- 同一段落内三个引用（裸路径、行内代码路径、Markdown 链接）分别点击，各开对应文件。
- `README.md`、`src/a.ts:42`、`C:\proj\a.ts#L10-L20`、`C#/foo.ts#L10`、`./docs/x.md` 各命中一次。
- 相对路径在会话流（无 `BasePath`）下仍按工作区根打开。
- 直接路径不存在、但工作区存在同名 `module/file.ts` 时，回退搜索命中并打开。
- 行号打开后查看器滚动位置与高亮行号一致；大文件不因选中而整篇重排。
- 找不到时出现提示，控制台无异常。

## 3. 需求 2：退出 ACP Read/Write 接管，消费 Grok 工具结果

### 3.1 目标链路

```
Grok tool_call / tool_call_update
        │
        ├── content[]: { type: "content" | "text" | "diff" | "image" }
        ├── rawOutput: ReadFile.FileContent { absolute_path, raw_output, content }
        └── rawInput: target_file / file_path / content / old_string / new_string
        │
        ▼
GrokFileToolResult（统一模型）
        │
        ├── QuickOpenService.Touch(cwd, path)
        ├── ToolRow.Path / DiffSection（oldText ↔ newText）
        ├── FileAccessLedger（最近读取、写前基线、本轮写入）
        └── ChangeTracker（Keep / Undo / hunk 还原）
```

### 3.2 实施项

| 优先级 | 项 | 落点 | 说明 |
|---|---|---|---|
| P0 | 关闭 ACP 反向 fs | `BuildProfile`、`GrokSessionOptions` | 对 Grok 预设设 `FsBridgeEnabled=false`；`initialize` 的 `readTextFile/writeTextFile` 声明随之为 `false`；反向请求返回明确错误（便于对照实验） |
| P0 | 移除宿主 MCP 文件工具 | `HostToolBridge.cs` | 白名单去掉 `read_file` / `write_file`，连带删除两个处理分支、`FileWritten` 事件与 `PathSeen` 的写后通知；文件读写由 Grok 自带工具 + `tool_call_update` 结果承担；`HostFileService` 保留给显式开启反向 fs 的会话 |
| P0 | 解析工具结果 | `Coax.Acp/GrokUpdate.cs` | 新增 `GrokToolResult`：`Operation`（read/write/edit/list/search）、`Path`、`StartLine`、`EndLine`、`Before`、`After`、`Raw`、`SourceBlock`；解析 `content` 数组嵌套的 `content.content.text`、`diff.oldText/newText`、`rawOutput.ReadFile.FileContent` |
| P0 | 修正 `TextOf` | `MainWindowViewModel.cs:13323` | 当前只认 `item.text`，对 `{type:"content",content:{...}}` 与 `{type:"diff"}` 返回空；改为按块类型提取，Diff 单独进 Diff 段 |
| P0 | 工具行接线 | `MainWindowViewModel.cs:8141` | 工具更新到达时：写 `row.Path`；`read` 用 `rawOutput` 播种最近读取；`write/edit` 用 diff 段构建 Before/After；`QuickOpenService.Touch`；`ChangeTracker.RecordObserved` |
| P0 | 变更台账扩展 | `ChangeTracker.cs:325` | 新增 `RecordObserved(path, before, after, source)`；`write` 的 `after` 取 `rawInput.content` 或磁盘回读，`before` 取最近读取 / 上一轮快照；`search_replace` 只有 hunk 级 Before/After 时标记「整文件撤销不可用」 |
| P1 | 打开语义 | `MainWindowViewModel.cs:8901` | `read` → 文件查看器（带行号）；`write/edit` → 优先用结果里的 diff 段，其次台账，再次上一轮快照，最后磁盘；三种来源在标题或脚注里标明 |
| P1 | 大结果治理 | `GrokUpdate.cs`、`ToolSection` | `raw_output` 可能整文件；保留上限、按需截断；Diff 只保留首尾与 hunk 统计，全文进查看器 |
| P1 | 回放兼容 | `SessionController`、`MainWindowViewModel` | 历史会话记录里的工具更新可能没有 `rawOutput`，只有 `content` 文本；解析器按「diff → rawOutput → content text → rawInput」降级 |

`BuildInitializeParams` 的注释已经写明：Grok 只有在读与写都为 `true` 时才启用 `AcpSessionFs`，否则走 `LocalFs`。把两侧都设为 `false` 是让它使用自己的文件工具、再由 `tool_call_update` 回报结果的前提；只关一侧仍会切到 `LocalFs`，但能力声明与反向请求的错误面会不一致，不建议。

### 3.3 写保护与边界

关闭反向写桥后，Grok 直接写磁盘，COAX 不再能在写前拦截：

- 不能保证 stale-write 守卫、EOL/BOM 保真、工作区边界拒绝；宿主 MCP 的文件写工具已移除，这些能力只剩显式开启反向 fs 时的 `GrokFsBridge` / `HostFileService` 路径。
- 文件内容以 Grok 结果为「意图」，实际磁盘可能因编码/换行/后处理不同；Diff 的右栏优先读磁盘，左栏用 `oldText` 或上一轮快照。
- 终端命令（`run_terminal_command`）改的文件不在工具结果里；Git 工作区的文本改动由第 4 节的回合快照覆盖，非 Git 工作区与二进制文件不进本轮 Diff。
- `initialize` 不再声明 fs 能力后，仍可能有个别 agent 发反向请求；返回错误并记录 wire log，便于确认没有遗漏的 Read/Write 依赖。

### 3.4 验收

- 同一轮里 `read_file` → `search_replace` → `write`：
  - read 工具行点击打开原文件；`rawOutput.FileContent.raw_output` 作为最近读取基线。
  - search_replace 工具行展开显示 `oldText/newText` 的真实 diff；点击打开 Diff。
  - write 工具行点击打开 Diff；变更条出现对应文件；Git 工作区且有该文件文本快照时 Keep / Undo 可用。
- 关闭 fs 桥后，wire log 中 `fs/read_text_file` / `fs/write_text_file` 反向请求计数为 0；宿主 MCP 清单里不再出现 `read_file` / `write_file`，文件读写由 Grok 自带工具完成。
- 历史会话回放不因缺少 `rawOutput` 崩溃；工具行至少显示 `content` 文本。
- 大文件（> 2 MB）只显示截断预览与「查看全文」，不把整段塞进工具行。

## 4. 需求 3：每轮用户输入的工作区快照与 Keep/Undo 基线（影子 Git）

### 4.1 需求拆解

- 每次「用户实际输入」对应一轮；回合结束后记录该轮工作区状态。
- 需求 2 关闭 ACP 反向写桥后，Keep / Undo 的基线改由影子仓库提供：Keep 确认本轮改动，Undo 把文件恢复到本轮之前的文本内容。
- 快照只在 Git 工作区启用；非 Git 工作区整体关闭。
- 只记录文本文件；二进制与超大文件跳过。
- 内置忽略清单与仓库 `.gitignore` 一起生效。
- 工作区外的路径只进台账（可看工具结果 diff），不提供 Keep / Undo。
- 不写真实仓库的 refs / index / objects；默认保留 3 天，过期自动清除。

### 4.2 工具选型

| 方案 | 隔离真实 Git | 每轮提交 | 查看 diff | 过期清理 | 依赖 / 风险 | 结论 |
|---|---|---|---|---|---|---|
| 独立 `GIT_DIR` 影子仓库 | 是：refs / index / objects 全在影子目录 | 是：每轮 `commit-tree` + 独立 ref | 原生 `git diff` / `show` | 删除过期 ref 后 `gc --prune=now` | 已有 git（SCM 面板）；需处理大仓库扫描 | **采用** |
| `git stash create` | 否：对象写进真实 `.git/objects` | 可生成 commit | 可以 | `gc` 才会清 | 仍污染真实对象库，且不受 ref 保护 | 不采用 |
| 真实仓库隐藏分支 / worktree | 否：refs 与对象都在真实仓库 | 是 | 是 | 需删分支 + gc | `git log --all` 可见，易误推 | 不采用 |
| `jj` colocated | 基本是：`.jj` 独立，Git 仅作为后端 | 自动快照，「每轮一条 message」要显式 `jj new/describe` | 原生 | `jj util gc` 按过期时间 | 新增 `.jj` 目录与 jj 二进制；本机未安装 | 不采用 |
| 自建文件副本 / 内容寻址存储 | 是 | 需自己写 manifest | 需自己写 diff | 按目录时间删除 | 无额外依赖，但要实现去重、编码、diff | 不采用 |
| `restic` / `borg` / `bup` | 是 | 不适合 per-turn | 有 | 有 retention | 面向备份，快照粒度和调用成本不匹配 | 不采用 |

选型结论：独立 `GIT_DIR` + 跨轮持久化索引 + 每轮无父提交。git 已是 SCM 面板的既有依赖，tree、blob、diff 都可直接复用。

### 4.3 启用条件与记录边界

| 条件 | 行为 |
|---|---|
| 工作区根是 Git 仓库（`.git` 目录或文件；`git rev-parse --is-inside-work-tree` 在 cwd 返回 true） | 启用影子快照 |
| 非 Git 仓库 | 不创建 `turn-history` 目录、不启动 git 子进程；台账只显示工具结果观察条目，Keep 只收起条目，Undo 按钮隐藏并说明原因 |
| 路径在工作区根之外 | 不进入影子仓库（`work-tree` 固定为工作区根）；台账标记「外部」，保留工具结果 diff，无 Keep / Undo |
| 二进制文件 | 跳过，不建条目、不进 tree |
| 单文件超过 5 MB | 跳过，与二进制同样处理 |
| 文件被删除 | 上一轮 tree 里存在该路径的文本 blob 时才记录删除 |

补充：

- `work-tree` 固定为 Coax 工作区根，仓库根与影子目录都记进 `state.json`，便于诊断。
- 工作区根是仓库子目录时，仓库根目录的 `.gitignore` 不参与匹配；内置清单负责常见的构建与依赖目录。cwd 及其下层的 `.gitignore` 正常生效（已实测，见 4.9）。

### 4.4 目录、索引与内置忽略清单

```
%LOCALAPPDATA%\Coax\turn-history\<workspace-hash>\
  shadow.git\
    info\exclude        # 内置忽略清单（gitignore 语法，与工作树规则一起匹配）
  shadow.index          # 跨轮持久化的独立索引（只注入子进程）
  state.json            # cwd、lastCommit、lastTree、skipped[]
```

`workspace-hash` = 规范化 cwd 的 SHA-256 前 16 位。

内置忽略清单（起始版本，写入 `shadow.git/info/exclude`，与仓库 `.gitignore` 同时生效）：

```gitignore
# 构建 / 依赖 / 缓存
node_modules/
bin/
obj/
dist/
build/
target/
out/
.vs/
.idea/
.vscode/extensions/
artifacts/
TestResults/
__pycache__/
.next/
.nuxt/
coverage/
# 二进制与媒体（内容嗅探兜底未知扩展名）
*.exe
*.dll
*.pdb
*.so
*.dylib
*.a
*.lib
*.obj
*.png
*.jpg
*.jpeg
*.gif
*.webp
*.ico
*.bmp
*.pdf
*.zip
*.7z
*.rar
*.tar
*.gz
*.mp4
*.mp3
*.wav
*.woff
*.woff2
*.ttf
*.onnx
*.gguf
```

跳过缓存：`state.json` 的 `skipped` 记录 `path → {size, mtimeTicks}`；两者未变时不重复读文件嗅探，文件变化后重新判定。

### 4.5 每轮流程

> 2026-12-07 修订：本节是已落地的旧口径（回合结束后才提交）。新口径见 §8；实现时以 §8 为准。

1. 用户输入被接受时分配 `turnId`、开始时间与首行摘要（截断 120 字符），只记内存。
2. 回合结束（`end_turn` / 用户停止 / 失败收尾）后，后台线程执行：
   - 子进程环境：`GIT_DIR=<shadow.git>`、`GIT_WORK_TREE=<cwd>`、`GIT_INDEX_FILE=<shadow.index>`、`GIT_AUTHOR_*` / `GIT_COMMITTER_*`；`-c core.autocrlf=false -c core.fileMode=false`。
   - `git status --porcelain=v1 -z --no-renames --untracked-files=all`：HEAD 停在上一轮提交（detached），索引就是上一轮 tree，输出即「本轮相对上一轮」的变化。候选取 Y 列非空与 `??` 记录；X 列非空说明上次中断在 add 之后，照常重新 add 即可。
   - 逐条过滤：删除项查上一轮 tree 的 blob 是否为文本；新增 / 修改项按扩展名预筛，再读前 8 KB 检查 NUL。文本项收集为 pathspec。
   - `git add -- <文本路径>`；删除项 `git update-index --force-remove -- <路径>`。
   - `git write-tree`；与 `state.lastTree` 相同则本轮无改动，不建提交。
   - `git commit-tree <tree> -m "<摘要>"`（无父提交）；`git update-ref refs/turns/<utc>-<seq> <commit>`；`git update-ref --no-deref HEAD <commit>`。
   - 用 `git diff --numstat <prev> <curr>` 建本轮变更条目（只取 ± 计数，正文点开时才读）。
   - 写回 `state.json`。
3. 提交说明：用户输入首行 + `turnId` + 时间 + 模型；完整输入默认不入库。

每轮一个无父提交：删除旧 ref 后旧提交不会被新提交的祖先链保活，`gc` 能真正清掉。

### 4.6 Keep / Undo 语义（影子仓库为基线）

条目字段（`ChangeEntry` 扩展）：`TurnId`、`PrevCommit`、`CurrCommit`、`Origin`（`turn-shadow` / `tool-result` / `host-mcp`）、`OutsideWorkspace`。UI 按 `OutsideWorkspace` 与 `Origin` 决定按钮与脚注。

| 操作 | 行为 |
|---|---|
| Keep | 只标记条目已确认（可写决策记忆）。磁盘已是本轮内容，没有写盘动作；ref 保留到过期清理。 |
| Undo（本轮之前存在） | 读 `prev:path` 的 blob 原始字节写回磁盘 |
| Undo（本轮新增） | 守卫通过后删除文件 |
| Undo（本轮删除） | 从 `prev:path` 读回 blob 写回 |
| Undo（外部路径 / 非 Git 工作区） | 不提供 |
| Undo（冲突） | 条目标记 Conflict，保留说明 |

撤销守卫（字节级）：

1. `git hash-object --no-filters -- <path>` 得到磁盘当前 blob id，与 `ls-tree <curr>` 中该路径的 blob id 比对。
2. 不相等 = 本轮结束后磁盘又被改过，拒绝撤销，提示人工合并。
3. 相等才写回：`git cat-file blob <prev>:<path>` 的原始字节写入同目录临时文件后替换目标（保留 BOM / 换行 / 编码）；删除前再核对一次。
4. 写回或删除完成后条目标记 `Undone`。

粒度：

- 台账按文件合并：同一文件本轮多次写入只保留一条，基线取本轮之前。
- hunk 级还原沿用现有算法：以 `prev` / `curr` blob 算 diff，逐块核对磁盘上下文后替换，成功后整条基线切换为新的磁盘内容。
- 预留 `UndoTurn(turnId)` 支持跨轮撤销；首版只做本轮。

### 4.7 查看与 diff

- 回合列表：`git --git-dir=<shadow> for-each-ref --sort=-refname refs/turns`。
- 本轮统计：`git diff --stat` / `--numstat <prev> <curr>`。
- 单文件 diff：左栏 `prev:path`，右栏 `curr:path`；点开时读取，列表阶段不做 LCS。
- 工具行展开优先用需求 2 的 `content.diff`；台账 Diff 面板用影子快照，脚注标「来源：回合快照」。
- 二进制与超大文件不出现在记录里；日志累计跳过数量。

### 4.8 过期清理

- ref 名带 UTC 时间戳（`refs/turns/20261204T101500Z-0007`）；启动时与每 6 小时执行。
- 删除 `now - timestamp > 72h` 的 ref。
- 把 detached `HEAD` 移到剩余最新提交；一条都不剩时 `git symbolic-ref HEAD refs/heads/coax-empty`（unborn 分支）。
- `git reflog expire --expire=now --all` → `git gc --prune=now`。
- 配置项：保留天数、暂停记录、立即清除全部（删 `turn-history\<hash>` 目录前走安全校验）。

### 4.9 已在本机验证的命令链

环境：`git version 2.45.2.windows.1`、pwsh 7.5.4；临时工作区 + 独立 bare 仓库。

- `shadow.git/info/exclude` 与工作区 `.gitignore` 同时生效：`obj/`、`*.log`、`bin/` 均未进入索引。
- `add -A` → `write-tree` → `commit-tree` → `update-ref refs/turns/...` 生成无父提交；`diff --name-status prev curr` 输出 `M` / `D`。
- HEAD detach 到上一轮提交后，`status --porcelain=v1 -z --no-renames -uall` 只报本轮变化（` M a.txt`、` D gone.txt`）；`update-index --force-remove` 记录删除。
- `cat-file -p <prev>:a.txt` 取回写前字节；`cat-file blob` 用于撤销恢复。
- `hash-object --no-filters` 与 `ls-tree` 的 blob id 完全一致，可直接做撤销守卫。
- 真实仓库 `status` 与 `for-each-ref` 不受影响；影子仓库 refs 只有 `refs/turns/*`。
- 清理：删除 ref 后，HEAD 仍指向的提交在 `gc --prune=now` 中保留；HEAD 移到 unborn 分支后同一提交 `cat-file -t` 返回 `could not get object info`。
- `GIT_INDEX_FILE` 只对子进程生效；设在父进程会让真实仓库的 `git status` 误用影子索引。

### 4.10 性能与边界

- **首轮成本**：`status -uall` 与 `add` 会扫描工作区；UE / Unity 级仓库首轮数秒到数十秒。后台执行，失败只记日志，不阻塞回合。
- **增量**：索引跨轮持久化，`status` 只报变化；`skipped` 缓存避免重复嗅探二进制。
- **文本判定**：扩展名预筛 + 前 8 KB NUL 嗅探；单文件上限 5 MB；超限与二进制都不进 tree。
- **编码 / 换行**：`core.autocrlf=false`、`core.fileMode=false`，按原始字节存取；撤销写回同一份字节。
- **LFS / submodule**：LFS 指针按文本记录；submodule 记 gitlink，不展开。
- **子目录工作区**：仓库根 `.gitignore` 不参与，内置清单兜底；后续可按 `git rev-parse --show-toplevel` 补充仓库根规则。
- **安全**：目录在用户 profile 下，不随项目提交、不上传网络；提供暂停与「清除全部」。

### 4.11 与需求 2 的协同

- 工具结果提供：操作意图、片段 diff、工作区外路径记录、Quick Open 最近索引。
- 影子快照提供：整文件基线、终端命令造成的改动、Keep / Undo 的恢复源。
- `read_file` 的 `rawOutput.FileContent.raw_output` 作为「最近读取」缓存；快照不可用时（非 Git 工作区 / 文件被跳过）Diff 左栏回退到它。
- 同一文件可能同时有工具结果条目与回合条目：按路径合并，`Origin` 取 `turn-shadow`，Diff 脚注写明实际来源。

### 4.12 验收

- Git 工作区连续 3 轮输入（含无改动的一轮）：产生 2 条记录，无改动轮不建提交；每条 diff 与磁盘实际变化一致。
- 真实仓库 `git status`、`git log`、`git for-each-ref` 在记录前后一致；`.git/index` 的 mtime 不变。
- 修改文本文件后 Undo：内容与本轮之前逐字节一致（含 BOM / 换行）；本轮结束后再改磁盘则拒绝并标冲突。
- 新增文件 Undo 删除；本轮删除的文本文件 Undo 恢复。
- `*.png` / `*.exe` / 超过 5 MB 的文件不出现在记录里；再次修改同一文件也不产生条目。
- 仓库 `.gitignore` 与内置清单同时生效：`obj/`、`bin/`、`node_modules/` 不进记录。
- 非 Git 工作区：不生成 `%LOCALAPPDATA%\Coax\turn-history` 目录；条目无 Undo 按钮并说明原因；Keep 只收起。
- 工作区外路径：台账有「外部」条目和工具结果 diff，无 Keep / Undo。
- 清理：把某条 ref 时间调到 4 天前，清理后 ref 与对象消失，HEAD 不保活；3 天内的记录仍可 diff。
- 大仓库首轮记录期间 UI 不卡顿；记录失败时回合正常结束，日志有原因。

## 5. 实施顺序

| 顺序 | 内容 | 依赖 | 预计改动面 |
|---|---|---|---|
| 1 | `FileRefParser` + 单测 + Markdown 裸路径 linkify | 无 | `Controls/MarkdownBlock.cs`、新增 parser |
| 2 | 文件查看器行号/范围定位 + 统一解析回退 | 1 | `FileViewerViewModel`、`MainWindow.axaml.cs`、`QuickOpenService` |
| 3 | `GrokToolResult` 解析 + `TextOf` 修正 + 工具行 Diff | 无 | `Coax.Acp/GrokUpdate.cs`、`MainWindowViewModel` |
| 4 | 关闭 ACP fs 桥 + 移除 `HostToolBridge` 文件工具 | 3 | `GrokSession`、`HostToolBridge`、`BuildProfile` |
| 5 | `ChangeTracker.RecordObserved` + 结果喂台账 | 3 | `ChangeTracker`、`MainWindowViewModel` |
| 6 | 影子 Git 回合快照（仅 Git 仓库、仅文本、内置忽略）+ Keep / Undo 基线 + 清理定时器 | 5 | 新增 `TurnHistoryService`、`WorkspaceRuntime`、`ChangeEntry` 字段 |
| 7 | 三处 Diff 来源合流（工具结果 / 回合快照 / 台账）与来源脚注 | 3–6 | `MainWindowViewModel`、`SourceControlService` 复用 |

## 6. 未验证与待确认

- Grok 不同后端（`grok_build` / `opencode` / 其他 ACP agent）的 `content` / `rawOutput` 形状可能不同；按「diff → rawOutput → content text → rawInput」降级，并用历史会话回放验证。
- 关闭 ACP fs 桥后，是否还有 agent 依赖 `fs/read_text_file` 才能工作，需要在真实会话里用 wire log 确认；如有，按 per-agent 保留能力位。
- 文本判定阈值（前 8 KB 嗅探、5 MB 上限）、保留天数（72h）、内置忽略清单的具体条目，实现时做成配置项，默认取本文口径。
- 子目录工作区的忽略范围：是否读取仓库根 `.gitignore`（需要把模式按仓库根折算），首版先依赖内置清单，实测后再定。
- 跨轮撤销（选择目标回合恢复）只预留 `UndoTurn` 接口；是否在首版提供，待交互确认。
- ChatACP 的 `FILE_EXTS` 是当前基线；是否加入 COAX 特有的 `axaml` / `slnx` / `csproj` 等，需要在实现时确认。
- 跳过缓存以 `size + mtime` 判定；文件系统时间戳精度不足时可能漏判，必要时加内容哈希抽样。

## 7. 实现状态（2026-12-04）

> 状态：需求 1 / 2 已实现并进入回归；需求 3 的回合快照提交时机与恢复守卫待按 §8 重做。标「未验证」的条目只有编译 / 单测 / 无头布局树证据。

已落地：

| 需求 | 落点 | 结果 |
|---|---|---|
| 1. 正文文件引用 | `Coax.Acp/FileRefParser.cs`、`Controls/MarkdownBlock.cs`、`FileViewerViewModel.OpenAt`、`MainWindow.axaml.cs` | 裸路径、行内代码、Markdown 链接共用同一解析器；`#L10` / `:10-20` / `:10:4` 打开后滚动并选中行；点击按字符命中；相对路径按工作区根解析，缺失时走 `QuickOpenService` 索引回退，仍找不到弹 `找不到 <引用>`；`MarkdownBlock` 的裸路径与 `mdLink` 都记录弱表目标 |
| 2. Grok 工具结果 | `Coax.Acp/GrokToolResult.cs`、`HostFileService.cs`、`GrokSession.FsBridgeEnabled`、`MainWindowViewModel.ApplyGrokToolResult`、`ChangeTracker` | Grok 预设的 `readTextFile` / `writeTextFile` 两位都关；宿主 MCP 白名单已移除 `read_file` / `write_file`，`HostFileService` 仅服务显式开启反向 fs 的会话；结果按「diff → rawOutput → content text → rawInput」降级；`TextOf` 支持嵌套 `content.content.text`、`diff`、图片 data URI；工具行写 `Path`、读结果播种基线、写 / 改生成 Diff 段并记 `RecordObserved`；检索 / 列目录命中路径也进 Quick Open（≤200 条）；历史回放不写当前工作区索引与台账 |
| 3. 回合快照 | `Coax.Desktop/Services/TurnHistoryService.cs`、`WorkspaceRuntime`、`MainWindowViewModel`、`SourceControlViewModel` | 旧口径已落地（回合结束提交）：独立 `shadow.git` + `shadow.index` + `state.json`；每轮无父提交并 `update-ref`，HEAD 停在上一轮；`status` 候选按文本嗅探（扩展名预筛 + 前 8 KB NUL）过滤，单文件上限 5 MB，`skipped` 缓存按 size + mtime；72 小时保留、启动与每 6 小时清理；非 Git 工作区整体关闭且不建目录；恢复前用 `porcelain --untracked-files=all` 核对磁盘（未跟踪文件也参与守卫），变更时拒绝覆盖；SCM 「更多 → 回合快照…」提供列表、diff、恢复、暂停、立即清除。发送时基线与恢复守卫按 §8 重做 |
| 4. 回合台账与撤销 | `ChangeTracker`、`TurnHistoryService`、`MainWindowViewModel.SnapshotTurnAsync`、`MainWindow.axaml` | 快照落账生成 `turn-shadow` 条目（`TurnId` / `PrevCommit` / `CurrCommit` / `ExistedBefore`），覆盖终端命令等不经工具结果的改动；新增文件 Undo 删除、删除文件 Undo 从 prev blob 恢复、修改文件按原始字节写回（保留 BOM / CRLF）；Undo 前用 `hash-object` 核对磁盘仍是本轮快照，工作区外与非 Git 条目隐藏按钮并显示原因；工具结果的 Diff 右栏优先读磁盘，脚注区分工具结果与回合快照 |

测试与构建：

- `server/ChatACP.WorkerServer.Tests`：`FileRefParserTests` / `GrokToolResultTests` / `TurnHistoryServiceTests` / `FoldContractTests`；全量 `431 passed`。新增覆盖：首轮快照只作基线不产出台账、未跟踪文件恢复守卫、`ChangesAsync` 的 A/M/D、BOM 逐字节撤销、新增文件撤销删除、折叠状态机与完成收起。
- `build.ps1 -Dev`：成功，仅保留既有 `MainWindow.axaml.cs(1620,71) CS8602` 告警。
- `run.ps1 -Dev -Shot` mock 取证：exit 0、119 张 PNG、`err.txt` 0 字节；布局树确认折叠行 `spineRow.collapsed op=0.88` 与 `toolPreviewCard` / `stickyPrompt` 模板已进产物。

未验证：

- 真实 agent 会话的 wire log 中 `fs/read_text_file` / `fs/write_text_file` 反向请求计数为 0（需要 `-Live`）。
- 正文引用点击、工作区回退搜索、行号高亮、粘性提示头可见性在真实宿主中的目视效果（mock 只覆盖编译与布局树）。
- 大仓库首轮快照耗时与 UI 流畅度。
- 目录引用（§2.2 P2）仍按原方案留待确认；跨轮 `UndoTurn` 按 §4.6「首版只做本轮」保持预留。

## 8. 2026-12-07 修订：用户发送时基线 + 回合完成时 end

> 本节取代 §4.5 的提交时机与 §7 需求 3 的对应描述；§4.5 / §7 保留旧口径作对照。
> 与 Goal 开关（`done/2026-12-04-user-message-goal-toggle-parity.md`）没有依赖，不合并实现。

### 8.0 口径

用户原话：

> 用户发送时就提交一次，agent 执行完成时显示变更。

拆成两条可验收语义：

1. 用户消息真正开回合时，工作区先落一条基线（base），时间点早于 agent 第一次写盘。
2. 回合完成时展示的 diff 与台账条目只覆盖 base → end；发送前的手改、终端命令、其他会话改动进入 base，不进入本轮变更。

### 8.1 现状与偏差

| 环节 | 现在 | 位置 |
|---|---|---|
| 发送 | 只置 `Busy`、递增 `TurnStamp`、记 `LastPrompt`、加用户行，不拍快照 | `MainWindowViewModel.cs:8168-8195`；`SessionController.cs:340-348` 紧接着 `PromptAsync` |
| 回合结束 / 失败 | 才 `ScheduleSnapshot` | `MainWindowViewModel.cs:8259`、`:8276` |
| 快照提交 | `status` → `add` → `write-tree` → `commit-tree`，HEAD 移到本轮提交 | `TurnHistoryService.cs:100-171` |
| 本轮变更 | `ChangesAsync(PrevCommit, Commit)`，`PrevCommit = state.LastCommit` | `MainWindowViewModel.cs:8311-8316`、`TurnHistoryService.cs:165` |
| 回合列表 diff | 与下一条更老的**结束提交**比较 | `MainWindowViewModel.cs:4799-4801` |
| 工具写写前基线 | 读 `state.lastCommit`，注释写明「上一轮影子快照」 | `MainWindowViewModel.cs:9108-9136`、`TurnHistoryService.cs:225-248` |

偏差：

- 提交发生在本轮结束，存的是 agent 执行后的工作区；发送时刻没有可查的基线。
- 本轮 diff 从上一轮结束状态算起。上一轮结束到本次发送之间的手改、终端命令、其他会话改动会算进本轮变更与 Undo。
- 上一轮快照被跳过（下一回合已开始）或刚做过恢复时，基线更旧，归属偏差更大。
- 工具结果的写前基线同样来自上一轮结束，不是本轮发送时状态。

### 8.1.1 已确认的附带缺陷

**恢复被跳过的二进制文件永久阻塞**

`RestoreAsync` 的守卫直接判断 `git status --porcelain --untracked-files=all` 输出是否为空（`TurnHistoryService.cs:394-407`）。被跳过的二进制 / 超大文件没有进影子索引，永久以 `??` 出现。

本工作区实测：

```text
shadow 根: %LOCALAPPDATA%\Coax\turn-history\7164a41e5074680f
state.json: sequence=31, lastCommit=48d4f6b5..., skipped 含 desktop/Coax.Desktop/Assets/app.ico
同参数 status: ?? desktop/Coax.Desktop/Assets/app.ico
守卫 trim 后长度: 38
```

即「恢复到选中回合」在本工作区必然返回「磁盘内容已不是最近一轮快照，拒绝覆盖」。

临时工作区复现（只改了文本，另有一个被跳过的 `.png`）：

```text
first recorded=True
second recorded=True
restore ok=False message=磁盘内容已不是最近一轮快照，拒绝覆盖：logo.png
```

**恢复后 HEAD 与 state.lastCommit 没有回到目标回合**

`RestoreAsync` 结束时只更新索引与 `lastTree`（`TurnHistoryService.cs:441-447`），HEAD 与 `state.LastCommit` 仍指向恢复前的最后一轮。复现：

```text
restore->c1 ok=True
restore->c2 ok=False message=磁盘内容已不是最近一轮快照，拒绝覆盖：a.txt
snapshot after restore: recorded=False note=本轮无改动
HEAD=e007dadf lastCommit(c3)=e007dadf
```

恢复后只改 `b.txt`，下一轮的变更列表：

```text
change a.txt M before=a3 after=a1
change b.txt M before=b3 after=b-after-restore
```

`a.txt` 的这次回退发生在回合外，却被记进下一轮；Undo 会把它写回 `a3`，等于撤销恢复。

### 8.2 目标流程

```text
用户点击发送
  → 真正开回合（排队消息在出队时）
  → CaptureBaseline：拍 base + refs/turns/<...>-base（必须完成，早于 PromptAsync）
  → OnSendBegin：把 base 挂到本次回合
  → PromptAsync / 工具写入（工具 Diff 的写前基线取本次 base）
  → 回合结束 / 失败
  → EndTurn：拍 end + refs/turns/<...>-end
  → ChangesAsync(base, end) → 台账 PrevCommit=base / CurrCommit=end
  → 回合快照面板显示 base→end
```

关键约束：

1. base 必须在 agent 第一次写盘前完成；否则 agent 的早期写入会进入 base，本轮 diff 变空。
2. 排队消息在出队、真正开回合时拍 base；入队时拍会把上一轮的在途改动带进基线。
3. 宿主注入 / auto-continue 回合同样会改文件：建议照常拍 base（保证 Undo 归属），面板默认只列 `revisionEligible` 的真实用户回合。
4. 用户在 agent 运行期间手改文件仍会进入 end、算进本轮 diff；要排除需要额外的写入日志，本轮不做，列为已知限制。

时序策略（建议）：

- 工作区打开时后台预热影子仓库并做一次全量基线；`TurnHistory.Start` 已有清理入口，可在这里扩展。
- 每轮发送时只做增量 `status` + `add`，通常几十毫秒；首次大仓库全量扫描显示「记录基线…」。
- 基线失败（git 超时 / 进程异常）时回退到 `state.lastCommit` 作 base，写日志并在条目上标「基线回退」，避免发送永久卡住；具体是否允许发送等待超时见 §8.7。

### 8.3 引用布局与数据

| 项 | 方案 |
|---|---|
| 回合 id | 发送时生成 `turnId`（`runtime.LocalId` + UTC 时间），不再等到回合结束 |
| base ref | 每轮一条 `refs/turns/<utc>-<seq>-base`，指向发送时 tree 对应的提交；tree 与上一 end 相同则复用上一提交对象，不新增空提交 |
| end ref | 每轮一条 `refs/turns/<utc>-<seq>-end`，指向完成时提交；无可记录改动时指向 base |
| 提交说明 | 追加 trailer：`Coax-Turn: <turnId>`、`Coax-Kind: base\|end`、`Coax-Base: <hash>`（仅 end） |
| HEAD | 每轮结束移到本轮的 end（无改动时移到 base），下一轮 `status` 仍是增量 |
| state.json | `lastCommit` 继续表示最近一次提交；新增 `lastTurnId` 供诊断 |
| 列表 | `ListAsync` 按 turn 前缀配对 base/end，返回「每条用户回合一行」；`TurnRecord` 增加 `BaseCommit` / `Kind` |
| 保留 | base 与 end 共用同一时间戳，72 小时清理同时删除；复用的旧提交由本轮 base ref 保活，避免 diff 基线被 `gc` 回收 |

提交对象仍是无父提交，删除 ref 后 `gc --prune=now` 可以真正回收。

### 8.4 代码落点

| 文件 | 位置 | 改动 |
|---|---|---|
| `Services/TurnHistoryService.cs` | `100-171` | 拆成 `CaptureBaselineAsync` 与 `EndTurnAsync`（或 `SnapshotAsync` 增加 base 参数）；base/end ref、trailer、HEAD 与 state 更新 |
| 同上 | `176-201` `ListAsync` | 配对 base/end，返回每轮一行；解析 `Coax-Base` / `Coax-Kind` |
| 同上 | `225-248` `BaselineOfFileAsync` | 接受当前回合 base（或由运行时传入），不再固定读 `state.lastCommit` |
| 同上 | `386-447` `RestoreAsync` | 守卫过滤跳过文件；恢复后 `read-tree` + HEAD/state 回移，见 §8.5 |
| `ViewModels/SessionController.cs` | `307-348` | 真正开回合时 `await` 宿主拍基线，再 `OnSendBegin` / `PromptAsync`；排队消息只在出队后拍 |
| `ViewModels/SessionController.cs` | `818` 宿主接口 | 增加异步基线钩子（例如 `Task<TurnBaseline> CaptureTurnBaselineAsync(...)`） |
| `ViewModels/SessionRuntime.cs` | 回合字段 | 增加 `TurnId`、`TurnBaseCommit`、`TurnBaseRef`，发送时写入、回合结束清空 |
| `ViewModels/MainWindowViewModel.cs` | `8283-8335` `ScheduleSnapshot` / `SnapshotTurnAsync` | 用本次 base 做 `ChangesAsync`；`RecordTurnSnapshot` 的 prev 传 base；日志带 base/end |
| 同上 | `9108-9136` 工具写基线 | 取当前回合 base；拿不到时回退最近读取 / 上一轮，条目说明来源 |
| `Services/ChangeTracker.cs` | `510-536` / `713-737` | 条目字段不变，`PrevCommit=base`、`CurrCommit=end`；Undo 仍按字节核对 |
| `ViewModels/Rows.cs` + `Views/MainWindow.axaml` | 回合快照面板 | 行模型增加 base；列表每条用户回合一行，diff 用 base→end；宿主回合可加标签 |
| `server/ChatACP.WorkerServer.Tests/TurnHistory/` | 现有测试 | 按新时序重写「无改动不建提交」等断言，新增 §8.6 场景 |

`ReviewLoopService`、Goal 开关与本次改动无关，不改。

### 8.5 恢复与守卫修复（与 §8.2 同批）

守卫改成只核对快照跟踪过的路径：

1. 已跟踪文件：`git diff --quiet HEAD --`（工作区 vs HEAD）与 `git diff --cached --quiet HEAD --`（索引 vs HEAD）；任一非空即拒绝。
2. 未跟踪文件：`git ls-files --others --exclude-standard -z`，过滤掉 `state.Skipped` 中的路径以及按现行规则判为二进制 / 超过 5 MB 的文件；剩余非空即拒绝。
3. 被跳过的路径在任何一侧都不参与守卫；它们本来就不在快照三态里。

恢复落点：

1. 写回目标 tree 的文件，删除当前 tree 有、目标 tree 没有的跟踪路径。
2. `git read-tree <commit>` 直接把索引对齐目标 tree；不再用 `git add -A`，避免把跳过的二进制重新加进索引。
3. `git update-ref --no-deref HEAD <commit>`；`state.LastCommit = commit`、`state.LastTree = tree(commit)`。
4. 写 `state.json` 后返回；下一次快照从恢复点继续做增量。

测试补齐：跳过二进制后恢复、连续恢复两次、恢复后下一轮变更归属、恢复后 Undo 仍能按 base 还原。

### 8.6 验收

真实宿主 + mock agent（零额度）：

- mock agent 第一动作写文件时，`refs/turns/<...>-base` 的 tree 不含该文件；agent 结束后的 end 才含。
- 回合结束后的变更面板与台账只出现 base→end 的差异；发送前的手改不出现在本轮条目。
- 工具行的写前基线等于本次 base；Diff 左栏是发送时内容。
- Undo 只回退本轮改动，发送前的手改保留。
- 连续两轮：第二轮 base 含第一轮 end 之后的手改，第二轮 diff 不含它们。
- 跳过二进制的工作区可以恢复；连续恢复两次都成功；恢复后只改一个文件，下一轮变更列表只含该文件。
- 宿主注入 / auto-continue 按 §8.7 的决定验证；面板标签正确。
- 非 Git 工作区、72 小时清理、真实仓库 refs / index 不受影响不回归。

单元 / 集成：

- `TurnHistoryServiceTests` 覆盖 base/end ref 配对、base 复用不产生空提交、无改动 end 指向 base、清理同时删除 base/end、恢复守卫过滤 skipped。
- `ChangesAsync(base, end)` 的 A/M/D 与逐字节 Undo 保持现有覆盖。

### 8.7 未决

| 项 | 建议 | 需要确认 |
|---|---|---|
| 发送等待基线完成 | 预热后 `await` 增量快照；失败回退 `state.lastCommit` 并标注 | 首次大仓库允许等多久，还是超时直接回退 |
| 无改动回合 | base ref 照建，end ref 指向 base，面板显示「无改动」一行 | 是否隐藏空回合 |
| 宿主注入 / auto-continue | 照常拍 base，面板默认只列真实用户回合 | 是否在面板显示宿主回合 |
| 基线是否字面「每次新提交」 | tree 未变时复用提交对象，只新增 base ref | 是否要求每轮新 commit hash |
| agent 运行期手改 | 计入 end，列为已知限制 | 是否需要写入日志精确区分 |

### 8.8 实施顺序

| 顺序 | 内容 | 依赖 | 改动面 |
|---|---|---|---|
| 1 | `TurnHistoryService` 的 base/end、ref/trailer、List 配对、HEAD/state | 无 | 服务 + 单测 |
| 2 | 发送路径异步基线钩子、运行时回合字段、排队消息出队时拍 base | 1 | `SessionController` / `SessionRuntime` / 宿主接口 |
| 3 | 台账与面板改用 base→end；工具写基线取 base | 1、2 | `MainWindowViewModel` / `ChangeTracker` / Rows / XAML |
| 4 | 恢复守卫与 HEAD/state 修复，补测试 | 1 | `TurnHistoryService` + 测试 |
| 5 | 真实宿主取证与本文状态回填 | 1–4 | `run.ps1 -Shot` 产物 + 文档 |
