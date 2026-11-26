using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// 终端多实例 + 条目命名验收（零额度、无网络、无窗口）：
/// <list type="number">
/// <item>条目名按 ChatACP execute 类工具标签口径：使用描述优先（<c>Run: 说明</c>），
///   否则程序名（剥前置 cd 段，<c>Run  npm test</c>）—— 对标
///   <c>D:\SDK\ChatACP\src\acp-module\chat\toolUi.ts:378-412</c> / <c>:644-666</c> /
///   <c>:419-457</c>。</item>
/// <item>agent 终端注册表：连续三次创建得到三个独立 id，各自的条目名/停止请求互不影响。</item>
/// <item>真实 ConPTY：三个 <see cref="TerminalHost"/> 同时跑，pid 与输出互不串台；
///   停掉一个不影响其它两个；同一宿主 Stop→Start 后旧一代的退出结算不会打死新一代。</item>
/// </list>
/// 证据写到临时目录 <c>coax-terminal-instances.probe.txt</c>（<c>COAX_TI_OUT</c> 可改路径）。
/// </summary>
internal static class TerminalInstancesScenario
{
    private const int WaitMs = 20_000;

    public static async Task RunAsync(List<string> failures)
    {
        Console.WriteLine("=== 场景 terminal-instances：终端多实例 + 条目命名 ===");
        var lines = new List<string>();
        void Emit(string line)
        {
            lines.Add(line);
            Console.WriteLine(line);
        }

        Naming(failures, Emit);
        Registry(failures, Emit);
        await LiveHostsAsync(failures, Emit);

        var path = WriteProbe(lines);
        Console.WriteLine($"  [TI] probe: {path}");
        Console.WriteLine();
    }

    private static void Naming(List<string> failures, Action<string> emit)
    {
        emit("[1] 条目命名（ChatACP toolUi execute 口径）");
        var rows = new (string Label, string? Command, string? Description, string Expect)[]
        {
            ("描述优先", "npm test", "跑单元测试", "Run: 跑单元测试"),
            ("剥 cd 段", "cd \"D:\\repo\" && npm test", null, "Run npm test"),
            ("剥 cd /d 段", "cd /d E:\\x && rtk git diff", null, "Run rtk git"),
            ("取末级文件名", "C:\\tools\\my.exe --flag", null, "Run my"),
            ("只有 cd 段", "cd D:\\only", null, "Run cd D:\\only"),
            ("描述折空白", "echo hi", "  多行\n  描述  ", "Run: 多行 描述"),
            ("描述优先于程序名", "npm test", "检查构建", "Run: 检查构建"),
        };
        foreach (var (label, command, description, expect) in rows)
        {
            var got = TerminalEntryNaming.EntryName(command, description);
            Check(label, got == expect, $"got='{got}' expect='{expect}'", failures, emit);
        }

        var longDescription = new string('长', 200);
        var clamped = TerminalEntryNaming.EntryName("echo", longDescription);
        Check("描述截断 120", clamped.Length == TerminalEntryNaming.DescriptionMax
            && clamped.EndsWith("…", StringComparison.Ordinal),
            $"len={clamped.Length}", failures, emit);

        var args = new JsonObject { ["command"] = "npm test", ["description"] = "跑测试" };
        Check("参数里的描述", TerminalEntryNaming.DescriptionOf(args) == "跑测试",
            $"got='{TerminalEntryNaming.DescriptionOf(args)}'", failures, emit);

        var envelope = new JsonObject
        {
            ["tool_input"] = new JsonObject { ["command"] = "dir", ["description"] = "看目录" },
        };
        Check("MCP 信封里的描述", TerminalEntryNaming.DescriptionOf(envelope) == "看目录",
            $"got='{TerminalEntryNaming.DescriptionOf(envelope)}'", failures, emit);

        var meta = new JsonObject
        {
            ["x.ai/tool"] = new JsonObject { ["description"] = "x.ai 描述" },
        };
        Check("_meta[x.ai/tool] 描述", TerminalEntryNaming.DescriptionOfTool(new JsonObject(), meta) == "x.ai 描述",
            $"got='{TerminalEntryNaming.DescriptionOfTool(new JsonObject(), meta)}'", failures, emit);
        emit("");
    }

    private static void Registry(List<string> failures, Action<string> emit)
    {
        emit("[2] agent 终端注册表：三次创建 → 三个独立 id");
        using var registry = new AgentTerminals(action => action());
        var commands = new[] { "cd \"D:\\repo\" && npm test", "rtk git diff", "echo hi" };
        var descriptions = new[] { "跑单元测试", null, "列目录" };
        var handles = new List<IAgentTerminalHandle>();
        for (var i = 0; i < 3; i++)
        {
            var handle = registry.Begin(new AgentTerminalStartInfo
            {
                Origin = "run_terminal",
                Command = commands[i],
                Cwd = Path.GetTempPath(),
            }, descriptions[i]);
            if (handle is not null) handles.Add(handle);
        }

        var entries = registry.Entries.ToList();
        Check("三条条目", entries.Count == 3, $"count={entries.Count}", failures, emit);
        var ids = entries.Select(e => e.Id).ToList();
        Check("id 唯一", ids.Distinct(StringComparer.Ordinal).Count() == 3, $"ids={string.Join(',', ids)}", failures, emit);
        // 条带按新到旧插入（AddEntry 用 Insert(0)），断言按 handle 的 id 取条目，不依赖列表下标。
        var byId = entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        string NameOf(int index) => byId.TryGetValue(handles[index].Id, out var entry) ? entry.EntryName : "-";
        Check("条目名·描述", NameOf(0) == "Run: 跑单元测试", $"got='{NameOf(0)}'", failures, emit);
        Check("条目名·程序名", NameOf(1) == "Run rtk git", $"got='{NameOf(1)}'", failures, emit);
        Check("条目名·第三条", NameOf(2) == "Run: 列目录", $"got='{NameOf(2)}'", failures, emit);

        foreach (var handle in handles) handle.SetStop(() => true);
        var stopOk = registry.Stop(handles[1].Id);
        var stoppedOnlyOne = byId[handles[0].Id].StopRequested == false
            && byId[handles[1].Id].StopRequested
            && byId[handles[2].Id].StopRequested == false;
        Check("按 id 停止只结算该条", stopOk && stoppedOnlyOne,
            $"stopOk={stopOk} flags=[{string.Join(',', entries.Select(e => e.StopRequested))}]", failures, emit);

        handles[0].Complete(0, AgentTerminalOutcome.Exited);
        handles[2].Complete(0, AgentTerminalOutcome.Exited);
        Check("其它两条照常收尾", byId[handles[0].Id].State == AgentTerminalState.Exited
            && byId[handles[2].Id].State == AgentTerminalState.Exited
            && byId[handles[1].Id].State == AgentTerminalState.Running,
            $"states=[{string.Join(',', entries.Select(e => e.State))}]", failures, emit);
        emit("");
    }

    private static async Task LiveHostsAsync(List<string> failures, Action<string> emit)
    {
        emit("[3] 真实 ConPTY：三个 TerminalHost 并存");
        var cwd = Path.GetTempPath();
        var probes = new List<HostProbe>();
        try
        {
            for (var i = 1; i <= 3; i++)
            {
                var probe = new HostProbe(i);
                probe.Host.DataReceived += probe.Append;
                probe.Host.Exited += probe.OnExit;
                probe.Host.Start(cwd);
                probes.Add(probe);
            }

            foreach (var probe in probes)
                await probe.Host.SendAsync($"Write-Output TI-{probe.Index}-A\r");

            foreach (var probe in probes)
            {
                var marker = $"TI-{probe.Index}-A";
                var seen = await WaitForAsync(() => probe.Text().Contains(marker, StringComparison.Ordinal), WaitMs);
                Check($"实例 {probe.Index} 可写可读", seen,
                    $"pid={probe.Host.ChildPid} tail='{probe.Tail(60)}'", failures, emit);
            }

            var pids = probes.Select(p => p.Host.ChildPid).ToList();
            Check("三个独立 pid", pids.Distinct().Count() == 3, $"pids={string.Join(',', pids)}", failures, emit);
            Check("输出互不串台",
                !probes[0].Text().Contains("TI-2-A", StringComparison.Ordinal)
                && !probes[1].Text().Contains("TI-1-A", StringComparison.Ordinal)
                && !probes[2].Text().Contains("TI-1-A", StringComparison.Ordinal),
                "cross-markers absent", failures, emit);

            probes[1].Host.Stop();
            await Task.Delay(300);
            Check("停中间一个", !probes[1].Host.IsRunning, $"running={probes[1].Host.IsRunning}", failures, emit);
            Check("邻居仍存活", probes[0].Host.IsRunning && probes[2].Host.IsRunning,
                $"[{probes[0].Host.IsRunning},{probes[2].Host.IsRunning}]", failures, emit);
            await probes[2].Host.SendAsync("Write-Output TI-3-B\r");
            var neighborAlive = await WaitForAsync(
                () => probes[2].Text().Contains("TI-3-B", StringComparison.Ordinal), WaitMs);
            Check("邻居仍可读写", neighborAlive, $"tail='{probes[2].Tail(60)}'", failures, emit);

            var restarted = probes[0];
            var oldPid = restarted.Host.ChildPid;
            restarted.Host.Stop();
            await Task.Delay(400);                       // 让旧一代 watcher 先醒：旧实现会在这里踩掉新控制台。
            restarted.Host.Start(cwd);
            await Task.Delay(400);
            await restarted.Host.SendAsync("Write-Output TI-1-C\r");
            var aliveAfterRestart = await WaitForAsync(
                () => restarted.Text().Contains("TI-1-C", StringComparison.Ordinal), WaitMs);
            var newPid = restarted.Host.ChildPid;
            Check("重启后旧代不踩新代", aliveAfterRestart && newPid != oldPid && restarted.Host.IsRunning,
                $"oldPid={oldPid} newPid={newPid} running={restarted.Host.IsRunning}", failures, emit);
        }
        catch (Exception ex)
        {
            failures.Add($"terminal-instances: 真实 ConPTY 段异常 {ex.GetType().Name}: {ex.Message}");
            emit($"  [TI] 真实 ConPTY 段异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            foreach (var probe in probes) probe.Host.Dispose();
        }
        emit("");
    }

    private static void Check(string label, bool ok, string detail, List<string> failures, Action<string> emit)
    {
        emit($"  [TI] {label,-22} {(ok ? "PASS" : "FAIL")}  {detail}");
        if (!ok) failures.Add($"terminal-instances: {label}  {detail}");
    }

    private static async Task<bool> WaitForAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(50).ConfigureAwait(false);
        }
        return predicate();
    }

    private static string WriteProbe(List<string> lines)
    {
        var path = Environment.GetEnvironmentVariable("COAX_TI_OUT");
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(Path.GetTempPath(), "coax-terminal-instances.probe.txt");

        var sb = new StringBuilder();
        sb.AppendLine($"Coax 终端多实例 / 条目命名取证 · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"ChatACP 口径: D:\\SDK\\ChatACP @ 49ea2a0 src/acp-module/chat/toolUi.ts:378-412 / :644-666 / :419-457");
        sb.AppendLine($"Coax 实现: desktop/Coax.Desktop/Services/TerminalEntryNaming.cs, TerminalHost.cs, AgentTerminals.cs");
        sb.AppendLine();
        foreach (var line in lines) sb.AppendLine(line);
        var text = sb.ToString();

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, text, new UTF8Encoding(false));

        // 取证文件自身校验：读回长度一致、没有替换字符（写入损坏会在这里暴露）。
        var back = File.ReadAllText(path, Encoding.UTF8);
        if (back.Length != text.Length || back.Contains('\uFFFD'))
            throw new InvalidOperationException($"probe 文件校验失败：len={back.Length}/{text.Length}");
        return path;
    }

    private sealed class HostProbe(int index)
    {
        private readonly object _gate = new();
        private readonly StringBuilder _buffer = new();
        private readonly List<int> _exits = [];

        public int Index { get; } = index;

        public TerminalHost Host { get; } = new();

        public void Append(string text)
        {
            lock (_gate) _buffer.Append(text);
        }

        public void OnExit(int code)
        {
            lock (_gate) _exits.Add(code);
        }

        public string Text()
        {
            lock (_gate) return _buffer.ToString();
        }

        public int ExitCount()
        {
            lock (_gate) return _exits.Count;
        }

        public string Tail(int length)
        {
            var text = TerminalTitleFormatter.Sanitize(Text());
            return text.Length <= length ? text : text[^length..];
        }
    }
}
