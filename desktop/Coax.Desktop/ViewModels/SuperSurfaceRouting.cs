using System;
using System.Collections.Generic;
using System.IO;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 表面切换要收放的一组窗口状态：草稿、滚动、页头档位、用量与忙碌。
/// 与 UI 框架 / 窗口无关，只读写 <see cref="SessionRuntime"/>，便于单测。
/// </summary>
public readonly record struct SurfaceSnapshot(
    string DraftText,
    bool AtBottom,
    string StatusPill,
    string StatusText,
    string StatusState,
    string UsageText,
    bool Busy,
    string Title,
    ContextUsage? TurnUsage);

/// <summary>
/// §3.1 宿主表面路由的纯判定（设计文档 §3.1.3）：工作区会话 ↔ Super 全局会话的收放、
/// 停止键目标、回报图标与回报文档的工作区归属。窗口只负责绑定，规则都在这里，可直接单测。
/// </summary>
public static class SuperSurfaceRouting
{
    /// <summary>
    /// 离开某个表面：把输入栏 / 页头当前值写回运行时（草稿、滚动、状态、用量）。
    /// <c>Busy</c> 由回合槽 / 运行时权威维护，快照字段只供 <see cref="Restore"/> 读取，不回写。
    /// </summary>
    public static void Capture(SessionRuntime runtime, SurfaceSnapshot snapshot)
    {
        runtime.DraftText = snapshot.DraftText;
        runtime.AtBottom = snapshot.AtBottom;
        runtime.StatusPill = snapshot.StatusPill;
        runtime.StatusText = snapshot.StatusText;
        runtime.StatusState = snapshot.StatusState;
        runtime.UsageText = snapshot.UsageText;
        runtime.Title = snapshot.Title;
        runtime.TurnUsage = snapshot.TurnUsage;
    }

    /// <summary>进入某个表面：读取它自己的草稿、滚动、状态与用量（同一份运行时只在窗口里镜像）。</summary>
    public static SurfaceSnapshot Restore(SessionRuntime runtime) => new(
        runtime.DraftText,
        runtime.AtBottom,
        runtime.StatusPill,
        runtime.StatusText,
        runtime.StatusState,
        runtime.UsageText,
        runtime.Busy,
        runtime.Title,
        runtime.TurnUsage);

    /// <summary>
    /// 输入栏换面收口：草稿 / 待发图片（<see cref="SessionRuntime.PendingImages"/>）/ 排队条 / 输入历史
    /// 都换成目标会话自己的。普通切会话、工作区切换、从 Super 点回会话都只走这一处，
    /// 避免 Super 的草稿留在工作区会话的输入框上。
    /// </summary>
    public static void EnterComposer(ComposerViewModel composer, SessionRuntime? target) =>
        composer.SwitchToSession(target);

    /// <summary>入口未读：正在看 Super 时视为已读（清零），否则 +1。</summary>
    public static void RowArrived(SessionRuntime runtime, bool superSurfaceActive) =>
        RowsArrived(runtime, 1, superSurfaceActive);

    /// <summary>批量到达：与逐行 <see cref="RowArrived"/> 同口径（未看 Super 时每行 +1）。</summary>
    public static void RowsArrived(SessionRuntime runtime, int count, bool superSurfaceActive)
    {
        if (count <= 0) return;
        if (superSurfaceActive) runtime.Unread = 0;
        else runtime.Unread += count;
    }

    /// <summary>进入 Super 表面：入口未读清零。</summary>
    public static void MarkSeen(SessionRuntime runtime) => runtime.Unread = 0;

    /// <summary>停止键目标：Super 表面由 <c>SuperagentSession.Cancel()</c> 取消；工作区会话走 ACP。</summary>
    public static bool RoutesStopToSuper(SessionRuntime? surface) => surface?.IsSuperagent == true;

    /// <summary>
    /// 页头「Session history」(Ctrl+H) 目标：Super 表面只列 Super 自己的归档对话，
    /// 不打开 <c>~/.grok/sessions</c> 的工作区历史。
    /// </summary>
    public static bool RoutesHistoryToSuper(bool superSurfaceActive) => superSurfaceActive;

    /// <summary>
    /// 页头「Restart agent」(Ctrl+R) 目标：Super 表面重载独立进程（模型层）；
    /// 工作区表面仍是「重启当前工作区会话」。Super 的「新对话」由 Ctrl+N 负责。
    /// </summary>
    public static bool RoutesRestartToSuper(bool superSurfaceActive) => superSurfaceActive;

    /// <summary>页头「Export Markdown」目标：Super 表面导出 Super 会话到自己的存储目录，不写工作区。</summary>
    public static bool RoutesExportToSuper(bool superSurfaceActive) => superSurfaceActive;

    /// <summary>会话行回报图标与悬停文案（等待 / 已取消 / 已回报）。</summary>
    public static (string Glyph, string Tip) ReportBadge(DispatchedReportPhase phase, string tip) => phase switch
    {
        DispatchedReportPhase.Waiting => ("⏳", tip),
        DispatchedReportPhase.Cancelled => ("⊘", tip),
        DispatchedReportPhase.Reported => ("✓", tip),
        _ => ("", ""),
    };

    /// <summary>
    /// 回报文档路径所属工作区：在工作区列表 / 驻留表里找包含该路径的目录（最长前缀优先）。
    /// 返回规范化后的绝对路径；没有命中返回 null（调用方退回系统默认应用）。
    /// </summary>
    public static string? WorkspaceForPath(string path, IEnumerable<string?> candidates)
    {
        string? best = null;
        foreach (var raw in candidates)
        {
            var full = WorkspaceLauncher.Normalize(raw);
            if (full is null) continue;
            if (!path.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            if (best is null || full.Length > best.Length) best = full;
        }
        return best;
    }
}
