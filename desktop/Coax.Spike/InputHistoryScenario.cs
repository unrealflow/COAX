using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// composer ↑/↓ 历史（ChatACP <c>Composer.tsx</c> C17 语义）的确定性断言。
/// 覆盖：入栈去空白 / 连续重复不入栈、首次 ↑ 暂存草稿、↑ 到最早一条停住、
/// ↓ 越过最新一条回落草稿、Reset 退出浏览、容量裁剪。
/// </summary>
internal static class InputHistoryScenario
{
    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== 场景 terminal-input-history：composer ↑/↓ 历史回合输入 ===");

        var history = new InputHistory(3);
        Check(failures, "空历史 ↑ 不改输入", history.MoveUp("draft") is null);
        Check(failures, "空历史 ↓ 不改输入", history.MoveDown() is null);
        Check(failures, "空白不入栈", !history.Remember("   ") && history.Count == 0);

        history.Remember("first");
        history.Remember("first ");              // trim 后与上一条相同 → 不入栈
        history.Remember("second");
        Check(failures, "连续重复不入栈", history.Count == 2);
        Check(failures, "入栈即退出浏览", !history.IsBrowsing);

        var draft = "半截草稿";
        Check(failures, "首次 ↑ 取最新一条", history.MoveUp(draft) == "second");
        Check(failures, "↑ 后进入浏览态", history.IsBrowsing);
        Check(failures, "再 ↑ 取上一条", history.MoveUp("ignored") == "first");
        Check(failures, "到最早一条后 ↑ 不动", history.MoveUp("ignored") is null);

        Check(failures, "↓ 回到较新一条", history.MoveDown() == "second");
        Check(failures, "↓ 越过最新一条回落草稿", history.MoveDown() == draft);
        Check(failures, "回落草稿即退出浏览", !history.IsBrowsing);
        Check(failures, "退出后再 ↓ 不改输入", history.MoveDown() is null);

        // 再次进入：草稿重新暂存（ChatACP 每次首步都覆盖 savedDraft）。
        Check(failures, "再次 ↑ 仍取最新", history.MoveUp("第二稿") == "second");
        history.Reset();
        Check(failures, "Reset 退出浏览", !history.IsBrowsing);
        Check(failures, "Reset 后 ↑ 从最新开始（草稿重存）", history.MoveUp("第三稿") == "second");
        Check(failures, "Reset 后 ↓ 一次性回落当时草稿", history.MoveDown() == "第三稿");

        // 容量：最多 3 条，最旧的被裁掉。
        history.Reset();
        history.Remember("a");
        history.Remember("b");
        history.Remember("c");
        history.Remember("d");
        Check(failures, "容量裁剪保留 3 条", history.Count == 3);
        Check(failures, "裁剪后最早一条是 b", history.MoveUp("x") == "d" && history.MoveUp("x") == "c"
            && history.MoveUp("x") == "b" && history.MoveUp("x") is null);

        Console.WriteLine($"count={history.Count} entries=[{string.Join(" | ", history.Entries)}]");
        Console.WriteLine();
    }

    private static void Check(List<string> failures, string what, bool ok)
    {
        Console.WriteLine($"  [{(ok ? "OK" : "FAIL")}] {what}");
        if (!ok) failures.Add("terminal-input-history: " + what);
    }
}
