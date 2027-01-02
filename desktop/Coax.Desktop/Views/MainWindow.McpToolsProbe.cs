#if COAX_PROBE
using Avalonia;
using Avalonia.Threading;
using Coax.Acp;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// COAX 注入 MCP 工具条目取证（<c>COAX_PROBE_MCP_TOOLS=1</c>）：
/// MockAgent 的 <c>[mock-mcp]</c> 回合按真实 use_tool / MCP rawOutput 帧回放后，
/// 截折叠总览与各代表性工具的展开态，并写出标题 / 段 / 截断状态报告。
/// </summary>
public partial class MainWindow
{
    private const string McpToolsProbeFile = "95-mcp-tools.probe.txt";
    private readonly List<string> _mcpScrollTrace = [];

    private static readonly (string Key, string CallId)[] McpProbeTargets =
    [
        ("master-list", "call_mcp_master_list"),
        ("master-send", "call_mcp_master_send"),
        ("master-error", "call_mcp_master_send_err"),
        ("master-wait", "call_mcp_master_wait"),
        ("todo-list", "call_mcp_todo_list"),
        ("todo-error", "call_mcp_todo_err"),
        ("context", "call_mcp_context"),
        ("tools-search", "call_mcp_tools_search"),
        ("tools-empty", "call_mcp_tools_memory_empty"),
        ("workers-pool", "call_mcp_workers_send"),
        ("normal-edit", "call_mcp_plain_edit"),
    ];

    private async Task RunMcpToolsProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        var rawOutputToggleOk = false;
        var rawInputToggleOk = false;
        try
        {
            var vm = _vm;
            for (var wait = 0; vm is null && wait < 100; wait++)
            {
                await Task.Delay(100);
                await Dispatcher.UIThread.InvokeAsync(() => vm = _vm);
            }
            if (vm is null)
            {
                lines.Add("[MCP0].assert.vm fail vm=<null>");
                return;
            }

            var deadline = DateTime.UtcNow.AddSeconds(20);
            var ready = false;
            while (DateTime.UtcNow < deadline)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var all = McpProbeRows(vm).ToList();
                    ready = all.Count >= 12 && !vm.IsBusy
                            && all.All(r => r.IsCompleted || r.IsFailed);
                });
                if (ready) break;
                await Task.Delay(200);
            }

            var rows = new List<ToolRow>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                rows = McpProbeRows(vm).OrderBy(r => r.Seq).ToList();
                lines.Add($"[MCP0] ready={ready} busy={vm.IsBusy} rows={rows.Count}");
                foreach (var row in rows)
                {
                    var sections = string.Join(", ",
                        row.Sections.Select(s => $"{s.Label}/{s.Kind}:len={s.BodyLength}:json={s.IsJson}"));
                    lines.Add($"[MCP-ROW] id={row.CallId} name={row.Name} verb={row.Verb} " +
                              $"title='{OneLine(row.Title)}' status={row.Status} " +
                              $"preview={row.PreviewText.Length} more={row.HasMoreOutput} sections=[{sections}]");
                }
            });

            // 展开态截图用更宽的会话列与更高的窗口，完整容纳标题、参数与结果树。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Width = 1320;
                Height = 980;
                vm.DetailsOpen = false;
                foreach (var row in rows) row.SetFoldMode(FoldMode.Collapsed);
                vm.ReportAtBottom(false);
                if (_scroll is not null) _scroll.Offset = new Vector(0, 0);
            });
            await Task.Delay(500);
            await Dispatcher.UIThread.InvokeAsync(ApplyLayoutColumns);
            await Task.Delay(300);
            var first = rows.FirstOrDefault(r => r.CallId == "call_mcp_master_list") ?? rows.FirstOrDefault();
            if (first is not null) await McpRealizeAndScrollAsync(first);
            await ShotAsync(dir, "mcp-collapsed");
            await DumpTreeAsync(dir, "mcp-collapsed");
            await DumpStylesAsync(dir, "mcp-collapsed");
            await DumpTokenColorsAsync(dir, "mcp-collapsed");

            foreach (var (key, callId) in McpProbeTargets)
            {
                var row = rows.FirstOrDefault(r => r.CallId == callId);
                if (row is null)
                {
                    lines.Add($"[MCP-EXPAND:{key}] missing id={callId}");
                    continue;
                }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    vm.ReportAtBottom(false);
                    row.SetFoldMode(FoldMode.Expanded);
                });
                await Task.Delay(350);
                await McpRealizeAndScrollAsync(row);
                await Task.Delay(200);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var presenter = FindPresenter(this, row) is not null;
                    var sections = string.Join(", ",
                        row.Sections.Select(s => $"{s.Label}/{s.Kind}:len={s.BodyLength}:json={s.IsJson}"));
                    lines.Add($"[MCP-EXPAND:{key}] fold={row.FoldMode} realized={presenter} " +
                              $"title='{OneLine(row.Title)}' sections=[{sections}]");
                });
                await ShotAsync(dir, $"mcp-expanded-{key}");
                await DumpTreeAsync(dir, $"mcp-expanded-{key}");
                if (key is "master-list" or "todo-list" or "normal-edit")
                    await DumpStylesAsync(dir, $"mcp-expanded-{key}");
                if (key == "master-list")
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var section = row.FindSection("output");
                        if (section is not { HasRawBody: true }) return;
                        section.ToggleRawCommand.Execute(null);
                        rawOutputToggleOk = section.ShowRaw && section.ShowRawBody && !section.ShowJsonTree
                                           && section.Body.Contains("\"type\":\"MCP\"", StringComparison.Ordinal)
                                           && section.Body.Contains("\"OkayOutput\"", StringComparison.Ordinal);
                        lines.Add($"[MCP-RAW-OUTPUT] showRaw={section.ShowRaw} showRawBody={section.ShowRawBody} " +
                                  $"showJsonTree={section.ShowJsonTree} hasRaw={section.HasRawBody} bodyLen={section.BodyLength}");
                    });
                    await Task.Delay(250);
                    await McpRealizeAndScrollAsync(row);
                    await ShotAsync(dir, "mcp-expanded-master-list-raw");
                    await DumpTreeAsync(dir, "mcp-expanded-master-list-raw");
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var section = row.FindSection("output");
                        if (section is null) return;
                        if (section.ShowRaw) section.ToggleRawCommand.Execute(null);
                        rawOutputToggleOk &= !section.ShowRaw && section.IsJson && section.ShowJsonTree && !section.ShowRawBody
                                             && section.Body.Contains("\"workers\"", StringComparison.Ordinal)
                                             && !section.Body.Contains("\"OkayOutput\"", StringComparison.Ordinal);
                    });
                }
                if (key == "master-send")
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var section = row.FindSection("input");
                        if (section is not { HasRawBody: true }) return;
                        section.ToggleRawCommand.Execute(null);
                        rawInputToggleOk = section.ShowRaw && section.ShowRawBody && !section.ShowJsonTree
                                           && section.Body.Contains("\"tool_input\"", StringComparison.Ordinal)
                                           && section.Body.Contains("\"tool_name\"", StringComparison.Ordinal);
                        lines.Add($"[MCP-RAW-INPUT] showRaw={section.ShowRaw} showRawBody={section.ShowRawBody} " +
                                  $"showJsonTree={section.ShowJsonTree} hasRaw={section.HasRawBody} bodyLen={section.BodyLength}");
                        if (section.ShowRaw) section.ToggleRawCommand.Execute(null);
                        rawInputToggleOk &= !section.ShowRaw && section.IsJson && section.ShowJsonTree && !section.ShowRawBody
                                            && !section.Body.Contains("\"tool_input\"", StringComparison.Ordinal);
                    });
                }
                await Dispatcher.UIThread.InvokeAsync(() => row.SetFoldMode(FoldMode.Collapsed));
                await Task.Delay(120);
            }

            if (first is not null) await McpRealizeAndScrollAsync(first);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var byId = rows.ToDictionary(r => r.CallId, StringComparer.Ordinal);
                string? SectionBody(string id, string kind) =>
                    byId.TryGetValue(id, out var r) ? r.FindSection(kind)?.Body : null;
                string? SectionLabel(string id, string kind) =>
                    byId.TryGetValue(id, out var r) ? r.FindSection(kind)?.Label : null;

                var allPresent = McpProbeTargets.All(t => byId.ContainsKey(t.CallId));
                lines.Add($"[MCP1].assert.rows {(allPresent ? "pass" : "fail")} count={byId.Count}");

                var masterTitle = byId.TryGetValue("call_mcp_master_list", out var ml) ? ml.Title : "";
                lines.Add($"[MCP2].assert.master-title " +
                          $"{(masterTitle == "Master · List workers · 2 workers" ? "pass" : "fail")} " +
                          $"title='{OneLine(masterTitle)}'");

                var masterErrorTitle = byId.TryGetValue("call_mcp_master_send_err", out var me) ? me.Title : "";
                lines.Add($"[MCP3].assert.master-error-title " +
                          $"{(masterErrorTitle.Contains("WORKER_NOT_FOUND", StringComparison.Ordinal) ? "pass" : "fail")} " +
                          $"title='{OneLine(masterErrorTitle)}'");

                var todoTitle = byId.TryGetValue("call_mcp_todo_list", out var tl) ? tl.Title : "";
                lines.Add($"[MCP4].assert.todo-title " +
                          $"{(todoTitle.Contains("2 items", StringComparison.Ordinal) && todoTitle.Contains("1 pending", StringComparison.Ordinal) ? "pass" : "fail")} " +
                          $"title='{OneLine(todoTitle)}'");

                var contextTitle = byId.TryGetValue("call_mcp_context", out var ctx) ? ctx.Title : "";
                lines.Add($"[MCP5].assert.context-title " +
                          $"{(contextTitle.StartsWith("Context · Host context", StringComparison.Ordinal) ? "pass" : "fail")} " +
                          $"title='{OneLine(contextTitle)}'");

                var toolsTitle = byId.TryGetValue("call_mcp_tools_search", out var ts) ? ts.Title : "";
                lines.Add($"[MCP6].assert.tools-title " +
                          $"{(toolsTitle.Contains("2 results", StringComparison.Ordinal) ? "pass" : "fail")} " +
                          $"title='{OneLine(toolsTitle)}'");

                var inputLabel = SectionLabel("call_mcp_master_send", "input");
                var inputBody = SectionBody("call_mcp_master_send", "input") ?? "";
                lines.Add($"[MCP7].assert.input-unwrapped " +
                          $"{(inputLabel == "Arguments" && !inputBody.Contains("\"tool_input\"", StringComparison.Ordinal) && inputBody.Contains("\"worker\"", StringComparison.Ordinal) ? "pass" : "fail")} " +
                          $"label='{inputLabel}' bodyLen={inputBody.Length}");

                var resultLabel = SectionLabel("call_mcp_master_list", "output");
                var resultBody = SectionBody("call_mcp_master_list", "output") ?? "";
                lines.Add($"[MCP8].assert.result-unwrapped " +
                          $"{(resultLabel == "Result" && resultBody.TrimStart().StartsWith("{", StringComparison.Ordinal) && !resultBody.Contains("\"OkayOutput\"", StringComparison.Ordinal) && resultBody.Contains("\"workers\"", StringComparison.Ordinal) ? "pass" : "fail")} " +
                          $"label='{resultLabel}' bodyLen={resultBody.Length}");

                var errorLabel = SectionLabel("call_mcp_master_send_err", "output");
                lines.Add($"[MCP9].assert.error-label " +
                          $"{(errorLabel == "Error" ? "pass" : "fail")} label='{errorLabel}'");

                var longRow = byId.TryGetValue("call_mcp_tools_view_image", out var vi) ? vi : null;
                var longBody = longRow?.FindSection("output")?.Body ?? "";
                var longOk = longRow is not null && longRow.HasMoreOutput
                             && longBody.Contains(ToolRow.InlineTruncationNote, StringComparison.Ordinal);
                lines.Add($"[MCP10].assert.long-output {(longOk ? "pass" : "fail")} " +
                          $"more={longRow?.HasMoreOutput} bodyLen={longBody.Length}");

                var editTitle = byId.TryGetValue("call_mcp_plain_edit", out var edit) ? edit.Title : "";
                var editDiff = SectionLabel("call_mcp_plain_edit", "diff");
                lines.Add($"[MCP11].assert.normal-edit " +
                          $"{(editTitle == "Write `mock-mcp-notes.md`" && editDiff == "Changes" ? "pass" : "fail")} " +
                          $"title='{OneLine(editTitle)}' diffLabel='{editDiff}'");

                lines.Add($"[MCP12].assert.raw-toggle {(rawOutputToggleOk ? "pass" : "fail")} raw={rawOutputToggleOk}");
                lines.Add($"[MCP13].assert.raw-input-toggle {(rawInputToggleOk ? "pass" : "fail")} raw={rawInputToggleOk}");

                var emptyTitle = byId.TryGetValue("call_mcp_tools_memory_empty", out var empty) ? empty.Title : "";
                lines.Add($"[MCP14].assert.empty-result " +
                          $"{(emptyTitle.Contains("0 matches", StringComparison.Ordinal) && !emptyTitle.Contains("matchs", StringComparison.Ordinal) ? "pass" : "fail")} " +
                          $"title='{OneLine(emptyTitle)}'");
            });
        }
        catch (Exception ex)
        {
            lines.Add($"[MCPX].assert.probe fail {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lines.AddRange(_mcpScrollTrace.Select(t => "[MCP-SCROLL] " + t));
            _mcpScrollTrace.Clear();
            WriteProbe(dir, McpToolsProbeFile, lines);
        }
    }

    private static IEnumerable<ToolRow> McpProbeRows(MainWindowViewModel vm)
    {
        foreach (var row in vm.DisplayRows)
        {
            switch (row)
            {
                case ToolRow tool:
                    yield return tool;
                    break;
                case ToolBatchRow batch:
                    foreach (var item in batch.Items) yield return item;
                    break;
            }
        }
    }

    private async Task McpRealizeAndScrollAsync(TranscriptRow row)
    {
        var scroll = _scroll;
        if (scroll is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _vm?.ReportAtBottom(false);
            // 真实点击展开会结束跟随；探针直接改 FoldMode 绕过点击，这里补上同一状态切换，
            // 否则 following 的追帧定时器会把取证偏移写回底部。
            Controls.TranscriptAutoScroll.DetachFollow(scroll);
            scroll.Offset = new Vector(0, 0);
        });
        await Task.Delay(160);
        for (var step = 0; step < 60; step++)
        {
            var found = await Dispatcher.UIThread.InvokeAsync(() => FindPresenter(this, row) is not null);
            if (found) break;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _vm?.ReportAtBottom(false);
                Controls.TranscriptAutoScroll.DetachFollow(scroll);
                var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                scroll.Offset = new Vector(0, Math.Min(max, scroll.Offset.Y + 160));
            });
            await Task.Delay(100);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _vm?.ReportAtBottom(false);
            Controls.TranscriptAutoScroll.DetachFollow(scroll);
            ScrollRowIntoView(row);
        });
        await Task.Delay(160);
        // 展开行可能高于视口：把行顶（图标 + 标题）对齐到视口上沿。虚拟化行高重估会在展开后
        // 再次改动偏移，所以循环对齐直到位置稳定，确保标题、入参与结果的开头都在画面里。
        var rowTag = row is ToolRow tool ? tool.CallId : row.Seq.ToString();
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var stable = false;
            var note = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _vm?.ReportAtBottom(false);
                Controls.TranscriptAutoScroll.DetachFollow(scroll);
                var behavior = Controls.TranscriptAutoScroll.Of(scroll);
                var mode = behavior is null ? "none" : behavior.IsFollowing ? "following" : behavior.IsBrowsing ? "browsing" : "hydrating";
                if (FindPresenter(this, row) is not { } presenter) return $"no-presenter off={scroll.Offset.Y:0} mode={mode}";
                if (presenter.TranslatePoint(new Point(0, 0), scroll) is not { } pos)
                    return $"no-pos off={scroll.Offset.Y:0} mode={mode}";
                // 视口顶部有约 30px 高的 StickyPrompt 粘性条，行顶停在它下方，标题才不被盖住。
                var d = pos.Y - 44;
                var before = scroll.Offset.Y;
                var hostY = presenter.Bounds.Y;
                var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                if (Math.Abs(d) <= 1 || max <= 0) stable = true;
                else scroll.Offset = new Vector(0, Math.Clamp(scroll.Offset.Y + d, 0, max));
                return $"off={before:0} posY={pos.Y:0} hostY={hostY:0} d={d:0} " +
                       $"ext={scroll.Extent.Height:0} vp={scroll.Viewport.Height:0} mode={mode}";
            });
            _mcpScrollTrace.Add($"tag={rowTag} try={attempt} {note}");
            if (stable || note.StartsWith("no-", StringComparison.Ordinal)) break;
            await Task.Delay(160);
        }
        await Dispatcher.UIThread.InvokeAsync(() => _mcpScrollTrace.Add($"tag={rowTag} final off={scroll.Offset.Y:0}"));
        await Task.Delay(140);
    }

    private static string OneLine(string text)
    {
        var flat = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return flat.Length <= 140 ? flat : flat[..140] + "…";
    }
}
#endif
