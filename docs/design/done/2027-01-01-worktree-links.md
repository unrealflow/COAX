# Master/Worker worktree 复用目录联接（2027-01-01）

> 状态：**实现完成，真实宿主探针已通过（2027-01-02 策略变更，快探针 53/53 全绿）**。
> 需求原话：「对于 Master/Worker 的工作区，worktree 中很多资源应该是可以直接复用 Master 的，要求有一个文件来配置 worktree 中使用硬 mklink /J 链接到主工作区的目录，若没有配置则用户和 Master 的新 worker session 的操作会失败并给出明确的要求配置的提示，Master 可以正常拉起。每次新建 worker session 时按配置文件检查并直接更新链接情况。」

## 0. 合同

- **目标**：新增工作区根 `.wci/worktree-links.json` 配置，每次新建 Worker 会话前按配置在 `<root>\.wci\worktrees\devN` 下建立 / 刷新指向主工作区同目录的目录联接（junction，`cmd mklink /J` 等价能力，不需要管理员权限）。未配置或配置非法时 Worker 创建失败并给出明确提示，Master 可正常建立，已有 Master / Worker 会话不受影响。
- **非目标**：不做递归符号链接、不依赖管理员权限；不改 `master-worker.json` 既有结构；不自动 `git worktree add`；不改 `docs/design/README.md`；不新增单元测试（验收走真实宿主探针）。
- **验收证据**：`build.ps1 -Dev -Fast` 0 警告 / 0 错误；`scripts/agent/probe.ps1 shot master-worker` 覆盖无配置 Master 可拉起、用户新建 Worker 失败并提示、`worker_create` 结构化失败且无槽位泄漏、配置后自动建立 / 刷新 junction 且可读写主工作区、改配置刷新、非法配置与普通目录冲突拒绝。
- **允许放宽项**：SSH 远端工作区不支持 Windows 目录联接，返回明确的结构化错误 `WORKTREE_LINKS_UNSUPPORTED`；主工作区源目录不存在时创建空源目录（见 §2）。
- **时间盒**：单批实现 + 探针验收。

## 1. 配置文件与校验

文件：`<workspace>/.wci/worktree-links.json`，UTF-8 JSON：

```json
{ "directories": ["node_modules", "assets\\cache"] }
```

校验规则（`Services/MasterWorker/WorktreeLinks.cs` 的 `TryLoadConfig` / `NormalizeRelative`）：

- 文件缺失、不是合法 JSON、顶层不是对象、`directories` 缺失或不是字符串数组 → `WORKTREE_LINKS_NOT_CONFIGURED`；错误文本包含 `.wci/worktree-links.json` 完整路径与示例格式 `{"directories":["node_modules","vendor"]}`。
- 条目：`/` 与 `\` 均按目录分隔符归一化；拒绝空项 / 仅空白、绝对路径、盘符 / 含冒号路径、`..` 段、非法文件名字符、空路径段（`a//b`、尾随斜杠）、以及 `.wci` / `.git` / `.svn` / `.hg` 等内部目录段（任意层级）。
- 拒绝重复项（按归一化路径、Windows 大小写不敏感）与互相嵌套项（如 `assets` 与 `assets/cache`），避免同一槽位内出现祖先 junction 与子路径链接冲突。
- 空数组 `{"directories":[]}` 视为合法配置（不建立任何链接，允许创建 Worker）。
- 未改 `master-worker.json` 结构，旧文件可直接沿用。

## 2. 链接语义与源目录缺失策略

对接入的主工作区源路径与 worktree 目标路径做只读预检，全部通过后才变更文件系统：

- **主工作区源目录存在**：要求源路径各段都是普通目录（路径中不得经过 junction / 符号链接，防止借配置逃逸工作区）；若源路径已存在但是文件则拒绝。
- **主工作区源目录不存在**：选择**在主工作区创建空源目录**，再建立 junction；后续 Worker 与 Master 看到同一个空目录。探针覆盖了缺失源 `assets\\cache` 自动创建空目录并建立联接。
- **worktree 目标不存在**：创建父级普通目录并 `mklink /J` 建立目录联接。
- **worktree 目标已是目录联接**：
  - 目标与主工作区同路径一致 → 保持不动（幂等，不重建）。
  - 指向错误目标 → 只删除该 junction 链接本身（非递归），再重建为指向主工作区同路径的 junction。
- **worktree 目标已有非 junction 项（2027-01-02 策略变更）**：普通目录 / 文件 / 符号链接 / 其他重解析点均只删除 worktree 侧该目标本身（普通目录连同其中内容一起递归删除，遇到内部重解析点只删链接本身、不触碰目标内容），随后直接创建指向主工作区同路径的 junction；不再返回 `WORKTREE_LINKS_CONFLICT`。只处理配置中列出的 worktree 侧目标路径本身：主工作区源目录与 worktree 未配置目录均不修改或删除。
- **配置变更后的刷新**：每次新建 / 原地替换 Worker 会话以及复用既有 Worker 槽位（历史重开 / `worker_send` 恢复）都会扫描槽位目录下“目标等于主工作区同相对路径”的托管 junction；不在新配置里的过期托管 junction 删除，并向上剪掉因此变空的普通目录（不删任何文件或非空目录），再补齐配置新增项。扫描不穿越任何 reparse point，也不会进入 `.git` / `.wci`。
- **回滚**：预检失败不改动磁盘；应用阶段失败时删除本次新建的 junction 与本次创建的空目录（含槽位目录若为本次创建），避免残留链接 / 空槽位目录。

## 3. 安全策略

- 配置路径词法归一化后仅允许工作区根内相对路径，禁止绝对路径 / 盘符 / `..` / 内部目录 / 嵌套，防止目标逃出工作区或覆盖 COAX 内部状态。
- 槽位目录复用 `MasterWorkerStore.TryResolveSafeWorkerDirectory`（必须位于 `.wci/worktrees` 内，路径各段不得是重解析点）。
- worktree 目标已存在且是**普通目录 / 文件 / 符号链接 / 其他重解析点**时，只删除配置目标路径本身并替换为指向主工作区同路径的 junction（2027-01-02 起不再返回 `WORKTREE_LINKS_CONFLICT`）：普通目录连同其中内容递归删除，内部遇到 junction / 其他重解析点只删除链接项本身、不触碰其目标内容；普通文件与符号链接删除该项本身；主工作区源目录、worktree 未配置目录与其他路径不受影响。
- 目录联接（reparse tag `IO_REPARSE_TAG_MOUNT_POINT`）仍视为可更新对象：错误目标只删除链接本身，使用 `Directory.Delete(path, false)`，失败退回 `cmd /c rmdir`，不触碰目标内容；目标正确时保持原样不重建。
- worktree 路径上级若出现未受管理的 junction 或重解析点，拒绝穿越（`WORKTREE_LINKS_CONFLICT`）；过期托管上级 junction 仅在确认目标等于主工作区同路径时才允许先删除再建普通目录。
- 主工作区源路径各段若经过链接 / 重解析点同样拒绝。
- `worker_delete purge` 扩展：仅当槽位目录内只剩“受管理 junction + 仅由受管理 junction / 空目录构成的普通目录”时，先删链接本身与空目录再删槽位目录；出现任何文件、符号链接、非托管 junction 或非空目录时返回 `PURGE_NOT_EMPTY` 且不改动任何内容（`WorktreeLinks.ClearManagedLinksForPurge`）。
- 兼容既有路径安全风格：不改 `master-worker.json` 字段，不破坏 `worker_delete` 越界 / 重解析点拒绝逻辑。

## 4. 入口接入与错误码

- **用户新建 Worker**（`MainWindowViewModel.Agent.cs` 的 `CreateSessionRuntimeAsync`，含双击 / 新建会话 / 自动建会话 / Super `create_session` 等经 `ResolveMasterWorkerSlotForSession` 分配 Worker 槽位的入口）：当 `slot.Role == "worker"`、无 `loadSessionId`、非替换会话时先调用 `WorktreeLinks.EnsureWorkerSlot`；失败时释放本次保留的槽位（`ReleaseUnboundSlot`）、写日志并 `ShowToast(message)`，不创建会话。
- **MCP `worker_create`**（`MainWindowViewModel.MasterWorker.cs`）：`ReserveWorkerSlot` 后在创建会话前同步链接；失败释放槽位并返回 `{ ok:false, error:<ErrorCode>, message:<含配置路径与配置方法的说明> }`，随后传入 `workerLinksPrepared: true` 跳过重复同步。
- **已有会话 / 复用既有 Worker**：历史载入 / 回收恢复 / 替换（`loadSessionId` 非空或 `replacing` 非空）以及 `EnsureWorkerRuntimeAsync`（`worker_send` 复用已绑定 Worker）走 `WorktreeLinks.RefreshExistingWorkerSlot` 同步槽位目录；配置缺失 / 非法或 SSH 远端时跳过同步，不阻断已有 Master / Worker；其他链接同步失败写日志但不阻断复用。
- **Master 拉起**：Master 槽位不走链接同步，无配置也能正常创建与发送首条消息。
- **错误码**：
  - `WORKTREE_LINKS_NOT_CONFIGURED`：配置缺失 / JSON 非法 / 结构或条目非法；
  - `WORKTREE_LINKS_CONFLICT`：槽位路径不安全、源路径异常（源路径为文件 / 经过链接）、worktree 上级为未受管理 junction 或非目录、目标探测失败等；
  - `WORKTREE_LINKS_UNSUPPORTED`：SSH 远端工作区；
  - `WORKTREE_LINKS_FAILED`：文件系统操作 / 删除替换目标 / `mklink` 失败或 purge 清理失败。
- **提示文案**：包含 `.wci/worktree-links.json`、实际完整配置路径、JSON 格式示例；用户可见 toast 与 `worker_create` 的 `message` 使用同一文案。

## 5. 实施落点

- 新增 `desktop/Coax.Desktop/Services/MasterWorker/WorktreeLinks.cs`：配置读取校验、预检、托管 junction 扫描 / 清理、`mklink /J` 创建、目标读取（Win32 `DeviceIoControl FSCTL_GET_REPARSE_POINT` 区分 junction 与符号链接）与 purge 前检查。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Agent.cs`：`CreateSessionRuntimeAsync` 新建 / 原地替换 Worker 会话前同步与失败处理；既有 Worker 历史重开 / 恢复走 `RefreshExistingWorkerSlot`。
- `desktop/Coax.Desktop/ViewModels/MainWindowViewModel.MasterWorker.cs`：`worker_create` 链接同步与结构化失败；`EnsureWorkerRuntimeAsync` 复用既有 Worker 时刷新槽位链接；`worker_delete purge` 走 `ClearManagedLinksForPurge`。
- `desktop/Coax.Desktop/Views/MainWindow.MasterWorkerProbe.cs`：更新原有空目录断言为链接断言，新增 MW3c / MW3d / MW14a–MW14f，并让探针清理先移除 junction。

## 6. 探针覆盖与证据

`pwsh -NoProfile -File scripts/agent/probe.ps1 shot master-worker -Full` 覆盖：

- MW3c：无 `.wci/worktree-links.json` 时 Master 已可正常拉起与发送（MW2/MW3），用户新建 Worker 失败、toast 含 `.wci/worktree-links.json` 与 `directories` 配置方法、无新会话 / 无 dev0 槽位 / 无目录。
- MW3d：无配置时 `worker_create` 返回 `error=WORKTREE_LINKS_NOT_CONFIGURED`，message 含配置路径与方法，槽位仍只有 `master`，无 dev0 目录，会话数不变。
- MW3b / MW4 / MW4b / MW10：配置 `["shared","assets\\cache"]` 后新建 Worker（用户入口与 `worker_create`）自动创建 junction；缺失源 `assets\cache` 创建空源目录；通过链接读主工作区文件、写主工作区文件均生效；`worker_delete purge` 能清掉仅含受管理联接的槽位目录且不动主工作区内容。
- MW14a：malformed JSON、缺 `directories`、绝对路径、盘符、`..` 逃逸、空项、重复项、内部目录 `.git/objects`、互相嵌套 → 全部 `WORKTREE_LINKS_NOT_CONFIGURED` 且无槽位 / 会话泄漏、已有链接不被破坏。
- MW14b：修改配置为 `["shared","tools\\cache"]` 后再次 `worker_create`：错误目标 junction 更新回主工作区、过期 `assets/cache` 链接及空父目录移除、新 `tools/cache` 主工作区空目录与 junction 创建、链接读写主工作区内容、错误目标目录内容未受影响。
- MW14c：worktree 目标已有普通目录 + 用户文件（含嵌套子目录）→ 该目录连同内容被删除并转为指向主工作区同路径的 junction，透过链接读取主工作区源内容；未配置目录与主工作区源目录保持完整；槽位 / 会话正常绑定。
- MW14d：移除配置后已有 Master / Worker 仍可发送，新 `worker_create` 仍返回 `WORKTREE_LINKS_NOT_CONFIGURED` 且无槽位泄漏。
- MW14e：既有已绑定 Worker 复用（`worker_send`）走刷新策略：缺失目标创建、普通目录转换、错误目标 junction 更新、正确 junction 保持原样（创建时间 / 写入时间不变）、未配置目录保留、槽位 / 会话绑定不变。
- MW14f：既有 Worker 从历史重开（载入路径）同样刷新链接：缺失 / 普通目录转换并保持槽位绑定。
- MW2/MW3：无配置时主从工作区首个新会话为 Master 并正常发送（原有用例保持通过）。

实际运行结果（2027-01-01）：

- `pwsh -NoProfile -File build.ps1 -Dev -Fast` → 退出码 0，0 个警告 / 0 个错误。
- `pwsh -NoProfile -File scripts/agent/probe.ps1 shot master-worker -Full`（隔离 TEMP 运行，避免与其他工作树探针的临时目录清理互扰）→ 退出码 0；`artifacts/probe/last/probe.json`：`total=39 passed=39 failed=0 incomplete=false elapsedMs=98797`；`91-master-worker.probe.txt` 末行 `[MW99] RESULT: PASS pass=38 fail=0`，证据文件含 `91-master-worker-*.png` / 布局树与 `probe.json`。
- 关键断言实测值：MW3c toast 与 MW3d message 均含 `.wci/worktree-links.json` 与 `{"directories":...}` 配置方法；MW3b/MW4 中 `shared`、`assets\cache` junction 目标分别为主工作区同路径，缺失源 `assets\cache` 自动创建为空目录，链接读 `from-master`、写 `from-worker` 回主工作区成功；MW14a 九类非法配置全部返回 `WORKTREE_LINKS_NOT_CONFIGURED` 且槽位 / 会话无泄漏；MW14b 错误目标 junction 更新、过期 `assets/cache` 与空父目录移除、`tools/cache` 新建并读写成功；MW14c 普通目录冲突返回 `WORKTREE_LINKS_CONFLICT` 且用户文件保留、无半创建链接；MW14d 缺配置时已有 Master / Worker 仍可发送，新 `worker_create` 仍被拒绝且无槽位泄漏。
- 未验证项：SSH 远端工作区（本机 mock 探针未覆盖，代码返回 `WORKTREE_LINKS_UNSUPPORTED`）；真实带空间 / 中文路径的 `mklink /J`（探针临时路径无空格，`ProcessStartInfo.ArgumentList` 走标准参数引用）。

## 7. 2027-01-02 策略变更与复核

- **变更**：worktree 配置目标为普通目录 / 文件 / 其他非 junction 项时，不再返回 `WORKTREE_LINKS_CONFLICT`，改为只删除 worktree 侧该目标本身（普通目录递归连同其中内容；内部重解析点只删链接项本身、不触碰目标内容）并直接替换为指向主工作区同路径的 junction；主工作区源目录、worktree 未配置目录与上级未受管理链接不受影响。目标为正确 junction 时保持原样不重建；错误目标 junction 沿用只删链接本身的更新方式。
- **既有 Worker 复用 / 刷新**：新增 `WorktreeLinks.RefreshExistingWorkerSlot`；历史重开 / 恢复（`CreateSessionRuntimeAsync`）与 `EnsureWorkerRuntimeAsync`（`worker_send` 复用已绑定 Worker）接入。配置缺失 / 非法与 SSH 远端时跳过同步，不阻断已有 Master / Worker；新建 / 原地替换仍保持原失败语义并释放本次保留的槽位、不泄漏槽位。其他同步失败记录日志后继续复用既有 Worker。
- **文档**：`agent.md` 第 10 节同步更新为上述行为。
- **验证（2027-01-02）**：`pwsh -NoProfile -File build.ps1 -Dev -Fast` → 退出码 0，0 警告 / 0 错误；`pwsh -NoProfile -File scripts/agent/probe.ps1 shot master-worker` 快探针（`COAX_PTY_LOCAL=1` 隔离运行，`-Dir` 指向独立临时目录）→ `probe.json`：`total=53 passed=53 failed=0 incomplete=false elapsedMs=173174`；`91-master-worker.probe.txt` 末行 `[MW99] RESULT: PASS pass=52 fail=0`（`MW99` 汇总行另计 1 项）。
- **关键断言实测值**：MW14c 普通目录 `conflict`（含 `user.txt` / `nested/deep.txt`）被删除并转为 junction，读取到 `master.txt == from-master-conflict`，未配置目录 `keep/keep.txt` 与主工作区源目录保留，dev2 槽位 / 会话绑定正常；MW14b 错误目标 junction 更新且原目标内容完好；MW14e 既有 Worker dev2 经 `worker_send` 刷新：`sharedRetained=True`（创建 / 修改时间不变）、`conflict` 普通目录转换、`extra` 错误 junction 更新、`fresh` 缺失创建并读到 `fresh-from-master`、`keep=True`、会话数不变（4→4）、会话 / 槽位绑定不变；MW14f 历史重开 dev2 时普通目录 `shared` 转换成功并保持槽位绑定；MW14a / MW14d / MW90 收尾均通过。
- **未验证项**：SSH 远端工作区（本机 mock 探针未覆盖，代码返回 `WORKTREE_LINKS_UNSUPPORTED`）；真实带空格 / 中文路径的 `mklink /J`；作为配置目标的普通文件 / 符号链接 / 其他重解析点转换与普通目录内嵌套只读 / 重解析项的删除分支未在探针夹具中单独构造，仅有实现路径与编译覆盖。
