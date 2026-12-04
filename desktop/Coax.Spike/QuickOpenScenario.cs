using System.Diagnostics;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// Ctrl+P 索引基准：可先造 N 个文件，再量冷建索引耗时、索引常驻内存与各查询的
/// p50/p95/max 延迟（每项 20 次，前 3 次预热）。
/// 用法：Coax.Spike quickopen &lt;root&gt; [genCount] [outFile]
/// </summary>
internal static class QuickOpenScenario
{
    public static Task RunAsync(string root, int genCount, string? outFile, List<string> failures)
    {
        Directory.CreateDirectory(root);
        if (genCount > 0)
        {
            var gen = Stopwatch.StartNew();
            Generate(root, genCount);
            gen.Stop();
            Console.WriteLine($"gen: files={genCount} dirs=1000 elapsedMs={gen.ElapsedMilliseconds}");
        }

        // 先量一次常驻基线，再建索引；两次都做完整 GC，差值是索引本身占的托管内存。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heapBefore = GC.GetTotalMemory(true);

        var build = Stopwatch.StartNew();
        using var ready = new ManualResetEventSlim(false);
        QuickOpenService.EnsureBuilt(root, () => ready.Set());
        if (!ready.Wait(TimeSpan.FromSeconds(180)))
        {
            failures.Add("quickopen: build timeout");
            return Task.CompletedTask;
        }
        build.Stop();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heapAfter = GC.GetTotalMemory(true);

        var lines = new List<string>
        {
            $"root={root}",
            $"gen={genCount} buildMs={build.ElapsedMilliseconds} heapBeforeMB={heapBefore / 1024.0 / 1024.0:0.0} " +
            $"heapAfterMB={heapAfter / 1024.0 / 1024.0:0.0} indexMB={(heapAfter - heapBefore) / 1024.0 / 1024.0:0.0}",
        };

        string[] queries = ["", "a", "e", "s", "ma", "main", "mainwindow", "view", "widget", "0123", "readme", "zzz-none"];
        foreach (var q in queries)
        {
            for (var i = 0; i < 3; i++) QuickOpenService.Search(root, q, 40);
            var times = new List<double>(20);
            var allocs = new List<long>(20);
            IReadOnlyList<QuickOpenHit> hits = [];
            for (var i = 0; i < 20; i++)
            {
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                hits = QuickOpenService.Search(root, q, 40);
                sw.Stop();
                allocs.Add(GC.GetAllocatedBytesForCurrentThread() - allocBefore);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            allocs.Sort();
            lines.Add($"q='{q}' hits={hits.Count} p50={times[times.Count / 2]:0.00} " +
                      $"p95={times[Math.Min(times.Count - 1, (int)(times.Count * 0.95))]:0.00} max={times[^1]:0.00} " +
                      $"allocKB(p50)={allocs[allocs.Count / 2] / 1024.0:0.0}");
        }

        // 连续输入：按真实键入顺序每次多一个字符，逐步量单次延迟（每步 10 次取 p50），
        // 用来回答「十万文件下边打边搜会不会卡」。
        string[] typed = ["w", "wi", "wid", "widg", "widge", "widget", "widget0", "widget00"];
        var typedP50 = new List<string>(typed.Length);
        foreach (var q in typed)
        {
            for (var i = 0; i < 3; i++) QuickOpenService.Search(root, q, 40);
            var times = new List<double>(10);
            for (var i = 0; i < 10; i++)
            {
                var sw = Stopwatch.StartNew();
                QuickOpenService.Search(root, q, 40);
                sw.Stop();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            typedP50.Add($"{q}:{times[times.Count / 2]:0.00}");
        }
        lines.Add("typedP50Ms=" + string.Join(",", typedP50));

        foreach (var line in lines) Console.WriteLine(line);
        if (!string.IsNullOrWhiteSpace(outFile))
        {
            File.WriteAllLines(outFile, lines);
            Console.WriteLine($"written {outFile}");
        }
        return Task.CompletedTask;
    }

    private static void Generate(string root, int count)
    {
        var exts = new[] { ".cs", ".axaml", ".md", ".json", ".ts" };
        var perDir = 100;
        for (var i = 0; i < count; i++)
        {
            var area = i / (perDir * 40);
            var pkg = i / perDir % 40;
            var dir = Path.Combine(root, "src", $"area{area:D2}", $"pkg{pkg:D2}");
            Directory.CreateDirectory(dir);
            var ext = exts[i % exts.Length];
            var path = Path.Combine(dir, $"Widget{i:D6}{ext}");
            using var _ = File.Create(path);
        }
    }
}
