using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.Messaging;

namespace Coax.Desktop.Messages;

/// <summary>
/// 跨 ViewModel 的消息（plan §2.5）：子 VM 不互相持有引用，只通过 <see cref="WeakReferenceMessenger"/> 订阅。
/// NativeAOT 下消息类型是普通 sealed record，没有反射注册需求。
/// </summary>
public sealed record WorkspaceChangedMessage(string Cwd);

public sealed record SessionActivatedMessage(string Workspace, string LocalId, string? SessionId);

public sealed record AttentionChangedMessage(string Workspace, string Source, AttentionKind Kind);

public sealed record LayoutChangedMessage(string Workspace, double SidebarWidth, double DetailsWidth, bool DetailsOpen);

public sealed record TurnSnapshotChangedMessage(string Workspace, string LocalId);

/// <summary>
/// 发送入口集中在这里：调用点只关心语义，不直接拼消息构造器；UI 线程外的调用方先 Post 到 UI 线程。
/// </summary>
public static class UiMessages
{
    public static void WorkspaceChanged(string cwd) =>
        WeakReferenceMessenger.Default.Send(new WorkspaceChangedMessage(cwd));

    public static void SessionActivated(string workspace, string localId, string? sessionId) =>
        WeakReferenceMessenger.Default.Send(new SessionActivatedMessage(workspace, localId, sessionId));

    public static void AttentionChanged(string workspace, string source, AttentionKind kind) =>
        WeakReferenceMessenger.Default.Send(new AttentionChangedMessage(workspace, source, kind));

    public static void LayoutChanged(string workspace, double sidebarWidth, double detailsWidth, bool detailsOpen) =>
        WeakReferenceMessenger.Default.Send(new LayoutChangedMessage(workspace, sidebarWidth, detailsWidth, detailsOpen));

    public static void TurnSnapshotChanged(string workspace, string localId) =>
        WeakReferenceMessenger.Default.Send(new TurnSnapshotChangedMessage(workspace, localId));
}
