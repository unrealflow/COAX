using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>B4-4 U-04：事件处理器异常隔离与生产 <c>async void</c> 收口审计。</summary>
public sealed class B4aEventTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop"))
                && Directory.Exists(Path.Combine(dir.FullName, "docs")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录");
    }

    [Fact]
    public async Task UiEventHandler_RunAsync_Captures_And_Reports_Exception()
    {
        var observed = new List<(string Scope, Exception Error)>();
        UiEventHandler.ObserverForTest = (scope, ex) => observed.Add((scope, ex));
        try
        {
            await UiEventHandler.RunAsync(
                () => Task.Run(() => throw new InvalidOperationException("boom")),
                "test.scope");
            var single = Assert.Single(observed);
            Assert.Equal("test.scope", single.Scope);
            Assert.IsType<InvalidOperationException>(single.Error);
        }
        finally
        {
            UiEventHandler.ObserverForTest = null;
        }
    }

    [Fact]
    public async Task UiEventHandler_Fire_Does_Not_Propagate_Exception()
    {
        var observed = 0;
        UiEventHandler.ObserverForTest = (_, _) => Interlocked.Increment(ref observed);
        try
        {
            UiEventHandler.Fire(() => Task.FromException(new InvalidOperationException("fire")), "test.fire");
            for (var i = 0; i < 100 && Volatile.Read(ref observed) == 0; i++)
                await Task.Delay(10);
            Assert.Equal(1, observed);
        }
        finally
        {
            UiEventHandler.ObserverForTest = null;
        }
    }

    [Fact]
    public void Production_Async_Void_Methods_Are_Wrapped_With_Catch()
    {
        var root = RepoRoot();
        var desktop = Path.Combine(root, "desktop", "Coax.Desktop");
        var asyncVoid = new Regex(@"\basync\s+void\b", RegexOptions.Compiled);
        var asyncLambda = new Regex(@"\+=\s*async\b", RegexOptions.Compiled);
        var probeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "desktop/Coax.Desktop/ViewModels/MainWindowViewModel.Probes.cs",
            "desktop/Coax.Desktop/ViewModels/MainWindowViewModel.CardProbes.cs",
            "desktop/Coax.Desktop/Services/ProbeSummary.cs",
            "desktop/Coax.Desktop/Services/Superagent/SuperagentProbeInjection.cs",
        };
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(desktop, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/obj/", StringComparison.Ordinal)
                || normalized.Contains("/bin/", StringComparison.Ordinal)) continue;
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (probeFiles.Contains(relative)) continue;
            var lines = File.ReadAllLines(file);
            if (lines.Length > 0 && lines[0].Trim().StartsWith("#if COAX_PROBE", StringComparison.Ordinal)) continue;
            var probeDepth = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                var raw = lines[i];
                var trimmed = raw.Trim();
                if (trimmed.StartsWith("#if", StringComparison.Ordinal)
                    && trimmed.Contains("COAX_PROBE", StringComparison.Ordinal))
                {
                    probeDepth++;
                    continue;
                }
                if (trimmed.StartsWith("#endif", StringComparison.Ordinal) && probeDepth > 0)
                {
                    probeDepth--;
                    continue;
                }
                if (probeDepth > 0) continue;
                var code = StripLineComment(raw);
                if (!asyncVoid.IsMatch(code) && !asyncLambda.IsMatch(code)) continue;
                if (!MethodBlockContainsCatch(lines, i))
                    offenders.Add($"{relative}:{i + 1}: {code.Trim()}");
            }
        }
        Assert.True(offenders.Count == 0,
            "生产 async void / += async 缺少 catch 包裹：\n" + string.Join("\n", offenders));
    }

    /// <summary>从命中的代码行向后找方法体（首个 { 起做花括号配对），要求方法体自身层级（depth 1）出现 catch。</summary>
    private static bool MethodBlockContainsCatch(string[] lines, int matchLine)
    {
        var start = -1;
        for (var i = matchLine; i < lines.Length && i < matchLine + 8; i++)
        {
            var code = StripLineComment(lines[i]);
            if (i == matchLine && code.Contains("=>", StringComparison.Ordinal))
            {
                // 表达式体：同一条语句上必须自带 catch 或委托给已带 catch 的包装（如 UiEventHandler.Fire）。
                return code.Contains("catch", StringComparison.Ordinal) || code.Contains("UiEventHandler.Fire", StringComparison.Ordinal);
            }
            var brace = code.IndexOf('{');
            if (brace >= 0)
            {
                start = i;
                break;
            }
        }
        if (start < 0) return false;
        var depth = 0;
        var seenBrace = false;
        for (var i = start; i < lines.Length; i++)
        {
            var code = StripLineComment(lines[i]);
            for (var k = 0; k < code.Length; k++)
            {
                var ch = code[k];
                if (ch == '{') { depth++; seenBrace = true; }
                else if (ch == '}') depth--;
                else if (depth == 1 && ch == 'c' && IsWordAt(code, k, "catch")) return true;
            }
            if (seenBrace && depth <= 0) return false;
        }
        return false;
    }

    private static bool IsWordAt(string code, int index, string word)
    {
        if (index + word.Length > code.Length
            || string.CompareOrdinal(code, index, word, 0, word.Length) != 0) return false;
        var before = index == 0 ? ' ' : code[index - 1];
        var after = index + word.Length == code.Length ? ' ' : code[index + word.Length];
        return !(char.IsLetterOrDigit(before) || before == '_')
            && !(char.IsLetterOrDigit(after) || after == '_');
    }

    private static string StripLineComment(string line)
    {
        var idx = line.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? line[..idx] : line;
    }
}
