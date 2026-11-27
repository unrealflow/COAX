namespace Coax.Desktop.Services;

/// <summary>
/// composer 的「按 ↑/↓ 切换历史回合输入」。语义逐条对齐 ChatACP
/// <c>webview-ui/src/chat/components/Composer.tsx</c> 的 <c>historyRef</c> / <c>historyIndexRef</c> / <c>savedDraftRef</c>
/// （发送处 <c>Composer.tsx:122-140</c>，按键处 <c>Composer.tsx:278-312</c>）：
/// <list type="bullet">
/// <item>发送时把 <c>draft.trim()</c> 入栈：空白不入栈；只有与「最近一条」相同才去重，非连续重复保留。</item>
/// <item>↑ 首次进入历史时暂存「完整未 trim 草稿」（含首尾空格），索引先置为条数再上移一条；到最早一条停住，不环绕、不改文本。</item>
/// <item>↓ 只在浏览态生效；逐条向新，越过最新一条时恢复暂存草稿并退出浏览。</item>
/// <item>↑ 后光标应在文本起点，↓ 后应在末尾；这一步由调用方拿 <see cref="TryMoveUp(string?, out string?)"/> 的结果决定，
///       本类不碰文本框。</item>
/// </list>
/// 「是否消费按键」与「是否替换文本」是两件事：ChatACP 在「有历史且光标在绝对起点」时一律
/// <c>preventDefault()</c>，包括停在最早一条、文本其实没变的那些 ↑。因此提供带 <c>handled</c> 的
/// <see cref="TryMoveUp(string?, out string?)"/> / <see cref="TryMoveDown(out string?)"/>；
/// <see cref="MoveUp"/> / <see cref="MoveDown"/> 是「文本有没有变」的旧视图，只保留给既有调用方。
/// 容量：ChatACP 的 <c>historyRef</c> 是无上限数组，这里的 <see cref="Capacity"/> 因此默认
/// <see cref="int.MaxValue"/>（不裁剪）；只有宿主想限制常驻内存时才显式调小。
/// </summary>
public sealed class InputHistory
{
    /// <summary>默认容量：不裁剪，对齐 ChatACP 的无上限历史数组。</summary>
    public const int DefaultCapacity = int.MaxValue;

    private readonly List<string> _entries = [];
    private int _capacity;
    private int _index = -1;
    private string _savedDraft = "";

    public InputHistory(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(1, capacity);
    }

    /// <summary>历史条数上限；调小时从最旧一条开始裁剪。浏览中的索引会随之左移。</summary>
    public int Capacity
    {
        get => _capacity;
        set
        {
            var next = Math.Max(1, value);
            if (next == _capacity) return;
            _capacity = next;
            TrimToCapacity();
        }
    }

    /// <summary>-1 = 未在浏览历史。</summary>
    public bool IsBrowsing => _index >= 0;

    public int Count => _entries.Count;

    /// <summary>已入栈文本（trim 后、由旧到新）。只读视图。</summary>
    public IReadOnlyList<string> Entries => _entries;

    /// <summary>发送被接受时入栈。返回是否真的新增了一条。</summary>
    /// <remarks>
    /// 对齐 <c>Composer.tsx:123-131</c>：入栈后无条件把浏览索引复位到 -1 并清空暂存草稿，
    /// 即使这次因为空白或连续重复没有入栈。忙碌排队（FIFO）里的发送也应在「被接受」这一刻调用，
    /// 不能等真正出队，否则排队期间按 ↑ 取不到刚发的那条。
    /// </remarks>
    public bool Remember(string? text)
    {
        var value = (text ?? "").Trim();
        Reset();
        if (value.Length == 0) return false;
        // 只跟最近一条比（Ordinal，比较原始大小写）；更早的相同文本不算重复。
        if (_entries.Count > 0 && string.Equals(_entries[^1], value, StringComparison.Ordinal)) return false;
        _entries.Add(value);
        TrimToCapacity();
        return true;
    }

    /// <summary>
    /// ↑ 语义，含「按键是否被消费」：<c>handled=false</c> 时调用方应把 ↑ 交还文本框的原生光标移动。
    /// </summary>
    /// <param name="draft">文本框当前完整文本（不 trim）；只在本次浏览的第一步暂存。</param>
    /// <param name="value">要写入文本框的文本；<c>null</c> 表示保持当前文本不变。</param>
    /// <returns>
    /// 有历史就返回 true（即使已停在最早一条、文本不变——ChatACP 在这些情况下同样 <c>preventDefault()</c>）；
    /// 无历史返回 false。光标是否在绝对起点的判断见带选区参数的重载。
    /// </returns>
    public bool TryMoveUp(string? draft, out string? value)
    {
        value = null;
        if (_entries.Count == 0) return false;
        if (_index < 0)
        {
            // 首次进入：暂存完整草稿（含首尾空格），索引先指向「末尾之后」。
            _savedDraft = draft ?? "";
            _index = _entries.Count;
        }
        if (_index <= 0) return true;   // 已在最早一条：消费按键，文本与光标都不动
        _index--;
        value = _entries[_index];
        return true;
    }

    /// <summary>
    /// 带 ChatACP 光标门的 ↑：<paramref name="selectionStart"/> 与 <paramref name="selectionEnd"/> 必须同时为 0
    /// （光标在绝对起点且无选区）才进入历史，否则返回 false 交给文本框做行内移动。
    /// 多行输入因此只有「第一行行首」会切历史，行内 ↑ 不抢占。
    /// </summary>
    public bool TryMoveUp(string? draft, int selectionStart, int selectionEnd, out string? value)
    {
        value = null;
        if (selectionStart != 0 || selectionEnd != 0) return false;
        return TryMoveUp(draft, out value);
    }

    /// <summary>
    /// ↓ 语义：只在浏览态消费按键。<c>value=null</c> 表示保持文本不变（这里不会发生，
    /// 因为越过最新一条时返回的是暂存草稿，可能是空串）。
    /// </summary>
    public bool TryMoveDown(out string? value)
    {
        value = null;
        if (_index < 0) return false;
        if (_index < _entries.Count - 1)
        {
            _index++;
            value = _entries[_index];
            return true;
        }
        // 越过最新一条：恢复暂存草稿并退出浏览。
        _index = -1;
        value = _savedDraft;
        _savedDraft = "";
        return true;
    }

    /// <summary>旧视图：返回要写入文本的历史项；无变化时 <c>null</c>。不携带 handled 语义。</summary>
    public string? MoveUp(string draft) => TryMoveUp(draft, out var value) ? value : null;

    /// <summary>旧视图：返回要写入文本的历史项；不在浏览态时 <c>null</c>。</summary>
    public string? MoveDown() => TryMoveDown(out var value) ? value : null;

    /// <summary>
    /// 退出浏览态并丢弃暂存草稿。提交、切换会话、换工作区时调用。
    /// 历史条目本身保留；ChatACP 切换会话时不显式 reset，这里由调用方决定，两者差别只在
    /// 「切回后第一次 ↑ 会不会先吐出一个旧草稿」，条目策略保持一致。
    /// </summary>
    public void Reset()
    {
        _index = -1;
        _savedDraft = "";
    }

    /// <summary>清空历史与浏览态（会话删除等需要重开历史的场景）。</summary>
    public void Clear()
    {
        _entries.Clear();
        Reset();
    }

    private void TrimToCapacity()
    {
        var remove = _entries.Count - _capacity;
        if (remove <= 0) return;
        _entries.RemoveRange(0, remove);
        if (_index < 0) return;
        _index -= remove;
        // 指向的条目被裁掉：退到现存最早一条，仍算浏览态。
        if (_index < 0) _index = 0;
    }

    /// <summary>
    /// 边界自检：返回失败描述（空 = 全部通过）。不依赖 UI，可直接在探针里跑。
    /// 覆盖空栈、单条、去重回绕、最早项边界、草稿逐字恢复、光标门、容量裁剪。
    /// </summary>
    public static IReadOnlyList<string> SelfCheck()
    {
        var failures = new List<string>();
        void Check(string what, bool ok)
        {
            if (!ok) failures.Add(what);
        }

        // 空栈：↑/↓ 都不消费按键。
        var empty = new InputHistory(4);
        Check("空栈 ↑ 不消费", !empty.TryMoveUp("d", out _));
        Check("空栈 ↓ 不消费", !empty.TryMoveDown(out _));
        Check("空白不入栈", !empty.Remember("   ") && empty.Count == 0);

        // 去重：连续重复不入栈，非连续重复保留。
        empty.Remember("a");
        empty.Remember("a ");
        Check("连续重复不入栈", empty.Count == 1);
        empty.Remember("b");
        empty.Remember("a");
        Check("非连续重复保留", empty.Count == 3 && empty.Entries[2] == "a");

        // 单条：↑ 一次拿到它，再一次停在原地但仍然消费按键；↓ 恢复草稿并退出。
        var single = new InputHistory(4);
        single.Remember("only");
        Check("单条 ↑ 取最新", single.TryMoveUp("draft", out var up) && up == "only");
        Check("单条 ↑ 到底仍消费", single.TryMoveUp("ignored", out var atEnd) && atEnd is null);
        Check("单条 ↓ 回落草稿", single.TryMoveDown(out var back) && back == "draft");
        Check("回落草稿即退出浏览", !single.IsBrowsing);
        Check("退出后 ↓ 不消费", !single.TryMoveDown(out _));

        // 多行 + 首尾空格：草稿逐字恢复，不被 trim。
        var padded = "  第一行\n  第二行  ";
        var multi = new InputHistory(4);
        multi.Remember("older");
        multi.Remember("newer");
        _ = multi.TryMoveUp(padded, out var newest);
        Check("首次 ↑ 取最新", newest == "newer");
        _ = multi.TryMoveUp(padded, out var oldest);
        Check("再 ↑ 取上一条", oldest == "older");
        Check("最早项 ↑ 不环绕", multi.TryMoveUp(padded, out _) && multi.IsBrowsing);
        Check("↓ 逐条向新", multi.TryMoveDown(out var forward) && forward == "newer");
        Check("↓ 越过最新恢复原草稿", multi.TryMoveDown(out var restored) && restored == padded);

        // 光标门：非绝对起点 / 有选区 → 交还文本框。
        var gated = new InputHistory(4);
        gated.Remember("x");
        Check("光标不在起点不进入", !gated.TryMoveUp("line1\nline2", 6, 6, out _) && !gated.IsBrowsing);
        Check("有选区不进入", !gated.TryMoveUp("ab", 0, 1, out _) && !gated.IsBrowsing);
        Check("绝对起点进入", gated.TryMoveUp("", 0, 0, out var gatedValue) && gatedValue == "x");

        // Reset 后重新暂存：不吐出上一轮的草稿。
        gated.Reset();
        Check("Reset 退出浏览", !gated.IsBrowsing);
        Check("Reset 后 ↑ 重新暂存草稿", gated.TryMoveUp("第二稿", out var again) && again == "x");
        Check("Reset 后 ↓ 只回落本轮草稿", gated.TryMoveDown(out var secondDraft) && secondDraft == "第二稿");

        // 容量：超出后裁掉最旧，浏览索引不越界。
        var capped = new InputHistory(3);
        capped.Remember("a");
        capped.Remember("b");
        capped.Remember("c");
        capped.Remember("d");
        Check("容量裁剪", capped.Count == 3 && capped.Entries[0] == "b");
        _ = capped.TryMoveUp("x", out var d);
        _ = capped.TryMoveUp("x", out var c);
        _ = capped.TryMoveUp("x", out var b);
        Check("裁剪后自旧到新", d == "d" && c == "c" && b == "b");
        Check("裁剪后最早项停住", capped.TryMoveUp("x", out _) && capped.IsBrowsing);
        capped.Capacity = 1;
        Check("运行中调小容量", capped.Count == 1 && capped.Entries[0] == "d" && capped.IsBrowsing);

        return failures;
    }
}
