using Avalonia;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Controls;

/// <summary>会话流里的一个文本目标：<see cref="MarkdownView"/> 或仍为 SelectableTextBlock 的折叠提示 / 纯文本续段 / raw markdown。</summary>
public interface ITranscriptTextTarget
{
    /// <summary>目标内可参与选区的块数（可视顺序）。</summary>
    int BlockCount { get; }

    /// <summary>宿主坐标命中：点落在目标内返回块 + 字符；落在目标外时按纵向距离取最近的块。</summary>
    bool TryHit(Point hostPoint, out TextTargetHit hit);

    /// <summary>同一目标内的首尾位置落选区（越界由目标自己夹取）。</summary>
    void ApplySelection(TextTargetHit anchor, TextTargetHit focus);

    void ClearSelection();

    void SelectAll();

    string GetSelectedText();

    /// <summary>块正文（按排版字符计；公式占一个位置符）。</summary>
    string GetBlockText(int blockIndex);

    int GetBlockLength(int blockIndex);

    /// <summary>块在宿主坐标里的矩形（自动滚动 / 探针）。</summary>
    Rect? GetBlockRect(int blockIndex);
}

/// <summary>
/// 可选的稳定身份来源：目标直接给出所属会话流行。拖选锚点被虚拟化回收后，
/// 协调器按「行 / 块 / 字符」重建锚点，不依赖旧的块下标。
/// </summary>
internal interface ITranscriptRowOwner
{
    TranscriptRow? Row { get; }
}

/// <summary>宿主坐标里的一次文本命中：目标 + 块号 + 块内字符偏移。</summary>
public readonly record struct TextTargetHit(ITranscriptTextTarget Target, int BlockIndex, int CharIndex);
