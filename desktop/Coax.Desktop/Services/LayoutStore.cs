using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Coax.Desktop.Services.Persistence;

namespace Coax.Desktop.Services;

/// <summary>
/// 全局一份的用户布局：列宽 / 折叠 / details 页签 / 窗口 bounds / 选中工作区。
/// 与 cindy 的 <c>layout.v1.json</c> 同职责：第一帧就恢复用户布局，不允许先默认后跳变。
/// </summary>
public sealed class LayoutState
{
    /// <summary>
    /// 右栏页签编号空间的上界：0 工作台 / 1 文件 / 2 终端 / 3 检查器 / 4 Agent 运行 / 5 源代码管理 / 6 VPN。
    /// 与 <c>MainWindowViewModel.SourceControlTabIndex</c> 是同一条序列；这里留一份独立常量是因为
    /// 读坏布局文件时必须先能规范化，不能反过来构造视图模型。加页签时两处一起改。
    /// </summary>
    internal const int MaxDetailsKind = 6;

    public double SidebarWidth { get; set; } = 280;

    public bool SidebarCollapsed { get; set; }

    public double DetailsWidth { get; set; } = 720;

    public bool DetailsOpen { get; set; } = true;

    public int DetailsTab { get; set; } = 1;

    public double WindowWidth { get; set; } = 1440;

    public double WindowHeight { get; set; } = 900;

    public int? WindowX { get; set; }

    public int? WindowY { get; set; }

    public bool Maximized { get; set; }

    /// <summary>写盘代数（B1-4）：每次原子写回自增，用于锁内读改写校验。</summary>
    public long Rev { get; set; }

    /// <summary>文件面板左列（资源管理器树）的宽度。</summary>
    public double FileTreeWidth { get; set; } = 280;

    /// <summary>右栏底部状态栏里被右键菜单隐藏的按钮 Id（全局一份；缺字段表示全部显示）。</summary>
    public List<string> HiddenStatusBarItems { get; set; } = [];

    public string? ActiveWorkspace { get; set; }

    /// <summary>
    /// 每个工作区自己的右栏页签（条上开着的 kind / 活动页签 / 上次选中的会话）。
    /// 面板宽度与开合是窗口一份（<see cref="DetailsWidth"/> / <see cref="DetailsOpen"/>）：
    /// 切工作区只换内容，列宽与开合不跟着换，否则用户读作「布局被重置」。
    /// </summary>
    public Dictionary<string, WorkspaceLayout> Workspaces { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取某工作区的页签状态；首次访问按全局默认值建一项。</summary>
    public WorkspaceLayout WorkspaceFor(string? cwd)
    {
        // 键必须与写回时同形：同一个目录用 8.3 短名 / 相对路径 / 末尾分隔符出现时，
        // 文本比较会当成另一个工作区，右栏因此退回默认宽度与默认页签（读作「布局被重置」）。
        var key = LayoutStore.WorkspaceKey(cwd);
        if (!Workspaces.TryGetValue(key, out var state))
        {
            // 新工作区只补页签状态：宽度与开合取自窗口（不在工作区条目里复制一份）。
            state = new WorkspaceLayout { DetailsTab = DetailsTab };
            Workspaces[key] = state;
        }
        return state;
    }
}

/// <summary>单个工作区在布局清单里的页签状态（工作区切换只换它，不动窗口的列宽）。</summary>
public sealed class WorkspaceLayout
{
    /// <summary>
    /// 旧文件的每工作区右栏宽度 / 开合：只为读旧文件保留，不再参与恢复（宽度与开合现在
    /// 是窗口一份）。写回时也不再更新这两项，旧文件留着旧值即可。
    /// </summary>
    public double DetailsWidth { get; set; } = 720;

    public bool DetailsOpen { get; set; } = true;

    public int DetailsTab { get; set; } = 1;

    /// <summary>
    /// D1：右栏 pane 树（leaf / split）。有值时优先于平铺的 <see cref="DetailsKinds"/>；
    /// 缺字段（旧文件）由 <see cref="PaneNode.FromFlatTabs"/> 迁移成单 leaf。
    /// </summary>
    public PaneNode? PaneTree { get; set; }

    /// <summary>
    /// 右栏页签条上开着的 kind（按条上顺序；2 表示一条终端页签，可重复）。空列表代表
    /// 「页签全关、右栏仍开着」，与缺字段（旧文件，回退默认的「工作台 + 文件」）区分。
    /// </summary>
    public List<int>? DetailsKinds { get; set; }

    /// <summary>
    /// 终端页签的标题（条上顺序）。重启后按它恢复「终端 3」这类编号，而不是重新从 1 数；
    /// 旧文件没有这一项时按条数重新编号。
    /// </summary>
    public List<string>? DetailsTerminalTitles { get; set; }

    /// <summary>活动终端在终端页签集合里的下标（-1 = 旧文件，回退到最后一条）。</summary>
    public int DetailsActiveTerminal { get; set; } = -1;

    /// <summary>
    /// 终端页签的稳定 id（条上顺序，与标题一一对应）。文本恢复按它匹配，关掉中间页签后
    /// 后面的存档不会前移错配；旧文件没有这一项时按位置回退。
    /// </summary>
    public List<string>? DetailsTerminalIds { get; set; }

    /// <summary>终端页签颜色（<c>#RRGGBB</c>，空串 = 主题色；条上顺序）。</summary>
    public List<string>? DetailsTerminalColors { get; set; }

    /// <summary>终端页签图标资源键（空串 = 默认终端图标；条上顺序）。</summary>
    public List<string>? DetailsTerminalIcons { get; set; }

    /// <summary>
    /// 源代码管理页的折叠 / 视图 / 排序（按工作区一份）：与页签集合走同一份布局清单，
    /// 不另开持久化文件。缺字段（旧文件）按 VS Code 形态的默认值展开 Changes / Repositories、收起 Graph。
    /// </summary>
    public ScmLayout? Scm { get; set; }
}

/// <summary>
/// 源代码管理三块区块与 Git Output 的高度口径：面板拖动范围、布局写盘 clamp 与恢复都取这一份，
/// 三处不各写一套上下限（改动只落这里）。
/// </summary>
public static class ScmSectionMetrics
{
    /// <summary>展开态区块的最小高度：再矮就折叠（拖动松手时低于这个值按折叠处理）。</summary>
    public const double MinSectionHeight = 96;

    public const double MaxSectionHeight = 1600;

    public const double MinGitOutputHeight = 90;

    public const double MaxGitOutputHeight = 480;

    public const double DefaultChangesHeight = 420;

    public const double DefaultRepositoriesHeight = 168;

    public const double DefaultGraphHeight = 220;

    public const double DefaultGitOutputHeight = 190;

    public static double ClampSection(double value, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, MinSectionHeight, MaxSectionHeight) : fallback;

    public static double ClampGitOutput(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, MinGitOutputHeight, MaxGitOutputHeight) : DefaultGitOutputHeight;
}

/// <summary>源代码管理页的三块可折叠区块与列表形态（对齐 VS Code SCM 视图的 Changes / Repositories / Graph）。</summary>
public sealed class ScmLayout
{
    /// <summary>列表 / 树视图；<c>null</c> 表示旧文件，用默认（树）。</summary>
    public bool? TreeView { get; set; }

    /// <summary>排序：name / path / status。</summary>
    public string? SortMode { get; set; }

    public bool ChangesExpanded { get; set; } = true;

    public bool StagedExpanded { get; set; } = true;

    public bool RepositoriesExpanded { get; set; } = true;

    /// <summary>提交图默认收起：展开才跑 <c>git log</c>，避免每次打开页签多一条子进程。</summary>
    public bool GraphExpanded { get; set; }

    /// <summary>
    /// 三块区块的高度（像素；缺字段 = 旧文件，按 <see cref="ScmSectionMetrics"/> 的默认值）。
    /// 拖动分隔条释放时写入，恢复时按面板实际高度等比缩放。
    /// </summary>
    public double? ChangesHeight { get; set; }

    public double? RepositoriesHeight { get; set; }

    public double? GraphHeight { get; set; }

    /// <summary>Git Output 框的高度（像素）；折叠 / 展开仍由面板的按钮控制。</summary>
    public double? GitOutputHeight { get; set; }
}

/// <summary>
/// 布局清单：<c>~/.chatacp/coax-layout.json</c>。读取宽进（坏文件回退默认且不覆盖），
/// 写入窄出（tmp + rename 原子替换），避免半截文件把下次启动的布局打回默认。
/// </summary>
public static class LayoutStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static string StorePath => Path.Combine(ThemePackService.ChatAcpHome, "coax-layout.json");

    /// <summary>
    /// 工作区键：归一到绝对路径并去掉末尾分隔符。
    /// 同一个目录的不同写法必须落进同一项，否则切过去时读不到自己的右栏状态。
    /// 注：注释里原写的「8.3 短名展开成长名」实现上并未做（只 GetFullPath），
    /// 归一变更会导致既有布局键失配并丢失，因此本批仅修正注释、不改行为。
    /// </summary>
    public static string WorkspaceKey(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return "";
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        }
        catch
        {
            return cwd.Trim();
        }
    }

    /// <summary>上次读取时文件不可解析：仅作诊断记录；损坏文件已隔离，本次运行允许重建写回（B1-4）。</summary>
    public static bool WasCorrupt { get; private set; }

    private static LayoutState Parse(string text)
    {
        var state = JsonSerializer.Deserialize(text, LayoutJsonContext.Default.LayoutState)
                    ?? throw new JsonException("layout root is null");
        return Normalize(state);
    }

    public static LayoutState Load()
    {
        var loaded = PersistStore.Load(StorePath, Parse, static () => new LayoutState(),
            message => System.Diagnostics.Trace.WriteLine(message));
        WasCorrupt = loaded.Status == PersistLoadStatus.Corrupt;
        return loaded.Value;
    }

    public static void Save(LayoutState state)
    {
        PersistStore.Replace(StorePath, Parse, static () => new LayoutState(), state,
            static (value, rev) =>
            {
                value.Rev = rev;
                return JsonSerializer.Serialize(Normalize(value), LayoutJsonContext.Default.LayoutState);
            },
            static value => value.Rev,
            message => System.Diagnostics.Trace.WriteLine(message));
    }

    private static LayoutState Normalize(LayoutState state)
    {
        // 字典的比较器不随 JSON 保留：读回来重建一次，路径大小写不敏感；键同时归一到真实
        // 绝对路径，同一个目录的 8.3 短名写法与长名写法合并成一项（否则读作两个工作区）。
        var canonical = new Dictionary<string, WorkspaceLayout>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, workspace) in state.Workspaces
                     ?? new Dictionary<string, WorkspaceLayout>())
        {
            var key = WorkspaceKey(rawKey);
            if (!canonical.TryGetValue(key, out var existing))
            {
                canonical[key] = workspace;
                continue;
            }
            // 重复项：页签集合更完整的一份胜出（缺字段的默认项不该盖掉用户调过的右栏）。
            if (existing.DetailsKinds is null && workspace.DetailsKinds is not null)
            {
                existing.DetailsKinds = workspace.DetailsKinds;
                existing.DetailsTab = workspace.DetailsTab;
                existing.DetailsWidth = workspace.DetailsWidth;
                existing.DetailsOpen = workspace.DetailsOpen;
                existing.DetailsTerminalTitles = workspace.DetailsTerminalTitles;
                existing.DetailsTerminalIds = workspace.DetailsTerminalIds;
                existing.DetailsTerminalColors = workspace.DetailsTerminalColors;
                existing.DetailsTerminalIcons = workspace.DetailsTerminalIcons;
                existing.DetailsActiveTerminal = workspace.DetailsActiveTerminal;
            }
        }
        state.Workspaces = canonical;
        // 旧文件只有一份右栏状态：按上次的 ActiveWorkspace 迁成该工作区的一项。
        if (state.Workspaces.Count == 0 && !string.IsNullOrWhiteSpace(state.ActiveWorkspace))
        {
            state.Workspaces[WorkspaceKey(state.ActiveWorkspace)] = new WorkspaceLayout
            {
                DetailsWidth = state.DetailsWidth,
                DetailsOpen = state.DetailsOpen,
                DetailsTab = state.DetailsTab,
            };
        }
        // 每个工作区的右栏偏好也过一遍：字典里的值同样来自磁盘，坏值不能带到列宽和 PTY 数量上。
        foreach (var workspace in state.Workspaces.Values)
        {
            workspace.DetailsWidth = ClampFinite(workspace.DetailsWidth, 240, 2400, 720);
            workspace.DetailsTab = Math.Clamp(workspace.DetailsTab, 0, LayoutState.MaxDetailsKind);
            workspace.DetailsKinds = NormalizeKinds(workspace.DetailsKinds);
            workspace.DetailsTerminalTitles = NormalizeTitles(workspace.DetailsTerminalTitles);
            var terminals = workspace.DetailsKinds?.Count(k => k == 2) ?? 0;
            workspace.DetailsTerminalIds = NormalizeIds(workspace.DetailsTerminalIds, terminals);
            workspace.DetailsTerminalColors = NormalizeMeta(workspace.DetailsTerminalColors, terminals, 7);
            workspace.DetailsTerminalIcons = NormalizeMeta(workspace.DetailsTerminalIcons, terminals, 32);
            workspace.DetailsActiveTerminal = terminals == 0
                ? -1
                : Math.Clamp(workspace.DetailsActiveTerminal, -1, terminals - 1);
            workspace.PaneTree = NormalizePaneTree(workspace);
            workspace.Scm = NormalizeScm(workspace.Scm);
        }

        // 这里只挡住脏数据：真正的上下限按窗口宽度在 MainWindow.ApplyLayoutColumns 里求值，
        // 宽屏允许把两侧拖得比旧的 420 / 520 更宽。侧栏列现在是内容宽（dsh 280，最小 264）。
        state.SidebarWidth = ClampFinite(state.SidebarWidth, 264, 776, 280);
        state.DetailsWidth = ClampFinite(state.DetailsWidth, 240, 2400, 720);
        state.FileTreeWidth = ClampFinite(state.FileTreeWidth, 180, 560, 280);
        state.HiddenStatusBarItems = NormalizeHiddenStatusBarItems(state.HiddenStatusBarItems);
        state.DetailsTab = Math.Clamp(state.DetailsTab, 0, LayoutState.MaxDetailsKind);
        if (!double.IsFinite(state.WindowWidth) || state.WindowWidth < 960) state.WindowWidth = 1440;
        if (!double.IsFinite(state.WindowHeight) || state.WindowHeight < 540) state.WindowHeight = 900;
        // 屏外坐标（静默取证停在 -32000、拔掉外接屏后的旧坐标）一律丢掉：照它开窗会落在屏幕外，
        // 用户读作「程序启动了但看不到窗口」，首帧列宽也会按错误的客户区宽度先算一遍。
        // 窗口能落到的坐标离虚拟屏幕最多几千像素，±10000 已覆盖常见的多屏组合。
        if (state.WindowX is < -10000 or > 10000 || state.WindowY is < -10000 or > 10000)
        {
            state.WindowX = null;
            state.WindowY = null;
        }
        return state;
    }

    /// <summary>行列表来自磁盘：只收短 Id，去重并限制条目数，脏项直接丢弃。</summary>
    private static List<string> NormalizeHiddenStatusBarItems(List<string>? ids)
    {
        var clean = new List<string>();
        if (ids is null) return clean;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in ids)
        {
            var id = (raw ?? "").Trim();
            if (id.Length == 0 || id.Length > 64) continue;
            if (!seen.Add(id)) continue;
            clean.Add(id);
            if (clean.Count >= 64) break;
        }
        return clean;
    }

    /// <summary>页签集合只收已知 kind；终端页签最多 32 条（坏文件不该在下次启动开一堆 shell）。</summary>
    private static List<int>? NormalizeKinds(List<int>? kinds)
    {
        if (kinds is null) return null;
        var clean = new List<int>(kinds.Count);
        var terminals = 0;
        foreach (var kind in kinds)
        {
            // 4 = agent 运行记录页、5 = 源代码管理页、6 = VPN（都是单例）：坏文件里重复的只收一条。
            if (kind is < 0 or > LayoutState.MaxDetailsKind) continue;
            if (kind is 4 or 5 or 6 && clean.Contains(kind)) continue;
            if (kind == 2 && terminals++ >= 32) continue;
            clean.Add(kind);
        }
        return clean;
    }

    /// <summary>终端标题来自磁盘：只收能显示的短文本，脏项回退成空（恢复时按序号重新编号）。</summary>
    private static List<string>? NormalizeTitles(List<string>? titles)
    {
        if (titles is null) return null;
        var clean = new List<string>(titles.Count);
        foreach (var title in titles)
        {
            var value = (title ?? "").Trim();
            if (value.Length > 64) value = value[..64];
            clean.Add(value);
        }
        return clean;
    }

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    /// <summary>
    /// 源代码管理区块高度：拖动上限与面板同源（<see cref="ScmSectionMetrics"/>）。
    /// 缺字段保留 null（旧文件 = 面板用自己的默认值），脏值（NaN / 越界）回落到默认。
    /// </summary>
    private static ScmLayout? NormalizeScm(ScmLayout? scm)
    {
        if (scm is null) return null;
        if (scm.ChangesHeight is { } changes)
            scm.ChangesHeight = ClampFinite(changes, ScmSectionMetrics.MinSectionHeight,
                ScmSectionMetrics.MaxSectionHeight, ScmSectionMetrics.DefaultChangesHeight);
        if (scm.RepositoriesHeight is { } repositories)
            scm.RepositoriesHeight = ClampFinite(repositories, ScmSectionMetrics.MinSectionHeight,
                ScmSectionMetrics.MaxSectionHeight, ScmSectionMetrics.DefaultRepositoriesHeight);
        if (scm.GraphHeight is { } graph)
            scm.GraphHeight = ClampFinite(graph, ScmSectionMetrics.MinSectionHeight,
                ScmSectionMetrics.MaxSectionHeight, ScmSectionMetrics.DefaultGraphHeight);
        if (scm.GitOutputHeight is { } output)
            scm.GitOutputHeight = ClampFinite(output, ScmSectionMetrics.MinGitOutputHeight,
                ScmSectionMetrics.MaxGitOutputHeight, ScmSectionMetrics.DefaultGitOutputHeight);
        return scm;
    }

    /// <summary>
    /// 终端 id 来自磁盘：只收短 token，长度对齐终端页签数（缺的补空串，多出的丢掉）。
    /// 空串表示「旧存档 / 无 id」，恢复时按位置回退。
    /// </summary>
    public static List<string>? NormalizeIds(List<string>? ids, int terminals)
    {
        if (ids is null) return null;
        var clean = new List<string>(Math.Max(ids.Count, terminals));
        for (var i = 0; i < ids.Count && clean.Count < terminals; i++)
        {
            var value = (ids[i] ?? "").Trim();
            if (value.Length > 40 || value.Any(c => char.IsControl(c) || c == '|')) value = "";
            clean.Add(value);
        }
        while (clean.Count < terminals) clean.Add("");
        return clean;
    }

    /// <summary>页签颜色 / 图标这类短元数据：长度对齐终端数，超长或含控制字符的置空。</summary>
    private static List<string>? NormalizeMeta(List<string>? values, int terminals, int maxLength)
    {
        if (values is null) return null;
        var clean = new List<string>(Math.Max(values.Count, terminals));
        for (var i = 0; i < values.Count && clean.Count < terminals; i++)
        {
            var value = (values[i] ?? "").Trim();
            if (value.Length > maxLength || value.Any(char.IsControl)) value = "";
            clean.Add(value);
        }
        while (clean.Count < terminals) clean.Add("");
        return clean;
    }

    /// <summary>
    /// D1：pane 树来自磁盘。缺字段时按平铺页签迁移；非法节点 / 深度超限回退成单 leaf；
    /// 叶子页签只收已知 kind，终端 id 走同一份规范化。
    /// </summary>
    private static PaneNode? NormalizePaneTree(WorkspaceLayout workspace)
    {
        if (workspace.PaneTree is null)
        {
            if (workspace.DetailsKinds is not { } kinds) return null;
            return PaneNode.FromFlatTabs(kinds, workspace.DetailsTerminalIds, workspace.DetailsTab);
        }

        var tree = NormalizePaneNode(workspace.PaneTree, depth: 0);
        if (tree is not null) return tree;
        return workspace.DetailsKinds is { } flat
            ? PaneNode.FromFlatTabs(flat, workspace.DetailsTerminalIds, workspace.DetailsTab)
            : null;
    }

    private static PaneNode? NormalizePaneNode(PaneNode? node, int depth)
    {
        if (node is null || depth > 4) return null;
        if (node.IsLeaf)
        {
            var tabs = new List<PaneTabRef>(node.Tabs?.Count ?? 0);
            var terminals = 0;
            foreach (var tab in node.Tabs ?? [])
            {
                if (tab is null || tab.Kind is < 0 or > LayoutState.MaxDetailsKind) continue;
                if (tab.Kind == 2)
                {
                    if (terminals >= 32) continue;
                    terminals++;
                }
                var id = tab.TerminalId?.Trim();
                if (id is { Length: > 40 } || (id is not null && id.Any(c => char.IsControl(c) || c == '|'))) id = "";
                tabs.Add(new PaneTabRef { Kind = tab.Kind, TerminalId = tab.Kind == 2 ? id : null });
            }
            var active = tabs.Count == 0 ? 0 : Math.Clamp(node.ActiveIndex, 0, tabs.Count - 1);
            return new PaneNode { Kind = PaneNodeKind.Leaf, Tabs = tabs, ActiveIndex = active };
        }

        var first = NormalizePaneNode(node.First, depth + 1);
        var second = NormalizePaneNode(node.Second, depth + 1);
        if (first is null || second is null)
        {
            // 半棵树没有意义：保留能用的那一侧，另一侧丢弃。
            return first ?? second;
        }
        return new PaneNode
        {
            Kind = PaneNodeKind.Split,
            First = first,
            Second = second,
            Ratio = ClampFinite(node.Ratio, 0.2, 0.8, 0.5),
        };
    }
}
