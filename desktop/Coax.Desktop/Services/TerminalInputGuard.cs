using System.Text;

namespace Coax.Desktop.Services;

/// <summary>
/// 终端输入兜底门禁：命令字节进入 PTY 之前先按文本判定，命中就丢弃该段输入并回写一行错误，
/// 命令不会送到 shell。与 <see cref="TerminalGuardScript"/> 的 AST 门禁互补——这里拦“删除命令的整值
/// 受保护操作数”（<c>~</c>、<c>$HOME</c>、<c>$PSHOME</c>、<c>$env:USERPROFILE</c>、<c>C:\Users</c>、盘符根）
/// 与“给只读自动变量赋值”，子目录放行；更细的操作数语义在 shell 里由 AST 完成。
/// <para>
/// 按<b>每次写入的整段文本</b>判定：粘贴的多行脚本通常一次写入，能整体看到；逐键输入按当前行累积，
/// 回车前判定。ANSI 序列（含括号粘贴标记、鼠标上报）先剔除，避免污染行缓冲。
/// </para>
/// </summary>
internal sealed class TerminalInputGuard
{
    /// <summary>行缓冲上限：超过后只保留尾部，避免超长粘贴把内存拉高。</summary>
    private const int PendingLimit = 64 * 1024;
    private const int PendingKeep = 32 * 1024;

    private readonly Action<string> _blocked;
    private readonly Action<string>? _log;
    private readonly Decoder _decoder = new UTF8Encoding(false, false).GetDecoder();
    private readonly StringBuilder _pending = new();
    private readonly object _gate = new();
    private bool _lineOpen;

    /// <param name="blocked">把错误命令写回 PTY（绕过本门禁）。</param>
    /// <param name="log">诊断日志（可选）。</param>
    public TerminalInputGuard(Action<string> blocked, Action<string>? log = null)
    {
        _blocked = blocked;
        _log = log;
    }

    /// <summary>判定并决定是否放行一段输入。<c>false</c> 表示已拦截，调用方不得再写入。</summary>
    public bool TryAccept(ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            var decoded = Decode(bytes);
            if (decoded.Length == 0) return true;
            var text = StripControlSequences(decoded);
            if (text.Length == 0) return true;

            var candidate = _pending.Length == 0 ? text : _pending.ToString() + text;
            if (DestructiveCommandPolicy.TryFindViolation(candidate, hostRules: false, out var reason))
            {
                var lineOpen = _lineOpen;
                _pending.Clear();
                _lineOpen = false;
                _log?.Invoke("[terminal] 已拦截：" + reason);
                _blocked(BuildBlock(reason, lineOpen));
                return false;
            }

            Track(text);
            return true;
        }
    }

    /// <summary>拦截时回写的 PowerShell 错误命令（只有 PowerShell 会话才创建本门禁）。</summary>
    private static string BuildBlock(string reason, bool lineOpen)
    {
        var message = ("COAX 终端拦截：" + reason + "。命令未执行。").Replace("'", "''");
        // 行里已有未提交的输入时先 Ctrl+C 丢弃，避免错误命令拼在被拒绝的命令后面。
        return (lineOpen ? "\u0003" : "") + "Write-Host '" + message + "' -ForegroundColor Red\r";
    }

    private string Decode(ReadOnlySpan<byte> bytes)
    {
        var count = _decoder.GetCharCount(bytes, flush: false);
        if (count == 0) return "";
        var chars = new char[count];
        var written = _decoder.GetChars(bytes, chars, flush: false);
        return written == count ? new string(chars) : new string(chars, 0, written);
    }

    /// <summary>剔除 ESC 序列（CSI / OSC / DCS / APC），保留普通文本与控制字符。</summary>
    internal static string StripControlSequences(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '\u001b')
            {
                sb.Append(c);
                continue;
            }
            if (i + 1 >= text.Length) break;
            var next = text[++i];
            if (next == '[')
            {
                while (i + 1 < text.Length)
                {
                    var b = text[++i];
                    if (b is >= '\u0040' and <= '\u007e') break;
                }
            }
            else if (next is ']' or 'P' or '^' or '_')
            {
                while (i + 1 < text.Length)
                {
                    var b = text[++i];
                    if (b == '\u0007') break;
                    if (b == '\u001b' && i + 1 < text.Length && text[i + 1] == '\\')
                    {
                        i++;
                        break;
                    }
                }
            }
            // 其余 ESC + 单字符（Alt 组合键）直接丢弃。
        }
        return sb.ToString();
    }

    /// <summary>维护当前行缓冲：回车清空，退格 / Ctrl+U / Ctrl+C 按 PSReadLine 语义处理。</summary>
    private void Track(string text)
    {
        foreach (var c in text)
        {
            if (c is '\r' or '\n')
            {
                _pending.Clear();
                _lineOpen = false;
                continue;
            }
            if (c is '\u007f' or '\b')
            {
                if (_pending.Length > 0) _pending.Length--;
                _lineOpen = _pending.Length > 0;
                continue;
            }
            if (c is '\u0003' or '\u0015')
            {
                _pending.Clear();
                _lineOpen = false;
                continue;
            }
            if (c == '\u0017')
            {
                TrimLastWord();
                _lineOpen = _pending.Length > 0;
                continue;
            }
            if (c < ' ') continue;
            _pending.Append(c);
            _lineOpen = true;
        }
        if (_pending.Length > PendingLimit) _pending.Remove(0, _pending.Length - PendingKeep);
    }

    private void TrimLastWord()
    {
        var end = _pending.Length;
        while (end > 0 && char.IsWhiteSpace(_pending[end - 1])) end--;
        while (end > 0 && !char.IsWhiteSpace(_pending[end - 1])) end--;
        _pending.Remove(end, _pending.Length - end);
    }
}
