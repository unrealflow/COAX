using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// 压缩日志 → 持久记忆文档的「合并」通道（对齐 ChatACP <c>compactionDigest.ts</c>）。
/// <para>
/// <c>.wci/memory/compactions.md</c> 超过 <see cref="TriggerEntries"/> 条时，把日志与既有
/// <c>store.md</c> 一起交给 <c>wci.llm</c>，模型返回一份完整的记忆文档替换 <c>store.md</c>，
/// 然后按「已消费的字节数」截断日志（是截断不是重写：模型跑的时候新追加的条目要留下）。
/// </para>
/// <para>
/// 尺寸口径沿用 ChatACP：1 字符按 1 token 计（中文摘要的最坏情况）。提示词要求成品在
/// <see cref="StoreTargetChars"/>（40k）以内，写入硬上限 <see cref="StoreMaxChars"/>（80k）；
/// 接近上限的答案仍要与输入一起放进上下文，所以每轮预算里先扣掉输出预留。更大的日志分多轮合并。
/// </para>
/// <para>
/// 模型失败 / 返回空文档 / 成品仍超硬上限时<b>什么都不写</b>：两个文件原样保留，下一轮压缩后重试，
/// 中间按 <see cref="FailureBackoffMs"/> 退避，不把每次压缩都砸在失败的网络请求上。
/// </para>
/// </summary>
public static class CompactionDigest
{
    /// <summary>合并后的持久记忆文档（LLM 撰写的 Markdown）。</summary>
    public const string StoreFileName = "store.md";

    /// <summary>日志超过这么多条才合并（太频繁只会烧 token）。</summary>
    public const int TriggerEntries = 10;

    /// <summary>提示词里的目标尺寸（字符）。</summary>
    public const int StoreTargetChars = 40_000;

    /// <summary>写入硬上限（字符）；达到就再压一轮，仍超则放弃本次。</summary>
    public const int StoreMaxChars = 80_000;

    /// <summary>假设的模型上下文窗口（token ≈ 字符）。</summary>
    private const int DefaultContextTokens = 256 * 1024;

    internal const int PromptOverheadChars = 2_000;

    /// <summary>给答案预留的输入预算：硬上限 + 余量，保证「输入 + 最多 80k 的答案」仍装得下。</summary>
    internal const int OutputReserveChars = StoreMaxChars + 8_000;

    /// <summary>单轮超时：整篇文档重写可能跑几分钟。</summary>
    private const int DefaultTimeoutMs = 30 * 60_000;

    /// <summary>合并锁的过期时间：必须比一轮超时更长，否则第二个窗口会抢走锁。</summary>
    private const int LockStaleMs = 45 * 60_000;

    /// <summary>不阻塞调用方：抢不到锁说明另一个窗口正在合并，本轮直接跳过。此值只用于短暂重试。</summary>
    internal const int LockWaitMs = 2_000;

    /// <summary>失败退避：别让每次压缩都重试一个跑不通的合并。</summary>
    internal const int FailureBackoffMs = 10 * 60_000;

    private const int MinCompletionTokens = 4_096;
    internal const int MaxCompletionTokens = 65_536;

    internal static readonly string SystemPrompt =
        "你负责维护本仓库的持久记忆文档（Markdown），读者是在本仓库工作的编码 Agent。\n" +
        "输入是当前记忆文档，以及此前会话的上下文压缩摘要（compaction）。\n" +
        "把新信息合并进文档，返回完整更新后的文档。\n" +
        "\n" +
        "文档的核心用途是记录 Agent 在本仓库的工作流：从摘要里提炼可复用的做事方式，避免复述讨论过程。\n" +
        "优先提取并沉淀以下内容：\n" +
        "- 任务如何拆解、按什么顺序推进、哪些节点需要停下来向人确认；\n" +
        "- 每个环节用到哪些命令、脚本、工具与参数（保留可直接执行的形式）；\n" +
        "- 入口文件、关键路径、配置位置及各自作用；\n" +
        "- 领域约定：命名、代码风格、构建产物、分支与提交规范；\n" +
        "- 验证方式与验收口径（构建、测试、检查分别跑什么，期望什么结果）；\n" +
        "- 已知的坑：报错特征、触发条件、绕过或修复办法；\n" +
        "- 进行中与待办事项、下一步动作。\n" +
        "\n" +
        "按主题组织文档（参考：构建与运行、修改流程、验证、常见任务、坑与规避、待办），" +
        "每条写清做什么、怎么做、为什么；能落到命令、路径、文件名就写具体值，不写空泛描述。\n" +
        "删除一次性对话、已无复用价值的死路、重复与互相矛盾的内容；同一结论只保留一处。\n" +
        "取舍标准：去掉这条信息后，Agent 下次做同类任务是否会走错路或绕远路；不会就不写。\n" +
        "\n" +
        "语言：用中文书写，命令、路径、代码与专有名词保持原样；已有文档的章节结构可以沿用。\n" +
        "只返回 Markdown：不要前言、解释或包裹代码块。\n" +
        $"返回文档控制在 {StoreTargetChars} 字符以内，硬上限 {StoreMaxChars} 字符。";
}
/// <summary>一次合并的结算。<see cref="Ran"/> 为 false 时 <see cref="Reason"/> 说明为什么没合并。</summary>
public sealed record CompactionDigestResult(
    bool Ran, string? Reason = null, int Entries = 0, int Calls = 0, int StoreChars = 0)
{
    public static CompactionDigestResult Skip(string reason) => new(false, reason);
}

/// <summary>日志的解析口径（纯函数，单测直接打）：数条数、切批次、算预算。</summary>
public static class CompactionLogFormat
{
    /// <summary>每条压缩记录的开头（<see cref="CompactionMemoryLog"/> 的 Render 头一行）。</summary>
    private const string EntryHeading = "## Context compacted";

    /// <summary>
    /// 把日志切成条目：每条从 <c>## Context compacted</c> 起，到下一个这样的行之前。
    /// 文件头（<c># Context compactions</c> 与说明行）不属于任何条目。
    /// </summary>
    public static IReadOnlyList<string> SplitEntries(string logText)
    {
        if (string.IsNullOrWhiteSpace(logText)) return [];
        var entries = new List<string>();
        var current = new StringBuilder();
        foreach (var line in logText.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith(EntryHeading, StringComparison.Ordinal))
            {
                if (current.Length > 0) entries.Add(current.ToString().TrimEnd());
                current.Clear();
                current.AppendLine(line);
                continue;
            }
            // 第一条之前是文件头（标题与说明行），不属于任何条目。
            if (current.Length == 0) continue;
            current.AppendLine(line);
        }
        if (current.Length > 0) entries.Add(current.ToString().TrimEnd());
        return entries;
    }

    /// <summary>一次调用能装多少字符：上下文窗口 − 输出预留 − 提示词开销。</summary>
    public static int InputBudgetChars(int contextTokens) =>
        Math.Max(4_000, contextTokens - CompactionDigest.OutputReserveChars - CompactionDigest.PromptOverheadChars);

    /// <summary>按预算切批：一批的正文不超过 <paramref name="capacityChars"/>，至少塞一条。</summary>
    public static List<List<string>> Batch(IReadOnlyList<string> entries, int capacityChars)
    {
        var batches = new List<List<string>>();
        var batch = new List<string>();
        var used = 0;
        foreach (var entry in entries)
        {
            if (batch.Count > 0 && used + entry.Length + 2 > capacityChars)
            {
                batches.Add(batch);
                batch = [];
                used = 0;
            }
            batch.Add(entry);
            used += entry.Length + 2;
        }
        if (batch.Count > 0) batches.Add(batch);
        return batches;
    }
}

/// <summary>合并所需的 LLM 配置（<c>agents.json</c> 的 <c>wci.llm</c>）。</summary>
public sealed record CompactionDigestOptions(
    bool Enabled, string? BaseUrl, string? ApiKey, string? ModelId,
    int TimeoutMs = 30 * 60_000, int ContextTokens = 256 * 1024)
{
    public bool LlmConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ModelId);

    public static CompactionDigestOptions FromSharedConfig()
    {
        try
        {
            var config = SharedConfig.AgentsReadOnly;
            return new CompactionDigestOptions(
                config.GetBool("wci", "enabled") ?? true,
                config.GetString("wci", "llm", "baseUrl"),
                config.GetString("wci", "llm", "apiKey"),
                config.GetString("wci", "llm", "modelId"),
                (config.GetInt("wci", "llm", "timeoutMs") ?? 0) is var t && t > 0 ? t : 30 * 60_000,
                (config.GetInt("wci", "llm", "contextTokens") ?? 0) is var c && c > 0 ? c : 256 * 1024);
        }
        catch (Exception)
        {
            return new CompactionDigestOptions(false, null, null, null);
        }
    }
}

/// <summary>合并流程本体（I/O + LLM）。独立类型便于探针与单测替换取数口。</summary>
public sealed class CompactionDigestRunner(CompactionDigestOptions options, Action<string>? log = null)
{
    /// <summary>每个工作区最近一次失败后的退避截止（进程级：同一工作区不重复撞墙）。</summary>
    private static readonly Dictionary<string, long> BackoffUntil = new(StringComparer.Ordinal);

    /// <summary>同一进程内一次只跑一份，避免两个窗口同时把整篇文档扔给模型。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly CompactionDigestOptions _options = options;
    private readonly Action<string>? _log = log;

    private void Log(string message) => _log?.Invoke(message);

    /// <summary>
    /// 跑一次合并。返回 <see cref="CompactionDigestResult.Ran"/> = false 时没有写任何文件；
    /// <c>Reason</c> 见模块注释的枚举（disabled / llm_unconfigured / too_few_entries / locked / backoff /
    /// llm_failed / empty_output / too_large / input_full）。
    /// </summary>
    public async Task<CompactionDigestResult> RunAsync(string? workspaceRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return CompactionDigestResult.Skip("no_workspace");
        if (!_options.Enabled) return CompactionDigestResult.Skip("disabled");
        if (!_options.LlmConfigured) return CompactionDigestResult.Skip("llm_unconfigured");

        WorkspaceMemory.EnsureMigrated(workspaceRoot);
        var dir = WorkspaceMemory.Dir(workspaceRoot);
        var logPath = WorkspaceMemory.CompactionsPath(workspaceRoot);
        var storePath = Path.Combine(dir, CompactionDigest.StoreFileName);
        if (InBackoff(workspaceRoot)) return CompactionDigestResult.Skip("backoff");

        // 便宜的预检：条数不够连锁都不抢（调度会反复调进来）。
        var initial = ReadText(logPath);
        if (string.IsNullOrWhiteSpace(initial)) return CompactionDigestResult.Skip("empty_log");
        var initialEntries = CompactionLogFormat.SplitEntries(initial).Count;
        if (initialEntries <= CompactionDigest.TriggerEntries)
            return new CompactionDigestResult(false, "too_few_entries", initialEntries);

        IDisposable scope;
        try
        {
            scope = WorkspaceStore.Acquire(storePath, TimeSpan.FromMilliseconds(CompactionDigest.LockWaitMs));
        }
        catch (TimeoutException)
        {
            return CompactionDigestResult.Skip("locked");
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 抢到锁后再读一次：另一个窗口可能刚刚合并完并把日志截短了。
            var logText = ReadText(logPath);
            if (string.IsNullOrWhiteSpace(logText)) return CompactionDigestResult.Skip("empty_log");
            var entries = CompactionLogFormat.SplitEntries(logText);
            if (entries.Count <= CompactionDigest.TriggerEntries)
                return new CompactionDigestResult(false, "too_few_entries", entries.Count);

            var consumedBytes = Encoding.UTF8.GetByteCount(logText);
            var budget = CompactionLogFormat.InputBudgetChars(_options.ContextTokens);
            var current = (ReadText(storePath) ?? "").Trim();
            var calls = 0;

            // 历史遗留的超大 store.md 先压一遍再当输入。
            if (current.Length >= CompactionDigest.StoreMaxChars)
            {
                var squeezed = await CompressAsync(current, ct).ConfigureAwait(false);
                calls++;
                if (squeezed is not null) current = squeezed;
            }

            foreach (var batch in CompactionLogFormat.Batch(entries, Math.Max(2_000, budget - current.Length)))
            {
                // 每轮都要重新算容量：上一轮的答案改变了文档长度。
                if (budget - current.Length < 2_000)
                {
                    var squeezed = await CompressAsync(current, ct).ConfigureAwait(false);
                    calls++;
                    if (squeezed is null || squeezed.Length >= current.Length)
                        return Fail(workspaceRoot, new CompactionDigestResult(false, "input_full", entries.Count, calls));
                    current = squeezed;
                }

                var merged = await MergeAsync(current, string.Join("\n\n", batch), ct).ConfigureAwait(false);
                calls++;
                if (merged is null)
                {
                    Log("[compaction] 合并失败：store.md 与 compactions.md 都保留原样");
                    return Fail(workspaceRoot, new CompactionDigestResult(false, "llm_failed", entries.Count, calls));
                }
                if (merged.Trim().Length == 0)
                    return Fail(workspaceRoot, new CompactionDigestResult(false, "empty_output", entries.Count, calls));
                current = merged.Trim();

                if (current.Length >= CompactionDigest.StoreMaxChars)
                {
                    var squeezed = await CompressAsync(current, ct).ConfigureAwait(false);
                    calls++;
                    if (squeezed is not null) current = squeezed.Trim();
                }
            }

            if (current.Length >= CompactionDigest.StoreMaxChars)
            {
                Log($"[compaction] 合并结果 {current.Length} 字符仍不低于硬上限 " +
                    $"{CompactionDigest.StoreMaxChars}（两个文件都保留）");
                return Fail(workspaceRoot,
                    new CompactionDigestResult(false, "too_large", entries.Count, calls, current.Length));
            }

            WorkspaceStore.CreateDirectory(dir);
            WorkspaceStore.WriteAllText(storePath, current.EndsWith('\n') ? current : current + "\n");
            TruncateConsumed(logPath, consumedBytes);
            Log($"[compaction] 已把 {entries.Count} 条压缩记忆合并进 store.md" +
                $"（{current.Length} 字符，{calls} 次 LLM 调用）");
            lock (BackoffUntil) BackoffUntil.Remove(workspaceRoot);
            return new CompactionDigestResult(true, null, entries.Count, calls, current.Length);
        }
        finally
        {
            Gate.Release();
            scope.Dispose();
        }
    }

    private static bool InBackoff(string workspaceRoot)
    {
        lock (BackoffUntil)
        {
            return BackoffUntil.TryGetValue(workspaceRoot, out var until) && Environment.TickCount64 < until;
        }
    }

    private CompactionDigestResult Fail(string workspaceRoot, CompactionDigestResult result)
    {
        lock (BackoffUntil)
        {
            BackoffUntil[workspaceRoot] = Environment.TickCount64 + CompactionDigest.FailureBackoffMs;
        }
        return result;
    }

    /// <summary>只读文本：不存在返回 null（不抛）。</summary>
    private static string? ReadText(string path)
    {
        try { return WorkspaceStore.FileExists(path) ? WorkspaceStore.ReadAllText(path) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// 丢掉本轮已消费的字节。
    /// <para>
    /// 期间没有新追加时直接截成 0；如果模型跑的时候又来了条目，把尾巴留下（并且补回文件头，
    /// 因为文件已经不以文件头开头了）。锁拿不到就原样留着——多留几条下次还能合，丢了就真没了。
    /// </para>
    /// </summary>
    private void TruncateConsumed(string logPath, int consumedBytes)
    {
        try
        {
            using var gate = WorkspaceStore.Acquire(logPath, TimeSpan.FromMilliseconds(CompactionDigest.LockWaitMs));
            byte[] bytes = WorkspaceStore.ReadAllBytes(logPath) ?? [];
            if (bytes.Length <= consumedBytes)
            {
                // B1-4-7：清空走原子替换，避免中途崩溃留下半截日志。
                WorkspaceStore.WriteAllText(logPath, "");
                return;
            }
            var tail = Encoding.UTF8.GetString(bytes, consumedBytes, bytes.Length - consumedBytes)
                .TrimStart('\n');
            if (tail.Trim().Length == 0)
            {
                WorkspaceStore.WriteAllText(logPath, "");
                return;
            }
            WorkspaceStore.WriteAllText(logPath, tail);
        }
        catch (TimeoutException)
        {
            Log("[compaction] 记忆日志正被占用：已消费的条目留在 compactions.md 里");
        }
        catch (Exception ex)
        {
            Log("[compaction] 记忆日志截断失败：" + ex.GetType().Name);
        }
    }

    /// <summary>把「当前文档 + 一批新摘要」交给模型，返回完整文档；失败返回 null。</summary>
    private async Task<string?> MergeAsync(string current, string digest, CancellationToken ct)
    {
        var user = (current.Length > 0 ? current : "（文档为空，请从零建立）") +
                   "\n\n---\n\n## 新增的压缩摘要\n\n" + digest;
        return await ChatAsync(CompactionDigest.SystemPrompt, user, ct).ConfigureAwait(false);
    }

    /// <summary>把过大的文档压到目标尺寸以内（同一套提示词，只是输入是文档本身）。</summary>
    private async Task<string?> CompressAsync(string document, CancellationToken ct)
    {
        Log($"[compaction] store.md {document.Length} 字符超过硬上限，先压缩一轮");
        var user = "（文档过长，请先做一次压缩整理，保留复用价值最高的内容）\n\n" + document;
        return await ChatAsync(CompactionDigest.SystemPrompt, user, ct).ConfigureAwait(false);
    }

    private async Task<string?> ChatAsync(string system, string user, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(_options.TimeoutMs) };
            var url = _options.BaseUrl!.TrimEnd('/');
            if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                url += "/chat/completions";
            var request = new JsonObject
            {
                ["model"] = _options.ModelId,
                ["messages"] = new JsonArray
                {
                    (JsonNode)new JsonObject { ["role"] = "system", ["content"] = system },
                    (JsonNode)new JsonObject { ["role"] = "user", ["content"] = user },
                },
                ["temperature"] = 0.2,
                ["max_tokens"] = CompactionDigest.MaxCompletionTokens,
            };
            using var message = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _options.ApiKey);
            using var response = await http.SendAsync(message, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Log($"[compaction] LLM HTTP {(int)response.StatusCode}：" + Snippet(text));
                return null;
            }
            var content = ContentOf(text);
            if (content is null)
            {
                Log("[compaction] LLM 返回里没有 content：" + Snippet(text));
                return null;
            }
            return StripFence(content);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log("[compaction] LLM 调用失败：" + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>取 `choices[0].message.content`（部分网关用 `choices[0].text`）。</summary>
    private static string? ContentOf(string payload)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(payload) as JsonObject; }
        catch (Exception) { return null; }
        var choice = root?["choices"] is JsonArray array && array.Count > 0 ? array[0] as JsonObject : null;
        if (choice is null) return null;
        if (choice["message"] is JsonObject message && message["content"] is JsonValue content
            && content.TryGetValue<string>(out var s1))
            return s1;
        if (choice["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var s2)) return s2;
        return null;
    }

    /// <summary>模型偶尔会把整篇文档包进 ``` 围栏：剥掉，否则 <c>store.md</c> 里会多一层代码块。</summary>
    private static string StripFence(string text)
    {
        var body = text.Trim();
        if (!body.StartsWith("```", StringComparison.Ordinal)) return body;
        var firstLine = body.IndexOf('\n');
        if (firstLine < 0) return body;
        body = body[(firstLine + 1)..];
        var end = body.LastIndexOf("```", StringComparison.Ordinal);
        return (end >= 0 ? body[..end] : body).Trim();
    }

    private static string Snippet(string text) =>
        text.Length <= 300 ? text : text[..300] + "…";
}
