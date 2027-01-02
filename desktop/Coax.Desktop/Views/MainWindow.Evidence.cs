#if COAX_PROBE
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Acp;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

public partial class MainWindow : Window
{
    private async Task CaptureEvidenceAsync()
    {
        if (Program.ShotDirectory is not { Length: > 0 } dir) return;
        // B3 会往隔离 home 写 demo 夹具；原文件先备份，取证收尾时还原，避免配置只剩夹具。
        string? agentsBackup = null;
        string? agentsBackupPath = null;
        try
        {
            // §5 帧延迟采样：Render 档每 16ms 打一次点，间隔即 UI 线程被占住的时长。
            _lastFrameStamp = Stopwatch.GetTimestamp();
            _lastFrameTick = Environment.TickCount64;
            _frameTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
                (_, _) =>
                {
                    var now = Stopwatch.GetTimestamp();
                    var gap = (now - _lastFrameStamp) * 1000.0 / Stopwatch.Frequency;
                    _lastFrameStamp = now;
                    var tickNow = Environment.TickCount64;
                    var tickGap = tickNow - _lastFrameTick;
                    _lastFrameTick = tickNow;
                    if (tickGap > 0) _frameGapsTick.Add(tickGap);
                    if (gap > 0) _frameGaps.Add(gap);
                    if (gap >= 100)
                    {
                        // 场景探针用：100 ms 以上的帧按当前子阶段归属（整场汇总只记 ≥1 s 的）。
                        _midFrameGaps.Add((gap, Program.ShotStage.Length > 0 ? Program.ShotStage : "<startup>"));
                    }
                    if (gap >= 1000)
                    {
                        _longFrameGaps.Add((DateTime.Now.ToString("HH:mm:ss.fff"), gap,
                            Program.ShotStage.Length > 0 ? Program.ShotStage : "<startup>"));
                    }
                });
            _frameTimer.Start();

            // P4 终端控件验收（设计文档 §9.3）：环境变量门控，避免影响常规截图流程。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERM_PARITY") == "1")
            {
                await RunTerminalParityProbeAsync(dir);
                return;
            }

            // 启动时间线取证（设计文档 §4.5）：按秒表在各时刻各抓一帧，核对首帧即三栏、列宽与主题不跳变。
            if (Program.ShotTimeline.Length > 0)
            {
                await RunShotTimelineAsync(dir);
                return;
            }

            // 探针内部已自同步（等回合收尾 / probe_tail），再叠 --shot-wait 只是白等。
            if (!ProbeSummary.ProbeRequested)
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, Program.ShotWaitSeconds)));
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Directory.CreateDirectory(dir);
                _vm?.NoteUi("界面取证开始：" + dir);
            });

            // 快探针档位（COAX_PROBE_FAST=1）跳过整窗图与转储：探针自带逐帧读数，验收再跑全量。
            Console.WriteLine($"PROBE-STAGE evidence.start appMs={Program.StartedAt.ElapsedMilliseconds}");
            // COAX 注入 MCP 工具条目取证：mock 的 [mock-mcp] 回合跑完后逐条截折叠 / 展开态。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_MCP_TOOLS") == "1")
            {
                try
                {
                    await RunMcpToolsProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    WriteProbe(dir, "95-mcp-tools.probe.txt",
                        [$"[MCPX].assert.probe fail {ex.GetType().Name}: {ex.Message}"]);
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            if (!ProbeSummary.Fast)
            {
                await ShotAsync(dir, "00-main");
                await DumpTreeAsync(dir, "00-main");
                await DumpStylesAsync(dir, "00-main");
                await DumpTokenColorsAsync(dir, "00-main");
            }

            // 2026-12-16：自动化目标 Super / 全部工作区（channels 落盘、10 分钟门禁、忙时入队）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_AUTOMATION_SUPER") == "1")
            {
                await RunAutomationSuperProbeAsync(dir, _vm!);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-31：Super 审批矩阵（R1–R4，真实宿主 + mock，不触网）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_PERMISSION_POLICY") == "1")
            {
                try
                {
                    await RunPermissionPolicyProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(dir, "90-permission-policy.probe.txt"),
                        "[PP0].assert.bootstrap fail " + ex.GetType().Name + ": " + ex.Message + "\n" +
                        (ex.StackTrace ?? "") + "\n");
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-17：TODO 已完成分区的删除入口（造 Done → ⋯ 删除 → 计数减一 → 分区隐藏）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TODO_DELETE") == "1")
            {
                await RunTodoDeleteProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-15：TODO 面板跨工作区聚合（归属标签 / 工作区与状态筛选 / 失败提示 / 顺序）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TODO_AGGREGATE") == "1")
            {
                await RunTodoAggregateProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-15：主面板路由（TODO / 自动化）——右栏释放列宽、互斥、返回恢复。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_MAINPANEL") == "1")
            {
                await RunMainPanelProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-09：宽栏 + 右栏关闭时会话内容列居中（会话流与输入卡同列）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_CHAT_COLUMN") == "1")
            {
                await RunChatColumnProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-12：worker 折叠同步 / Markdown 表格铺满 / JSON 卡。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_MD_CARDS") == "1")
            {
                await RunUiCardsProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-12：上下文压缩卡（真实样本会话 + todo §0 两条事件；隔离 grok-home）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_COMPACTION") == "1")
            {
                await RunCompactionProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-04：用户消息 Goal 开关四态（active / paused / done / cancelled）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_GOAL") == "1")
            {
                await RunGoalProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-11-27：会话流选区（跨块拖选的命中 / 高亮 / 复制文本）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TRANSCRIPT_SELECTION") == "1")
            {
                await RunTranscriptSelectionProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-04：折叠三态 / 选中反白 / 粘性提示头的真实宿主取证（=restart 只读启动态）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_FOLD") is { Length: > 0 })
            {
                await RunFoldProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-04：--load-session 回放收尾（末条思考按粘性态收起）。
            if (Program.LoadSessionId is { Length: > 0 })
            {
                await RunReplayProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-04：真实 OS 键盘路由（WM_KEYDOWN → OnKeyDown）与输入框让路。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_KEYS") == "1")
            {
                await RunKeysProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-11-27：源代码管理（git 变更列表 + 打开 Diff）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SOURCECONTROL") == "1")
            {
                await RunSourceControlProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-18：文件面板 Git 装饰（字母 + 着色 + 目录聚合 + 提交后自动刷新 + 新建行 U）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_FILETREE") == "1")
            {
                await RunFileTreeProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：PF2 5,000 行 diff 的首帧 / 滚动帧读数（合成 diff，走真实虚拟化面板）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_DIFF5K") == "1")
            {
                await RunDiff5kProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：D3 四态色 token 同位采样 + D5 字素簇样本截图。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_STATE_TOKENS") == "1")
            {
                await RunStateTokensProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：D4 非活动工作区冻结 / 会话流不冻结 + PF1 重面板释放。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_FREEZE") == "1")
            {
                await RunFreezeProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：D1 右栏主 / 副组分屏（拆组、终端不重建、跨重启恢复）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_PANES") == "1")
            {
                await RunPanesProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：F3 会话 / 终端 / 权限等待统一注意力收件箱（侧栏与任务栏同源）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_ATTENTION") == "1")
            {
                await RunAttentionProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：D3 / 真实壁纸两层 ImageBrush 与 cover 摆位（进程内生成 PNG，不写设置）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_WALLPAPER") == "1")
            {
                await RunWallpaperProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-12-10：A1 独立终端宿主（关页签保留进程、暖附着回放）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_PTY_PARK") == "1")
            {
                await RunPtyParkProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-11-18 r22：backlog 复核探针（布局 / 工作区 / 会话）。只跑这一拍。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_BACKLOG") == "1")
            {
                await RunBacklogProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 2026-11-18 r22：会话段（S1–S8 / E1）/ 重启恢复（S8）/ 工作区段（W1/W2/W5/W6）各一拍。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SESSIONS") == "1")
            {
                await RunSessionProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            if (Environment.GetEnvironmentVariable("COAX_PROBE_VISUAL") == "1")
            {
                await RunVisualProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            if (Environment.GetEnvironmentVariable("COAX_PROBE_A11Y") == "1")
            {
                await RunA11yProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // UI remote surface (§8): ui.tree / type / key / click / scroll / since / drag.
            if (Environment.GetEnvironmentVariable("COAX_PROBE_UI") == "1")
            {
                await RunUiProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            if (Environment.GetEnvironmentVariable("COAX_PROBE_AGENT_TERMINALS") == "1")
            {
                await RunAgentTerminalProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 终端多实例：连点 3 次 + / 关中间一条 / 落盘冷启动恢复 / 关空。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERMINAL_PAGES") == "1")
            {
                await RunTerminalPagesProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 30 分钟稳定性（R7）：持续输出 + 工作集 / 帧时间趋势。值 = 分钟数，默认 30。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERMINAL_SOAK") is { Length: > 0 })
            {
                await RunTerminalSoakProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // Ctrl+C 投递实验：ConPTY 下 0x03 偶发不生效，按按下时刻分档复跑并记录补发是否生效。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_CTRLC") == "1")
            {
                await RunCtrlCProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 终端滚动条与全屏 TUI：新建页签量滚动区几何；再起真实 grok TUI 看备用屏绘制。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERM_TUI") == "1")
            {
                await RunTermTuiProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 键盘链路：焦点是否落在 TerminalKeySink、TextInput/KeyDown 能否经 sink 进 ConPTY 并回显。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_INPUT") == "1")
            {
                await RunInputPathProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 右侧面板新建终端：点「+」的主线程阻塞、首屏与可输入耗时、新建窗口内的帧停顿。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_NEW_TERMINAL") == "1")
            {
                await RunNewTerminalProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 终端 §1.1 指标：真实 PTY 键入回显 / 持续输出帧 / Ctrl+C / resize / 4 页签 / 搜索 / 内存 / 空闲 CPU。
            // 同一份探针文件也编译进改动前的工作树，两棵树跑同一段脚本得到前后对照。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TERMINAL_METRICS") == "1")
            {
                await RunTerminalMetricsProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 打开文件耗时：legacy（旧顺序）与 new（合并落位 / 快路径）同夹具对照。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_FILEOPEN") == "1")
            {
                try
                {
                    await RunFileOpenProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    // 探针异常不能悄悄掉进常规取证流程：落盘原因再退出。
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "53-file-open.probe.txt"),
                        "[FO-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // grok 原生 ask_user_question：两种 wire 形态 → 提问卡作答 → accepted 回包。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_ASK_USER") == "1")
            {
                await RunAskUserProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // Diff 覆盖层「Open in Files」：写文件卡片 / 源代码管理两条入口 → 右栏 Files 页签。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_DIFF_FILES") == "1")
            {
                await RunDiffFilesProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 中缝拖动 200 帧：每帧时延 + 手势里被触发的整表刷新 / 落盘 / 缩放边同步计数。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_DRAG") == "1")
            {
                try
                {
                    await RunDragProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "54-drag.probe.txt"),
                        "[DR-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 输入框内联斜杠命令：只看当前会话 agent 命令，不唤起 COAX 全局命令面板。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SLASH") == "1")
            {
                try
                {
                    await RunSlashPaletteProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "55e-slash-palette.probe.txt"),
                        "[SP-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // composer 键位：Enter 发送 / Shift+Enter 换行 / IME 组字不发送 / 空文本安全退出。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_COMPOSER") == "1")
            {
                try
                {
                    await RunComposerKeyProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "55-composer-keys.probe.txt"),
                        "[CK-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 上下文统计：同一份 ChatACP 夹具直接喂窗口 VM，核对环值 / 分母 / 实时门控。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_CTX") == "1")
            {
                try
                {
                    await RunContextStatsProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "56-context.probe.txt"),
                        "[CTX-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 上下文窗口分母：agent 上报的 _x.ai/session/info 是否真的被采信（模型元数据 → 会话上报）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_CTXWINDOW") == "1")
            {
                try
                {
                    await RunContextWindowProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "58-context-window.probe.txt"),
                        "[CW-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 输入栏上下文用量 hover 面板：开合、字段、窄窗夹取、Super 会话。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_CTXPANEL") == "1")
            {
                try
                {
                    await RunContextPanelProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "59-context-panel.probe.txt"),
                        "[CP-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }
            // 按钮白框：逐按钮强制 hover / pressed / focus 三种伪类，量整窗与控件外环的纯白像素。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_BUTTONS") == "1")
            {
                try
                {
                    await RunButtonsProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => File.WriteAllText(
                        Path.Combine(dir, "57-buttons.probe.txt"),
                        "[BT-ERR] " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace));
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }            if (Environment.GetEnvironmentVariable("COAX_PROBE_REGISTRY") == "1")
            {
                await RunRegistryProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            if (Environment.GetEnvironmentVariable("COAX_PROBE_WORKSPACES") == "1")
            {
                await RunWorkspaceProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 多工作区 / 多 Session 切换探针（MainWindow.SessionSwitchProbe.cs）：
            // 给了 --shot 目录时由这里分发，探针文件自己的静态构造会跳过，避免两条路径并发。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SESSIONSWITCH") == "1")
            {
                try
                {
                    await RunSessionSwitchProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    WriteSessionSwitchReport(dir,
                        "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                        (ex.StackTrace ?? "") + "\n");
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // §3.3.1 绑定 TODO 的派发（MainWindow.TodoBoundProbe.cs）：认领 / 绑定 / 互斥 / 提交 / 回合结束回收。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_TODO_BOUND") == "1")
            {
                try
                {
                    await RunTodoBoundProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    WriteTodoBoundProbeReport(dir,
                        "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                        (ex.StackTrace ?? "") + "\n");
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 主从工作区（Master-Worker）：槽位 / 注入 / chatacp-master / 完成通知 / 历史恢复。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_MASTER_WORKER") == "1")
            {
                try
                {
                    await RunMasterWorkerProbeAsync(dir);
                }
                catch (Exception ex)
                {
                    WriteMasterWorkerProbeReport(dir,
                        "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                        (ex.StackTrace ?? "") + "\n");
                }
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // §5 流式压力：mock agent 一次回放 N 轮历史（COAX_MOCK_HISTORY 或按会话 id 兜底 3000），            // 采样积压字节、队列年龄、帧间隔与行数。默认不跑。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_STREAM") == "1")
            {
                await RunStreamProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 场景化性能取证：每个场景固定夹具 + 固定动作，落地动作耗时 / 到下一帧 / 帧间隔分位。
            // 与改动前的工作树跑同一份脚本（MainWindow.PerfProbe.cs），得到同口径前后对照。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_PERF") == "1")
            {
                await RunPerfSceneProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 多会话 / 多工作区的视图状态归属（草稿 / 待发图 / 工作台过滤 / 左导航列表）。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_SESSIONLEAK") == "1")
            {
                await RunSessionIsolationProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // LoadSession 复用已有 agent：默认不跑；COAX_PROBE_LOAD_SESSION=1 时只做这一拍。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_LOAD_SESSION") == "1")
            {
                await RunLoadSessionProbeAsync(dir);
                if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                return;
            }

            // 布局往返（不主动改宽度）：只切到各个已登记工作区再切回，核对应用列宽是否等于
            // 该工作区在 coax-layout.json 里的存档。默认不跑，避免影响常规截图时序。
            // COAX_PROBE_LAYOUT_SWITCH=1 时先模拟拖两条中缝再切：复现「先调宽、再切工作区后宽度回退」。
            if (Environment.GetEnvironmentVariable("COAX_PROBE_LAYOUT_ROUNDTRIP") == "1")
            {
                var rt = new List<string>();
                string Cols() => this.FindControl<Grid>("AppShell") is { } g &&
                                  g.ColumnDefinitions.Count >= 4
                    ? $"[{g.ColumnDefinitions[0].ActualWidth:0.#}," +
                      $"{g.ColumnDefinitions[1].ActualWidth:0.#}," +
                      $"{g.ColumnDefinitions[2].ActualWidth:0.#}," +
                      $"{g.ColumnDefinitions[3].ActualWidth:0.#}]"
                    : "<no-appshell>";
                string Want() => this.FindControl<Grid>("AppShell") is { } g &&
                                  g.ColumnDefinitions.Count >= 4
                    ? $"[{g.ColumnDefinitions[0].Width.Value:0.#}({g.ColumnDefinitions[0].Width.GridUnitType})," +
                      $"{g.ColumnDefinitions[1].Width.Value:0.#}({g.ColumnDefinitions[1].Width.GridUnitType})," +
                      $"{g.ColumnDefinitions[3].Width.Value:0.#}({g.ColumnDefinitions[3].Width.GridUnitType})]"
                    : "<no-appshell>";
                string Snapshot(string tag)
                {
                    var ws = _layout.WorkspaceFor(_vm?.Cwd);
                    return $"[rt] {tag} cwd='{_vm?.Cwd}' app={Cols()} want={Want()} " +
                           $"tab={_vm?.DetailsTab} open={_vm?.DetailsOpen} " +
                           $"pref={_detailsWidth:0.#} side={_sidebarWidth:0.#} " +
                           $"window={_layout.DetailsWidth:0.#}/{_layout.DetailsOpen} " +
                           $"storedSide={_layout.SidebarWidth:0.#} " +
                           $"wsTab={ws.DetailsTab} wsKinds={(ws.DetailsKinds is null ? "null" : string.Join(",", ws.DetailsKinds))}";
                }

                var homeCwd = _vm?.Cwd ?? "";
                // 切过去的等待：默认 1600 ms（等该工作区把首帧与延后服务都跑完）。快速连切用它压到几百毫秒。
                var settle = int.TryParse(
                    Environment.GetEnvironmentVariable("COAX_PROBE_SWITCH_DELAY_MS"), out var ms)
                    ? Math.Max(50, ms)
                    : 1600;
                await Dispatcher.UIThread.InvokeAsync(() => rt.Add(Snapshot("start")));
                if (Environment.GetEnvironmentVariable("COAX_PROBE_LAYOUT_SWITCH") == "1")
                {
                    rt.Add("[rt] drag.seam " + await SyntheticSeamDragAsync(-120));
                    await Task.Delay(500);
                    await Dispatcher.UIThread.InvokeAsync(() => rt.Add(Snapshot("after-seam")));
                    rt.Add("[rt] drag.sidebar " + await SyntheticSidebarDragAsync(60));
                    await Task.Delay(500);
                    await Dispatcher.UIThread.InvokeAsync(() => rt.Add(Snapshot("after-sidebar")));
                }
                var others = _vm?.Workspaces.Where(w => !w.IsCurrent && !w.IsMissing)
                    .Select(w => w.Path).ToList() ?? [];
                foreach (var path in others)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        _vm?.OpenWorkspaceCommand.Execute(_vm.Workspaces.FirstOrDefault(w =>
                            string.Equals(w.Path, path, StringComparison.OrdinalIgnoreCase))));
                    await Task.Delay(settle);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        rt.Add(Snapshot("to-" + Path.GetFileName(path))));
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.OpenWorkspaceCommand.Execute(_vm.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, homeCwd, StringComparison.OrdinalIgnoreCase))));
                await Task.Delay(settle);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    rt.Add(Snapshot("back-home"));
                    rt.Add("[rt] keys " + string.Join(" | ", _layout.Workspaces.Select(kv =>
                        $"{Path.GetFileName(kv.Key.TrimEnd('\\'))}=tab{kv.Value.DetailsTab}" +
                        $"/{(kv.Value.DetailsKinds is null ? "null" : string.Join(",", kv.Value.DetailsKinds))}")));
                    rt.Add("[rt] global side=" + $"{_layout.SidebarWidth:0.#} details={_layout.DetailsWidth:0.#} " +
                            $"open={_layout.DetailsOpen} tab={_layout.DetailsTab}");
                    File.WriteAllText(Path.Combine(dir, "00a-layout-roundtrip.txt"),
                        string.Join("\n", rt) + "\n");
                });
                // 只跑往返：跳过后面那串布局/交互探针（它们的时序会掩盖这里要看的第一手数据）。
                if (Environment.GetEnvironmentVariable("COAX_PROBE_LAYOUT_ONLY") == "1")
                {
                    if (Program.ShotExit) await Dispatcher.UIThread.InvokeAsync(Close);
                    return;
                }
            }

            // W2：首屏时 agent 正在流式输出，左栏行应带「N 个 agent · M 运行中」与运行中圆点。
            var w2Early = new List<string>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                foreach (var row in _vm.Workspaces)
                {
                    w2Early.Add($"[W2] name='{row.DisplayName}' tail='{row.PathTail}' " +
                                $"meta='{row.MetaText}' agents={row.Agents.Count} " +
                                $"running={row.RunningCount} dot={row.HasRunning}");
                }
            });

            // 会话流分段取证：按真实行集合记录「思考 / 正文 / 工具」的顺序与文本长度，
            // 不依赖可视树（视口外的行没有实例化）。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                var lines = _vm.DisplayRows.Select((row, i) => $"{i:D2} {row.Role,-10} {RowTextLength(row)}");
                File.WriteAllText(Path.Combine(dir, "00-main.rows.txt"), string.Join("\n", lines) + "\n");
            });

            // 造态：复制首条助手消息（触发 .msg-copy.copied + toast），再截一张。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var row = _vm?.DisplayRows.OfType<AssistantRow>().FirstOrDefault();
                if (row is not null && _vm is not null)
                {
                    _vm.CopyMessageCommand.Execute(row);
                    _vm.ReportAtBottom(false);
                }
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00b-copy-toast");
            await DumpTreeAsync(dir, "00b-copy-toast");
            await DumpStylesAsync(dir, "00b-copy-toast");
            // 提问表单（nx `.card.elicitation-card`）：mock agent 的两字段 form 会停在第 5 步等作答
            // （取证跑用 `--auto-elicit` 把自动提交推迟到取证之后），逐题截图核对题号点 / 进度胶囊 / 选项态。
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.ReportAtBottom(false));
            await Task.Delay(300);
            await ShotAsync(dir, "00c-elicit-q1");
            await DumpTreeAsync(dir, "00c-elicit-q1");
            await DumpStylesAsync(dir, "00c-elicit-q1");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault() is { } card)
                {
                    card.GoToCommand.Execute(1);
                }
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00d-elicit-q2");
            await DumpTreeAsync(dir, "00d-elicit-q2");
            await DumpStylesAsync(dir, "00d-elicit-q2");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault() is not { } card) return;
                var field = card.Fields.ElementAtOrDefault(card.CurrentIndex);
                field?.ChooseCommand.Execute(field.Options.ElementAtOrDefault(1));
            });
            await Task.Delay(300);
            await ShotAsync(dir, "00e-elicit-option");
            await DumpTreeAsync(dir, "00e-elicit-option");
            await DumpStylesAsync(dir, "00e-elicit-option");

            await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<ElicitationCardRow>().LastOrDefault()?.PrevCommand.Execute(null));
            await Task.Delay(300);
            await ShotAsync(dir, "00f-elicit-answered");
            await DumpTreeAsync(dir, "00f-elicit-answered");
            await DumpStylesAsync(dir, "00f-elicit-answered");

            // 回合收尾后的分段 / 配色取证：mock 回合在 `--auto-elicit` 到点后继续把正文流完，
            // 这里等 busy 落下再读行集合（此时仍是主工作区的 VM，未被后面的工作区切换换掉）。
            for (var wait = 0; wait < 120; wait++)
            {
                var done = false;
                await Dispatcher.UIThread.InvokeAsync(() => done = _vm?.DisplayRows.OfType<AssistantRow>()
                    .Any(a => a.Text.Contains("```ts", StringComparison.Ordinal)) == true);
                if (done) break;
                await Task.Delay(500);
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                var lines = _vm.DisplayRows.Select((row, i) => $"{i:D2} {row.Role,-10} {RowTextLength(row)}");
                File.WriteAllText(Path.Combine(dir, "45-turn.rows.txt"), string.Join("\n", lines) + "\n");
                File.WriteAllText(Path.Combine(dir, "45-turn.probe.txt"),
                    $"busy={_vm.IsBusy}\nrows={_vm.DisplayRows.Count}\n" +
                    $"assistants={_vm.DisplayRows.OfType<AssistantRow>().Count()}\n" +
                    $"thoughts={_vm.DisplayRows.OfType<ThoughtRow>().Count()}\n" +
                    $"tools={_vm.DisplayRows.OfType<ToolRow>().Count()}\n" +
                    $"batches={_vm.DisplayRows.OfType<ToolBatchRow>().Count()}\n");
                _vm.JumpToBottomCommand.Execute(null);
            });
            await Task.Delay(500);
            await ShotAsync(dir, "45-turn-transcript");
            await DumpTokenColorsAsync(dir, "45-turn-transcript");

            // C5 吸底 / 未读：先把视口拉回顶部（真实上滚的同一条 ScrollChanged 通路），
            // 再追加一行 → 浮标带「1 条新消息」；点跳底后计数清零、状态回到贴底。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_scroll is not null) _scroll.Offset = new Vector(0, 0);
                _vm?.ReportAtBottom(false);
            });
            await Task.Delay(300);
            await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.Rows.Add(new SystemRow("滚动取证：离开底部后的新行")));
            await Task.Delay(500);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                File.WriteAllText(Path.Combine(dir, "45b-scroll.probe.txt"),
                    $"stage=left-bottom\natBottom={_vm.AtBottom}\nunread={_vm.UnreadCount}\n" +
                    $"show={_vm.ShowJumpBottom}\ntext='{_vm.JumpBottomText}'\n");
            });
            await ShotAsync(dir, "45b-jump-bottom");
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.JumpToBottomCommand.Execute(null));
            await Task.Delay(700);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                File.WriteAllText(Path.Combine(dir, "45c-scroll.probe.txt"),
                    $"stage=after-jump\natBottom={_vm.AtBottom}\nunread={_vm.UnreadCount}\n" +
                    $"show={_vm.ShowJumpBottom}\ntext='{_vm.JumpBottomText}'\n");
            });
            await ShotAsync(dir, "45c-jump-done");

            // 工具批（nx `.tool-row--batch`）：连续同类工具合并成一行，折叠态与展开态各留一份证据。
            var batchRows = new List<ToolBatchRow>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is not null) batchRows.AddRange(_vm.DisplayRows.OfType<ToolBatchRow>());
            });
            var batchShots = new[]
            {
                ("00g-tool-batch", 0, false), ("00h-tool-batch-open", 0, true),
                ("00i-exec-batch", 1, true),
            };
            foreach (var (shotName, index, open) in batchShots)
            {
                if (index >= batchRows.Count) continue;
                var target = batchRows[index];
                // 虚拟化列表只实例化视口内的行：先解除吸底，再按屏滚到目标行被实现为止。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.ReportAtBottom(false);
                    if (_scroll is not null) _scroll.Offset = new Vector(0, 0);
                });
                await Task.Delay(180);
                for (var step = 0; step < 24; step++)
                {
                    var found = await Dispatcher.UIThread.InvokeAsync(() => FindPresenter(this, target) is not null);
                    if (found) break;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_scroll is not null) _scroll.Offset = new Vector(0, _scroll.Offset.Y + 160);
                    });
                    await Task.Delay(120);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    target.IsOpen = open;
                    ScrollRowIntoView(target);
                });
                await Task.Delay(400);
                await ShotAsync(dir, shotName);
                await DumpTreeAsync(dir, shotName);
                await DumpStylesAsync(dir, shotName);
            }

            // 工具详情正文（CodeText）：折叠态没有正文可视树，配色只在展开态可读；
            // 虚拟化列表又只实例化视口内的行，所以先回到顶部，等工具行落到视口里再展开。
            ToolRow? detailRow = null;
            for (var attempt = 0; attempt < 4 && detailRow is null; attempt++)
            {
                var top = attempt * 400;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_scroll is not null) _scroll.Offset = new Vector(0, top);
                });
                await Task.Delay(250);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 选输入是 JSON、输出又短的一条：详情整体能落进视口，JSON 的 token 色才在画面上。
                    detailRow = _vm.DisplayRows.OfType<ToolRow>()
                        .Where(r => FindPresenter(this, r) is not null
                            && r.Sections.Any(s => s.Kind == "input" && s.BodyLength > 2 && s.BodyLength < 400))
                        .OrderBy(r => r.Sections.Where(s => s.Kind == "output").Sum(s => s.BodyLength))
                        .FirstOrDefault();
                    if (detailRow is null) return;
                    detailRow.SetFoldMode(FoldMode.Expanded);
                });
                if (detailRow is null) continue;
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => ScrollRowIntoView(detailRow));
                await Task.Delay(400);
            }
            if (detailRow is not null)
            {
                await ShotAsync(dir, "00h2-tool-detail");
                await DumpTreeAsync(dir, "00h2-tool-detail");
                await DumpTokenColorsAsync(dir, "00h2-tool-detail");
            }

            // V2.10：JSON 工具结果 → YAML 形状树 + 单图标复制。
            ToolRow? jsonRow = null;
            ToolSection? jsonSection = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                jsonRow = _vm.DisplayRows.OfType<ToolRow>()
                    .LastOrDefault(r => r.Sections.Any(s => s.Kind == "output" && s.IsJson));
                jsonSection = jsonRow?.Sections.LastOrDefault(s => s.Kind == "output" && s.IsJson);
            });
            // 虚拟化列表只实例化视口内的行：从底部按 300px 往上翻，等到这一行的 presenter 出现。
            for (var attempt = 0; attempt < 20 && jsonRow is not null &&
                 FindPresenter(this, jsonRow) is null; attempt++)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_scroll is null) return;
                    var bottom = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
                    _scroll.Offset = new Vector(0, Math.Max(0, bottom - attempt * 300));
                });
                await Task.Delay(150);
            }
            if (jsonRow is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    jsonRow.SetFoldMode(FoldMode.Expanded);
                    ScrollRowIntoView(jsonRow);
                });
                await Task.Delay(600);
                await ShotAsync(dir, "00s-json-card");
                await DumpTreeAsync(dir, "00s-json-card");
                await DumpStylesAsync(dir, "00s-json-card");

                // 复制走页签里那枚图标绑定的命令，再回读剪贴板。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.CopyToolSectionCommand.Execute(jsonSection));
                await Task.Delay(300);
                string? copied = null;
                var copyError = "";
                try
                {
                    var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                    var data = clip is null ? null : await clip.TryGetDataAsync();
                    copied = data is null ? null : await data.TryGetTextAsync();
                }
                catch (Exception ex)
                {
                    copyError = ex.GetType().Name;
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "00s-json-copy.probe.txt"),
                        $"row={jsonRow.Title}\n" +
                        $"realized={FindPresenter(this, jsonRow) is not null}\n" +
                        $"sectionIsJson={jsonSection?.IsJson}\n" +
                        $"bodyLen={jsonSection?.Body.Length ?? -1}\n" +
                        $"clipboardLen={copied?.Length ?? -1}\n" +
                        $"clipboardHead='{(copied is { Length: > 80 } ? copied[..80] : copied)}'\n" +
                        $"clipboardError='{copyError}'\n"));
            }

            await Dispatcher.UIThread.InvokeAsync(() => _vm?.ReportAtBottom(true));
            if (_vm is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => _vm.WorkbenchOpen = true);

                // 造态（仅 --shot 路径）：起两个 mock worker（designer / developer，零额度），
                // 让左栏的 duty 药丸 / 头像 / 状态珠 / duty 徽标 / 选中色轨都有真实数据。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkerLabel = "UI 取证";
                    _vm.WorkerPrompt = "UI 取证用提示";
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CreateWorkerCommand.Execute(null));
                await Task.Delay(2500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.PickDutyCommand.Execute("developer"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CreateWorkerCommand.Execute(null));
                await Task.Delay(2500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.PickDutyCommand.Execute("designer"));

                // 造 workflow 运行态（引擎派发给 mock agent，零额度）：「运行中」与「已停止」两态各留一份证据。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.RefreshWorkflowsCommand.Execute(null);
                    _vm.SelectedWorkflow = _vm.Workflows.FirstOrDefault();
                    // 右栏主视图切到 workflow 编辑器（nx `setMainMode("editor")`）。
                    _vm.WorkflowMainMode = true;
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.RunWorkflowCommand.Execute(null));
                await Task.Delay(4000);
                await ShotAsync(dir, "01b-wf-running");
                await DumpTreeAsync(dir, "01b-wf-running");
                await DumpStylesAsync(dir, "01b-wf-running");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.StopWorkflowCommand.Execute(null));
                await Task.Delay(1500);
                await ShotAsync(dir, "01c-wf-stopped");
                await DumpTreeAsync(dir, "01c-wf-stopped");
                await DumpStylesAsync(dir, "01c-wf-stopped");

                // 面板懒加载后工作台只在可见时实例化：取证前先切到工作台。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.DetailsOpen = true;
                    _vm.DetailsTab = 0;
                    _vm.WorkbenchTabOpen = true;
                    _vm.WorkbenchOpen = true;
                    MaterializePaneHosts();
                    _vm.RefreshWorkersCommand.Execute(null);
                    _vm.RefreshWorkflowsCommand.Execute(null);
                });
                await Task.Delay(420);
                await ShotAsync(dir, "01-workbench");
                await DumpTreeAsync(dir, "01-workbench");
                await DumpStylesAsync(dir, "01-workbench");
                // 「新建 Worker」弹层（nx `Gs` portal）：等价于手点导航栏那枚主键，
                // 取证弹层的落点（按钮下 6px、右缘对齐、min-width 280）与各字段类名。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkbenchOpen = true;
                    _vm.CreateForceNew = false;
                    _vm.ToggleCreateWorkerCommand.Execute(null);
                });
                await Task.Delay(420);
                await ShotAsync(dir, "00m-create-worker-popover");
                await DumpTreeAsync(dir, "00m-create-worker-popover");
                await DumpStylesAsync(dir, "00m-create-worker-popover");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CloseCreateWorkerCommand.Execute(null));
                await Task.Delay(200);

                // worker 会话标签页（nx `.ch-row2` / `.session-tabs` / `.session-tab`）：
                // 选中 worker → 列出它的 ACP 会话 → 新开一个会话 → 焦点切回第一个。
                // 选 worker 会把右栏切到会话视图，所以下面几拍同时取证会话流。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkbenchOpen = true;
                    _vm.SelectWorkerCommand.Execute(_vm.Workers.FirstOrDefault());
                });
                await Task.Delay(700);
                await ShotAsync(dir, "00j-session-tabs");
                await DumpTreeAsync(dir, "00j-session-tabs");
                await DumpStylesAsync(dir, "00j-session-tabs");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.NewWorkerProcessTabCommand.Execute(null));
                await Task.Delay(2000);
                await ShotAsync(dir, "00k-session-tabs-new");
                await DumpTreeAsync(dir, "00k-session-tabs-new");
                await DumpStylesAsync(dir, "00k-session-tabs-new");

                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.FocusWorkerSessionCommand.Execute(_vm.WorkerSessionTabs.FirstOrDefault()));
                await Task.Delay(500);
                await ShotAsync(dir, "00l-session-tab-focus");
                await DumpTreeAsync(dir, "00l-session-tab-focus");
                await DumpStylesAsync(dir, "00l-session-tab-focus");

                // worker 会话流（nx `.worker-view`：头 → 标签 → transcript → composer）：
                // 给焦点会话发一条（mock，零额度）→ 让 transcript 长出思考/计划/工具/回复行；
                // 再切到空会话看 `.empty-state`，最后切回来确认真是按会话分流。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.WorkerPrompt = "UI 取证：跑一个 mock 回合";
                    _vm.SendWorkerCommand.Execute(null);
                });
                await Task.Delay(4000);
                await ShotAsync(dir, "00m-worker-transcript");
                await DumpTreeAsync(dir, "00m-worker-transcript");
                await DumpStylesAsync(dir, "00m-worker-transcript");

                // 切到空会话看 `.empty-state`，再切回原会话确认真是按会话分流。
                // 注意：焦点切换会重建标签集合，所以要先把原标签对象留住。
                WorkerSessionTabRow? transcriptTab = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    transcriptTab = _vm.WorkerSessionTabs.FirstOrDefault(t => t.IsActive);
                    _vm.FocusWorkerSessionCommand.Execute(_vm.WorkerSessionTabs.FirstOrDefault(t => !t.IsActive));
                });
                await Task.Delay(700);
                await ShotAsync(dir, "00n-worker-session-empty");
                await DumpTreeAsync(dir, "00n-worker-session-empty");
                await DumpStylesAsync(dir, "00n-worker-session-empty");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.FocusWorkerSessionCommand.Execute(transcriptTab));
                await Task.Delay(700);
                await ShotAsync(dir, "00o-worker-session-back");
                await DumpTreeAsync(dir, "00o-worker-session-back");
                await DumpStylesAsync(dir, "00o-worker-session-back");

                // worker 头 ⋮ 菜单（nx `.ch-menu`）：
                // 会话历史 / 导出 Markdown / 清空当前对话 / 复制当前会话 / ─ /
                // 等待下一个通知 / 停止进程 / 删除 Worker。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.ToggleWorkerMenuCommand.Execute(null));
                await Task.Delay(420);
                await ShotAsync(dir, "00r-worker-head-menu");
                await DumpTreeAsync(dir, "00r-worker-head-menu");
                await DumpStylesAsync(dir, "00r-worker-head-menu");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.CloseWorkerMenuCommand.Execute(null));
                await Task.Delay(250);

                // A22：worker 头 `.notify-select` 三态语义——Primary / Next / 关闭；切换要落到 WorkerPool，
                // 并回写到列表行的 P/N 徽标（merged duty 下 Next 置灰）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var worker = _vm.SelectedWorker;
                    var options = _vm.WorkerNotifyOptions.ToList();
                    var before = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var badgeBefore = worker is null
                        ? "<no-worker>"
                        : _vm.Workers.FirstOrDefault(w => w.Id == worker.Id)?.NotifyBadgeText ?? "<none>";
                    var next = options.FirstOrDefault(o => o.Value == "next");
                    _vm.SelectedWorkerNotify = next;
                    var row = worker is null ? null : _vm.Workers.FirstOrDefault(w => w.Id == worker.Id);
                    var afterNext = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var rowModeNext = row?.NotifyMode ?? "<none>";
                    var badgeNext = row?.NotifyBadgeText ?? "<none>";
                    var primary = options.FirstOrDefault(o => o.Value == "primary");
                    _vm.SelectedWorkerNotify = primary;
                    var afterRestore = _vm.SelectedWorkerNotify?.Value ?? "<none>";
                    var rowModeRestore = (_vm.SelectedWorker is null
                        ? null
                        : _vm.Workers.FirstOrDefault(w => w.Id == worker!.Id))?.NotifyMode ?? "<none>";
                    File.WriteAllText(Path.Combine(dir, "00r-worker-notify.probe.txt"),
                        $"worker={worker?.Id ?? "<none>"}\n" +
                        $"options={options.Count}:{string.Join(",", options.Select(o => $"{o.Label}={o.Value}:{(o.Enabled ? "on" : "off")}"))}\n" +
                        $"before={before}\nbadgeBefore={badgeBefore}\n" +
                        $"afterNext={afterNext}\nrowModeNext={rowModeNext}\nbadgeNext={badgeNext}\n" +
                        $"afterRestore={afterRestore}\nrowModeRestore={rowModeRestore}\n" +
                        $"assert={((options.Count == 3 && afterNext == "next" && rowModeNext == "next" && badgeNext == "N"
                                  && afterRestore == "primary" && rowModeRestore == "primary") ? "OK" : "FAIL")}\n");
                });

                // 头部的模型下拉（nx `.worker-head .ch-select`）：切到最后一个候选，
                // 走 ACP `session/set_model`（mock 会回 `_x.ai/session_notification` + model_changed）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.SelectedWorkerModel = _vm.WorkerModelOptions.LastOrDefault());
                await Task.Delay(900);
                await ShotAsync(dir, "00p-worker-model-switch");
                await DumpTreeAsync(dir, "00p-worker-model-switch");
                await DumpStylesAsync(dir, "00p-worker-model-switch");

                // 清掉选中：`.worker-head` 整体不渲染（nx 没有选中会话就没有头）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.SelectedWorker = null);
                await Task.Delay(400);
                await ShotAsync(dir, "00q-worker-head-none");
                await DumpTreeAsync(dir, "00q-worker-head-none");
                await DumpStylesAsync(dir, "00q-worker-head-none");

                await Dispatcher.UIThread.InvokeAsync(() => _vm.WorkbenchOpen = false);

                // Inspector（nx `#ins-root` / `.ins-*`）：通道导航 + 详情卡 + 用量条 + 时间线 + 状态点。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InspectorOpen = true);
                await Task.Delay(600);
                await Task.Delay(350);
                await ShotAsync(dir, "06-ins-empty");
                await DumpTreeAsync(dir, "06-ins-empty");
                await DumpStylesAsync(dir, "06-ins-empty");

                // 造态：逐通道点火（mock worker 有真实报文流，主会话有 autorun 回合的报文）。
                var insPicks = new[]
                {
                    ("07-ins-worker", "worker"), ("08-ins-session", "session"), ("09-ins-log", "app"),
                };
                foreach (var (shotName, kind) in insPicks)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => _vm.SelectInsChannelCommand.Execute(
                        _vm.InsChannels.FirstOrDefault(c => c.Kind == kind)));
                    await Task.Delay(350);
                    await ShotAsync(dir, shotName);
                    await DumpTreeAsync(dir, shotName);
                    await DumpStylesAsync(dir, shotName);
                }
                // 空通道：清掉当前通道的报文，让 `.ins-timeline-empty` 与底部反馈都可取证。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.ClearInsChannelCommand.Execute(null));
                await Task.Delay(300);
                await ShotAsync(dir, "10-ins-cleared");
                await DumpTreeAsync(dir, "10-ins-cleared");
                await DumpStylesAsync(dir, "10-ins-cleared");
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InspectorOpen = false);

                // ── 主区面板取证：文件栏（树 + 查看器）/ 终端 / Diff 文件列表 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 幂等打开：无条件 Toggle 会在「已打开」时反把侧栏关掉（取证曾因此拍到隐形查看器）。
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileTree.RefreshCommand.Execute(null); // LoadRoots + Git 状态
                });
                await Task.Delay(500);
                await ShotAsync(dir, "11-filetree");
                await DumpTreeAsync(dir, "11-filetree");
                await DumpStylesAsync(dir, "11-filetree");
                // 文件树只挂一份右键菜单：打开一次，确认菜单项能按 ContextRow 解析到命令。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var panel = this.GetVisualDescendants().OfType<Views.FileTreePanel>().FirstOrDefault();
                    var tree = panel?.FindControl<ItemsControl>("FtTree");
                    var menu = tree?.ContextMenu;
                    var row = _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir && r.FullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        ?? _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir);
                    _vm.FileTree.ContextRow = row;
                    menu?.Open(tree!);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var panel = this.GetVisualDescendants().OfType<Views.FileTreePanel>().FirstOrDefault();
                    var tree = panel?.FindControl<ItemsControl>("FtTree");
                    var menu = tree?.ContextMenu;
                    var row = _vm.FileTree.ContextRow;
                    var items = menu?.Items.ToList() ?? [];
                    File.WriteAllText(Path.Combine(dir, "11b-filetree-menu.probe.txt"),
                        $"panel={panel is not null} tree={tree is not null} menu={menu is not null} " +
                        $"open={menu?.IsOpen} items={items.Count} menuItems={items.OfType<MenuItem>().Count()} " +
                        $"seps={items.OfType<Separator>().Count()}\n" +
                        $"row={row?.FullPath}\n" +
                        "kinds=" + string.Join(",", items.Select(i => i?.GetType().Name ?? "null")) + "\n" +
                        "headers=" + string.Join("|", items.OfType<MenuItem>().Select(i => i.Header)) + "\n" +
                        "cmds=" + string.Join(",", items.OfType<MenuItem>().Select(i => i.Command is not null ? "ok" : "null")) + "\n");
                    menu?.Close();
                });

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 固定开一个含大量关键字的 .cs，保证代码高亮取证可复现；
                    // 找不到再退回「第一个 .cs」/「第一个文件」。
                    var pinned = Path.Combine(_vm.Cwd, "desktop", "Coax.Desktop", "Services", "TerminalHost.cs");
                    var probe = (File.Exists(pinned) ? pinned : null)
                        ?? _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir && r.FullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))?.FullPath
                        ?? _vm.FileTree.Rows.FirstOrDefault(r => !r.IsDir)?.FullPath;
                    if (probe is not null) _vm.FileViewer.Open(probe);
                    File.WriteAllText(Path.Combine(dir, "12-fileviewer.probe.txt"),
                        $"path={probe}\nkind={_vm.FileViewer.Kind}\nlines={_vm.FileViewer.Lines.Count}\n" +
                        $"tokens={_vm.FileViewer.Lines.Sum(l => l.Tokens.Count)}\n" +
                        $"keywords={_vm.FileViewer.Lines.Sum(l => l.Tokens.Count(t => t.IsKeyword))}\n" +
                        $"showText={_vm.FileViewer.ShowText} showMd={_vm.FileViewer.ShowMarkdown}\n" +
                        $"showFiles={_vm.ShowFilesPanel}\n" +
                        FileTreeSelectionProbe() +
                        "viewers=" + string.Join("; ", this.GetVisualDescendants()
                            .OfType<Views.FileViewerPanel>()
                            .SelectMany(p => p.GetVisualDescendants().OfType<ScrollViewer>())
                            .Select(sv => $"{sv.Bounds} vis={sv.IsVisible} eff={sv.IsEffectivelyVisible}")) + "\n");
                });
                await Task.Delay(400);
                await ShotAsync(dir, "12-fileviewer");
                await DumpTreeAsync(dir, "12-fileviewer");
                await DumpStylesAsync(dir, "12-fileviewer");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 走命令而不是直接赋标志：主区四选一，命令会先收起文件面板。
                    _vm.ToggleTerminalCommand.Execute(null);
                    _vm.Terminal.EnsureStarted();
                    _vm.Terminal.Input = "Write-Host 'coax-terminal-evidence'";
                    _vm.Terminal.SendCommand.Execute(null);
                });
                await Task.Delay(2500);
                await ShotAsync(dir, "13-terminal");
                await DumpTreeAsync(dir, "13-terminal");
                await DumpStylesAsync(dir, "13-terminal");
                // 终端输出文本旁证（OCR 对浅底小字易漏读）：把 Lines 原文落盘。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 控件模式读控件缓冲、自绘模式读 VtScreen 行集合：PlainText 两者都通。
                    var text = _vm.Terminal.PlainText;
                    File.WriteAllText(Path.Combine(dir, "13-terminal.output.txt"), text);
                    // 搜索条走真实按钮的 Click 通路（与 Ctrl+Shift+F 同一个入口）。
                    var searchBtn = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => (ToolTip.GetTip(b) as string)?.Contains("搜索") == true
                            && b.IsEffectivelyVisible);
                    searchBtn?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    // 尺寸回流 / 选区 / 搜索的数值旁证。
                    _vm.Terminal.SearchText = "terminal";
                    var hits = _vm.Terminal.MatchCount;
                    var jump = _vm.Terminal.FindNext();
                    _vm.Terminal.SelectLines(0, Math.Min(2, _vm.Terminal.Lines.Count - 1));
                    File.WriteAllText(Path.Combine(dir, "13-terminal.probe.txt"),
                        $"grid={_vm.Terminal.GridText}\nlines={_vm.Terminal.Lines.Count}\n" +
                        $"plainLen={_vm.Terminal.PlainText.Length}\n" +
                        $"hasBanner={_vm.Terminal.PlainText.Contains("Microsoft Windows")}\n" +
                        $"panel={_vm.TerminalOpen}\nsearchHits={hits}\nfindNext={jump}\n" +
                        $"selection={_vm.Terminal.HasSelection} selectedLen={_vm.Terminal.SelectedText.Length}\n" +
                        $"selectedFirst='{_vm.Terminal.SelectedText.Split('\n')[0]}'\n" +
                        $"searchBarVisible={this.GetVisualDescendants().OfType<Grid>().Any(g => g.Name == "TermSearchBar" && g.IsEffectivelyVisible)}\n");
                });
                await Task.Delay(350);
                await ShotAsync(dir, "13b-terminal-select");
                await DumpStylesAsync(dir, "13b-terminal-select");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 收起搜索条再跑 live：搜索条占一行会让面板 56→53 行，先回到基线网格。
                    var close = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.IsEffectivelyVisible
                            && (ToolTip.GetTip(b) as string)?.Contains("关闭搜索") == true);
                    close?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    _vm.Terminal.SearchText = "";
                    _vm.Terminal.ClearSelection();
                });
                await Task.Delay(700);

                // 终端非 UTF-8 输出：cmd 子进程切 936 后写中文，读回来的文本不应出现替换字符。
                // ConPTY 若已把输出转成 UTF-8，这条也能证明转换链路正常（判定路径二者之一）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.Terminal.Input = "cmd /c \"chcp 936 >nul & echo 中文终端编码\"";
                    _vm.Terminal.SendCommand.Execute(null);
                });
                await Task.Delay(1800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var text = _vm.Terminal.PlainText;
                    var tail = text.Length > 300 ? text[^300..] : text;
                    File.WriteAllText(Path.Combine(dir, "13d-terminal-gbk.probe.txt"),
                        $"hasChinese={text.Contains("中文终端编码")}\n" +
                        $"replacement={text.Count(c => c == '\uFFFD')}\n" +
                        $"tail='{tail.Replace("\n", "\\n")}'\n");
                });
                await ShotAsync(dir, "13d-terminal-gbk");
                await DumpTokenColorsAsync(dir, "13d-terminal-gbk");

                // ── 终端 live：Tab 补全 / ↑ 历史（真实 ConPTY 会话内按键直通）──
                // Tab 后只跑一条短命令（-Name README.md），避免长列表把提示行滚出可见网格。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendControl("\u0003"));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\r"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var rows = _vm.Terminal.PlainText.Split('\n');
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live-before.txt"),
                        $"diag0={_vm.Terminal.HostDiagnostics}\n" +
                        $"nonEmpty={rows.Count(r => r.Trim().Length > 0)}\n" +
                        "tail=" + string.Join(" | ", rows.Select(r => r.TrimEnd())
                            .Where(s => s.Length > 0).TakeLast(6)) + "\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("Get-Chi"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live-steps.txt"),
                        $"diag={_vm.Terminal.HostDiagnostics}\n" +
                        $"afterTyped='{TailLines(_vm.Terminal.PlainText, 2)}'\n"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\t"));
                await Task.Delay(1000);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.AppendAllText(Path.Combine(dir, "13-terminal.live-steps.txt"),
                        $"diag2={_vm.Terminal.HostDiagnostics}\n" +
                        $"afterTab='{TailLines(_vm.Terminal.PlainText, 2)}'\n"));
                var tabTail = "";
                var tabCount = 0;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 整屏检查：命令回显在顶部，光标下方是大片空白，不能只取尾部几行。
                    var all = _vm.Terminal.PlainText;
                    tabCount = all.Split("Get-ChildItem").Length - 1;
                    tabTail = string.Join(" | ", all.Split('\n').Select(r => r.TrimEnd())
                        .Where(s => s.Length > 0).TakeLast(4));
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw(" -Name README.md\r"));
                await Task.Delay(1800);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\u001b[A"));
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var all = _vm.Terminal.PlainText;
                    var historyCount = all.Split("Get-ChildItem").Length - 1;
                    var historyTail = string.Join(" | ", all.Split('\n').Select(r => r.TrimEnd())
                        .Where(s => s.Length > 0).TakeLast(4));
                    File.WriteAllText(Path.Combine(dir, "13-terminal.live.txt"),
                        $"running={_vm.Terminal.Running}\n" +
                        $"tabCompleted={tabCount >= 1}\ntabCount={tabCount}\n" +
                        $"tabTail='{tabTail}'\n" +
                        $"historyRecalled={historyCount > tabCount}\nhistoryCount={historyCount}\n" +
                        $"historyTail='{historyTail}'\n" +
                        $"grid={_vm.Terminal.GridText}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.Terminal.SendRaw("\u0003"));
                await ShotAsync(dir, "13c-terminal-live");
                await DumpStylesAsync(dir, "13c-terminal-live");
                // 拖放（OLE → Drop → 引号路径粘贴）专项：旧面板投递真实 Drop 事件，见探针文件。
                await RunTerminalDropProbeAsync(dir);
                await Dispatcher.UIThread.InvokeAsync(() => _vm.TerminalOpen = false);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probeFile = Path.Combine(dir, "14-hunk-revert-demo.md");
                    File.WriteAllText(probeFile, "# 新内容\n");
                    var evt = new Coax.Acp.GrokFileWriteEvent(probeFile, "# 旧内容\n", "# 新内容\n", DateTimeOffset.UtcNow);
                    _vm.SeedChangeForEvidence(evt);
                    _vm.ShowDiffCommand.Execute(_vm.Changes.FirstOrDefault());
                });
                await Task.Delay(400);
                await ShotAsync(dir, "14-diff-view");
                await DumpTreeAsync(dir, "14-diff-view");
                await DumpStylesAsync(dir, "14-diff-view");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var first = _vm.DiffHunks.FirstOrDefault();
                    if (first is not null) _vm.AcceptDiffHunkCommand.Execute(first);
                    File.WriteAllText(Path.Combine(dir, "14-hunks.probe.txt"),
                        $"hasHunks={_vm.HasDiffHunks}\nhunks={_vm.DiffHunks.Count}\n" +
                        "headers=" + string.Join(" | ", _vm.DiffHunks.Select(h => h.Header)) + "\n" +
                        $"lines={_vm.DiffHunks.Sum(h => h.Lines.Count)}\n" +
                        $"acceptedFirst={first?.IsAccepted}\nstatusText='{first?.StatusText}'\n" +
                        $"hasStatus={first?.HasStatus}\n");
                });
                await Task.Delay(350);
                await ShotAsync(dir, "14b-hunks");
                await DumpStylesAsync(dir, "14b-hunks");
                // hunk 级还原：把该 hunk 的新内容换回旧内容，落盘后重新读盘比对。
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm.RevertDiffHunkCommand.Execute(_vm.DiffHunks.FirstOrDefault()));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probeFile = Path.Combine(dir, "14-hunk-revert-demo.md");
                    var text = File.Exists(probeFile) ? File.ReadAllText(probeFile) : "(missing)";
                    File.WriteAllText(Path.Combine(dir, "14c-hunk-reverted.probe.txt"),
                        $"file={probeFile}\nexists={File.Exists(probeFile)}\n" +
                        $"content='{text.Replace("\n", "\\n")}'\n" +
                        $"matchesBefore={text.Trim() == "# 旧内容"}\n" +
                        $"hunksAfter={_vm.DiffHunks.Count}\nhasHunksAfter={_vm.HasDiffHunks}\n" +
                        $"status={_vm.Changes.FirstOrDefault()?.Status}\nnote='{_vm.Changes.FirstOrDefault()?.Note}'\n");
                });
                await ShotAsync(dir, "14c-hunk-reverted");

                // F-DIFF-2：台账里没有 Before 的文件（历史回放的工具行）也要开 Before ↔ Current。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var untracked = Path.Combine(dir, "14e-untracked-diff.md");
                    File.WriteAllText(untracked, "# 磁盘当前内容\n- 第二行\n- 第三行\n");
                    var report = _vm.ProbeOpenUntrackedDiff(untracked);
                    File.WriteAllText(Path.Combine(dir, "14e-untracked-diff.probe.txt"), report + "\n");
                });
                await Task.Delay(300);
                await ShotAsync(dir, "14e-untracked-diff");

                // E3：store.json 记忆写入已退役（2026-12-08 决策）：保留改动不再产生记忆条目。
                var e3Root = Path.Combine(Path.GetTempPath(), "coax-e3-" + Guid.NewGuid().ToString("n")[..8]);
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        Directory.CreateDirectory(e3Root);
                        var store = new Coax.Desktop.Services.MemoryStore(e3Root);
                        var tracker = new Coax.Desktop.Services.ChangeTracker(
                            e3Root, new ChatACP.WorkerServer.Core.Workers.FsSnapshotStore());
                        var file = Path.Combine(e3Root, "keep-note.md");
                        await File.WriteAllTextAsync(file, "after");
                        var entry = tracker.Record(new Coax.Acp.GrokFileWriteEvent(
                            file, "before", "after", DateTimeOffset.UtcNow));
                        await tracker.KeepAsync(entry);
                        await tracker.KeepAsync(entry);
                        var entries = store.All();
                        var storeFile = Path.Combine(e3Root, ".vscode", ".wci", "memory", "store.json");
                        var ok = entries.Count == 0 && !File.Exists(storeFile) &&
                                 entry.Status.ToString() == "Kept";
                        File.WriteAllText(Path.Combine(dir, "14d-keep-memory.probe.txt"),
                            $"workdir={e3Root}\nentries={entries.Count}\n" +
                            $"storeFile={storeFile}\nstoreExists={File.Exists(storeFile)}\n" +
                            $"status={entry.Status}\nnote='{entry.Note}'\n" +
                            $"assert={(ok ? "OK" : "FAIL")}\n");
                    });
                }
                finally
                {
                    try { if (Directory.Exists(e3Root)) Directory.Delete(e3Root, true); } catch (Exception) { }
                }

                // @ 文件提及浮层（对标 ZCode composer 的 @ 提及）：输入 “@” 触发异步搜索。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm.DiffOpen = false;
                    _vm.InputText = "帮我看看 @mock";
                });
                await Task.Delay(900);
                await ShotAsync(dir, "15-mention");
                await DumpTreeAsync(dir, "15-mention");
                await DumpStylesAsync(dir, "15-mention");

                // A13：fuzzy 排序实证——前缀命中排在最前；纯子序列查询也能命中（旧实现只在 Contains 上搜）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "帮我看看 @view");
                await Task.Delay(900);
                var rankTop = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() => rankTop = _vm.MentionHits.Select(h => h.Path).Take(5).ToList());
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "帮我看看 @mvm");
                await Task.Delay(900);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var fuzzy = _vm.MentionHits.Select(h => h.Path).ToList();
                    var hasViewModel = fuzzy.Any(p => p.EndsWith("MainWindowViewModel.cs", StringComparison.Ordinal));
                    var rankOk = rankTop.Count > 0 &&
                                 (Path.GetFileName(rankTop[0]).StartsWith("view", StringComparison.OrdinalIgnoreCase) ||
                                  rankTop[0].EndsWith("/Views", StringComparison.OrdinalIgnoreCase));
                    File.WriteAllText(Path.Combine(dir, "15-mention.probe.txt"),
                        $"rankQuery=view\nrankTop={string.Join(" | ", rankTop)}\nrankPrefixFirst={rankOk}\n" +
                        $"fuzzyQuery=mvm\nfuzzyCount={fuzzy.Count}\nfuzzyFirst={fuzzy.FirstOrDefault() ?? "<none>"}\n" +
                        $"fuzzyHasMainWindowViewModel={hasViewModel}\nfuzzyTop5={string.Join(" | ", fuzzy.Take(5))}\n" +
                        $"assert={((rankOk && hasViewModel) ? "OK" : "FAIL")}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm.InputText = "");

                // ── R3 Markdown 全量渲染：真实 .md 文件（标题/行内样式/列表/任务/表格/引用/围栏/图片）──
                var mdPath = Path.Combine(_vm?.Cwd ?? Directory.GetCurrentDirectory(),
                    "docs", "evidence", "2026-10-20", "markdown-demo.md");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileViewer.Open(mdPath);
                });
                await Task.Delay(600);
                await ShotAsync(dir, "20-markdown");
                await DumpTreeAsync(dir, "20-markdown");
                await DumpStylesAsync(dir, "20-markdown");
                await DumpTokenColorsAsync(dir, "20-markdown");
                // 首张 shot 时文件还在读盘（查看器显示「正在读取」）：内容落地后再补一张，
                // 行内代码 / 文件引用的颜色要能在图上看到。
                await Task.Delay(900);
                await ShotAsync(dir, "20b-markdown-refs");

                // 文件引用点击：行内 `path:line` 命中后要把对应文件开进查看器，而不只是换个颜色。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var tb = this.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.IsEffectivelyVisible && t.TextLayout is not null && t.Inlines is not null)
                        .FirstOrDefault(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>()
                            .Any(r => r.Classes.Contains("mdFileRef")
                                && (r.Text ?? "").StartsWith("desktop/publish.ps1", StringComparison.Ordinal)));
                    if (tb?.TextLayout is not { } textLayout || tb.Inlines is null) return;
                    var offset = 0;
                    foreach (var run in tb.Inlines.OfType<Avalonia.Controls.Documents.Run>())
                    {
                        if ((run.Text ?? "").StartsWith("desktop/publish.ps1", StringComparison.Ordinal)) break;
                        offset += (run.Text ?? "").Length;
                    }
                    var rect = textLayout.HitTestTextRange(offset + 2, 1).FirstOrDefault();
                    if (rect.Width <= 0) return;
                    // 位置回到 TextBlock 坐标（含 Padding），与 OnFileRefPressed 的换算方向相反。
                    var local = new Point(rect.X + rect.Width / 2 + tb.Padding.Left,
                                          rect.Y + rect.Height / 2 + tb.Padding.Top);
                    if (tb.TranslatePoint(local, this) is not { } at) return;
                    var pointer = new Pointer(72, PointerType.Mouse, true);
                    tb.RaiseEvent(new PointerPressedEventArgs(
                        tb, pointer, this, at, (ulong)Environment.TickCount64,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                        KeyModifiers.None));
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var expected = Path.Combine(_vm?.Cwd ?? "", "desktop", "publish.ps1");
                    var opened = _vm?.FileViewer.Tabs.LastOrDefault()?.Path ?? "<none>";
                    File.WriteAllText(Path.Combine(dir, "20-markdown.fileref.probe.txt"),
                        $"opened={opened}\nexpected={expected}\n" +
                        $"match={string.Equals(opened, expected, StringComparison.OrdinalIgnoreCase)}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "20-markdown.probe.txt"),
                        $"path={mdPath}\nexists={File.Exists(mdPath)}\nkind={_vm?.FileViewer.Kind}\n" +
                        $"md-chars={(int?)_vm?.FileViewer.MarkdownText?.Length}\n"));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var linkBlocks = this.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.IsEffectivelyVisible && t.Inlines is not null
                            && t.Inlines.OfType<Avalonia.Controls.Documents.Run>().Any(r => r.Classes.Contains("mdLink")))
                        .ToList();
                    var linkRuns = linkBlocks.SelectMany(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>())
                        .Count(r => r.Classes.Contains("mdLink"));
                    var copyButtons = this.GetVisualDescendants().OfType<Button>()
                        .Count(b => b.IsEffectivelyVisible && Equals(b.Content, "复制"));
                    File.WriteAllText(Path.Combine(dir, "20-markdown.links.txt"),
                        $"linkRuns={linkRuns}\nlinkBlocks={linkBlocks.Count}\n" +
                        "linkText=" + string.Join(" | ", linkBlocks.Select(l =>
                            string.Join("", l.Inlines!.OfType<Avalonia.Controls.Documents.Run>()
                                .Where(r => r.Classes.Contains("mdLink")).Select(r => r.Text)))) + "\n" +
                        "cursor=" + string.Join(",", linkBlocks.Select(l =>
                            l.Cursor?.ToString() ?? "null")) + "\n" +
                        $"codeCopyButtons={copyButtons}\n" +
                        $"mdCodeBlocks={this.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("mdCode"))}\n");
                });
                // 代码块复制走真实按钮 Click → 剪贴板，回读剪贴板验证落点。
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var copyBtn = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, "复制"));
                    copyBtn?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(300);
                    // 剪贴板是进程外共享资源：OpenClipboard 偶尔被别的进程占用（CLIPBRD_E_CANT_OPEN），
                    // 不能让一次读失败中断整轮取证。
                    string? text = null;
                    var clipboardError = "";
                    try
                    {
                        var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                        var data = clip is null ? null : await clip.TryGetDataAsync();
                        text = data is null ? null : await data.TryGetTextAsync();
                    }
                    catch (Exception ex)
                    {
                        clipboardError = ex.GetType().Name;
                    }
                    var head = text is null ? "" : text.Replace("\n", "\\n");
                    File.WriteAllText(Path.Combine(dir, "20-markdown.copy.probe.txt"),
                        $"button={(copyBtn is null ? "missing" : "found")}\n" +
                        $"label='{copyBtn?.Content}'\nclipboardLen={text?.Length ?? -1}\n" +
                        $"clipboardError='{clipboardError}'\n" +
                        $"clipboardHead='{(head.Length > 60 ? head[..60] : head)}'\n");
                });

                // ── R5 可拖动布局：改 AppShell 的 Chat 列宽（等价 GridSplitter 拖动结果），
                //    核对列几何与壁纸层是否同步（列几何只有 AppShell 一份）。 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    _appShell.ColumnDefinitions[1].Width = new GridLength(700);
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    var layer = this.FindControl<Border>("ChatWallpaperLayer");
                    File.WriteAllText(Path.Combine(dir, "21-splitter-widths.txt"),
                        "after-drag Chat column = 700\n" +
                        $"AppShell cols = [{_appShell.ColumnDefinitions[0].ActualWidth:0.#}," +
                        $"{_appShell.ColumnDefinitions[1].ActualWidth:0.#}," +
                        $"{_appShell.ColumnDefinitions[2].ActualWidth:0.#}," +
                        $"{_appShell.ColumnDefinitions[3].ActualWidth:0.#}]\n" +
                        $"chatLayer     = {layer?.Bounds}\n" +
                        $"wallpaper     = {BrushInfo(layer?.Background)}\n" +
                        $"chatHeaderH  = {this.FindControl<Border>("ChatHeader")?.Bounds.Height ?? -1:0.#}\n" +
                        $"splitterBounds = {this.FindControl<GridSplitter>("ChatSplitter")?.Bounds}\n");
                });
                await ShotAsync(dir, "21-splitter");
                await DumpTreeAsync(dir, "21-splitter");

                // ── R5 悬停反馈：给按钮挂 `:pointerover`（与真实悬停同一条伪类通路），
                //    再对比 style.txt 里的底色/前景是否变化。 ──
                var hovered = new List<string>();
                var hoverBase = new List<string>();
                await DumpStylesAsync(dir, "22-hover-base");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var cls in new[] { "miniBtn", "pathBtn", "iconBtn", "sendBtn", "railAdd", "rowBtn", "editorTabLabel" })
                    {
                        var btn = this.GetVisualDescendants().OfType<Button>()
                            .FirstOrDefault(b => b.Classes.Contains(cls) && b.IsEffectivelyVisible && b.Bounds.Width > 0);
                        if (btn is null) continue;
                        var tpl = btn.GetVisualDescendants()
                            .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                        hoverBase.Add($"{cls}: before tpl-bg={BrushText(tpl?.Background)} tpl-fg={BrushText(tpl?.Foreground)} fg={BrushText(btn.Foreground)} tb-fg={BrushText(btn.GetValue(TextBlock.ForegroundProperty) as IBrush)} opacity={btn.Opacity:0.##} bounds={btn.Bounds}");
                        ((Avalonia.Controls.IPseudoClasses)btn.Classes).Add(":pointerover");
                        hovered.Add($"{cls} -> {btn.Bounds}");
                    }
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var cls in new[] { "miniBtn", "pathBtn", "iconBtn", "sendBtn", "railAdd", "rowBtn", "editorTabLabel" })
                    {
                        var btn = this.GetVisualDescendants().OfType<Button>()
                            .FirstOrDefault(b => b.Classes.Contains(":pointerover") && b.Classes.Contains(cls));
                        if (btn is null) continue;
                        var tpl = btn.GetVisualDescendants()
                            .OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
                        hoverBase.Add($"{cls}: after  tpl-bg={BrushText(tpl?.Background)} tpl-fg={BrushText(tpl?.Foreground)} fg={BrushText(btn.Foreground)} tb-fg={BrushText(btn.GetValue(TextBlock.ForegroundProperty) as IBrush)} opacity={btn.Opacity:0.##} bounds={btn.Bounds}");
                    }
                });
                await ShotAsync(dir, "22-hover");
                await DumpStylesAsync(dir, "22-hover");
                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "22-hover.probe.txt"),
                        string.Join("\n", hovered) + "\n" + string.Join("\n", hoverBase) + "\n"));

                // ── R1 粘贴解析：剪贴板纯文本 → composer 原位插入（文件/位图分支走同一入口）──
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (_vm is null) return;
                    var composer = this.FindControl<TextBox>("ComposerInput");
                    if (composer is null) return;
                    _vm.InputText = "前缀 ";
                    composer.CaretIndex = composer.Text?.Length ?? 0;
                    var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clip is null) return;
                    // 剪贴板偶发被其它进程占用：重试几次，仍失败就只记录错误、不中断整轮取证。
                    var clipError = "";
                    for (var attempt = 0; attempt < 5; attempt++)
                    {
                        try
                        {
                            await clip.SetTextAsync("pasted-text");
                            clipError = "";
                            break;
                        }
                        catch (Exception ex)
                        {
                            clipError = ex.GetType().Name;
                            await Task.Delay(150);
                        }
                    }
                    var paste = await PasteIntoComposerAsync(_vm, composer);
                    var clipboardText = _vm.InputText;
                    // 系统剪贴板可能被其它进程独占（CLIPBRD_E_CANT_OPEN），改用内存 DataTransfer
                    // 走同一条粘贴分支，独立验证「文本原位插入」与「文件 → @引用」。
                    _vm.InputText = "前缀 ";
                    composer.CaretIndex = composer.Text?.Length ?? 0;
                    var textTransfer = new DataTransfer();
                    textTransfer.Add(DataTransferItem.CreateText("pasted-text"));
                    var synthetic = await PasteDataIntoComposerAsync(_vm, composer, textTransfer);
                    var syntheticText = _vm.InputText;

                    _vm.InputText = "";
                    var fileTransfer = new DataTransfer();
                    var top = TopLevel.GetTopLevel(this);
                    var readme = top is null
                        ? null
                        : await top.StorageProvider.TryGetFileFromPathAsync(
                            new Uri(Path.Combine(_vm.Cwd, "README.md")));
                    if (readme is not null) fileTransfer.Add(DataTransferItem.CreateFile(readme));
                    var fileStatus = fileTransfer.Items.Count > 0
                        ? await PasteDataIntoComposerAsync(_vm, composer, fileTransfer) : "no-file";
                    var filePasted = _vm.InputText;

                    // 位图分支：同样用内存 DataTransfer，避免依赖系统剪贴板格式。
                    _vm.InputText = "";
                    var bmpTransfer = new DataTransfer();
                    var sampleShot = Path.Combine(dir, "00-main.png");
                    if (File.Exists(sampleShot))
                    {
                        var sample = new Avalonia.Media.Imaging.Bitmap(sampleShot);
                        var bmpItem = new DataTransferItem();
                        bmpItem.SetBitmap(sample);
                        bmpTransfer.Add(bmpItem);
                    }
                    var bmpStatus = bmpTransfer.Items.Count > 0
                        ? await PasteDataIntoComposerAsync(_vm, composer, bmpTransfer) : "no-bitmap";
                    var bmpPasted = _vm.InputText;
                    var bmpPreviews = _vm.PathPreviews.Count;
                    // 分支落盘的临时 PNG 用完即删，避免取证批次往 TEMP 留垃圾。
                    var bmpTemp = bmpPasted.TrimStart('@').Trim();
                    if (bmpTemp.Contains("coax-paste-", StringComparison.Ordinal) && File.Exists(bmpTemp))
                        File.Delete(bmpTemp);
                    _vm.InputText = "";
                    var ok = synthetic.Length == 0 && syntheticText.Contains("pasted-text") &&
                             fileStatus.Length == 0 && filePasted.Contains("@README.md") &&
                             bmpStatus.Length == 0 && bmpPasted.Contains("coax-paste-") &&
                             bmpPreviews == 1;
                    File.WriteAllText(Path.Combine(dir, "23-paste.probe.txt"),
                        $"clipboardText='{clipboardText}'\nclipboardStatus='{paste}'\n" +
                        $"syntheticText='{syntheticText}'\nsyntheticStatus='{synthetic}'\n" +
                        $"fileText='{filePasted}'\nfileStatus='{fileStatus}'\n" +
                        $"bitmapText='{bmpPasted}'\nbitmapStatus='{bmpStatus}'\n" +
                        $"bitmapPreviews={bmpPreviews}\n" +
                        $"mention(file)={_vm.MentionPath(Path.Combine(_vm.Cwd, "README.md"))}\n" +
                        $"mention(abs) ={_vm.MentionPath("C:\\Windows\\win.ini")}\n" +
                        $"clipboardError='{clipError}'\nassert={(ok ? "OK" : "FAIL")}\n");
                    _vm.InputText = "";
                });
                await ShotAsync(dir, "23-paste");

                // ── R3 资源管理器筛选：输入即筛（文件名/相对路径），清空回树 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileTree.Filter = "TerminalHost";
                });
                await Task.Delay(900);
                await ShotAsync(dir, "24-file-filter");
                await DumpTreeAsync(dir, "24-file-filter");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "24-filter.probe.txt"),
                        $"filtering={_vm.FileTree.Filtering}\nrows={_vm.FileTree.Rows.Count}\n" +
                        $"first={_vm.FileTree.Rows.FirstOrDefault()?.RelPath}\nstatus={_vm.FileTree.StatusLine}\n");
                    _vm.FileTree.Filter = "";
                });
                await Task.Delay(500);

                // ── R1 agent-config 编辑器：预设列表 + env/args/approvalMode/mcpServers 表单回填 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.AgentConfigOpen) _vm.ToggleAgentConfigCommand.Execute(null);
                    _vm.SelectedAgentConfig = _vm.AgentConfigs.FirstOrDefault();
                });
                await Task.Delay(500);
                await ShotAsync(dir, "25-agent-config");
                await DumpTreeAsync(dir, "25-agent-config");
                await DumpStylesAsync(dir, "25-agent-config");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "25-agent-config.probe.txt"),
                        $"open={_vm.AgentConfigOpen}\ncount={_vm.AgentConfigs.Count}\n" +
                        "ids=" + string.Join(",", _vm.AgentConfigs.Select(a => a.Id)) + "\n" +
                        $"selected={_vm.SelectedAgentConfig?.Id}\n" +
                        $"acCommand='{_vm.AcCommand}'\nacArgs='{_vm.AcArgs.Replace("\n", "\\n")}'\n" +
                        $"acEnv='{_vm.AcEnv.Replace("\n", "\\n")}'\n" +
                        $"acMcpServers='{_vm.AcMcpServers.Replace("\n", "\\n")}'\n" +
                        $"acApprovalMode='{_vm.AcApprovalMode}'\n" +
                        $"approvalOptions={string.Join(",", _vm.ApprovalModeOptions)}\n" +
                        $"visibleTextFields={this.GetVisualDescendants().OfType<TextBox>().Count(t => t.IsEffectivelyVisible)}\n" +
                        $"visibleCombos={this.GetVisualDescendants().OfType<ComboBox>().Count(c => c.IsEffectivelyVisible)}\n");
                    _vm.AgentConfigOpen = false;
                });
                await Task.Delay(300);

                // ── R1 会话历史：全量页 + 过滤 + 两步删除确认（只到确认条，不真删）──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleHistoryCommand.Execute(null));
                await Task.Delay(1400);
                await ShotAsync(dir, "26-session-history");
                await DumpTreeAsync(dir, "26-session-history");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26-session-history.probe.txt"),
                        $"open={_vm.HistoryOpen}\ncount={_vm.Sessions.Count}\nhasMore={_vm.HasMoreSessions}\n" +
                        $"countText='{_vm.SessionCountText}'\n" +
                        "ids=" + string.Join(",", _vm.Sessions.Take(5).Select(s => s.SessionId)) + "\n");
                    var needle = _vm.Sessions.FirstOrDefault()?.Title;
                    _vm.SessionFilter = string.IsNullOrWhiteSpace(needle) ? "zzz" : needle[..Math.Min(4, needle.Length)];
                });
                await Task.Delay(400);
                await ShotAsync(dir, "26b-history-filter");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26b-history-filter.probe.txt"),
                        $"filter='{_vm.SessionFilter}'\nfiltered={_vm.Sessions.Count}\n" +
                        $"hasMore={_vm.HasMoreSessions}\nloadMoreVisible={_vm.HasMoreSessions}\n");
                    _vm.SessionFilter = "";
                    var first = _vm.Sessions.FirstOrDefault();
                    if (first is not null) _vm.RequestDeleteSessionCommand.Execute(first);
                });
                await Task.Delay(400);
                await ShotAsync(dir, "26c-history-delete-confirm");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "26c-history-delete-confirm.probe.txt"),
                        $"pending={_vm.HasPendingDeleteSession}\ntext='{_vm.PendingDeleteText}'\ncount={_vm.Sessions.Count}\n");
                    _vm.CancelDeleteSessionCommand.Execute(null);
                    _vm.HistoryOpen = false;
                });
                await Task.Delay(300);

                // ── R3 编辑器页签组 + 文件内查找（Ctrl+F 命中计数与跳转）──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 与真实入口一致：文件面板先就位（ShowFilesPanel 为真），再打开页签，
                    // 这样才能取证「打开 / 切换页签 → 文件树定位」的完整链路。
                    _vm.ShowFilesPane();
                    _vm.FileViewer.Open(Path.Combine(_vm.Cwd, "README.md"));
                    _vm.FileViewer.Open(Path.Combine(_vm.Cwd, "desktop", "Coax.Desktop", "Services", "TerminalHost.cs"));
                    if (!_vm.FileViewer.FindOpen) _vm.FileViewer.ToggleFindCommand.Execute(null);
                    _vm.FileViewer.FindText = "Resize";
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var jump = _vm.FileViewer.FindNext();
                    File.WriteAllText(Path.Combine(dir, "27-file-tabs.probe.txt"),
                        $"tabs={_vm.FileViewer.Tabs.Count}\nhasTabs={_vm.FileViewer.HasTabs}\n" +
                        "tabNames=" + string.Join(",", _vm.FileViewer.Tabs.Select(t => t.Name)) + "\n" +
                        $"active={_vm.FileViewer.ActiveTab?.Name}\n" +
                        $"findOpen={_vm.FileViewer.FindOpen}\nfindText='{_vm.FileViewer.FindText}'\n" +
                        $"matchCount={_vm.FileViewer.MatchCount}\nmatchText='{_vm.FileViewer.MatchText}'\n" +
                        $"showFiles={_vm.ShowFilesPanel} treeLoaded={_vm.FileTree.Loaded}\n" +
                        $"findNext={jump}\nwatcher={(File.Exists(_vm.FileViewer.ActiveTab?.Path ?? "") ? "armed" : "n/a")}\n" +
                        FileTreeSelectionProbe());
                });
                await ShotAsync(dir, "27-file-tabs");
                await DumpTreeAsync(dir, "27-file-tabs");
                await DumpStylesAsync(dir, "27-file-tabs");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var panel = this.GetVisualDescendants().OfType<Views.FileViewerPanel>().FirstOrDefault();
                    var tab = _vm.FileViewer.ActiveTab;
                    var flyout = tab is null ? null : panel?.BuildTabMenu(tab);
                    var headers = flyout is null
                        ? ""
                        : string.Join("|", flyout.Items.OfType<MenuItem>().Select(i => i.Header));
                    File.WriteAllText(Path.Combine(dir, "27-file-tabs.menu.txt"),
                        $"panel={panel is not null}\ntab={tab?.Name}\nitems={flyout?.Items.Count ?? 0}\nheaders={headers}\n");
                });

                // ── 页签切换 → 文件树自动展开并选中（对齐 VS Code 的 autoReveal）──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    // 走页签条同一条命令通路（SelectTabCommand → ActivateTab → TabActivated）。
                    var target = _vm.FileViewer.Tabs.FirstOrDefault(t => !t.IsActive && t.Name == "README.md")
                        ?? _vm.FileViewer.Tabs.FirstOrDefault(t => !t.IsActive);
                    if (target is not null) _vm.FileViewer.SelectTabCommand.Execute(target);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "27c-tab-switch.probe.txt"),
                        $"active={_vm.FileViewer.ActiveTab?.Name}\n" +
                        $"activePath={_vm.FileViewer.ActiveTab?.Path}\n" +
                        $"showFiles={_vm.ShowFilesPanel}\n" +
                        FileTreeSelectionProbe());
                });
                await ShotAsync(dir, "27c-tab-switch");
                await DumpTreeAsync(dir, "27c-tab-switch");
                // 文件监听：临时 .md 打开后由磁盘改写触发 FileSystemWatcher 重载。
                var watchPath = Path.Combine(Path.GetTempPath(),
                    "coax-watch-" + Guid.NewGuid().ToString("N")[..6] + ".md");
                File.WriteAllText(watchPath, "# before\n");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.FileViewer.Open(watchPath));
                await Task.Delay(700);
                File.WriteAllText(watchPath, "# before\n\nafter-line-from-disk\n");
                await Task.Delay(1300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "27b-watch.probe.txt"),
                        $"path={watchPath}\nkind={_vm.FileViewer.Kind}\n" +
                        $"reloaded={_vm.FileViewer.MarkdownText?.Contains("after-line-from-disk") == true}\n" +
                        $"mdChars={_vm.FileViewer.MarkdownText?.Length ?? -1}\ntabs={_vm.FileViewer.Tabs.Count}\n");
                });
                await ShotAsync(dir, "27b-watch");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var tab = _vm.FileViewer.Tabs.FirstOrDefault(t =>
                        string.Equals(t.Path, watchPath, StringComparison.OrdinalIgnoreCase));
                    if (tab is not null) _vm.FileViewer.CloseTabCommand.Execute(tab);
                });
                await Task.Delay(300);
                try { File.Delete(watchPath); } catch { /* 临时文件清理尽力而为 */ }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.FileViewer.FindText = "";
                    if (_vm.FileViewer.FindOpen) _vm.FileViewer.ToggleFindCommand.Execute(null);
                });

                // ── R1 图片直传：composer 待发送条目 + ACP image block 结构 ──
                var attachPath = Path.Combine(dir, "28-attach-demo.png");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 480×300 渐变占位图：既验证 image block，也让缩略图/灯箱有可辨认内容。
                    var swatch = new Border
                    {
                        Width = 480,
                        Height = 300,
                        Background = new Avalonia.Media.LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                            GradientStops =
                            {
                                new Avalonia.Media.GradientStop(Avalonia.Media.Color.Parse("#1F6FEB"), 0),
                                new Avalonia.Media.GradientStop(Avalonia.Media.Color.Parse("#7B5CFF"), 1),
                            },
                        },
                        Child = new TextBlock
                        {
                            Text = "Coax 图片预览",
                            Foreground = Avalonia.Media.Brushes.White,
                            FontSize = 28,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                    };
                    swatch.Measure(new Size(480, 300));
                    swatch.Arrange(new Rect(0, 0, 480, 300));
                    var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                        new PixelSize(480, 300), new Vector(96, 96));
                    bitmap.Render(swatch);
                    bitmap.Save(attachPath, PngBitmapEncoderOptions.Default);
                });
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (_vm is null) return;
                    // 读盘与 Base64 在线程池上完成：必须等附加真正入队后再断言，
                    // 否则探针读到的是空队列（历史回归：count=0 / blockType=missing）。
                    await _vm.AddImageAttachmentAsync(attachPath);
                    var image = _vm.PendingImages.FirstOrDefault();
                    var block = image?.ToBlock().ToJsonString() ?? "";
                    File.WriteAllText(Path.Combine(dir, "28-image-attach.probe.txt"),
                        $"count={_vm.PendingImages.Count}\nhasPending={_vm.HasPendingImages}\n" +
                        $"countText='{_vm.ImageCountText}'\ncanSendEmptyText={_vm.CanSend}\n" +
                        $"blockType={(block.Contains("\"type\":\"image\"") ? "image" : "missing")}\n" +
                        $"mimeType={image?.MimeType}\nbytes={image?.Bytes}\nbase64Len={image?.Base64.Length}\n" +
                        $"blockHead={block[..Math.Min(48, block.Length)]}\n");
                });
                await Task.Delay(400);
                await ShotAsync(dir, "28-image-attach");
                await DumpStylesAsync(dir, "28-image-attach");

                // ── R2 C8：待发送缩略图 → 灯箱（点背景 / Esc / 关闭都可收起） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var thumb = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("thumbBtn"));
                    File.WriteAllText(Path.Combine(dir, "28b-lightbox.prep.txt"),
                        $"thumbButton={thumb is not null}\n");
                    if (thumb is not null) thumb.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                await Task.Delay(500);
                await ShotAsync(dir, "28b-image-lightbox");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var layer = global::Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(this);
                    var overlay = layer?.Children.OfType<Border>().LastOrDefault(b => b.ZIndex >= 200);
                    var close = overlay?.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("miniBtn"));
                    close?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    File.WriteAllText(Path.Combine(dir, "28b-lightbox.probe.txt"),
                        $"overlay={overlay is not null}\ncloseButton={close is not null}\n" +
                        $"overlayAfterClose={layer?.Children.OfType<Border>().Any(b => b.ZIndex >= 200)}\n");
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    foreach (var image in _vm.PendingImages.ToList()) _vm.RemoveImageCommand.Execute(image);
                });

                // ── R1 并发边界：12 个附加同时读盘，回 UI 线程后必须仍被 8 张上限截住 ──
                // 每个请求都在 await 前通过计数预检；只有入队前的复查能拦住超量加入。
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (_vm is null) return;
                    var tasks = new List<Task>();
                    for (var i = 0; i < 12; i++) tasks.Add(_vm.AddImageAttachmentAsync(attachPath));
                    await Task.WhenAll(tasks);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var n = _vm.PendingImages.Count;
                    File.WriteAllText(Path.Combine(dir, "28c-image-cap.probe.txt"),
                        $"attempted=12\ncount={n}\n" +
                        $"cap={(n == 8 ? "PASS" : "FAIL")}\n" +
                        $"countText='{_vm.ImageCountText}'\n");
                    foreach (var image in _vm.PendingImages.ToList()) _vm.RemoveImageCommand.Execute(image);
                });
                await Task.Delay(200);

                // ── C13 轨迹页签：工具调用时间线（无人调用时也要有可判定空态）──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.ShowTrajectoryTabCommand.Execute(null);
                    _vm.RefreshTrajectory();
                });
                await Task.Delay(600);
                await ShotAsync(dir, "29-trajectory");
                await DumpTreeAsync(dir, "29-trajectory");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    File.WriteAllText(Path.Combine(dir, "29-trajectory.probe.txt"),
                        $"rows={_vm.Trajectory.Count}\nhasRows={_vm.HasTrajectory}\n" +
                        $"countText='{_vm.TrajectoryCountText}'\n" +
                        "first=" + (_vm.Trajectory.FirstOrDefault() is { } t ? $"{t.Time}|{t.Title}|{t.Kind}|{t.Status}" : "") + "\n");
                });

                // ── C6 / R1 workflow 库：八个动词的按钮行 + 当前选中脚本 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowWorkbenchPanel) _vm.ToggleWorkbenchCommand.Execute(null);
                    _vm.WorkflowMainMode = true;
                    _vm.SelectedWorkflow = _vm.Workflows.FirstOrDefault();
                });
                await Task.Delay(700);
                await ShotAsync(dir, "30-workflow-library");
                await DumpStylesAsync(dir, "30-workflow-library");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var verbs = this.GetVisualDescendants().OfType<Button>()
                        .Where(b => b.IsEffectivelyVisible && b.Content is string)
                        .Select(b => (string)b.Content!)
                        .Where(s => s is "新建" or "另存为" or "重命名" or "移动" or "导入" or "导出" or "定位" or "删除")
                        .Distinct().ToList();
                    File.WriteAllText(Path.Combine(dir, "30-workflow-library.probe.txt"),
                        $"workflows={_vm.Workflows.Count}\nhasWorkflows={_vm.HasWorkflows}\n" +
                        $"selected='{_vm.SelectedWorkflow?.Name}'\n" +
                        $"verbs={string.Join(",", verbs)}\n" +
                        $"status='{_vm.WorkflowStatusText}'\n");
                });

                // ── C5 消息操作条：编辑载入 composer / 重放追加一轮 ──
                for (var i = 0; i < 20; i++)
                {
                    var busy = true;
                    await Dispatcher.UIThread.InvokeAsync(() => busy = _vm?.IsBusy ?? false);
                    if (!busy) break;
                    await Task.Delay(500);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Rows.OfType<Coax.Desktop.ViewModels.UserRow>().LastOrDefault();
                    if (row is null) return;
                    var before = _vm.Rows.Count;
                    var queuedBefore = _vm.QueuedMessages.Count;
                    _vm.EditMessageCommand.Execute(row);
                    var loaded = _vm.InputText;
                    _vm.InputText = "";
                    _vm.ReplayMessageCommand.Execute(row);
                    File.WriteAllText(Path.Combine(dir, "31-chat-actions.probe.txt"),
                        $"row='{row.Text.Replace("\n", "\\n")}'\n" +
                        $"editLoaded={loaded == row.Text}\nrowsBefore={before}\nqueuedBefore={queuedBefore}\n");
                });
                await Task.Delay(3500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var lastUser = _vm.Rows.OfType<Coax.Desktop.ViewModels.UserRow>().LastOrDefault();
                    File.WriteAllText(Path.Combine(dir, "31-chat-actions.after.txt"),
                        $"rowsAfter={_vm.Rows.Count}\nlastUser='{lastUser?.Text.Replace("\n", "\\n")}'\n" +
                        $"busy={_vm.IsBusy}\nqueuedAfter={_vm.QueuedMessages.Count}\n" +
                        $"queuedText='{_vm.QueuedMessages.FirstOrDefault()?.Text.Replace("\n", "\\n")}'\n" +
                        $"lastRowType={_vm.Rows.LastOrDefault()?.GetType().Name}\n");
                });
                await ShotAsync(dir, "31-chat-actions");

                // ── A21 Mermaid / TeX：真实 .md 走文件查看器，核对图与公式是否变成控件 ──
                var diagramPath = Path.Combine(_vm?.Cwd ?? Directory.GetCurrentDirectory(),
                    "docs", "evidence", "2026-10-21", "markdown-diagram-math.md");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!_vm.ShowFilesPanel) _vm.ToggleSidePaneCommand.Execute(null);
                    _vm.FileViewer.Open(diagramPath);
                });
                await Task.Delay(700);
                await ShotAsync(dir, "32-diagram-math");
                await DumpTreeAsync(dir, "32-diagram-math");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var views = this.GetVisualDescendants().OfType<Coax.Desktop.Controls.MarkdownView>()
                        .Where(v => v.IsEffectivelyVisible).ToList();
                    var diagrams = views.SelectMany(v => v.ProbeMermaids).ToList();
                    var formulas = views.SelectMany(v => v.ProbeMathBlocks).ToList();
                    var display = formulas.Where(f => f.Display).ToList();
                    var inlineMath = views.SelectMany(v => v.ProbeInlineMath).ToList();
                    var mdRuns = this.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.Inlines is not null)
                        .SelectMany(t => t.Inlines!.OfType<Avalonia.Controls.Documents.Run>())
                        .Where(r => r.Classes.Contains("mdMath")).ToList();

                    string Detail(Coax.Desktop.Controls.MarkdownView.MermaidProbe v)
                    {
                        var src = (v.Source ?? "").TrimStart();
                        return src.StartsWith("flowchart", StringComparison.Ordinal)
                            ? $"flowchart nodes={v.NodeCount} edges={v.EdgeCount} nodeLabels=[{v.NodeLabels}] edgeLabels=[{v.EdgeLabels}]"
                            : $"sequence participants={v.ParticipantCount} labels=[{v.ParticipantLabels}] messages={v.MessageCount} messageLabels=[{v.MessageLabels}]";
                    }

                    var flow = diagrams.Cast<Coax.Desktop.Controls.MarkdownView.MermaidProbe?>()
                        .FirstOrDefault(d => d is { } v && (v.Source ?? "").TrimStart().StartsWith("flowchart", StringComparison.Ordinal));
                    var seq = diagrams.Cast<Coax.Desktop.Controls.MarkdownView.MermaidProbe?>()
                        .FirstOrDefault(d => d is { } v && (v.Source ?? "").TrimStart().StartsWith("sequenceDiagram", StringComparison.Ordinal));
                    var flowOk = flow is { } f && f.NodeCount == 5 && f.EdgeCount == 4 &&
                                 f.EdgeLabels.Contains("是") && f.EdgeLabels.Contains("否") &&
                                 f.NodeLabels.Contains("已确认?") && f.NodeLabels.Contains("追问");
                    var seqOk = seq is { } s && s.ParticipantCount == 2 && s.MessageCount == 3 &&
                                !s.ParticipantLabels.Contains("R-");

                    var frac = display.Cast<Coax.Desktop.Controls.MarkdownView.MathProbe?>()
                        .FirstOrDefault(m => m is { } v && (v.Latex ?? "").Contains("sqrt", StringComparison.Ordinal));
                    var sum = display.Cast<Coax.Desktop.Controls.MarkdownView.MathProbe?>()
                        .FirstOrDefault(m => m is { } v && (v.Latex ?? "").Contains("sum", StringComparison.Ordinal));
                    var fracOk = frac is { } fr && fr.Layout.Contains("F(K0.88(") &&
                                 fr.Layout.Contains("Q(K1(") && fr.Layout.Contains("T(ab)") &&
                                 fr.Layout.Contains("T(≥)") && fr.Layout.Contains("/K0.88(R(T(2)))");
                    var sumOk = sum is { } su && su.Layout.Contains("B(T(Σ),^K0.7(R(T(n))),_K0.7(") &&
                                su.Layout.Contains("T(i),T(=),F(") && su.Layout.Contains("T(2)))");
                    var inlineOk = inlineMath.Count == 3 && inlineMath.All(m => m.Layout.Length > 0) && mdRuns.Count == 0;

                    File.WriteAllText(Path.Combine(dir, "32-diagram-math.probe.txt"),
                        $"path={diagramPath}\nexists={File.Exists(diagramPath)}\n" +
                        $"mermaid={diagrams.Count}\nmermaidBounds={string.Join(" | ", diagrams.Select(d => d.Bounds.ToString()))}\n" +
                        $"mermaidSource={string.Join(" | ", diagrams.Select(d => (d.Source ?? "").Split('\n')[0]))}\n" +
                        $"mermaidDetail={string.Join(" | ", diagrams.Select(Detail))}\n" +
                        $"mermaidAssert=flowchart:{(flowOk ? "OK" : "FAIL")},sequence:{(seqOk ? "OK" : "FAIL")}\n" +
                        $"math={display.Count}\nmathBounds={string.Join(" | ", display.Select(f => f.Bounds.ToString()))}\n" +
                        $"mathLatex={string.Join(" | ", display.Select(f => (f.Latex ?? "").Replace("\n", " ")))}\n" +
                        $"mathLayout={string.Join(" | ", display.Select(f => f.Layout))}\n" +
                        $"mathMetrics={string.Join(" | ", display.Select(f => f.Metrics))}\n" +
                        $"mathAssert=fraction:{(fracOk ? "OK" : "FAIL")},sum:{(sumOk ? "OK" : "FAIL")}\n" +
                        $"inlineMath={inlineMath.Count}\ninlineMathLayout={string.Join(" | ", inlineMath.Select(m => m.Layout))}\n" +
                        $"inlineMathLatex={string.Join(" | ", inlineMath.Select(m => m.Latex))}\n" +
                        $"mdMathRuns={mdRuns.Count}\ninlineAssert={(inlineOk ? "OK" : "FAIL")}\n");
                });

                // 行内公式在文档末尾：滚到底再拍一张，肉眼可核对上下标不是「点」。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (this.GetVisualDescendants().OfType<ScrollViewer>()
                        .FirstOrDefault(s => s.Name == "MarkdownScroll") is { } sv)
                        sv.ScrollToEnd();
                });
                await Task.Delay(500);
                await ShotAsync(dir, "32b-diagram-math-inline");

                // ── B3 预设 mcpServers：隔离 home 写真 agents.json → 选中 demo 预设 → 核对真实 session/new 下发清单 ──
                var b3Home = Coax.AgentProtocol.SharedConfig.Home;
                var b3Isolated = Environment.GetEnvironmentVariable("CHATACP_HOME") is { Length: > 0 };
                var b3Agents = Path.Combine(b3Home, "agents.json");
                var b3Command = Program.AgentPath;
                if (b3Command is null && Program.UseMockAgent)
                {
                    try { b3Command = Program.ResolveMockAgent(); }
                    catch (Exception) { b3Command = null; }
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (!b3Isolated)
                    {
                        // 没有隔离 home 时绝不改写用户 ~/.chatacp/agents.json。
                        File.WriteAllText(Path.Combine(dir, "33-mcp-servers.probe.txt"),
                            $"isolatedHome=false\nhome={b3Home}\nresult=SKIPPED（未设置 CHATACP_HOME，拒绝写用户配置）\n");
                        return;
                    }

                    Directory.CreateDirectory(b3Home);
                    var fixture = new JsonObject
                    {
                        ["defaultAgent"] = "demo",
                        ["mcpServers"] = new JsonObject
                        {
                            ["shared-kb"] = new JsonObject
                            {
                                ["type"] = "http",
                                ["url"] = "https://kb.example/mcp",
                                ["headers"] = new JsonObject { ["Authorization"] = "Bearer t" },
                            },
                        },
                        ["agents"] = new JsonObject
                        {
                            ["demo"] = new JsonObject
                            {
                                ["command"] = b3Command ?? "demo",
                                ["args"] = new JsonArray(),
                                ["mcpServers"] = new JsonObject
                                {
                                    ["local-fs"] = new JsonObject
                                    {
                                        ["command"] = "node",
                                        ["args"] = new JsonArray("fs.js", "--root", "."),
                                        ["env"] = new JsonObject { ["ROOT"] = "." },
                                    },
                                    ["shared"] = "shared-kb",
                                    ["inline"] = "https://inline.example/mcp",
                                },
                            },
                            ["demo2"] = new JsonObject
                            {
                                ["command"] = "demo2",
                                ["mcpServers"] = new JsonArray
                                {
                                    (JsonNode)new JsonObject
                                    {
                                        ["name"] = "arr-stdio",
                                        ["type"] = "stdio",
                                        ["command"] = "uvx",
                                        ["args"] = new JsonArray("mcp"),
                                    },
                                },
                            },
                        },
                    };
                    if (File.Exists(b3Agents)) agentsBackup = File.ReadAllText(b3Agents);
                    agentsBackupPath = b3Agents;
                    File.WriteAllText(b3Agents, fixture.ToJsonString(
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

                    // 真链路：重新读取 agents.json → 选中 demo 预设（OnSelectedAgentChanged 会重启会话）→ session/new 带上预设 MCP。
                    _vm.ReloadAgentsCommand.Execute(null);
                    _vm.SelectedAgent = _vm.AgentOptions.FirstOrDefault(p => p.Id == "demo");
                    _vm.NoteUi("B3 取证：已选中 demo 预设并重启会话");
                });
                // 等新的 session/new 真正回来（最多 10s），而不是固定睡一段时间。
                var b3Before = 0;
                await Dispatcher.UIThread.InvokeAsync(() =>
                    b3Before = _vm?.Diagnostics.Count(d => d.Text.Contains("session/new", StringComparison.Ordinal)) ?? 0);
                for (var i = 0; i < 20; i++)
                {
                    await Task.Delay(500);
                    var now = 0;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        now = _vm?.Diagnostics.Count(d => d.Text.Contains("session/new", StringComparison.Ordinal)) ?? 0);
                    if (now > b3Before) break;
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var presets = _vm.AgentOptions.ToList();
                    var demo = presets.FirstOrDefault(p => p.Id == "demo");
                    var demo2 = presets.FirstOrDefault(p => p.Id == "demo2");
                    string Name(JsonObject o) => o["name"]?.GetValue<string>() ?? "?";
                    string Shape(JsonObject o) => Name(o) + ":" + (o["type"]?.GetValue<string>() ?? "?");
                    var localFs = demo?.McpServers.FirstOrDefault(s => Name(s) == "local-fs");
                    var shared = demo?.McpServers.FirstOrDefault(s => Name(s) == "shared-kb");

                    var newLines = _vm.Diagnostics.Select(d => d.Text)
                        .Where(t => t.Contains("session/new", StringComparison.Ordinal)).ToList();
                    // Diagnostics 是 Insert(0)：第一条才是最新一次 session/new。
                    var sessionLine = newLines.FirstOrDefault() ?? "<missing>";
                    var marker = sessionLine.IndexOf("mcpServers=", StringComparison.Ordinal);
                    var payload = new List<string>();
                    var payloadCount = -1;
                    if (marker >= 0)
                    {
                        var tail = sessionLine[(marker + "mcpServers=".Length)..];
                        var open = tail.IndexOf('[');
                        var close = tail.IndexOf(']');
                        if (open > 0) int.TryParse(tail[..open], out payloadCount);
                        if (open >= 0 && close > open)
                        {
                            payload = tail[(open + 1)..close]
                                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .ToList();
                        }
                    }

                    var presetNames = (demo?.McpServers ?? []).Select(Name).ToList();
                    var summary = _vm.McpSessionSummary;
                    var summaryCount = -1;
                    var countMarker = summary.IndexOf("builtin+preset=", StringComparison.Ordinal);
                    if (countMarker >= 0)
                    {
                        var tail = summary[(countMarker + "builtin+preset=".Length)..];
                        var close = tail.IndexOf(')');
                        int.TryParse(close > 0 ? tail[..close] : tail, out summaryCount);
                    }

                    var namesPresent = presetNames.Count == 3 && presetNames.All(payload.Contains);
                    var countMatches = payloadCount > 0 && payloadCount == payload.Count && payloadCount == summaryCount;
                    var ok = b3Isolated && demo is not null && namesPresent && countMatches &&
                             sessionLine.Contains("mcpServers=", StringComparison.Ordinal);

                    File.WriteAllText(Path.Combine(dir, "33-mcp-servers.probe.txt"),
                        $"home={b3Home}\nisolatedHome={b3Isolated}\nagentsPath={b3Agents}\n" +
                        $"defaultAgent=demo\npresets={string.Join(",", presets.Select(p => p.Id))}\n" +
                        $"selectedAgent={_vm.SelectedAgent?.Id}\n" +
                        $"demo.servers={string.Join(",", demo?.McpServers.Select(Shape) ?? [])}\n" +
                        $"demo.localFs.args={string.Join(",", localFs?["args"]?.AsArray().Select(a => a?.GetValue<string>()) ?? [])}\n" +
                        $"demo.localFs.env={localFs?["env"]?.ToJsonString()}\n" +
                        $"demo.shared.url={shared?["url"]?.GetValue<string>()}\n" +
                        $"demo.shared.headers={shared?["headers"]?.ToJsonString()}\n" +
                        $"demo2.servers={string.Join(",", demo2?.McpServers.Select(Shape) ?? [])}\n" +
                        $"session.newLines={newLines.Count}\n" +
                        $"session.summary={summary}\n" +
                        $"session.line={sessionLine}\n" +
                        $"session.payload={string.Join(",", payload)}\n" +
                        $"session.payloadCount={payloadCount}\n" +
                        $"session.presetNamesPresent={namesPresent}\n" +
                        $"session.countMatchesSummary={countMatches}\n" +
                        $"assert={(ok ? "OK" : "FAIL")}\n");
                });

                // ── B4 审批策略：confirmPolicy / confirmPatterns 三态匹配（deny 优先） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var rules = (JsonArray)JsonNode.Parse("""
                    ["allow:*", "deny:re:.*\\.env$", "ask:terminal*", "deny:*rm -rf*"]
                    """)!;
                    var policy = ChatACP.WorkerServer.Core.Workers.ConfirmPolicy.Parse("ask", rules);
                    string Run(string title, string kind, string? path) =>
                        string.Join(":", policy.Explain(title, kind, path));
                    File.WriteAllText(Path.Combine(dir, "34-confirm-policy.probe.txt"),
                        $"live={_vm?.ConfirmPolicySummary}\n" +
                        $"live.explain={(_vm is null ? "<null>" : string.Join(",", _vm.ExplainPermission("删除过期的 mock-obsolete.log", "delete", null)))}\n" +
                        $"fixture.rules={policy.RuleCount}\n" +
                        $"allow.read={Run("ReadFile", "read", @"D:\ws\a.cs")}\n" +
                        $"deny.env.Wins={Run("Write", "write", @"D:\ws\app.env")}\n" +
                        $"ask.terminal={Run("Terminal", "shell", null)}\n" +
                        $"deny.rmrf={Run("Bash", "shell", "rm -rf /tmp/x")}\n" +
                        $"default={Run("Write", "write", @"D:\ws\a.cs")}\n");
                });

                // ── G1 Validation：tasks.json 语义（JSONC/dependsOn/env/变量/process）+ 两种源 ──
                var ws = Path.Combine(dir, "validation-ws");
                Directory.CreateDirectory(Path.Combine(ws, ".vscode"));
                File.WriteAllText(Path.Combine(ws, ".vscode", "tasks.json"), """
                {
                  // JSONC 注释与尾逗号都要容忍
                  "version": "2.0.0",
                  "tasks": [
                    { "label": "prep", "type": "shell", "command": "echo PREP> ${workspaceFolder}\\prep.marker",
                      "options": { "env": { "PREP_TOKEN": "ok" } }, },
                    { "label": "echo-env", "type": "shell",
                      "command": "if exist \"${workspaceFolder}\\prep.marker\" (echo ORDER-OK WS=${workspaceFolder}) else (echo ORDER-MISSING)",
                      "dependsOn": ["prep"], },
                    { "label": "tool", "type": "process", "command": "cmd",
                      "args": ["/c", "echo", "PROCESS-OK"], },
                  ],
                }
                """);
                var runner = new Coax.Desktop.Services.TaskRunner(ws);
                var defs = runner.List();
                var dependsRun = await runner.RunAsync("echo-env", new Coax.Desktop.Services.TaskRunOptions(8000, 4096));
                var processRun = await runner.RunAsync("tool", new Coax.Desktop.Services.TaskRunOptions(8000, 4096));
                var truncRun = await runner.RunCommandAsync("echo ABCDEFGHIJ",
                    new Coax.Desktop.Services.TaskRunOptions(8000, 4));
                var timeoutRun = await runner.RunCommandAsync("ping -n 8 127.0.0.1",
                    new Coax.Desktop.Services.TaskRunOptions(600, 0));
                var scriptValidation = await new Coax.Desktop.Services.ValidationSettings(
                    true, "script", "", "echo VALIDATION-OK", 8000, 4096).RunAsync(ws);
                var taskValidation = await new Coax.Desktop.Services.ValidationSettings(
                    true, "task", "echo-env", "", 8000, 4096).RunAsync(ws);
                var disabledValidation = await new Coax.Desktop.Services.ValidationSettings(
                    false, "script", "", "echo NOPE", 8000, 4096).RunAsync(ws);

                // 顶层自动化页的「提醒 / 验证 / git 快照」抽屉。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.OpenAutomationCommand.Execute(null);
                    if (_vm.AutomationPage is { } page) page.ToolsOpen = true;
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.AutomationPanel.ValidationEnabled = true;
                    _vm.AutomationPanel.ValidationSource = "script";
                    _vm.AutomationPanel.ValidationScript = "echo VALIDATION-UI-OK";
                    _vm.AutomationPanel.ValidationTimeoutMs = 8000;
                    _vm.AutomationPanel.ValidationMaxLogBytes = 4096;
                    _vm.AutomationPanel.RunValidationCommand.Execute(null);
                });
                await Task.Delay(1500);
                await ShotAsync(dir, "35-validation");
                await DumpTreeAsync(dir, "35-validation");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "35-validation.probe.txt"),
                        "tasks=" + string.Join(",", defs.Select(d => $"{d.Label}/{d.Type}/dep=[{string.Join("|", d.DependsOn)}]/env=[{string.Join("|", d.Env.Select(kv => kv.Key + "=" + kv.Value))}]")) + "\n" +
                        $"depends.ok={dependsRun.Ok}\ndepends.output='{dependsRun.Output.Trim()}'\n" +
                        $"depends.orderOk={dependsRun.Output.Contains("ORDER-OK")}\n" +
                        $"depends.hasWs={dependsRun.Output.Contains(ws)}\n" +
                        $"process.ok={processRun.Ok}\nprocess.output='{processRun.Output.Trim()}'\n" +
                        $"truncated='{truncRun.Output.Replace("\n", "\\n")}'\n" +
                        $"truncMarked={truncRun.Output.Contains("已截断")}\n" +
                        $"timeout.ok={timeoutRun.Ok}\ntimeout.error='{timeoutRun.Error}'\n" +
                        $"scriptValidation.ok={scriptValidation.Ok}\nscriptValidation.detail='{scriptValidation.Detail}'\n" +
                        $"scriptValidation.out='{scriptValidation.Output.Trim()}'\n" +
                        $"taskValidation.ok={taskValidation.Ok}\ntaskValidation.detail='{taskValidation.Detail}'\n" +
                        $"taskValidation.out='{taskValidation.Output.Trim()}'\n" +
                        $"disabled.ok={disabledValidation.Ok}\ndisabled.detail='{disabledValidation.Detail}'\n" +
                        $"ui.source={_vm?.AutomationPanel.ValidationSource}\n" +
                        $"ui.output='{_vm?.AutomationPanel.ValidationOutput.Replace("\n", "\\n")}'\n");
                });

                // ── R8 cron 提醒：逐条入列可见，点「填入输入框」才覆盖草稿 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.InputText = "客户草稿";
                    _vm.AutomationPanel.AddReminder(new Coax.Desktop.Services.CronJob(
                        "shot-a", "*/5 * * * *", "提醒 A：检查夜间构建", true, null, null));
                    _vm.AutomationPanel.AddReminder(new Coax.Desktop.Services.CronJob(
                        "shot-b", "*/5 * * * *", "提醒 B：复核未合并的 PR", true, null, null));
                    _vm.AutomationPanel.SelectedReminder = _vm.AutomationPanel.Reminders[^1];
                    _vm.AutomationPanel.ApplyReminderCommand.Execute(null);
                });
                await Task.Delay(600);
                await ShotAsync(dir, "35b-cron-reminders");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var panel = _vm?.AutomationPanel;
                    File.WriteAllText(Path.Combine(dir, "35b-cron-reminders.probe.txt"),
                        $"count={panel?.Reminders.Count}\n" +
                        "items=" + string.Join(" | ", panel?.Reminders.Select(r => $"{r.JobId}:{r.StateText}") ?? []) + "\n" +
                        $"input='{_vm?.InputText}'\n" +
                        $"appliedA={panel?.Reminders.FirstOrDefault(r => r.JobId == "shot-a")?.Applied}\n" +
                        $"appliedB={panel?.Reminders.FirstOrDefault(r => r.JobId == "shot-b")?.Applied}\n");
                    panel?.ClearRemindersCommand.Execute(null);
                    _vm!.InputText = "";
                });

                // ── A19 登录 / 鉴权：initialize.authMethods → ACP authenticate（mock 登录演练） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSettingsCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.AuthenticateCommand.Execute(_vm.AuthMethods.FirstOrDefault()));
                await Task.Delay(800);
                await ShotAsync(dir, "36-auth");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "36-auth.probe.txt"),
                        $"methods={_vm?.AuthMethods.Count}\n" +
                        "methodLabels=" + string.Join(" | ", _vm?.AuthMethods.Select(m => m.Label) ?? []) + "\n" +
                        $"status='{_vm?.AuthStatus}'\n" +
                        $"settingsOpen={_vm?.SettingsOpen}\n");
                });
                // 设置卡片：所有分段必须留在卡片边框内（此前字体段会落到圆角外）。
                var settingsProbe = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var card = FindNamed<Border>("SettingsCard");
                    var scroll = FindNamed<ScrollViewer>("SettingsScroll");
                    settingsProbe.Add(card is null
                        ? "card=<missing>"
                        : $"card=[{card.Bounds.X:0.#},{card.Bounds.Y:0.#} {card.Bounds.Width:0.#}x{card.Bounds.Height:0.#}]");
                    settingsProbe.Add(scroll is null
                        ? "scroll=<missing>"
                        : $"scroll=[{scroll.Bounds.X:0.#},{scroll.Bounds.Y:0.#} {scroll.Bounds.Width:0.#}x{scroll.Bounds.Height:0.#}] " +
                          $"viewport={scroll.Viewport.Width:0.#}x{scroll.Viewport.Height:0.#} " +
                          $"extent={scroll.Extent.Width:0.#}x{scroll.Extent.Height:0.#} offsetY={scroll.Offset.Y:0.#}");
                    scroll?.ScrollToEnd();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var card = FindNamed<Border>("SettingsCard");
                    var scroll = FindNamed<ScrollViewer>("SettingsScroll");
                    if (card is not null && scroll is not null)
                    {
                        var cardBottom = (card.TranslatePoint(new Point(0, card.Bounds.Height), this) ?? default).Y;
                        var maxBottom = 0.0;
                        foreach (var child in scroll.GetVisualDescendants().OfType<Control>())
                        {
                            if (!child.IsEffectivelyVisible) continue;
                            var point = child.TranslatePoint(new Point(0, child.Bounds.Height), this);
                            if (point is null) continue;
                            maxBottom = Math.Max(maxBottom, point.Value.Y);
                        }
                        settingsProbe.Add($"cardBottom={cardBottom:0.#}");
                        settingsProbe.Add($"maxChildBottom={maxBottom:0.#}");
                        settingsProbe.Add($"insideCard={maxBottom <= cardBottom + 0.5}");
                        settingsProbe.Add($"offsetYAfterScroll={scroll.Offset.Y:0.#}");
                        settingsProbe.Add($"scrollable={scroll.Extent.Height > scroll.Viewport.Height + 0.5}");
                        var cardRight = (card.TranslatePoint(new Point(card.Bounds.Width, 0), this) ?? default).X;
                        var maxRight = 0.0;
                        foreach (var child in scroll.GetVisualDescendants().OfType<Control>())
                        {
                            if (!child.IsEffectivelyVisible) continue;
                            var point = child.TranslatePoint(new Point(child.Bounds.Width, 0), this);
                            if (point is null) continue;
                            maxRight = Math.Max(maxRight, point.Value.X);
                        }
                        settingsProbe.Add($"cardRight={cardRight:0.#}");
                        settingsProbe.Add($"maxChildRight={maxRight:0.#}");
                        settingsProbe.Add($"insideCardX={maxRight <= cardRight + 0.5}");
                    }
                    File.WriteAllText(Path.Combine(dir, "36-auth-settings.probe.txt"),
                        string.Join("\n", settingsProbe) + "\n");
                });
                await ShotAsync(dir, "36b-settings-bottom");
                await DumpTreeAsync(dir, "36b-settings-bottom");

                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));

                // ── C1 setPrimaryCreateLock：锁上后 primary 新建被拒（不写用户配置） ──
                var workersBefore = await Dispatcher.UIThread.InvokeAsync(() => _vm?.Workers.Count ?? -1);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ApplyPrimaryCreateLock(true, persist: false));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CreateWorkerCommand.Execute(null));
                await Task.Delay(900);
                await ShotAsync(dir, "37-create-lock");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var lockLine = _vm?.Diagnostics.Select(d => d.Text)
                        .FirstOrDefault(t => t.Contains("setPrimaryCreateLock", StringComparison.Ordinal)) ?? "<missing>";
                    File.WriteAllText(Path.Combine(dir, "37-create-lock.probe.txt"),
                        $"lock={_vm?.PrimaryCreateLock}\ntext='{_vm?.PrimaryCreateLockText}'\n" +
                        $"workersBefore={workersBefore}\nworkersAfter={_vm?.Workers.Count}\n" +
                        $"log='{lockLine}'\n");
                    _vm?.ApplyPrimaryCreateLock(false, persist: false);
                });

                // ── C4 worker 会话历史：磁盘列表按 worker sessionId 过滤，并可挂回复用 ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    if (_vm.Workers.Count == 0) _vm.CreateWorkerCommand.Execute(null);
                    else _vm.SelectedWorker = _vm.Workers[0];
                });
                await Task.Delay(3000);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.SelectedWorker ??= _vm.Workers.FirstOrDefault();
                    _vm.OpenWorkerHistoryCommand.Execute(null);
                });
                await Task.Delay(1200);
                var diskSessions = ChatACP.WorkerServer.Core.Acp.GrokSessionDisk.ListSessions(
                    _vm?.Cwd ?? Directory.GetCurrentDirectory(), null).Sessions;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null || diskSessions.Count == 0) return;
                    var s = diskSessions[0];
                    _vm.LoadSessionCommand.Execute(new SessionListItem(s.SessionId, s.Title ?? "(未命名会话)",
                        "", s.NumMessages, s.ModelId));
                });
                await Task.Delay(2500);
                // 挂回后重新打开 worker 历史：新会话已进入该 worker 的已知集合，
                // 列表应只显示 1 条（磁盘 37 条中按 sessionId 过滤）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null || diskSessions.Count == 0) return;
                    _vm.CloseOverlaysCommand.Execute(null);
                    _vm.OpenWorkerHistoryCommand.Execute(null);
                });
                await Task.Delay(1500);
                await ShotAsync(dir, "38-worker-history");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var loadLine = _vm?.Diagnostics.Select(d => d.Text)
                        .FirstOrDefault(t => t.Contains("已载入会话", StringComparison.Ordinal)) ?? "<missing>";
                    File.WriteAllText(Path.Combine(dir, "38-worker-history.probe.txt"),
                        $"worker='{_vm?.SelectedWorker?.Id}'\nhistoryTitle='{_vm?.HistoryTitle}'\n" +
                        $"scope='{_vm?.HistoryScopeText}'\nscopeVisible={_vm?.IsWorkerHistory}\n" +
                        $"visibleSessions={_vm?.Sessions.Count}\ndiskSessions={diskSessions.Count}\n" +
                        $"tabs={_vm?.WorkerSessionTabs.Count}\nlog='{loadLine}'\n");
                });

                // ── R2 快捷键面（Ctrl+/ 浮层） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.CloseOverlaysCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleShortcutsCommand.Execute(null));
                await Task.Delay(500);
                await ShotAsync(dir, "39-shortcuts");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "39-shortcuts.probe.txt"),
                        $"count={_vm?.ShortcutList.Count}\nopen={_vm?.ShortcutsOpen}\n" +
                        "rows=" + string.Join(" | ", _vm?.ShortcutList.Select(r => r.Keys + "=" + r.Action) ?? []) + "\n");
                    _vm?.ToggleShortcutsCommand.Execute(null);
                });

                // ── C16：Ctrl+Shift+F 全局落到文件树筛选框（不是只有终端内生效） ──
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.CloseOverlaysCommand.Execute(null);
                    if (_vm is not null)
                    {
                        _vm.SidePaneOpen = false;
                        _vm.TerminalOpen = false;
                        _vm.InspectorOpen = false;
                    }
                    this.Focus();
                });
                await Task.Delay(350);
                var c16Handled = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs
                    {
                        RoutedEvent = KeyDownEvent,
                        Key = Key.F,
                        KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
                        Source = this,
                    };
                    this.RaiseEvent(args);
                    c16Handled = args.Handled;
                });
                await Task.Delay(700);
                await ShotAsync(dir, "39b-filetree-search");
                var filterDiagnostics = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var panels = this.GetVisualDescendants().OfType<Views.FileTreePanel>().ToList();
                    var boxes = this.GetVisualDescendants().OfType<TextBox>()
                        .Where(t => t.Name == "FtFilter").ToList();
                    filterDiagnostics.Add($"panels={panels.Count} visible=" +
                        string.Join(",", panels.Select(p => p.IsEffectivelyVisible)));
                    filterDiagnostics.Add($"filters={boxes.Count} " + string.Join(",",
                        boxes.Select(b => $"vis={b.IsEffectivelyVisible}/focusable={b.Focusable}/attached={b.IsAttachedToVisualTree()}/focused={b.IsFocused}")));
                    var target = boxes.FirstOrDefault(b => b.IsEffectivelyVisible) ?? boxes.FirstOrDefault();
                    filterDiagnostics.Add($"target={(target is null ? "none" : "found")}");
                    if (target is not null)
                    {
                        filterDiagnostics.Add($"focus0={target.Focus()}");
                        filterDiagnostics.Add($"isFocusedNow={target.IsFocused}");
                    }
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                    var filter = this.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Name == "FtFilter");
                    var ok = c16Handled && ReferenceEquals(focused, filter) && _vm?.ShowFilesPanel == true;
                    File.WriteAllText(Path.Combine(dir, "39b-filetree-search.probe.txt"),
                        $"handled={c16Handled}\nfocusedName={(focused as Control)?.Name}\n" +
                        $"focusedIsFilter={ReferenceEquals(focused, filter)}\n" +
                        $"filesOpen={_vm?.ShowFilesPanel}\nshortcutListed={_vm?.ShortcutList.Any(s => s.Keys == "Ctrl+Shift+F")}\n" +
                        string.Join("\n", filterDiagnostics) + "\n" +
                        $"assert={(ok ? "OK" : "FAIL")}\n");
                });

                // ── 52 自动化任务顶层页 + Ctrl+P 快速打开（2026-12-02 新增面） ──
                // 夹具只写隔离 home（CHATACP_HOME 指向 shot/home），收尾逐条删除。
                var qaRoot = "";
                var qaProbe = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    qaRoot = _vm.Cwd;
                    _vm.CloseOverlaysCommand.Execute(null);
                    AutomationService.UpsertJob("shot-qa-daily", "每日会话摘要", "0 9 * * *",
                        "汇总昨天的提交，产出三条要点", qaRoot, enabled: true);
                    AutomationService.UpsertJob("shot-qa-weekly", "每周依赖巡检", "30 18 * * 5",
                        "检查依赖更新并列出风险项", qaRoot, enabled: false);
                    // 入口按钮走它自己的 Command 绑定（Button.OnClick 的同一路径），
                    // 覆盖「控件 → 绑定 → 命令」；OS 级指针投递在隐藏桌面不可用（见文档「未验证」）。
                    var nav = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("automationNav") &&
                                             Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "automationNavBtn");
                    var rail = this.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("automationRailBtn"));
                    var entry = nav is { IsEffectivelyVisible: true } ? nav : rail;
                    qaProbe.Add($"navButton={nav is not null} navVisible={nav?.IsEffectivelyVisible} " +
                        $"navCommand={nav?.Command is not null} railCommand={rail?.Command is not null} " +
                        $"railVisible={rail?.IsEffectivelyVisible} " +
                        $"entry={(ReferenceEquals(entry, nav) ? "nav" : "rail")}");
                    entry?.Command?.Execute(entry.CommandParameter);
                });
                await Task.Delay(900);
                await ShotAsync(dir, "52a-automation-page");
                await DumpTreeAsync(dir, "52a-automation-page");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm?.AutomationPage is not { } page)
                    {
                        qaProbe.Add("page=<missing>");
                        return;
                    }
                    var host = this.FindControl<Control>("AutomationPageHost");
                    qaProbe.Add($"open={_vm.AutomationPageOpen} " +
                        $"host={(host is null ? "<missing>" : $"visible={host.IsEffectivelyVisible} bounds=[{host.Bounds.X:0.#},{host.Bounds.Y:0.#} {host.Bounds.Width:0.#}x{host.Bounds.Height:0.#}]")}");
                    qaProbe.Add($"tasks={page.Tasks.Count} enabled={page.EnabledCount} paused={page.PausedCount} countText='{page.CountText}'");
                    qaProbe.Add("rows=" + string.Join(" | ", page.Tasks.Select(t => $"{t.Name}/{t.EnabledText}/{t.WorkspaceName}")));
                    qaProbe.Add($"badge={_vm.AutomationTaskCount}/{_vm.AutomationTaskCountText} railBadge={_vm.HasAutomationBadge}");
                    qaProbe.Add($"filters={string.Join(",", page.Filters)} filter={page.FilterIndex}");
                    var filters = this.GetVisualDescendants().OfType<ListBox>()
                        .FirstOrDefault(l => l.Classes.Contains("filterBox"));
                    var chip = filters?.ContainerFromIndex(filters.SelectedIndex) as ListBoxItem;
                    var chipCp = chip?.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();
                    qaProbe.Add($"filterStyle item={chip?.Background} cp={chipCp?.Background}");
                });

                await Dispatcher.UIThread.InvokeAsync(() => _vm?.AutomationPage?.NewTaskCommand.Execute(null));
                await Task.Delay(450);
                await ShotAsync(dir, "52b-automation-inline-new");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm?.AutomationPage is not { } page) return;
                    qaProbe.Add($"inlineNew open={page.HasInlineEdit} editing='{page.EditingId}' " +
                        $"name='{page.DraftName}' enabled={page.DraftEnabled} " +
                        $"workspaces={page.WorkspaceChoices.Count} cron='{page.DraftCron}'");
                    page.DraftName = "shot 新建任务";
                    page.DraftPrompt = "整理今天的构建失败并给出修复建议";
                    page.DraftRepeatIndex = 1;
                    page.DraftTime = "08:30";
                    page.SaveCommand.Execute(null);
                    qaProbe.Add($"afterSave open={page.HasInlineEdit} status='{page.StatusText}' jobs={AutomationService.AllJobs.Count}");
                    qaProbe.Add($"savedCron={AutomationService.AllJobs.FirstOrDefault(j => j.Name == "shot 新建任务")?.Cron}");
                    page.FilterIndex = 1;
                    qaProbe.Add($"pausedFilter={page.Tasks.Count} empty={page.IsEmpty}");
                    page.SearchText = "依赖";
                    qaProbe.Add($"search='依赖' hits={page.Tasks.Count} first='{page.Tasks.FirstOrDefault()?.Name}'");
                    page.SearchText = "";
                    page.FilterIndex = 0;
                    page.CancelEditCommand.Execute(null);
                    _vm.CloseAutomationPageCommand.Execute(null);
                    qaProbe.Add($"pageClosed={!_vm.AutomationPageOpen}");
                });

                // Esc 分层：行内编辑先收起，页面保留；再按 Esc 关整页。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenAutomationCommand.Execute(null));
                await Task.Delay(350);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.AutomationPage?.NewTaskCommand.Execute(null));
                await Task.Delay(350);
                var esc1 = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape, Source = this };
                    this.RaiseEvent(args);
                    esc1 = args.Handled;
                });
                await Task.Delay(300);
                var esc2 = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    qaProbe.Add($"esc1 handled={esc1} inline={_vm?.AutomationPage?.HasInlineEdit} page={_vm?.AutomationPageOpen}");
                    var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape, Source = this };
                    this.RaiseEvent(args);
                    esc2 = args.Handled;
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    qaProbe.Add($"esc2 handled={esc2} page={_vm?.AutomationPageOpen}"));

                // 索引预建（真实工作区）：首次构建耗时单独记，面板打开时走秒开路径。
                var qpProbe = new List<string>();
                var buildSw = Stopwatch.StartNew();
                var qpReady = new ManualResetEventSlim(false);
                QuickOpenService.EnsureBuilt(qaRoot, () => qpReady.Set());
                var qpBuilt = qpReady.Wait(TimeSpan.FromSeconds(20));
                buildSw.Stop();
                // 模拟用户刚看过 MainWindow.axaml：最近列表里它应当排最前。
                QuickOpenService.Touch(qaRoot, "desktop/Coax.Desktop/Views/MainWindow.axaml");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.CloseOverlaysCommand.Execute(null);
                    this.Focus();
                });
                await Task.Delay(250);
                var qpHandled = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs
                    {
                        RoutedEvent = KeyDownEvent,
                        Key = Key.P,
                        KeyModifiers = KeyModifiers.Control,
                        Source = this,
                    };
                    this.RaiseEvent(args);
                    qpHandled = args.Handled;
                });
                await Task.Delay(450);
                await ShotAsync(dir, "52c-quick-open");
                await DumpTreeAsync(dir, "52c-quick-open");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var q = _vm?.QuickOpen;
                    var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                    qpProbe.Add($"indexBuilt={qpBuilt} buildMs={buildSw.Elapsed.TotalMilliseconds:0} " +
                        $"ctrlPHandled={qpHandled} open={q?.IsOpen} loading={q?.Loading}");
                    qpProbe.Add($"focus='{(focused as Control)?.Name}' results={q?.Results.Count} status='{q?.StatusText}'");
                    qpProbe.Add("first=" + string.Join(" | ", q?.Results.Take(4).Select(r => $"{r.Name}@{r.Directory}/s{r.Score}/recent={r.Recent}") ?? []));
                    if (q is not null) q.Query = "MainWindow";
                });
                await Task.Delay(700);
                await ShotAsync(dir, "52d-quick-open-query");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var list = this.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "ResultsList");
                    var row = list?.ContainerFromIndex(list.SelectedIndex) as ListBoxItem;
                    var cp = row?.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();
                    qpProbe.Add($"rowStyle idx={list?.SelectedIndex} classes='{string.Join(",", row?.Classes ?? [])}' " +
                        $"item={row?.Background} cp={cp?.Background}");
                    foreach (var key in new[] { "CoaxAccent", "CoaxAccent20", "CoaxAccent32", "CoaxFg16", "CoaxPanelAlt" })
                    {
                        if (Application.Current?.TryFindResource(key, out var v) == true)
                            qpProbe.Add($"res {key}={v}");
                    }
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var q = _vm?.QuickOpen;
                    var searchSw = Stopwatch.StartNew();
                    var hits = QuickOpenService.Search(qaRoot, "mainwindow", 40);
                    searchSw.Stop();
                    qpProbe.Add($"query results={q?.Results.Count} status='{q?.StatusText}'");
                    qpProbe.Add("top=" + string.Join(" | ", q?.Results.Take(4).Select(r => $"{r.Name}/s{r.Score}/recent={r.Recent}") ?? []));
                    qpProbe.Add($"directSearchMs={searchSw.Elapsed.TotalMilliseconds:0.0} hits={hits.Count} " +
                        $"firstIsAxml={hits.FirstOrDefault()?.RelativePath.EndsWith("MainWindow.axaml", StringComparison.OrdinalIgnoreCase)}");
                    qpProbe.Add($"recentHasTouched={QuickOpenService.Recent(qaRoot).Contains("desktop/Coax.Desktop/Views/MainWindow.axaml")}");
                });

                // 键盘路径：Down / Up / Enter 由窗口隧道段接，打开后落在文件页签。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.QuickOpen?.Close());
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenQuickOpenCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => { if (_vm?.QuickOpen is { } q) q.Query = "QuickOpenView"; });
                await Task.Delay(650);
                var keyHandled = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var key in new[] { Key.Down, Key.Up, Key.Enter })
                    {
                        var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key, Source = this };
                        this.RaiseEvent(args);
                        keyHandled.Add($"{key}:{args.Handled}");
                    }
                });
                await Task.Delay(700);
                await ShotAsync(dir, "52e-quick-open-opened");
                await DumpTreeAsync(dir, "52e-quick-open-opened");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    qpProbe.Add("keys=" + string.Join(",", keyHandled));
                    qpProbe.Add($"afterEnter open={_vm?.QuickOpen?.IsOpen} viewer='{_vm?.FileViewer.FilePath}' " +
                        $"detailsTab={_vm?.DetailsTab} filesOpen={_vm?.ShowFilesPanel}");
                });

                // 无命中 / Esc 关面板：面板必须已打开，状态文案才会被 Apply 更新。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.OpenQuickOpenCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => { if (_vm?.QuickOpen is { } q) q.Query = "zzz-no-such-file-zzz"; });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var q = _vm?.QuickOpen;
                    qpProbe.Add($"noMatch results={q?.Results.Count} isEmpty={q?.IsEmpty} status='{q?.StatusText}'");
                });
                var escHandled = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var args = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape, Source = this };
                    this.RaiseEvent(args);
                    escHandled = args.Handled;
                });
                await Dispatcher.UIThread.InvokeAsync(() =>
                    qpProbe.Add($"escHandled={escHandled} closed={_vm?.QuickOpen?.IsOpen == false}"));

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    AutomationService.DeleteJob("shot-qa-daily", qaRoot);
                    AutomationService.DeleteJob("shot-qa-weekly", qaRoot);
                    var created = AutomationService.AllJobs.FirstOrDefault(j => j.Name == "shot 新建任务");
                    if (created is not null) AutomationService.DeleteJob(created.Id, created.Workspace);
                    File.WriteAllText(Path.Combine(dir, "52-quick-open-automation.probe.txt"),
                        string.Join("\n", qaProbe.Concat(qpProbe)) + "\n");
                });

                // ── R2 会话置顶 / 重命名编辑条（只读探针；置顶来回一次保持原状） ──
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleHistoryCommand.Execute(null));
                await Task.Delay(1200);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var first = _vm.Sessions.FirstOrDefault();
                    if (first is not null)
                    {
                        _vm.RequestRenameSessionCommand.Execute(first);
                        var draft = _vm.RenameSessionTitle;
                        var opened = _vm.HasRenamingSession;
                        _vm.CancelRenameSessionCommand.Execute(null);
                        _vm.TogglePinSessionCommand.Execute(first);
                        var pinned = first.IsPinned;
                        var glyph = first.PinGlyph;
                        _vm.TogglePinSessionCommand.Execute(first);
                        File.WriteAllText(Path.Combine(dir, "40-history-pin.probe.txt"),
                            $"sessions={_vm.Sessions.Count}\nfirst='{first.Title}'\n" +
                            $"renameDraft='{draft}'\nrenameOpen={opened}\n" +
                            $"pinnedOnce={pinned}\nglyph='{glyph}'\npinnedNow={first.IsPinned}\n" +
                            $"pinsFile={File.Exists(Path.Combine(_vm.Cwd, ".vscode", ".wci", "session-flags.json"))}\n");
                    }
                });
                await ShotAsync(dir, "40-history-pin");

                // ── R5 四区域布局：中缝 / 页头 / 面板边界实测 ──
                var layoutLines = new List<string>();
                void MeasureLayout(string state)
                {
                    Program.ShotStage = state;
                    if (_vm is null) return;
                    double Col(string name, int idx) =>
                        this.FindControl<Grid>(name)?.ColumnDefinitions.Count > idx
                            ? this.FindControl<Grid>(name)!.ColumnDefinitions[idx].ActualWidth : -1;
                    string BoundsOf(string name)
                    {
                        var control = this.FindControl<Control>(name);
                        if (control is null) return "<missing>";
                        // 隐藏面板的 Bounds 是上一次布局的陈旧值，不能当作当前几何。
                        return control.IsEffectivelyVisible ? control.Bounds.ToString() : "<hidden>";
                    }
                    layoutLines.Add(
                        $"[{state}] window={Bounds.Width:0.#}x{Bounds.Height:0.#} client={ClientSize.Width:0.#}x{ClientSize.Height:0.#}\n" +
                        $"  AppShell=[{Col("AppShell", 0):0.#},{Col("AppShell", 1):0.#},{Col("AppShell", 2):0.#},{Col("AppShell", 3):0.#}]\n" +
                        $"  columns sum={Col("AppShell", 0) + Col("AppShell", 1) + Col("AppShell", 2) + Col("AppShell", 3):0.#} " +
                        $"balanced={Math.Abs(Col("AppShell", 0) + Col("AppShell", 1) + Col("AppShell", 2) + Col("AppShell", 3) - ClientSize.Width) <= 2}\n" +
                        $"  chatHeaderH={this.FindControl<Border>("ChatHeader")?.Bounds.Height ?? -1:0.#}\n" +
                        $"  splitter={BoundsOf("ChatSplitter")} terminal={BoundsOf("TerminalPane")} " +
                        $"workbench={BoundsOf("WorkbenchPane")} inspector={BoundsOf("InspectorPane")} files={BoundsOf("FilesPane")}\n" +
                        $"  detailsTab={_vm.DetailsTab} detailsOpen={_vm.DetailsOpen} " +
                        $"tabOpen=[workbench:{_vm.WorkbenchTabOpen},files:{_vm.FilesTabOpen},terminal:{_vm.HasTerminalTab},inspector:{_vm.InspectorTabOpen}] terminals={_vm.Terminals.Count}\n" +
                        $"  visible: files={_vm.ShowFilesPanel} workbench={_vm.ShowWorkbenchPanel} " +
                        $"terminal={_vm.ShowTerminalPanel} inspector={_vm.ShowInspectorPanel}");
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.CloseOverlaysCommand.Execute(null);
                    // 主区是「四选一」：先把三个覆盖面板收起，回到工作台 home。
                    _vm.SidePaneOpen = false;
                    _vm.TerminalOpen = false;
                    _vm.InspectorOpen = false;
                    MeasureLayout("chat-home");
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("chat-home-settled"));
                await ShotAsync(dir, "41-layout-workbench");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidePaneCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("files"));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidePaneCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleTerminalCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("terminal"));
                await ShotAsync(dir, "41b-layout-terminal");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleTerminalCommand.Execute(null));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleInspectorCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("inspector"));
                await ShotAsync(dir, "41c-layout-inspector");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleInspectorCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    _appShell.ColumnDefinitions[1].Width = new GridLength(640);
                    MeasureLayout("dragged-640");
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout("dragged-640-set"));

                // ── R5b 整体窗口缩放：真鼠标按住右边缘往左拖，断言 Bounds.Width 实际变小 ──
                var resizeInfo = new List<string>();
                double winBefore = 0, winBeforeH = 0, winAfter = 0, winRestored = 0;
                var selfHandle = IntPtr.Zero;
                var cursor0 = default(POINT);
                if (!Program.ShotQuiet) GetCursorPos(out cursor0);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try { File.Delete(Path.Combine(dir, "41d-resize-events.log")); } catch (Exception) { }
                    if (Program.ShotQuiet)
                    {
                        // 静默取证：不抢前台、不注入鼠标，只记录几何。
                        resizeInfo.Add("mode=quiet");
                    }
                    else
                    {
                        // 取证进程通常在后台：先把自己抬到最前，再附到前台线程抢一次焦点，
                        // 否则注入的鼠标按下会落到别的窗口。
                        Topmost = true;
                        Activate();
                        selfHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                        if (selfHandle != IntPtr.Zero)
                        {
                            var fg = GetForegroundWindow();
                            if (fg != selfHandle)
                            {
                                var fgThread = GetWindowThreadProcessId(fg, out _);
                                var me = GetCurrentThreadId();
                                if (fgThread != 0 && fgThread != me)
                                {
                                    AttachThreadInput(me, fgThread, true);
                                    SetForegroundWindow(selfHandle);
                                    BringWindowToTop(selfHandle);
                                    AttachThreadInput(me, fgThread, false);
                                }
                                else SetForegroundWindow(selfHandle);
                            }
                            resizeInfo.Add($"foreground={GetForegroundWindow() == selfHandle} hwnd={selfHandle}");
                        }
                    }
                    winBefore = Bounds.Width;
                    winBeforeH = Bounds.Height;
                    if (this.FindControl<Panel>("ResizeHandles") is { } panel)
                    {
                        resizeInfo.Add($"handles={panel.Children.Count} hitTest={panel.IsHitTestVisible}");
                        foreach (var b in panel.Children.OfType<Border>())
                            resizeInfo.Add($"  {b.Tag}: cursor={b.Cursor} bounds={b.Bounds}");
                    }
                });
                await Task.Delay(500);
                if (Program.ShotQuiet)
                {
                    // 静默取证：不注入鼠标、不移动用户指针，直接改窗口宽，走同一条布局与重绘路径。
                    await Dispatcher.UIThread.InvokeAsync(() => Width = winBefore - 247);
                }
                else
                {
                    var edgePoint = default(PixelPoint);
                    var hitHandle = IntPtr.Zero;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        edgePoint = this.PointToScreen(new Point(Bounds.Width - 2, Bounds.Height / 2));
                        hitHandle = WindowFromPoint(new POINT { X = edgePoint.X, Y = edgePoint.Y });
                    });
                    resizeInfo.Add($"edgeScreen={edgePoint} hitSelf={(hitHandle == selfHandle)}");
                    // BeginResizeDrag 会占住 UI 线程（Win32 模态缩放循环），鼠标动作必须放到后台线程。
                    await Task.Run(async () =>
                    {
                        SetCursorPos(edgePoint.X, edgePoint.Y);
                        await Task.Delay(200);
                        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
                        try
                        {
                            await Task.Delay(250);
                            for (var i = 1; i <= 12; i++)
                            {
                                SetCursorPos(edgePoint.X - i * 20, edgePoint.Y);
                                await Task.Delay(50);
                            }
                            await Task.Delay(300);
                        }
                        finally
                        {
                            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
                        }
                    });
                }
                await Task.Delay(800);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    winAfter = Bounds.Width;
                    MeasureLayout("window-resized");
                });
                await ShotAsync(dir, "41d-window-resize");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Topmost = false;
                    Width = winBefore;
                    Height = winBeforeH;
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    winRestored = Bounds.Width;
                    MeasureLayout("window-restored");
                });
                // 只有真移动过指针才需要还原；静默取证全程没碰指针。
                if (!Program.ShotQuiet) SetCursorPos(cursor0.X, cursor0.Y);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    resizeInfo.Insert(0, $"before={winBefore:0.#}x{winBeforeH:0.#}");
                    resizeInfo.Add($"after={winAfter:0.#}");
                    resizeInfo.Add($"restored={winRestored:0.#}");
                    var eventLog = Path.Combine(dir, "41d-resize-events.log");
                    resizeInfo.Add("events=" + (File.Exists(eventLog)
                        ? File.ReadAllText(eventLog).Trim().Replace("\n", " | ")
                        : "<none>"));
                    var ok = winBefore > 0 && winAfter < winBefore - 100 && winRestored > 0 &&
                             resizeInfo.Any(l => l.StartsWith("handles=8", StringComparison.Ordinal));
                    resizeInfo.Add($"assert={(ok ? "OK" : "FAIL")}");
                    File.WriteAllText(Path.Combine(dir, "41d-window-resize.probe.txt"),
                        string.Join("\n", resizeInfo) + "\n");
                });

                // ── R6 主题分区 / 右栏第二主题 / 两处输入框 / 页签切换是否重置右栏宽度 ──
                // 判据都落在「实际画出来的东西」上：壁纸层的矩形与画刷、两处输入壳的矩形与圆角、
                // 每次切页签后的右栏列宽。像素之外不给结论。
                var zoneLines = new List<string>();
                string BrushInfo(object? brush)
                {
                    switch (brush)
                    {
                        case ImageBrush img:
                            return $"image src={img.Source?.ToString() ?? "<null>"} " +
                                   $"rect={img.SourceRect.Rect.X:0.0000},{img.SourceRect.Rect.Y:0.0000}," +
                                   $"{img.SourceRect.Rect.Width:0.0000},{img.SourceRect.Rect.Height:0.0000} " +
                                   $"unit={img.SourceRect.Unit} stretch={img.Stretch}";
                        case LinearGradientBrush lg:
                            return "linear " + string.Join("/", lg.GradientStops.Select(s => $"{s.Offset:0.00}:{s.Color}"));
                        case RadialGradientBrush rg:
                            return "radial " + string.Join("/", rg.GradientStops.Select(s => $"{s.Offset:0.00}:{s.Color}"));
                        case SolidColorBrush sc:
                            return $"solid {sc.Color} opacity={sc.Opacity:0.00}";
                        default:
                            return brush?.GetType().Name ?? "<null>";
                    }
                }

                T? FindNamed<T>(string name) where T : Control =>
                    this.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);

                // 右栏是同一块面板：页签只换可见子树，面板框 / 壁纸层 / 输入壳都不该重建。
                // 引用哈希在切换前后一致，才谈得上「切页签不重置面板」。
                static string RefOf(Control? c) =>
                    c is null ? "<null>" : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(c).ToString("x8");
                string Identity(string stage) =>
                    $"[{stage}] frame={RefOf(this.FindControl<Border>("DetailsFrame"))} " +
                    $"chatLayer={RefOf(this.FindControl<Border>("ChatWallpaperLayer"))} " +
                    $"mainLayer={RefOf(this.FindControl<Border>("MainWallpaperLayer"))} " +
                    $"composer={RefOf(FindNamed<Border>("ComposerShell"))}";

                string Zone(string stage)
                {
                    if (_vm is null) return "";
                    double Col(string name, int idx) =>
                        this.FindControl<Grid>(name)?.ColumnDefinitions.Count > idx
                            ? this.FindControl<Grid>(name)!.ColumnDefinitions[idx].ActualWidth : -1;
                    var splitter = this.FindControl<GridSplitter>("ChatSplitter");
                    var chatLayer = this.FindControl<Border>("ChatWallpaperLayer");
                    var mainLayer = this.FindControl<Border>("MainWallpaperLayer");
                    return $"[{stage}] tab={_vm.DetailsTab} open={_vm.DetailsOpen} " +
                           $"app=[{Col("AppShell", 0):0.#},{Col("AppShell", 1):0.#},{Col("AppShell", 2):0.#},{Col("AppShell", 3):0.#}] " +
                           $"pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} sidebar={_sidebarWidth:0.#} " +
                           $"splitterX={(splitter is null ? -1 : splitter.Bounds.X):0.#} " +
                           $"chatLayer=[{(chatLayer is null ? "<null>" : chatLayer.Bounds.ToString())}] " +
                           $"chatCover={BrushInfo(_vm.WallpaperBrush)} " +
                           $"mainLayer=[{(mainLayer is null ? "<null>" : mainLayer.Bounds.ToString())}]";
                }

                static Point? OffsetIn(Control? c, Control anchor) =>
                    c is null ? null : c.TranslatePoint(new Point(0, 0), anchor);

                // 两处输入卡的内部几何：壳、文本行、工具条、发送键、图标键都取「相对壳左上角」的实际像素，
                // 与 nx 的 `.composer-shell / .input-wrap / .composer-toolbar / .icon-btn` 逐项对照。
                string ComposerGeometry(string shellName, string stage)
                {
                    var shell = FindNamed<Border>(shellName);
                    if (shell is null) return $"[{stage}] {shellName}=<missing>";
                    var input = shell.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Classes.Contains("composerInput"));
                    var toolbar = shell.GetVisualDescendants().OfType<Border>()
                        .FirstOrDefault(b => b.Classes.Contains("composerToolbar"));
                    var send = shell.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("sendBtn"));
                    var icon = shell.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => b.Classes.Contains("iconBtn"));
                    static string BoxOf(Control? c, Control anchor)
                    {
                        var p = OffsetIn(c, anchor);
                        return c is null || p is null
                            ? "<missing>"
                            : $"{c.Bounds.Width:0.#}x{c.Bounds.Height:0.#}@({p.Value.X:0.#},{p.Value.Y:0.#})";
                    }
                    var shadows = new List<string>();
                    for (var i = 0; i < shell.BoxShadow.Count; i++)
                    {
                        var sh = shell.BoxShadow[i];
                        shadows.Add($"{(sh.IsInset ? "inset " : "")}{sh.OffsetX:0.#},{sh.OffsetY:0.#} b{sh.Blur:0.#} s{sh.Spread:0.#} {sh.Color}");
                    }
                    return $"[{stage}] shell={shell.Bounds.Width:0.#}x{shell.Bounds.Height:0.#} margin={shell.Margin} radius={shell.CornerRadius} " +
                           $"visible={shell.IsEffectivelyVisible} " +
                           $"input={BoxOf(input, shell)} pad={(input is null ? "-" : input.Padding.ToString())} " +
                           $"minH={(input?.MinHeight ?? -1):0.#} maxH={(input?.MaxHeight ?? -1):0.#} font={(input?.FontSize ?? -1):0.#} " +
                           $"toolbar={BoxOf(toolbar, shell)} pad={(toolbar is null ? "-" : toolbar.Padding.ToString())} " +
                           $"send={BoxOf(send, shell)} icon={BoxOf(icon, shell)} " +
                           $"shadow={(shadows.Count == 0 ? "<none>" : string.Join(";", shadows))}";
                }

                // 工具条里每个可交互件的实际矩形：壳很窄时（右栏里的 worker 输入卡）能直接看出
// 哪个件被挤出壳外 / 被压成 0 宽——「样式不对」在像素上就是这个样子。
string ComposerChildren(string shellName)
{
    var shell = FindNamed<Border>(shellName);
    if (shell is null) return $"[{shellName}] <missing>";
    var parts = new List<string>();
    foreach (var c in shell.GetVisualDescendants().OfType<Control>())
    {
        // 折进「更多」的组仍留在可视树里（只是 IsVisible=false），Bounds 还停在旧矩形：
        // 只有真正参与这一帧布局的件才算数，否则会把它们误报成 OVERFLOW。
        var interesting = c is Button or ComboBox or TextBox && c.Bounds.Width > 0 && c.IsEffectivelyVisible
            || c is Border b && b.Classes.Contains("composerToolbar");
        if (!interesting) continue;
        var p = OffsetIn(c, shell);
        var over = p is not null && (p.Value.X < -0.5 || p.Value.X + c.Bounds.Width > shell.Bounds.Width + 0.5);
        parts.Add($"{c.GetType().Name}[{string.Join('.', c.Classes)}]={c.Bounds.Width:0.#}x{c.Bounds.Height:0.#}" +
                  $"@({p?.X:0.#},{p?.Y:0.#}){(over ? "!OVERFLOW" : "")}");
    }
    return $"[{shellName}] " + string.Join(" | ", parts);
}

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.DetailsOpen = true;
                    _vm.DetailsTab = 0;
                    _detailsWidth = DetailsDefault;
                    _sidebarWidth = SidebarDefault;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    zoneLines.Add(Zone("base-1440"));
                    zoneLines.Add("  brush.chatLayer=" + BrushInfo(this.FindControl<Border>("ChatWallpaperLayer")?.Background));
                    zoneLines.Add("  brush.mainLayer=" + BrushInfo(this.FindControl<Border>("MainWallpaperLayer")?.Background));
                    zoneLines.Add("  brush.washChat=" + BrushInfo(this.TryFindResource("CoaxWashBrush", out var wc) ? wc as IBrush : null));
                    zoneLines.Add("  brush.workersWash=" + BrushInfo(_vm?.WorkersWashBrush));
                    zoneLines.Add("  brush.workersBg=" + BrushInfo(_vm?.WorkersBgBrush));
                    zoneLines.Add("  brush.workersBgLayer=" + BrushInfo(FindNamed<Border>("WorkersBgLayer")?.Background));
                    zoneLines.Add($"  opacity chat={_vm?.WallpaperOpacity:0.00} workers={_vm?.WorkersWallpaperOpacity:0.00}");
                    zoneLines.Add($"  theme title='{_vm?.ThemeTitle}' subtitle='{_vm?.ThemeSubtitle}'");
                });
                await ShotAsync(dir, "46-zone-base");
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Identity("identity-base")));

                // 右栏拖到 520：主题分界线必须跟着中缝走，壁纸层矩形与 cover 源矩形一起变。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _detailsWidth = 520;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    zoneLines.Add(Zone("details-520"));
                    zoneLines.Add("  brush.chatLayer=" + BrushInfo(this.FindControl<Border>("ChatWallpaperLayer")?.Background));
                    zoneLines.Add("  brush.mainLayer=" + BrushInfo(this.FindControl<Border>("MainWallpaperLayer")?.Background));
                });
                await ShotAsync(dir, "46-zone-details520");

                // 左栏拖到 340：chat 壁纸层的视口变宽，分界线仍然贴中缝。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _sidebarWidth = 340;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    zoneLines.Add(Zone("sidebar-340"));
                    zoneLines.Add("  brush.chatLayer=" + BrushInfo(this.FindControl<Border>("ChatWallpaperLayer")?.Background));
                    zoneLines.Add("  brush.mainLayer=" + BrushInfo(this.FindControl<Border>("MainWallpaperLayer")?.Background));
                });
                await ShotAsync(dir, "46-zone-sidebar340");

                // 页签来回切：右栏像素宽度必须保持 520 不变（用户反馈「切换工作台/文件时范围重置」）。
                // 四个页面各拍一张：工作台、文件、终端、检查器都要落在同一块第二主题区域上。
                var tabNames = new[] { "workbench", "files", "terminal", "inspector" };
                var tabSeq = new[] { 0, 1, 0, 1, 2, 3, 0 };
                for (var i = 0; i < tabSeq.Length; i++)
                {
                    var target = tabSeq[i];
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        _vm?.SelectDetailsTabCommand.Execute(target.ToString()));
                    await Task.Delay(450);
                    await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone($"tab{i}-{tabNames[target]}")));
                    await ShotAsync(dir, $"46-tab{i}-{tabNames[target]}");
                }

                // 七个页签状态走完，最后停在「工作台」；右栏列宽必须还是 520。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var root = this.FindControl<Grid>("AppShell");
                    var width = root is not null && root.ColumnDefinitions.Count > 3
                        ? root.ColumnDefinitions[3].ActualWidth : -1;
                    zoneLines.Add($"  tab-width-assert width={width:0.#} expected=520 " +
                                  $"{(Math.Abs(width - 520) < 0.5 ? "OK" : "FAIL")}");
                    zoneLines.Add(Identity("identity-after-tabs"));
                });

                // 收起右栏再从页签叫回来 / Ctrl+Alt+B 来回：宽度仍要回到 520，而不是默认 720。
                await Dispatcher.UIThread.InvokeAsync(() => { if (_vm is not null) _vm.DetailsOpen = false; });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone("closed")));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone("reopen-by-tab")));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone("toggle-off")));
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => zoneLines.Add(Zone("toggle-on")));

                // 两处输入框同屏：中栏 Chat composer + 右栏工作台的 worker composer。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.DetailsTab = 0;
                    _vm.DetailsOpen = true;
                    if (_vm.Workers.Count == 0) _vm.CreateWorkerCommand.Execute(null);
                });
                await Task.Delay(3000);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.WorkflowMainMode = false;
                    _vm.SelectedWorker ??= _vm.Workers.FirstOrDefault();
                });
                await Task.Delay(1500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    zoneLines.Add($"workers={_vm?.Workers.Count} selected={_vm?.SelectedWorker?.Id ?? "<none>"} " +
                                  $"workflowMode={_vm?.WorkflowMainMode} " +
                                  $"workerView={_vm?.WorkerViewVisible}");
                    zoneLines.Add(ComposerGeometry("ComposerShell", "chat-composer"));
                    zoneLines.Add(ComposerGeometry("WorkerComposerShell", "worker-composer"));
                    zoneLines.Add($"  wallpaperSize chat={(_vm?.Wallpaper as Bitmap)?.PixelSize} workers={(_vm?.WorkersWallpaper as Bitmap)?.PixelSize}");
                    var iconPath = Path.Combine(dir, "46-window-icon.ico");
                    if (Icon is { } icon)
                    {
                        using var fs = File.Create(iconPath);
                        icon.Save(fs);
                        zoneLines.Add($"  windowIcon=saved {new FileInfo(iconPath).Length}B -> 46-window-icon.ico");
                    }
                    else zoneLines.Add("  windowIcon=<null>");
                });
                await ShotAsync(dir, "46-composers");

                // 焦点环：nx `.composer-shell:focus-within{0 0 0 3px accent 14%}`，两处输入卡同一套样式。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var input = FindNamed<Border>("ComposerShell")?.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Classes.Contains("composerInput"));
                    input?.Focus();
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    zoneLines.Add(ComposerGeometry("ComposerShell", "chat-focused")));
                await ShotAsync(dir, "46-composer-focus");

                // ── R7：右栏四页签同一套第二主题 / 主题层几何 / 两处输入卡焦点环 / 拖后宽度 ──
                // 这一段只回答四个用户抱怨：资源是否真的从 DetailsFrame 继承、第二主题层是否
                // 与面板矩形重合、worker 输入卡是否有同一枚焦点环、拖完中缝切页签会不会被拨回。
                var r7 = new List<string>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.DetailsOpen = true;
                    _vm.DetailsTab = 0;
                    _detailsWidth = 520;
                    _sidebarWidth = 340;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    static string Brush(Control? c, string key)
                    {
                        if (c is null) return "<no-control>";
                        if (c.TryFindResource(key, out var v) && v is ISolidColorBrush b)
                            return $"{b.Color}";
                        return "<none>";
                    }
                    var appRes = Application.Current;
                    static string AppBrush(string key) =>
                        Application.Current is { } a &&
                        a.Resources.TryGetResource(key, null, out var v) &&
                        v is ISolidColorBrush b
                            ? b.Color.ToString() : "<none>";
                    r7.Add($"app      bg={AppBrush("CoaxBg")} term={AppBrush("CoaxTermBg")} " +
                           $"composer={AppBrush("CoaxComposerBg")}");
                    foreach (var name in new[] { "WorkbenchPane", "FilesPane", "TerminalPane", "InspectorPane", "DetailsFrame" })
                    {
                        var pane = this.FindControl<Control>(name);
                        r7.Add($"{name,-13} bg={Brush(pane, "CoaxBg")} term={Brush(pane, "CoaxTermBg")} " +
                               $"fg={Brush(pane, "CoaxFg")} composer={Brush(pane, "CoaxComposerBg")} " +
                               $"nav={Brush(pane, "CoaxNavBg")}");
                    }
                    var frame = this.FindControl<Border>("DetailsFrame");
                    var layer = this.FindControl<Border>("MainWallpaperLayer");
                    r7.Add($"frame={frame?.Bounds} layer={layer?.Bounds} " +
                           $"layerAt={OffsetIn(layer, this)} frameAt={OffsetIn(frame, this)}");
                    r7.Add($"opacity workers={_vm?.WorkersWallpaperOpacity:0.00} wash={_vm?.WorkersWallpaperWashOpacity:0.00} " +
                           $"bgBrush={BrushInfo(_vm?.WorkersBgBrush)}");
                    r7.Add("  layerBrush=" + BrushInfo(layer?.Background));
                    r7.Add("  chatBrush=" + BrushInfo(this.FindControl<Border>("ChatWallpaperLayer")?.Background));
                    r7.Add($"  chatLayer={this.FindControl<Border>("ChatWallpaperLayer")?.Bounds} " +
                           $"gap={this.FindControl<Grid>("AppShell")?.ColumnDefinitions[2].ActualWidth ?? -1:0.#} " +
                           $"chatCover={BrushInfo(_vm?.WallpaperBrush)}");
                });
                await ShotAsync(dir, "47-right-workbench");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r7.Add(ComposerChildren("ComposerShell"));
                    r7.Add(ComposerChildren("WorkerComposerShell"));
                    r7.Add("worker-fit " + _workerFitProbe);
                });
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(500);
                await ShotAsync(dir, "47-right-files");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("2"));
                await Task.Delay(900);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var pane = this.FindControl<Control>("TerminalPane");
                    static string Col(Control? c, string key) =>
                        c is not null && c.TryFindResource(key, out var v) && v is ISolidColorBrush b
                            ? b.Color.ToString() : "<none>";
                    var termRow = _vm?.Terminal.Lines.FirstOrDefault()?.Line.FirstOrDefault();
                    r7.Add($"terminal bg={Col(pane, "CoaxTermBg")} fg={Col(pane, "CoaxFg")} " +
                           $"rowFg={termRow?.Fg?.ToString() ?? "<null>"}");
                });
                await ShotAsync(dir, "47-right-terminal");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.SelectDetailsTabCommand.Execute("0");
                });
                await Task.Delay(500);

                // 右栏回到默认 720：worker 会话列变宽，三组下拉应能全部内联（标签按 nx 窄宽规则收起），
                // 「更多」按钮随之消失——证明折叠是按实测宽度自适应，而不是固定砍掉控件。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _detailsWidth = DetailsDefault;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r7.Add("wide " + _workerFitProbe);
                    r7.Add(ComposerChildren("WorkerComposerShell"));
                });
                await ShotAsync(dir, "47-worker-wide");

                // ── 输入卡宽度跟随窗口：分三种情形实测两张卡的实际宽度 ──
                // 判据是「输入卡 == min(952, 容器宽-32)、正文列 == min(920, 容器宽-32)」。
                var composerResize = new List<string>();
                void ProbeComposers(string stage)
                {
                    var header = this.FindControl<Border>("ChatHeader");
                    var chatGlass = this.FindControl<Control>("ComposerGlass");
                    var chatShell = this.FindControl<Border>("ComposerShell");
                    var workerShell = FindNamed<Border>("WorkerComposerShell");
                    var workerView = FindNamed<Grid>("WorkerView");
                    var expectedChat = header is null ? -1 : ComposerWidthFor(header.Bounds.Width);
                    var expectedColumn = header is null ? -1 : ChatColumnWidthFor(header.Bounds.Width);
                    var expectedWorker = workerView is null ? -1 : ComposerWidthFor(workerView.Bounds.Width);
                    // 会话流内容列与输入卡各自封顶（920 / 952），两者中线都落在中栏中线上。
                    var transcript = FindNamed<DockPanel>("TranscriptColumn");
                    var sticky = FindNamed<Border>("StickyPrompt");
                    var transcriptAt = transcript?.TranslatePoint(new Point(0, 0), this);
                    var headerAt = header?.TranslatePoint(new Point(0, 0), this);
                    composerResize.Add(
                        $"[{stage}] window={Bounds.Width:0.#} header={(header?.Bounds.Width ?? -1):0.#} " +
                        $"chatExpected={expectedChat:0.#} chatGlass={(chatGlass?.Bounds.Width ?? -1):0.#} " +
                        $"chatShell={(chatShell?.Bounds.Width ?? -1):0.#} " +
                        $"columnExpected={expectedColumn:0.#} column={(transcript?.Bounds.Width ?? -1):0.#} " +
                        $"columnMid={(transcriptAt is null || transcript is null ? -1 : transcriptAt.Value.X + transcript.Bounds.Width / 2):0.#} " +
                        $"paneMid={(headerAt is null || header is null ? -1 : headerAt.Value.X + header.Bounds.Width / 2):0.#} " +
                        $"stickyW={(sticky?.Width ?? -1):0.#} " +
                        $"workerView={(workerView?.Bounds.Width ?? -1):0.#} workerExpected={expectedWorker:0.#} " +
                        $"workerShell={(workerShell?.Bounds.Width ?? -1):0.#} " +
                        $"workerVisible={workerShell?.IsEffectivelyVisible} " +
                        $"chatErr={(chatShell is null ? -1 : Math.Abs(chatShell.Bounds.Width - expectedChat)):0.##} " +
                        $"columnErr={(transcript is null ? -1 : Math.Abs(transcript.Bounds.Width - expectedColumn)):0.##} " +
                        $"workerErr={(workerShell is null ? -1 : Math.Abs(workerShell.Bounds.Width - expectedWorker)):0.##}");
                }

                // A. 右栏关闭：窗口缩放全部落到中栏，主输入卡必须跟着变（低于 952 封顶的几个档）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is { DetailsOpen: true }) _vm.ToggleDetailsCommand.Execute(null);
                });
                await Task.Delay(500);
                foreach (var targetWidth in new[] { 1180.0, 1100.0, 1024.0, 1440.0 })
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Width = targetWidth);
                    await Task.Delay(400);
                    await Dispatcher.UIThread.InvokeAsync(() => ProbeComposers($"chat-closed-{targetWidth:0}"));
                }
                // 宽栏 + 右栏关闭就是居中内容列的目标状态：留一张图做目视对照（会话流两侧留白）。
                await ShotAsync(dir, "48-chat-column-wide");

                // B. 右栏打开：拖中缝改右栏宽，worker 输入卡必须跟着右栏视图宽变。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is { DetailsOpen: false }) _vm.ToggleDetailsCommand.Execute(null);
                });
                await Task.Delay(500);
                foreach (var detailsWidth in new[] { 520.0, 720.0, 900.0, 720.0 })
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _detailsWidth = detailsWidth;
                        ApplyLayoutColumns();
                    });
                    // 同一轮 UI 队列里先看一次（此时还没跑新布局），再过一帧看收敛结果。
                    await Dispatcher.UIThread.InvokeAsync(() => ProbeComposers($"worker-{detailsWidth:0}-same-turn"));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                    await Dispatcher.UIThread.InvokeAsync(() => ProbeComposers($"worker-{detailsWidth:0}-after-layout"));
                    await Task.Delay(40);
                    await Dispatcher.UIThread.InvokeAsync(() => ProbeComposers($"worker-{detailsWidth:0}-settled"));
                }

                File.WriteAllText(Path.Combine(dir, "48-composer-resize.probe.txt"),
                    string.Join("\n", composerResize) + "\n");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _detailsWidth = 520;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);

                // 焦点环：把焦点放进 worker 输入框，两处壳都必须带上 hasFocus。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var input = FindNamed<Border>("WorkerComposerShell")?.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(t => t.Classes.Contains("composerInput"));
                    input?.Focus();
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var name in new[] { "ComposerShell", "WorkerComposerShell" })
                    {
                        var shell = FindNamed<Border>(name);
                        r7.Add($"{name,-20} hasFocus={shell?.Classes.Contains("hasFocus")} " +
                               $"shadows={(shell?.BoxShadow.Count ?? -1)}");
                    }
                });
                await ShotAsync(dir, "47-worker-focus");

                // 折进「更多」的组必须真能打开：抽屉是卡片内浮层，截图与矩形都量得到，
                // 不能只在 XAML 里「写了两个下拉」就算数。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var more = FindNamed<Button>("WorkerConfigMore");
                    r7.Add($"drawer-more visible={more?.IsEffectivelyVisible} rect={more?.Bounds}");
                    if (_vm is { } vm && more is { IsEffectivelyVisible: true }) vm.WorkerConfigDrawerOpen = true;
                });
                await Task.Delay(400);
                await ShotAsync(dir, "47-worker-config-more");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var drawer = FindNamed<Border>("WorkerConfigDrawer");
                    if (drawer is null)
                    {
                        r7.Add("drawer <missing>");
                        return;
                    }
                    r7.Add($"drawer rect={drawer.Bounds} at={OffsetIn(drawer, this)} " +
                           $"visible={drawer.IsEffectivelyVisible}");
                    foreach (var combo in drawer.GetVisualDescendants().OfType<ComboBox>())
                    {
                        r7.Add($"  drawer combo={combo.Bounds.Width:0.#}x{combo.Bounds.Height:0.#} " +
                               $"selected={combo.SelectedItem ?? "<null>"}");
                    }
                    if (_vm is { } vm) vm.WorkerConfigDrawerOpen = false;
                });

                // ── R9：中缝拖动的读回路径 / 壁纸 cover 跟随 / Chat 底部三层几何 ──
                // GridSplitter（PreviousAndNext）拖动时同时把中栏与详情列写成像素宽，
                // 这里照它写同样的两列；松手后走真实的 OnDetailsSplitterReleased → CommitDetailsWidthFromLayout。
                string Cols4() => this.FindControl<Grid>("AppShell") is { } g && g.ColumnDefinitions.Count >= 4
                    ? $"[{g.ColumnDefinitions[0].ActualWidth:0.#},{g.ColumnDefinitions[1].ActualWidth:0.#}," +
                      $"{g.ColumnDefinitions[2].ActualWidth:0.#},{g.ColumnDefinitions[3].ActualWidth:0.#}]"
                    : "<no-appshell>";
                string ChatLayerInfo() => this.FindControl<Border>("ChatWallpaperLayer") is { } layer
                    ? $"layer={layer.Bounds.Width:0.#}x{layer.Bounds.Height:0.#} cover={BrushInfo(_vm?.WallpaperBrush)}"
                    : "layer=<missing>";

                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] before pref={_detailsWidth:0.#} app={Cols4()} {ChatLayerInfo()}"));

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_appShell is null) return;
                    _appShell.ColumnDefinitions[1].Width = new GridLength(456);
                    _appShell.ColumnDefinitions[3].Width = new GridLength(640);
                    r7.Add("[r9] drag columns -> chat 456 / details 640");
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] dragging pref={_detailsWidth:0.#} app={Cols4()} {ChatLayerInfo()}"));

                // 松手：真实处理器
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    CommitDetailsWidthFromLayout();
                    r7.Add($"[r9] released pref={_detailsWidth:0.#} " +
                           $"max={DetailsMaxFor(ClientSize.Width, _sidebarWidth):0.#} " +
                           $"app={Cols4()} {ChatLayerInfo()}");
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] released-settled pref={_detailsWidth:0.#} app={Cols4()} {ChatLayerInfo()}"));

                // 切页签不应把它拨回旧值
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] after-tab pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} " +
                           $"app={Cols4()} {ChatLayerInfo()}"));
                await ShotAsync(dir, "48-seam-after-drag");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("0"));
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] after-tab-back pref={_detailsWidth:0.#} app={Cols4()}"));

                // 真指针路径：用 Avalonia 自己的 Pointer 事件序列驱动 GridSplitter（按下 → 移动 → 松手）。
                // 本机桌面有一个全屏 topmost 覆盖层，WindowFromPoint 命中的是它、OS 注入的点击进不来，
                // 所以走这条路径验证「拖动改列 → 松手写回偏好」的完整链路。
                r7.Add("[r9] synthetic-drag begin " + await Dispatcher.UIThread.InvokeAsync(Cols4));
                r7.Add("[r9] synthetic " + await SyntheticSeamDragAsync(-120));
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] synthetic-drag narrow pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} " +
                           $"saved={_layout.DetailsWidth:0.#} app={Cols4()}"));
                await ShotAsync(dir, "48c-synthetic-narrow");
                r7.Add("[r9] synthetic " + await SyntheticSeamDragAsync(60));
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r7.Add($"[r9] synthetic-drag widen pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} " +
                           $"saved={_layout.DetailsWidth:0.#} app={Cols4()}"));
                await ShotAsync(dir, "48d-synthetic-widen");

                // Chat 底部三层：淡出 / 变更条 / 输入卡；顺带记录各自的实际底色与矩形，
                // 用来核对「变更条是否真玻璃（半透明 + BackdropGlass）」与「输入卡矩形」。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    static string Box(Control? c, Control anchor, string name)
                    {
                        if (c is null) return $"{name}=<missing>";
                        var p = c.TranslatePoint(new Point(0, 0), anchor);
                        return $"{name}={c.Bounds.Width:0.#}x{c.Bounds.Height:0.#}@" +
                               (p is null ? "?" : $"({p.Value.X:0.#},{p.Value.Y:0.#})") +
                               $" visible={c.IsEffectivelyVisible}";
                    }

                    var veil = FindNamed<Control>("TranscriptVeil");
                    var bar = FindNamed<Border>("ChangesBar");
                    var glass = FindNamed<BackdropGlass>("ChangesGlass");
                    var shell = FindNamed<Border>("ComposerShell");
                    var cglass = FindNamed<BackdropGlass>("ComposerGlass");
                    r7.Add("[r9] " + Box(veil, this, "veil"));
                    r7.Add("[r9] " + Box(bar, this, "changesBar"));
                    r7.Add("[r9] " + Box(glass, this, "changesGlass"));
                    r7.Add("[r9] " + Box(cglass, this, "composerGlass"));
                    r7.Add("[r9] " + Box(shell, this, "composerShell"));
                    r7.Add($"[r9] changesBg={BrushInfo(bar?.Background)}");
                    r7.Add($"[r9] changesGlassFrost={glass?.FrostProbe}");
                    r7.Add($"[r9] composerGlassFrost={cglass?.FrostProbe}");

                    // 文件树中缝同一类问题：列宽必须能写回 LayoutStore（松手事件被 GridSplitter 标记
                    // handled 时，XAML 直连的处理器收不到，只有 handledEventsToo 的注册能收到）。
                    var ft = FindNamed<GridSplitter>("FilesTreeSplitter");
                    r7.Add($"[r9] filesSplitter={(ft is null ? "<missing>" : "found")} " +
                           $"treePref={_layout.FileTreeWidth:0.#}");
                });

                // 文件面板只在它的页签可见时才排布：先切过去再拖，ActualWidth 才有意义。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(550);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (this.FindControl<Grid>("FilesPaneGrid") is { } fpg &&
                        fpg.ColumnDefinitions.Count >= 3)
                    {
                        fpg.ColumnDefinitions[0].Width = new GridLength(340);
                    }
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var actual = this.FindControl<Grid>("FilesPaneGrid") is { } fpg &&
                                 fpg.ColumnDefinitions.Count >= 3
                        ? fpg.ColumnDefinitions[0].ActualWidth
                        : -1;
                    CommitFilesTreeWidth();
                    var after = this.FindControl<Grid>("FilesPaneGrid") is { } fpg2 &&
                                fpg2.ColumnDefinitions.Count >= 3
                        ? fpg2.ColumnDefinitions[0].ActualWidth
                        : -1;
                    r7.Add($"[r9] filesTree dragged={actual:0.#} committed={_layout.FileTreeWidth:0.#} " +
                           $"columnAfter={after:0.#}");
                });
                await Task.Delay(350);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("0"));

                // 真鼠标拖中缝（非静默模式）：按住 4px 热区右移 80px，详情列应随之变窄并写回偏好。
                // 静默取证不注入鼠标，这一段只记 mode=quiet（列宽路径由上面的列模拟覆盖）。
                if (Program.ShotQuiet)
                {
                    r7.Add("[r9] real-drag mode=quiet skipped");
                }
                else
                {
                    var splitterScreen = default(PixelPoint);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var splitter = this.FindControl<GridSplitter>("ChatSplitter");
                        if (splitter is null || !splitter.IsEffectivelyVisible) return;
                        splitterScreen = splitter.PointToScreen(
                            new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2));
                        var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                        if (handle != IntPtr.Zero)
                        {
                            Topmost = true;
                            Activate();
                            SetForegroundWindow(handle);
                            BringWindowToTop(handle);
                        }
                        r7.Add($"[r9] real-drag start pref={_detailsWidth:0.#} at={splitterScreen} app={Cols4()}");
                    });
                    await Task.Delay(400);
                    await Task.Run(async () =>
                    {
                        SetCursorPos(splitterScreen.X, splitterScreen.Y);
                        await Task.Delay(200);
                        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
                        try
                        {
                            for (var i = 1; i <= 8; i++)
                            {
                                SetCursorPos(splitterScreen.X + i * 10, splitterScreen.Y);
                                await Task.Delay(60);
                            }
                            await Task.Delay(250);
                        }
                        finally
                        {
                            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
                        }
                    });
                    await Task.Delay(700);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        Topmost = false;
                        r7.Add($"[r9] real-drag end pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} " +
                               $"app={Cols4()} {ChatLayerInfo()}");
                    });
                    await ShotAsync(dir, "48b-real-drag");
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    File.WriteAllText(Path.Combine(dir, "47-probe.txt"),
                        string.Join("\n", r7) + "\n");
                    _detailsWidth = DetailsDefault;
                    _sidebarWidth = SidebarDefault;
                    ApplyLayoutColumns();
                    SaveLayout();
                    File.WriteAllText(Path.Combine(dir, "46-zone.probe.txt"),
                        string.Join("\n", zoneLines) + "\n");
                });

                // ── E2：三列栅格在 1440 / 1200 / 1024 / 900 下的宽度断言（42）──
                var threeColLines = new List<string>();
                // 三列态才有对标意义：先确保右栏打开（此前的页签取证会把它关掉）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.WorkbenchOpen = true;
                    _vm.DetailsOpen = true;
                    _vm.DetailsTab = 0;
                });
                await Task.Delay(500);
                foreach (var width in new[] { 1600.0, 1440.0, 1280.0, 1200.0, 1100.0, 1024.0, 980.0, 900.0 })
                {
                    var tag = $"42-layout-{(int)width}";
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        Width = width;
                        MeasureLayout(tag);
                    });
                    await Task.Delay(450);
                    await Dispatcher.UIThread.InvokeAsync(() => MeasureLayout(tag + "-settled"));
                    await ShotAsync(dir, tag);
                    threeColLines.Add(tag);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = winBefore;
                    File.WriteAllText(Path.Combine(dir, "42-layout-three-column.probe.txt"),
                        string.Join("\n", threeColLines) + "\n");
                });
                await Task.Delay(450);

                // ── E2：多会话页签与激活态（43）——会话池是「一个进程多条 ACP 会话」，这里只读断言 ──
                // 先把第二条会话开起来：这一段此前只读当前页签集合，单会话运行时永远是 tabs=1，
                // 读出来的东西证明不了多会话。
                if (_vm is { } multiVm && multiVm.SessionTabs.Count < 2)
                {
                    await multiVm.ProbeNewSessionAsync();
                    await multiVm.ProbeWaitReadyAsync(60000);
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var lines = new List<string>
                    {
                        $"tabs={_vm.SessionTabs.Count}",
                        $"active={_vm.ActiveSessionId}",
                        $"hasTabs={_vm.HasSessionTabs}",
                    };
                    foreach (var tab in _vm.SessionTabs)
                    {
                        lines.Add($"tab local={tab.LocalId} active={tab.IsActive} busy={tab.IsBusy} unread={tab.Unread}");
                    }
                    var second = _vm.SessionTabs.FirstOrDefault(t => !t.IsActive);
                    if (second is not null)
                    {
                        _vm.ActivateSessionTabCommand.Execute(second);
                        lines.Add($"switchedTo={second.LocalId} activeNow={_vm.ActiveSessionId}");
                    }
                    lines.Add($"columnsShared={_vm.SessionTabs.Count >= 0}");
                    File.WriteAllText(Path.Combine(dir, "43-multisession.probe.txt"),
                        string.Join("\n", lines) + "\n");
                });
                await ShotAsync(dir, "43-multisession");

                // ── r20：布局交互（L2 双击复位 / L4 rail / L5 窄窗展开 / L6 页签保活）──
                var r20 = new List<string>();
                string ShellCols() => this.FindControl<Grid>("AppShell") is { } grid &&
                                      grid.ColumnDefinitions.Count >= 4
                    ? $"[{grid.ColumnDefinitions[0].ActualWidth:0.#}," +
                      $"{grid.ColumnDefinitions[1].ActualWidth:0.#}," +
                      $"{grid.ColumnDefinitions[2].ActualWidth:0.#}," +
                      $"{grid.ColumnDefinitions[3].ActualWidth:0.#}]"
                    : "<no-appshell>";
                string RailProbe() =>
                    this.FindControl<StackPanel>("SidebarRail") is { } rail
                        ? $"railVisible={rail.IsEffectivelyVisible} railW={rail.Bounds.Width:0.#} " +
                          $"railButtons={rail.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible)} " +
                          $"railFlag={_vm?.SidebarCollapsed}/{_vm?.SidebarRailShown} " +
                          $"contentVisible={this.FindControl<DockPanel>("SidebarContent")?.IsEffectivelyVisible}"
                        : "rail=<missing>";

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    Width = 1440;
                    _vm.DetailsOpen = true;
                    _vm.SidebarCollapsed = false;
                    _narrowExpanded = false;
                    _sidebarWidth = 340;
                    _detailsWidth = 640;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[L2] before-dbl sidebarPref={_sidebarWidth:0.#} detailsPref={_detailsWidth:0.#} " +
                            $"app={ShellCols()} {RailProbe()}");
                    OnSidebarSplitterDoubleTapped(this, null);
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[L2] after-sidebar-dbl sidebarPref={_sidebarWidth:0.#} app={ShellCols()} " +
                            $"saved={_layout.SidebarWidth:0.#}");
                    OnDetailsSplitterDoubleTapped(this, null);
                });
                await Task.Delay(450);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L2] after-details-dbl detailsPref={_detailsWidth:0.#} app={ShellCols()} " +
                            $"saved={_layout.DetailsWidth:0.#}"));

                // L4：Ctrl+B 的 VM 命令 → 宿主同步列宽；rail 里要有导航入口与工作区图标。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidebarCommand.Execute(null));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L4] collapsed={_vm?.SidebarCollapsed} app={ShellCols()} {RailProbe()} " +
                            $"workspaces={_vm?.Workspaces.Count}"));
                await ShotAsync(dir, "50-rail-collapsed");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleSidebarCommand.Execute(null));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L4] expanded app={ShellCols()} {RailProbe()}"));

                // L5：窄窗自动 rail；手动展开的记录实际列宽（覆盖层与挤压在这里能分辨）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = 980;
                    if (_vm is not null) _vm.DetailsOpen = false;
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L5] narrow-auto app={ShellCols()} {RailProbe()}"));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _narrowExpanded = true;
                    if (_vm is not null) _vm.SidebarCollapsed = false;
                    ApplyLayoutColumns();
                });
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var center = this.FindControl<Grid>("AppShell")?.ColumnDefinitions[1].ActualWidth ?? -1;
                    r20.Add($"[L5] narrow-manual app={ShellCols()} center={center:0.#} " +
                            $"narrowExpanded={_narrowExpanded} {RailProbe()}");
                });
                await ShotAsync(dir, "50-rail-narrow-expanded");

                // L3：收缩链 1440 → 1200 → 1024 → 900。窄窗默认收 rail，要让 details 真正归零
                // 必须手动展开侧栏（900 是窗口 MinWidth，center 因此不会低于 400）。
                string DetailsMounted()
                {
                    if (this.FindControl<Border>("DetailsFrame") is not { } frame) return "detailsFrame=<missing>";
                    return $"mounted=True effVisible={frame.IsEffectivelyVisible} " +
                           $"children={frame.GetVisualDescendants().Count()} tabs={_vm?.DetailsTabs.Count ?? -1}";
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = 1440;
                    _narrowExpanded = false;
                    if (_vm is not null)
                    {
                        _vm.SidebarCollapsed = false;
                        _vm.DetailsOpen = true;
                        _vm.DetailsMaximized = false;
                    }
                    _sidebarWidth = 280;
                    _detailsWidth = 720;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                foreach (var scanWidth in new[] { 1440, 1200, 1024 })
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        Width = scanWidth;
                        ApplyLayoutColumns();
                    });
                    await Task.Delay(500);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        r20.Add($"[L3] w={scanWidth} app={ShellCols()} " +
                                $"pref={_detailsWidth:0.#} eff={_effectiveDetailsWidth:0.#} {RailProbe()}"));
                }
                // 先让 900 落到客户端尺寸，再手动展开：同一回调里 ApplyLayoutColumns 读到的
                // 还是旧 ClientSize，会按 narrow=false 把 _narrowExpanded 重置掉。
                await Dispatcher.UIThread.InvokeAsync(() => Width = 900);
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _narrowExpanded = true;
                    ApplyLayoutColumns();
                });
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L3] w=900 app={ShellCols()} pref={_detailsWidth:0.#} " +
                            $"eff={_effectiveDetailsWidth:0.#} open={_vm?.DetailsOpen} {DetailsMounted()} " +
                            $"{RailProbe()}"));
                await ShotAsync(dir, "50b-layout-900-details-closed");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = 1440;
                    _narrowExpanded = false;
                    ApplyLayoutColumns();
                });
                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L3] restore-1440 app={ShellCols()} pref={_detailsWidth:0.#} " +
                            $"eff={_effectiveDetailsWidth:0.#} {DetailsMounted()}"));

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Width = 1440;
                    _narrowExpanded = false;
                    if (_vm is not null)
                    {
                        _vm.DetailsOpen = true;
                        _vm.SidebarCollapsed = false;
                    }
                    _detailsWidth = 520;
                    ApplyLayoutColumns();
                });
                await Task.Delay(700);

                // L6：切页签与开关右栏后终端宿主 pid 不变（页签内容不重建）。
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("2"));
                await Task.Delay(900);
                string TerminalDiag() => _vm?.Terminal is { } term ? term.HostDiagnostics : "<no-terminal>";
                r20.Add("[L6] terminal-open " + TerminalDiag());
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("1"));
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("2"));
                await Task.Delay(700);
                r20.Add("[L6] terminal-after-tab-switch " + TerminalDiag());
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsCommand.Execute(null));
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.SelectDetailsTabCommand.Execute("2"));
                await Task.Delay(800);
                r20.Add("[L6] terminal-after-rail-reopen " + TerminalDiag());

                // W1/W3：缺失目录标灰、重命名、移除不动磁盘（临时条目，收尾清理）。
                var tempWorkspace = Path.Combine(Path.GetTempPath(),
                    "coax-ws-probe-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(tempWorkspace);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    WorkspaceLauncher.Remember(tempWorkspace);
                    _vm?.RefreshWorkspacesCommand.Execute(null);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, tempWorkspace, StringComparison.OrdinalIgnoreCase));
                    r20.Add($"[W1] registered found={row is not null} missing={row?.IsMissing} " +
                            $"meta='{row?.MetaText}' dirExists={Directory.Exists(tempWorkspace)}");
                    if (row is null) return;
                    _vm.RenameWorkspaceCommand.Execute(row);
                    _vm.RenameWorkspaceName = "probe-renamed";
                    _vm.ConfirmRenameWorkspaceCommand.Execute(null);
                });
                await Task.Delay(350);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, tempWorkspace, StringComparison.OrdinalIgnoreCase));
                    r20.Add($"[W3] renamed name='{row?.DisplayName}' " +
                            $"store='{WorkspaceLauncher.DisplayName(tempWorkspace)}'");
                    if (row is not null) _vm.RemoveWorkspaceCommand.Execute(row);
                });
                await Task.Delay(350);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[W3] removed stillListed={_vm?.Workspaces.Any(w => string.Equals(w.Path, tempWorkspace, StringComparison.OrdinalIgnoreCase))} " +
                            $"dirExists={Directory.Exists(tempWorkspace)}");
                    WorkspaceLauncher.Remember(tempWorkspace);
                    _vm?.RefreshWorkspacesCommand.Execute(null);
                });
                await Task.Delay(300);
                Directory.Delete(tempWorkspace, recursive: true);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _vm?.RefreshWorkspacesCommand.Execute(null);
                });
                await Task.Delay(300);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    var row = _vm.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, tempWorkspace, StringComparison.OrdinalIgnoreCase));
                    r20.Add($"[W1] missing found={row is not null} missing={row?.IsMissing} " +
                            $"meta='{row?.MetaText}'");
                    if (row is not null) _vm.RemoveWorkspaceCommand.Execute(row);
                });
                // L4b：折叠成 rail 后点工作区图标 → 进程内切到该工作区，rail 保持折叠。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.SidebarCollapsed = true;
                    ApplyLayoutColumns();
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var target = _vm?.Workspaces.FirstOrDefault(w => !w.IsCurrent && !w.IsMissing);
                    _vm?.OpenWorkspaceCommand.Execute(target);
                });
                await Task.Delay(1500);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L4] rail-click cwd='{_vm?.Cwd}' " +
                            $"current='{_vm?.Workspaces.FirstOrDefault(w => w.IsCurrent)?.DisplayName}' " +
                            $"app={ShellCols()} {RailProbe()}"));

                // L7：右栏最大化临时吃掉 center（页签条仍可点回），还原后回到该工作区的宽度。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is not null)
                    {
                        _vm.DetailsOpen = true;
                        _vm.DetailsMaximized = false;
                    }
                    ApplyLayoutColumns();
                });
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsMaximizedCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L7] maximized flag={_vm?.DetailsMaximized} app={ShellCols()}"));
                await ShotAsync(dir, "50c-details-maximized");
                await Dispatcher.UIThread.InvokeAsync(() => _vm?.ToggleDetailsMaximizedCommand.Execute(null));
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L7] restored flag={_vm?.DetailsMaximized} app={ShellCols()}"));

                // L8b：工作区切换不动列宽。当前工作区设成 500/Files，切到另一个再切回：
                // 列宽与开合应原样保留（窗口一份），页签按工作区恢复（用户报过「切工作区布局被重置」）。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_vm is null) return;
                    _vm.DetailsOpen = true;
                    _vm.DetailsMaximized = false;
                    _vm.DetailsTab = 1;
                    _detailsWidth = 500;
                    ApplyLayoutColumns();
                    SaveLayout();
                });
                await Task.Delay(400);
                var layoutWsA = _vm?.Cwd ?? "";
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[L8b] at-a cwd='{_vm?.Cwd}' app={ShellCols()} tab={_vm?.DetailsTab} " +
                            $"pref={_detailsWidth:0.#} windowStored={_layout.DetailsWidth:0.#} " +
                            $"wsTab={_layout.WorkspaceFor(_vm?.Cwd).DetailsTab} " +
                            $"kinds={string.Join(",", _layout.WorkspaceFor(_vm?.Cwd).DetailsKinds ?? [])} " +
                            $"open={_vm?.DetailsOpen}");
                    var other = _vm?.Workspaces.FirstOrDefault(w => !w.IsCurrent && !w.IsMissing);
                    _vm?.OpenWorkspaceCommand.Execute(other);
                });
                await Task.Delay(1600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    r20.Add($"[L8b] to-b cwd='{_vm?.Cwd}' app={ShellCols()} tab={_vm?.DetailsTab} " +
                            $"pref={_detailsWidth:0.#} windowStored={_layout.DetailsWidth:0.#} " +
                            $"wsTab={_layout.WorkspaceFor(_vm?.Cwd).DetailsTab} " +
                            $"kinds={string.Join(",", _layout.WorkspaceFor(_vm?.Cwd).DetailsKinds ?? [])} " +
                            $"open={_vm?.DetailsOpen}"));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var back = _vm?.Workspaces.FirstOrDefault(w =>
                        string.Equals(w.Path, layoutWsA, StringComparison.OrdinalIgnoreCase));
                    _vm?.OpenWorkspaceCommand.Execute(back);
                });
                await Task.Delay(1600);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    r20.Add($"[L8b] back-a cwd='{_vm?.Cwd}' app={ShellCols()} tab={_vm?.DetailsTab} " +
                            $"pref={_detailsWidth:0.#} windowStored={_layout.DetailsWidth:0.#} " +
                            $"wsTab={_layout.WorkspaceFor(_vm?.Cwd).DetailsTab} " +
                            $"kinds={string.Join(",", _layout.WorkspaceFor(_vm?.Cwd).DetailsKinds ?? [])} " +
                            $"open={_vm?.DetailsOpen}");
                    var allKeys = string.Join(" | ", _layout.Workspaces.Select(kv =>
                        $"{Path.GetFileName(kv.Key.TrimEnd('\\'))}={kv.Value.DetailsTab}/" +
                        $"{string.Join(",", kv.Value.DetailsKinds ?? [])}"));
                    r20.Add($"[L8b] keys n={_layout.Workspaces.Count} {allKeys}");
                    if (_vm is not null)
                        r20.Add("[L8b] rows " + string.Join(" | ", _vm.Workspaces.Select(w =>
                            $"{w.DisplayName}={(w.IsCurrent ? "*" : "")}{w.Path}")));
                    try
                    {
                        File.Copy(LayoutStore.StorePath,
                            Path.Combine(dir, "50d-layout-after-switch.json"), overwrite: true);
                    }
                    catch (Exception ex)
                    {
                        r20.Add($"[L8b] copy-failed {ex.GetType().Name}");
                    }
                });

                await Task.Delay(250);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    WorkspaceLauncher.Forget(tempWorkspace);
                    _vm?.RefreshWorkspacesCommand.Execute(null);
                    File.WriteAllText(Path.Combine(dir, "50-layout-interactions.probe.txt"),
                        string.Join("\n", w2Early.Concat(r20)) + "\n");
                });

                // 文件菜单取证：直接跑「最近工作区」的填充逻辑（不弹前台菜单），
                // 记录清单文件位置、当前工作区与生成的行，供零交互回归。
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var probe = new MenuItem { Header = "最近工作区" };
                    OnRecentSubmenuOpened(probe, new RoutedEventArgs());
                    var lines = new List<string>
                    {
                        "store=" + WorkspaceLauncher.StorePath,
                        "current=" + _vm?.Cwd,
                    };
                    foreach (var item in probe.Items.Cast<object>().OfType<MenuItem>())
                    {
                        var text = item.Header switch
                        {
                            TextBlock tb => tb.Text,
                            StackPanel sp => string.Join(" | ", sp.Children.OfType<TextBlock>().Select(t => t.Text)),
                            _ => item.Header?.ToString(),
                        };
                        lines.Add($"{text}  enabled={item.IsEnabled}");
                    }
                    File.WriteAllText(Path.Combine(dir, "41e-workspace-menu.probe.txt"),
                        string.Join("\n", lines) + "\n");
                });

                await Dispatcher.UIThread.InvokeAsync(() =>
                    File.WriteAllText(Path.Combine(dir, "41-layout.probe.txt"), string.Join("\n", layoutLines) + "\n"));

                // 归档证据：`--wire` 是否真的落盘不能靠目录列表猜（文件被占用时目录项长度可能滞后）。
                // 取一条长度 + 行数 + 首尾记录，0 字节会直接暴露在这一行里。
                if (Program.WireLogDirectory is { Length: > 0 } wireDir)
                {
                    var wirePath = Coax.Acp.WireLogRecorder.DefaultPath(wireDir, "ui");
                    var wireLines = new List<string> { $"path={wirePath}" };
                    try
                    {
                        // 归档器仍持有写句柄；按 ReadWrite 共享打开才能读到当前内容。
                        var records = Array.Empty<string>();
                        if (File.Exists(wirePath))
                        {
                            using var stream = new FileStream(wirePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var reader = new StreamReader(stream);
                            records = reader.ReadToEnd()
                                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        }
                        wireLines.Add($"bytes={(File.Exists(wirePath) ? new FileInfo(wirePath).Length : 0)}");
                        wireLines.Add($"lines={records.Length}");
                        wireLines.Add($"first={(records.Length > 0 ? records[0][..Math.Min(200, records[0].Length)] : "<empty>")}");
                        wireLines.Add($"last={(records.Length > 0 ? records[^1][..Math.Min(200, records[^1].Length)] : "<empty>")}");
                    }
                    catch (Exception ex)
                    {
                        wireLines.Add("read-failed=" + ex.GetType().Name + ": " + ex.Message);
                    }
                    File.WriteAllText(Path.Combine(dir, "44-wire.probe.txt"), string.Join("\n", wireLines) + "\n");
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // §5 实测：整场取证跑完后的进程峰值内存、GC 堆与调度器耗时；真实 UI 进程，非合成数据。
                _frameTimer?.Stop();
                var gaps = _frameGaps.OrderBy(x => x).ToList();
                var p95 = gaps.Count == 0 ? 0 : gaps[(int)((gaps.Count - 1) * 0.95)];
                var maxGap = gaps.Count == 0 ? 0 : gaps[^1];
                var proc = Process.GetCurrentProcess();
                var peakMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);
                // PeakPagedMemorySize64 对应 PROCESS_MEMORY_COUNTERS.PeakPagefileUsage，即私有提交的进程峰值。
                var peakPrivateMb = proc.PeakPagedMemorySize64 / (1024.0 * 1024.0);
                var gcMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
                var scheduler = UiWorkScheduler.Ui.Describe();
                var longGaps = string.Join("", _longFrameGaps.Select(g =>
                    $"frameGap at={g.At} gapMs={g.GapMs:0.0} stage={g.Stage}\n"));
                // 100-1000 ms 的长帧也按阶段列出前几名：整场的 frameMax 只有一帧时，
                // 光看数值分不清是用户操作还是取证自己的截图/转储。
                var topMid = string.Join(",", _midFrameGaps
                    .OrderByDescending(g => g.GapMs).Take(6)
                    .Select(g => $"{g.Stage}:{g.GapMs:0}"));
                File.WriteAllText(Path.Combine(dir, "99-perf.probe.txt"),
                    $"pid={Environment.ProcessId}\npeakWorkingSetMB={peakMb:0.0}\npeakPrivateMB={peakPrivateMb:0.0}\ngcHeapMB={gcMb:0.0}\n" +
                    $"frameSamples={gaps.Count}\nframeP95Ms={p95:0.0}\nframeMaxMs={maxGap:0.0}\n" +
                    $"frameTop={topMid}\n" +
                    $"scheduler={scheduler}\n" +
                    // 界面侧的确定性计数：同一份取证脚本跑前后两版，可直接对比
                    // 「列宽重排 / 浮层对位 / 可视树回退扫描」的次数。
                    $"ui.layoutApplies={LayoutApplies} ui.flyoutPlacements={FlyoutPlacements} " +
                    $"ui.treeLookups={VisualTreeLookups} ui.treeNodesScanned={VisualNodesScanned}\n" +
                    longGaps);
                _vm?.NoteUi($"[PERF] peakWorkingSet={peakMb:0.0}MB gc={gcMb:0.0}MB frameP95={p95:0.0}ms");
            });

            // 主题切换（GUI 冒烟）：写隔离 home 的夹具主题包 → 应用 → 截图 → 还原并删除夹具。
            // 只覆盖取证的 home；用户配置里的主题包不受影响。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var packDir = Path.Combine(ThemePackService.PacksRoot, "smoke-aot");
                Directory.CreateDirectory(packDir);
                File.WriteAllText(Path.Combine(packDir, "theme.json"),
                    """{"id":"smoke-aot","name":"Smoke AOT","brandSubtitle":"AOT SMOKE","appearance":"dark","colors":{"background":"#101820","panel":"#16212b","panelAlt":"#1b2733","accent":"#ff6b35","accentAlt":"#ffb347","secondary":"#7ec8e3","highlight":"#2a3a4a","text":"#e8eef5","muted":"#8fa3b8","line":"#243444"}}""");
                _vm?.Theme.ReloadPacks();
                _vm?.ApplyThemeByName("smoke-aot", force: true);
            });
            await Task.Delay(1600);
            var themeProbe = new List<string>();
            await Dispatcher.UIThread.InvokeAsync(() => themeProbe.Add(
                $"packs={string.Join(",", _vm?.ThemePacks ?? [])} " +
                $"title='{_vm?.ThemeTitle}' subtitle='{_vm?.ThemeSubtitle}'"));
            await ShotAsync(dir, "51a-theme-switched");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _vm?.ApplyThemeByName(null, force: true);
                themeProbe.Add($"restored title='{_vm?.ThemeTitle}' subtitle='{_vm?.ThemeSubtitle}'");
                try { Directory.Delete(Path.Combine(ThemePackService.PacksRoot, "smoke-aot"), recursive: true); }
                catch { /* 收尾清理失败不影响取证 */ }
                _vm?.Theme.ReloadPacks();
            });
            await Task.Delay(1200);
            await ShotAsync(dir, "51b-theme-restored");
            await Dispatcher.UIThread.InvokeAsync(() =>
                File.WriteAllText(Path.Combine(dir, "51-theme.probe.txt"), string.Join("\n", themeProbe) + "\n"));

            // 计算机操作（复用 dsh 桌面版 cua-mcp）：探测结果 + 实际下发进 session/new 的 MCP 条目。
            // 只读 + 写一份清单文件，不真的操作桌面（cua_run_code 会动鼠标，取证不该冒这个风险）。
            var cuaProbe = new List<string>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_vm is null) return;
                var wasEnabled = _vm.ComputerUseEnabled;
                _vm.RefreshComputerUseCommand.Execute(null);
                cuaProbe.Add($"enabled={wasEnabled}");
                cuaProbe.Add($"consent={_vm.ComputerUseConsent}");
                cuaProbe.Add($"status={_vm.ComputerUseText}");
                cuaProbe.Add($"detail={_vm.ComputerUseDetail}");
                cuaProbe.Add($"tools={_vm.ComputerUseTools}");
                var servers = _vm.BuildSessionMcpServers(_vm.Workspace, "primary");
                cuaProbe.Add("sessionServers=" + string.Join(",", servers.Select(s => (string?)s["name"])));
                // 下发给会话的 dsh-cua 条目（HTTP 中转端点）；按需启动参数来自桌面探测结果。
                var entry = servers.FirstOrDefault(s =>
                    string.Equals((string?)s["name"], DshComputerUse.ServerName, StringComparison.OrdinalIgnoreCase));
                cuaProbe.Add("entry=" + (entry is null ? "(未下发)" : entry.ToJsonString()));
                var spawn = _vm.DetectedComputerUse is { } install
                    ? DshComputerUse.BuildSpawnConfig(install, _vm.Cwd, _vm.ComputerUseConsent).ToJson()
                    : null;
                cuaProbe.Add("spawn=" + (spawn is null ? "(未探测到 dsh 桌面版)" : spawn.ToJsonString()));
                File.WriteAllText(Path.Combine(dir, "43-computer-use.probe.txt"),
                    string.Join("\n", cuaProbe) + "\n");
            });
            await Dispatcher.UIThread.InvokeAsync(() => _vm?.NoteUi($"界面取证完成（{dir}）"));
        }
        catch (Exception ex)
        {
            try
            {
                // 取证中断必须留痕：否则只会看到「少了几张图」，看不出断点与原因。
                File.WriteAllText(Path.Combine(dir, "shot-error.txt"), ex.ToString());
                _vm?.NoteUi("界面取证失败：" + ex.Message);
            }
            catch (Exception) { /* 退出期竞态 */ }
        }
        finally
        {
            _frameTimer?.Stop();
            _frameTimer = null;
            // 夹具只服务于 B3 那一拍；收尾写回原配置，取证跑不再把 home 里的 agents.json 留在 demo 态。
            if (agentsBackup is not null && agentsBackupPath is not null)
            {
                try { File.WriteAllText(agentsBackupPath, agentsBackup); }
                catch (Exception) { /* 退出期竞态 */ }
            }
            if (agentsBackupPath is not null)
            {
                try
                {
                    File.WriteAllText(Path.Combine(dir, "45-agents-restore.probe.txt"),
                        $"path={agentsBackupPath}\nrestored={agentsBackup is not null}\n");
                }
                catch (Exception) { /* 退出期竞态 */ }
            }
            if (Program.ShotExit) Dispatcher.UIThread.Post(Close);
        }
    }

}
#endif
