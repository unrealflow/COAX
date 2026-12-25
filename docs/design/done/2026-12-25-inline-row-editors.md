# TODO / 自动化 / 通知渠道：编辑与新建都走条目下方展开（2026-12-25）

## 1. 目标

用户要求（原话）：

1. 「TODO、Automation、Notification等这些点击Edit改为在条目下方展开，不再开右侧边栏，需要有展开收起动画」。
2. 「三页的「新建」还是改为直接新增并切换到一个带有默认配置(无动作)的条目，直接进入Edit状态，不弹窗了」。

结论：三条列表页的 `Edit` 在被点条目的卡片正下方就地展开表单；`New` 直接落一条默认条目并把它滚进视口、立刻进入同一套行内编辑。右侧的「新建 / 编辑」抽屉整体删除（`DrawerOpen` / `DrawerTitle` / `CloseDrawerCommand` 与 markup 一并移除）。

## 2. 落点

| 文件 | 作用 |
|---|---|
| `Controls/CollapsiblePanel.cs`（新增） | 行内编辑宿主：`ContentContext` 注入页面 VM，首次展开才按 `DeferredTemplate` 构建子树；按内容自然高度做 `Height` + `Opacity` 过渡（`SplineEasing(0.16,1,0.3,1)`，160 ms）；收起结束后移出可视树，折叠态不占布局、不进 Tab；`MotionPolicy.Enabled=false` 时直接落终态 |
| `Views/TodoEditorFields.axaml` / `AutomationEditorFields.axaml` / `NotificationEditorFields.axaml`（新增） | 三张表单的字段 markup，只服务行内编辑器 |
| `Views/TodoPageView.axaml` / `AutomationPageView.axaml` / `NotificationChannelsPageView.axaml` | 每行卡片下方挂 `CollapsiblePanel`；删除新建 / 编辑抽屉；Automation 与 Notification 的列表区去掉抽屉列与右侧 16 间距（TODO 页的「粘贴导入」「自动驾驶设置」抽屉仍在，未改） |
| `ViewModels/Todo/TodoRowViewModel.cs` / `Todo/TodoPageViewModel.cs` / `AutomationPageViewModel.cs` / `Notifications/NotificationChannelsPageViewModel.cs` | 行 VM 只有 `IsEditing` 可写位；草稿字段、Save / Cancel、行内错误在页面 VM；`New` 直接落默认条目后按 id 找回新行并进入编辑；`RestoreEditingRow` 在列表重建后把编辑态挪到新行，输入不丢 |
| `Views/MainWindow.LayoutPersistence.cs` | Esc 分层改为「先收行内编辑器 → 再收 TODO 的导入 / 设置抽屉 → 再关整页」 |
| `Views/MainWindow.Evidence.cs` | 自动化页 QA 探针改走行内编辑（`HasInlineEdit` / `CancelEditCommand`），Esc 断言同步 |
| `Services/Notifications/FeishuChannelStore.cs` | 顺手修根因：命中已有渠道时就地改完还把同一 `JsonNode` 赋回数组，抛「The node already has a parent」，行内 Save 必失败 |

默认条目（「无动作」口径）：

| 页 | 新建结果 |
|---|---|
| TODO | 空标题 / 空正文的 Pending 条目（列表显示 `(Untitled TODO)`），order = 当前最大 + 1 |
| Automation | `New automation task`（重名递增 2、3…），每天 09:00、Prompt / Script 无脚本无目标、**停用**（Paused），不会自行触发 |
| Notifications | `new-channel`（重名递增 `-2`、`-3`…），**停用**、无 endpoint；保存前必须补 webhook 或 chatId |

## 3. 关键实现约束（踩坑记录）

1. `DataTemplate.Build(param)` 不写 `DataContext`（正常由宿主继承）。`$parent[UserControl]` 又在挂树前求值，行内模板里用它取页面 VM 会全部落空（`Ancestor not found`）。现在由 `CollapsiblePanel.ContentContext` 显式注入，内容模板只写普通绑定。
2. 行刷新时 `IsEditing=true` 先于 `ContentContext` 绑定到达（`RestoreEditingRow` 在行进 ItemsControl 前就置位）。此时按行 VM 构建会让表单静默失效（字段占位、命令为空）。`Realize()` 在 `ContentContext` 为空时不构建、不展开，等绑定到达后补一次。
3. 新建条目时 `IsEditing` 先于行挂树置位：`ExpandAsync` 在「未挂树」或「量不出自然高度（宽度还是 0）」时不再直接落终态，按 `DispatcherPriority.Loaded` 重试最多 3 次——否则表现为无动画展开、且不滚动，编辑区留在视口外。
4. 展开后 `Height` 交还 `NaN`；滚动目标取整行，并在 `Loaded` / `Background` 各滚一次、再挂一次 `LayoutUpdated` 兜底（新建行在末尾时 ScrollViewer 的 Extent 要多一拍才包含新高度，`BringIntoView` 会被旧上限夹住）。
5. 新建后把筛选归零（TODO：全部工作区 / 全部状态；Automation：All + 清空搜索），否则新条目（Pending / Paused）会被当前筛选藏掉，编辑区无处可展开。

## 4. 验收（隔离 mock 实例，1440×900，隐藏桌面截图）

- TODO 长列表（6 条夹具）点 `New TODO`：新增 `(Untitled TODO)` 条目，列表滚到该行顶部，卡片下方展开「Edit TODO」，字段为占位（空草稿）；`✕` / `Cancel` 收起。中段行点 `Edit` 同样展开并滚到视口顶部，取值预填。
- Automation 页点 `New Task`：新增 `New automation task`（Paused，`Daily 09:00`），卡片下方展开「Edit Automation Task」，Task name / Trigger / Schedule 预填、Enable 未勾选；`✕` 收起。
- Notifications 页点 `New Channel`：新增 `new-channel`（Disabled、`No endpoint configured`），卡片下方展开「Edit Channel」，Channel name = `new-channel`、Enable 未勾选；`Cancel` 收起。已存在的 `qa` 渠道保存重写 `coax-channels.jsonc`（246 B → 431 B，两条渠道都在）。
- 动画：临时把 `CollapsiblePanel.Motion` 改到 20 s 连拍（截图 CLI 单次约 2 s，160 ms 抓不到中间帧），得到半高、被裁切、半透明的中间帧，随后高度继续增长；收起同样抓到中间帧。取证后恢复 160 ms 重编译并复测展开 / 收起。
- `build.ps1 -Dev -Fast`：0 warning / 0 error。

## 5. 未验收 / 风险

- TODO 行内 `Save` 在宿主里只验证了同源命令（`✕` / `Cancel`），按钮位于滚动区下方未点到；写盘路径 `TodoStore.UpdateTodo` 本轮未改。
- TODO 新建后若直接 `Cancel`，默认空条目会留在队列里（`New` 已写盘）；Automation / Notification 的默认条目同样是停用状态，删除仍需手工。
- 动效关闭（Windows「显示动画」关）时的分支未在宿主切换验证。
- TODO 页的「粘贴导入」「自动驾驶设置」仍用右侧抽屉，未纳入本次「新建」改造。
- 探针（`MainWindow.Evidence.cs` 自动化页 QA）按新 API 改写后未单独跑 `--shot` 场景，只随 `build.ps1 -Dev -Fast` 编译通过。
