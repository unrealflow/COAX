using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using Coax.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

/// <summary>diff 行内评论的生命周期：草稿 → 已发送；刷新后锚点消失则标 Stale，等用户处理。</summary>
public enum DiffAnnotationState
{
    Draft,
    Stale,
    Sent,
}

/// <summary>
/// F2：一条 diff 行内评论（plan F2）。锚定「文件 + 行区间 + 区间首行文本」：
/// diff 刷新后按文本就近重定位，避免行号漂移把评论落到别的行上。
/// </summary>
public sealed partial class DiffAnnotation : ObservableObject
{
    public DiffAnnotation(string path, string relativePath, int startLine, int endLine, string anchoredText)
    {
        Path = path;
        RelativePath = relativePath;
        StartLine = startLine;
        EndLine = endLine;
        AnchoredText = anchoredText;
    }

    /// <summary>绝对路径：重定位按它匹配同一份变更。</summary>
    public string Path { get; }

    /// <summary>批量消息里展示的仓库相对路径（正斜杠）。</summary>
    public string RelativePath { get; }

    public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>1 起算的 diff 显示行号（含 gap 行）。</summary>
    public int StartLine { get; private set; }

    public int EndLine { get; private set; }

    /// <summary>区间首行的 diff 文本；刷新后用来把行号挪回同一段改动。</summary>
    public string AnchoredText { get; }

    [ObservableProperty]
    private string _body = "";

    [ObservableProperty]
    private DiffAnnotationState _state;

    public bool HasBody => !string.IsNullOrWhiteSpace(Body);

    public string RangeText => StartLine == EndLine ? $"Line {StartLine}" : $"Lines {StartLine}–{EndLine}";

    public string PromptLine => $"- {RangeText}：{(HasBody ? Body.Trim() : "请检查这里的改动")}";

    /// <summary>插入 / 删除行后按锚定文本就近重定位；找不到则标 Stale（不落到错误行上）。</summary>
    internal bool Reanchor(IReadOnlyList<DiffLine> lines)
    {
        if (State == DiffAnnotationState.Sent) return true;
        if (lines.Count == 0)
        {
            State = DiffAnnotationState.Stale;
            return false;
        }
        var span = Math.Max(1, EndLine - StartLine + 1);
        var best = -1;
        var bestDistance = int.MaxValue;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].IsGap) continue;
            if (!string.Equals(lines[i].Text, AnchoredText, StringComparison.Ordinal)) continue;
            var distance = Math.Abs(i + 1 - StartLine);
            if (distance >= bestDistance) continue;
            best = i;
            bestDistance = distance;
        }
        if (best < 0)
        {
            State = DiffAnnotationState.Stale;
            return false;
        }
        StartLine = best + 1;
        EndLine = Math.Min(lines.Count, best + span);
        State = DiffAnnotationState.Draft;
        return true;
    }
}

/// <summary>
/// F2：行内评论队列。跨文件条目在一次发送里按路径分组；同一个文件同一区间复用一条（改了正文就更新）。
/// </summary>
public sealed class DiffAnnotationStore
{
    public ObservableCollection<DiffAnnotation> Items { get; } = [];

    public int Count => Items.Count;

    public DiffAnnotation Add(string path, string relativePath, int startLine, int endLine,
        string anchoredText, string? body = null)
    {
        foreach (var existing in Items)
        {
            if (!string.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase)) continue;
            if (existing.StartLine != startLine || existing.EndLine != endLine) continue;
            if (body is not null) existing.Body = body;
            existing.State = DiffAnnotationState.Draft;
            return existing;
        }
        var created = new DiffAnnotation(path, relativePath, startLine, endLine, anchoredText);
        if (body is not null) created.Body = body;
        Items.Add(created);
        return created;
    }

    public bool Remove(DiffAnnotation annotation) => Items.Remove(annotation);

    public void Clear() => Items.Clear();

    public void MarkSent()
    {
        foreach (var annotation in Items) annotation.State = DiffAnnotationState.Sent;
    }

    /// <summary>刷新后按文件重定位该文件下所有评论；其它文件的评论不动。</summary>
    public void Reanchor(string path, IReadOnlyList<DiffLine> lines)
    {
        foreach (var annotation in Items)
        {
            if (string.Equals(annotation.Path, path, StringComparison.OrdinalIgnoreCase))
                annotation.Reanchor(lines);
        }
    }

    /// <summary>批量发送的正文：涉及几个文件、每文件按行号列出评论。</summary>
    public string BuildPrompt()
    {
        if (Items.Count == 0) return "";
        var sb = new StringBuilder();
        var files = Items.Select(a => a.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        sb.Append("请处理以下 diff 行内评论（涉及 ").Append(files).AppendLine(" 个文件）：");
        foreach (var group in Items.GroupBy(a => a.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine();
            sb.AppendLine("@" + group.Key);
            foreach (var annotation in group.OrderBy(a => a.StartLine)) sb.AppendLine(annotation.PromptLine);
        }
        return sb.ToString().TrimEnd();
    }
}
