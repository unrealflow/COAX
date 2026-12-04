# 2026-12-04 正文文件引用、Grok 工具结果接管与工作区回合快照（TODO）

> 状态：待实现。本文只记录方案与验收口径，不改代码。
> 范围：`desktop/Coax.Desktop` 会话流 / 文件查看器 / 变更台账，`desktop/Coax.Acp` 工具事件解析与反向文件桥。
> 参考：ChatACP `D:\SDK\ChatACP_Git`（webview `media/acp-chat/shared/markdown.js`、`src/acp-module/ui/fileRef.ts`、
> `src/acp-module/ui/sidebarProvider.ts`）；Grok 返回形状取自本机
> `~/.grok/sessions/D%3A%5CSDK%5CCOAX/<session>/updates.jsonl` 的实际记录。

## 0. 结论摘要

| 需求 | 结论 | 优先级 |
|---|---|---|
| 1. 正文文件路径可点击跳转 | COAX 已有「行内代码路径」与「工具行路径」两条点击链，但只覆盖窄扩展名、只识别反引号内路径，Markdown 链接按整段首个链接处理，行号不落位，找不到时静默。按 ChatACP 的 `FILE_EXTS` + `looksLikeFileRef` + 裸路径 linkify + `parseFileRef` + 工作区回退搜索对齐。 | P0 |
| 2. 不再通过 ACP 接管 Read/Write，改读 Grok 工具结果 | 关闭 ACP 反向文件桥后，从 `tool_call_update` 的 `content`（`text` / `diff`）与 `rawOutput`（`ReadFile.FileContent`）提取路径、读内容、写前/写后内容；同一份结果同时喂 Quick Open、工具行 Diff、变更台账。 | P0 |
| 3. 每轮用户输入记录一次工作区快照，不污染真实 Git，保留 3 天 | 推荐「独立 `GIT_DIR` 的影子 Git 仓库 + 每轮一个无父提交 + `refs/turns/<时间戳>` + 删除过期 ref 后 `gc --prune=now`」。真实 `.git` 的 refs / index / objects 均不写；git 已是 SCM 面板的既有依赖。 | P1 |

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
| `HostToolBridge.cs:306` | 宿主 MCP 的 `read_file` / `write_file` 复用同一个 `GrokFsBridge` |

因此关闭 ACP 反向文件桥会同时影响三件事：Grok 的 `fs/*` 反向请求、工具行的写盘变更条、宿主 MCP 的文件工具。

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
| P0 | 解耦宿主 MCP 文件工具 | `HostToolBridge.cs:306` | 把 `read_file` / `write_file` 依赖的读、写、解析从 `GrokFsBridge` 抽成独立 `HostFileService`（或保留一个不挂到 ACP 的实例）；MCP 工具面继续可用 |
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

- 不能保证 stale-write 守卫、EOL/BOM 保真、工作区边界拒绝；这些能力只保留在宿主 MCP 的 `write_file` 路径。
- 文件内容以 Grok 结果为「意图」，实际磁盘可能因编码/换行/后处理不同；Diff 的右栏优先读磁盘，左栏用 `oldText` 或上一轮快照。
- 终端命令（`run_terminal_command`）改的文件不在工具结果里；需要第 4 节的回合快照兜底，或明确标注「终端改动不进本轮 diff」。
- `initialize` 不再声明 fs 能力后，仍可能有个别 agent 发反向请求；返回错误并记录 wire log，便于确认没有遗漏的 Read/Write 依赖。

### 3.4 验收

- 同一轮里 `read_file` → `search_replace` → `write`：
  - read 工具行点击打开原文件；`rawOutput.FileContent.raw_output` 作为最近读取基线。
  - search_replace 工具行展开显示 `oldText/newText` 的真实 diff；点击打开 Diff。
  - write 工具行点击打开 Diff；变更条出现对应文件；Keep / Undo 可用（整文件基线存在时）。
- 关闭 fs 桥后，wire log 中 `fs/read_text_file` / `fs/write_text_file` 反向请求计数为 0；宿主 MCP 的 `read_file` / `write_file` 仍可用。
- 历史会话回放不因缺少 `rawOutput` 崩溃；工具行至少显示 `content` 文本。
- 大文件（> 2 MB）只显示截断预览与「查看全文」，不把整段塞进工具行。

## 4. 需求 3：每轮用户输入的工作区快照

### 4.1 需求拆解

- 每次「用户实际输入」对应一条记录（一轮），记录该轮结束后的工作区状态。
- 记录要能像 Git 提交一样查看：本轮改了哪些文件、每个文件的 diff、可回到本轮之前。
- 不写真实仓库的 commit / branch / stash / index。
- 只临时保留，超过 3 天自动清除。

### 4.2 工具选型

| 方案 | 隔离真实 Git | 每轮提交 | 查看 diff | 过期清理 | 依赖 / 风险 | 结论 |
|---|---|---|---|---|---|---|
| 独立 `GIT_DIR` 影子仓库 | 是：refs / index / objects 全在影子目录 | 是：每轮 `commit-tree` + 独立 ref | 原生 `git diff` / `show` | 删除过期 ref 后 `gc --prune=now` | 已有 git（SCM 面板）；需处理大仓库扫描 | **推荐** |
| `git stash create` | 否：对象写进真实 `.git/objects` | 可生成 commit | 可以 | `gc` 才会清 | 仍污染真实对象库，且不受 ref 保护 | 不采用 |
| 真实仓库隐藏分支 / worktree | 否：refs 与对象都在真实仓库 | 是 | 是 | 需删分支 + gc | `git log --all` 可见，易误推 | 不采用 |
| `jj` colocated | 基本是：`.jj` 独立，Git 仅作为后端 | 自动快照，但「每轮一条 message」要显式 `jj new/describe` | 原生 | `jj util gc` 按过期时间 | 新增 `.jj` 目录与 jj 二进制；本机未安装，命令细节未验证 | 可选，团队已用 jj 时 |
| 自建文件副本 / 内容寻址存储 | 是 | 需自己写 manifest | 需自己写 diff | 按目录时间删除 | 无额外依赖，但要实现去重、编码、diff | 备选，工作量大 |
| `restic` / `borg` / `bup` | 是 | 不适合 per-turn | 有 | 有 retention | 面向备份，快照粒度和调用成本不匹配 | 不采用 |

### 4.3 推荐方案：影子 Git

核心约束：**每条记录是一个无父提交**，这样删除旧 ref 后旧提交不会被新提交的祖先链保活，`gc --prune=now` 才能真正清掉。

目录（放在用户数据目录，不放工作区，避免被项目 `.gitignore` / 清理脚本影响）：

```
%LOCALAPPDATA%\Coax\turn-history\<workspace-hash>\
  shadow.git\          # 独立 GIT_DIR
  shadow.index         # 独立索引（只注入子进程）
  state.json           # 工作区根、最近一个提交、最近 tree
```

`workspace-hash` 用规范化 cwd 的 SHA-256 前 16 位；`state.json` 里存原始 cwd 便于诊断。

每轮流程：

1. 用户输入被接受时分配 `turnId` 与开始时间（只记录元数据，不立刻提交）。
2. 回合结束（`end_turn` / 用户停止 / 失败收尾）后：
   - 子进程环境设 `GIT_INDEX_FILE=<shadow.index>`，其余 `GIT_DIR` / `GIT_WORK_TREE` 用命令行参数。
   - `git --git-dir=<shadow> --work-tree=<cwd> add -A`
   - `git ... write-tree`
   - 与 `state.json` 的上一次 tree 比较；相同则跳过（本轮无改动）。
   - `git ... commit-tree <tree> -m "<message>"`（需要 `GIT_AUTHOR_*` / `GIT_COMMITTER_*`）。
   - `git --git-dir=<shadow> update-ref refs/turns/<utc>-<seq> <commit>`
   - 写回 `state.json`。
3. 提交说明：用户输入首行（截断 120 字符）+ `turnId` + 时间 + 模型；正文可存完整输入，但注意隐私，默认只存首行。

查看与 diff：

- 列表：`git --git-dir=<shadow> for-each-ref --sort=-refname refs/turns`。
- 本轮 diff：`git --git-dir=<shadow> --work-tree=<cwd> diff <prevCommit> <currCommit> --stat` / `--name-status` / `--patch`。
- 单文件：`git ... diff <prev> <curr> -- <path>`。
- 回到本轮之前：把 `<prevCommit>` 的 tree 检出到临时目录，再按文件写回工作区；写回前用 `git diff` 核对当前磁盘仍是 `<curr>` 的内容，冲突时拒绝覆盖。

过期清理：

- ref 名带 UTC 时间戳（`refs/turns/20261204T101500Z-0007`）。
- 启动时 + 每 6 小时：列出 `refs/turns/*`，删除 `now - timestamp > 72h` 的 ref。
- `git --git-dir=<shadow> reflog expire --expire=now --all`
- `git --git-dir=<shadow> gc --prune=now`
- 3 天是默认值，配置项可调；另提供「立即清除全部回合记录」。

### 4.4 已在本机验证的命令链

环境：`git version 2.45.2.windows.1`，临时工作区 + 独立 bare 仓库。

验证结果：

- 第一次快照 `c1`、第二次快照 `c2` 均生成；`git diff --stat c1 c2` 输出 `a.txt | 2 +-`，`ls-tree` 同时包含修改文件与新增文件。
- 真实仓库的 `for-each-ref` 只有 `refs/heads/master`，影子仓库的 refs 只有 `refs/turns/*`；两边互不影响。
- 删除 `c1` 的 ref、`reflog expire --expire=now --all`、`gc --prune=now` 后，`cat-file -t c1` 返回 `could not get object info`，确认过期对象被清掉。
- 关键实现细节：`GIT_INDEX_FILE` 只对子进程生效。测试时把它设在父 shell 里，`git -C <real> status` 会误用影子索引，看起来像真实仓库被改动；生产代码必须用 `ProcessStartInfo.Environment` 注入，不能改进程全局环境。

### 4.5 性能与边界

- **首轮成本**：`git add -A` 会扫描工作区；大仓库（UE / Unity）首轮可能数秒到数十秒。建议后台线程执行，失败只记日志，不阻塞回合。
- **增量优化**：用文件监听（`FileSystemWatcher`）收集本轮触达路径，改用 `git add -A -- <paths>` + `git add -u` 处理删除；首轮或监听不可用时回退全量 `add -A`。
- **大文件 / 二进制**：Git 会完整存 blob；建议跳过 `bin/obj/node_modules/artifacts` 等目录，设置单文件上限（例如 50 MB），超限只记录路径与 size，不存内容。
- **LFS / submodule**：只记录指针或 gitlink，不做 LFS 内容迁移；在记录里标注。
- **编码 / 换行**：影子仓库用 `-c core.autocrlf=false -c core.fileMode=false`，保存磁盘字节原样。
- **非 Git 工作区**：影子仓库不依赖工作区是否有 `.git`；没有 `.gitignore` 时用 `shadow.git/info/exclude` 放默认排除项。
- **安全**：记录可能含密钥；目录放在用户 profile 下，不随项目提交，不上传网络；提供「清除全部」与「暂停记录」开关。

### 4.6 与需求 2 的协同

- `write` / `search_replace` 的 Diff 左栏优先用本轮开始前的快照，而不是依赖「最近一次 read」；读缓存缺失时仍能得到准确基线。
- `ChangeTracker` 的整文件 Undo 可以用上一轮快照恢复，减少对写前内容的依赖。
- 终端命令造成的改动也能在回合结束时进入快照，弥补「只解析 Grok 工具结果」看不到的写入。

### 4.7 验收

- 连续 3 轮用户输入（含无改动的一轮）：产生 2 条有改动的记录，无改动轮不产生空提交；每条的 diff 与文件系统实际变化一致。
- 真实仓库 `git status`、`git log`、`git for-each-ref` 在记录前后完全一致；真实 `.git/index` 的 mtime 不变。
- 修改一个文件后，用上一轮快照恢复，内容与记录中的 `before` 一致；磁盘在本轮后又被人改动时，恢复被拒绝并提示冲突。
- 把某条 ref 的时间戳改成 4 天前，执行清理后该 ref 与对象消失；3 天内的记录仍可 diff。
- 大仓库首轮记录期间 UI 不卡顿；记录失败时回合正常结束，日志有原因。

## 5. 实施顺序

| 顺序 | 内容 | 依赖 | 预计改动面 |
|---|---|---|---|
| 1 | `FileRefParser` + 单测 + Markdown 裸路径 linkify | 无 | `Controls/MarkdownBlock.cs`、新增 parser |
| 2 | 文件查看器行号/范围定位 + 统一解析回退 | 1 | `FileViewerViewModel`、`MainWindow.axaml.cs`、`QuickOpenService` |
| 3 | `GrokToolResult` 解析 + `TextOf` 修正 + 工具行 Diff | 无 | `Coax.Acp/GrokUpdate.cs`、`MainWindowViewModel` |
| 4 | 关闭 ACP fs 桥 + 解耦 `HostToolBridge` 文件工具 | 3 | `GrokSession`、`HostToolBridge`、`BuildProfile` |
| 5 | `ChangeTracker.RecordObserved` + 结果喂台账 | 3 | `ChangeTracker`、`MainWindowViewModel` |
| 6 | 影子 Git 回合快照 + 清理定时器 | 5 | 新增 `TurnHistoryService`、`WorkspaceRuntime` |
| 7 | 两处 Diff 来源合流（工具结果 / 回合快照 / 台账） | 3–6 | `MainWindowViewModel`、`SourceControlService` 复用 |

## 6. 未验证与待确认

- ChatACP 的 `FILE_EXTS` 是当前基线；是否要加入 COAX 特有的 `axaml` / `slnx` / `csproj` 等，需要在实现时确认（COAX 自己的 `FileRefPattern` 已有部分）。
- Grok 不同后端（`grok_build` / `opencode` / 其他 ACP agent）的 `content` / `rawOutput` 形状可能不同；实现时按「diff → rawOutput → content text → rawInput」降级，并用历史会话回放验证。
- 关闭 ACP fs 桥后，是否还有 agent 依赖 `fs/read_text_file` 才能工作，需要在真实会话里用 wire log 确认；如有，按 per-agent 保留能力位。
- `jj` 方案未在本机安装验证；命令名与过期参数以引入时的版本文档为准。
- 3 天保留期、单文件上限、排除目录、是否记录完整用户输入，均建议做成配置项，默认值取本文口径。
