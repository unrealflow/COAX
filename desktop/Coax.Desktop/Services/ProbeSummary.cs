using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// 取证探针的机器可读出口：把 <c>--shot</c> 目录里各 <c>*.probe.txt</c> 的断言行汇总成
/// <c>probe.json</c>，并按「全绿 0 / 有红 1 / 未跑完 2」收口进程退出码。
/// 断言来源是探针自己写进报告的 <c>ok=True/False</c> 与 <c>.assert.* pass/fail</c> 行，
/// 不另建一套结论存储，报告与 JSON 永远同源。
/// </summary>
internal static class ProbeSummary
{
    public const string FileName = "probe.json";

    /// <summary>
    /// 快探针档位（<c>COAX_PROBE_FAST=1</c>）：只跳过截图 / 布局树 / 样式转储，
    /// 采样与断言照跑。快档产物不作为验收证据，验收仍跑全量取证。
    /// </summary>
    public static bool Fast => Environment.GetEnvironmentVariable("COAX_PROBE_FAST") == "1";

    /// <summary>本次运行是否由某个 <c>COAX_PROBE_*</c> 探针触发（截图流程本身不算）。</summary>
    public static bool ProbeRequested
    {
        get
        {
            foreach (var key in Environment.GetEnvironmentVariables().Keys)
                if (key is string name && name.StartsWith("COAX_PROBE", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    /// <summary>
    /// 扫描报告目录、写 <c>probe.json</c> 并返回退出码。
    /// 没有报告 = 探针没跑完（2）；有红项 = 1；全绿 = 0。
    /// </summary>
    public static int Commit(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            Console.WriteLine("PROBE-INCOMPLETE 取证目录不存在");
            return 2;
        }

        var reports = Directory.EnumerateFiles(dir, "*.probe.txt")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        if (reports.Count == 0)
        {
            Console.WriteLine("PROBE-INCOMPLETE 没有 *.probe.txt（探针未跑完或提前退出）");
            return 2;
        }

        var assertions = new JsonArray();
        var passed = 0;
        var failed = 0;
        foreach (var path in reports)
        {
            foreach (var line in File.ReadLines(path))
            {
                if (!TryReadAssertion(line, out var stage, out var ok)) continue;
                // 显式转 JsonNode 走非泛型 Add 重载：泛型 Add<T> 在 AOT / trim 下报 IL2026 / IL3050。
                assertions.Add((JsonNode)new JsonObject
                {
                    ["stage"] = stage,
                    ["ok"] = ok,
                    ["detail"] = line.Trim(),
                });
                if (ok) passed++;
                else failed++;
            }
        }

        var names = reports.Select(path => Path.GetFileName(path)!).ToList();
        if (passed + failed == 0)
        {
            // 有报告文件但没有一条可识别断言：探针没跑完，不能算全绿。
            var incomplete = new JsonObject
            {
                ["probe"] = string.Join("+", names.Select(CleanName)),
                ["dir"] = dir,
                ["generatedAt"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                ["elapsedMs"] = Program.StartedAt.ElapsedMilliseconds,
                ["reports"] = new JsonArray(names.Select(name => (JsonNode)JsonValue.Create(name)!).ToArray()),
                ["total"] = 0,
                ["passed"] = 0,
                ["failed"] = 0,
                ["incomplete"] = true,
                ["assertions"] = assertions,
            };
            var incompletePath = Path.Combine(dir, FileName);
            File.WriteAllText(incompletePath,
                incomplete.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("PROBE-INCOMPLETE 报告里没有可识别断言（缺少 ok= 或 .assert. 行）");
            Console.WriteLine($"PROBE-JSON {incompletePath}");
            return 2;
        }

        var probeName = string.Join("+", names.Select(CleanName));
        var summary = new JsonObject
        {
            ["probe"] = probeName,
            ["dir"] = dir,
            ["generatedAt"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            ["elapsedMs"] = Program.StartedAt.ElapsedMilliseconds,
            ["reports"] = new JsonArray(names.Select(name => (JsonNode)JsonValue.Create(name)!).ToArray()),
            ["total"] = passed + failed,
            ["passed"] = passed,
            ["failed"] = failed,
            ["incomplete"] = false,
            ["assertions"] = assertions,
        };
        var summaryPath = Path.Combine(dir, FileName);
        File.WriteAllText(summaryPath, summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine($"PROBE {probeName} total={passed + failed} pass={passed} fail={failed} " +
                          $"elapsedMs={Program.StartedAt.ElapsedMilliseconds} → exit={(failed > 0 ? 1 : 0)}");
        Console.WriteLine($"PROBE-JSON {summaryPath}");
        foreach (var node in assertions)
        {
            if (node is not JsonObject entry) continue;
            if (entry["ok"] is JsonValue value && value.GetValue<bool>()) continue;
            Console.WriteLine($"PROBE-FAIL {entry["stage"]} :: {entry["detail"]}");
        }
        return failed > 0 ? 1 : 0;
    }

    /// <summary>从一行报告文本里读出断言（阶段名 + 结论）；其余行返回 false。</summary>
    private static bool TryReadAssertion(string line, out string stage, out bool ok)
    {
        stage = "";
        ok = false;
        var text = line.Trim();
        if (text.Length == 0 || text[0] == '#') return false;

        var assertAt = text.IndexOf(".assert.", StringComparison.Ordinal);
        if (assertAt >= 0)
        {
            var stop = text.IndexOf(' ');
            if (stop <= assertAt) return false;
            stage = text[..stop];
            var passAt = text.IndexOf(" pass", StringComparison.Ordinal);
            var failAt = text.IndexOf(" fail", StringComparison.Ordinal);
            if (passAt < 0 && failAt < 0) return false;
            ok = passAt >= 0 && (failAt < 0 || passAt < failAt);
            return true;
        }

        var resultAt = text.IndexOf("RESULT:", StringComparison.Ordinal);
        if (resultAt >= 0)
        {
            var verdict = text[(resultAt + "RESULT:".Length)..].TrimStart();
            if (verdict.StartsWith("PASS", StringComparison.OrdinalIgnoreCase))
            {
                stage = resultAt > 0 ? text[..resultAt].Trim() : "RESULT";
                ok = true;
                return true;
            }
            if (verdict.StartsWith("FAIL", StringComparison.OrdinalIgnoreCase))
            {
                stage = resultAt > 0 ? text[..resultAt].Trim() : "RESULT";
                ok = false;
                return true;
            }
        }

        var okAt = text.IndexOf(" ok=", StringComparison.Ordinal);
        if (okAt <= 0) return false;
        stage = text[..okAt].Trim();
        ok = text[(okAt + 4)..].StartsWith("True", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    /// <summary>报告文件名 → 探针名（<c>70-fold.probe.txt</c> → <c>fold</c>）。</summary>
    private static string CleanName(string file)
    {
        var name = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file));
        var start = 0;
        while (start < name.Length && char.IsDigit(name[start])) start++;
        if (start < name.Length && name[start] is '-' or '_') start++;
        return start < name.Length ? name[start..] : name;
    }
}
