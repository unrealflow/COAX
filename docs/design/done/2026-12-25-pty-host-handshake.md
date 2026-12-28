# 独立 PTY 宿主客户端 Ping 恒失败：控制应答缺终止行（2026-12-25）

## 1. 结论

- 现象：`PtyHostClient.Shared.EnsureStarted()` 恒返回 `False`（约 8.65 s 超时），每次 attach 都退回进程内宿主
  （`HostDiagnostics` 为 `local pid=…`），新建终端首屏固定约 8 s。
- 根因：宿主的控制应答没写 `"."` 终止行，客户端却按终止行判应答完整。
  `PING` / `KILL` / `KILLALL` / `TAIL` 都只写一行内容就关流（只有 `LIST` 写 `PtyFrame.End`），
  而 `PtyHostClient.ReadControlReply` 一直读到 `"."` 为止；对端关流后下一次读拿到 EOF、`StringBuilder` 为空，
  于是返回 `null`。`Ping()` 判 `null` 为失败 → `EnsureStarted` 拉子进程后仍轮询到超时 → 回退进程内宿主。
  同一条 bug 也让 `Kill` / `KillAll` / `Tail` 恒返回空（`Parked` 走 `LIST` 所以看起来正常）。
- 引入点：B3-2（T-05，2026-12-19）把 `Control` 改成「读满终止行 + 超时 / 超长有界」。改造前客户端只读一行，
  单行应答正好够用；改成等终止行后，只有 `LIST` 的应答能读完。2026-12-19 12:18 的
  `artifacts/probe/check-terminal/52-terminal-pages.probe.txt` 仍是 `remote pid=…`，此后的读数全是 `local`。

## 2. 取证

### 2.1 客户端与宿主都能跑，只是彼此不认

- 探针（`COAX_PROBE_NEW_TERMINAL=1`，改造前的 `artifacts/probe/diag-ptyhost*/` 三次运行）：
  `[NT0c] hostEnsure=False ms=8660/8724/8728 faults=0`。`faults=0` 说明读路径没超时、没超长：
  失败既不是超时也不是超限。
- 外部旁证：探针运行期间，另一个进程对**应用自己拉起的那个管道**（`\\.\pipe\coax-pty-Administrator-<hex>`）
  连续发 `PING`，从 t=10.38 s 到 t=52.88 s 全部 `connect=ok reply=[OK]`；进程表里宿主子进程
  （`--pty-host --pipe coax-pty-Administrator-…`，父进程是窗口）一直存活。宿主与管道都是好的。
- 临时诊断（`COAX_PTY_DIAG`，排查后已删）两侧同一毫秒的时间戳把链路钉死：

  ```
  host accept instance coax-pty-Administrator-43953DC113C9
  host accepted
  host serve first=[PING]
  host serve control done
  control req=PING reply=[<null>]
  ```

  宿主收到 `PING`、写完应答、正常结束；客户端同一刻拿到 `null`。即客户端把「`OK` 之后紧跟断流」判成了失败。

### 2.2 修复后同口径读数

同一份探针（mock，`--shot-exit`，`artifacts/probe/ptyhost-after`、`ptyhost-after2` 两次）：

| 读数 | 修复前 | 修复后 |
|---|---|---|
| `[NT0c] hostEnsure` | `False` / `ms≈8660` | `True` / `ms=815`、`814` |
| `HostDiagnostics` | `local pid=…` | `remote pid=…`（暖机 + 三轮 + 分段共 5 处全为 remote） |
| 首屏 `firstOutputMs` | `[8086, 8175, 8190]` | `[643, 728, 711]`、`[751, 738, 724]` |
| 分段 `startSessionMs` | `8100.6` | `10.8`、`9.9` |
| 探针整轮 `elapsedMs` | `57885` / `58396` | `11109` |

## 3. 改动

- `Services/PtyHostServer.cs`：`ServeControl` 在 `switch` 之后统一写 `PtyFrame.End`（`LIST` 的分支内重复的终止行删掉）；
  `KILLALL` 的自退出 `_runCts.Cancel()` 移到终止行之后，先让客户端拿到完整应答再收宿主。
- `Services/PtyHostClient.cs`：`ReadLineBounded` 新增 `out bool eof` 重载区分「断流」与「超时 / 超长」；
  `ReadControlReply` 在**断流且已读到内容**时按完整应答返回（与旧构建宿主混跑时不至于再判成失败），
  超时 / 超长仍返回 `null` 并记 `HostFaultsForTest`（T-05 语义不变）。
- `Coax.Desktop.Tests/PtyClientRobustnessTests.cs`：新增 3 例——应答在 `"."` 处停下（后续字节不读）、
  以断流结束的单行应答按完整返回且不记故障、空流返回 `null`。

## 4. 验证

- `dotnet test --filter "FullyQualifiedName~PtyClientRobustnessTests"`：11/11 通过。
- `dotnet test --filter "FullyQualifiedName~Terminal|FullyQualifiedName~Workbench|FullyQualifiedName~LocalEndpoint"`：124/124 通过。
- `build.ps1 -Dev -Fast -OutDir artifacts\probe\bin -Probe`：0 warning / 0 error。
- 探针两次（上面 §2.2）：`editable` / `frame-stall` / `first-output` 绿；`err.txt` 0 字节；
  退出后没有残留 `--pty-host` 进程（`KILLALL` 也随终止行一起修好了）。

## 5. 未解决 / 移交

- `newterm.assert.ui-thread-block` 现在是红：两次修复后读数 `medianMs=21.4 / maxMs=30.7` 与
  `medianMs=23.6 / maxMs=24.5`（阈值中位 ≤16、上限 50）。这段是点「+」后 `TerminalPanel` + XTerm 控件实体化的
  一次性成本（另立事项已按 35–55 ms 记录），与宿主握手无关；宿主改造前同一条断言也出现过 `medianMs=22.4`。
  下一步要么预热 / 复用面板，要么按真实分布重定阈值。已登记为 `BACKLOG.md` §2.23（本次只记事，未改代码）。
- 旧构建宿主与新客户端、以及新宿主与旧客户端的混跑只做了「客户端容忍断流」一侧的保护；
  长期驻留的宿主在升级窗口期仍可能按旧协议应答，行为是「可读但依赖断流」。
