using System.Collections.Generic;
using System.Threading.Tasks;

namespace Coax.Desktop.Services.Ui;

/// <summary>测试用剪贴板：保留最后一次写入，读回同一份文本。</summary>
public sealed class InMemoryClipboardService : IClipboardService
{
    public string? Text { get; private set; }

    public List<string> Writes { get; } = [];

    public Task SetTextAsync(string text)
    {
        Text = text;
        Writes.Add(text);
        return Task.CompletedTask;
    }

    public Task<bool> TrySetTextAsync(string text)
    {
        SetTextAsync(text);
        return Task.FromResult(true);
    }

    public Task<string?> GetTextAsync() => Task.FromResult(Text);
}
