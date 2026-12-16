using System.Text;
using Coax.Acp;
using Coax.Spike;

// Coax 阶段 0/1 验证器：对真实 grok.exe 跑 ACP 内核（GrokSession），
// 场景覆盖 一轮对话 / 反向 fs+terminal 桥 / 额度查询。
// 用法: Coax.Spike [basic|bridge|billing|all] [cwd]

Console.OutputEncoding = new UTF8Encoding(false);

var scenario = args.Length > 0 ? args[0] : "all";
var cwd = args.Length > 1
    ? args[1]
    : Path.Combine(FindRepoRoot(), "TestSpace");

Directory.CreateDirectory(cwd);
Console.WriteLine($"cwd        : {cwd}");
// CI 上没有 grok：banner 不能因此抛出；离线场景（fold / vm / terminal-* 等）不依赖它。
var grok = TryGrok();
Console.WriteLine($"grok       : {grok ?? "(not found; 只有真实对话场景需要)"}");
if (grok is not null) Console.WriteLine($"grok ver   : {GrokLocation.TryGetVersion(grok)}");
Console.WriteLine($"scenario   : {scenario}");
Console.WriteLine();

// 未知场景必须显式失败：CI 列表里写错名字时不能静默返回 PASS。
if (!IsKnownScenario(scenario))
{
    Console.WriteLine("RESULT: FAIL");
    Console.WriteLine($" - unknown scenario: {scenario}");
    return 1;
}

var failures = new List<string>();

// 原始报文归档：第三个参数为输出目录（阶段 0 对照基线 / §4.13 Inspector 的前身）。
// quickopen 的第三个参数是造文件数量，不能当目录用（否则会在 cwd 下建出 `100000\`）。
var wireDir = scenario is "quickopen" ? null : args.Length > 2 ? args[2] : null;
StreamWriter? wireSink = null;
if (!string.IsNullOrWhiteSpace(wireDir))
{
    Directory.CreateDirectory(wireDir!);
    var wirePath = Path.Combine(wireDir!, $"wire-{scenario}.ndjson");
    wireSink = new StreamWriter(new FileStream(wirePath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false))
    { AutoFlush = true, NewLine = "\n" };
    Console.WriteLine($"wire log   : {wirePath}");
    Console.WriteLine();
}

if (scenario is "all" or "basic")
{
    await RunBasicAsync(cwd, failures);
}

if (scenario is "all" or "bridge")
{
    await RunBridgeAsync(cwd, failures);
}

if (scenario is "all" or "billing")
{
    await RunBillingAsync(cwd, failures);
}

if (scenario is "t1")
{
    await T1Scenario.RunAsync(cwd, failures);
}

if (scenario is "t2")
{
    await T2Scenario.RunAsync(cwd, failures);
}

if (scenario is "t1t2")
{
    await T1Scenario.RunAsync(cwd, failures);
    await T2Scenario.RunAsync(cwd, failures);
}

if (scenario is "r1")
{
    await R1Scenario.RunAsync(cwd, failures);
}

if (scenario is "r2")
{
    await R2Scenario.RunAsync(cwd, failures);
}

if (scenario is "r3")
{
    R3Scenario.Run(cwd, failures);
}

if (scenario is "turn")
{
    await TurnStopScenario.RunAsync(cwd, failures);
}

if (scenario is "orc" or "orchestrator")
{
    await OrchestratorScenario.RunAsync(cwd, failures);
}

if (scenario is "r1r2r3")
{
    await R1Scenario.RunAsync(cwd, failures);
    await R2Scenario.RunAsync(cwd, failures);
    R3Scenario.Run(cwd, failures);
}

if (scenario is "r1r2")
{
    await R1Scenario.RunAsync(cwd, failures);
    await R2Scenario.RunAsync(cwd, failures);
}

if (scenario is "recovery")
{
    await RecoveryScenario.RunAsync(cwd, failures);
}

if (scenario is "recovery-real")
{
    // 真实模型动额度、耗时不可控：轮数、尝试次数与获准模型可用环境变量收敛。
    var turns = int.TryParse(Environment.GetEnvironmentVariable("COAX_REAL_TURNS"), out var t) ? t : 6;
    var attempts = int.TryParse(Environment.GetEnvironmentVariable("COAX_REAL_ATTEMPTS"), out var a) ? a : 2;
    var model = Environment.GetEnvironmentVariable("COAX_REAL_MODEL");
    await RecoveryScenario.RunRealAsync(cwd, failures, turns, attempts, model);
}

if (scenario is "pressure")
{
    PressureScenario.Run(failures);
}

if (scenario is "quickopen")
{
    // 用法：Coax.Spike quickopen <root> [genCount] [outFile]
    var gen = args.Length > 2 && int.TryParse(args[2], out var g) ? g : 0;
    var outFile = args.Length > 3 ? args[3] : null;
    await QuickOpenScenario.RunAsync(cwd, gen, outFile, failures);
}

if (scenario is "vm")
{
    VmScenario.Run(failures);
}

if (scenario is "palette")
{
    PaletteScenario.Run(failures);
}

if (scenario is "ctx" or "context-stats")
{
    ContextStatsScenario.Run(cwd, failures);
}

if (scenario is "termtitle" or "tt")
{
    TerminalTitleScenario.Run(failures);
}

if (scenario is "terminal-instances" or "ti")
{
    await TerminalInstancesScenario.RunAsync(failures);
}

if (scenario is "agent-terminal" or "at")
{
    await AgentTerminalScenario.RunAsync(cwd, failures);
}

if (scenario is "terminal-input-history" or "ih")
{
    InputHistoryScenario.Run(failures);
}

if (scenario is "terminal-perf" or "tp")
{
    TerminalPerfScenario.Run(failures);
}

if (scenario is "terminal-resize" or "trz")
{
    TerminalPerfScenario.RunResize(failures);
}

if (scenario is "terminal-conpty" or "tc")
{
    ConptyBackendScenario.Run(failures);
}

if (scenario is "terminal-echo" or "te")
{
    await TerminalEchoScenario.RunAsync(cwd, failures);
}

if (scenario is "terminal-vt" or "tvt")
{
    TerminalVtScenario.Run(failures);
}

if (scenario is "terminal-decode" or "tdec")
{
    TerminalDecodeScenario.Run(failures);
}

if (scenario is "terminal-tui" or "ttui")
{
    TerminalTuiScenario.Run(cwd, failures);
}

if (scenario is "terminal-size" or "tsz")
{
    TerminalSizeScenario.Run(cwd, failures);
}

if (scenario is "terminal-perf-legacy" or "tpl")
{
    TerminalPerfScenario.RunLegacyOnly(failures);
}

if (scenario is "terminal-control-parity" or "tcp" or "parity")
{
    await TerminalControlParityScenario.RunAsync(cwd, failures);
}

if (scenario is "t2t1")
{
    await T2Scenario.RunAsync(cwd, failures);
    await T1Scenario.RunAsync(cwd, failures);
}

if (scenario is "culture" or "cult")
{
    CultureScenario.Run(failures);
}

if (scenario is "view_image" or "view-image" or "vi")
{
    await ViewImageScenario.RunAsync(cwd, failures);
}

if (scenario is "worker-baseline" or "wb")
{
    WorkerBaselineScenario.Run(failures);
}

if (scenario is "transcript" or "journal")
{
    await TranscriptScenario.RunAsync(failures);
}

if (scenario is "host")
{
    await HostScenario.RunAsync(cwd, failures);
}

if (scenario is "fold")
{
    FoldScenario.Run(failures);
}

wireSink?.Flush();
wireSink?.Dispose();

Console.WriteLine();
if (failures.Count == 0)
{
    Console.WriteLine("RESULT: PASS");
    return 0;
}

Console.WriteLine("RESULT: FAIL");
foreach (var f in failures) Console.WriteLine(" - " + f);
return 1;

// ───────────────────────────── 场景 ─────────────────────────────

// 非 static：需要捕获 wireSink 供报文归档。
GrokSession CreateSession(string cwd, bool fs, bool terminal)
{
    var session = new GrokSession(new GrokSessionOptions
    {
        Cwd = cwd,
        FsBridgeEnabled = fs,
        TerminalBridgeEnabled = terminal,
        // 阶段 0/1 的报文基线是纯 stdio 的（wire-*.ndjson 对照），这里显式保住；
        // leader 通道本身由 r3 场景覆盖。产品默认仍是 LeaderEnabled = true。
        LeaderEnabled = false,
        Log = msg => Console.WriteLine("  [session] " + msg),
    });
    var sink = wireSink;
    if (sink is not null)
    {
        session.WireTap = (dir, raw) => sink.WriteLine("{\"dir\":\"" + dir + "\",\"obj\":" + raw + "}");
    }
    return session;
}

static void Wire(GrokSession session)
{
    session.Update += u =>
    {
        var detail = u.Text is null ? "" : " text=" + Compact(u.Text, 120);
        var tool = u.ToolCall is null ? "" : $" tool={u.ToolCall.ToolName ?? u.ToolCall.Title} status={u.ToolCall.Status}";
        Console.WriteLine($"  [update] {u.RawKind}{tool}{detail}");
    };
    session.SessionNotification += n =>
        Console.WriteLine($"  [note]   {n.Kind} stop={n.StopReason} tokens={n.Usage?.TotalTokens}");
    session.VendorNotification += (m, _) => Console.WriteLine($"  [vendor] {m}");
    session.FileWritten += w => Console.WriteLine($"  [write]  {w.AbsolutePath}");
    session.ProcessExited += c => Console.WriteLine($"  [exit]   code={c}");
}

async Task RunBasicAsync(string cwd, List<string> failures)
{
    Console.WriteLine("=== 场景 basic：一轮真实对话 ===");
    await using var session = CreateSession(cwd, fs: false, terminal: false);
    Wire(session);

    var sb = new StringBuilder();
    session.Update += u =>
    {
        if (u.Kind == GrokUpdateKind.AgentMessageChunk && u.Text is not null) sb.Append(u.Text);
    };

    await session.StartAsync();
    await session.NewSessionAsync();
    var result = await session.PromptAsync("Reply with exactly: COAX-BASIC-OK");

    var text = sb.ToString();
    Console.WriteLine($"  -> stopReason={result.StopReason} text={Compact(text, 200)}");

    if (result.StopReason != "end_turn") failures.Add($"basic: stopReason={result.StopReason} (expected end_turn)");
    if (!text.Contains("COAX-BASIC-OK", StringComparison.Ordinal))
        failures.Add($"basic: assistant text did not contain COAX-BASIC-OK (got: {Compact(text, 200)})");
    if (string.IsNullOrEmpty(session.SessionId)) failures.Add("basic: no sessionId");

    await session.StopAsync();
    Console.WriteLine();
}

async Task RunBridgeAsync(string cwd, List<string> failures)
{
    Console.WriteLine("=== 场景 bridge：反向 fs 与 terminal ===");
    var target = Path.Combine(cwd, "coax-spike-target.txt");
    var echo = Path.Combine(cwd, "coax-spike-echo.txt");
    if (File.Exists(echo)) File.Delete(echo);
    File.WriteAllText(target, "COAX-BRIDGE-CONTENT-42\nsecond line\n");

    await using var session = CreateSession(cwd, fs: true, terminal: true);
    Wire(session);

    var sb = new StringBuilder();
    session.Update += u =>
    {
        if (u.Kind == GrokUpdateKind.AgentMessageChunk && u.Text is not null) sb.Append(u.Text);
    };

    await session.StartAsync();
    await session.NewSessionAsync();

    var prompt =
        "Do exactly these three steps using your tools, then reply with a one-line summary.\n" +
        "1. Read the file coax-spike-target.txt using your file reading tool.\n" +
        "2. Write a new file named coax-spike-echo.txt whose content is exactly the text you read.\n" +
        "3. Run this exact shell command using your terminal tool: echo COAX-TERMINAL-OK";

    var result = await session.PromptAsync(prompt);
    Console.WriteLine($"  -> stopReason={result.StopReason}");
    Console.WriteLine($"  -> assistant: {Compact(sb.ToString(), 300)}");

    Console.WriteLine("  -> reverse request counts:");
    foreach (var kv in session.ReverseRequestCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
        Console.WriteLine($"       {kv.Key} = {kv.Value}");

    var fsRead = session.ReverseRequestCounts.GetValueOrDefault(GrokProtocol.FsReadTextFile);
    var fsWrite = session.ReverseRequestCounts.GetValueOrDefault(GrokProtocol.FsWriteTextFile);
    var termCreate = session.ReverseRequestCounts.GetValueOrDefault(GrokProtocol.TerminalCreate);

    if (fsRead == 0) failures.Add("bridge: agent never called fs/read_text_file");
    if (fsWrite == 0) failures.Add("bridge: agent never called fs/write_text_file");
    if (termCreate == 0) failures.Add("bridge: agent never called terminal/create");
    if (!File.Exists(echo)) failures.Add($"bridge: {echo} was not created by the agent's write");
    else
    {
        var written = File.ReadAllText(echo);
        Console.WriteLine($"  -> echo file content: {Compact(written, 200)}");
        if (!written.Contains("COAX-BRIDGE-CONTENT-42", StringComparison.Ordinal))
            failures.Add("bridge: written file does not contain the read content (write path broken)");
    }

    await session.StopAsync();
    Console.WriteLine();
}

async Task RunBillingAsync(string cwd, List<string> failures)
{
    Console.WriteLine("=== 场景 billing：额度快照 ===");
    await using var session = CreateSession(cwd, fs: false, terminal: false);
    Wire(session);
    await session.StartAsync();

    try
    {
        var billing = await session.GetBillingAsync();
        Console.WriteLine("  -> billing: " + Compact(billing.Raw.ToJsonString(), 400));
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  -> billing unavailable: {ex.GetType().Name}: {ex.Message}");
        failures.Add("billing: request failed: " + ex.Message);
    }

    await session.StopAsync();
    Console.WriteLine();
}

// ───────────────────────────── 工具 ─────────────────────────────

static string Compact(string s, int max)
{
    var flat = s.Replace('\r', ' ').Replace('\n', ' ');
    return flat.Length <= max ? flat : flat[..max] + "…";
}

/// <summary>grok 不在本机时返回 null：离线场景不依赖它，真实对话场景会在自己的路径上报错。</summary>
static string? TryGrok()
{
    try { return GrokLocation.ResolveExecutable(); }
    catch (FileNotFoundException) { return null; }
}

/// <summary>已实现的场景名（含别名）：与下面的分派分支同步，未列出的名字直接失败。</summary>
static bool IsKnownScenario(string name) =>
    name is "all" or "basic" or "bridge" or "billing" or "t1" or "t2" or "t1t2" or "t2t1"
        or "r1" or "r2" or "r3" or "r1r2" or "r1r2r3"
        or "turn" or "orc" or "orchestrator"
        or "recovery" or "recovery-real"
        or "pressure" or "quickopen" or "vm" or "palette"
        or "ctx" or "context-stats"
        or "termtitle" or "tt"
        or "terminal-instances" or "ti" or "agent-terminal" or "at"
        or "terminal-input-history" or "ih"
        or "terminal-perf" or "tp" or "terminal-perf-legacy" or "tpl"
        or "terminal-resize" or "trz" or "terminal-conpty" or "tc"
        or "terminal-echo" or "te" or "terminal-vt" or "tvt"
        or "terminal-decode" or "tdec" or "terminal-tui" or "ttui"
        or "terminal-size" or "tsz"
        or "terminal-control-parity" or "tcp" or "parity"
        or "culture" or "cult" or "view_image" or "view-image" or "vi"
        or "worker-baseline" or "wb" or "transcript" or "journal"
        or "host" or "fold";

static string FindRepoRoot()
{
    var dir = AppContext.BaseDirectory;
    for (var i = 0; i < 12 && dir is not null; i++)
    {
        if (Directory.Exists(Path.Combine(dir, "docs")) && Directory.Exists(Path.Combine(dir, "server")))
            return dir;
        dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
    }
    return Directory.GetCurrentDirectory();
}
