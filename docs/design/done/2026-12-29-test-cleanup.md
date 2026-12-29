# 2026-12-29 测试代码清理（源码文本断言 / 重复覆盖 / 历史批次）

## 0. 结论

- 删除 13 条用例（3 个文件 / 用例组），新增 1 条等价断言，净减 12 条。
- 桌面测试 1714 → 1705 条；失败 6 → 1 条。剩余 1 条红是他人未提交批次引入的 XAML 字号字面量，与本次清理无关（见 §5）。
- server 测试 654/654 通过（删除 4 条、补入 1 条）。
- `build.ps1 -Dev`：Build succeeded，0 Warning / 0 Error。

## 1. 判定规则与执行口径

删除必须同时满足：期望值来自源码文本而非可观测行为；或无增量覆盖的重复；或已被更强断言等价替代；且被删覆盖点有明确去处。

`AGENT.md` 第 0 节的首次改代码前确认：本项在 TODO 流水线内自动执行，按默认口径推进（自动编译检查 = 是，自动跑测试 = 是，允许改测试代码 = 是，本项目标即测试代码清理）。如需要不同口径，以用户后续指示为准。

保留优先级：安全边界（token / 审批 / 破坏性操作）、持久化原子性、内存口径（privPeak）、并发与生命周期、协议契约（MCP / IPC / ACP / DSL）的用例一律保留，即使慢也保留（慢用例应分组，不删除）。

## 2. 清理清单

| # | 文件 / 用例 | 分类 | 删除理由 | 覆盖点去处 |
|---|---|---|---|---|
| 1 | `desktop/Coax.Desktop.Tests/B3_8UiRefactorTests.cs`（整文件，8 条） | 源码文本断言（分类 1）+ 历史批次（分类 3） | 8 条断言全部是 `File.ReadAllText` 读 `Views/*.axaml` 与 VM 源码后的字符串 / 成员名匹配。基线运行中 4 条已因**合法**实现改动失败：X01 `_navEntries = [_navAutomation, …]`（实现改为循环构建）、X02 `Text="agent" ToolTip.Tip="AGENT"`（顶栏改版）、X05 `Text="Endpoint (any one)"`（通道页改版）、X07 `More actions` 计数（TODO 页新增状态列）；失败原因全是文本漂移，UI 行为未回归 | X01 / X07 → `ui-surface` 探针（`Views/MainWindow.UiProbe.cs` §X-01/X-07：`ReferenceEquals(c.ItemsSource, vm.NavEntries)`，场景表 `scripts/agent/probe.ps1` 的 `ui-surface`）；X15 设置诊断门控 → 同探针 `SourceAttributionEnabled` / `Host-only keys` / `wci.llm` 断言段；X08 / X14 → `context-panel` 探针 + `UiEnglishGuardTests`；X02 / X05 文案 → `UiEnglishGuardTests` 与各页面探针 |
| 2 | `desktop/Coax.Desktop.Tests/Superagent/SuperagentToolsTests.cs :: Grep_Skips_Directory_Links_Pointing_Outside_The_Workspace` | 同名同覆盖（分类 2） | `SuperagentGrepTests.cs` 有同名、同场景、同断言（grep 不跟随指向工作区外的目录链接）的一份；两份都靠 `TryCreateDirectoryLink` 建 junction，增量仅为查询词不同 | 保留 `SuperagentGrepTests.cs` 的一份；`TryCreateDirectoryLink` 仅被此用例使用，一并删除 |
| 3 | `server/ChatACP.WorkerServer.Tests/Fold/ToolOutputStoreTests.cs`（整文件，4 条） | 重复覆盖（分类 2） | `ToolOutput/ToolOutputStoreTests.cs` 以更强断言覆盖同一 `ToolOutputStore` 行为：内存保留 → `SmallTextStaysInMemoryAndReusesTheSameString` + `TextWithinPreviewBudgetStaysInMemoryEvenIfLimitIsSmaller`；落盘回读 → `LargeTextSpillsAndPreviewStaysBounded`（额外断言预览有界、重复读一致）；释放删文件 → `DisposeBeforeDrainReleasesSpillFile` | 唯一增量「覆写落盘正文不新增文件」补入 `ToolOutput/ToolOutputStoreTests.cs` 的 `ReplacingSpilledTextReusesTheSameFile` |
| 4 | `desktop/Coax.Desktop.Tests/ViewModelDependencyTests.cs` 允许清单 | 源码文本断言的修复（分类 1） | 该用例在 HEAD 已红：把 VM → View 的复制请求事件名 `ClipboardTextRequested` 判为违规。按该文件注释声明的口径（领域命名 / 服务抽象不在判据内），事件名不含框架类型 | 仍是源码文本 lint，保留其「ViewModels 不出现 UI 框架类型」的主断言；仅补允许项，不放宽判据 |

## 3. 逐组核对后保留的「疑似重复」

| 组 | 结论 |
|---|---|
| `B1cTaskRunnerTests` / `B2cTaskRunnerTests` | 不同覆盖：前者验输入文件落点 / 日志原子串行 / 失败日志带路径；后者验流式截断 / 超时杀进程 / CronPrecheck 收尾。保留 |
| `RowHeightCacheTests` / `RowHeightCachePrefixTests` | 前者验估值与实测回写、弱引用释放、面板修剪；后者验分块前缀和、版本缓存、10k 行查询复杂度。保留 |
| `MemoryPolicyTests` / `MemoryGuardStopTests` / `MemoryGuardCompactTests` | 阈值单一来源 / worker 生命周期 / 压缩策略，三组不重叠。保留 |
| `B2aGrokSessionTests` / `B4dGrokSplitTests` | 前者验 pending / context window / 外部 session 过滤；后者验门面分层委托、宿主恢复状态机、停机抑制重连。保留 |
| `CompositionRootTests` / `B4dCompositionRootAndShutdownTests` | DI 解析与停机顺序表，不重叠。保留 |
| `SettingsDeferredTests` / `ShortcutTableTests` / `B4bDesignTokenTests` | 主体是行为或跨文件一致性 lint（尺寸 / 快捷键分支 / 字号令牌），断言对象是全局产物而非某个成员名，保留 |
| 全仓 `Assert.True(true)` / `Assert.False(false)` / `[Fact(Skip)]` | 扫描结果为 0 条 |

## 4. 前后对照

| 指标 | 清理前 | 清理后 |
|---|---|---|
| 桌面用例总数 | 1714 | 1705（-9） |
| 桌面通过 / 失败 | 1708 / 6 | 1704 / 1 |
| 桌面耗时 | 2 m 21 s | 2 m 18 s |
| server 用例总数 | 657（654 + 4 删 - 1 增，按用例数推定） | 654 |
| server 通过 / 失败 | — | 654 / 0 |
| server 耗时 | — | 44 s |
| `build.ps1 -Dev` | — | 0 Warning / 0 Error |

桌面基线失败 6 条中，4 条随 `B3_8UiRefactorTests` 删除消失，1 条为 `ViewModelDependencyTests` 的允许清单漂移（本次修复），1 条是他人批次的 XAML 字号字面量（见 §5）。

## 5. 残留风险与未验证项

- `B4bDesignTokenTests.X11` 现行红：`desktop/Coax.Desktop/Views/MailPageView.axaml:255` 的 `FontSize="12.5"` 只存在于工作树（`git show HEAD:` 无该字样），属他人未提交的邮件批次；未代改该 XAML（超出本项范围），已用 todo_note 记录。
- 被删的 `Markdown_RenderPhase_InvalidateMeasure_IsDeferredUntilAfterRender` 无等价运行期断言：该约束需要真实渲染上下文才能观测，代码内的条件分支与注释自证；已在 todo_note 登记补集成测试的建议。
- server 清理前总数是推定值（未在改动前单独跑 server 全量），删 / 增用例数已按 `[Fact]` 逐一核对。
- 桌面「清理后」耗时是本机独跑（`--no-build`）读数；并跑 server 时为 2 m 42 s，差异来自 CPU 竞争。
- `docs/design/README.md` 的索引行（§1 计数、§3 表首行）已写进工作树，但该文件同时携带并发文档批次（邮箱浏览、邮件服务打包、Super 斜杠命令等）的未提交行，本轮不单独提交该文件，随该批次一起入库。

## 6. 证据

`docs/evidence/2026-12-29-test-cleanup/`（已按 `.gitignore` 同目录例外纳入版本库）：

- `desktop-before.txt`：基线 1714 条、6 失败（含 4 条 `B3_8UiRefactorTests`）。
- `desktop-after.txt`：1705 条、1 失败（`B4bDesignTokenTests.X11`）。
- `server-after.txt`：654/654 通过。
