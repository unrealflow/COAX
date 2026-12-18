namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// 回报后的自动继续链（设计文档 §3.6）：最多连续 3 轮，用户亲自发消息清零。
/// 该计数只属于 Super 会话，不复用会话级 <c>runtime.AutoContinues</c> / <c>autoContinue.maxConsecutive</c>。
/// </summary>
public sealed class SuperagentAutoContinue
{
    public const int MaxRounds = 3;

    private readonly object _gate = new();
    private int _rounds;

    public int Rounds
    {
        get { lock (_gate) return _rounds; }
    }

    public bool CanRun
    {
        get { lock (_gate) return _rounds < MaxRounds; }
    }

    /// <summary>尝试开一轮自动继续：达到上限返回 0，否则返回本轮序号（1..3）。</summary>
    public int TryBegin()
    {
        lock (_gate)
        {
            if (_rounds >= MaxRounds) return 0;
            return ++_rounds;
        }
    }

    /// <summary>用户亲自发消息：自动链清零。</summary>
    public void OnUserMessage()
    {
        lock (_gate) _rounds = 0;
    }

    /// <summary>回合没有真正开始（忙碌早退 / 模型不可用）：回退这一轮额度，链状态未被后续轮改写时才生效。</summary>
    public void Rollback(int round)
    {
        lock (_gate)
        {
            if (round > 0 && _rounds == round) _rounds = round - 1;
        }
    }

    public void Reset()
    {
        lock (_gate) _rounds = 0;
    }
}
