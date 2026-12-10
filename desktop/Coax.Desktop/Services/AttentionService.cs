using System;
using System.Collections.Generic;
using System.Linq;
using Coax.Desktop.Services.Ui;

namespace Coax.Desktop.Services;

/// <summary>注意力来源的语义分类（plan §3.3 F3）。</summary>
public enum AttentionKind
{
    /// <summary>回合正常完成。</summary>
    Done,

    /// <summary>回合失败 / 连接异常。</summary>
    Error,

    /// <summary>权限或提问等待用户。</summary>
    Permission,

    /// <summary>worker / 编排完成。</summary>
    Worker,
}

/// <summary>一条注意力：来源工作区 + 会话 / 页签 + 类型 + 时间 + 是否在屏。</summary>
public sealed record AttentionEntry(
    string Workspace,
    string Source,
    AttentionKind Kind,
    long RaisedAt,
    bool OnScreen = false)
{
    /// <summary>同一来源只保留最新一条（新事件覆盖旧事件）。</summary>
    public string Key => Workspace + "\u0000" + Source;
}

/// <summary>
/// 注意力收件箱（plan §2.5 / §3.3 F3）：会话完成、失败、等待权限统一汇总到这里，
/// 侧栏 / 任务栏只读这一份。「在屏即已读」由 Raise 的 OnScreen 表达。
/// </summary>
public interface IAttentionService
{
    void Raise(AttentionEntry entry);

    /// <summary>标记某来源已读；返回是否有条目被清掉。</summary>
    bool Dismiss(string workspace, string source);

    void DismissWorkspace(string workspace);

    void Reset();

    IReadOnlyList<AttentionEntry> Entries { get; }

    int Count { get; }

    event Action? Changed;

    /// <summary>汇总入口：窗口不在前台且有未读时闪任务栏；返回是否发出提示。</summary>
    bool FlashIfUnfocused(IWindowService window, bool enabled);
}

/// <summary>进程级注意力收件箱；UI 线程写入（VM 的 Post 已保证），读取侧加锁。</summary>
public sealed class AttentionService : IAttentionService
{
    public static AttentionService Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, AttentionEntry> _entries = new(StringComparer.Ordinal);

    public event Action? Changed;

    public IReadOnlyList<AttentionEntry> Entries
    {
        get
        {
            lock (_gate) return _entries.Values.OrderBy(e => e.RaisedAt).ToArray();
        }
    }

    public int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    public void Raise(AttentionEntry entry)
    {
        lock (_gate)
        {
            if (entry.OnScreen)
            {
                _entries.Remove(entry.Key);
            }
            else
            {
                _entries[entry.Key] = entry;
            }
        }
        Changed?.Invoke();
    }

    public bool Dismiss(string workspace, string source)
    {
        var removed = false;
        lock (_gate) removed = _entries.Remove(workspace + "\u0000" + source);
        if (removed) Changed?.Invoke();
        return removed;
    }

    public void DismissWorkspace(string workspace)
    {
        bool removed = false;
        lock (_gate)
        {
            foreach (var key in _entries.Where(e => e.Value.Workspace == workspace).Select(e => e.Key).ToArray())
                removed |= _entries.Remove(key);
        }
        if (removed) Changed?.Invoke();
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_entries.Count == 0) return;
            _entries.Clear();
        }
        Changed?.Invoke();
    }

    public bool FlashIfUnfocused(IWindowService window, bool enabled)
    {
        if (!enabled || Count == 0 || window.IsActive) return false;
        window.FlashTaskbar();
        return true;
    }
}
