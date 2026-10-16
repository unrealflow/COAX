using CommunityToolkit.Mvvm.ComponentModel;

namespace Coax.Desktop.ViewModels;

public enum TranscriptItemKind
{
    System,
    User,
    Assistant,
    Thought,
    Tool,
    FileWrite,
    Error,
    Log,
}

public partial class TranscriptItemViewModel : ObservableObject
{
    public TranscriptItemViewModel(TranscriptItemKind kind, string text)
    {
        Kind = kind;
        _text = text;
    }

    public TranscriptItemKind Kind { get; }

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    private string? _toolName;

    [ObservableProperty]
    private string? _status;

    /// <summary>行首标签（原生渲染不需要 CSS，直接给文本）。</summary>
    public string Badge => Kind switch
    {
        TranscriptItemKind.User => "你",
        TranscriptItemKind.Assistant => "Grok",
        TranscriptItemKind.Thought => "思考",
        TranscriptItemKind.Tool => "工具",
        TranscriptItemKind.FileWrite => "写盘",
        TranscriptItemKind.Error => "错误",
        TranscriptItemKind.Log => "事件",
        _ => "系统",
    };

    public bool IsTool => Kind == TranscriptItemKind.Tool;

    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);

    partial void OnStatusChanged(string? value) => OnPropertyChanged(nameof(HasStatus));
}
