#if COAX_PROBE
using System.Text;
using Coax.Acp;
using Coax.Desktop.Controls;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 2026-12-12：worker 折叠同步与 JSON 卡的真实宿主取证入口（仅 --shot 探针）。
/// 全部走生产路径（ToTranscriptRow / UpdateWorkerRow / ToolSection / CapToolBody），不另写分支。
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>探针等待首条消息把会话运行时装起来（--autorun 之后才可能非空）。</summary>
    internal bool ProbeHasActiveSession => _activeSession is not null;

    /// <summary>
    /// 思考记录先以运行态到达、再以结束态更新：断言运行态与表头被回写，
    /// 且新到达的结束思考沿用 <see cref="WorkerThinkingFoldMode"/> 粘性档。
    /// </summary>
    internal string ProbeWorkerFoldSync()
    {
        WorkerTranscript.Clear();
        _workerTranscriptRows.Clear();
        var record = new ChatACP.WorkerServer.Core.WorkerMessageRecord
        {
            Id = "probe-thought",
            Kind = "thought",
            Text = "worker 思考：先看上下文。",
            Status = "in_progress",
        };
        var row = ToTranscriptRow(record, Cwd);
        _workerTranscriptRows[record.Id] = row;
        WorkerTranscript.Add(row);
        var running = (ThoughtRow)row;
        var runningHead = running.HeadText;
        var runningFold = running.FoldMode;

        record.Text = "worker 思考：先看上下文，确认写入通道。";
        record.Status = "completed";
        UpdateWorkerRow(row, record, Cwd, null);

        var sticky = WorkerThinkingFoldMode;
        WorkerThinkingFoldMode = FoldMode.Expanded;
        var later = new ChatACP.WorkerServer.Core.WorkerMessageRecord
        {
            Id = "probe-thought-2",
            Kind = "thought",
            Text = "第二段 worker 思考。",
            Status = "in_progress",
        };
        var laterRow = ToTranscriptRow(later, Cwd);
        _workerTranscriptRows[later.Id] = laterRow;
        WorkerTranscript.Add(laterRow);
        later.Status = "completed";
        UpdateWorkerRow(laterRow, later, Cwd, null);

        // 首条记录直接以 completed 到达：必须沿用粘性档，不能落到默认 Collapsed。
        WorkerThinkingFoldMode = FoldMode.Expanded;
        var firstDone = new ChatACP.WorkerServer.Core.WorkerMessageRecord
        {
            Id = "probe-thought-3",
            Kind = "thought",
            Text = "首条即结束的 worker 思考。",
            Status = "completed",
        };
        var firstDoneRow = (ThoughtRow)ToTranscriptRow(firstDone, Cwd);
        WorkerThinkingFoldMode = sticky;

        return $"rows={WorkerTranscript.Count} runningHead='{runningHead}' " +
               $"runningFold={runningFold} doneRunning={running.IsRunning} " +
               $"doneHead='{running.HeadText}' doneFold={running.FoldMode} " +
               $"stickyDoneFold={((ThoughtRow)laterRow).FoldMode} " +
               $"firstDoneRunning={firstDoneRow.IsRunning} firstDoneFold={firstDoneRow.FoldMode}";
    }

    /// <summary>一条助手消息：围栏 JSON、裸 JSON 段落与一张两列表格，全部走 MarkdownBlock。</summary>
    internal string ProbeSeedJsonTranscript()
    {
        if (_activeSession is not { } runtime) return "no-active";
        const string body = """
## JSON 卡验收

```json
{"servers":[{"name":"chatacp-context","tools":4,"running":true}],"workspace":{"path":"D:\\work\\demo","dirty":false}}
```

裸 JSON 段落：

{
  "ok": true,
  "rows": 3
}

| 能力 | 状态 |
| --- | --- |
| 表格铺满 | 验证 |
| JSON 卡 | 验证 |
""";
        runtime.Rows.Add(new AssistantRow(body));
        return $"rows={runtime.Rows.Count} chars={body.Length}";
    }

    /// <summary>
    /// 一条工具行：正文是超过 64 000 字符的 JSON，走 CapToolBody 截断后再判 JSON。
    /// 断言截断不再把详情打回原始文本。
    /// </summary>
    internal string ProbeSeedJsonToolRow()
    {
        if (_activeSession is not { } runtime) return "no-active";
        var builder = new StringBuilder("{");
        for (var i = 0; i < 6000; i++)
        {
            if (i > 0) builder.Append(',');
            builder.Append("\"key").Append(i).Append("\":").Append(i);
        }
        builder.Append('}');
        var big = builder.ToString();
        var capped = CapToolBody(big);
        var row = new ToolRow("probe-json-" + Guid.NewGuid().ToString("N")[..8],
            "status", "read", "MCP 状态（截断样本）");
        row.Status = "completed";
        row.FoldMode = FoldMode.Expanded;
        var section = new ToolSection("输出", "output", capped);
        row.Sections.Add(section);
        row.RefreshPreview();
        runtime.Rows.Add(row);
        return $"bodyLen={big.Length} cappedLen={capped.Length} " +
               $"sectionJson={section.IsJson} showRaw={section.ShowRawBody}";
    }
}
#endif
