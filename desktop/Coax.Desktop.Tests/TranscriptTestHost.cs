using Coax.Acp;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Tests;

/// <summary>最小宿主：只实现「显示更早」用到的接口，把源文件事件落成对应用户 / 助手行。</summary>
internal sealed class TranscriptTestHost : ISessionStreamHost
{
    public IUiDispatcher Ui { get; } = new SynchronousUiDispatcher();

    public SessionRuntime? ActiveSession { get; set; }

    public bool ShowThinking => false;

    public bool ReplayActive => false;

    public void RequestNewTail() { }

    public void DropTrajectoryEntry(TranscriptRow row) { }

    public void AddLog(string text, string category) { }

    public void ApplyTranscriptUpdate(GrokUpdate update, SessionRuntime target)
    {
        switch (update.Kind)
        {
            case GrokUpdateKind.UserMessageChunk:
                target.Rows.Add(new UserRow(update.Text ?? ""));
                break;
            case GrokUpdateKind.AgentMessageChunk:
                target.Rows.Add(new AssistantRow(update.Text ?? ""));
                break;
        }
    }

    public void NotifyHistoryRevealed() { }
}
