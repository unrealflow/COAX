# COAX 并行开发工作区（2026-12-07）

> 状态：已创建并在本机验证（`git worktree` + 独立构建）。运行中的 Coax 实例未被改动。
> 目标：两条开发线同时改 COAX 时，源码、构建产物、应用实例、取证目录互不抢锁。

## 1. 工作区结构

| 路径 | 分支 / 提交 | 用途 |
|---|---|---|
| `D:\SDK\COAX` | `main` @ `c0b1c21` | 主线（当前带未提交改动） |
| `D:\SDK\COAX-dev2` | `dev2` @ `c0b1c21` | 并行开发线（本次新建） |
| `D:\SDK\COAX-head-baseline` | detached @ `5962775` | 既有历史基线，保持不动 |

```text
D:/SDK/COAX                c0b1c21 [main]
D:/SDK/COAX-dev2           c0b1c21 [dev2]
D:/SDK/COAX-head-baseline  5962775 (detached HEAD)
```

`dev2` 从 `main` 当前提交新建，**不包含**主线未提交的改动（见 §4）。

## 2. 隔离边界

| 资源 | 是否共享 | 说明 |
|---|---|---|
| `.git` 对象 / 远程 / 分支 | 共享 | worktree 只多一个工作目录，不复制历史 |
| 工作树文件 | 独立 | 两条分支各自 checkout，同一分支不能同时在两个 worktree |
| `bin/`、`obj/`、`artifacts/` | 独立 | 构建脚本按各自工作区根解析路径（`.gitignore` 已忽略） |
| NuGet / dotnet 包缓存 | 共享 | 只读复用，不产生写冲突 |
| `~/.chatacp`（agents、工作区列表、主题、cron） | 默认共享 | 单实例分组也按它划分；要独立实例见 §3.3 |
| `docs/evidence` | 独立 | 已 gitignore，两边的取证文件互不覆盖 |
| 随包 ConPTY 二进制 | 独立 | 首次构建时由 `fetch-conpty.ps1` 下载到本工作区 |

`build.ps1` 的停进程逻辑按**被锁输出目录**匹配（`build.ps1:236-256`）：在 `dev2` 构建只会结束占用 `dev2` 产物的实例，不会碰主线的 `artifacts` 实例。`-Kill` 例外，它无条件结束所有 `Coax.Desktop` / `Coax.MockAgent`，并行期间不要用；需要“宁可失败也不杀进程”时用 `-NoKill`（产物被占用返回退出码 3）。

## 3. 日常流程

### 3.1 编译与运行（各在自己的目录）

```powershell
cd D:\SDK\COAX-dev2
pwsh -File build.ps1 -Dev -Fast      # 只编 Coax.Desktop.csproj，产物在本工作区 bin
pwsh -File run.ps1 -Dev -NoBuild     # 用本工作区的开发产物启动
```

- 开发迭代用 `-Dev -Fast`；要发布合规包再跑不带 `-Dev` 的 `build.ps1`（产物落在本工作区 `artifacts\win-x64`）。
- `run.ps1` 默认走 `artifacts` 包，`-Dev` 走 `bin\<cfg>\net10.0`；两边路径都相对脚本所在工作区。
- 单测：`dotnet test server\ChatACP.WorkerServer.Tests`，各自工作区独立跑。

### 3.2 在 Coax 里打开第二个工作区（同一实例）

同一 `CHATACP_HOME` 下只允许一个窗口：第二个进程把 `--cwd` 转发给已运行窗口后退出（`Program.cs:289-301`），左栏多出一个工作区，会话、终端、布局按工作区隔离。

```powershell
D:\SDK\COAX\artifacts\win-x64\Coax.Desktop.exe --cwd D:\SDK\COAX-dev2
# 或
pwsh -File D:\SDK\COAX\run.ps1 -NoBuild -Cwd D:\SDK\COAX-dev2
```

适合“一个窗口里两条会话并行”，但两边共用同一份桌面二进制；`dev2` 的新构建不会自动出现在这个窗口里。

### 3.3 独立实例（两个窗口 / 两套 UI 状态）

单实例组 = `CHATACP_HOME`（`Program.cs:289`），给第二条线独立 home 即可并行启动：

```powershell
$env:CHATACP_HOME = "$env:USERPROFILE\.chatacp-dev2"
New-Item -ItemType Directory -Force $env:CHATACP_HOME | Out-Null
Copy-Item "$env:USERPROFILE\.chatacp\agents.json" "$env:CHATACP_HOME\agents.json"
pwsh -File D:\SDK\COAX-dev2\run.ps1 -Dev -NoBuild
```

独立 home 下 `agents.json`、主题、置顶会话、`coax-workspaces.json`、cron 都不共享；按需复制，不要整目录软链（写入会互相覆盖）。

取证运行不需要手写 home：`run.ps1 -Shot <dir>` 会把 `CHATACP_HOME` 指到 `<dir>\home`（`run.ps1:65-70`），两份工作区可同时跑 mock 截图。

### 3.4 构建与取证互斥关系

- 同一条线内：`build.ps1` 会等占用产物的实例退出（最多 20 s），`run.ps1` 启动本线产物。
- 跨线：`dev2` 构建与主线实例无交集；唯一共享的是 NuGet 缓存与 `~/.chatacp`（只读为主）。
- 隐藏桌面 / 低层 GUI 取证按工作区各自的 `-Shot` 目录隔离，命名别复用。

## 4. 未提交改动的同步

worktree 只含已提交内容。主线当前有未提交改动（截至本日 68 项），要带过去有两条路：

1. 推荐：先在主线提交（可拆多次），再到 `dev2` 执行 `git merge main` 或 `git rebase main`。
2. 临时对比：

   ```powershell
   git -C D:\SDK\COAX diff --binary > "$env:TEMP\coax-wip.patch"
   git -C D:\SDK\COAX-dev2 apply --3way "$env:TEMP\coax-wip.patch"
   ```

   `git diff` 不含未跟踪文件；新增文件先用 `git -C D:\SDK\COAX ls-files --others --exclude-standard` 列出来再复制。

不要直接复制整个工作树：两份历史不一致，回合并会退化成手工比对。

## 5. 合并回去与清理

```powershell
cd D:\SDK\COAX-dev2
git add -A; git commit -m "..."
cd D:\SDK\COAX
git merge dev2              # 或推分支开 PR
```

- 合并提交后让两个工作区回到同一基线：`cd D:\SDK\COAX-dev2; git merge --ff-only main`。
  之后两个分支同指一个提交，各自继续开分支并行开发。
- 合并验证按新基线重跑：`build.ps1 -Dev -Force`、server 单测、`Coax.Spike archive / journal / host`；
  冲突解决涉及接口签名时，两个 Spike 场景的宿主桩要同时实现新成员。

- 两边同时改同一文件时按普通冲突处理；分工尽量按文件 / 模块切。
- 用完清理：先提交或丢弃 `dev2` 改动，再 `git worktree remove D:\SDK\COAX-dev2`；分支确认合并后再删。
- `git worktree list` 里应只剩主线与基线。

## 6. 分工建议

| 线 | 建议范围 | 避免 |
|---|---|---|
| 主线 `main` | 会话流 / Rows / MainWindowViewModel 等热点文件 | 与 `dev2` 同时改同一文件 |
| `dev2` | SCM、终端、文件查看器、自动化等相对独立的模块 | 同步改 `App.axaml` 等共享样式文件 |

- 每线自己的待办写进 `docs/design/todo/<日期>-<主题>.md`，合并时统一索引。
- 取证放各自 `docs/evidence/`（不进 git），结论写回设计文档。
- 跨线共享的接口改动先合并主线，再由另一线 rebase，减少冲突面。

## 7. 常见问题

| 现象 | 原因 | 处理 |
|---|---|---|
| 第二个 `run.ps1` 没有新窗口 | 同 `CHATACP_HOME` 被单实例转发 | 接受转发（新增工作区）或按 §3.3 设独立 home |
| 构建返回 `BUILD-BLOCKED ... exit=3` | 本线产物仍被实例占用 | 关掉本线实例，或加 `-NoKill` 明确失败 |
| `dev2` 看不到今天的改动 | worktree 基于提交 `c0b1c21` | 按 §4 提交后 merge 或打补丁 |
| 两边同时 `git commit` 冲突 | 分支独立，提交不冲突；冲突只发生在 merge | 按文件分工，冲突在合并时处理 |
| 工作区列表里多了目录 | 转发打开会写入 `~/.chatacp/coax-workspaces.json` | 左栏移除工作区即可 |

## 8. 本轮验证

- `git worktree add D:\SDK\COAX-dev2 -b dev2 main`：373 个文件 checkout，`git status` 干净。
- `D:\SDK\COAX-dev2\build.ps1 -Dev -Fast`：Build succeeded，0 Error / 1 Warning（`MainWindow.axaml.cs:1618` CS8602，主线同样存在），耗时 27.2 s；首次构建自动补齐 ConPTY（v1.25.260930003）。
- 产物分离：`dev2` 的 `desktop\Coax.Desktop\bin\Release\net10.0\Coax.Desktop.exe` 16:32:12，主线 `artifacts\win-x64\Coax.Desktop.exe` 保持 16:31:31 未变；构建日志没有 `STOPPED` / `UNLOCKED` 行，未结束任何实例。
- 未验证：两条线同时各跑一个独立实例的长时间并发（本轮只验证目录、构建与停进程匹配逻辑）。
