# TODO 面板跨工作区聚合（2026-12-15）

## 1. 目标

TODO 面板原来只读当前工作区的 `TodoStore`。改为聚合视图：一次展示全系统所有工作区的 TODO，
每行显式标注归属工作区，并按工作区 / 状态筛选（纯前端可见性）。单工作区查询路径保持不变。

非目标：不新增副本数据源（直接读各工作区 `TodoStore.Load()`）；不改自动驾驶调度语义；
不把「新建 TODO」改成可选工作区（仍落在当前工作区）。

## 2. 数据来源

- `TodoWorkspaceSource(Path, Label, Store)`（`Services/Todo/TodoModels.cs`）是一个来源；
  `TodoStore.WorkspacePath` 暴露队列所属根。
- 窗口侧 `MainWindowViewModel.TodoWorkspaceSources()` 的行集与 `list_workspaces` 相同：
  左栏工作区清单（注册表 + 驻留 + 当前），label 同源 `WorkspaceLauncher.DisplayName`，
  每次刷新重读，改名即时生效。
- 队列实例：当前工作区 / 已驻留工作区复用 `state.TodoStore`，其余路径按需创建并缓存在
  `_todoStores`，与运行时里的调度器共享同一份 `<workspace>/.wci/todo/`。
- `TodoPageViewModel` 新增可选 `workspaces` provider 与 `currentWorkspace`；
  没有 provider（单工作区调用 / 单测）时退回本页自己的 store，控件行为不变。

## 3. 归属展示

- `TodoRowViewModel.WorkspaceLabel / WorkspacePath / WorkspaceTip / IsCurrentWorkspace`。
- 每个分区（需你处理 / 进行中 / 待做 / 已完成）的标题行都渲染 `Border.statusChip` 胶囊，
  文本是工作区 label，悬停提示是完整路径（当前工作区补「· 当前工作区」）。
- label 为空（防御分支）显示「未知」，不按目录名猜测。
- 胶囊放在标题行第 2 列右对齐（待做分区与「验收」胶囊同列），与自动化页行尾工作区胶囊的位置一致；
  卡片 Padding / Margin / 行高沿用 `Themes/PagePanels.axaml`，未改对齐。

## 4. 排序

分区顺序固定：需你处理 → 进行中 → 待做 → 已完成。分区内：

1. 工作区 label（`WorkspaceLauncher.NameComparer`）
2. 工作区路径（`OrdinalIgnoreCase`，同名工作区兜底）
3. `Order` 升序（工作区内的人工顺序）
4. `UpdatedAt` 降序
5. `Id` 升序（最终兜底，保证任何输入都不并列）

同一份磁盘状态多次刷新得到逐位相同的序列；探针 TA6 比对两次刷新的 `workspace/id` 序列。

## 5. 筛选

- 工作区：`WorkspaceFilters` =「全部工作区」/「仅当前工作区」/ 各工作区 label；
  索引回填按路径找回，工作区集合变化时保住用户选择。
- 状态：`StatusFilters` =「全部状态」/「待做（含已暂停）」/「进行中」/「需你处理」/「已完成」。
- 两者都在 `Refresh` 里对内存行集做过滤，读取始终覆盖全部工作区；互不覆盖，可叠加。
- 空态区分「本来就没有」（`IsEmpty` 且 `IsFiltered=false`）与「被筛掉」（`没有匹配的 TODO`）。

## 6. 失败与空态

- 单个工作区 `Load()` 抛错或 `LoadError` 非空：记进 `LoadErrorText`，`HasLoadError=true`，
  面板顶部红色横幅显示「部分工作区读取失败：…」+ 具体 `label：原因`，其它工作区照常渲染。
- 统计行补「N 个工作区」「N 个读取失败」。
- 全部工作区都没有条目 → `队列为空` 主操作；被筛空 → `没有匹配的 TODO` + 调整筛选提示。

## 7. 写入路径

行操作（重试 / 取消 / 删除 / 上下移）与编辑抽屉都按行的 `Source.Store` 写回归属工作区；
新建与粘贴导入仍写当前工作区。跨工作区上下移只重排该工作区内的 `Order`。

## 8. 样式共用

`ListBox.filterBox`（横向筛选条）从 `AutomationPageView` 移到 `Themes/PagePanels.axaml`，
两个页面共用；自动化页已无本地重复样式，视觉与改动前一致（截图核对）。

## 9. 验证

- `build.ps1 -Dev -Fast`：0 warning / 0 error。
- `dotnet test --filter FullyQualifiedName~TodoAggregationTests`：6/6 通过（聚合、标签、筛选叠加、
  失败可见、顺序稳定、单工作区兼容）。
- `dotnet test` 全量：599 通过 / 1 失败。失败项 `McpPolicyTests.BridgeSeparatesPrimaryAndWorkerTokens`
  与本次改动无关：`BuildMcpServers` 在 `McpBridge.HttpListening=false` 时返回空表，
  测试输出目录没有 `Coax.AcpHost.exe`，本项 diff 未触及 `McpBridge` / `McpPolicy`。
- `probe.ps1 shot todo-aggregate -Full`：7/7，`artifacts/probe-todo-aggregate/`。
  TA1 13 行 / 3 个工作区且标签与 `list_workspaces` 逐条相等；TA2 可视树里同时存在
  `COAX` 与两个临时工作区胶囊；TA3 全部 / 仅当前 / 具体工作区；TA4 工作区 × 状态叠加；
  TA5 损坏 `queue.json` 后横幅可见且 B 工作区行仍在；TA6 两次刷新序列相同。
  截图 `91-todo-aggregate.png` / `91-todo-aggregate-failure.png` + 布局树。
- `probe.ps1 shot mainpanel -Full`：15/15，自动化页截图与改动前同形（`artifacts/probe-todo-mainpanel/`）。

## 10. 限制

- 每次整表刷新按工作区数各读一次 `queue.json`；受 1 s 节流约束（脏标记路径），
  工作区数量很大时仍有 N 次小文件读盘。未做 mtime 缓存。
- 探测日（2026-12-15）仓库内另有未提交改动，本次只动 TODO 面板、共享样式、探针与本文。
- 未验证：真实模型长会话下的滚动 / 选择交互，工作区数量 >24 时的筛选条溢出（ComboBox 自带滚动）。
