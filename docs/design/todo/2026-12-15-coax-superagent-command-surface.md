# COAX Super agent 命令面补全（2026-12-15）

> 状态：待实现（分批补全）。主文档：`todo/2026-12-15-coax-superagent-single-session.md`。
> 用户决定的授权口径：**会话 / Automation / 工作流 / TODO / 聊天全部免费**；终端执行、文件写入、工作区增删改、
> SCM 写、设置修改需要「本轮授权」。Coax UI 类能力整体延后，先做基础闭环。

## 1. P0：本批实现（基础 Super agent）

| 命令 | 工具 | 权限 | 说明 |
|---|---|---|---|
| 列出工作区 | `list_workspaces` | 免费 | label / path / active / busy / sessionCount |
| 最近会话 | `list_recent_sessions(workspace, limit)` | 免费 | 只返回 id / title / updatedAt |
| 新建会话 | `create_session(workspace, prompt)` | 免费 | 复用 `SessionController.CreateAsync` + `SendHostAsync`；首条消息即时发送 |
| 列出 TODO | `list_todos(workspace, status, limit)` | 免费 | 只读元数据；`needs-you` 默认 |
| 发送消息 | `send_message(sessionId, text)` | 免费 | 对已存在会话追加用户消息并发送 |
| 停止回合 | `stop_turn(sessionId)` | 免费 | 等价 Chat 停止按钮 |
| 能力清单 | `coax_capabilities(domain?)` | 免费 | 注册表摘要 |
| 执行命令 | `coax_do(name, params)` | 按命令 | 本批只登记免费域命令 |
| 注册表基础设施 | `CoaxCommandRegistry` | — | 显式登记、参数校验、UI 线程、审计 |

P0 的验收闭环：识别工作区 → 建会话并发送 → 追问 / 停止 → 回答 TODO 现状。不做终端、文件写、UI 导航。

## 2. P1：免费域补全（第二批）

| 域 | 命令（全部免费） |
|---|---|
| 会话 | 切换、关闭、重命名、固定 / 取消固定、删除、恢复历史、跨工作区搜索命中 |
| Automation | 列表、新建、编辑、删除、启停、立即运行、校验、刷新 |
| 工作流 | 列表、运行、等待、停止、新建、导入、导出、重命名、移动、删除、校验 |
| TODO | 新增、编辑、删除、暂停、恢复、重试、取消、上下移动、打开页面、设置开关 |
| 聊天 | 编辑、重放、复制消息 / 工具输出、保留 / 撤销变更、打开 diff、接受 / 拒绝 hunk、清空选择 |

> 这些域没有权限卡；但仍是 UI 线程操作，执行前必须回读目标存在且属于当前工作区/会话。

## 3. P2：Coax UI 与授权域（后续）

| 域 | 命令 | 权限 |
|---|---|---|
| 工作区管理 | 添加、移除、重命名、信任当前工作区 | 需本轮授权 |
| 视图与导航 | 切侧栏、右侧栏终端 / 文件 / SCM / TODO / Inspector / Automation / Worker、设置 / 命令面板 / 历史 / Quick Open | 免费 |
| 终端 | 列标签、读输出 | 免费 |
| 终端 | 新建 / 关闭标签、输入命令执行 | 需本轮授权 |
| 文件 | 读、列目录、搜索、打开 | 免费 |
| 文件 | 新建、重命名、删除（回收站）、保存编辑 | 需本轮授权 |
| 源代码管理 | 变更列表、打开 diff | 免费 |
| 源代码管理 | 保留 / 撤销文件或 hunk、提交 | 需本轮授权 |
| 设置 | 读取当前值 | 免费 |
| 设置 | 主题、字体、动效、审批模式、AutoContinue、终端快照、Shell 集成、Agent 配置、壁纸 | 需本轮授权 |

P2 的每一条都要先确认对应 ViewModel 方法可被无副作用地调用；找不到入口的命令不登记。

## 4. 登记规则

- 每条命令一个 `CoaxCommandRegistry` 条目：`name / description / domain / params schema / requiresApproval /
  destructive / handler`。禁止反射与动态调用。
- handler 必须复用现有 ViewModel 方法或服务，不在注册表里复制业务逻辑。
- 返回值统一结构化 JSON：`{ok, data?, error?, permission?}`；异常转 `error`，不抛穿工具层。
- 破坏性命令单独标记 `destructive`，权限卡内逐条列出。
- 密钥类参数（token / key / password）在审计记录中脱敏。
- 每批新增命令必须补单测：参数校验、权限判定、目标不存在、UI 线程封送。

## 5. 为什么这样排序

- 用户当前最需要的是“让 Super agent 派发任务并跟进”，以及“问它 TODO 现状”；这只需要 P0。
- Automation / 工作流 / TODO 写操作免费但不属于首日闭环，放第二批可减少一次性改动面。
- Coax UI 操作（加工作区、开面板、终端、文件写）权限与线程约束最复杂，放最后逐条补，避免阻塞基础功能。
