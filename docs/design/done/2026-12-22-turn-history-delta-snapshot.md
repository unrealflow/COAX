# 2026-12-22 回合快照改为只跟踪变更文本文件（大仓库发送卡住根治）

## 1. 现象与根因

在 `F:\SDK\project-bugfix`（UE5 仓库，真实仓库 226,790 个已跟踪文件，`.gitignore`
为「`*` 全忽略 → `!*/` → `!*.c/.cpp/.h/...` 白名单」）点击发送后长时间停住。

根因：影子裸仓库索引初始为空，真实仓库已跟踪的文件在影子视角全部是「未跟踪 + 被白名单放行」，
每轮发送的影子 `git status -uall` 产出 20,220,076 字节 / 216,389 条记录、耗时约 12.8 s，
随后逐文件嗅探并 `git add` 把整库文本重新写进影子对象。

## 2. 方案：影子仓库只记录「真实 git status 报告有变更的文本文件」

- **增量跟踪**：`BuildSnapshotAsync` 调用真实仓库只读
  `git --no-optional-locks status --porcelain=v1 -z --no-renames --untracked-files=all`，
  只把其中非删除态的文本文件（≤5MB、非二进制）`git add -f` 进影子索引后 `write-tree`。
  未变更的已跟踪文件不进入影子树。干净仓库的影子树与影子索引为空（不跟踪任何文件）。
- **提交元数据**：不拷贝真实 index、不写 alternates、不写种子提交。每个影子提交对应
  `<root>/meta/<commit>.json`，记录 `gitHead`（快照时刻真实 HEAD）、`statuses`（状态码 → 路径）
  与 `skipped`（二进制 / 超限文件）。提交复用条件：tree、`gitHead` 相同且上一提交仍存在。
- **差异按三方来源合并**（`ChangesAsync`）：候选路径 = 影子树前后 diff ∪ 前后快照 meta.statuses
  的键 ∪（`gitHead` 变化时）真实仓库 `diff-tree --name-only prevHead..currHead`。
  单个路径的快照状态（`ReadSnapshotStateAsync`）：影子树有 blob → 按文本/二进制读；否则 meta 状态为
  `D` → 不存在；否则真实 `gitHead` 存在该路径 → 读真实 blob（干净仓库/未改动文件的写前内容由此而来）；
  否则不存在。前后两态比较得出 A / M / D。
- **撤销 / 恢复**：`UndoFileAsync` 先核对磁盘字节与当前快照一致（影子 blob / 真实 HEAD 干净态 /
  删除态），再写回前快照字节；`RestoreAsync` 对「当前 ∪ 目标」快照出现的路径逐个恢复为目标三态
  （影子 blob、删除、或快照时刻真实 HEAD blob），跳过 `skipped`。`FindRestoreConflictAsync`
  以真实 status 中「两份快照 statuses 之外的新文本改动」判定冲突。
- **清理**：过期 ref 删除后 `ParkHeadAsync` 指向剩余最新记录，一条不剩时回到 unborn；
  reflog expire + `gc --prune=now` + 清理孤立 meta。`CaptureBaselineAsync` / `EndTurnAsync`
  复用 `state.LastCommit` 前用 `git cat-file -e` 确认该提交仍存在，避免 gc 后引用已删提交。
- **旧影子仓库**：直接删除全部旧目录（`%LOCALAPPDATA%\Coax\turn-history` 下 2,648 个目录），
  不留旧版兼容 / 迁移代码与模型标记文件。
- **Windows 删除**：`DeleteRoot` 递归删除前清掉 git 对象文件的只读属性，否则 `Directory.Delete`
  报 `Access to the path ... is denied`。

## 3. 实测数据

`F:\SDK\project-bugfix`（旧影子仓库已清空）：

| 项 | 旧模型 | 新模型 |
|---|---|---|
| 影子 `status` 输出 | 20,220,076 字节 / 216,389 条 / 12,756 ms | 真实 status 110 字节 / 2 条 / 1,692–1,706 ms（3 次测量） |
| 影子树跟踪文件 | 白名单全部源文件 | 首轮基线 2 个（2 条 `??` 文本文件），回合后 3 个（加 `mock-notes.md`） |
| 影子 objects | 逐轮整库文本 | 首轮 9 个文件 / 86,123 字节 |
| alternates | 种子方案使用 | 不存在 |
| 回合 refs / meta | — | `base cb73127` / `end e7376a1`，`meta/*.json` 3 个，`skipped` 为空 |

## 4. 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- `TurnHistoryServiceTests`：25/25 通过。覆盖：干净仓库空树 + 写前内容读真实 `gitHead`、仅脏文本进影子树
  （白名单 .gitignore / 未改动文件与二进制不进）、回合改脏后改回干净、恢复到干净快照、首轮删除已跟踪文件、
  恢复只改写差异路径并跳过二进制、全部回合 ref 过期清理后下一轮保持正确、子目录工作区只跟踪工作区内脏文件
  （26 → 25：删除旧模型迁移用例）。
- 零额度 mock（`run.ps1 -Dev -NoBuild -Cwd F:\SDK\project-bugfix -AutoRun probe -AutoElicit 1 -ExitAfter 40 -Wait`）：
  完整回合写入 `base` / `end` ref，影子树仅跟踪 2→3 个未提交文本文件，`skipped` 为空；
  运行后已删除 `mock-notes.md` 与 bugfix 影子缓存。
- 未验证：真机 `-Live` 会话；大仓库里发生大量真实改动（数百文件）时的耗时未单独测量。

## 5. 已知限制

- 二进制文件与 >5MB 文本不进入影子树（记入 `skipped`），不提供逐文件 Undo / diff。
- 影子快照的写前内容依赖真实仓库 `gitHead` 中的 blob；若真实仓库随后重写历史并 gc 掉旧对象，
  旧快照中未在影子树出现的干净文件将读不到写前内容。
- 启动清理与首次发送并发时，发送侧仍可能等待清理的 `gc` 完成。
