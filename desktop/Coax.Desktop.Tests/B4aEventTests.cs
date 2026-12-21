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
            var source = File.ReadAllText(file);
            if (source.TrimStart().StartsWith("#if COAX_PROBE", StringComparison.Ordinal)) continue;
            foreach (var (line, code) in FindUnwrappedAsyncVoidOffenders(source))
                offenders.Add($"{relative}:{line + 1}: {code.Trim()}");
        }
        Assert.True(offenders.Count == 0,
            "生产 async void / += async 缺少 catch 包裹：\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Scanner_Scans_Else_Branch_Of_Probe_Conditional()
    {
        var source = "class C\n{\n" +
                     "#if COAX_PROBE\n" +
                     "    async void ProbeOnly() { }\n" +
                     "#else\n" +
                     "    async void ProductionOnly() { }\n" +
                     "#endif\n" +
                     "#if !COAX_PROBE\n" +
                     "    async void ProductionInverted() { }\n" +
                     "#else\n" +
                     "    async void ProbeInverted() { }\n" +
                     "#endif\n" +
                     "#if COAX_PROBE\n" +
                     "    void ProbeBranch()\n" +
                     "#elif OTHER\n" +
                     "    async void ProductionElif() { }\n" +
                     "#endif\n" +
                     "}\n";
        var lines = FindUnwrappedAsyncVoidOffenders(source).Select(o => o.Code.Trim()).ToList();
        Assert.Equal(new[]
        {
            "async void ProductionOnly() { }",
            "async void ProductionInverted() { }",
            "async void ProductionElif() { }",
        }, lines.ToArray());
    }

    [Fact]
    public void Scanner_Ignores_Literals_And_Comments_But_Keeps_Code_After_Url_String()
    {
        var source =
            "class C\n{\n" +
            "    void A() { var url = \"http://example.com\"; }\n" +
            "    async void Real() { }\n" +
            "    string Raw = \"async void Fake() { }\";\n" +
            "    /* async void BlockCommented() { } */\n" +
            "    // async void LineCommented() { }\n" +
            "    void B() { var s = \"/* not a comment\"; async void AfterString() { } }\n" +
            "    async void Wrapped() { try { } catch (Exception) { } }\n" +
            "    string Verbatim = @\"async void \"\"VerbatimFake\"\"() { }\";\n" +
            "}\n";
        var lines = FindUnwrappedAsyncVoidOffenders(source).Select(o => o.Code.Trim()).ToList();
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("async void Real()", lines[0]);
        Assert.Contains("async void AfterString()", lines[1]);
    }

    /// <summary>
    /// 扫描生产代码里未被 catch 包裹的 <c>async void</c> / <c>+= async</c>。
    /// 先去掉注释与字符串（保留行号），再按预处理分支跳过 <c>#if COAX_PROBE</c> 的探针分支，
    /// 但 <c>#else</c> / <c>#elif</c> 的生产分支照常扫描。
    /// </summary>
    internal static List<(int Line, string Code)> FindUnwrappedAsyncVoidOffenders(string source)
    {
        var normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var codeLines = StripCommentsAndStrings(normalized);
        var asyncVoid = new Regex(@"\basync\s+void\b", RegexOptions.Compiled);
        var asyncLambda = new Regex(@"\+=\s*async\b", RegexOptions.Compiled);
        var negatedProbe = new Regex(@"!\s*COAX_PROBE", RegexOptions.Compiled);
        var stack = new Stack<(bool Hidden, bool InvertedProbe)>();
        var offenders = new List<(int Line, string Code)>();
        for (var i = 0; i < rawLines.Length && i < codeLines.Length; i++)
        {
            var directive = rawLines[i].Trim();
            if (directive.StartsWith("#if", StringComparison.Ordinal))
            {
                var probe = directive.Contains("COAX_PROBE", StringComparison.Ordinal);
                var negated = probe && negatedProbe.IsMatch(directive);
                stack.Push((probe && !negated, probe && negated));
                continue;
            }
            if (directive.StartsWith("#elif", StringComparison.Ordinal))
            {
                if (stack.Count == 0) continue;
                stack.Pop();
                var probe = directive.Contains("COAX_PROBE", StringComparison.Ordinal);
                var negated = probe && negatedProbe.IsMatch(directive);
                stack.Push((probe && !negated, probe && negated));
                continue;
            }
            if (directive.StartsWith("#else", StringComparison.Ordinal))
            {
                if (stack.Count == 0) continue;
                var frame = stack.Pop();
                // 只有 `#if !COAX_PROBE ... #else` 的 else 分支是探针；其他情况都是生产分支。
                stack.Push((frame.InvertedProbe, false));
                continue;
            }
            if (directive.StartsWith("#endif", StringComparison.Ordinal))
            {
                if (stack.Count > 0) stack.Pop();
                continue;
            }
            if (stack.Any(f => f.Hidden)) continue;
            var code = codeLines[i];
            if (!asyncVoid.IsMatch(code) && !asyncLambda.IsMatch(code)) continue;
            if (!MethodBlockContainsCatch(codeLines, i)) offenders.Add((i, code));
        }
        return offenders;
    }

    private enum LexState { Normal, LineComment, BlockComment, String, VerbatimString, Char, RawString }

    /// <summary>去掉注释与字面量内容（保留换行与行数），供预处理分支与 async void 扫描共用。</summary>
    internal static string[] StripCommentsAndStrings(string source)
    {
        var text = source.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = new List<System.Text.StringBuilder> { new() };
        var state = LexState.Normal;
        var rawQuotes = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\n')
            {
                lines.Add(new System.Text.StringBuilder());
                if (state is LexState.LineComment or LexState.String or LexState.Char) state = LexState.Normal;
                continue;
            }
            var current = lines[^1];
            switch (state)
            {
                case LexState.LineComment:
                    continue;
                case LexState.BlockComment:
                    if (ch == '*' && i + 1 < text.Length && text[i + 1] == '/')
                    {
                        state = LexState.Normal;
                        i++;
                    }
                    continue;
                case LexState.String:
                    if (ch == '\\' && i + 1 < text.Length) { i++; continue; }
                    if (ch == '"') state = LexState.Normal;
                    continue;
                case LexState.VerbatimString:
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
                        state = LexState.Normal;
                    }
                    continue;
                case LexState.Char:
                    if (ch == '\\' && i + 1 < text.Length) { i++; continue; }
                    if (ch == '\'') state = LexState.Normal;
                    continue;
                case LexState.RawString:
                    if (ch == '"')
                    {
                        var count = 0;
                        while (i + count < text.Length && text[i + count] == '"') count++;
                        if (count >= rawQuotes)
                        {
                            i += rawQuotes - 1;
                            state = LexState.Normal;
                        }
                        else
                        {
                            i += count - 1;
                        }
                    }
                    continue;
                default:
                    if (ch == '/' && i + 1 < text.Length && text[i + 1] == '/')
                    {
                        state = LexState.LineComment;
                        i++;
                        continue;
                    }
                    if (ch == '/' && i + 1 < text.Length && text[i + 1] == '*')
                    {
                        state = LexState.BlockComment;
                        i++;
                        continue;
                    }
                    if (ch == '@' && i + 1 < text.Length && text[i + 1] == '"')
                    {
                        state = LexState.VerbatimString;
                        i++;
                        continue;
                    }
                    if (ch == '@' && i + 2 < text.Length && text[i + 1] == '$' && text[i + 2] == '"')
                    {
                        state = LexState.VerbatimString;
                        i += 2;
                        continue;
                    }
                    if (ch == '$')
                    {
                        var j = i + 1;
                        while (j < text.Length && text[j] == '$') j++;
                        if (j < text.Length && text[j] == '@')
                        {
                            state = LexState.VerbatimString;
                            i = j;
                            continue;
                        }
                        if (j < text.Length && text[j] == '"')
                        {
                            var count = 1;
                            while (j + count < text.Length && text[j + count] == '"') count++;
                            if (count >= 3)
                            {
                                state = LexState.RawString;
                                rawQuotes = count;
                                i = j + count - 1;
                                continue;
                            }
                            state = LexState.String;
                            i = j;
                            continue;
                        }
                    }
                    if (ch == '"')
                    {
                        var count = 1;
                        while (i + count < text.Length && text[i + count] == '"') count++;
                        if (count >= 3)
                        {
                            state = LexState.RawString;
                            rawQuotes = count;
                            i += count - 1;
                            continue;
                        }
                        state = LexState.String;
                        continue;
                    }
                    if (ch == '\'')
                    {
                        state = LexState.Char;
                        continue;
                    }
                    current.Append(ch);
                    break;
            }
        }
        return lines.Select(builder => builder.ToString()).ToArray();
    }

    /// <summary>从命中的代码行向后找方法体（首个 { 起做花括号配对），要求方法体自身层级（depth 1）出现 catch。</summary>
    private static bool MethodBlockContainsCatch(string[] codeLines, int matchLine)
    {
        var start = -1;
        for (var i = matchLine; i < codeLines.Length && i < matchLine + 8; i++)
        {
            var code = codeLines[i];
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
        for (var i = start; i < codeLines.Length; i++)
        {
            var code = codeLines[i];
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
}
