# 计算机操作（Computer Use）：直接复用 dsh 桌面版（2026-12-15）

> 状态：已完成（代码 + 单测 + 真实 stdio MCP 握手证据；真机点击类验收见 §6）。

## 1. 结论先说

- **COAX 原本没有任何 Computer Use 能力**：全仓只有取证用的 `SetCursorPos` / `mouse_event` P/Invoke
  （`Views/MainWindow.Evidence.cs`、`Views/MainWindow.axaml.cs`），没有给 agent 的操作面，
  也没有截图 / 无障碍树 / 应用枚举。
- **dsh 桌面版自带完整实现**（0.3.0-rc.2）：
  - 官方模板 `dsh --profile cua-mcp` = 一个 **stdio MCP server**，对外只暴露三个工具：
    `cua_get_api_reference` / `cua_run_code` / `cua_reset`；
  - 原生助手已编译随包：`<安装根>\resources\app.asar.unpacked\dsh\node_modules\@deepseek-ai\dsh-cua-windows\native\bin\win-x64\dsh-cua-windows.exe`；
  - 桌面版还带真 CLI 入口：`resources\runtime\cli\bin\dsh.cmd` → `DeepSeek Harness.exe` 以
    `ELECTRON_RUN_AS_NODE=1` 跑 `app.asar\dsh\node_modules\@deepseek-ai\dsh-desktop-host\lib\cli.js`。
- 因此「让 COAX 用上 Computer Use」= **把这条 stdio 命令挂进 ACP 会话的 `mcpServers`**，
  不在 COAX 里再写一套输入注入 / 截图 / AX 栈（那才会变成两套工具）。

## 2. 链路

```
COAX(MainWindowViewModel)
  └─ session/new  mcpServers: [ chatacp-tools(HTTP), …, dsh-cua(stdio) ]
        └─ agent(grok / kimi / codex-acp …) 自行 spawn
              └─ "DeepSeek Harness.exe" --expose-internals <cli.js> --profile cua-mcp
                    env: ELECTRON_RUN_AS_NODE=1 DSH_HOME=… DSH_CUA_WORKSPACE=<会话 cwd> DSH_CUA_CONSENT=allow|elicit
                    └─ dsh-cua-windows.exe（安装自带，已是 Release 产物）
```

和 dsh 官方给 Codex / Claude Code 的接入方式**逐字相同**：同一个 server、同样三个工具、同样的
`DSH_CUA_CONSENT` / `DSH_CUA_WORKSPACE`（见 `packages/experimental/cua-mcp/README.md`）。

## 3. COAX 侧只加了三件事

| 事 | 落点 |
|---|---|
| 定位 dsh 桌面版 | `Services/DshComputerUse.cs`：显式设置 → 注册表卸载项 `InstallLocation` → 运行中的 `DeepSeek Harness.exe` 所在目录 → `%LOCALAPPDATA%\Programs\DeepSeek Harness` / `%ProgramFiles%\DeepSeek Harness`；**刻意不取 PATH 上的 `dsh`**（本机就是 `npx @deepseek-ai/dsh web %*` 包装器，会把 `--profile` 吃掉）。<br>校验只认 `DeepSeek Harness.exe` 与 `resources\app.asar`（asar 是**文件**，里面的 `cli.js` 只有 Electron 自己的 fs 能读，用 `File.Exists` 判它必假） |
| 幂等补齐 profile 清单 | `EnsureProfile()`：`<DSH_HOME>\profiles\cua-mcp\package.json` 缺失或坏文件时写官方内容；已有合法清单不动（用户可能自己加过 patch）。缺省 home 是 **`~/.dsh\cua-mcp`**（隔离）：dsh README 要求这个 server 不与「`compression: none` 的 profile」共享 home，隔离后也不会和桌面版的 `sessions` 抢目录 |
| 拼会话 MCP 条目 | `BuildServerEntry()` + `AppendComputerUseServer()`：只在 `role == primary` 追加 `dsh-cua`，`DSH_CUA_WORKSPACE` 绑定发起会话的工作区 |

UI：设置 →「运行开关」新增三行（计算机操作 / Computer Use 明细 / CUA 授权），命令面板新增
「开启 / 关闭计算机操作」「重新检测 Computer Use」。开关写回 `agents.json` 的
`computerUse.{enabled,dshPath,home,consent}`，切换后重启当前会话（`mcpServers` 只在建会话时下发）。

**缺省开启**（`DshComputerUse.DefaultEnabled = true`）：装好 dsh 桌面版即可用，不必先找开关；
只有用户主动关过才会写 `enabled=false` 并在之后保持关闭。没装桌面版时探测为空、`dsh-cua` 不注入，
建会话不受影响。

## 4. 为什么不是「在 COAX 里实现一套」

- dsh 的原生助手是 .NET 10 单文件 + `CuaProtocol.dll`，且已随桌面版签名发布；重写等于把
  输入注入、窗口枚举、AX 树、截图编码、坐标归一化整套重做一遍，还得自己处理权限与并发。
- dsh 侧 `cua_run_code` 就是「在保留的 Node 环境里跑 TypeScript REPL，操作 `cua` 全局对象」，
  `cua_get_api_reference` 给模型的是同一份 API 参考——两套实现会立刻产生行为分叉。
- 结论：COAX 只做**接线**，能力边界（能做什么、怎么授权）完全由 dsh 决定，升级 dsh 即升级能力。

## 5. 证据

### 5.1 真实 stdio MCP 握手（COAX 生成的正是这条命令）

```
INIT  {"name":"dsh_cua","version":"0.3.0-rc.2"}
TOOLS cua_get_api_reference,cua_run_code,cua_reset
REF   len=16712   （首行 "## cua API reference 

Windows: accessibility tree operations are available only at window level…"）
STDERR (空)
```

探针脚本：`artifacts/cua-mcp-probe.mjs`（只用 `spawn` + 单行 JSON-RPC，不依赖任何 MCP SDK）。

### 5.2 单测

`desktop/Coax.Desktop.Tests/DshComputerUseTests.cs`（12 例）：home 解析 / 隔离优先级、清单幂等写入、
坏清单自愈、条目形状（args / env）、未知 consent 兜底 `allow`、安装根反推（`cli/bin/dsh.cmd`
上溯四级）、`npx web` 包装器识别、候选根去重、`DefaultEnabled` 为真，以及一条**本机回归**
`Detect_OnThisMachine_FindsDesktopInstall`（装了就断言启动器 / home / 清单都存在）。

全量 `dotnet test`：**365 passed / 0 failed**。

### 5.3 客户端内探针

`artifacts/shots-cua-on/43-computer-use.probe.txt`（缺省开启版，120 PNG / err 0 B）：

```
enabled=True
consent=allow
status=开启（整场授权）
detail=D:\Programs\DeepSeek Harness\DeepSeek Harness.exe · home=C:\Users\Administrator\.dsh\cua-mcp · 来源=desktop
tools=cua_get_api_reference / cua_run_code / cua_reset
sessionServers=chatacp-tools,chatacp-context,chatacp-workers,dsh-cua
entry={"type":"stdio","name":"dsh-cua","command":"D:\Programs\DeepSeek Harness\DeepSeek Harness.exe",
       "args":["--expose-internals","D:\…\@deepseek-ai\dsh-desktop-host\lib\cli.js","--profile","cua-mcp"],
       "env":[{"name":"ELECTRON_RUN_AS_NODE","value":"1"},
              {"name":"DSH_HOME","value":"C:\Users\Administrator\.dsh\cua-mcp"},
              {"name":"DSH_CUA_WORKSPACE","value":"D:\SDK\COAX-dev2"},
              {"name":"DSH_CUA_CONSENT","value":"allow"}]}
```

同一个目录里的 `33-mcp-servers.probe.txt` 从**真实 `session/new` 载荷**侧复核了同一条链路：

```
session.summary=chatacp-tools,chatacp-context,chatacp-workers,local-fs,shared-kb,inline,dsh-cua (builtin+preset=7)
session.payload=chatacp-tools,chatacp-context,chatacp-workers,local-fs,shared-kb,inline,dsh-cua
session.countMatchesSummary=True
assert=OK
```

- `sessionServers` 里**有** `dsh-cua`（缺省开启后第一次进会话就下发；关闭时这里会少一项）。
- `entry` 是 COAX 真正下发的那一条。
- 用**这个隔离 home** 跑同一个握手脚本同样成功（清单由 COAX 的 `EnsureProfile` 自动创建）。

## 6. 本机落地状态

- COAX 写下的清单：`C:\Users\Administrator\.dsh\cua-mcp\profiles\cua-mcp\package.json`
  （隔离 home，不碰桌面版自己的 `profiles` / `sessions`；探索阶段临时在 `~/.dsh\profiles\cua-mcp`
  建过一份，已删除）。
- 探测命中：`D:\Programs\DeepSeek Harness\DeepSeek Harness.exe`（来源 `desktop`，经注册表卸载项
  `InstallLocation`）。
- **默认开启**：装好 dsh 桌面版即生效，不必先找开关。关掉的偏好以 `computerUse.enabled=false`
  留在 `agents.json` 里，之后照旧关闭；没装桌面版时探测为空、`dsh-cua` 不注入，会话照常建立。

## 7. 已知限制

1. **Windows provider 不代启应用**：程序只能选择已打开的窗口；且 `elicit` 模式下每条连接都要重新授权。
   真机点按类验收（让 agent 点一个按钮）需要人看着屏幕，未在自动取证里做——`cua_run_code` 会真的动鼠标。
2. **elicit 在多数 ACP agent 上不可用**：询问要客户端实现 MCP elicitation 并转发，grok / kimi / codex-acp
   都不保证转发，所以 COAX 默认 `allow`（整场授权），并在设置页写了「切到 elicit 改为每次询问」。
3. `DSH_CUA_WORKSPACE` 是必填项：条目按会话工作区生成；跨工作区切换后重建会话才换根。
4. 只给 primary 挂（worker 不该操作用户的桌面）。
5. dsh 安装目录被挪走 / 布局变化时探测会失败：设置里 `computerUse.dshPath` 可显式指定。
