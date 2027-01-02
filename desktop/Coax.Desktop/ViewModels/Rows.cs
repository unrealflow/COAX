using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using ChatACP.WorkerServer.Core.Text;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>回合快照列表的一行（影子 Git 的 <c>refs/turns/*</c>）。</summary>
public sealed partial class TurnHistoryRow : ObservableObject
{
    public TurnHistoryRow(TurnRecord record) => Record = record;

    public TurnRecord Record { get; }

    public string Commit => Record.Commit;

    /// <summary>本轮发送时的基线提交：diff 左栏固定用 base→end。</summary>
    public string BaseCommit => Record.BaseCommit;

    public string Label => Record.Label;

    public string Meta => $"{Record.ShortCommit} · {Record.Ref}";

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// 会话流行基类。布局对标 ChatACP <c>next.css</c> 的 <c>.spine-row</c>：
/// 左侧 26px 竖轨 + 类型珠（kind），右侧 40px 状态栏（state），中间内容。
/// <see cref="Spine"/> 为 true 的行走这套三列网格；气泡行（你/助手）走整宽对齐。
/// </summary>
public abstract partial class TranscriptRow : ObservableObject
{
    /// <summary>珠子类型，决定珠子的强调色：read / list / search / write / execute / think / delete / ""。</summary>
    public virtual string Kind => "";

    /// <summary>是否套用 spine 三列布局（思考行与工具行）。</summary>
    public virtual bool Spine => false;

    /// <summary>aria 式的行标签，供无障碍与截图核对。</summary>
    public abstract string Role { get; }

    /// <summary>
    /// 会话内到达序号（<see cref="SessionRuntime.NextRowSeq"/>）：折叠归一以它为准，
    /// 显示顺序不依赖集合位置；组头取该组首条成员的序号。
    /// </summary>
    public int Seq { get; set; }

    /// <summary>复制反馈态（nx `.msg-copy.copied{opacity:.9;color:ok}`）。</summary>
    [ObservableProperty]
    private bool _copied;

    /// <summary>
    /// 追加行入场标记（BACKLOG §14）：贴底跟随追加时置真，160 ms 后由会话流统一清除。
    /// 行模板按它挂 <c>.rowEnter</c> 渐入；清除后滚动复用容器不会重播。
    /// </summary>
    [ObservableProperty]
    private bool _isEntering;

    /// <summary>行被指针命中（选中反白：折叠态恢复亮度，并给出可见底色）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>
    /// 本行作为动词组 / 截断组起点时的展开态（Grok 的 <c>expanded_groups</c> 按组起始条目记键）。
    /// 重建渲染窗口后新组头靠它恢复展开，用户的展开不会被重组吃掉。
    /// </summary>
    public bool GroupOpen { get; set; }

    /// <summary>
    /// 相邻思考合并后，本行正文已并入更早一行：不再参与渲染窗口，等待从全量集合摘除。
    /// CollectionChanged 的派发区间里会延后到回调之后摘除，避免重入修改同一个集合。
    /// </summary>
    public bool IsAbsorbed { get; set; }

    /// <summary>本行是否已计入未读（Add 计入或续写补计）：已计行后续续写不再重复计。</summary>
    internal bool UnreadCounted { get; set; }

    /// <summary>行被会话流丢弃时释放部署在行上的图片（G4：此前没有释放路径）。</summary>
    public virtual void Dispose()
    {
        // 还没收尾的流式行被预算裁掉时，顺带放掉累积缓冲。
        (this as IStreamingRow)?.EndStreaming();
    }

    /// <summary>
    /// 从 Grok 会话档案（<c>updates.jsonl</c>）翻页读回的行：唯一历史来源，没有会话内第二份副本。
    /// 再次被预算裁掉时直接丢弃，需要时仍可从源文件重新翻回。
    /// </summary>
    public bool FromTranscript { get; set; }

    /// <summary>
    /// 这一行来自源文件的哪条事件（绝对字节偏移）；实时流行为 0。
    /// 预算从头部裁行时把源游标推进到这里，被裁掉的页内行仍可被下一次「显示更早」读回。
    /// </summary>
    public long SourceOffset { get; set; }

    /// <summary>行内正文的字符数估算：会话按字节回收时用它做预算，行数达标也可能超量。</summary>
    public virtual int EstimatedChars => 0;

    /// <summary>
    /// 虚拟化面板未实现行的高度上界估值（像素）：折叠行只渲染一行标题，按全文长度估值会
    /// 给出几千像素的上界、实现瞬间整行收缩把上方内容抬走。真实测量会回写面板缓存。
    /// </summary>
    public virtual double EstimatedRowHeight
    {
        get
        {
            var folded = this switch
            {
                ToolRow tool => tool.FoldMode == FoldMode.Collapsed,
                ThoughtRow thought => thought.FoldMode == FoldMode.Collapsed,
                ToolBatchRow batch => !batch.IsOpen,
                _ => false,
            };
            if (folded) return 27;

            var chars = EstimatedChars;
            if (chars <= 0) return 96;
            // 会话内容列约 60 字符宽，13px 正文行高约 20px，行内边距合计约 40px。
            var lines = (chars + 59) / 60;
            return Math.Min(4000, 40 + lines * 20.0);
        }
    }

    /// <summary>
    /// 被预算裁掉时留存的可重建副本（序列化格式，供单测 / 诊断）；返回 null 表示不可快照，
    /// 裁剪后即永久丢弃（交互卡片 / 编排卡片这类离开现场就失效的行）。
    /// </summary>
    public virtual RowSnapshot? Snapshot() => null;

    /// <summary>
    /// 会话流容器的下外边距（行距）。默认 12px；被相邻组吞并、整行不画的思考行必须归零，
    /// 否则虚拟化面板仍会为它保留 12px 槽位，视觉上出现 39px / 27px 交替的间距。
    /// </summary>
    public virtual UiThickness ContainerMargin => new(0, 0, 0, 12);
}

// ───────────────────────────── 气泡行 ─────────────────────────────

/// <summary>
/// 流式行：分片先攒进 StringBuilder，按时间片一次性写回 Text（G4）。
/// 逐 chunk 做 `Text += chunk` 会每片复制整串，长回合退化成二次方拷贝。
/// </summary>
public interface IStreamingRow
{
    void AppendStreaming(string chunk);

    /// <summary>把攒下的分片写回 <c>Text</c>；文本长度没变时不动（不触发重建）。</summary>
    void FlushStreaming();

    /// <summary>
    /// 这一段流式正文到此结束：先把分片落盘到 <c>Text</c>，再释放累积缓冲的引用。
    /// 之后 <c>Text</c> 是唯一正文；迟到的分片会从 <c>Text</c> 懒重建缓冲，不会丢已有正文。
    /// </summary>
    void EndStreaming();
}

/// <summary>
/// 单行字符上限：会话行数上限（20000 行）不约束单行字节数，一次巨大工具输出 / 循环打印
/// 可以把一行做成几十 MB。超限只截断这一行并留可见标记，不丢整条消息。
/// </summary>
public static class StreamCap
{
    public const int MaxChars = SessionRuntime.MaxRowChars;

    public const string Marker = "\n\n…(truncated: single-line limit reached)";

    public static void Append(System.Text.StringBuilder sink, string chunk, ref bool truncated)
    {
        if (truncated || chunk.Length == 0) return;
        var room = MaxChars - sink.Length;
        if (room <= 0)
        {
            truncated = true;
            sink.Append(Marker);
            return;
        }
        if (chunk.Length <= room)
        {
            sink.Append(chunk);
            return;
        }
        sink.Append(chunk, 0, room);
        truncated = true;
        sink.Append(Marker);
    }
}

/// <summary>
/// 流式正文的增量 ANSI 清洗：只对新增后缀与未闭合转义尾部做 STRIP，并保证每片结果与
/// 对累积原文整体执行 <see cref="AnsiText.Strip(string)"/> 一致。外部改写 Text 时回落整段重算。
/// </summary>
internal sealed class IncrementalAnsiText
{
    private const int MaxPendingRawChars = 4096;
    private int _safeRawLength;
    private string _stableText = "";
    private string? _emitted;

    internal long StrippedCharsForTest { get; private set; }

    internal int FullStripsForTest { get; private set; }

    internal string? EmittedForTest => _emitted;

    /// <summary>流式缓冲从 <paramref name="text"/> 续写时同步状态（该文本已是清洗后的正文）。</summary>
    internal void Reset(string text)
    {
        _emitted = text;
        _safeRawLength = text.IndexOf('\u001b') < 0 ? text.Length : 0;
        _stableText = _safeRawLength == text.Length ? text : "";
    }

    /// <summary>返回新的正文；与当前文本相同时返回 null（不触发属性通知）。</summary>
    internal string? Update(System.Text.StringBuilder stream, string currentText)
    {
        if (_emitted is null || !ReferenceEquals(_emitted, currentText))
            return Full(stream, currentText);

        var addedLength = stream.Length - _safeRawLength;
        if (addedLength <= 0)
        {
            _emitted = currentText;
            return null;
        }
        var added = stream.ToString(_safeRawLength, addedLength);
        StrippedCharsForTest += added.Length;
        var pending = FindPendingEscapeStart(added, 0);
        if (pending < 0)
        {
            var stripped = AnsiText.Strip(added);
            _safeRawLength = stream.Length;
            _stableText = string.Concat(_stableText, stripped);
            _emitted = _stableText;
        }
        else
        {
            var pendingTail = added.Length - pending;
            if ((pending == 0 ? added.Length : pendingTail) > MaxPendingRawChars)
                return Full(stream, currentText);
            // 极端跨片重配对：待定尾部以孤立 ESC 结尾时，下一片可能把这段 ESC 与前缀重新配对；
            // 保守回落整段清洗，保证与 AnsiText.Strip(full) 逐字等价。
            if (pending > 0 && added[^1] == '\u001b')
                return Full(stream, currentText);
            var stablePart = AnsiText.Strip(added[..pending]);
            _stableText = string.Concat(_stableText, stablePart);
            _safeRawLength += pending;
            var pendingText = AnsiText.Strip(added[pending..]);
            _emitted = string.Concat(_stableText, pendingText);
        }
        return string.Equals(_emitted, currentText, StringComparison.Ordinal) ? null : _emitted;
    }

    private string? Full(System.Text.StringBuilder stream, string currentText)
    {
        FullStripsForTest++;
        var full = stream.ToString();
        StrippedCharsForTest += full.Length;
        var stripped = AnsiText.Strip(full);
        var pending = FindPendingEscapeStart(full, 0);
        if (pending < 0)
        {
            _safeRawLength = full.Length;
            _stableText = stripped;
        }
        else
        {
            _safeRawLength = pending;
            _stableText = pending == 0 ? "" : AnsiText.Strip(full[..pending]);
        }
        _emitted = stripped;
        return string.Equals(stripped, currentText, StringComparison.Ordinal) ? null : stripped;
    }

    /// <summary>返回尾部未闭合转义序列的 ESC 起始下标（安全前缀可在其前结算）；没有则返回 -1。</summary>
    private static int FindPendingEscapeStart(string s, int from)
    {
        var i = from;
        while (i < s.Length)
        {
            var esc = s.IndexOf('\u001b', i);
            if (esc < 0) return -1;
            var next = esc + 1;
            if (next >= s.Length) return esc;
            var c = s[next];
            // 连续 ESC（前一个是孤立 ESC）：前者会被整段 Strip 移除，若后者及其后序列也被移除，
            // 前者可能与后续文本重新拼成 CSI；把两者都留在待定尾部整体重洗。
            if (c == '\u001b') return esc;
            if (c == '[')
            {
                var j = next + 1;
                while (j < s.Length && (char.IsAsciiDigit(s[j]) || s[j] == ';' || s[j] == '?')) j++;
                while (j < s.Length && s[j] >= ' ' && s[j] <= '/') j++;
                if (j >= s.Length) return esc;
                if (s[j] >= '@' && s[j] <= '~') { i = j + 1; continue; }
                if (s[j] == '\u001b') return esc;
                i = esc + 1;
                continue;
            }
            if (c == ']')
            {
                var j = next + 1;
                var terminated = false;
                while (j < s.Length)
                {
                    if (s[j] == '\u0007') { j++; terminated = true; break; }
                    if (s[j] == '\u001b' && j + 1 < s.Length && s[j + 1] == '\\') { j += 2; terminated = true; break; }
                    j++;
                }
                if (!terminated) return esc;
                i = j;
                continue;
            }
            if (c is '(' or ')' or '*' or '+' or '-' or '.' or '/')
            {
                if (next + 1 >= s.Length) return esc;
                var c2 = s[next + 1];
                if (char.IsAsciiLetterOrDigit(c2)) { i = next + 2; continue; }
                i = esc + 1;
                continue;
            }
            if (c >= '@' && c <= '_')
            {
                i = next + 1;
                continue;
            }
            i = esc + 1;
        }
        return -1;
    }
}

/// <summary>
/// 用户行的来源：真实用户回合可以设复核目标；宿主注入（复核返工 / 恢复通知）与自动续跑
/// 不进「最后一条用户原话」回退，也不出 Goal 键。
/// </summary>
public enum UserRowSource
{
    User,
    Host,
    Injected,
}

public sealed partial class UserRow : TranscriptRow, IStreamingRow
{
    /// <summary>流式累积缓冲：只在继续追加时创建，段结束后释放，正文只由 <see cref="Text"/> 持有。</summary>
    private System.Text.StringBuilder? _stream;
    private readonly IncrementalAnsiText _ansi = new();
    private bool _truncated;
    private int _flushed;

    public UserRow(string text, IReadOnlyList<ImageAttachment>? images = null,
        string? messageId = null, UserRowSource source = UserRowSource.User)
    {
        text = AnsiText.Strip(text);
        MessageId = messageId;
        Source = source;
        if (text.Length > StreamCap.MaxChars)
        {
            text = text[..StreamCap.MaxChars] + StreamCap.Marker;
            _truncated = true;
        }
        _text = text;
        _flushed = text.Length;
        _ansi.Reset(text);
        // 无图行不分配集合：会话回放大头是文本行，空集合按行累计也是可观的固定开销（M5）。
        if (images is { Count: > 0 }) _images = new ObservableCollection<ImageAttachment>(images);
    }

    /// <summary>发送时分配的消息标识（<c>u:{LocalId}:{seq}</c> / <c>h:{LocalId}:{seq}</c>）；回放行没有 id，不参与 Goal 绑定。</summary>
    public string? MessageId { get; init; }

    /// <summary>这一行由谁产生：用户回合 / 宿主注入（复核意见、恢复通知）/ 其它注入。</summary>
    public UserRowSource Source { get; init; }

    /// <summary>
    /// 能否设为复核目标：只认本次运行分配了 id 的真实用户回合。
    /// 附件-only 气泡（没有要求文本）与宿主注入的行不出 Goal 键。
    /// </summary>
    public bool CanBeGoal => Source == UserRowSource.User && HasText && MessageId is not null;

    /// <inheritdoc />
    public void AppendStreaming(string chunk)
    {
        // 续写时从 Text 重建缓冲：收尾后缓冲已释放，这一段正文不能被新分片覆盖。
        if (_stream is null)
        {
            _stream = new System.Text.StringBuilder(Text.Length + 64);
            _stream.Append(Text);
            _flushed = _stream.Length;
            _ansi.Reset(Text);
        }
        StreamCap.Append(_stream, chunk, ref _truncated);
    }

    /// <inheritdoc />
    public void FlushStreaming()
    {
        if (_stream is not { } stream || stream.Length == _flushed) return;
        _flushed = stream.Length;
        var text = _ansi.Update(stream, Text);
        // 同长不代表同内容：ANSI 序列跨片补齐、截断标记替换都会得到等长的新串，
        // 按长度提前返回会把这一片丢掉（界面停在旧文本上，收尾时才跳一下）。
        if (text is null) return;
        Text = text;
    }

    /// <inheritdoc />
    public void EndStreaming()
    {
        if (_stream is null) return;
        FlushStreaming();
        _stream = null;
        _flushed = 0;
    }

    [ObservableProperty]
    private string _text;

    /// <summary>这条消息带出去的附图：气泡里回显缩略图（V3.4）。无图行共享同一个只读空集合，
    /// 模板的 ItemsSource 绑定读一次不会逐行分配（M5）。集合只在构造时填充。</summary>
    public IReadOnlyList<ImageAttachment> Images => _images ?? NoImages;

    private static readonly IReadOnlyList<ImageAttachment> NoImages = Array.Empty<ImageAttachment>();

    private ObservableCollection<ImageAttachment>? _images;

    public bool HasImages => _images is { Count: > 0 };

    public bool HasText => Text.Length > 0;

    // ── 复核目标（气泡右上角的 Goal 键，四态由回路统一投影） ──

    private ReviewGoalStatus _goalStatus;
    private string? _goalHint;

    /// <summary>这条消息当前的复核目标状态；只由 <see cref="MainWindowViewModel"/> 在回路变化时写。</summary>
    public ReviewGoalStatus GoalStatus
    {
        get => _goalStatus;
        internal set
        {
            if (_goalStatus == value) return;
            _goalStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsGoal));
            OnPropertyChanged(nameof(IsGoalActive));
            OnPropertyChanged(nameof(IsGoalPaused));
            OnPropertyChanged(nameof(IsGoalDone));
            OnPropertyChanged(nameof(IsGoalCancelled));
            OnPropertyChanged(nameof(GoalShowTargetIcon));
            OnPropertyChanged(nameof(GoalShowCheckIcon));
            OnPropertyChanged(nameof(GoalTip));
        }
    }

    /// <summary>气泡下方的目标提示（paused / 无载体时才非空）。</summary>
    public string? GoalHint
    {
        get => _goalHint;
        internal set
        {
            if (string.Equals(_goalHint, value, StringComparison.Ordinal)) return;
            _goalHint = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowGoalHint));
        }
    }

    public bool ShowGoalHint => !string.IsNullOrEmpty(_goalHint);

    public bool IsGoal => _goalStatus != ReviewGoalStatus.None;

    public bool IsGoalActive => _goalStatus == ReviewGoalStatus.Active;

    public bool IsGoalPaused => _goalStatus == ReviewGoalStatus.Paused;

    public bool IsGoalDone => _goalStatus == ReviewGoalStatus.Done;

    public bool IsGoalCancelled => _goalStatus == ReviewGoalStatus.Cancelled;

    /// <summary>四态图标：done 换成 Check，其余（含未设目标）都是 Target。</summary>
    public bool GoalShowTargetIcon => _goalStatus != ReviewGoalStatus.Done;

    public bool GoalShowCheckIcon => _goalStatus == ReviewGoalStatus.Done;

    /// <summary>按键提示与自动化名称：四态 + 未设目标各有可读文案（对齐 ChatACP 的 goalToggleTitle）。</summary>
    public string GoalTip => ReviewGoalText.Tip(_goalStatus);

    /// <summary>回路状态投影的唯一写入口。</summary>
    internal void ApplyGoal(ReviewGoalStatus status, string? hint)
    {
        GoalStatus = status;
        GoalHint = hint;
    }

    // ── 长提示折叠已移除：对齐 ChatACP UserRow，用户消息始终完整渲染 Markdown，不再按 3 行折叠。 ──

    public override int EstimatedChars => Text.Length;

    public override string Role => "user";

    public override RowSnapshot? Snapshot() => new()
    {
        Kind = RowSnapshotKind.User,
        Seq = Seq,
        Text = Text,
        Chars = EstimatedChars,
        Images = Images.Select(i => new ImageRefSnapshot(i.FilePath, i.MimeType, i.Bytes)).ToList(),
    };

    partial void OnTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(CanBeGoal));
    }
}

public sealed partial class AssistantRow : TranscriptRow, IStreamingRow
{
    /// <summary>流式累积缓冲：收尾后释放，正文只由 <see cref="Text"/> 与分段区间持有。</summary>
    private System.Text.StringBuilder? _stream;
    private readonly IncrementalAnsiText _ansi = new();

    /// <summary>增量切分器：收尾后释放，围栏状态转存到 <see cref="_tailInFence"/>。</summary>
    private StreamingMarkdown.Scanner? _scanner = new();
    private bool _truncated;
    private bool _finalized;
    private int _flushed;
    private string? _splitFor;

    public AssistantRow(string text)
    {
        text = AnsiText.Strip(text);
        if (text.Length > StreamCap.MaxChars)
        {
            text = text[..StreamCap.MaxChars] + StreamCap.Marker;
            _truncated = true;
        }
        _text = text;
        _flushed = text.Length;
        _ansi.Reset(text);
        SplitStreaming();
    }

    /// <inheritdoc />
    public void AppendStreaming(string chunk)
    {
        if (_finalized) return;
        if (_stream is null)
        {
            _stream = new System.Text.StringBuilder(Text.Length + 64);
            _stream.Append(Text);
            _flushed = _stream.Length;
            _ansi.Reset(Text);
        }
        StreamCap.Append(_stream, chunk, ref _truncated);
    }

    /// <inheritdoc />
    public void FlushStreaming()
    {
        if (_finalized) return;
        // 没有新分片就不重写整串（时间片可能在同一份缓冲上被排到两次）。
        if (_stream is not { } stream || stream.Length == _flushed) return;
        _flushed = stream.Length;
        var text = _ansi.Update(stream, Text);
        // 同长不代表同内容：ANSI 序列跨片补齐、截断标记替换都会得到等长的新串，
        // 按长度提前返回会把这一片丢掉（界面停在旧文本上，收尾时才跳一下）。
        if (text is null) return;
        Text = text;
    }

    /// <inheritdoc />
    public void EndStreaming()
    {
        if (_finalized || _stream is null) return;
        FlushStreaming();
        _stream = null;
        _flushed = 0;
    }

    [ObservableProperty]
    private string _text;

    /// <summary>`r` 切换原始 markdown：只影响当前选中的助手行，便于复制精确语法。</summary>
    [ObservableProperty]
    private bool _rawMode;

    public bool ShowRendered => !RawMode;

    partial void OnRawModeChanged(bool value) => OnPropertyChanged(nameof(ShowRendered));

    public override string Role => "agent";

    public override RowSnapshot? Snapshot() => new()
    {
        Kind = RowSnapshotKind.Assistant,
        Seq = Seq,
        Text = Text,
        Chars = EstimatedChars,
    };

    /// <summary>切分结果的正文来源（当前 Text 实例）：下面的区间都相对它。</summary>
    private string _splitSource = "";

    /// <summary>已封口段是 [0, _bodyLength)。</summary>
    private int _bodyLength;

    /// <summary>未封口尾部是 [_tailStart, _tailStart + _tailLength)。</summary>
    private int _tailStart;
    private int _tailLength;

    /// <summary>尾部交给 Markdown 渲染器的头段长度（相对 _tailStart）。</summary>
    private int _tailMarkdownLength;

    /// <summary>收尾把 TailText 清零（渲染结构保持），不改变已切定的头段 / 续段区间。</summary>
    private bool _tailCleared;

    private string Slice(int start, int length)
    {
        if (length <= 0) return "";
        var source = _splitSource;
        if (start < 0 || start + length > source.Length) return "";
        return source.Substring(start, length);
    }

    /// <summary>同一区间在两份文本里是否逐字符相同（同长改写检测，不分配字符串）。</summary>
    private static bool SameRange(
        string? before, int beforeStart, int beforeLength, string after, int afterStart, int afterLength)
    {
        if (beforeLength != afterLength) return false;
        if (beforeLength <= 0) return true;
        if (before is null || beforeStart < 0 || afterStart < 0
            || beforeStart + beforeLength > before.Length
            || afterStart + afterLength > after.Length) return false;
        return before.AsSpan(beforeStart, beforeLength).SequenceEqual(after.AsSpan(afterStart, afterLength));
    }

    private int EffectiveMarkdownLength => Math.Min(_tailMarkdownLength, _tailLength);

    private int EffectiveRestLength => Math.Max(0, _tailLength - EffectiveMarkdownLength);

    /// <summary>已封口部分（以空行分段、不在代码围栏内）：流式期间这段文本不再变化，</summary>
    /// <remarks>MarkdownBlock 因此不会重建已渲染的块（V2.7）。只存区间，读取时从 Text 切片（M2）。</remarks>
    public string BodyText => Slice(0, _bodyLength);

    /// <summary>尾部未封口部分（纯文本回退用）：流式期间整串都写这里。</summary>
    public string TailText => _tailCleared ? "" : Slice(_tailStart, _tailLength);

    /// <summary>
    /// 尾部走 Markdown 渲染器的那份文本：上限之内就是整段尾部；
    /// 超过上限时截到上限前最后一个换行为止，剩下的进 <see cref="TailPlainRest"/>。
    /// 头段一旦切定就不再变化，已渲染的行不会因为超出上限而整体重排。
    /// </summary>
    public string TailMarkdown => Slice(_tailStart, EffectiveMarkdownLength);

    /// <summary>超出上限后接在头段下面的纯文本续段（代码围栏内用等宽字体）。</summary>
    public string TailPlainRest => Slice(_tailStart + EffectiveMarkdownLength, EffectiveRestLength);

    public override int EstimatedChars =>
        Math.Max(Text.Length, _bodyLength + (_tailCleared ? 0 : _tailLength)) + EffectiveRestLength;

    public bool HasTail => !_tailCleared && _tailLength > 0;

    public bool HasMarkdownTail => EffectiveMarkdownLength > 0;

    public bool HasPlainTail => EffectiveRestLength > 0;

    /// <summary>续段是否落在未闭合的代码围栏里（决定续段用等宽字体）。</summary>
    public bool TailPlainMono => EffectiveRestLength > 0 && _tailInFence;

    /// <summary>切分时记录的围栏状态：收尾释放切分器后仍要能判断续段字体。</summary>
    private bool _tailInFence;

    /// <summary>尾部交给 Markdown 渲染器的长度上限；超过后余量转纯文本续段，收尾并入正文时一次性定稿。</summary>
    public const int TailMarkdownCap = 4096;

    partial void OnTextChanged(string value) => SplitStreaming();

    private void SplitStreaming()
    {
        var text = Text;
        // 同一次文本（引用相同）不重复切分：收尾与分片写回常落在同一串上。
        if (ReferenceEquals(text, _splitFor)) return;
        var oldText = _splitFor;
        _splitFor = text;
        _splitSource = text;
        var oldTailStart = _tailStart;
        var oldTailLength = _tailCleared ? 0 : _tailLength;
        var oldInFence = _tailInFence;
        var oldMarkdown = EffectiveMarkdownLength;
        var oldRest = EffectiveRestLength;
        int bodyLength;
        int tailStart;
        int tailLength;
        bool inFence;
        if (_scanner is { } scanner)
        {
            (bodyLength, tailStart, tailLength) = scanner.ScanRanges(text);
            inFence = scanner.InFence;
        }
        else
        {
            // 收尾后切分器已释放（M5）：正文仍可能被替换（迟到分片、worker 行改写），
            // 区间必须跟着新串重算，否则界面停在旧区间指向的文本上。
            (bodyLength, tailStart, tailLength, inFence) = StreamingMarkdown.ScanRangesOnce(text);
            // 头段切点原先落在旧串的换行处，新串里要重切一次。
            _tailHeadFrozen = -1;
        }
        _tailInFence = inFence;
        var bodyChanged = !SameRange(oldText, 0, _bodyLength, text, 0, bodyLength);
        _bodyLength = bodyLength;
        if (bodyChanged)
            OnPropertyChanged(nameof(BodyText));
        _tailStart = tailStart;
        _tailLength = tailLength;
        _tailCleared = false;
        SplitTail(tailLength);
        // 同长不代表同内容：ANSI 序列跨片补齐、截断标记替换都会得到等长的新串，
        // 只比长度会把这一片丢掉（收尾之后没有后续分片来纠正）。
        if (!SameRange(oldText, oldTailStart, oldTailLength, text, tailStart, tailLength))
        {
            OnPropertyChanged(nameof(TailText));
            OnPropertyChanged(nameof(HasTail));
        }
        if (!SameRange(oldText, oldTailStart, oldMarkdown, text, tailStart, EffectiveMarkdownLength))
        {
            OnPropertyChanged(nameof(TailMarkdown));
        }
        if (EffectiveMarkdownLength != oldMarkdown)
            OnPropertyChanged(nameof(HasMarkdownTail));
        if (!SameRange(oldText, oldTailStart + oldMarkdown, oldRest,
                text, tailStart + EffectiveMarkdownLength, EffectiveRestLength))
        {
            OnPropertyChanged(nameof(TailPlainRest));
            OnPropertyChanged(nameof(TailPlainMono));
        }
        else if (inFence != oldInFence)
        {
            // 续段正文字面没变、但围栏状态翻了（闭合 / 换行发生在其它区间）：字体仍要切。
            OnPropertyChanged(nameof(TailPlainMono));
        }
        if (EffectiveRestLength != oldRest)
            OnPropertyChanged(nameof(HasPlainTail));
        // 取证：尾部改走 Markdown；只记第一帧，避免每 chunk 写盘。
        if (tailLength > 0 && !_tailMarked)
        {
            _tailMarked = true;
            Coax.Desktop.Services.StartTrace.Mark(
                $"assistant.tail len={tailLength} body={bodyLength} text={text.Length}");
        }
    }

    private bool _tailMarked;

    /// <summary>Markdown 头段长度：第一次跨过上限时切定，之后不再前移（&gt;0 表示已冻结）。</summary>
    private int _tailHeadFrozen = -1;

    /// <summary>
    /// 把未封口尾部切成「Markdown 头段 + 纯文本续段」。
    /// 跨过上限的那一拍把切点定在上限内最后一个换行之后并<b>冻结</b>：头段从此不再变化，
    /// MarkdownBlock 只解析这一次；余量走纯文本续段，已渲染的内容不会重新换形，
    /// 也不会因为每来一行就重解析一次 4 KB 头段。
    /// </summary>
    private void SplitTail(int tailLength)
    {
        if (tailLength <= TailMarkdownCap)
        {
            _tailHeadFrozen = -1;
            _tailMarkdownLength = tailLength;
            return;
        }
        if (_tailHeadFrozen < 0 || _tailHeadFrozen > tailLength)
        {
            // 在上限内的尾部区间里找最后一个换行：绝对下标 [tailStart, tailStart + cap)。
            var from = _tailStart + TailMarkdownCap - 1;
            var cut = from < _splitSource.Length
                ? _splitSource.LastIndexOf('\n', from, TailMarkdownCap)
                : -1;
            _tailHeadFrozen = cut < _tailStart ? TailMarkdownCap : cut - _tailStart + 1;
        }
        _tailMarkdownLength = _tailHeadFrozen;
    }

    /// <summary>回合收尾：只封口分片缓冲，保留流式期间已经渲染的正文 / 尾部结构。</summary>
    public void FinalizeStreaming()
    {
        var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
        // 先把分片缓冲落盘：收尾后的 Text 必须包含最后一片（时间片可能没赶上）。
        FlushStreaming();
        // 定稿后 Text 就是最终文本，分片缓冲不再需要。不释放的话每一行都常驻两份正文，
        // 大历史回放按「行数 × 正文长度」翻倍。
        _finalized = true;
        _stream = null;
        _flushed = 0;
        // 切分器只在流式期间需要；围栏状态已转存到 _tailInFence。
        _scanner = null;
        if (_tailLength == 0 || _tailCleared) return;
        // 不再把整条正文回写成 BodyText：那会让 MarkdownBlock 在收尾这一拍重建整行的所有块，
        // 实测单条 6.8 KB 正文一次性分配 57 MB，把私有提交顶到 339 MB。
        // 封口段 + 尾部（Markdown 头段 / 纯文本续段）与流式期间是同一份渲染结构，收尾保持不变。
        _tailCleared = true;
        OnPropertyChanged(nameof(TailText));
        OnPropertyChanged(nameof(HasTail));
        Coax.Desktop.Services.StartTrace.Mark(
            $"assistant.finalize len={Text.Length} alloc={(GC.GetTotalAllocatedBytes(precise: false) - allocBefore) / 1024}KB");
    }
}

/// <summary>
/// 流式正文切分：在空行处分段，代码围栏（```）内部不切。
/// 已封口段交给 MarkdownBlock（文本不变即不重建），尾部在上限之内也交给 MarkdownBlock。
/// </summary>
public static class StreamingMarkdown
{
    public static (string Body, string Tail) Split(string text)
    {
        if (text.Length == 0) return ("", "");
        var lines = text.Split('\n');
        var inFence = false;
        var lastClosed = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal)) inFence = !inFence;
            if (!inFence && lines[i].Trim().Length == 0) lastClosed = i;
        }
        if (lastClosed < 0) return ("", text);
        if (lastClosed >= lines.Length - 1) return (text, "");
        var body = string.Join("\n", lines, 0, lastClosed + 1);
        var tail = string.Join("\n", lines, lastClosed + 1, lines.Length - lastClosed - 1);
        return (body, tail);
    }

    /// <summary>
    /// 一次性区间扫描：与 <see cref="Scanner.ScanRanges"/> 同一判定。
    /// 收尾后切分器已释放，正文再被替换时用它重算一次区间。
    /// </summary>
    public static (int BodyLength, int TailStart, int TailLength, bool InFence) ScanRangesOnce(string text)
    {
        var inFence = false;
        var lastClosedSep = -1;
        var next = 0;
        while (true)
        {
            var nl = text.IndexOf('\n', next);
            if (nl < 0) break;
            var line = text.AsSpan(next, nl - next);
            var trimmed = line.TrimStart();
            if (trimmed.Length >= 3 && trimmed[0] == '`' && trimmed[1] == '`' && trimmed[2] == '`')
                inFence = !inFence;
            else if (!inFence && line.Trim().Length == 0)
                lastClosedSep = nl;
            next = nl + 1;
        }

        var closedSep = lastClosedSep;
        if (!inFence && text.AsSpan(next).Trim().Length == 0) closedSep = text.Length;
        if (closedSep < 0) return (0, 0, text.Length, inFence);
        if (closedSep >= text.Length - 1) return (text.Length, text.Length, 0, inFence);
        return (closedSep, closedSep + 1, text.Length - closedSep - 1, inFence);
    }

    /// <summary>
    /// 增量切分器：流式追加时只扫描新增的整行，已封口段不重新拷贝。
    /// 结果与 <see cref="Split"/> 逐字符一致（空行分段、代码围栏内不切），
    /// 但每帧只重建尾部，长回合不再每 8ms 复制一遍全文。
    /// </summary>
    public sealed class Scanner
    {
        private int _next;                    // 下一行的行首偏移
        private bool _inFence;                // 扫描到 _next 时是否在代码围栏内
        private int _lastClosedSep = -1;      // 最后一个封口空行所在 '\n' 的偏移
        private int _scanned;                 // 已扫描文本长度（文本回撤时重扫）
        private string _tailProbe = "";       // 已扫描文本尾部 32 字符（同长替换检测）
        private int _tailProbeAt;

        /// <summary>当前是否停在未闭合的代码围栏里（尾部续段用它决定字体）。</summary>
        public bool InFence => _inFence;

        public (string Body, string Tail) Scan(string text)
        {
            var (bodyLength, tailStart, tailLength) = ScanRanges(text);
            return (text[..bodyLength], text.Substring(tailStart, tailLength));
        }

        /// <summary>
        /// 与 <see cref="Scan"/> 同一判定，只回传区间：调用方按区间切 <c>Text</c>，
        /// 流式期间不为已封口段和尾部各复制一份正文（M2）。
        /// </summary>
        public (int BodyLength, int TailStart, int TailLength) ScanRanges(string text)
        {
            // 增量状态建立在「已扫过的前缀没变」这个前提上。流式文本偶有同长替换 / 尾部重写
            // （ANSI 序列跨片补齐、超长截断标记），这时只看长度会把旧结论当新结论用。
            // 用尾部 32 字符的指纹做 O(32) 校验，不成立就整段重扫。
            if (text.Length < _scanned || !TailStillMatches(text)) Reset();
            while (_next < text.Length)
            {
                var nl = text.IndexOf('\n', _next);
                if (nl < 0) break; // 末行还没收完，留到下一帧
                var line = text.AsSpan(_next, nl - _next);
                var trimmed = line.TrimStart();
                if (trimmed.Length >= 3 && trimmed[0] == '`' && trimmed[1] == '`' && trimmed[2] == '`')
                {
                    _inFence = !_inFence;
                }
                else if (!_inFence && line.Trim().Length == 0)
                {
                    _lastClosedSep = nl;
                }

                _next = nl + 1;
            }

            _scanned = text.Length;
            RememberTail(text);
            // 末尾那行（没有换行收尾的残行，或换行后的隐式空行）同样参与封口判定：
            // 它是空白且不在围栏内时，整段都算已封口。它不写进 _lastClosedSep（下一次追加可能改变它）。
            var closedSep = _lastClosedSep;
            if (!_inFence && text.AsSpan(_next).Trim().Length == 0) closedSep = text.Length;
            if (closedSep < 0) return (0, 0, text.Length);
            if (closedSep >= text.Length - 1) return (text.Length, text.Length, 0);
            return (closedSep, closedSep + 1, text.Length - closedSep - 1);
        }

        private void Reset()
        {
            _next = 0;
            _inFence = false;
            _lastClosedSep = -1;
            _scanned = 0;
            _tailProbe = "";
            _tailProbeAt = 0;
        }

        /// <summary>已扫过的尾部是否还是原样：同长替换（流式里总是发生在尾部）在这里被抓住。</summary>
        private bool TailStillMatches(string text)
        {
            if (_tailProbe.Length == 0) return true;
            if (text.Length < _tailProbeAt + _tailProbe.Length) return false;
            return text.AsSpan(_tailProbeAt, _tailProbe.Length).SequenceEqual(_tailProbe);
        }

        private void RememberTail(string text)
        {
            var len = Math.Min(32, text.Length);
            _tailProbeAt = text.Length - len;
            _tailProbe = text.Substring(_tailProbeAt, len);
        }
    }
}

// ───────────────────────────── 折叠三态 ─────────────────────────────

/// <summary>按工具类型裁剪预览：read 前 5 + `…` + 后 3，execute 前 2 + `… +N lines` + 后 3，其余前 3。</summary>
internal static class FoldPreview
{
    public static string For(string kind, string text) => FoldPreviewContract.For(kind, text);
}

// ───────────────────────────── 思考行 ─────────────────────────────

public sealed partial class ThoughtRow : TranscriptRow, IStreamingRow
{
    /// <summary>流式累积缓冲：结束 / 合并后释放，正文只由 <see cref="Text"/> 持有。</summary>
    private System.Text.StringBuilder? _stream;
    private readonly IncrementalAnsiText _ansi = new();
    private bool _truncated;
    private int _flushed;
    private readonly bool _timed;
    private bool _done;
    private long _accumulatedTicks;
    private DateTime? _startedAt;
    private DateTime? _endedAt;

    /// <summary>
    /// 运行时最新尾部窗口上限：正文触及单行字符上限后，后续分片只进这个有界窗口，
    /// 供运行中的尾部预览使用；<see cref="Text"/> 仍保持「前 96K + 截断标记」不变。
    /// </summary>
    private const int TailWindowChars = 16 * 1024;

    /// <summary>尾部窗口超限时回落到保留量（行首对齐优先），避免每来一片都重建清洗状态。</summary>
    private const int TailTrimKeepChars = 12 * 1024;

    /// <summary>尾部窗口行首对齐的最大回看字符数。</summary>
    private const int TailLineLookbackChars = 512;

    private System.Text.StringBuilder? _tailRaw;
    private IncrementalAnsiText? _tailAnsi;
    private string _tailText = "";
    private bool _tailDirty;

    public ThoughtRow(string text, bool timed = true)
    {
        text = AnsiText.Strip(text);
        if (text.Length > StreamCap.MaxChars)
        {
            SeedTail(text[StreamCap.MaxChars..]);
            text = text[..StreamCap.MaxChars] + StreamCap.Marker;
            _truncated = true;
        }
        _text = text;
        _flushed = text.Length;
        _ansi.Reset(text);
        _timed = timed;
        if (timed) _startedAt = DateTime.UtcNow;
        if (_truncated) FlushTail();
    }

    /// <inheritdoc />
    public void AppendStreaming(string chunk)
    {
        // 已结束的行被迟到的分片续写：从 Text 重建缓冲，接在已有正文后面。
        if (_stream is null)
        {
            _stream = new System.Text.StringBuilder(Text.Length + 64);
            _stream.Append(Text);
            _flushed = _stream.Length;
            _ansi.Reset(Text);
        }
        if (_truncated)
        {
            AppendTail(chunk);
            return;
        }
        var room = StreamCap.MaxChars - _stream.Length;
        if (chunk.Length <= room)
        {
            _stream.Append(chunk);
            return;
        }
        if (room > 0)
        {
            _stream.Append(chunk, 0, room);
            AppendTail(chunk[room..]);
        }
        else
        {
            AppendTail(chunk);
        }
        _truncated = true;
        _stream.Append(StreamCap.Marker);
    }

    /// <inheritdoc />
    public void FlushStreaming()
    {
        var tailChanged = FlushTail();
        if (_stream is { } stream && stream.Length != _flushed)
        {
            _flushed = stream.Length;
            var text = _ansi.Update(stream, Text);
            // 同长不代表同内容：ANSI 序列跨片补齐、截断标记替换都会得到等长的新串，
            // 按长度提前返回会把这一片丢掉（界面停在旧文本上，收尾时才跳一下）。
            if (text is not null)
            {
                _fenceAppendPending = true;
                Text = text;
            }
        }
        if (tailChanged) NotifyPreviewChanged();
    }

    /// <inheritdoc />
    public void EndStreaming()
    {
        if (_stream is null) return;
        FlushStreaming();
        _stream = null;
        _flushed = 0;
    }

    /// <summary>把已截断正文的尾部（或续写分片）记进运行时最新窗口。</summary>
    private void AppendTail(string chunk)
    {
        if (chunk.Length == 0) return;
        if (chunk.Length > TailWindowChars)
        {
            // 单一片就超出窗口：只保留最后一段，旧内容与清洗状态一并丢弃。
            var start = chunk.Length - TailTrimKeepChars;
            var nextLine = chunk.IndexOf('\n', start);
            if (nextLine >= 0 && nextLine - start <= TailLineLookbackChars) start = nextLine + 1;
            _tailRaw?.Clear();
            _tailAnsi = null;
            _tailText = "";
            _previewMarkdown = null;
            chunk = chunk[start..];
        }
        _tailRaw ??= new System.Text.StringBuilder(TailWindowChars + 64);
        _tailRaw.Append(chunk);
        if (_tailRaw.Length > TailWindowChars) TrimTail();
        _tailDirty = true;
    }

    /// <summary>用已清洗的文本重置尾部窗口（构造截断 / 合并吸收用）。</summary>
    private void SeedTail(string text)
    {
        if (text.Length == 0) return;
        _tailRaw = null;
        _tailAnsi = null;
        _tailText = "";
        AppendTail(text);
    }

    private void TrimTail()
    {
        if (_tailRaw is not { } raw) return;
        var drop = raw.Length - TailTrimKeepChars;
        if (drop <= 0) return;
        var window = Math.Min(raw.Length - drop, TailLineLookbackChars);
        var nextLine = raw.ToString(drop, window).IndexOf('\n');
        var start = nextLine >= 0 ? drop + nextLine + 1 : drop;
        raw.Remove(0, start);
        _tailAnsi = null;
        _tailText = "";
        _previewMarkdown = null;
    }

    /// <summary>增量清洗尾部窗口；返回预览源是否有变化。</summary>
    private bool FlushTail()
    {
        if (!_tailDirty || _tailRaw is not { } raw) return false;
        _tailDirty = false;
        if (_tailAnsi is null)
        {
            _tailAnsi = new IncrementalAnsiText();
            _tailAnsi.Reset("");
            _tailText = "";
        }
        var next = _tailAnsi.Update(raw, _tailText);
        if (string.Equals(next, _tailText, StringComparison.Ordinal)) return false;
        _tailText = next ?? "";
        _previewMarkdown = null;
        return true;
    }

    private void ClearTail()
    {
        _tailRaw = null;
        _tailAnsi = null;
        _tailText = "";
        _tailDirty = false;
        _previewMarkdown = null;
    }

    private void NotifyPreviewChanged()
    {
        OnPropertyChanged(nameof(PreviewMarkdown));
        OnPropertyChanged(nameof(DisplayMarkdown));
    }

    [ObservableProperty]
    private string _text;

    public override int EstimatedChars => Text.Length;

    /// <summary>折叠三态：运行中默认 Preview（尾部 3 行），结束后未手动切换则收起。</summary>
    [ObservableProperty]
    private FoldMode _foldMode = FoldMode.Preview;

    public bool IsExpanded => FoldMode == FoldMode.Expanded;

    public bool IsPreview => FoldMode == FoldMode.Preview;

    public bool IsCollapsed => FoldMode == FoldMode.Collapsed;

    /// <summary>
    /// 会话流里是否画这一行：思考始终占自己的时序位置（折叠态收成一行头），
    /// 不再被相邻工具组吞并。保留属性供模板与探针绑定。
    /// </summary>
    public bool IsVisibleInTranscript => true;

    [ObservableProperty]
    private bool _isRunning = true;

    public override string Kind => "think";

    public override bool Spine => true;

    public override string Role => "thought";

    public override RowSnapshot? Snapshot() => new()
    {
        Kind = RowSnapshotKind.Thought,
        Seq = Seq,
        Text = Text,
        FoldMode = FoldMode,
        Chars = EstimatedChars,
    };

    /// <summary>思考时长（秒）；回放的行没有起止台账，返回 null，不补造时长。</summary>
    public double? DurationSeconds
    {
        get
        {
            if (!_timed) return null;
            if (!IsRunning && _endedAt is null && _accumulatedTicks == 0) return null;
            var ticks = _accumulatedTicks;
            if (IsRunning && _startedAt is { } start)
                ticks += Math.Max(0, (DateTime.UtcNow - start).Ticks);
            return TimeSpan.FromTicks(Math.Max(0, ticks)).TotalSeconds;
        }
    }

    /// <summary>把当前运行时段计入累计时长；运行中的思考在正文 / 工具边界冻结。</summary>
    private void BankElapsed()
    {
        if (!_timed || _startedAt is not { } start) return;
        _accumulatedTicks += Math.Max(0, (DateTime.UtcNow - start).Ticks);
        _startedAt = null;
    }

    /// <summary>
    /// 结束思考段（正文开始 / 工具调用 / 回合结束都会收束当前行）。
    /// <paramref name="sticky"/> 是会话级结束态：默认 Collapsed，Ctrl+E 展开后为 Expanded。
    /// 已结束的行不会再被 MarkDone 改写；后续到达的思考分片由 AppendThought 并入同一行。
    /// </summary>
    public void MarkDone(FoldMode sticky = FoldMode.Collapsed)
    {
        if (_done) return;
        _done = true;
        BankElapsed();
        _endedAt = DateTime.UtcNow;
        IsRunning = false;
        // 结束的这一段不再追加：落盘分片并释放累积缓冲，正文只留 Text 一份。
        // 后续迟到分片会经过 AppendStreaming 从 Text 重建缓冲。
        EndStreaming();
        // 尾部窗口只服务运行中的预览；结束时释放，预览回落到 Text 的既有切片。
        ClearTail();
        // Grok finish_running_with_time：已展开的保持，其余套用粘性思考态（默认忽略手动折叠）。
        FoldMode = FoldContract.AfterThoughtDone(FoldMode, sticky);
        OnPropertyChanged(nameof(HeadText));
    }

    /// <summary>
    /// 同一段内正文开始时的冻结：停止计时与运行态，但保留段落身份等待后续思考续航；
    /// 时长按累计口径记账，正文 / 工具间隔不计入。结束态套用会话粘性折叠档。
    /// </summary>
    public void Pause(FoldMode sticky = FoldMode.Collapsed)
    {
        if (!IsRunning) return;
        BankElapsed();
        if (_timed) _endedAt = DateTime.UtcNow;
        IsRunning = false;
        EndStreaming();
        ClearTail();
        FoldMode = FoldContract.AfterThoughtDone(FoldMode, sticky);
        OnPropertyChanged(nameof(HeadText));
    }

    /// <summary>
    /// 把紧邻的后一段思考并入本行（两条工具调用之间最多一条思考）：
    /// 正文按到达顺序拼接，运行态取并集，时长覆盖两段的起止。
    /// </summary>
    public void Absorb(ThoughtRow next)
    {
        if (ReferenceEquals(this, next)) return;
        next.EndStreaming();
        next.FlushTail();
        FlushTail();
        var leftWasTruncated = _truncated;
        var leftText = Text;
        var merged = leftText + next.Text;
        if (merged.Length > StreamCap.MaxChars)
        {
            merged = merged[..StreamCap.MaxChars] + StreamCap.Marker;
            _truncated = true;
        }
        Text = merged;
        _ansi.Reset(merged);
        // 合并后的 Text 是权威正文：缓冲直接丢掉，下次追加再从 Text 重建。
        _stream = null;
        _flushed = 0;
        // 尾部窗口接续两段的尾部（已截断的一侧取它自己的窗口），
        // 保证合并刚跨过上限、或任一侧早已截断时，运行态预览仍是合并后的最新内容。
        if (_truncated || next._truncated)
        {
            var leftTail = leftWasTruncated ? _tailText : leftText;
            var rightTail = next._truncated ? next._tailText : next.Text;
            ClearTail();
            SeedTail(string.Concat(leftTail, rightTail));
            FlushTail();
        }
        if (next._startedAt is { } nextStart && (_startedAt is null || nextStart < _startedAt))
            _startedAt = nextStart;
        if (next._endedAt is { } nextEnd && (_endedAt is null || nextEnd > _endedAt))
            _endedAt = nextEnd;
        _accumulatedTicks += next._accumulatedTicks;
        if (next.IsRunning)
        {
            IsRunning = true;
            _endedAt = null;
            _done = false;
            if (FoldMode == FoldMode.Collapsed) FoldMode = FoldMode.Preview;
        }
        OnPropertyChanged(nameof(HeadText));
        if (_truncated) NotifyPreviewChanged();
    }

    /// <summary>新分片并入已结束的行时恢复运行态：表头回到「思考中」，收尾时重新计时。</summary>
    public void Resume()
    {
        if (IsRunning) return;
        IsRunning = true;
        _done = false;
        _endedAt = null;
        if (_timed) _startedAt = DateTime.UtcNow;
        // 运行中的思考回到尾部预览：收起态会把正文藏起来，实时分片就看不见了。
        if (FoldMode == FoldMode.Collapsed) FoldMode = FoldMode.Preview;
        OnPropertyChanged(nameof(HeadText));
    }

    /// <summary>表头下的正文：尾部预览与展开共用同一个 Markdown 控件（TailClipHost 负责裁切）。</summary>
    public bool ShowThoughtBody => FoldMode != FoldMode.Collapsed;

    private const int PreviewSliceChars = 16 * 1024;
    private const int PreviewSliceMaxFallbackChars = 32 * 1024;
    private const int PreviewStructuralLookbackChars = 4 * 1024;
    private const int PreviewFenceLookbackChars = 8 * 1024;
    private const int PreviewTableHeaderLookbackChars = 8 * 1024;
    private string? _previewMarkdown;
    private int _fenceCompletePos;
    private int _fenceTextLength;
    private bool _fenceIn;
    private char _fenceChar;
    private int _fenceOpenStart = -1;
    private bool _fenceAppendPending;
    private bool _fenceReset;

    internal long PreviewFenceScanCharsForTest { get; private set; }

    /// <summary>交给 MarkdownBlock 的正文：折叠 / 预览态只整形尾部切片，展开态始终用完整 Text。</summary>
    public string DisplayMarkdown => IsPreview ? PreviewMarkdown : Text;

    /// <summary>尾部 Markdown 切片；懒构建并缓存，Text 变化时由 OnTextChanged 失效。</summary>
    public string PreviewMarkdown
    {
        get
        {
            if (_previewMarkdown is { } cached) return cached;
            var source = IsPreview && _truncated && _tailText.Length > 0 ? _tailText : Text;
            _previewMarkdown = BuildPreviewMarkdown(source);
            return _previewMarkdown;
        }
    }

    /// <summary>
    /// 取尾部约 16K 字符：起点只对齐 4K 内的空行段落边界，超出预算就落到下一行行首；
    /// 落在未闭合 ``` / ~~~ 内时回退开栏，开栏超过 8K 则回落全文；
    /// 列表 / 引用只回退 4K 内的同类行首，表格必须回到 8K 内的表头。
    /// 回退后超过 32K、或不足 4 个换行时回落完整 Text。
    /// </summary>
    private string BuildPreviewMarkdown(string text)
    {
        if (text.Length <= PreviewSliceChars) return text;
        var start = text.Length - PreviewSliceChars;

        // 回退预算与结构回退共用 4K：否则长列表里没有空行时会被拉回整个列表之前的边界。
        var back = text.LastIndexOf("\n\n", start, StringComparison.Ordinal);
        var forward = text.IndexOf("\n\n", start, StringComparison.Ordinal);
        var backStart = back >= 0 && start - back - 2 <= PreviewStructuralLookbackChars ? back + 2 : -1;
        var forwardStart = forward >= 0 && forward + 2 - start <= PreviewStructuralLookbackChars ? forward + 2 : -1;
        if (backStart >= 0 && forwardStart >= 0)
            start = start - backStart <= forwardStart - start ? backStart : forwardStart;
        else if (backStart >= 0)
            start = backStart;
        else if (forwardStart >= 0)
            start = forwardStart;
        else
        {
            // 没有 4K 内的空行边界：从下一行行首起，避免从半行中间起渲染。
            var nextLine = text.IndexOf('\n', start);
            if (nextLine < 0) return text;
            start = nextLine + 1;
        }

        if (IsInsideFence(text, start, out var fenceStart))
        {
            if (start - fenceStart > PreviewFenceLookbackChars) return text;
            start = fenceStart;
        }
        if (!AlignStructuralStart(text, start, out var aligned)) return text;
        start = Math.Max(0, aligned);

        if (text.Length - start > PreviewSliceMaxFallbackChars) return text;
        var newlines = 0;
        for (var i = start; i < text.Length; i++)
            if (text[i] == '\n') newlines++;
        if (newlines < 4) return text;
        return text[start..];
    }

    /// <summary>start 之前最后一个行首围栏是否仍未闭合；``` 与 ~~~ 分开配对，返回开栏行首位置。</summary>
    private bool IsInsideFence(string text, int position, out int fenceStart)
    {
        if (_fenceReset || position < _fenceCompletePos || text.Length < _fenceTextLength)
        {
            _fenceReset = false;
            _fenceCompletePos = 0;
            _fenceIn = false;
            _fenceChar = '\0';
            _fenceOpenStart = -1;
        }
        _fenceTextLength = text.Length;
        var inFence = _fenceIn;
        var fenceChar = _fenceChar;
        var openStart = _fenceOpenStart;
        var lineStart = _fenceCompletePos;
        while (lineStart < position)
        {
            var nl = text.IndexOf('\n', lineStart);
            var lineEnd = nl < 0 ? text.Length : nl;
            PreviewFenceScanCharsForTest += Math.Min(lineEnd, position) - lineStart;
            var marker = FenceChar(text, lineStart, Math.Min(lineEnd, position));
            if (marker != '\0')
            {
                if (!inFence)
                {
                    inFence = true;
                    fenceChar = marker;
                    openStart = lineStart;
                }
                else if (marker == fenceChar)
                {
                    inFence = false;
                    fenceChar = '\0';
                }
            }
            if (nl >= 0 && nl < position)
            {
                _fenceCompletePos = nl + 1;
                _fenceIn = inFence;
                _fenceChar = fenceChar;
                _fenceOpenStart = openStart;
                lineStart = nl + 1;
                continue;
            }
            break;
        }
        fenceStart = openStart;
        return inFence;
    }

    /// <summary>行首是否是 ``` 或 ~~~ 围栏；返回围栏字符，否则 '\0'。</summary>
    private static char FenceChar(string text, int start, int end)
    {
        var i = start;
        while (i < end && (text[i] == ' ' || text[i] == '\t')) i++;
        if (i + 2 >= end) return '\0';
        var c = text[i];
        return c is '`' or '~' && text[i + 1] == c && text[i + 2] == c ? c : '\0';
    }

    private enum StructuralKind
    {
        None,
        UnorderedList,
        OrderedList,
        Quote,
        Table,
    }

    /// <summary>
    /// 列表 / 引用只回退 4K 内最近的同类行首；起点已在条目行首时不再拉回整块。
    /// 表格必须回到 8K 内的表头，否则返回 false 让调用方回落完整 Text。
    /// </summary>
    private static bool AlignStructuralStart(string text, int position, out int aligned)
    {
        aligned = Math.Clamp(position, 0, text.Length);
        var kind = StructuralKindOf(text, aligned);
        if (kind == StructuralKind.None) return true;

        if (kind == StructuralKind.Table)
        {
            var header = aligned;
            while (true)
            {
                var previous = PreviousLineStart(text, header);
                if (previous < 0 || StructuralKindOf(text, previous) != StructuralKind.Table) break;
                header = previous;
            }
            if (aligned - header > PreviewTableHeaderLookbackChars) return false;
            aligned = header;
            return true;
        }

        var scan = aligned;
        while (scan >= 0 && aligned - scan <= PreviewStructuralLookbackChars)
        {
            if (StructuralKindOf(text, scan) == kind)
            {
                aligned = scan;
                return true;
            }
            scan = PreviousLineStart(text, scan);
        }
        return true;
    }

    private static int PreviousLineStart(string text, int lineStart)
    {
        if (lineStart <= 0) return -1;
        var i = lineStart - 1;
        if (i >= 0 && text[i] == '\n') i--;
        while (i >= 0 && text[i] != '\n') i--;
        return i + 1;
    }

    private static StructuralKind StructuralKindOf(string text, int lineStart)
    {
        if (lineStart >= text.Length) return StructuralKind.None;
        var end = text.IndexOf('\n', lineStart);
        if (end < 0) end = text.Length;
        var i = lineStart;
        while (i < end && (text[i] == ' ' || text[i] == '\t')) i++;
        if (i >= end) return StructuralKind.None;
        if (text[i] == '>') return StructuralKind.Quote;
        if (text[i] == '|') return StructuralKind.Table;
        if ((text[i] is '-' or '*' or '+') && i + 1 < end && (text[i + 1] is ' ' or '\t'))
            return StructuralKind.UnorderedList;
        var digitStart = i;
        while (i < end && text[i] is >= '0' and <= '9') i++;
        if (i > digitStart && i + 1 < end && (text[i] is '.' or ')') && (text[i + 1] is ' ' or '\t'))
            return StructuralKind.OrderedList;
        return StructuralKind.None;
    }

    public string HeadText => IsRunning
        ? "Thinking"
        : DurationSeconds is { } seconds
            ? $"Thinking {seconds:0}s"
            : "Thinking";

    [RelayCommand]
    private void Toggle() => CycleFold();

    /// <summary>单次切换：按思考自己的运行态走 Grok 的 next_fold_mode。</summary>
    public void CycleFold()
    {
        FoldMode = FoldContract.NextThought(FoldMode, IsRunning);
    }

    /// <summary>全局 Ctrl+E：展开 / 收起全部思考。</summary>
    public void SetFoldMode(FoldMode mode)
    {
        FoldMode = mode;
    }

    /// <summary>h / Left 的收起目标：运行中收成尾部预览，结束后收成单行（Grok 的 collapse_mode）。</summary>
    public FoldMode CollapseTarget() => FoldContract.ThoughtCollapseTarget(IsRunning);

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(HeadText));

    partial void OnTextChanged(string value)
    {
        _previewMarkdown = null;
        if (_fenceAppendPending)
        {
            _fenceAppendPending = false;
            if (value.Length < _fenceTextLength) _fenceReset = true;
        }
        else
        {
            _fenceReset = true;
        }
        OnPropertyChanged(nameof(PreviewMarkdown));
        OnPropertyChanged(nameof(DisplayMarkdown));
    }

    partial void OnFoldModeChanged(FoldMode value)
    {
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(IsPreview));
        OnPropertyChanged(nameof(IsCollapsed));
        OnPropertyChanged(nameof(ShowThoughtBody));
        OnPropertyChanged(nameof(DisplayMarkdown));
    }
}

// ───────────────────────────── 工具行 ─────────────────────────────

public sealed partial class ToolSection : ObservableObject
{
    /// <summary>JSON 探针的正文上限：再大就不解析缩进树（正文走原始文本）。</summary>
    private const int JsonProbeMaxChars = 256 * 1024;

    public ToolSection(string label, string kind, string body, string? imagePath = null)
    {
        Label = label;
        Kind = kind;
        _body = body;
        _imagePath = imagePath;
        _isJson = LooksLikeJson(body);
    }

    /// <summary>缩略图只在段可见（所属工具行展开）时解码：回放 2.4 万条更新时绝大多数行折叠，
    /// 提前解码 82 张内嵌图会让原生提交多出上百 MB。解码不占 UI 线程（G4）。</summary>
    public void EnsureThumbnail()
    {
        if (_thumbnailRequested || _discarded) return;
        _thumbnailRequested = true;
        _ = LoadImageAsync(_imagePath, Body);
    }

    public string Label { get; private set; }
    public string Kind { get; }

    /// <summary>原始 JSON 正文（MCP 信封等）：详情可在结构化视图与 raw 之间切换，不占常用/折叠路径。</summary>
    private string? _rawBody;
    private bool _showRaw;

    public bool HasRawBody => _rawBody is { Length: > 0 };

    public string? RawBody => _rawBody;

    public bool ShowRaw => _showRaw && HasRawBody;

    public void SetLabel(string label)
    {
        if (string.Equals(Label, label, StringComparison.Ordinal)) return;
        Label = label;
        OnPropertyChanged(nameof(Label));
    }

    public void SetRawBody(string? rawBody)
    {
        var next = string.IsNullOrEmpty(rawBody) ? null : rawBody;
        if (string.Equals(_rawBody, next, StringComparison.Ordinal)) return;
        _rawBody = next;
        if (_rawBody is null) _showRaw = false;
        OnPropertyChanged(nameof(HasRawBody));
        OnPropertyChanged(nameof(ShowRaw));
        OnPropertyChanged(nameof(ShowJsonTree));
        RefreshJson();
        NotifyBodyChanged();
    }

    [RelayCommand]
    private void ToggleRaw()
    {
        if (!HasRawBody) return;
        _showRaw = !_showRaw;
        RefreshJson();
        NotifyBodyChanged();
        OnPropertyChanged(nameof(ShowRaw));
        OnPropertyChanged(nameof(ShowJsonTree));
    }

    /// <summary>图片段的本地路径（预算裁剪时随快照保留；正文段为 null）。</summary>
    public string? ImagePath => _imagePath;

    private readonly string? _imagePath;
    private bool _thumbnailRequested;
    private bool _discarded;

    /// <summary>独立正文（与全文无关的段：输入 / diff / 说明）。</summary>
    private string _body = "";

    /// <summary>区间正文的来源（工具全文）；非 null 时 <see cref="Body"/> 从它切片。</summary>
    private string? _bodySource;
    private int _bodyOffset;
    private int _bodyLength;

    /// <summary>区间正文后的固定提示（内联截断说明）：不占源正文，读取时拼接。</summary>
    private string _bodySuffix = "";

    /// <summary>
    /// 区间正文的绑定缓存：<c>JsonTree</c> / <c>CodeText</c> 会各读一次 <see cref="Body"/>，
    /// 不缓存就会为每条更新各分配一份 64K 以上的 LOH 字符串。
    /// 只在绑定读取时写入；JSON 判定走不缓存的 <see cref="MaterializeBody"/>，折叠行不常驻副本。
    /// 源串不可变，换区间 / 换正文时置空即可。
    /// </summary>
    private string? _bodyView;

    /// <summary>
    /// 正文：工具输出随 <c>tool_call_update</c> 增长，原地换值即可，
    /// 不再整段替换段对象（那会重建详情容器、滚动位置归零，并重复解析 JSON）。
    /// 输出段只保存相对全文的区间，不复制一份内联前缀（M3）。
    /// </summary>
    public string Body
    {
        get
        {
            if (ShowRaw) return _rawBody!;
            if (_bodySource is null) return _body;
            // 只有绑定读取才写缓存：JSON 判定走不进缓存的 MaterializeBody，
            // 否则折叠状态的大 JSON 行也会常驻一份 ≤64K 内联副本（M3 要省的正是这份）。
            return _bodyView ??= MaterializeBody();
        }
    }

    /// <summary>按当前区间切出正文；截断到源串剩余长度，区间后接固定说明。</summary>
    private string MaterializeBody()
    {
        if (ShowRaw) return _rawBody ?? "";
        if (_bodySource is not { } source) return _body;
        var available = Math.Max(0, source.Length - _bodyOffset);
        var length = Math.Min(_bodyLength, available);
        if (length <= 0) return _bodySuffix;
        return _bodySuffix.Length == 0
            ? source.Substring(_bodyOffset, length)
            : string.Concat(source.AsSpan(_bodyOffset, length), _bodySuffix);
    }

    /// <summary>正文的字符数（不物化区间正文）。</summary>
    public int BodyLength
    {
        get
        {
            if (ShowRaw) return _rawBody!.Length;
            if (_bodySource is not { } source) return _body.Length;
            var available = Math.Max(0, source.Length - _bodyOffset);
            return Math.Min(_bodyLength, available) + _bodySuffix.Length;
        }
    }

    /// <summary>
    /// 把正文换成一个区间：输出段与全文共用同一份字符串，64K 内联前缀不再复制。
    /// <paramref name="suffix"/> 是区间之后固定显示的说明（例如内联截断提示）。
    /// </summary>
    public void SetBodySlice(string source, int offset, int length, string suffix = "")
    {
        if (_bodySource is not null && ReferenceEquals(_bodySource, source)
            && _bodyOffset == offset && _bodyLength == length
            && string.Equals(_bodySuffix, suffix, StringComparison.Ordinal))
        {
            return;
        }
        _bodySource = source;
        _bodyOffset = Math.Max(0, offset);
        _bodyLength = Math.Max(0, length);
        _bodySuffix = suffix;
        _body = "";
        _bodyView = null;
        RefreshJson();
        NotifyBodyChanged();
    }

    /// <summary>正文是完整 JSON 对象 / 数组（V2.10）：详情改走缩进树，不再铺原始大括号文本。</summary>
    [ObservableProperty]
    private bool _isJson;

    public bool HasBody => BodyLength > 0;

    /// <summary>非 JSON 正文或 Raw JSON 视图交给 <c>CodeText</c>；结构化 JSON 由 <c>JsonTree</c> 渲染。</summary>
    public bool ShowRawBody => HasBody && (ShowRaw || !IsJson);

    /// <summary>结构化 JSON 树只在非 Raw 视图显示，Raw 切换后原样展示信封 JSON 文本。</summary>
    public bool ShowJsonTree => IsJson && !ShowRaw;

    /// <summary>退出 JSON 时再做整段确认的正文上限：超过它只做 O(尾) 检查。</summary>
    private const int JsonExitProbeMaxChars = 64 * 1024;

    /// <summary>换一段独立正文（输入 / diff / 说明）。JSON 判定双向维护：正文可能先以完整 JSON 出现，
    /// 再随追加变成「JSON + 其他文本」，只做 false→true 会让详情停在 JSON 树里。
    /// 退出判定先看尾部闭合符（O(尾)），小正文再整段解析确认；大正文每片全解析会反噬。</summary>
    public void UpdateBody(string body)
    {
        if (_bodySource is null && string.Equals(_body, body, StringComparison.Ordinal)) return;
        _bodySource = null;
        _bodyOffset = 0;
        _bodyLength = 0;
        _bodySuffix = "";
        _body = body;
        _bodyView = null;
        RefreshJson();
        NotifyBodyChanged();
    }

    /// <summary>
    /// JSON 判定：首尾闭合符用区间扫描，整段解析只在上限内做，探测路径不写 <see cref="_bodyView"/>。
    /// 区间被截断（没到源串末尾或自带说明）时尾部字符落在 token 中间，不能据此判定退出：
    /// 那样每次更新都会在 true / false 之间翻转，落盘改挂前缀后更是只能停在 false。
    /// </summary>
    private void RefreshJson()
    {
        var length = BodyLength;
        if (length == 0)
        {
            IsJson = false;
            return;
        }
        // 落盘后段挂的是独立内联前缀（截断说明接在末尾），同样算截断正文。
        var truncated = _bodySuffix.Length > 0
            || (_bodySource is { } s
                ? _bodyOffset + _bodyLength < s.Length
                : _body.EndsWith(ToolRow.InlineTruncationNote, StringComparison.Ordinal));
        var head = FirstVisibleChar();
        var tail = LastVisibleChar();
        if (IsJson)
        {
            if (!truncated && (head is not ('{' or '[') || tail is '\0' or not ('}' or ']')))
            {
                IsJson = false;
            }
            // 未截断正文按 64K 复查；截断正文没有可信的尾部闭合符，改用解析预算（256K）内的
            // 整段确认——内联上限加尾注会比 64K 多出千余字符，不能靠这点余量。
            else if (length <= (truncated ? JsonProbeMaxChars : JsonExitProbeMaxChars)
                && !LooksLikeJson(MaterializeBody()))
            {
                // 闭合符对得上也可能已经不是一份文档：`{...}{...}`、括号不配对。
                IsJson = false;
            }
            return;
        }
        // 首字符不是括号的正文（执行日志等）不物化整段去解析：流式更新期每次都切一份 64K 会反噬。
        // 结尾不做闭合符判定：内联段按 64K 截断，末尾常带截断标记，由 LooksLikeJson 自己修补。
        if (length <= JsonProbeMaxChars && head is ('{' or '[') && LooksLikeJson(MaterializeBody()))
        {
            IsJson = true;
        }
    }

    /// <summary>正文第一个非空白字符；区间正文只扫区间首部，不复制全文。</summary>
    private char FirstVisibleChar()
    {
        if (ShowRaw)
        {
            var span = _rawBody.AsSpan().TrimStart();
            return span.Length == 0 ? '\0' : span[0];
        }
        if (_bodySource is not { } source)
        {
            var span = _body.AsSpan().TrimStart();
            return span.Length == 0 ? '\0' : span[0];
        }
        var end = Math.Min(_bodyOffset + _bodyLength, source.Length);
        for (var i = Math.Max(0, _bodyOffset); i < end; i++)
            if (!char.IsWhiteSpace(source[i])) return source[i];
        return '\0';
    }

    /// <summary>正文最后一个非空白字符；区间正文只扫区间尾部，不复制全文。</summary>
    private char LastVisibleChar()
    {
        if (ShowRaw)
        {
            var span = _rawBody.AsSpan().TrimEnd();
            return span.Length == 0 ? '\0' : span[^1];
        }
        if (_bodySource is not { } source)
        {
            var span = _body.AsSpan().TrimEnd();
            return span.Length == 0 ? '\0' : span[^1];
        }
        var end = Math.Min(_bodyOffset + _bodyLength, source.Length);
        for (var i = end - 1; i >= _bodyOffset; i--)
            if (!char.IsWhiteSpace(source[i])) return source[i];
        return '\0';
    }

    private void NotifyBodyChanged()
    {
        OnPropertyChanged(nameof(Body));
        OnPropertyChanged(nameof(BodyLength));
        OnPropertyChanged(nameof(HasBody));
        OnPropertyChanged(nameof(ShowRawBody));
    }

    partial void OnIsJsonChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowRawBody));
        OnPropertyChanged(nameof(ShowJsonTree));
    }

    /// <summary>工具输出里的图片（V3.6）：先看本地文件，再看正文里的 data URI。</summary>
    [ObservableProperty]
    private UiImage? _image;

    public bool HasImage => Image is not null;

    /// <summary>行被丢弃时释放解码后的缩略图。</summary>
    public void DisposeImage()
    {
        _discarded = true;
        _thumbnailRequested = false;
        var image = Image;
        Image = null;
        image?.Dispose();
    }

    /// <summary>工具行缩略图：走有界解码管道，失败只影响缩略图（G4 / G8）。</summary>
    private async Task LoadImageAsync(string? path, string body)
    {
        if (Environment.GetEnvironmentVariable("COAX_AB_NO_TOOL_IMAGE") == "1") return;
        try
        {
            if (path is { Length: > 0 } && RemoteFs.TryFileInfo(path, out _, out _, out _)
                && AgentContentPolicy.IsImageExtension(path))
            {
                if (!AgentContentPolicy.AllowImagePath(path, null, out var why))
                {
                    Coax.Desktop.Services.StartTrace.Mark($"tool.image.reject '{why}'");
                    return;
                }
                var bitmap = await ImageDecoder.DecodeToWidthAsync(
                    path, AgentContentPolicy.ToolThumbnailWidth).ConfigureAwait(true);
                if (bitmap is null) return;
                if (_discarded) bitmap.Dispose();
                else Image = UiImage.Wrap(bitmap);
                return;
            }

            const string mark = "data:image/";
            var at = body.IndexOf(mark, StringComparison.Ordinal);
            // 超大正文（整段 base64）不在这里解码：缩略图收益小于一次性内存峰值。
            if (at < 0 || body.Length > 8_000_000) return;
            var comma = body.IndexOf(',', at);
            if (comma < 0) return;
            var rest = body[(comma + 1)..];
            var end = rest.IndexOfAny(['"', ')', ']', ' ', '\n', '\r']);
            var b64 = end > 0 ? rest[..end] : rest;
            var decoded = await Task.Run(() => ImageDecoder.DecodeBase64(
                b64, AgentContentPolicy.ToolThumbnailWidth)).ConfigureAwait(true);
            if (decoded is null) return;
            if (_discarded) decoded.Dispose();
            else Image = UiImage.Wrap(decoded);
        }
        catch (Exception)
        {
            // 图片解码失败只影响缩略图，正文照常显示。
        }
    }

    /// <summary>只认完整对象 / 数组：散落的 token 集合不能当 JSON 卡渲染。</summary>
    private static bool LooksLikeJson(string body)
    {
        if (body.Length > JsonProbeMaxChars) return false;
        return Coax.Desktop.Controls.JsonText.TryParse(body, out _, out _);
    }

    /// <summary>工具行按路径补图片段的判定（V3.6）。</summary>
    internal static bool LooksLikeImage(string path) => AgentContentPolicy.IsImageExtension(path);
}

public sealed partial class ToolRow : TranscriptRow
{
    public ToolRow(string callId, string name, string kind, string title)
    {
        CallId = callId;
        Name = name;
        _kindTag = string.IsNullOrWhiteSpace(kind) ? "other" : kind;
        _title = title;
        // 默认密度（compact-all-grouped）下编辑与其它工具一样以收起态落地：表头一行，需要时再展开。
        // 段只在展开时渲染：展开后才解码缩略图；展开态新增的段同样补一次。
        Sections.CollectionChanged += (_, e) =>
        {
            if (!IsExpanded || e.NewItems is not { } added) return;
            foreach (ToolSection section in added) section.EnsureThumbnail();
        };
    }

    /// <summary>展开时为各段补解码缩略图（幂等）。</summary>
    public void EnsureThumbnails()
    {
        foreach (var section in Sections) section.EnsureThumbnail();
    }

    public string CallId { get; }

    public string Name { get; }

    /// <summary>
    /// 工具语义类别：ACP 的 kind 把 grep / web_search 都归为 search、把 memory_search /
    /// search_tool / task 归为 other，折叠与分组必须按工具名细分（见 <see cref="ToolClassContract"/>）。
    /// </summary>
    public ToolVerb Verb => ToolClassContract.Classify(Name, KindTag);

    /// <summary>折叠状态机与动词组使用的稳定键。</summary>
    public string KindKey => ToolClassContract.Key(Verb);

    /// <summary>预览卡的视觉行上限：与 <see cref="PreviewText"/> 的行预算一致，控件用它兜底夹紧。</summary>
    public int PreviewMaxLines => Verb switch
    {
        ToolVerb.Read or ToolVerb.Skill or ToolVerb.List
            => FoldPreviewContract.ReadHeadLines + FoldPreviewContract.ReadTailLines + 1,
        ToolVerb.Execute
            => FoldPreviewContract.ExecuteHeadLines + FoldPreviewContract.ExecuteTailLines + 1,
        _ => FoldPreviewContract.DefaultHeadLines + 1,
    };

    [ObservableProperty]
    private string _kindTag;

    public override string Kind => KindTag;

    public override bool Spine => true;

    public override string Role => "tool";

    public override RowSnapshot? Snapshot() => new()
    {
        Kind = RowSnapshotKind.Tool,
        Seq = Seq,
        CallId = CallId,
        Name = Name,
        KindTag = KindTag,
        Title = Title,
        Status = Status,
        Path = Path,
        FoldMode = FoldMode,
        Sections = Sections
            .Select(s => new ToolSectionSnapshot(s.Label, s.Kind, s.Body, s.ImagePath, s.RawBody))
            .ToList(),
        OutputPath = _fullOutput.SpilledPath,
        OutputLength = _fullOutput.Length,
        Chars = EstimatedChars,
    };

    /// <summary>复活工具行：按快照记下的落盘路径接管全文文件，预览按需从文件首尾读取。</summary>
    internal void AdoptSpilledOutput(string path, int length)
    {
        _fullOutput.AdoptSpilled(path, length);
        _outputVersion++;
        _outputPreview = "";
        _outputPreviewValid = false;
        _previewSource = null;
        _previewSourceValid = false;
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(PreviewSource));
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(OutputSpilled));
        OnPropertyChanged(nameof(OutputMemoryChars));
        OnPropertyChanged(nameof(HasMoreOutput));
    }

    [ObservableProperty]
    private string _title;

    // MCP 展示状态（服务 · 动作 · 参数摘要 · 结果摘要）：结果帧不带 rawInput 时也要保住标题与摘要。
    private string? _mcpTitleBase;
    private string? _mcpArgumentSummary;
    private string? _mcpResultSummary;
    private string? _mcpServer;
    private string? _mcpTool;
    private string? _mcpAction;

    public bool IsMcpPresentation => _mcpTitleBase is not null;

    internal string? McpServerName => _mcpServer;

    internal string? McpToolName => _mcpTool;

    internal string? McpActionName => _mcpAction;

    internal void SetMcpCall(string baseTitle, string? argumentSummary, string? server, string? tool, string? action)
    {
        if (!string.IsNullOrWhiteSpace(baseTitle)) _mcpTitleBase = baseTitle;
        if (argumentSummary is not null) _mcpArgumentSummary = argumentSummary;
        if (!string.IsNullOrWhiteSpace(server)) _mcpServer = server;
        if (!string.IsNullOrWhiteSpace(tool)) _mcpTool = tool;
        if (!string.IsNullOrWhiteSpace(action)) _mcpAction = action;
        RefreshMcpTitle();
    }

    internal void SetMcpResultSummary(string? summary)
    {
        if (string.Equals(_mcpResultSummary, summary, StringComparison.Ordinal)) return;
        _mcpResultSummary = summary;
        RefreshMcpTitle();
    }

    private void RefreshMcpTitle()
    {
        if (_mcpTitleBase is null) return;
        var title = _mcpTitleBase;
        if (!string.IsNullOrEmpty(_mcpArgumentSummary)) title += " · " + _mcpArgumentSummary;
        if (!string.IsNullOrEmpty(_mcpResultSummary)) title += " · " + _mcpResultSummary;
        if (!string.Equals(Title, title, StringComparison.Ordinal)) Title = title;
    }

    /// <summary>子代理的原始任务描述：进度 / 完成通知只带 id，标题沿用 spawn 的那一句。</summary>
    public string? SubagentDescription { get; set; }

    /// <summary>子代理类型（general-purpose / explore / plan …），用于行尾元信息。</summary>
    public string? SubagentType { get; set; }

    /// <summary>子代理的 child session id（Grok 的 distinct source）：组摘要按子代理去重，重试的多个 attempt 只计一次。</summary>
    public string? SubagentId { get; set; }

    [ObservableProperty]
    private string _status = "in_progress";

    /// <summary>折叠三态：Collapsed → Preview → Expanded（无输出时跳过 Preview）。</summary>
    [ObservableProperty]
    private FoldMode _foldMode = FoldMode.Collapsed;

    public bool IsExpanded => FoldMode == FoldMode.Expanded;

    public bool IsPreview => FoldMode == FoldMode.Preview;

    public bool IsCollapsed => FoldMode == FoldMode.Collapsed;

    /// <summary>完成 / 失败的 400 ms 短高亮（Grok finish flash）。</summary>
    [ObservableProperty]
    private bool _justFinished;

    partial void OnFoldModeChanged(FoldMode value)
    {
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(IsPreview));
        OnPropertyChanged(nameof(IsCollapsed));
        OnPropertyChanged(nameof(VisibleSections));
        if (value == FoldMode.Expanded) EnsureThumbnails();
    }

    partial void OnJustFinishedChanged(bool value) => OnPropertyChanged(nameof(JustFinished));

    /// <summary>
    /// 工具调用的目标路径（nx <c>Lue</c>：<c>locations[0]</c> 优先，其次 rawInput 的
    /// path/file_path/target_file…）。拿到路径且未失败的行在 nx 里是
    /// <c>tool-row--action</c>：整行是按钮，不展开、不画箭头。
    /// </summary>
    [ObservableProperty]
    private string _path = "";

    public ObservableCollection<ToolSection> Sections { get; } = [];

    /// <summary>
    /// 展开态才物化详情段：折叠行的 <c>JsonTree</c> / <c>CodeText</c> / 图片模板若照样创建，
    /// 单条工具行就是十几个控件（每个控件主题 ~65 个 StyleInstance），长会话里会占几百 MB。
    /// </summary>
    public ObservableCollection<ToolSection> VisibleSections => IsExpanded ? Sections : EmptySections;

    private static readonly ObservableCollection<ToolSection> EmptySections = [];

    public override int EstimatedChars
    {
        get
        {
            var chars = Title.Length + Path.Length;
            foreach (var section in Sections) chars += section.BodyLength;
            return chars;
        }
    }

    /// <summary>「输出」段缓存：每次更新原地改正文，不必先扫 <see cref="Sections"/> 再整段替换。</summary>
    public ToolSection? OutputSection { get; set; }

    /// <summary>「修改」段缓存（工具结果里的 diff 块）。</summary>
    public ToolSection? DiffSection { get; set; }

    /// <summary>
    /// 工具输出的全文（超过内联上限的部分也保留）：内存上限内直接持有，更大时落临时文件。
    /// 内联段仍按字符上限裁剪，避免展开一张几 MB 的详情卡；「查看全文 / 复制全文」走 <see cref="ReadFullOutputAsync"/>。
    /// </summary>
    private readonly ToolOutputStore _fullOutput = new();

    /// <summary>输出预览缓存：结果落地时按视觉行预算算一次，绑定读取不再扫全文。</summary>
    private string _outputPreview = "";
    private bool _outputPreviewValid;

    /// <summary>预览的原始正文（未折行），供按控件实际宽度重排的预览控件使用。</summary>
    private string? _previewSource;
    private bool _previewSourceValid;

    /// <summary>全文替换代际：异步预览读盘回来时据此丢弃已被新正文取代的结果。</summary>
    private int _outputVersion;

    /// <summary>Diff 预览缓存：段正文每次更新会换一个 string 实例，按引用失效即可。</summary>
    private string? _diffPreviewSource;
    private string _diffPreview = "";

    public void SetFullOutput(string text)
    {
        _fullOutput.Set(text);
        _outputVersion++;
        // 预览不再常驻 32K 副本：PreviewText / PreviewSource 按需从内存全文或落盘文件取（M3）。
        _previewSource = null;
        _previewSourceValid = false;
        // 折叠推迟到 PreviewText 首次读取：SetFullOutput 在 UI 线程，结果只有
        // ShowsChevron 与探针会读，没必要每条流式更新都折一遍。
        _outputPreviewValid = false;
        OnPropertyChanged(nameof(PreviewSource));
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(ShowsChevron));
        OnPropertyChanged(nameof(HasMoreOutput));
    }

    /// <summary>内联段超过 64K 时的提示：接在区间正文后面，不占全文。</summary>
    public const string InlineTruncationNote = "\n\n…(inline view shows the first 64,000 characters; click View full text for the complete output)";

    /// <summary>
    /// 把输出段正文接到全文上：段只保存区间，64K 内联不再复制一份前缀（M3）。
    /// 段不存在时一并创建，与原来的「输出」段位置一致。
    /// 全文已落盘时（store 只放掉自己那份引用）段改挂独立前缀：
    /// 否则行存活期间整份 8M 级正文都被这个区间钉住，落盘等于没释放。
    /// </summary>
    public void BindOutputBody(string fullText, string? label = null, string? rawBody = null)
    {
        if (_fullOutput.IsSpilled)
        {
            BindOutputBodyCopy(InlineBodyCopy(fullText), label, rawBody);
            return;
        }
        var inlineLength = Math.Min(fullText.Length, SessionRuntime.MaxToolBodyChars);
        var suffix = fullText.Length > SessionRuntime.MaxToolBodyChars ? InlineTruncationNote : "";
        if (OutputSection is { } section)
        {
            section.SetBodySlice(fullText, 0, inlineLength, suffix);
            if (label is not null) section.SetLabel(label);
            section.SetRawBody(rawBody);
            return;
        }
        var created = new ToolSection(label ?? "Output", "output", "");
        created.SetBodySlice(fullText, 0, inlineLength, suffix);
        created.SetRawBody(rawBody);
        OutputSection = created;
        Sections.Add(created);
    }

    /// <summary>MCP 成功但载荷为空时仍给出结果段，避免展开后只剩输入而看不出结果。</summary>
    internal ToolSection EnsureOutputSection(string label, string? rawBody)
    {
        if (OutputSection is { } existing)
        {
            existing.SetLabel(label);
            existing.SetRawBody(rawBody);
            return existing;
        }
        var created = new ToolSection(label, "output", "");
        created.SetRawBody(rawBody);
        OutputSection = created;
        Sections.Add(created);
        return created;
    }

    /// <summary>内联段正文（上限内原样，超出时截断 + 说明）：落盘后段持有的是这份独立正文。</summary>
    private static string InlineBodyCopy(string text)
    {
        var inlineLength = Math.Min(text.Length, SessionRuntime.MaxToolBodyChars);
        var suffix = text.Length > SessionRuntime.MaxToolBodyChars ? InlineTruncationNote : "";
        if (inlineLength == text.Length && suffix.Length == 0) return text;
        return inlineLength == 0 ? suffix : string.Concat(text.AsSpan(0, inlineLength), suffix);
    }

    private void BindOutputBodyCopy(string body, string? label = null, string? rawBody = null)
    {
        if (OutputSection is { } section)
        {
            section.UpdateBody(body);
            if (label is not null) section.SetLabel(label);
            section.SetRawBody(rawBody);
            return;
        }
        var created = new ToolSection(label ?? "Output", "output", body);
        created.SetRawBody(rawBody);
        OutputSection = created;
        Sections.Add(created);
    }

    /// <summary>「查看全文 / 复制全文」异步入口：完整正文（落盘时按需回填），8 M 字符不阻塞 UI 线程。</summary>
    public Task<string> ReadFullOutputAsync(CancellationToken ct = default) => _fullOutput.ReadAsync(ct);

    /// <summary>测试缝：全文存储（供内存用例等待落盘写任务结束）。</summary>
    internal ToolOutputStore FullOutputStoreForTest => _fullOutput;

    /// <summary>
    /// 全文比内联段长说明确实截断过；直接拿全文长度和 64000 上限比，
    /// 避免「全文略超上限、带提示的内联文本反而更长」把「查看全文」入口藏掉。
    /// </summary>
    public bool HasMoreOutput => _fullOutput.Length > SessionRuntime.MaxToolBodyChars;

    /// <summary>折叠态 / 预览态正文：按类型取首尾视觉行（read 5+3、execute 2+3、其余 3）。</summary>
    public string PreviewText
    {
        get
        {
            if (DiffSection?.Body is { } diff)
            {
                // 折叠结果由 ShowsChevron → IsFoldable → HasPreview 在每次属性变更通知后读一次：
                // diff 段正文上限 200K 字符，按引用失效即可保持一次折叠。
                if (!ReferenceEquals(_diffPreviewSource, diff))
                {
                    _diffPreview = FoldPreview.For(KindKey, diff);
                    _diffPreviewSource = diff;
                }
                return _diffPreview;
            }
            if (!_outputPreviewValid)
            {
                // 预览只取首尾视觉行：优先用有界的预览源，不为算预览把落盘全文读回 UI 线程。
                var source = TryBoundedPreviewSource();
                if (source is null)
                {
                    // 绑定可能先读 PreviewText 再读 PreviewSource：这里同样起一次后台加载。
                    if (!_previewSourceLoading)
                    {
                        _previewSourceLoading = true;
                        _ = LoadPreviewSourceAsync();
                    }
                    return "";
                }
                _outputPreview = FoldPreview.For(KindKey, source);
                _outputPreviewValid = true;
            }
            return _outputPreview;
        }
    }

    public bool HasPreview => PreviewText.Length > 0;

    /// <summary>
    /// 预览正文的原始来源（未按列宽折行）。预览卡按控件实际像素宽度重排，
    /// 避免固定列数在系统文字缩放或窗口变窄时把行内容裁成省略号。
    /// </summary>
    public string PreviewSource
    {
        get
        {
            if (DiffSection?.Body is { } diff) return diff;
            // 内存里直接按首尾切片给（不常驻副本）；落盘后走缓存的首尾片段。
            var source = TryBoundedPreviewSource();
            if (source is not null) return source;
            if (!_previewSourceLoading)
            {
                _previewSourceLoading = true;
                _ = LoadPreviewSourceAsync();
            }
            return "";
        }
    }

    /// <summary>
    /// 有界的预览源：内存正文按首尾预算现切（不常驻 32K 副本）；落盘正文取缓存片段。
    /// 落盘写链未完成时返回 null，调用方改走异步读取。
    /// </summary>
    private string? TryBoundedPreviewSource()
    {
        if (_previewSourceValid) return _previewSource ?? "";
        if (!_fullOutput.IsSpilled)
        {
            var text = _fullOutput.InMemoryText;
            return text.Length == 0 ? "" : ToolOutputStore.BuildPreviewSource(text);
        }
        return _fullOutput.TryReadPreviewSource();
    }

    private bool _previewSourceLoading;

    /// <summary>测试缝：后台预览源加载是否仍在进行（内存用例测量前等待落定）。</summary>
    internal bool PreviewSourceLoadingForTest => _previewSourceLoading;

    private async Task LoadPreviewSourceAsync()
    {
        var version = _outputVersion;
        var source = await _fullOutput.ReadPreviewSourceAsync().ConfigureAwait(true);
        _previewSourceLoading = false;
        // 读盘期间又写入过正文：以新源为准，不覆盖。
        if (version != _outputVersion) return;
        _previewSource = ToolOutputStore.BuildPreviewSource(source);
        _previewSourceValid = true;
        OnPropertyChanged(nameof(PreviewSource));
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(HasPreview));
    }

    /// <summary>已缓存预览源的字符数（未缓存为 0）：内存正文的预览是按需切片，不常驻副本。</summary>
    public int PreviewSourceChars => _previewSource?.Length ?? 0;

    /// <summary>完整正文是否已落盘（内存里只留预览片段）。</summary>
    public bool OutputSpilled => _fullOutput.IsSpilled;

    /// <summary>
    /// store 内存段直接持有的字符数（落盘后为 0）。输出段的内联前缀按行的
    /// <see cref="EstimatedChars"/> 计入保留行正文，不在这里重复计。
    /// </summary>
    public int OutputMemoryChars => _fullOutput.InMemoryText.Length;

    /// <summary>
    /// 会话级工具正文合计超过预算时，把本行还留在内存的正文落盘。
    /// 预览片段在落盘时就从内存折好，UI 不需要为这次降级再读一次文件。
    /// 落盘只释放 store 自己那份引用：输出段仍按区间引用全文时先改挂独立前缀，
    /// 否则整份正文在行存活期间无法回收。
    /// </summary>
    public void SpillOutputToDisk()
    {
        if (_fullOutput.IsSpilled) return;
        var text = _fullOutput.InMemoryText;
        if (text.Length == 0) return;
        if (OutputSection is { } section) section.UpdateBody(InlineBodyCopy(text));
        _fullOutput.ForceSpill();
        _outputVersion++;
        _previewSource = null;
        _previewSourceValid = false;
        OnPropertyChanged(nameof(PreviewSource));
        OnPropertyChanged(nameof(OutputSpilled));
        OnPropertyChanged(nameof(OutputMemoryChars));
        OnPropertyChanged(nameof(HasMoreOutput));
    }

    /// <summary>WebSearch 的引用网站（按域名去重）；空时动词组头退回调用次数。仅 WebSearch 行创建。</summary>
    public HashSet<string> Sources => _sources ??= new(StringComparer.OrdinalIgnoreCase);

    private HashSet<string>? _sources;

    /// <summary>
    /// 这条工具结果是否带「引用网站」口径：只有 WebSearch 按网站去重，普通 WebFetch 仍按调用次数
    /// （Grok 的 verb_group.rs 只从 WebSearch 的 citations 收集 sources）。
    /// </summary>
    public bool CollectsWebSources => Verb == ToolVerb.WebSearch;

    /// <summary>段正文变化后重算预览（输出段原地 UpdateBody 不会触发集合变更）。</summary>
    public void RefreshPreview()
    {
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(PreviewSource));
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(PreviewMaxLines));
        OnPropertyChanged(nameof(HasMoreOutput));
        OnPropertyChanged(nameof(IsFoldable));
        OnPropertyChanged(nameof(ShowsChevron));
    }

    /// <summary>打开 Diff 时优先用的整文件写前基线（工具结果 / 最近读取 / 回合快照）。</summary>
    public string? ResultBaseline { get; set; }

    /// <summary>Diff 左栏来源（工具结果 / 最近读取 / 回合快照 / 磁盘），显示在 Diff 面板脚注。</summary>
    public string ResultSource { get; set; } = "";

    /// <summary>读取类工具的目标行范围（1 起算的闭区间）；打开文件时滚动并高亮。</summary>
    public int? StartLine { get; set; }

    public int? EndLine { get; set; }

    /// <summary>「图片」段缓存：路径行只建一次缩略图段。</summary>
    public ToolSection? ImageSection { get; set; }

    /// <summary>按段类型取已有段（段数很少，线性找即可）。</summary>
    public ToolSection? FindSection(string kind)
    {
        foreach (var section in Sections)
            if (section.Kind == kind) return section;
        return null;
    }

    public override void Dispose()
    {
        foreach (var section in Sections) section.DisposeImage();
        // 落盘正文的释放可能要等写线程：放到后台，裁剪路径不为大文件同步等待；
        // 后台任务登记到进程级释放表，异常有诊断记录，应用退出路径有界等待。
        var store = _fullOutput;
        Coax.Acp.ToolOutputReleaseRegistry.Track(Task.Run(store.Dispose), CallId);
        base.Dispose();
    }

    /// <summary>工具调用首次出现的时刻（trajectory 时间线）。</summary>
    public DateTime StartedAt { get; } = DateTime.Now;

    public override string ToString() => Title;

    // ── 状态栏（ChatACP 的 .spine-status 固定右列）──

    // nx ToolStatus（Transcript.tsx 的 `Yw`）按状态原文分派：
    //   completed|done|success|ok → 绿圆勾；error|failed → 红圆叉；
    //   pending|running|in_progress → 旋转 loader；cancelled|canceled|aborted → 弱化圆减号；
    //   其余非空状态直接把原文当文本显示；空状态整栏不画。
    public bool IsRunning => Status is "in_progress" or "pending" or "";

    public bool IsCompleted => Status is "completed" or "done" or "success" or "ok";

    public bool IsFailed => Status is "failed" or "error";

    public bool IsCancelled => Status is "cancelled" or "canceled" or "aborted";

    /// <summary>被新 attempt 接管的旧运行行（Grok 的 finish_running）：保留开始时的描述，停掉运行动画。</summary>
    public bool IsRetired => Status is "superseded";

    public bool IsUnknownStatus =>
        !string.IsNullOrEmpty(Status) && !IsRunning && !IsCompleted && !IsFailed && !IsCancelled && !IsRetired;

    public string StatusText => IsRunning ? "Running"
        : IsFailed ? "Failed"
        : IsCancelled ? "Cancelled"
        : IsCompleted ? "Completed"
        : IsRetired ? ""
        : Status;

    public bool HasSections => Sections.Count > 0;

    // 珠子按类型着色（ChatACP 把 kind 色画在 2px 左边框上，这里画在珠子上）。
    public bool BeadRead => KindTag is "read" or "list";
    public bool BeadSearch => KindTag is "search" or "fetch";
    public bool BeadWrite => KindTag is "edit" or "write";
    public bool BeadExecute => KindTag is "execute" or "delete" or "run";

    partial void OnKindTagChanged(string value)
    {
        OnPropertyChanged(nameof(BeadRead));
        OnPropertyChanged(nameof(BeadSearch));
        OnPropertyChanged(nameof(BeadWrite));
        OnPropertyChanged(nameof(BeadExecute));
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(Verb));
        OnPropertyChanged(nameof(KindKey));
        OnPropertyChanged(nameof(PreviewMaxLines));
        OnPropertyChanged(nameof(IsFoldable));
        OnPropertyChanged(nameof(ShowsChevron));
        OnPropertyChanged(nameof(IsOpenActionRow));
        OnPropertyChanged(nameof(CollectsWebSources));
        // 预览按工具类型取预算：类型晚到时让下一次读取重算（落盘正文也在这里回填一次）。
        _outputPreviewValid = false;
        _diffPreviewSource = null;
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(HasPreview));
        // Grok replace_tool_block：异类替换回到新块的默认态（默认密度下一切工具行都收起）。
        FoldMode = FoldMode.Collapsed;
    }

    public string SummaryLine => $"{KindTag} · {Title}";

    /// <summary>路径行（见 <see cref="Path"/>）：nx 的条件是 <c>path && status!=="failed"</c>。</summary>
    public bool IsPathAction => Path.Length > 0 && !IsFailed;

    /// <summary>折叠头右侧的「打开」按钮：只对拿到路径且未失败的行显示。</summary>
    public bool CanOpenPath => IsPathAction;

    /// <summary>
    /// 整行单击即开 Diff 的行（ChatACP 的 <c>.tool-row--action</c>）：edit / write 拿到路径且未失败。
    /// 这类行不画折叠箭头，点击不再展开工具参数。
    /// </summary>
    public bool IsOpenActionRow => KindTag is "edit" or "write" && IsPathAction;

    /// <summary>
    /// 可折叠性按 Grok 的 <c>is_foldable</c>（规则集中在 <see cref="ToolClassContract.IsFoldable"/>）：
    /// 普通 Search（grep）始终可折；SearchTool / MemorySearch 要求成功且有结果；
    /// WebFetch 要求成功且有正文；WebSearch 失败时也可以展开错误原因。
    /// </summary>
    public bool IsFoldable => ToolClassContract.IsFoldable(
        Verb, IsFailed, HasPreview, HasSections, ImageSection is not null, DiffSection is not null);

    /// <summary>Read / Skill 的三态（Collapsed → Preview → Collapsed）；其余工具两态。</summary>
    private bool ReadCycle => Verb is ToolVerb.Read or ToolVerb.Skill;

    /// <summary>按行类型取 Grok 的 next_fold_mode（Other / SentMessage 运行中有预览档）。</summary>
    public FoldMode NextFoldMode(FoldMode current) =>
        ReadCycle ? FoldContract.NextRead(current)
        : Verb == ToolVerb.Other ? FoldContract.NextOther(current, IsRunning)
        : FoldContract.NextTool(current);

    /// <summary>h / Left 的收起目标：Other / SentMessage 运行中保留尾部预览（Grok 的 collapse_mode）。</summary>
    public FoldMode CollapseTarget() => FoldContract.CollapseTarget(KindKey, IsRunning);

    /// <summary>nx 只在可展开的工具行上画 chevron；整行开 Diff 的行没有折叠箭头。</summary>
    public bool ShowsChevron => IsFoldable && !IsOpenActionRow;

    /// <summary>
    /// 子代理行是「打开工作台旁观」的链接行（ChatACP 的 <c>tool-row--subagent</c>）：
    /// 表头点击切到只读会话，正文不内联，也不参与三态折叠。
    /// </summary>
    public bool IsSubagentLink => Verb == ToolVerb.Subagent;

    /// <summary>路径行被点击（nx 的 <c>Re.openFile</c> / <c>Re.openDiff</c>），由宿主决定开哪个面。</summary>
    public event Action<ToolRow>? Activated;

    /// <summary>表头右侧「打开」按钮：保留 nx 的 pathAction 打开语义，折叠由表头点击承担。</summary>
    [RelayCommand]
    private void OpenPath() => Activated?.Invoke(this);

    [RelayCommand]
    private void Toggle() => CycleFold();

    /// <summary>单次切换：Read 三态，其余工具两态（Grok 的 per-block next_fold_mode）。</summary>
    public void CycleFold()
    {
        if (!IsFoldable) return;
        FoldMode = NextFoldMode(FoldMode);
    }

    /// <summary>全局 E / Ctrl+E：按需展开或收起。</summary>
    public void SetFoldMode(FoldMode mode)
    {
        if (!IsFoldable) return;
        FoldMode = mode;
    }

    /// <summary>完成 / 失败瞬间的短高亮；动效关闭时不留常驻装饰。</summary>
    private void Flash()
    {
        if (!MotionPolicy.Enabled) return;
        JustFinished = true;
        UiRun.Once(TimeSpan.FromMilliseconds(400), () => JustFinished = false);
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsCancelled));
        OnPropertyChanged(nameof(IsRetired));
        OnPropertyChanged(nameof(IsUnknownStatus));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsPathAction));
        OnPropertyChanged(nameof(IsOpenActionRow));
        OnPropertyChanged(nameof(IsFoldable));
        OnPropertyChanged(nameof(ShowsChevron));
        if (IsCompleted || IsFailed || IsCancelled)
        {
            // Grok finish_running_with_time：Read 收回收起；失败的 Edit 收起；其余保持当前态。
            // 取消同样是终态，finished_display_mode 照常套用。
            FoldMode = FoldContract.AfterToolDone(KindKey, FoldMode, IsFailed);
            Flash();
        }
        else if (IsRetired)
        {
            // 被新 attempt 接管：Grok 的 finish_running 同样触发 400 ms 完成强调，但不动折叠态。
            Flash();
        }
    }

    partial void OnPathChanged(string value)
    {
        OnPropertyChanged(nameof(IsPathAction));
        OnPropertyChanged(nameof(CanOpenPath));
        OnPropertyChanged(nameof(IsOpenActionRow));
        OnPropertyChanged(nameof(ShowsChevron));
    }
}

/// <summary>
/// 动词组 / 截断组的摘要词表：把行数据映射成 <see cref="ToolLabelContract"/> 的输入。
/// WebSearch 按引用网站去重，WebFetch 按调用次数；Subagent 的混合态由纯函数判定
/// （真实行由 <see cref="SubagentLifecycle"/> 的三条 ACP 通知建立）。
/// </summary>
internal static class ToolLabel
{
    public static string Compose(IEnumerable<ToolRow> tools)
    {
        var items = new List<ToolLabelContract.Item>(4);
        var subagents = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            // Grok 的 subagent 桶按 child_session_id 去重：同一子代理的重试 attempt 只计一次，
            // running 取任一 attempt 在跑（verb_group.rs 的 sources / running_sources）。
            if (tool.SubagentId is { Length: > 0 } subagentId)
            {
                if (subagents.TryGetValue(subagentId, out var index))
                {
                    var seen = items[index];
                    items[index] = seen with
                    {
                        Running = seen.Running || tool.IsRunning,
                        Failed = seen.Failed || tool.IsFailed,
                    };
                }
                else
                {
                    subagents[subagentId] = items.Count;
                    items.Add(new ToolLabelContract.Item(tool.Verb, tool.IsRunning, tool.IsFailed));
                }
                continue;
            }
            items.Add(new ToolLabelContract.Item(
                tool.Verb,
                tool.IsRunning,
                tool.IsFailed,
                tool.CollectsWebSources ? tool.Sources : null));
        }
        return ToolLabelContract.Compose(items);
    }
}

/// <summary>
/// 连续同类工具行的合并行（nx `.spine-row.tool-row--batch`）。
/// 折叠时只留一行摘要（`Reading N files` / `Running N commands`）与右栏状态；
/// 展开后按 `.tool-batch-list` 的紧凑样式逐条列出（16px 珠列、无连接线、11px 弱化标签）。
/// </summary>
public sealed partial class ToolBatchRow : TranscriptRow
{
    public ToolBatchRow(string family) => Family = family;

    /// <summary>
    /// 组头的族标记：读取类归 view，命令归 exec；edit / MCP 不成组。
    /// 判定走工具语义类别（grep / web_search / memory_search / search_tool 的 ACP kind 都是粗粒度）。
    /// </summary>
    public static string? FamilyOf(ToolRow tool) => ToolClassContract.Family(tool.Verb);

    /// <summary>
    /// 可并进同一条 run 的工具：读取 / 搜索 / 抓取 / 技能 / 子代理与命令（Run）。
    /// Edit / MCP dispatch / Other 各自成行，同时断开 run（Grok 默认密度的分组边界）。
    /// </summary>
    public static bool IsRunMember(ToolRow tool) => ToolClassContract.JoinsRun(tool.Verb);

    public string Family { get; }

    /// <summary>组内的工具成员：状态 / 标签 / 复制只按工具聚合，思考不参与。</summary>
    public ObservableCollection<ToolRow> Items { get; } = [];

    /// <summary>
    /// 组内的有序条目（工具 + 已完成思考，按到达序号升序）：
    /// 折叠态由组头代表；展开态模板按这份顺序输出，恢复「工具 → 思考 → 工具」的时序。
    /// </summary>
    public ObservableCollection<TranscriptRow> Entries { get; } = [];

    /// <summary>组内是否还有处于收起态的成员：只有它有资格做 verb run 的组头。</summary>
    public bool HasCollapsedMember => Items.Any(i => i.FoldMode == FoldMode.Collapsed);

    public override int EstimatedChars
    {
        get
        {
            var chars = 0;
            foreach (var entry in Entries) chars += entry.EstimatedChars;
            return chars;
        }
    }

    public override string Role => "tool-batch";

    [ObservableProperty]
    private bool _isOpen;

    /// <summary>
    /// 展开态才物化成员列表：折叠时绑定空集合，否则 ItemsControl 会把批内每条工具行都建成
    /// 控件（每条约 10 个控件 × 主题 ~65 个 StyleInstance），长会话里折叠批次常驻即占几百 MB。
    /// 展开后仍绑回 <see cref="Entries"/>，集合变更照常通知。
    /// </summary>
    public ObservableCollection<TranscriptRow> VisibleEntries => IsOpen ? Entries : EmptyEntries;

    private static readonly ObservableCollection<TranscriptRow> EmptyEntries = [];

    /// <summary>
    /// 摘要文案：按工具动词分桶（read / search / list / fetch / execute / edit / 其它），
    /// 运行中用现在时（`Running 2 commands`），完成用过去时（`Ran 2 commands`）；
    /// 多桶用 `, ` 连接且首项首字母大写、后续项小写（`Running 2 commands, reading 1 file`）；
    /// 任一失败追加 ` · N failed`。
    /// </summary>
    public string Label => ToolLabel.Compose(Items) is { Length: > 0 } label
        ? label
        : $"{KindTag} × {Items.Count}";

    /// <summary>批内首条的 kind：批行珠子与折叠箭头都按它取图标。</summary>
    public string KindTag => Items.Count > 0 ? Items[0].KindTag : "other";

    public bool BeadRead => Items.Count > 0 && Items[0].BeadRead;

    public bool BeadSearch => Items.Count > 0 && Items[0].BeadSearch;

    public bool BeadWrite => Items.Count > 0 && Items[0].BeadWrite;

    public bool BeadExecute => Items.Count > 0 && Items[0].BeadExecute;

    // nx 的批状态：任一失败即失败，否则任一进行中即进行中，全部完成才算完成。
    public bool IsFailed => Items.Any(i => i.IsFailed);

    /// <summary>Grok 的组头 running：任一成员在跑就算，部分失败不把组头切回失败静态色。</summary>
    public bool AnyRunning => Items.Any(i => i.IsRunning);

    public bool IsRunning => !IsFailed && AnyRunning;

    public bool IsCompleted => !IsFailed && !IsRunning && Items.Count > 0 && Items.All(i => i.IsCompleted);

    public string StatusText => IsFailed ? "Failed" : IsRunning ? "Running" : IsCompleted ? "Completed" : "";

    public void Add(ToolRow row)
    {
        var wasEmpty = Entries.Count == 0;
        Attach(row);
        Items.Add(row);
        InsertEntry(row);
        // 新组的展开态跟随组起点（Grok 的 expanded_groups 按起始条目记键），到达序号同理。
        if (wasEmpty) IsOpen = row.GroupOpen;
        Seq = Entries[0].Seq;
        Refresh();
    }

    public void Insert(int index, ToolRow row)
    {
        var wasEmpty = Entries.Count == 0;
        Attach(row);
        Items.Insert(index, row);
        InsertEntry(row);
        if (wasEmpty) IsOpen = row.GroupOpen;
        Seq = Entries[0].Seq;
        Refresh();
    }

    /// <summary>把一条已完成思考并进组内条目（不参与工具状态聚合）。</summary>
    public void AddThought(ThoughtRow thought)
    {
        if (Entries.Contains(thought)) return;
        InsertEntry(thought);
        Seq = Entries[0].Seq;
    }

    /// <summary>用一组有序条目重建组内集合（合并 / 转移组时复用组头）。</summary>
    public void SetEntries(IEnumerable<TranscriptRow> entries, bool? initialOpen = null)
    {
        DetachEntries();
        foreach (var entry in entries.OrderBy(e => e.Seq))
        {
            if (entry is ToolRow tool)
            {
                Attach(tool);
                Items.Add(tool);
            }
            Entries.Add(entry);
        }
        if (Entries.Count > 0) Seq = Entries[0].Seq;
        if (initialOpen.HasValue) IsOpen = initialOpen.Value;
        Refresh();
    }

    /// <summary>摘下全部条目（不释放行对象），供组解散 / 合并时转移所有权。</summary>
    public List<TranscriptRow> TakeEntries()
    {
        var entries = Entries.ToList();
        DetachEntries();
        return entries;
    }

    public bool Remove(TranscriptRow row)
    {
        if (row is ToolRow tool)
        {
            var index = Items.IndexOf(tool);
            if (index < 0) return false;
            Items.RemoveAt(index);
            tool.PropertyChanged -= OnItemChanged;
            // 组起点被移走时，展开键随之失效（Grok 只认当前首条）。
            if (index == 0 && Items.Count > 0) IsOpen = Items[0].GroupOpen;
        }
        else if (row is not ThoughtRow)
        {
            return false;
        }

        if (!Entries.Remove(row)) return false;
        if (Entries.Count > 0) Seq = Entries[0].Seq;
        Refresh();
        return true;
    }

    /// <summary>批行被移出渲染窗口：解除对成员的订阅，避免被裁掉的行一直挂在批行上。</summary>
    public override void Dispose()
    {
        foreach (var item in Items) item.PropertyChanged -= OnItemChanged;
        base.Dispose();
    }

    /// <summary>
    /// 整批永久丢弃（Reset / 重建）：成员工具行与思考行一起释放（审计 D-14）。
    /// 裁剪出渲染窗口只走 <see cref="Dispose"/>——成员还在全量集合里，之后可能回到窗口。
    /// </summary>
    public void Discard()
    {
        foreach (var entry in Entries) entry.Dispose();
        Dispose();
    }

    [RelayCommand]
    private void Toggle() => IsOpen = !IsOpen;

    /// <summary>展开态记到组起点上：重组窗口后由新组头恢复（Grok 的 expanded_groups）。</summary>
    partial void OnIsOpenChanged(bool value)
    {
        if (Items.Count > 0) Items[0].GroupOpen = value;
        OnPropertyChanged(nameof(VisibleEntries));
    }

    /// <summary>组头「复制本组摘要」：标签 + 每条成员标题与状态。</summary>
    public string CopyText
    {
        get
        {
            var sb = new System.Text.StringBuilder(Label);
            foreach (var item in Items)
            {
                sb.Append('\n').Append("- ").Append(item.Title);
                if (item.StatusText.Length > 0) sb.Append("（").Append(item.StatusText).Append('）');
            }
            return sb.ToString();
        }
    }

    /// <summary>摘下全部条目（不释放行对象）：解除工具订阅，清空两份集合。</summary>
    private void DetachEntries()
    {
        foreach (var item in Items) item.PropertyChanged -= OnItemChanged;
        Items.Clear();
        Entries.Clear();
    }

    /// <summary>按到达序号插入条目；同序号保持先到先排。</summary>
    private void InsertEntry(TranscriptRow row)
    {
        var index = Entries.Count;
        while (index > 0 && Entries[index - 1].Seq > row.Seq) index--;
        Entries.Insert(index, row);
    }

    private void Attach(ToolRow row) => row.PropertyChanged += OnItemChanged;

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolRow.Status) or nameof(ToolRow.FoldMode)) Refresh();
    }

    // 上次通知过的聚合值：批内一条状态变化不必把 10 个派生通知全部重发。
    private string? _notifiedLabel;
    private string? _notifiedKind;
    private bool? _notifiedRead;
    private bool? _notifiedSearch;
    private bool? _notifiedWrite;
    private bool? _notifiedExecute;
    private bool? _notifiedFailed;
    private bool? _notifiedAnyRunning;
    private bool? _notifiedRunning;
    private bool? _notifiedCompleted;
    private string? _notifiedStatus;

    private void Refresh()
    {
        var failed = Items.Any(i => i.IsFailed);
        var anyRunning = Items.Any(i => i.IsRunning);
        var running = !failed && anyRunning;
        var completed = !failed && !running && Items.Count > 0 && Items.All(i => i.IsCompleted);
        var status = failed ? "Failed" : running ? "Running" : completed ? "Completed" : "";
        var label = Label;
        var kind = KindTag;
        var read = BeadRead;
        var search = BeadSearch;
        var write = BeadWrite;
        var execute = BeadExecute;

        Notify(ref _notifiedLabel, label, nameof(Label));
        Notify(ref _notifiedKind, kind, nameof(KindTag));
        Notify(ref _notifiedRead, read, nameof(BeadRead));
        Notify(ref _notifiedSearch, search, nameof(BeadSearch));
        Notify(ref _notifiedWrite, write, nameof(BeadWrite));
        Notify(ref _notifiedExecute, execute, nameof(BeadExecute));
        Notify(ref _notifiedFailed, failed, nameof(IsFailed));
        Notify(ref _notifiedAnyRunning, anyRunning, nameof(AnyRunning));
        Notify(ref _notifiedRunning, running, nameof(IsRunning));
        Notify(ref _notifiedCompleted, completed, nameof(IsCompleted));
        Notify(ref _notifiedStatus, status, nameof(StatusText));

        OnPropertyChanged(nameof(HasCollapsedMember));
    }

    private void Notify<T>(ref T? cache, T value, string name)
    {
        if (EqualityComparer<T?>.Default.Equals(cache, value)) return;
        cache = value;
        OnPropertyChanged(name);
    }
}

/// <summary>
/// 长串截断组（Grok 的 truncation run）：连续可折叠的工具行超过 10 条时，
/// 保留前 10 行，其余收进一行「还有 N 条未展开」；展开后逐条列出摘要。
/// </summary>
public sealed partial class TruncationRow : TranscriptRow
{
    public const int VisibleLimit = TruncationRunContract.VisibleLimit;

    public ObservableCollection<TranscriptRow> Items { get; } = [];

    public ObservableCollection<string> Lines { get; } = [];

    public override string Role => "truncation";

    [ObservableProperty]
    private bool _isOpen;

    /// <summary>
    /// 截断组头（Grok 的 "N more"）：位于 run 的起点，Items[0] 是组头底下的第一条，
    /// 展开后从 Items[1] 开始逐条列出；最新的 10 条留在组外原位。
    /// </summary>
    public IEnumerable<TranscriptRow> DisplayItems => Items.Skip(1);

    /// <summary>run 里的参与者总数（含被组头代表的第一条）；展开态标签用它。</summary>
    public int Participants { get; set; }

    /// <summary>
    /// run 的全部参与者（组内隐藏的 + 留在组外的可见行）。展开态聚合标签按整段统计，
    /// 与 Grok <c>truncation_header_label</c> 的 <c>limit=None</c> 一致；收起态只看隐藏段。
    /// </summary>
    private readonly List<TranscriptRow> _runItems = [];

    public void SetRunItems(IEnumerable<TranscriptRow> items)
    {
        ReleaseRunItems();
        foreach (var item in items)
        {
            if (_runItems.Contains(item)) continue;
            _runItems.Add(item);
            item.PropertyChanged += OnRunItemChanged;
        }
        Notify();
    }

    private void ReleaseRunItems()
    {
        foreach (var item in _runItems) item.PropertyChanged -= OnRunItemChanged;
        _runItems.Clear();
    }

    /// <summary>
    /// 折叠态用动词词表描述被隐藏的行（Grok 的 truncation_header_label）；
    /// 展开态用整段参与者聚合（Grok 的 <c>limit=None</c>），没有可命名工具时退回计数。
    /// </summary>
    public string Label => IsOpen
        ? TruncationLabel(_runItems.Count > 0 ? _runItems : Items, $"{Math.Max(Participants - 1, 0)} more tools and thoughts")
        : TruncationLabel(Items, $"{Math.Max(Items.Count - 1, 0)} more collapsed");

    private static string TruncationLabel(IEnumerable<TranscriptRow> items, string fallback)
    {
        var tools = items.OfType<ToolRow>().ToList();
        if (tools.Count == 0) return fallback;
        return ToolLabel.Compose(tools) is { Length: > 0 } label
            ? label
            : fallback;
    }

    public int Count => Items.Count;

    /// <summary>组内是否有失败工具（供标签后缀）。Grok 的 truncation chrome 固定灰色，不用它换珠子颜色。</summary>
    public bool IsFailed => Items.Any(item => item is ToolRow { IsFailed: true });

    /// <summary>组内是否有运行中的工具：Grok 的 tense 只看 running，部分失败不切回过去时。</summary>
    public bool IsRunning => Items.Any(item => item is ToolRow { IsRunning: true });

    public void Add(TranscriptRow row)
    {
        row.PropertyChanged += OnItemChanged;
        Items.Add(row);
        Lines.Add(Describe(row));
        Notify();
    }

    public bool Remove(TranscriptRow row)
    {
        var index = Items.IndexOf(row);
        if (index < 0) return false;
        Items.RemoveAt(index);
        row.PropertyChanged -= OnItemChanged;
        // 数据层裁掉的行不该继续被组的展开标签引用。
        if (_runItems.Remove(row)) row.PropertyChanged -= OnRunItemChanged;
        Lines.RemoveAt(index);
        Notify();
        return true;
    }

    /// <summary>组解散：解除订阅并清空成员（成员行继续活在全量集合里）。</summary>
    public void Detach()
    {
        foreach (var item in Items) item.PropertyChanged -= OnItemChanged;
        ReleaseRunItems();
        Items.Clear();
        Lines.Clear();
    }

    public override void Dispose()
    {
        Detach();
        base.Dispose();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolRow.Status) or nameof(ToolRow.FoldMode)) Notify();
    }

    /// <summary>组外可见成员的状态变化同样影响展开态聚合标签（运行中时态 / 失败数）。</summary>
    private void OnRunItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolRow.Status) or nameof(ToolRow.KindTag))
            OnPropertyChanged(nameof(Label));
    }

    public string CopyText => string.Join('\n', Lines.Select(line => "- " + line));

    [RelayCommand]
    private void Toggle() => IsOpen = !IsOpen;

    partial void OnIsOpenChanged(bool value)
    {
        // 展开态记到组起点上：重建截断组后按它恢复（Grok 的 expanded_groups）。
        if (Items.Count > 0) Items[0].GroupOpen = value;
        OnPropertyChanged(nameof(Label));
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(DisplayItems));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsRunning));
    }

    private static string Describe(TranscriptRow row) => row switch
    {
        ToolRow tool => tool.StatusText.Length > 0 ? $"{tool.Title}（{tool.StatusText}）" : tool.Title,
        ToolBatchRow batch => batch.Label,
        ThoughtRow thought => thought.HeadText,
        _ => row.Role,
    };
}

/// <summary>
/// worker 的一个会话标签（nx `.session-tab`：12px、padding 2/8、圆角 999、
/// fg 14% 描边 + 弱化字色，active = accent 55% 描边 + accent 16% 底 + accent 字色 + 600）。
/// </summary>
public sealed partial class WorkerSessionTabRow : ObservableObject
{
    public WorkerSessionTabRow(string localId, string? title, string status, bool busy, bool pendingPermission,
        bool isActive)
    {
        LocalId = localId;
        _title = title ?? "";
        _statusText = status;
        _busy = busy;
        _pendingPermission = pendingPermission;
        _isActive = isActive;
    }

    public string LocalId { get; }

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _statusText;

    [ObservableProperty]
    private bool _busy;

    [ObservableProperty]
    private bool _pendingPermission;

    [ObservableProperty]
    private bool _isActive;

    /// <summary>标签文案：标题优先，缺失时取本地 id 前 10 位（nx 的 <c>title ?? localId.slice(0,10)</c>）。</summary>
    public string Label => Title.Length > 0
        ? Title
        : LocalId.Length > 10 ? LocalId[..10] : LocalId;

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(Label));
}

// ───────────────────────────── 系统 / 事件 / 错误行 ─────────────────────────────

public sealed partial class SystemRow(string text) : TranscriptRow
{
    public string Text { get; } = text;

    public override int EstimatedChars => Text.Length;

    public override string Role => "system";

    public override RowSnapshot? Snapshot() =>
        new() { Kind = RowSnapshotKind.System, Seq = Seq, Text = Text, Chars = EstimatedChars };
}

public sealed partial class LogRow(string text, string category = "event") : TranscriptRow
{
    public string Text { get; } = text;

    public string Category { get; } = category;

    public override int EstimatedChars => Text.Length;

    public override string Role => "log";

    public override RowSnapshot? Snapshot() => new()
    {
        Kind = RowSnapshotKind.Log,
        Seq = Seq,
        Text = Text,
        Category = Category,
        Chars = EstimatedChars,
    };
}

public sealed partial class ErrorRow(string text) : TranscriptRow
{
    public string Text { get; } = text;

    public override int EstimatedChars => Text.Length;

    public override string Role => "error";

    public override RowSnapshot? Snapshot() =>
        new() { Kind = RowSnapshotKind.Error, Seq = Seq, Text = Text, Chars = EstimatedChars };
}

/// <summary>
/// 自动化运行事件行（对齐 ChatACP <c>.validation-event</c>）：11.5px 弱化正文 +
/// 左侧 2px 级别色条（success / error / warn / info），紧凑 2px 上下间距。
/// </summary>
public sealed partial class AutomationEventRow(string text, string level = "info") : TranscriptRow
{
    public string Text { get; } = text;

    /// <summary>级别：success / error / warn / info（非法值归一为 info）。</summary>
    public string Level { get; } = Normalize(level);

    public bool IsSuccess => Level == "success";

    public bool IsError => Level == "error";

    public bool IsWarn => Level == "warn";

    public bool IsInfo => Level == "info";

    public override int EstimatedChars => Text.Length;

    public override string Role => "validation";

    public override UiThickness ContainerMargin => new(0, 0, 0, 2);

    public override RowSnapshot? Snapshot() => new()
    {
        Kind = RowSnapshotKind.Automation,
        Seq = Seq,
        Text = Text,
        Level = Level,
        Chars = EstimatedChars,
    };

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "success" => "success",
        "error" => "error",
        "warn" => "warn",
        _ => "info",
    };
}

/// <summary>Super 提示行的动作：打开 TODO 页 / 打开回报文档。</summary>
public enum AgentNoticeAction
{
    None,
    Todo,
    Report,
}

/// <summary>
/// Super 会话提示行（设计文档 §3.4 / §3.6）：TODO「需你处理」与派发会话结果回报。
/// 文案 + 一个可点动作；动作由宿主挂 <see cref="Activated"/> 后执行（先切工作区再开面板）。
/// </summary>
public sealed partial class AgentNoticeRow : TranscriptRow
{
    public AgentNoticeRow(string text, string? actionText = null,
        AgentNoticeAction action = AgentNoticeAction.None, string? target = null)
    {
        Text = text;
        ActionText = actionText ?? "";
        Action = action;
        Target = target ?? "";
    }

    public string Text { get; }

    public string ActionText { get; }

    public AgentNoticeAction Action { get; }

    /// <summary>动作目标：TODO 页为工作区 cwd，回报文档为绝对路径。</summary>
    public string Target { get; }

    public bool HasAction => Action != AgentNoticeAction.None && Target.Length > 0;

    public event Action<AgentNoticeRow>? Activated;

    [RelayCommand]
    private void Activate() => Activated?.Invoke(this);

    public override int EstimatedChars => Text.Length + ActionText.Length;

    public override string Role => "system";

    public override RowSnapshot? Snapshot() =>
        new() { Kind = RowSnapshotKind.System, Seq = Seq, Text = Text, Chars = EstimatedChars };
}

// ───────────────────────────── 卡片：权限 / 提问 ─────────────────────────────

public sealed partial class PermissionOptionViewModel : ObservableObject
{
    public PermissionOptionViewModel(string optionId, string name, string kind)
    {
        OptionId = optionId;
        Name = name;
        Kind = kind;
    }

    public string OptionId { get; }
    public string Name { get; }
    public string Kind { get; }

    public bool IsReject => Kind.Contains("reject", StringComparison.OrdinalIgnoreCase);
}

public sealed partial class PermissionCardRow : TranscriptRow
{
    private readonly Action<PermissionCardRow, string?> _resolve;

    public PermissionCardRow(string title, string description, string? pathText,
        IEnumerable<PermissionOptionViewModel> options, Action<PermissionCardRow, string?> resolve,
        bool destructive = false)
    {
        Title = title;
        Description = description;
        PathText = pathText;
        IsDestructive = destructive;
        Options = new ObservableCollection<PermissionOptionViewModel>(options);
        _resolve = resolve;
    }

    public string Title { get; }
    public string Description { get; }
    public string? PathText { get; }
    public bool HasPath => !string.IsNullOrWhiteSpace(PathText);

    /// <summary>
    /// 破坏性命令在卡上单独标出（Super 命令审批按登记表的 <c>Destructive</c> 传 true；
    /// ACP 的 <c>session/request_permission</c> 卡保持 false）。
    /// </summary>
    public bool IsDestructive { get; }

    public ObservableCollection<PermissionOptionViewModel> Options { get; }

    [ObservableProperty]
    private bool _isResolved;

    [ObservableProperty]
    private string _resolvedText = "";

    public override string Role => "permission";

    [RelayCommand]
    private void Choose(PermissionOptionViewModel? option)
    {
        if (IsResolved) return;
        _resolve(this, option?.OptionId);
    }
}

/// <summary>提问表单的一个可选项（nx `.elic-option`：圆形标记 + 标题 + 说明）。</summary>
public sealed partial class ElicitationOptionViewModel(string optionId, string title, string description)
    : ObservableObject
{
    public string OptionId { get; } = optionId;

    public string Title { get; } = title;

    public string Description { get; } = description;

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    /// <summary>nx 里选中选项的 accent 描边 + accent 20% 底 + 左侧竖条。</summary>
    [ObservableProperty]
    private bool _isActive;
}

public sealed partial class ElicitationFieldViewModel : ObservableObject
{
    /// <summary>「Custom / Other」行的保留 id：选中后回传用户输入的自由文本（V3.2）。</summary>
    public const string CustomOptionId = "__custom";

    public ElicitationFieldViewModel(string name, string title, string? description, string type,
        bool required, IReadOnlyList<ElicitationOptionViewModel> options, object? initial)
    {
        Name = name;
        Title = title;
        Description = description;
        FieldType = type;
        IsRequired = required;
        Options = new ObservableCollection<ElicitationOptionViewModel>(options);

        // choice 字段统一追加「Custom / Other」行（ChatACP `askHandler.ts:129-131` 同语义）。
        if (options.Count > 0)
            Options.Add(new ElicitationOptionViewModel(CustomOptionId, "Custom / Other", "Enter a custom answer"));

        foreach (var option in Options)
        {
            option.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(ElicitationOptionViewModel.IsActive)) return;
                OnPropertyChanged(nameof(HasAnswer));
                OnPropertyChanged(nameof(IsCustomActive));
            };
        }

        if (initial is bool b) BoolValue = b;
        else if (initial is not null) TextValue = initial.ToString() ?? "";

        SelectedOption = Options.FirstOrDefault(o =>
            string.Equals(o.OptionId, TextValue, StringComparison.Ordinal));
        SyncActive();
    }

    public string Name { get; }

    public string Title { get; }

    public string? Description { get; }

    public string FieldType { get; }

    public bool IsRequired { get; }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public ObservableCollection<ElicitationOptionViewModel> Options { get; }

    public bool IsBoolean => string.Equals(FieldType, "boolean", StringComparison.OrdinalIgnoreCase);

    public bool IsChoice => Options.Count > 0;

    /// <summary><c>multiselect</c>：选项渲染成 checkbox 组，答案按数组回传（V3.3）。</summary>
    public bool IsMulti => IsChoice && string.Equals(FieldType, "multiselect", StringComparison.OrdinalIgnoreCase);

    public bool IsSingleChoice => IsChoice && !IsMulti;

    public bool IsText => !IsBoolean && !IsChoice;

    public string LabelText => IsRequired ? Title + " *" : Title;

    [ObservableProperty]
    private string _textValue = "";

    [ObservableProperty]
    private bool _boolValue;

    [ObservableProperty]
    private ElicitationOptionViewModel? _selectedOption;

    /// <summary>「Custom / Other」被选中后填的自由文本。</summary>
    [ObservableProperty]
    private string _customValue = "";

    /// <summary>当前正在展示的题（nx 的表单一次只渲染 <c>x[N]</c> 一题）。</summary>
    [ObservableProperty]
    private bool _isCurrent;

    private bool IsCustomOption(ElicitationOptionViewModel? option) =>
        option is not null && option.OptionId == CustomOptionId;

    /// <summary>当前题是否在等「Custom / Other」的自由文本：多选看该行的勾选态。</summary>
    public bool IsCustomActive => IsMulti
        ? Options.Any(o => o.IsActive && o.OptionId == CustomOptionId)
        : IsCustomOption(SelectedOption);

    public object? Value => IsBoolean
        ? BoolValue
        : IsMulti
            ? MultiValues
            : IsChoice
                ? IsCustomActive ? CustomValue.Trim() : SelectedOption?.OptionId
                : TextValue;

    private IReadOnlyList<string> MultiValues
    {
        get
        {
            var list = Options
                .Where(o => o.IsActive && o.OptionId != CustomOptionId)
                .Select(o => o.OptionId)
                .ToList();
            if (Options.Any(o => o.IsActive && o.OptionId == CustomOptionId)
                && CustomValue.Trim() is { Length: > 0 } custom)
                list.Add(custom);
            return list;
        }
    }

    /// <summary>作答判定，驱动 nx 已答题的题号点样式与进度胶囊里的「已答 N」。</summary>
    public bool HasAnswer => IsBoolean
        ? BoolValue
        : IsMulti
            ? Options.Any(o => o.IsActive)
                && (!Options.Any(o => o.IsActive && o.OptionId == CustomOptionId)
                    || CustomValue.Trim().Length > 0)
            : IsChoice
                ? SelectedOption is not null
                    && (!IsCustomActive || CustomValue.Trim().Length > 0)
                : !string.IsNullOrWhiteSpace(TextValue);

    partial void OnSelectedOptionChanged(ElicitationOptionViewModel? value) => SyncActive();

    partial void OnCustomValueChanged(string value)
    {
        OnPropertyChanged(nameof(HasAnswer));
        OnPropertyChanged(nameof(IsCustomActive));
    }

    partial void OnTextValueChanged(string value) => OnPropertyChanged(nameof(HasAnswer));

    partial void OnBoolValueChanged(bool value) => OnPropertyChanged(nameof(HasAnswer));

    [RelayCommand]
    private void Choose(ElicitationOptionViewModel? option)
    {
        if (option is null) return;
        if (IsMulti)
        {
            // checkbox 语义：点一下切勾选，答案按数组回传。
            option.IsActive = !option.IsActive;
            return;
        }
        SelectedOption = option;
    }

    private void SyncActive()
    {
        if (IsMulti) return; // 多选时 IsActive 就是勾选态，由 Choose 切换。
        foreach (var option in Options) option.IsActive = ReferenceEquals(option, SelectedOption);
    }
}

/// <summary>题号导航点（nx `.elic-dot`：18×18 圆形、当前题 accent 实心、已答题 accent 26% 底）。</summary>
public sealed partial class ElicitationDotViewModel(int index, string title) : ObservableObject
{
    public int Index { get; } = index;

    public string Ordinal { get; } = (index + 1).ToString();

    /// <summary>nx 的 <c>title</c> 提示文本，形如「1. 写进笔记的要点」。</summary>
    public string Tooltip { get; } = (index + 1) + ". " + title;

    [ObservableProperty]
    private bool _isCurrent;

    [ObservableProperty]
    private bool _isAnswered;
}

public sealed partial class ElicitationCardRow : TranscriptRow
{
    private readonly Action<ElicitationCardRow, string, IReadOnlyDictionary<string, object?>> _respond;

    public ElicitationCardRow(string message, string mode, IEnumerable<ElicitationFieldViewModel> fields,
        Action<ElicitationCardRow, string, IReadOnlyDictionary<string, object?>> respond)
    {
        Message = message;
        Mode = mode;
        Fields = new ObservableCollection<ElicitationFieldViewModel>(fields);
        _respond = respond;

        foreach (var field in Fields)
        {
            field.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ElicitationFieldViewModel.HasAnswer))
                {
                    SyncNavigation();
                }
            };
        }

        Dots = new ObservableCollection<ElicitationDotViewModel>(
            Fields.Select((f, i) => new ElicitationDotViewModel(i, f.Title)));
        SyncNavigation();
    }

    public string Message { get; }

    /// <summary>ACP 提问的 <c>mode</c>：<c>form</c> 走「表单追问」，其余走「Agent 追问」（nx 标题行同款分支）。</summary>
    public string Mode { get; }

    public ObservableCollection<ElicitationFieldViewModel> Fields { get; }

    public ObservableCollection<ElicitationDotViewModel> Dots { get; }

    public string HeaderTitle => string.Equals(Mode, "form", StringComparison.OrdinalIgnoreCase)
        ? "Form follow-up"
        : "Agent follow-up";

    /// <summary>多题时才显示题号点与进度胶囊（nx 里的 <c>k</c>）。</summary>
    public bool IsMultiQuestion => Fields.Count > 1;

    [ObservableProperty]
    private int _currentIndex;

    public ElicitationFieldViewModel? CurrentField => Fields.Count == 0
        ? null
        : Fields[Math.Clamp(CurrentIndex, 0, Fields.Count - 1)];

    public int AnsweredCount => Fields.Count(f => f.HasAnswer);

    public string ProgressText => $"Question {CurrentIndex + 1} / {Fields.Count} · {AnsweredCount} answered";

    public bool HasPrev => CurrentIndex > 0;

    public bool HasNext => CurrentIndex < Fields.Count - 1;

    [ObservableProperty]
    private bool _isResolved;

    [ObservableProperty]
    private string _resolvedText = "";

    public override string Role => "elicitation";

    partial void OnCurrentIndexChanged(int value) => SyncNavigation();

    /// <summary>点题号跳题（nx `.elic-dot` 的跳转回调）。</summary>
    [RelayCommand]
    private void GoTo(int index)
    {
        if (index >= 0 && index < Fields.Count) CurrentIndex = index;
    }

    [RelayCommand]
    private void Prev() => CurrentIndex = Math.Max(0, CurrentIndex - 1);

    [RelayCommand]
    private void Next() =>
        CurrentIndex = Fields.Count == 0 ? 0 : Math.Min(Fields.Count - 1, CurrentIndex + 1);

    [RelayCommand]
    private void Submit()
    {
        if (IsResolved) return;
        var answers = Fields.ToDictionary(f => f.Name, f => f.Value);
        _respond(this, "accept", answers);
    }

    [RelayCommand]
    private void Decline()
    {
        if (IsResolved) return;
        // 已填的答案一并回传：宿主据此把内容暂存回输入卡，而不是让用户重新打一遍
        // （dsh 0.3.0-rc.1「提问卡片提前关闭时已填写的答案丢失」的同类修复）。
        _respond(this, "decline", Fields.Any(f => f.HasAnswer)
            ? Fields.ToDictionary(f => f.Name, f => f.Value)
            : new Dictionary<string, object?>());
    }

    /// <summary>取消（对齐 ChatACP 提问卡的第三键）：不作答、不拒绝，直接结束这次追问。</summary>
    [RelayCommand]
    private void Cancel()
    {
        if (IsResolved) return;
        _respond(this, "cancel", new Dictionary<string, object?>());
    }

    private void SyncNavigation()
    {
        var current = CurrentField;
        foreach (var field in Fields) field.IsCurrent = ReferenceEquals(field, current);
        for (var i = 0; i < Dots.Count; i++)
        {
            Dots[i].IsCurrent = i == CurrentIndex;
            Dots[i].IsAnswered = i < Fields.Count && Fields[i].HasAnswer;
        }

        OnPropertyChanged(nameof(CurrentField));
        OnPropertyChanged(nameof(HasPrev));
        OnPropertyChanged(nameof(HasNext));
        OnPropertyChanged(nameof(AnsweredCount));
        OnPropertyChanged(nameof(ProgressText));
    }
}

/// <summary>一条 toast 提示（nx `.toast-item`：12px、panel 92% 底、line 80% 边）。</summary>
public sealed partial class ToastViewModel(string text) : ObservableObject
{
    public string Text { get; } = text;

    /// <summary>正在退场：视图据此播 0.16 s 淡出，之后由 ViewModel 从集合里移除。</summary>
    [ObservableProperty]
    private bool _isLeaving;
}

// ───────────────────────────── 计划行 ─────────────────────────────

public sealed partial class PlanEntryViewModel : ObservableObject
{
    public PlanEntryViewModel(string content, string status, string priority)
    {
        _content = content;
        _status = status;
        _priority = priority;
    }

    [ObservableProperty]
    private string _content;

    [ObservableProperty]
    private string _status;

    [ObservableProperty]
    private string _priority;

    public bool IsDone => string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

    public bool IsActive => string.Equals(Status, "in_progress", StringComparison.OrdinalIgnoreCase);

    public bool IsCancelled => string.Equals(Status, "cancelled", StringComparison.OrdinalIgnoreCase);

    private string? _restoreStatus;

    /// <summary>
    /// V3.7：Goal 行点击即开关。非 cancelled 状态先记下来再置 cancelled（灰色）；
    /// 再点一次恢复原状态。Goal 没有独立协议字段，状态挂在计划条目上。
    /// </summary>
    public void ToggleCancelled()
    {
        if (IsCancelled)
        {
            Status = string.IsNullOrEmpty(_restoreStatus) ? "pending" : _restoreStatus;
        }
        else
        {
            _restoreStatus = Status;
            Status = "cancelled";
        }
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsCancelled));
    }
}

public sealed partial class PlanRow : TranscriptRow
{
    public PlanRow(IEnumerable<PlanEntryViewModel> entries) =>
        Entries = new ObservableCollection<PlanEntryViewModel>(entries);

    public ObservableCollection<PlanEntryViewModel> Entries { get; }

    public override string Role => "plan";

    public override RowSnapshot? Snapshot() => new()
    {
        Kind = RowSnapshotKind.Plan,
        Seq = Seq,
        PlanEntries = Entries
            .Select(e => new PlanEntrySnapshot(e.Content, e.Status, e.Priority))
            .ToList(),
        Chars = EstimatedChars,
    };

    public int DoneCount => Entries.Count(e => e.IsDone);

    public int TotalCount => Entries.Count;

    public bool IsExpanded { get; set; } = true;

    public string Summary => $"Plan {DoneCount}/{TotalCount}";

    /// <summary>清单标题右侧的计数胶囊（nx `.plan-count`）。</summary>
    public string CountText => $"{DoneCount}/{TotalCount}";

    /// <summary>
    /// agent 连发 planUpdate 时原地刷新：按序复用已有条目、追加新增、裁掉多出的尾部，
    /// 行位置与高度都不抖（V3.8，ChatACP `1171876`）。
    /// </summary>
    public void Update(IReadOnlyList<PlanEntryViewModel> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (i < Entries.Count)
            {
                Entries[i].Content = entries[i].Content;
                Entries[i].Status = entries[i].Status;
                Entries[i].Priority = entries[i].Priority;
            }
            else
            {
                Entries.Add(entries[i]);
            }
        }
        while (Entries.Count > entries.Count) Entries.RemoveAt(Entries.Count - 1);

        OnPropertyChanged(nameof(DoneCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(CountText));
    }
}

/// <summary>
/// Grok 上下文压缩卡（<c>auto_compact_completed</c> + 磁盘 checkpoint 摘要），对齐 ChatACP
/// <c>compactionCard.ts</c>。与顶部条 <see cref="SessionRuntime.CompactionSummary"/>
/// （行预算裁掉的历史摘要）语义不同：这里代表 agent 的上下文窗口被压缩，摘要来自会话目录
/// <c>compaction_checkpoints/*.json</c>，与「显示更早」的裁剪历史无关。
/// </summary>
public sealed partial class CompactionRow : TranscriptRow
{
    public CompactionRow(long? tokensBefore, long? tokensAfter, long? elapsedMs, bool pending = true,
        string summary = "", string? memoryPath = null)
    {
        TokensBefore = tokensBefore;
        TokensAfter = tokensAfter;
        ElapsedMs = elapsedMs;
        _pending = pending;
        _summary = summary;
        _memoryPath = memoryPath;
    }

    public long? TokensBefore { get; }

    public long? TokensAfter { get; }

    public long? ElapsedMs { get; }

    [ObservableProperty]
    private bool _pending;

    /// <summary>checkpoint 里 <c>compaction_meta</c> 条目的正文（已去掉 lead 句子）。</summary>
    [ObservableProperty]
    private string _summary;

    /// <summary>记忆日志的相对路径（<c>.vscode/.wci/memory/compactions.md</c>）。</summary>
    [ObservableProperty]
    private string? _memoryPath;

    [ObservableProperty]
    private bool _isOpen;

    public override string Role => "compaction";

    // 派生属性不会随源字段自动通知：摘要回填后展开体 / 空态必须立即出现。
    partial void OnSummaryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSummary));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(EstimatedChars));
    }

    partial void OnPendingChanged(bool value) => OnPropertyChanged(nameof(EmptyText));

    partial void OnMemoryPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMemoryPath));
        OnPropertyChanged(nameof(MemoryText));
    }

    /// <summary>表头 meta：<c>234.9k → 27.7k tokens · 41.2s</c>（与 ChatACP formatTokens 同规则）。</summary>
    public string MetaText
    {
        get
        {
            var body = TokensAfter is { } after
                ? TokensBefore is { } before && before > 0
                    ? $"{FormatTokens(before)} → {FormatTokens(after)} tokens"
                    : $"→ {FormatTokens(after)} tokens"
                : "context window reset";
            var secs = ElapsedMs is { } ms && ms >= 0
                ? $" · {(ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}s"
                : "";
            return body + secs;
        }
    }

    public bool HasSummary => Summary.Length > 0;

    public bool HasMemoryPath => MemoryPath is { Length: > 0 };

    /// <summary>展开体的空态文案（读取中 / 摘要缺失）。</summary>
    public string EmptyText => Pending
        ? "Reading the compacted summary…"
        : "Summary unavailable for this compaction.";

    public string MemoryText => MemoryPath is { Length: > 0 } path ? $"Memory: {path}" : "";

    /// <summary>
    /// ChatACP <c>formatTokens</c>：≥1M 一位小数（去掉尾 .0）M，≥1000 一位小数 k，其余整数。
    /// </summary>
    public static string FormatTokens(long n)
    {
        var abs = Math.Abs(n);
        if (abs >= 1_000_000)
        {
            var s = (n / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture);
            return s.EndsWith(".0", StringComparison.Ordinal) ? s[..^2] + "M" : s + "M";
        }
        if (abs >= 1000)
        {
            var s = (n / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
            return s.EndsWith(".0", StringComparison.Ordinal) ? s[..^2] + "k" : s + "k";
        }
        return Math.Round((double)n).ToString(CultureInfo.InvariantCulture);
    }

    public override int EstimatedChars => Summary.Length + 96;

    public override double EstimatedRowHeight => IsOpen ? 360 : 44;

    public override RowSnapshot? Snapshot() => new()
    {
        Kind = RowSnapshotKind.Compaction,
        Seq = Seq,
        TokensBefore = TokensBefore ?? -1,
        TokensAfter = TokensAfter ?? -1,
        ElapsedMs = ElapsedMs ?? -1,
        Pending = Pending,
        Summary = Summary,
        MemoryPath = MemoryPath,
        IsOpen = IsOpen,
        Chars = EstimatedChars,
    };
}

/// <summary>
/// 任务编排卡片：一行展示主任务 + 次要任务双通道的进度、复核结论与停止入口
/// （对齐 ChatACP orchestratorCard 的 planning / running / reviewing / done / error / review_failed）。
/// 状态由 <see cref="Services.Orchestrator.OrchestratorService"/> 推送，行只负责渲染。
/// </summary>
/// <summary>ACP initialize 返回的一条 <c>authMethods</c>（A19 登录入口）。</summary>
public sealed class AuthMethodRow(string id, string? name, string? description)
{
    public string Id { get; } = id;

    public string Label { get; } = string.IsNullOrWhiteSpace(name) ? id : $"{name}（{id}）";

    public string Description { get; } = description ?? "";

    public string Detail => Description.Length > 0 ? Description : "ACP authenticate";
}

/// <summary>快捷键一览的一行（R2 / C16）。</summary>
public sealed class ShortcutRow(string keys, string action)
{
    public string Keys { get; } = keys;

    public string Action { get; } = action;
}

/// <summary>X-04：快捷键浮层的一组（按作用域分组，键位来自单一快捷键表）。</summary>
public sealed class ShortcutGroup(string title, IReadOnlyList<ShortcutRow> rows)
{
    public string Title { get; } = title;

    public IReadOnlyList<ShortcutRow> Rows { get; } = rows;
}
