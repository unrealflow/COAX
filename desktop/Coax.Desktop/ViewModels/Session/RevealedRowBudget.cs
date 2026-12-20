namespace Coax.Desktop.ViewModels;

/// <summary>已展开历史行 / 字符预算记账（U-06 自 SessionRuntime 拆出的计数器策略，行为等价）。</summary>
internal sealed class RevealedRowBudget
{
    public const int MaxRows = 8_000;

    public int Rows { get; private set; }
    public long Chars { get; private set; }

    public void Reserve(IReadOnlyList<TranscriptRow> rows)
    {
        var room = MaxRows - Rows;
        if (room <= 0) return;
        var take = Math.Min(room, rows.Count);
        Rows += take;
        long chars = 0;
        for (var i = 0; i < take; i++) chars += rows[i].EstimatedChars;
        Chars += chars;
    }

    public void Rollback(int rowsBefore, long charsBefore)
    {
        Rows = Math.Min(Rows, Math.Max(0, rowsBefore));
        Chars = Math.Min(Chars, Math.Max(0, charsBefore));
    }

    public void Release(int rows, long chars)
    {
        Rows = Math.Max(0, Rows - rows);
        Chars = Math.Max(0, Chars - chars);
    }

    public void ReleaseOne(long chars)
    {
        if (Rows > 0) Rows--;
        Chars = Math.Max(0, Chars - chars);
    }

    public void Reset()
    {
        Rows = 0;
        Chars = 0;
    }
}