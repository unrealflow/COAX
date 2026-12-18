using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 自动化目标 <c>@super</c> 的一条待派发提示词（设计文档 2026-12-16 §4.2）。
/// </summary>
public sealed record SuperagentPendingDispatch(string JobId, string Name, string Prompt, DateTimeOffset FiredAt);

/// <summary>
/// 自动化目标 <c>@super</c> 的延迟派发队列。
/// <para>
/// 到点时 Super 正在跑回合：按 <c>jobId</c> 合并入队，不丢弃、不打断。出队要同时满足
/// 「距上一次 Super 回合结束 ≥ dispatchIdleMinutes」与「用户离开 ≥ dispatchIdleMinutes」
///（后者由 <c>dispatchRequireUserIdle</c> 控制，默认 true），与 TODO 自动驾驶同口径。
/// 状态落 <c>%LOCALAPPDATA%\Coax\superagent\dispatch-queue.json</c>（原子写），重启继续等待。
/// </para>
/// <para>只在 UI 线程访问；写盘失败只记日志，不打断调度。</para>
/// </summary>
public sealed class SuperagentDispatchQueue
{
    public const int DefaultIdleMinutes = 10;
    public const int MaxItems = 20;
    public const string FileName = "dispatch-queue.json";

    /// <summary>排队超过该时长直接丢弃：cron 的语义是「到点尝试」，过期条目已无意义。</summary>
    public static readonly TimeSpan ItemTtl = TimeSpan.FromHours(24);

    private readonly string _path;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string>? _log;
    private readonly Action<SuperagentPendingDispatch, string>? _onDrop;
    private readonly List<SuperagentPendingDispatch> _items = [];

    public SuperagentDispatchQueue(string root, Func<DateTimeOffset>? now = null, Action<string>? log = null,
        Action<SuperagentPendingDispatch, string>? onDrop = null)
    {
        _path = Path.Combine(root, FileName);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _onDrop = onDrop;
        Load();
    }

    public string FilePath => _path;

    public int Count => _items.Count;

    public IReadOnlyList<SuperagentPendingDispatch> Snapshot => _items.ToList();

    /// <summary>队首（按 FiredAt 升序）；空队列返回 null。</summary>
    public SuperagentPendingDispatch? Peek() => _items.Count == 0 ? null : _items[0];

    /// <summary>入队：同 jobId 覆盖为最新提示词与时间；超出上限丢最旧。</summary>
    public void Enqueue(string jobId, string name, string prompt)
    {
        if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(prompt)) return;
        var item = new SuperagentPendingDispatch(jobId.Trim(), name ?? "", prompt.Trim(), _now());
        var index = _items.FindIndex(i => string.Equals(i.JobId, item.JobId, StringComparison.Ordinal));
        if (index >= 0) _items[index] = item;
        else _items.Add(item);
        Sort();
        while (_items.Count > MaxItems)
        {
            var oldest = _items[0];
            _items.RemoveAt(0);
            _onDrop?.Invoke(oldest, $"延迟队列已满（上限 {MaxItems}）");
        }
        Save();
        _log?.Invoke($"[automation] Super 目标作业 {item.JobId} 已入延迟队列（共 {_items.Count} 条）");
    }

    /// <summary>派发成功后出队。</summary>
    public bool Remove(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return false;
        var removed = _items.RemoveAll(i => string.Equals(i.JobId, jobId.Trim(), StringComparison.Ordinal)) > 0;
        if (removed) Save();
        return removed;
    }

    /// <summary>丢弃超时条目；返回丢弃条数。</summary>
    public int PurgeExpired()
    {
        if (_items.Count == 0) return 0;
        var now = _now();
        var expired = _items.Where(i => now - i.FiredAt > ItemTtl).ToList();
        if (expired.Count == 0) return 0;
        foreach (var item in expired)
        {
            _items.Remove(item);
            _onDrop?.Invoke(item, "延迟派发过期（超过 24 h）");
        }
        Save();
        return expired.Count;
    }

    /// <summary>是否达到派发窗口：Super 回合结束空闲与用户离开都达到 <c>dispatchIdleMinutes</c>。</summary>
    public static bool GatesOpen(DateTimeOffset now, DateTimeOffset lastTurnEndedAt, TimeSpan userIdle)
    {
        var settings = ReadSettings();
        var threshold = TimeSpan.FromMinutes(settings.IdleMinutes);
        if (now - lastTurnEndedAt < threshold) return false;
        return !settings.RequireUserIdle || userIdle >= threshold;
    }

    /// <summary><c>agents.json</c> 的 <c>superagent.dispatch*</c> 段（每次重读，缺字段用默认值）。</summary>
    public static DispatchSettings ReadSettings()
    {
        SharedConfig.ReadOnlyConfig? config = null;
        try { config = SharedConfig.AgentsReadOnly; }
        catch (Exception) { /* 读不到配置按默认：10 分钟、要求用户离开 */ }
        var minutes = Math.Clamp(config?.GetInt(SuperagentSettings.Section, "dispatchIdleMinutes") ?? DefaultIdleMinutes,
            1, 240);
        var requireUserIdle = config?.GetBool(SuperagentSettings.Section, "dispatchRequireUserIdle") ?? true;
        return new DispatchSettings(minutes, requireUserIdle);
    }

    public readonly record struct DispatchSettings(int IdleMinutes, bool RequireUserIdle);

    private void Sort() => _items.Sort((a, b) => a.FiredAt.CompareTo(b.FiredAt));

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var text = File.ReadAllText(_path, Encoding.UTF8);
            var root = JsonNode.Parse(text) as JsonObject;
            if (root?["items"] is not JsonArray array)
            {
                var quarantined = AtomicFile.TryQuarantine(_path);
                _log?.Invoke($"[automation] dispatch-queue 格式无效，已隔离：{quarantined ?? "未隔离"}");
                return;
            }
            foreach (var node in array)
            {
                if (node is not JsonObject entry) continue;
                var jobId = (string?)entry["jobId"];
                var prompt = (string?)entry["prompt"];
                if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(prompt)) continue;
                var firedAt = DateTimeOffset.TryParse((string?)entry["firedAt"], out var parsed) ? parsed : _now();
                _items.Add(new SuperagentPendingDispatch(jobId, (string?)entry["name"] ?? "", prompt, firedAt));
            }
            Sort();
            // 启动时静默裁掉超上限的旧条目（不回放跳过记录，避免每次启动刷同一条）。
            while (_items.Count > MaxItems) _items.RemoveAt(0);
        }
        catch (Exception ex)
        {
            _items.Clear();
            var quarantined = AtomicFile.TryQuarantine(_path);
            _log?.Invoke($"[automation] dispatch-queue 读取失败（{ex.GetType().Name}），已隔离：{quarantined ?? "未隔离"}");
        }
    }

    private void Save()
    {
        try
        {
            var root = new JsonObject
            {
                ["v"] = 1,
                ["updatedAt"] = _now().ToString("O"),
                ["items"] = new JsonArray(_items.Select(item => (JsonNode)new JsonObject
                {
                    ["jobId"] = item.JobId,
                    ["name"] = item.Name,
                    ["prompt"] = item.Prompt,
                    ["firedAt"] = item.FiredAt.ToString("O"),
                }).ToArray()),
            };
            AtomicFile.WriteAllText(_path, root.ToJsonString());
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[automation] dispatch-queue 写入失败：{ex.GetType().Name}: {ex.Message}");
        }
    }
}
