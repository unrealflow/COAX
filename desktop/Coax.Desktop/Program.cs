using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using ChatACP.WorkerServer.Core.Local;
using Coax.Acp.Remote;
using Coax.Desktop.Services;

namespace Coax.Desktop;

internal static class Program
{
    /// <summary>进程起点：<c>--shot-timeline</c> 的时刻按它折算，而不是按抓到第一帧之后的调用点。</summary>
    public static readonly Stopwatch StartedAt = Stopwatch.StartNew();

    /// <summary>第二个实例转发给已有窗口的参数（工作区 + 要打开的文件）。</summary>
    public sealed record ForwardRequest(string? Cwd, string? File);
    /// <summary>验证钩子：<c>--autorun "文本"</c> 启动后自动发一轮（用于截图取证）。</summary>
    public static string? AutoRunPrompt { get; private set; }

    /// <summary>启动工作目录（默认仓库 TestSpace）。</summary>
    public static string? StartupCwd { get; private set; }

    /// <summary>报文归档目录：<c>--wire &lt;dir&gt;</c>，写出 wire-ui.ndjson 供双跑对照。</summary>
    public static string? WireLogDirectory { get; private set; }

    /// <summary>agent 可执行文件：<c>--agent-path &lt;exe&gt;</c>（替换 grok）。</summary>
    public static string? AgentPath { get; private set; }

    /// <summary>agent 预设：<c>--agent &lt;id&gt;</c>（对应 <c>~/.chatacp/agents.json</c> 的 agents 键）。</summary>
    public static string? AgentId { get; private set; }

    /// <summary><c>--mock</c>：改用 Coax.MockAgent（零额度，供 UI 开发与回归）。</summary>
    public static bool UseMockAgent { get; private set; }

    /// <summary><c>--ssh &lt;[user@]host&gt;</c>：SSH 远端开发模式（目标或 ssh config 的 Host 别名）。</summary>
    public static string? SshTarget { get; private set; }

    /// <summary><c>--ssh-port &lt;n&gt;</c>：SSH 端口（未给时按 ssh config）。</summary>
    public static int SshPort { get; private set; }

    /// <summary><c>--ssh-identity &lt;path&gt;</c>：SSH 私钥路径（未给时按 ssh config / agent）。</summary>
    public static string? SshIdentity { get; private set; }

    /// <summary><c>--attach &lt;path&gt;</c>：取证钩子，按「附件按钮选中了该文件」走同一条插入路径。</summary>
    public static string? AttachPath { get; private set; }

    /// <summary><c>--auto-elicit &lt;秒&gt;</c>：取证时让提问表单可见若干秒后自动提交，避免回合挂起。</summary>
    public static int AutoElicitSeconds { get; private set; }

    /// <summary><c>--exit-after &lt;秒&gt;</c>：到点自动退出（无人值守的取证运行）。</summary>
    public static int ExitAfterSeconds { get; private set; }

    /// <summary><c>--mem-soak-turns &lt;n&gt;</c>：取证钩子，首轮之后继续发 n-1 轮，覆盖长会话内存。</summary>
    public static int MemSoakTurns { get; private set; }

    /// <summary><c>--mem-soak-input</c>：取证钩子，按 250 ms 间隔模拟键鼠输入并滚动会话流。</summary>
    public static bool MemSoakInput { get; private set; }

    /// <summary><c>--mem-soak-images &lt;dir&gt;</c>：取证钩子，把目录里的图片依次灌进共享缓存与查看器页签。</summary>
    public static string? MemSoakImages { get; private set; }

    /// <summary><c>--mem-soak-minimize &lt;秒&gt;</c>：取证钩子，到点最小化 4 s 再恢复。</summary>
    public static int MemSoakMinimizeAt { get; private set; }

    /// <summary><c>--ab-runtime art|blur:&lt;秒&gt;</c>：运行时 A/B，到点关掉艺术层或模糊。</summary>
    public static string? AbRuntime { get; private set; }
    public static string AbRuntimeTarget { get; private set; } = "";
    public static int AbRuntimeAtSec { get; private set; }

    /// <summary><c>--mem-soak-scroll-probe &lt;毫秒&gt;</c>：手动换页删除后的遗留开关，仅为命令行兼容保留，当前无触发点。</summary>
    public static int MemSoakScrollProbeMs { get; private set; }

    /// <summary>
    /// <c>--mem-soak-earlier-pages &lt;n&gt;</c>：soak 到顶时最多翻 n 次「显示更早」，0 = 不限。
    /// 翻满后只滚动不加载，用来把「滚动本身的增长」与「换页灌入历史的增长」分开量。
    /// </summary>
    public static int MemSoakEarlierPages { get; private set; }

    /// <summary>
    /// <c>--mem-soak-scroll-stop &lt;秒&gt;</c>：到点停止写滚动偏移（日志照写），用来量
    /// 「滚动中暂存的对象」在停手后是否被回收：停手后仍增长才是泄漏。
    /// </summary>
    public static int MemSoakScrollStopSec { get; private set; }

    /// <summary><c>--mem-soak-second-session &lt;id&gt;</c>：首条回放开始后再并发载入一条会话。</summary>
    public static string? MemSoakSecondSession { get; private set; }

    /// <summary><c>--mem-soak-gc-at &lt;秒&gt;</c>：到点投递一次收尾 GC 请求（不最小化）。</summary>
    public static int MemSoakGcAt { get; private set; }

    /// <summary><c>--mem-soak-cancel-second</c>：并发载入第二条后立刻撤掉它的收尾待办。</summary>
    public static bool MemSoakCancelSecond { get; private set; }

    /// <summary>
    /// <c>--mem-replay &lt;sessionId&gt;</c>：取证钩子，用一条空的 mock 会话按真实事件节奏重放
    /// Grok 档案的尾部窗口（走与 live 相同的 <c>ApplyUpdate</c> 路径）。静态 <c>--load-session</c>
    /// 一次性灌完所有事件，看不到流式 churn 造成的峰值；这个开关用来复现「一边流式一边涨」。
    /// </summary>
    public static string? MemReplaySession { get; private set; }

    /// <summary><c>--mem-replay-per-min &lt;n&gt;</c>：重放速率（事件 / 分钟），默认 20。</summary>
    public static int MemReplayPerMinute { get; private set; } = 20;

    /// <summary><c>--mem-replay-minutes &lt;n&gt;</c>：重放时长（分钟），默认 30；期间循环使用尾部窗口。</summary>
    public static int MemReplayMinutes { get; private set; } = 30;

    /// <summary><c>--mem-replay-gap-ms &lt;ms&gt;</c>：事件之间的固定间隔；0 表示按 <see cref="MemReplayPerMinute"/> 计算。</summary>
    public static int MemReplayGapMs { get; private set; }

    /// <summary>
    /// <c>--mem-replay-all</c>：从文件尾按 <c>ReadBefore</c> 逐页回翻到文件头，重放整份档案
    /// （默认只重放尾部窗口）。用于复现 1 GB 级别的长会话：行数 / 字符数由真实档案决定。
    /// </summary>
    public static bool MemReplayAll { get; private set; }

    /// <summary><c>--shot &lt;dir&gt;</c>：界面取证模式，按工作台页签逐屏渲染 PNG 到该目录。</summary>
    public static string? ShotDirectory { get; private set; }

    /// <summary><c>--shot-wait &lt;秒&gt;</c>：取证前等待（外部探针可先经 MCP 造好状态）。默认 3。</summary>
    public static int ShotWaitSeconds { get; private set; } = 3;

    /// <summary><c>--shot-exit</c>：取完图自动关窗（配合 <c>--shot</c> 做无人值守取证）。</summary>
    public static bool ShotExit { get; private set; }

    /// <summary>
    /// <c>--shot-timeline &lt;秒列表&gt;</c>（例如 <c>0.2,0.6,1.2,2.0</c>）：从窗口可见起按时刻各抓一帧，
    /// 用于核对启动骨架在首帧即可见、列宽与主题不跳变（设计文档 §4.5）。
    /// </summary>
    public static double[] ShotTimeline { get; private set; } = [];

    /// <summary>
    /// <c>--shot-quiet</c>：静默取证。窗口不进任务栏、不抢前台并挪到屏幕外，
    /// 缩放验证改成程序化改尺寸（不注入鼠标），可在后台跑而不打扰正在使用机器的人。
    /// </summary>
    public static bool ShotQuiet { get; private set; }

    /// <summary>取证流程当前步骤名，只用于把窗口动作与步骤对上号（静默取证排障）。</summary>
    public static string ShotStage { get; set; } = "";

    /// <summary>
    /// <c>--load-session &lt;sessionId&gt;</c>：启动即按该历史会话走一次 <c>session/load</c>，
    /// 用来在真窗口里复现「点历史条目载入」的耗时与卡顿（走同一条 <c>CreateSessionAsync</c> 路径）。
    /// </summary>
    public static string? LoadSessionId { get; private set; }

    /// <summary>
    /// <c>--grok-home &lt;dir&gt;</c>：把 grok 会话历史根指向隔离目录（取证用）。
    /// 会话列表 / 重命名 / 删除都在该目录里发生，不碰真实 <c>~/.grok</c>。
    /// </summary>
    public static string? GrokHome { get; private set; }

    /// <summary>
    /// leader 共享后端默认开启（对齐 ChatACP 的 grok 预设）：会话优先接入已运行的
    /// <c>grok agent leader</c>，失败回退本地 stdio；<c>--no-leader</c> 关闭。
    /// </summary>
    public static bool UseLeader { get; private set; } = true;

    /// <summary><c>--leader-pipe</c>：显式 leader 管道名 / 路径。</summary>
    public static string? LeaderPipe { get; private set; }

    /// <summary><c>--leader-socket</c>：显式 leader socket 路径（默认 <c>~/.grok/leader.sock</c>）。</summary>
    public static string? LeaderSocket { get; private set; }

    /// <summary>启动时由「打开方式」带进来的文件（不带 <c>--</c> 的位置参数）。</summary>
    public static string? StartupFile { get; private set; }

    /// <summary>已有实例收到的转发请求（窗口订阅后切工作区 / 打开文件）。</summary>
    public static event Action<ForwardRequest>? Forwarded;

    private static Mutex? _instanceMutex;
    private static string _pipeName = "coax-desktop-" + Environment.UserName.Replace('\\', '_');
    private static string _mutexName = @"Local\" + _pipeName;
    private static readonly object ForwardGate = new();
    private static ForwardRequest? _pendingForward;

    /// <summary>单实例转发单行 JSON 的字符上限（S-15）：超限无换行即断开连接。</summary>
    internal const int MaxForwardLineChars = 64 * 1024;

    /// <summary>转发投递到 UI 线程的入口（测试可替换，避免依赖 Avalonia 平台初始化）。</summary>
    internal static Action<Action> PostToUi { get; set; } = static action =>
        Avalonia.Threading.Dispatcher.UIThread.Post(action);

    [STAThread]
    public static void Main(string[] args)
    {
        // A1：独立 PTY 宿主模式。窗口进程拉起本程序时带 --pty-host；这条分支不初始化 Avalonia，
        // 也不参与单实例判定（宿主可以比窗口活得久）。
        if (Array.IndexOf(args, PtyHostProtocol.HostSwitch) >= 0)
        {
            Environment.ExitCode = PtyHostServer.Run(args);
            return;
        }
        // F5：薄 CLI（脚本面）。不初始化 Avalonia、不抢焦点，只转发宿主工具桥。
        if (Array.IndexOf(args, Services.CoaxCli.Switch) >= 0)
        {
            Environment.ExitCode = Services.CoaxCli.Run(args);
            return;
        }
        StartTrace.Mark("process.start");
        // A5：本地崩溃转储（默认不上报）；取证可用 COAX_CRASH_DIR 指向隔离目录。
        Services.CrashDump.Install();
        // 交互进程要低延迟，但不能用 SustainedLowLatency 换内存：它把 gen2 一直压在后台，
        // 堆与 LOH 只涨不收（实测空闲堆 250 MB、私有提交 395 MB）。默认的 Interactive 仍走
        // 并发 gen2；真正的停顿由 MemoryGuard 在空闲窗口做一次压缩回收。
        try { System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.Interactive; }
        catch (Exception) { /* 运行时不允许改时保持默认 */ }
        // 取证模式：把 Avalonia 的日志（绑定错误走 Warning 级）落到文件。
        // LogToTrace 在无调试器时没有监听者，err.txt 为 0 字节并不能证明没有绑定错误。
        if (Environment.GetEnvironmentVariable("COAX_LOG_TRACE") is { Length: > 0 } logTrace)
        {
            try
            {
                System.Diagnostics.Trace.Listeners.Add(
                    new System.Diagnostics.TextWriterTraceListener(logTrace));
                System.Diagnostics.Trace.AutoFlush = true;
            }
            catch (Exception) { /* 取证辅助：写不了日志不拦启动 */ }
        }
        ParseArgs(args);
#if COAX_PROBE
        // 探针运行：真实工作区的主从状态只读；仅 master-worker 探针显式登记的临时工作区可写。
        if (ShotDirectory is { Length: > 0 } || ProbeSummary.ProbeRequested)
            Services.MasterWorker.MasterWorkerStore.EnableProbeGuard();
#endif
        // SSH 远端开发模式：启动即连接远端主机守护进程，默认工作区 = 远端用户主目录。
        if (!string.IsNullOrWhiteSpace(SshTarget))
        {
            try
            {
                var remote = SshRemote.Connect(new SshConnectionOptions
                {
                    Target = SshTarget!,
                    Port = SshPort > 0 ? SshPort : null,
                    IdentityFile = string.IsNullOrWhiteSpace(SshIdentity) ? null : SshIdentity,
                }, message => System.Diagnostics.Trace.WriteLine(message));
                if (string.IsNullOrWhiteSpace(StartupCwd)) StartupCwd = remote.Profile.Home;
            }
            catch (Exception ex)
            {
                var message = "SSH-CONNECT-FAILED " + ex.Message;
                Console.Error.WriteLine(message);
                System.Diagnostics.Trace.WriteLine(message);
                if (ShotDirectory is null) ShowSshConnectFailed(message);
                Environment.ExitCode = 2;
                return;
            }
        }
        // RenderDoc 应用内捕获触发器：仅在 COAX_RENDERDOC_DIR 设置时生效。
        RenderDocCapture.Initialize();

#if !COAX_PROBE
        // U-01：取证链路（CaptureEvidenceAsync 产图、--shot-exit 关窗）只编进探针构建；生产构建若继续启动，
        // 表现为 0 张 PNG 且 --shot-exit 永不关窗（run.ps1 -Wait 一直等），所以这里直接报错退出。
        if (ShotRequiresProbe)
        {
            const string shotNeedsProbe =
                "SHOT-NEEDS-PROBE：当前产物不含取证链路（未以 -Probe / COAX_PROBE 构建）；" +
                "请用 pwsh -File probe.ps1 shot <场景>，或先 build.ps1 -Dev -Fast -Probe -OutDir artifacts\\probe\\bin 再运行。";
            Console.Error.WriteLine(shotNeedsProbe);
            System.Diagnostics.Trace.WriteLine(shotNeedsProbe);
            Environment.ExitCode = 2;
            return;
        }
#endif

        // 显式 --mock 但找不到模拟 agent 时不能静默回退到真实 agent：那会烧真实额度、产生真实副作用，
        // 回归与取证会拿到不属于 mock 的数据。直接报错退出，让调用方看到缺件。
        if (UseMockAgent && ResolveMockAgent() is null)
        {
            var missing =
                $"MOCK-AGENT-MISSING：已指定 --mock，但应用目录与仓库构建输出里都没有 {MockAgentFileName}";
            Console.Error.WriteLine(missing);
            System.Diagnostics.Trace.WriteLine(missing);
            Environment.ExitCode = 2;
            return;
        }

        // 取证：把 grok 会话历史根指向隔离目录（会话列表 / 重命名 / 删除都不碰真实 ~/.grok）。
        if (!string.IsNullOrWhiteSpace(GrokHome))
        {
            ChatACP.WorkerServer.Core.Acp.GrokSessionDisk.HomeOverride = Path.GetFullPath(GrokHome);
        }

        // 单实例按配置组隔离：同一个 CHATACP_HOME（或同一个 --shot 目录）共享一个窗口，
        // 不同组各自独立。取证运行可并行，而同一配置根下再启动仍走「转发 + 退出」。
        var groupRoot = ShotDirectory ?? SharedConfig.Home;
        // SSH 实例单独分组：与常规 COAX 并存，互相不占单实例互斥体 / 转发管道。
        if (!string.IsNullOrWhiteSpace(SshTarget))
            groupRoot += "|ssh:" + SshTarget + "|" + SshPort + "|" + SshIdentity;
        var groupKey = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(groupRoot).ToLowerInvariant())))[..12];
        _pipeName = "coax-desktop-" + Environment.UserName.Replace('\\', '_') + "-" + groupKey;
        _mutexName = @"Local\" + _pipeName;

        var openFile = StartupFile;
        if (!TryBecomePrimary())
        {
            // 第二个实例：把工作区 / 文件交给已有窗口后退出。
            if (TryForwardToRunningInstance(StartupCwd, openFile)) return;
            // 管道不可用可能只是旧实例正在退出：等互斥体释放后接管。
            for (var i = 0; i < 20 && !TryBecomePrimary(); i++) Thread.Sleep(100);
            if (_instanceMutex is null) return;
        }
        StartPipeServer();

        StartTrace.Mark("instance.ready");
        // C-26：组合根显式持有调度入口（保留测试替换点）；PF3 取证运行对实例开启归因。
        UiWorkScheduler.Ui = new UiWorkScheduler();
        // PF3：取证运行默认开启按来源的长帧归因；正常运行保持关闭（诊断面打开时再启用）。
        if (ShotDirectory is { Length: > 0 }) UiWorkScheduler.Ui.SourceAttributionEnabled = true;
        // ACP 宿主是 agent 的父进程：界面退出时一并收掉，父进程 watchdog 再兜一层。
        // A1 终端宿主相反：正常退出保留独立宿主（无会话时 30 分钟自行结束），重开窗口可接回；
        // 只有取证运行在进程退出时清理，避免探针中途失败留下无人接管的 shell。
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RunProcessExitCleanup();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => StopPrivateLeaderQuietly();
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally
        {
            RunProcessExitCleanup();
        }
        // 探针运行：把断言行汇总成 probe.json，并按「全绿 0 / 有红 1 / 未跑完 2」收口退出码。
#if COAX_PROBE
        if (ProbeSummary.ProbeRequested && ShotDirectory is { Length: > 0 } probeDir)
            Environment.ExitCode = ProbeSummary.Commit(probeDir);
#endif
    }

    /// <summary>
    /// B4-2：进程退出清理（ProcessExit 与 finally 共用）。有组合根挂钩时走统一关闭顺序表的
    /// 退出兜底（计时器 → 通道 → 后台释放排空），否则退回旧的三步。
    /// </summary>
    private static void RunProcessExitCleanup()
    {
        if (ShotDirectory is { Length: > 0 }) Services.TerminalSessionRegistry.Shared.KillAll();
        try
        {
            if (App.Services?.GetService(typeof(AppShutdownHooks)) is AppShutdownHooks shutdown)
            {
                AppShutdown.RunExitTail(shutdown);
                return;
            }
        }
        catch (Exception) { /* 组合根尚未建立 */ }
        Coax.Acp.AcpHostTransport.Shutdown();
        StopPrivateLeaderQuietly();
        try { SshRemote.Shutdown(); } catch (Exception) { /* 退出期竞态 */ }
        QuickOpenService.Shutdown();
        WaitForToolOutputReleases();
    }

    /// <summary>进程级兜底：终止 COAX 私有 leader（JobObject 已能在强杀时兜底，这里重复置幂等）。</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    /// <summary>SSH 连接失败提示：图形启动没有控制台，弹一次系统对话框；无人值守取证运行（--shot）只写 stderr / Trace。</summary>
    private static void ShowSshConnectFailed(string message)
    {
        try { MessageBoxW(IntPtr.Zero, message, "COAX SSH 模式", 0x10); }
        catch (Exception) { /* 无桌面会话时退回 stderr */ }
    }

    private static void StopPrivateLeaderQuietly()
    {
        try { Coax.Acp.Leader.GrokPrivateLeaderSupervisor.Shared.Shutdown(); }
        catch (Exception) { /* 退出期竞态 */ }
    }

    /// <summary>退出路径有界等待后台工具正文释放（裁剪路径仍异步登记）；超时记录剩余数后继续退出。</summary>
    internal static void WaitForToolOutputReleases()
    {
        if (Coax.Acp.ToolOutputReleaseRegistry.WaitForPending(TimeSpan.FromSeconds(2), out var remaining)) return;
        if (StartTrace.Enabled)
            StartTrace.Mark($"tooloutput.release.pending n={remaining}");
        System.Diagnostics.Trace.WriteLine($"[tool-output] 退出等待超时 pending={remaining}");
    }

    /// <summary>命令行参数声明式单一表（U-01）：同时驱动解析与「是否带值」判定，避免双份清单漂移。</summary>
    private sealed record ArgSpec(string Name, bool TakesValue, Action<string?> Apply);

    private static readonly ArgSpec[] ArgTable =
    [
        new("--autorun", true, v => AutoRunPrompt = v),
        new("--cwd", true, v => StartupCwd = v),
        new("--wire", true, v => WireLogDirectory = v),
        new("--agent-path", true, v => AgentPath = v),
        new("--agent", true, v => AgentId = v),
        new("--mock", false, _ => UseMockAgent = true),
        new("--ssh", true, v => SshTarget = string.IsNullOrWhiteSpace(v) ? null : v.Trim()),
        new("--ssh-port", true, v => SshPort = int.TryParse(v, out var sshPort) ? sshPort : 0),
        new("--ssh-identity", true, v => SshIdentity = string.IsNullOrWhiteSpace(v) ? null : v.Trim()),
        new("--attach", true, v => AttachPath = v),
        new("--load-session", true, v => LoadSessionId = v),
        new("--grok-home", true, v => GrokHome = v),
        new("--leader", false, _ => UseLeader = true),
        new("--no-leader", false, _ => UseLeader = false),
        new("--leader-pipe", true, v => { LeaderPipe = v; UseLeader = true; }),
        new("--leader-socket", true, v => { LeaderSocket = v; UseLeader = true; }),
        new("--auto-elicit", true, v => AutoElicitSeconds = int.TryParse(v, out var seconds) ? seconds : 0),
        new("--exit-after", true, v => ExitAfterSeconds = int.TryParse(v, out var exitIn) ? exitIn : 0),
        new("--mem-soak-turns", true, v =>
        {
            if (int.TryParse(v, out var soakTurns)) MemSoakTurns = Math.Max(0, soakTurns);
        }),
        new("--mem-soak-input", false, _ => MemSoakInput = true),
        new("--mem-soak-images", true, v => MemSoakImages = v),
        new("--mem-soak-minimize", true, v =>
        {
            if (int.TryParse(v, out var soakMinAt)) MemSoakMinimizeAt = Math.Max(1, soakMinAt);
        }),
        new("--ab-runtime", true, v =>
        {
            AbRuntime = v;
            var abParts = (v ?? "").Split(':');
            if (abParts.Length == 2 && int.TryParse(abParts[1], out var abAt))
            {
                AbRuntimeTarget = abParts[0];
                AbRuntimeAtSec = Math.Max(1, abAt);
            }
        }),
        new("--mem-soak-scroll-probe", true, v =>
        {
            if (int.TryParse(v, out var scrollProbeMs)) MemSoakScrollProbeMs = Math.Max(1, scrollProbeMs);
        }),
        new("--mem-soak-earlier-pages", true, v =>
        {
            if (int.TryParse(v, out var earlierPages)) MemSoakEarlierPages = Math.Max(0, earlierPages);
        }),
        new("--mem-soak-scroll-stop", true, v =>
        {
            if (int.TryParse(v, out var scrollStop)) MemSoakScrollStopSec = Math.Max(0, scrollStop);
        }),
        new("--mem-soak-second-session", true, v => MemSoakSecondSession = v),
        new("--mem-soak-gc-at", true, v =>
        {
            if (int.TryParse(v, out var soakGcAt)) MemSoakGcAt = Math.Max(1, soakGcAt);
        }),
        new("--mem-soak-cancel-second", false, _ => MemSoakCancelSecond = true),
        new("--mem-replay", true, v => MemReplaySession = v),
        new("--mem-replay-per-min", true, v =>
        {
            if (int.TryParse(v, out var replayPerMin)) MemReplayPerMinute = Math.Max(1, replayPerMin);
        }),
        new("--mem-replay-minutes", true, v =>
        {
            if (int.TryParse(v, out var replayMinutes)) MemReplayMinutes = Math.Max(1, replayMinutes);
        }),
        new("--mem-replay-gap-ms", true, v =>
        {
            if (int.TryParse(v, out var replayGap)) MemReplayGapMs = Math.Max(0, replayGap);
        }),
        new("--mem-replay-all", false, _ => MemReplayAll = true),
        new("--shot", true, v => ShotDirectory = v),
        new("--shot-wait", true, v => ShotWaitSeconds = int.TryParse(v, out var shotWait) ? shotWait : 3),
        new("--shot-exit", false, _ => ShotExit = true),
        new("--shot-timeline", true, v =>
        {
            ShotTimeline = (v ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var at) ? at : -1)
                .Where(at => at >= 0)
                .OrderBy(at => at)
                .ToArray();
        }),
        new("--shot-quiet", false, _ => ShotQuiet = true),
    ];

    private static readonly Dictionary<string, ArgSpec> ArgByName =
        ArgTable.ToDictionary(s => s.Name, StringComparer.Ordinal);

    /// <summary>
    /// U-01：按声明式表解析命令行；<c>--</c> 之后剩余参数全部按位置参数处理（仍要求文件存在），
    /// 未知 <c>--flag</c> 不进位置参数，带值开关后的取值不会被当成待打开文件。
    /// </summary>
    internal static void ParseArgs(string[] args)
    {
        var afterSeparator = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!afterSeparator && arg == "--")
            {
                afterSeparator = true;
                continue;
            }
            if (!afterSeparator && ArgByName.TryGetValue(arg, out var spec))
            {
                if (!spec.TakesValue)
                {
                    spec.Apply(null);
                }
                else if (i + 1 < args.Length)
                {
                    spec.Apply(args[++i]);
                }
                continue;
            }
            if ((afterSeparator || !arg.StartsWith("--", StringComparison.Ordinal)) &&
                File.Exists(arg) && (i == 0 || !IsValueFlag(args[i - 1])))
            {
                StartupFile = Path.GetFullPath(arg);
            }
        }
    }

    private static bool IsValueFlag(string arg) =>
        ArgByName.TryGetValue(arg, out var spec) && spec.TakesValue;

    /// <summary>
    /// U-01：取证参数只在探针构建（定义 <c>COAX_PROBE</c>）内有效；生产构建收到这些参数时
    /// 由 <see cref="Main"/> 以非 0 退出码快速失败，避免静默不产图、<c>--shot-exit</c> 无人关窗而挂住。
    /// </summary>
    internal static bool ShotRequiresProbe =>
        ShotDirectory is { Length: > 0 } || ShotExit || ShotTimeline.Length > 0 || ShotQuiet;

#if COAX_PROBE
    /// <summary>U-01 探针构建标记：只在 -Probe（COAX_PROBE）构建里存在，供 run.ps1 判定产物是否含取证链路。</summary>
    internal static void ProbeBuildMarker() { }
#endif

    /// <summary>测试缝（U-01）：把静态参数恢复为默认值，避免参数解析用例互相串扰。</summary>
    internal static void ResetArgsForTest()
    {
        AutoRunPrompt = null;
        StartupCwd = null;
        WireLogDirectory = null;
        AgentPath = null;
        AgentId = null;
        UseMockAgent = false;
        SshTarget = null;
        SshPort = 0;
        SshIdentity = null;
        AttachPath = null;
        AutoElicitSeconds = 0;
        ExitAfterSeconds = 0;
        MemSoakTurns = 0;
        MemSoakInput = false;
        MemSoakImages = null;
        MemSoakMinimizeAt = 0;
        AbRuntime = null;
        AbRuntimeTarget = "";
        AbRuntimeAtSec = 0;
        MemSoakScrollProbeMs = 0;
        MemSoakEarlierPages = 0;
        MemSoakScrollStopSec = 0;
        MemSoakSecondSession = null;
        MemSoakGcAt = 0;
        MemSoakCancelSecond = false;
        MemReplaySession = null;
        MemReplayPerMinute = 20;
        MemReplayMinutes = 30;
        MemReplayGapMs = 0;
        MemReplayAll = false;
        ShotDirectory = null;
        ShotWaitSeconds = 3;
        ShotExit = false;
        ShotTimeline = [];
        ShotQuiet = false;
        LoadSessionId = null;
        GrokHome = null;
        UseLeader = true;
        LeaderPipe = null;
        LeaderSocket = null;
        StartupFile = null;
    }

    /// <summary>
    /// 用命名互斥体判定第一个实例：互斥体在进程退出（含崩溃）时由内核释放，
    /// 不需要靠「探测管道失败」来推断，第一实例因此不付连接超时。
    /// </summary>
    private static bool TryBecomePrimary()
    {
        if (_instanceMutex is not null) return true;
        try
        {
            var mutex = new Mutex(initiallyOwned: true, _mutexName, out var createdNew);
            if (!createdNew)
            {
                // 已有实例持着同名互斥体；本进程不持有所有权，释放句柄即可。
                mutex.Dispose();
                return false;
            }
            _instanceMutex = mutex;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>把启动参数转给已有窗口；连不上说明本进程是第一个实例。</summary>
    private static bool TryForwardToRunningInstance(string? cwd, string? file)
    {
        var payload = JsonSerializer.Serialize(new ForwardRequest(cwd, file), ProgramJsonContext.Default.ForwardRequest);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
                client.Connect(500);
                using var writer = new StreamWriter(client) { AutoFlush = true };
                writer.WriteLine(payload);
                return true;
            }
            catch
            {
                Thread.Sleep(150);
            }
        }
        return false;
    }

    /// <summary>
    /// 窗口还没订阅时先把请求留住，等 <see cref="MainWindow"/> 建好再取走。
    /// 窗口订阅后统一投递到 UI 线程触发 <see cref="Forwarded"/>（S-15：管道读线程不直接碰窗口状态）；
    /// 无订阅者时不触碰 <see cref="Avalonia.Threading.Dispatcher.UIThread"/>（平台尚未初始化，B1-A 复审 P1-1）。
    /// </summary>
    internal static void Deliver(ForwardRequest request)
    {
        if (Forwarded is null)
        {
            lock (ForwardGate) _pendingForward = request;
            return;
        }
        try
        {
            PostToUi(() =>
            {
                var handler = Forwarded;
                if (handler is not null)
                {
                    handler(request);
                    return;
                }
                lock (ForwardGate) _pendingForward = request;
            });
        }
        catch (Exception)
        {
            // 调度器未初始化或已关闭：退回挂起，不丢请求（窗口挂载时由 TakePendingForward 取走）。
            lock (ForwardGate) _pendingForward = request;
        }
    }

    /// <summary>
    /// 有界读取单实例管道的一行 JSON（S-15）：超过 <paramref name="maxChars"/> 个字符仍未遇到换行
    /// 时返回 null 并置 <paramref name="exceeded"/>，调用方断开连接。
    /// </summary>
    internal static string? ReadBoundedLine(TextReader reader, int maxChars, out bool exceeded)
    {
        exceeded = false;
        var sb = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var n = reader.Read(buffer, 0, buffer.Length);
            if (n <= 0) return sb.Length == 0 ? null : sb.ToString();
            for (var i = 0; i < n; i++)
            {
                var c = buffer[i];
                if (c == '\n')
                {
                    if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                    return sb.ToString();
                }
                sb.Append(c);
                if (sb.Length > maxChars)
                {
                    exceeded = true;
                    return null;
                }
            }
        }
    }

    /// <summary>取走窗口创建前到达的转发请求；没有则返回 null。</summary>
    public static ForwardRequest? TakePendingForward()
    {
        lock (ForwardGate)
        {
            var pending = _pendingForward;
            _pendingForward = null;
            return pending;
        }
    }

    /// <summary>第一个实例开命名管道服务；收到的请求回到 UI 线程由窗口处理。</summary>
    private static void StartPipeServer()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = LocalEndpointPolicy.CreateUserPipe(_pipeName, PipeDirection.In, 1);
                    server.WaitForConnection();
                    using var reader = new StreamReader(server);
                    var line = ReadBoundedLine(reader, MaxForwardLineChars, out var exceeded);
                    // 超长无换行：离开 using 作用域即断开连接，不把整段数据留在内存里（S-15）。
                    if (exceeded) continue;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var request = JsonSerializer.Deserialize(line, ProgramJsonContext.Default.ForwardRequest);
                    if (request is not null) Deliver(request);
                }
                catch
                {
                    // 管道被占用 / 对端断开：稍候重开，别让线程退出。
                    Thread.Sleep(250);
                }
            }
        })
        {
            IsBackground = true,
            Name = "coax-single-instance",
        };
        thread.Start();
    }

    private static readonly object ExitGate = new();
    private static System.Timers.Timer? _exitTimer;

    /// <summary>测试缝（U-02）：触发后是否还有存活计时器。</summary>
    internal static bool ExitTimerPendingForTest => _exitTimer is not null;

    /// <summary>以 <c>--exit-after</c> 到点自动退出（无人值守取证）。重复调用幂等。</summary>
    public static void ScheduleExit()
    {
        if (ExitAfterSeconds <= 0) return;
        ScheduleExitCore(TimeSpan.FromSeconds(ExitAfterSeconds), ShutdownDesktopForExit);
    }

    /// <summary>计时器核心（U-02）：单实例、触发后先 Stop / Dispose 并清字段，再执行回调。</summary>
    internal static void ScheduleExitCore(TimeSpan delay, Action onElapsed)
    {
        lock (ExitGate)
        {
            if (_exitTimer is not null) return;
            var timer = new System.Timers.Timer(Math.Max(1, delay.TotalMilliseconds)) { AutoReset = false };
            _exitTimer = timer;
            timer.Elapsed += (_, _) =>
            {
                try
                {
                    timer.Stop();
                    timer.Dispose();
                    lock (ExitGate)
                    {
                        if (ReferenceEquals(_exitTimer, timer)) _exitTimer = null;
                    }
                    onElapsed();
                }
                catch
                {
                    // 关窗期竞态：退出失败不影响主流程。
                }
            };
            timer.Start();
        }
    }

    /// <summary>测试缝（U-02）：释放计时器并清字段。</summary>
    internal static void ResetExitTimerForTest()
    {
        lock (ExitGate)
        {
            _exitTimer?.Stop();
            _exitTimer?.Dispose();
            _exitTimer = null;
        }
    }

    private static void ShutdownDesktopForExit()
    {
        // B4-2：退出路径先停进程级计时器（MemoryGuard → AutomationCron；幂等，关窗路径已停则直接返回）。
        try
        {
            if (App.Services?.GetService(typeof(AppShutdownHooks)) is AppShutdownHooks shutdown)
                AppShutdown.StopTimers(shutdown);
            else if (App.Services?.GetService(typeof(MemoryGuardHost)) is MemoryGuardHost guardHost)
                guardHost.Stop();
        }
        catch { /* 退出期竞态 */ }
        try
        {
            if (Avalonia.Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown());
            }
        }
        catch
        {
            // 关窗期竞态：退出失败不影响主流程。
        }
    }

    /// <summary>当前构建的 TFM 目录名（如 <c>net10.0</c>）：仓库内回退路径按它拼，避免升级后找不到 MockAgent。</summary>
    public static string TargetFrameworkFolder { get; } = ComputeTargetFrameworkFolder();

    private static string ComputeTargetFrameworkFolder()
    {
        var name = typeof(Program).Assembly
            .GetCustomAttributes(typeof(System.Runtime.Versioning.TargetFrameworkAttribute), false)
            .OfType<System.Runtime.Versioning.TargetFrameworkAttribute>()
            .FirstOrDefault()?.FrameworkName;
        var version = name?.Split("Version=v", StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return string.IsNullOrEmpty(version) ? "net10.0" : "net" + version;
    }

    private static string MockAgentFileName =>
        OperatingSystem.IsWindows() ? "Coax.MockAgent.exe" : "Coax.MockAgent";

    // Linux 文件系统区分大小写：artifacts 输出目录为小写 debug / release。
    private static readonly string[] ConfigFolders = ["Debug", "Release", "debug", "release"];

    /// <summary>定位模拟 agent：先看应用目录，再回退到仓库构建输出。</summary>
    public static string? ResolveMockAgent()
    {
        var fileName = MockAgentFileName;
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, fileName),
        };

        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var binDir = Path.GetDirectoryName(Path.GetDirectoryName(appDir));
        if (!string.IsNullOrEmpty(binDir))
        {
            foreach (var config in ConfigFolders)
            {
                candidates.Add(Path.Combine(binDir, "Coax.MockAgent", config, fileName));
                candidates.Add(Path.Combine(binDir, "Coax.MockAgent", "bin", config,
                    TargetFrameworkFolder, fileName));
            }
        }

        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            foreach (var config in ConfigFolders)
            {
                candidates.Add(Path.Combine(dir, "desktop", "Coax.MockAgent", "bin", config,
                    TargetFrameworkFolder, fileName));
                candidates.Add(Path.Combine(dir, "Coax.MockAgent", "bin", config,
                    TargetFrameworkFolder, fileName));
            }
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }

        // 同一仓库里 Debug / Release 都可能是旧产物：取最新写入的那份，
        // 避免陈旧的 Debug 副本盖过刚编出的 Release mock。
        return candidates
            .Where(File.Exists)
            .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
            .FirstOrDefault();
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // GPU 渲染：GLES 经 ANGLE 落到 D3D11。驱动 / 远程桌面 / 虚拟机不可用时按顺序回退软件光栅。
            .With(new Win32PlatformOptions
            {
                RenderingMode = RenderModes(),
                CompositionMode = CompositionModes(),
            })
            .With(new SkiaOptions
            {
                // 默认 28 MB（Avalonia 自带）。取证开关 COAX_GPU_CACHE_MB 用来验证
                // Skia GPU 资源缓存与原生私有提交的关系。
                MaxGpuResourceSizeBytes = GpuResourceBytes(),
            })
            .WithInterFont()
            .LogToTrace();

    /// <summary>
    /// 渲染后端：默认 ANGLE（AngleEgl 优先，驱动 / 远程桌面 / 虚拟机不可用时按顺序回退软件光栅）。
    /// 本轮同构建 diff-5k 探针实测：<c>software</c> 约省 95MB priv、GPU 0、线程 173→37，
    /// 但 DP1d / DP3 两项滚动指标超阈值，属可选低内存模式；默认保持 ANGLE。
    /// <c>COAX_RENDER=angle|gpu|vulkan|wgl|software</c> 显式指定后端；未设置 / 未知 / 大小写混用均按小写归一。
    /// </summary>
    internal static IReadOnlyList<Win32RenderingMode> RenderModesFor(string? env) =>
        (env ?? "").Trim().ToLowerInvariant() switch
        {
            "angle" or "gpu" => new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Software },
            "vulkan" => new[] { Win32RenderingMode.Vulkan, Win32RenderingMode.Software },
            "wgl" => new[] { Win32RenderingMode.Wgl, Win32RenderingMode.Software },
            "software" => new[] { Win32RenderingMode.Software },
            _ => new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Software },
        };

    private static IReadOnlyList<Win32RenderingMode> RenderModes() =>
        RenderModesFor(Environment.GetEnvironmentVariable("COAX_RENDER"));

    /// <summary>取证开关：Skia GPU 资源缓存上限（MB）；未设置时用 Avalonia 默认值。</summary>
    private static long? GpuResourceBytes() =>
        int.TryParse(Environment.GetEnvironmentVariable("COAX_GPU_CACHE_MB"), out var mb) && mb > 0
            ? mb * 1024L * 1024L
            : new SkiaOptions().MaxGpuResourceSizeBytes;

    private static IReadOnlyList<Win32CompositionMode> CompositionModes() =>
        CompositionModesFor(Environment.GetEnvironmentVariable("COAX_COMPOSE"));

    /// <summary>合成模式：未设置 / 未知用 WinUIComposition 优先、回退 RedirectionSurface。</summary>
    internal static IReadOnlyList<Win32CompositionMode> CompositionModesFor(string? env) =>
        (env ?? "").Trim().ToLowerInvariant() switch
        {
            "redirection" => new[] { Win32CompositionMode.RedirectionSurface },
            "dxgi" => new[] { Win32CompositionMode.LowLatencyDxgiSwapChain },
            "direct" => new[] { Win32CompositionMode.DirectComposition },
            _ => new[]
            {
                Win32CompositionMode.WinUIComposition,
                Win32CompositionMode.RedirectionSurface,
            },
        };
}
