using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// worker 写入基线（对齐 ChatACP <c>workerService</c> 的 <c>writeBaselines</c>）：
/// 第一次写入优先、新文件基线、条数 / 正文上限、Windows 路径键归一。
/// </summary>
internal static class WorkerBaselineScenario
{
    public static void Run(List<string> failures)
    {
        Console.WriteLine("=== 场景 worker-baseline：写前副本 ===");
        var root = Path.Combine(Path.GetTempPath(), "coax-wb-" + Environment.ProcessId);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "note.md");

        var baselines = new WorkerWriteBaselines();
        baselines.Remember(path, "v0\n");
        baselines.Remember(path, "v1\n");
        var first = baselines.Get(path);
        Check(failures, "WB-FIRST-WINS",
            first is { Before: "v0\n", ExistedBefore: true },
            $"before='{first?.Before?.Trim() ?? "(null)"}' existed={first?.ExistedBefore}");

        // Windows 路径键大小写 / 分隔符不敏感（同一文件换写法也要命中）。
        var variant = path.ToUpperInvariant().Replace('\\', '/');
        Check(failures, "WB-KEY-NORMALIZED", baselines.Get(variant) is not null,
            $"lookup='{variant}'");

        var created = Path.Combine(root, "created.md");
        baselines.Remember(created, null);
        var fresh = baselines.Get(created);
        Check(failures, "WB-NEW-FILE", fresh is { Before: "", ExistedBefore: false },
            $"before='{fresh?.Before ?? "(null)"}' existed={fresh?.ExistedBefore}");

        // 正文上限：超过 4 MiB 的基线不保留（不把大文件常驻内存）。
        var big = Path.Combine(root, "big.txt");
        baselines.Remember(big, new string('x', WorkerWriteBaselines.MaxChars + 1));
        Check(failures, "WB-BODY-CAP", baselines.Get(big) is null,
            $"stored={baselines.Get(big) is not null}");

        // 条数上限：超过后丢最早的一条。
        for (var i = 0; i < WorkerWriteBaselines.MaxEntries + 2; i++)
            baselines.Remember(Path.Combine(root, $"cap-{i}.md"), "v" + i);
        Check(failures, "WB-ENTRY-CAP",
            baselines.Count == WorkerWriteBaselines.MaxEntries && baselines.Get(path) is null,
            $"count={baselines.Count} oldest={baselines.Get(path) is not null}");

        baselines.Clear();
        Check(failures, "WB-CLEAR", baselines.Count == 0, $"count={baselines.Count}");

        try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 临时目录 */ }
        Console.WriteLine();
    }

    private static void Check(List<string> failures, string name, bool pass, string detail)
    {
        Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] {name} · {detail}");
        if (!pass) failures.Add($"{name}: {detail}");
    }
}
