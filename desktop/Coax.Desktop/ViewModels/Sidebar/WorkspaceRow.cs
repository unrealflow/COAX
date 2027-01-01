using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 左栏「工作区 → agent」树的一行。行下列的是该工作区**当前启动的 agent**（每个 agent 一条会话），
/// 默认空；双击工作区行才起新 agent，具体历史会话由用户自己从「会话历史」里点开（见 §5.7.1）。
/// </summary>
public sealed partial class WorkspaceRow : ObservableObject
{
    public WorkspaceRow(string path, string displayName, bool isCurrent)
    {
        Path = path;
        PathTail = TailOf(path);
        RailGlyph = string.IsNullOrWhiteSpace(displayName)
            ? "?"
            : char.ToUpperInvariant(displayName.Trim()[0]).ToString();
        _displayName = displayName;
        _isCurrent = isCurrent;
    }

    public string Path { get; }

    /// <summary>左栏副标题里的路径尾段（一级目录名）：同名工作区靠它区分。</summary>
    public string PathTail { get; }

    /// <summary>折叠成 56px rail 时的单字符图标（工作区名首字）。</summary>
    public string RailGlyph { get; }

    [ObservableProperty]
    private string _displayName;

    [ObservableProperty]
    private bool _isCurrent;

    /// <summary>目录已被移走 / 删除：条目保留并标灰，只影响提示文案。</summary>
    [ObservableProperty]
    private bool _isMissing;

    /// <summary>X-07：左栏过滤后本行是否可见（工作区自身命中或任一 agent 命中）。</summary>
    [ObservableProperty]
    private bool _isFilterVisible = true;

    /// <summary>主从工作区（Master-Worker workspace）：首个会话为 Master，后续为 devN Worker。</summary>
    [ObservableProperty]
    private bool _isMasterWorker;

    public string MasterWorkerMenuText => IsMasterWorker
        ? "Leave Master-Worker mode"
        : "Convert to Master-Worker workspace";

    partial void OnIsMasterWorkerChanged(bool value)
    {
        OnPropertyChanged(nameof(MasterWorkerMenuText));
        OnPropertyChanged(nameof(MetaText));
    }

    private string _filterQuery = "";

    /// <summary>该工作区当前启动的 agent（由宿主就地刷新，行的滚动位置与手势状态保持不动）。</summary>
    public ObservableCollection<SessionTabRow> Agents { get; } = [];

    public bool HasAgents => Agents.Count > 0;

    /// <summary>该工作区有 agent 正在跑（左栏行尾的绿点）。</summary>
    public bool HasRunning => Agents.Any(a => a.IsBusy);

    public int RunningCount => Agents.Count(a => a.IsBusy);

    public string AgentCountText => Agents.Count == 0 ? "Double-click to launch agent" : $"{Agents.Count} agents";

    /// <summary>副标题：路径尾段 + agent 数 + 运行中标记；空的非当前工作区也要把「双击启动」写出来。</summary>
    public string MetaText => IsMissing
        ? "Directory missing · " + Path
        : $"{PathTail} · {AgentCountText}" +
          (IsMasterWorker ? " · Master-Worker" : "") +
          (RunningCount > 0 ? $" · {RunningCount} running" : "") +
          (IsCurrent ? " · Current workspace" : "");

    public string Tip => IsCurrent ? "Current workspace · " + Path : Path;

    /// <summary>就地替换 agent 列表：行本身不重建，左栏的滚动位置与双击状态都留在原处。</summary>
    public void SetAgents(IEnumerable<SessionTabRow> agents)
    {
        foreach (var existing in Agents) existing.IsWorkspaceCurrent = IsCurrent;
        // 会话行已就地复用：集合与顺序都没变的刷新直接返回，免得清空/回填触发
        // 一整套集合事件与左栏重排（忙碌态 / 未读变化会反复走到这里）。
        if (agents is IReadOnlyList<SessionTabRow> next && next.Count == Agents.Count)
        {
            var same = true;
            for (var i = 0; i < next.Count; i++)
            {
                if (ReferenceEquals(next[i], Agents[i])) continue;
                same = false;
                break;
            }
            if (same) return;
        }
        foreach (var previous in Agents) previous.PropertyChanged -= OnAgentPropertyChanged;
        Agents.Clear();
        foreach (var agent in agents)
        {
            agent.IsWorkspaceCurrent = IsCurrent;
            agent.PropertyChanged += OnAgentPropertyChanged;
            Agents.Add(agent);
        }
        OnPropertyChanged(nameof(HasAgents));
        OnPropertyChanged(nameof(HasRunning));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(AgentCountText));
        OnPropertyChanged(nameof(MetaText));
        ApplyFilterCore();
    }

    /// <summary>X-07：按查询串过滤——工作区名 / 路径 / 路径尾段，或旗下会话标题 / LocalId（大小写不敏感子串）。</summary>
    public void ApplyFilter(string? query)
    {
        _filterQuery = query?.Trim() ?? "";
        ApplyFilterCore();
    }

    private void ApplyFilterCore()
    {
        if (_filterQuery.Length == 0)
        {
            foreach (var agent in Agents) agent.IsFilterVisible = true;
            IsFilterVisible = true;
            return;
        }
        var query = _filterQuery;
        var workspaceHit = Contains(DisplayName, query) || Contains(Path, query) || Contains(PathTail, query);
        var anyAgentHit = false;
        foreach (var agent in Agents)
        {
            var hit = Contains(agent.Title, query) || Contains(agent.LocalId, query);
            anyAgentHit |= hit;
            agent.IsFilterVisible = workspaceHit || hit;
        }
        IsFilterVisible = workspaceHit || anyAgentHit;
    }

    private static bool Contains(string? text, string query) =>
        !string.IsNullOrEmpty(text) && text.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void OnAgentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SessionTabRow.IsBusy) or nameof(SessionTabRow.Unread)
            or nameof(SessionTabRow.Title))) return;
        if (e.PropertyName is nameof(SessionTabRow.Title)) ApplyFilterCore();
        OnPropertyChanged(nameof(HasRunning));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(AgentCountText));
        OnPropertyChanged(nameof(MetaText));
    }

    private static string TailOf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var name = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    partial void OnIsCurrentChanged(bool value)
    {
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(Tip));
        foreach (var agent in Agents) agent.IsWorkspaceCurrent = value;
    }

    partial void OnIsMissingChanged(bool value) => OnPropertyChanged(nameof(MetaText));

    partial void OnDisplayNameChanged(string value) => ApplyFilterCore();
}
