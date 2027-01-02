# COAX 桌面端：通用规则

适用范围：`desktop/Coax.Desktop`（Avalonia）及其配套 server。本文件只写长期有效的规则与验收纪律；
逐轮取证数值、批次结论与组件明细写进 `docs/design/<日期>-<主题>.md` 或提交说明。

## 1. 目标与参考源

完成度对标成熟商业桌面客户端：信息密度、层次、动效纪律、控件一致性。

| 参考 | 形态 | 位置 | 用法 |
|---|---|---|---|
| ChatACP 插件 | VS Code 扩展源码（webview UI） | `D:\SDK\ChatACP_Git` | 视觉与交互的权威依据，直接读源码 |
| Cindy | ACP 桌面客户端源码 | `D:\SDK\cindy` | 取形态与动效纪律，不照搬实现 |
| dsh 桌面版 | Electron 应用（`@deepseek-ai/dsh-desktop`） | `%LOCALAPPDATA%\Programs\DeepSeek Harness` | 运行时对照；无源码，资源在 `resources/app.asar` |
| dsh CLI | npm 包 `@deepseek-ai/dsh`（npx 安装） | npx 缓存 `%LOCALAPPDATA%\npm-cache\_npx\<hash>\node_modules\@deepseek-ai\dsh` | 读打包产物，核对 CLI/运行时行为 |
| dsh 源码 | TypeScript monorepo（`@deepseek-ai/dsh-root`，`apps/cli` + `apps/web`） | `D:\SDK\deepseek-harness`（origin `deepseek-ai/deepseek-harness`，用 `git pull` 跟进） | 读实现细节；版本可能落后于已装桌面端 |
| ZCode | ACP 客户端 | `https://github.com/zai-org/ZCode` | 本地无源码，需要时 clone |

- dsh 的目录由 `npx @deepseek-ai/dsh` 的安装位置决定：`_npx` 下的 hash 目录随版本变化，
  找不到时在 `%LOCALAPPDATA%\npm-cache\_npx` 里按 `node_modules\@deepseek-ai\dsh` 重新定位。
- 参考只取设计意图与形态；对标截图先确认缩放比再折算 CSS px。
- 任何量测结论都要写明来源（截图 / 布局树 / 像素采样）与口径；作废的旧数值直接替换，不留并列口径。

## 2. 视觉与主题

- 颜色、圆角、间距、字号、时长一律走主题资源（`Services/CoaxPalette.cs` + `Themes/CoaxControls.axaml`），
  控件内不写硬编码色值。
- 半透明色在落点底色上合成，避免「按页面底色预混」的实色，否则在更亮或更暗的表面上偏移。
- 颜色差异以像素采样判定；截图只用于形状与布局。
- 排版跟 VS Code 侧栏惯例：13px 正文、antialiased；小字压在暗底时要保证对比度。

## 3. 交互与动效纪律

- 入场用减速曲线，状态切换用统一缓动；同一语义只保留一个时长档。
- 只过渡实际变化的属性，禁止 `transition-all`。
- 图标钮无常驻描边，hover 才浮底；键盘与鼠标的高亮表现一致。
- 弹层族统一圆角、内边距、行高与入场缩放，缩放幅度随容器尺度收敛。
- 状态色与角色色走统一资源，不逐处新增色值。

## 4. Avalonia 落地

- 改控件模板前先实测目标元素的类型、模板与几何（布局树 / 样式旁证 / UIA），再写选择器。
- 选择器不命中是静默失效：改完必须回读产物里的实际属性值。
- 优先复用既有控件与样式基元；新增基元要能被多处复用。
- 模板部件塌陷（`IsVisible=false`）会改变占位，替换前先确认布局影响。

## 5. 验证纪律

- 整个项目不写任何单元测试；验收只以真实宿主 / 真实运行证据为准，构建通过不算验收。
- 零额度取证走 `run.ps1 -Shot` 的 mock 运行，留存截图 + 布局树 / 样式旁证，用改动前后同位置对照。
- 无头取证触发不了的交互态，只声明「样式已编译进产物」，不声明「效果已目视确认」。
- 数据链路逐段核对：数据到达 → 视图模型 → 渲染 → 环境不压制 → 可见。
- 结论要有本轮工具输出（读文件 / 搜索 / 命令 / 截图）支撑；没验证的写「未验证」。

### 5.1 验证预算（探针反馈环）

- 统一入口 `pwsh -File scripts/agent/probe.ps1 shot <场景>`：默认快探针档位（`COAX_PROBE_FAST=1`，
  跳过截图 / 布局树 / 样式转储，采样与断言照跑），退出码 0 全绿 / 1 有红 / 2 探针没跑完。
  快档产物不作为验收证据；验收仍跑一次 `-Full` 全量取证。
- 探针走影子产物 `artifacts\probe\bin`，不与正在运行的 `Coax.Desktop` 争 bin 的句柄；
  需要人工跑真实窗口时照旧用 `-Dev` 产物。
- 每个假设最多 3 次整应用探针；相关微调合并为一次；全量取证只在收尾或提交前跑一次。
- 开工先写 5 行契约：目标、非目标、验收证据、允许放宽项、时间盒；超出预算先报再继续。
- 查文件优先 grep 定位后一次读取，不逐文件用 shell 读。

## 6. 桌面 GUI 自动化（lowlevel-computer-use）

需要模拟打开或鼠标操作 Coax 时，必须用 `lowlevel-computer-use` 的 `lowlevel-computer-use-cheap.exe`（或同名 MCP 工具），
并且必须不弹新窗口、不抢鼠标。

- 打开：`create_headless_desktop` → `launch_on_headless_desktop`，进程落在隐藏桌面（mock 加 `--mock`，取证加 `--shot`）。
  不在可见桌面直接启动，不调 `show_headless_desktop` / `show_window`。
- 点击：`mouse_click {hwnd, x, y}`，`hwnd` 每次从 `list_headless_windows` 重取，`x/y` 是客户区坐标。
  坐标取自应用自身的布局树（`--shot` 产物的 `*.tree.txt`），优先用左上锚定、不随窗口尺寸变化的位置。
- 文本：`win_set_control_text` / `win_send_keys`；不走前台键盘输入。
- 禁止：`mouse_move`、前台 `mouse_click`、`press_keys`、`window_action(focus)`、`confirm_focus_disruption`。
- 验证：操作前后各 `screenshot {hwnd}` 做像素比对（`rendered_ok:true` 才算有效画面），并用 `get_active_window`
  确认前台句柄没有变成目标窗口。
- 清理：`kill_process` 结束本次启动的 pid → `close_headless_desktop`，删除临时截图与脚本。
- 已知限制：隐藏桌面上的窗口不能用 `resize_window` / `move_window` 调整（句柄在调用方桌面解析不到），
  UIA 也取不到元素；尺寸以应用默认值为准。

## 7. 构建与运行

- 唯一入口是仓库根的 `build.ps1` 与 `run.ps1`；参数、默认产物与退出码以脚本头注释为准，本文件不复制。
- AOT 校验用 `desktop\build-aot-stage.ps1` 发到 `artifacts\<Runtime>-aot-stage`；`desktop\run-aot.ps1 -Live`
  只把该目录复制到启动目录，stage 不存在、过期或比启动目录旧时才重编。
- 开发迭代用 `build.ps1 -Dev -Fast`；零额度调试用 `run.ps1`（默认 mock），实发用 `-Live`。
- 本地迭代默认验证止于 `build.ps1 -Dev -Fast`；`probe.ps1` 与 `Coax.Spike` 默认都不跑，只在做验收证据或改动落在其覆盖点时显式运行。
- `Coax.Spike` 的显式运行范围限在它已覆盖的契约点（折叠 `fold`、回合/内存 `pressure`、`vm`、会话档案 `transcript`）。
  全量 22 个场景只在推送远端前执行一次，耗时约 615 s，其中 `r2` 单项约 527 s（86 %），覆盖回合归属、
  队列背压/溢出、调度门闩与 cron 提醒；CI 的 `aot-gate` 在每次合并时仍跑全量。
- 产物被运行中的实例占用时，用脚本自带的处理开关，不手工删 `bin` / `obj`。

## 8. 记录与提交

- 每轮的取证数值、A/B 结论、作废的量测写进 `docs/design/` 或提交说明。
- 本文件只增删通用规则，不追加轮次日志、批次名、单次像素值或版本号。
- 提交前扫一遍 diff 里的临时调试开关、噪声日志、写死参数，逐项交用户确认去留。

## 9. Git 历史（只允许线性）

- 合入其他分支一律 rebase，禁止 `git merge`（含 `--no-ff`）；主线的 first-parent 链不得出现 merge 提交。
  提交或推送前用 `git log --oneline --graph` 确认无分叉。
- `dev2` 等并行工作树先在自身分支 rebase 到主线，再由主线接收；合入后执行
  `git -C D:\SDK\COAX-dev2 merge --ff-only main`，让两边停在同一线性基线。
- 已推送的 merge 提交需要消除时：先建 `backup/pre-linear-<日期>` 并推到 origin，
  再 `git rebase` 重写，最后用 `git push --force-with-lease` 覆盖 `origin/main`。

## 10. Master-Worker worktree 资源共享

- 启用或重建 Master-Worker 工作区前，Master 必须分析主工作区中**未被 Git 跟踪、非编译中间文件（`obj/`、`bin/` 等）、非最终输出产物（`artifacts/` 等）**的目录，把可共享的目录尽量写入 `<workspace>/.vscode/.wci/worktree-links.json` 的 `directories`；只有确实没有可共享目录时才写空数组。
- 目录联接按整目录共享：包含 Git 跟踪文件的目录与单个文件（如 `mock-notes.md`）不能写入；`.vscode`、`.git` 等内部目录禁止写入。
- 每次新建 / 原地替换 Worker 会话，以及复用既有 Worker 槽位（历史重开 / `worker_send` 恢复）时，`WorktreeLinks.EnsureWorkerSlot` / `RefreshExistingWorkerSlot` 会按配置同步 worktree 同路径为指向主工作区同路径的目录联接：目标缺失则创建；已是正确联接则保持不动；指向其他位置的联接更新目标；普通目录、文件或其他非联接项只删除 worktree 侧该目标本身（普通目录连同其中内容）并直接替换为联接，不再返回 `WORKTREE_LINKS_CONFLICT`。主工作区源目录、worktree 未配置目录与上级未受管理链接不被触碰；既有 Worker 复用刷新遇配置缺失 / 非法或 SSH 远端时跳过，新建 / 原地替换仍按原失败语义拒绝且不泄漏槽位。
