using Avalonia;

namespace Coax.Desktop;

internal static class Program
{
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

    /// <summary><c>--attach &lt;path&gt;</c>：取证钩子，按「附件按钮选中了该文件」走同一条插入路径。</summary>
    public static string? AttachPath { get; private set; }

    /// <summary><c>--auto-elicit &lt;秒&gt;</c>：取证时让提问表单可见若干秒后自动提交，避免回合挂起。</summary>
    public static int AutoElicitSeconds { get; private set; }

    /// <summary><c>--exit-after &lt;秒&gt;</c>：到点自动退出（无人值守的取证运行）。</summary>
    public static int ExitAfterSeconds { get; private set; }

    /// <summary><c>--shot &lt;dir&gt;</c>：界面取证模式，按工作台页签逐屏渲染 PNG 到该目录。</summary>
    public static string? ShotDirectory { get; private set; }

    /// <summary><c>--shot-wait &lt;秒&gt;</c>：取证前等待（外部探针可先经 MCP 造好状态）。默认 3。</summary>
    public static int ShotWaitSeconds { get; private set; } = 3;

    /// <summary><c>--shot-exit</c>：取完图自动关窗（配合 <c>--shot</c> 做无人值守取证）。</summary>
    public static bool ShotExit { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--autorun" when i + 1 < args.Length:
                    AutoRunPrompt = args[++i];
                    break;
                case "--cwd" when i + 1 < args.Length:
                    StartupCwd = args[++i];
                    break;
                case "--wire" when i + 1 < args.Length:
                    WireLogDirectory = args[++i];
                    break;
                case "--agent-path" when i + 1 < args.Length:
                    AgentPath = args[++i];
                    break;
                case "--agent" when i + 1 < args.Length:
                    AgentId = args[++i];
                    break;
                case "--mock":
                    UseMockAgent = true;
                    break;
                case "--attach" when i + 1 < args.Length:
                    AttachPath = args[++i];
                    break;
                case "--auto-elicit" when i + 1 < args.Length:
                    AutoElicitSeconds = int.TryParse(args[++i], out var seconds) ? seconds : 0;
                    break;
                case "--exit-after" when i + 1 < args.Length:
                    ExitAfterSeconds = int.TryParse(args[++i], out var exitIn) ? exitIn : 0;
                    break;
                case "--shot" when i + 1 < args.Length:
                    ShotDirectory = args[++i];
                    break;
                case "--shot-wait" when i + 1 < args.Length:
                    ShotWaitSeconds = int.TryParse(args[++i], out var shotWait) ? shotWait : 3;
                    break;
                case "--shot-exit":
                    ShotExit = true;
                    break;
            }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>以 <c>--authorun</c> 自动退出时用的计时器（无人值守取证）。</summary>
    public static void ScheduleExit()
    {
        if (ExitAfterSeconds <= 0) return;
        var timer = new System.Timers.Timer(ExitAfterSeconds * 1000.0) { AutoReset = false };
        timer.Elapsed += (_, _) =>
        {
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
        };
        timer.Start();
    }

    /// <summary>定位模拟 agent：先看应用目录，再回退到仓库构建输出。</summary>
    public static string? ResolveMockAgent()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "Coax.MockAgent.exe"),
        };

        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            foreach (var config in new[] { "Debug", "Release" })
            {
                candidates.Add(Path.Combine(dir, "desktop", "Coax.MockAgent", "bin", config, "net9.0", "Coax.MockAgent.exe"));
                candidates.Add(Path.Combine(dir, "Coax.MockAgent", "bin", config, "net9.0", "Coax.MockAgent.exe"));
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
            .WithInterFont()
            .LogToTrace();
}
