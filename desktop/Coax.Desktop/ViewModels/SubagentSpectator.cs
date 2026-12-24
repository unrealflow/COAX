using ChatACP.WorkerServer.Core;
using Coax.Acp;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 一个子代理在工作台「旁观」里的只读会话：绑定它自己的工具行与时间线模型，
/// 按 revision 缓存快照，避免每帧把整段时间线重新物化（C1 / 对齐 ChatACP spectator）。
/// </summary>
internal sealed class SubagentSpectator
{
    private int _builtRevision = -1;
    private string _builtStatus = "";
    private SubagentSpectatorUi? _snapshot;

    public SubagentSpectator(ToolRow row, string toolLineId, string childSessionId)
    {
        Row = row;
        ToolLineId = toolLineId;
        ChildSessionId = childSessionId;
        Model = new SubagentTimelineModel();
    }

    public ToolRow Row { get; }

    /// <summary>主会话流里那条子代理行的 id（工作台条目 id 取 <c>spec_</c> + 它）。</summary>
    public string ToolLineId { get; }

    /// <summary>子会话 id（子代理流的入口；缺 child_session_id 时退回 subagent_id）。</summary>
    public string ChildSessionId { get; }

    public SubagentTimelineModel Model { get; }

    /// <summary>条目状态跟随所在工具行（运行中 / 完成 / 失败 / 已接管）。</summary>
    public string Status => Row.Status;

    /// <summary>工作台快照：内容按 <see cref="SubagentTimelineModel.Revision"/> 缓存。</summary>
    public SubagentSpectatorUi Snapshot()
    {
        var status = Status;
        if (_snapshot is not null && _builtRevision == Model.Revision && _builtStatus == status)
            return _snapshot;
        var messages = new List<WorkerMessageRecord>(Model.Timeline.Count + 2);
        foreach (var message in Model.BuildMessages())
        {
            messages.Add(new WorkerMessageRecord
            {
                Id = message.Id,
                Role = message.Role,
                Kind = message.Kind,
                Text = message.Text,
                Label = message.Label,
                Status = message.Status,
                Detail = message.Detail,
                ToolKind = message.ToolKind,
                Source = "system",
            });
        }
        _snapshot = new SubagentSpectatorUi
        {
            Id = "spec_" + ToolLineId,
            Label = SubagentTimelineModel.LabelOf(Model.Description, Model.SubagentType),
            Status = status,
            StartedAt = new DateTimeOffset(Row.StartedAt).ToUnixTimeMilliseconds(),
            ToolLineId = ToolLineId,
            Messages = messages,
        };
        _builtRevision = Model.Revision;
        _builtStatus = status;
        return _snapshot;
    }
}
