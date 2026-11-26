using System;
using Avalonia.Controls;
using Avalonia.Input;

namespace Coax.Desktop.Controls;

/// <summary>
/// 终端键盘落点：只承担焦点与 IME / TextInput 载体，不在本地保留文本。
/// 输入必须在本类型的 override 里接管 —— Avalonia 12 的 TextBox 会在自己的类处理阶段
/// 把 TextInput 与编辑键标成 handled，XAML 上注册的实例处理器（TextInput= / KeyDown=）
/// 随后会被跳过，按键就永远到不了 PTY。
/// </summary>
public sealed class TerminalKeySink : TextBox
{
    private bool _clearing;

    public TerminalKeySink()
    {
        // IME 提交可能直接写 Text（不走 TextInput）：转发后立刻清空，避免本地累积。
        TextChanged += OnTextChanged;
    }

    /// <summary>输入文本（含 IME 提交）。</summary>
    public event Action<string>? RawText;

    /// <summary>按键；返回 true 表示已转成终端序列，不再交给 TextBox 的本地编辑。</summary>
    public event Func<KeyEventArgs, bool>? RawKey;

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;
        e.Handled = true;
        RawText?.Invoke(e.Text);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (RawKey is { } handler && handler(e))
        {
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_clearing) return;
        var text = Text;
        if (string.IsNullOrEmpty(text)) return;
        _clearing = true;
        try { Text = ""; }
        finally { _clearing = false; }
        RawText?.Invoke(text);
    }
}
