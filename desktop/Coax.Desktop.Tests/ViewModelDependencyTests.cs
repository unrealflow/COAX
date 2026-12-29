using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// Phase 6 收口：ViewModels 层不出现 UI 框架类型（Avalonia / Dispatcher / MessageBox / TopLevel）。
/// 领域命名（ContextWindow / RowWindow / IClipboardService / HtmlClipboard）不在判据内。
/// </summary>
public sealed class ViewModelDependencyTests
{
    private static readonly string[] Forbidden = ["Avalonia.", "Dispatcher.", "MessageBox", "TopLevel"];

    [Fact]
    public void ViewModelsReferenceNoUiFrameworkTypes()
    {
        var dir = Path.Combine(FindRepoRoot(), "desktop", "Coax.Desktop", "ViewModels");
        Assert.True(Directory.Exists(dir), $"missing {dir}");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                foreach (var token in Forbidden)
                    if (lines[i].Contains(token, StringComparison.Ordinal))
                        offenders.Add($"{Path.GetRelativePath(dir, file)}:{i + 1}: {token} :: {lines[i].Trim()}");
        }
        Assert.Empty(offenders);
    }

    [Fact]
    public void ClipboardAndWindowTokensAreDomainOrServiceAbstractions()
    {
        var dir = Path.Combine(FindRepoRoot(), "desktop", "Coax.Desktop", "ViewModels");
        // 允许的标识符：服务抽象、HTML 转义器、窗口 id / 会话窗口等领域词。
        string[] allowed =
        [
            "IClipboardService", "ClipboardWrite", "HtmlClipboard", "RequestClipboardText", "_clipboard",
            // VM → View 的复制请求事件：名字里没有框架类型，视图侧再落到 IClipboardService / 剪贴板 API。
            "ClipboardTextRequested",
            "UiDefaults.CopyPaste", "UiDefaults.Shell", "ContextBudget.ResolveWindow", "ProbeWindowState",
            "WindowId", "WindowStart", "WindowPinned", "WindowKeep", "WindowTokens", "ContextWindow",
            "RowWindow", "DisplayWindow", "AttachWindow", "DetachWindow", "MainWindowViewModel",
            "TailWindow",
            "WindowService", "WindowRequested", "WindowChanged", "ReportWindow",
            "IsWindowActive", "RaiseAttentionWindowHint", "RegisterWindowPanels", "WindowPanels",
            // 上下文用量分母（token 窗口），不是 UI 窗口：ContextBudget.ModelWindow /
            // ComposerViewModel._contextWindow / ContextWindowTokens。
            "ContextWindow", "ModelWindow",
        ];
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            foreach (var raw in File.ReadAllLines(file))
            {
                var line = raw.Trim();
                if (line.StartsWith("//", StringComparison.Ordinal)) continue;
                foreach (var token in new[] { "Clipboard", "Window" })
                {
                    var at = line.IndexOf(token, StringComparison.Ordinal);
                    while (at >= 0)
                    {
                        var word = ReadIdentifier(line, at);
                        if (word.Length > 0 && !allowed.Any(a => word.Contains(a, StringComparison.Ordinal)))
                            offenders.Add($"{Path.GetFileName(file)}: {word} :: {line}");
                        at = line.IndexOf(token, at + token.Length, StringComparison.Ordinal);
                    }
                }
            }
        }
        Assert.Empty(offenders);
    }

    private static string ReadIdentifier(string line, int index)
    {
        var start = index;
        while (start > 0 && (char.IsLetterOrDigit(line[start - 1]) || line[start - 1] is '_' or '.')) start--;
        var end = index;
        while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] is '_' or '.')) end++;
        return line[start..end];
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("repo root not found from " + AppContext.BaseDirectory);
    }
}
