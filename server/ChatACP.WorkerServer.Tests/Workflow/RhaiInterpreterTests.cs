using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using Xunit;
// RhaiInterpreterTests.cs — lexer / parser / semantics / control flow / meta /
// host mock / disabled functions / runtime safety. Ported from
// src/__tests__/rhai/rhaiInterpreter.test.ts (+ interpolation coverage).

using ChatACP.WorkerServer.Core.Workflow.Rhai;

namespace ChatACP.WorkerServer.Tests.Workflow;

public class RhaiInterpreterTests
{
    private static RhaiMap MakeArgs(string input = "test input")
    {
        var m = new RhaiMap();
        m.Set("input", RhaiValue.Str(input));
        return m;
    }

    private static Task<EvalOutcome> RunAsync(string src, IRhaiHost? host = null, long maxOps = RhaiLimits.MaxOps)
        => Interp.EvalScript(new EvalOptions
        {
            Src = src,
            Args = RhaiValue.Map(MakeArgs()),
            Host = host ?? new CannedTestHost(),
            Ct = CancellationToken.None,
            MaxOps = maxOps,
        });

    private static string S(EvalOutcome r) => Stdlib.ToStr(r.Result ?? RhaiValue.Unit);
    private static long L(EvalOutcome r) => (r.Result ?? RhaiValue.Unit).I;
    private static bool B(EvalOutcome r) => (r.Result ?? RhaiValue.Unit).B;

    // ── lexer ──────────────────────────────────────────────────

    [Fact]
    public void Lexer_tokenizes_basic_tokens()
    {
        var tokens = Lexer.Lex("let x = 42;");
        Assert.Equal(TokenType.Let, tokens[0].Type);
        Assert.Equal(TokenType.Ident, tokens[1].Type);
        Assert.Equal(TokenType.Int, tokens[3].Type);
    }

    [Fact]
    public void Lexer_tokenizes_string_escapes()
    {
        var tokens = Lexer.Lex("\"hello\\nworld\"");
        Assert.Equal(TokenType.String, tokens[0].Type);
        Assert.Equal("hello\nworld", tokens[0].Lexeme);
    }

    [Fact]
    public void Lexer_tokenizes_hash_brace_for_map()
    {
        var tokens = Lexer.Lex("#{ a: 1 }");
        Assert.Equal(TokenType.HashBrace, tokens[0].Type);
    }

    [Fact]
    public void Lexer_tokenizes_reserved_keywords()
    {
        var tokens = Lexer.Lex("let shared = 1;");
        Assert.Equal(TokenType.Reserved, tokens[1].Type);
    }

    [Fact]
    public void Lexer_handles_line_and_block_comments()
    {
        var tokens = Lexer.Lex("// comment\nlet x = 1; /* block */ let y = 2;");
        var idents = tokens.Where(t => t.Type == TokenType.Ident).Select(t => t.Lexeme).ToList();
        Assert.Equal(["x", "y"], idents);
    }

    // ── parser ─────────────────────────────────────────────────

    [Fact]
    public void Parser_parses_let_meta_as_first_statement()
    {
        var prog = Parser.Parse("let meta = #{ name: \"test\", description: \"d\" };");
        var let = Assert.IsType<LetStmt>(prog.Stmts[0]);
        Assert.Equal("meta", let.Name);
    }

    [Fact]
    public void Parser_parses_if_expression()
    {
        var prog = Parser.Parse("let x = if true { 1 } else { 2 };");
        var let = Assert.IsType<LetStmt>(prog.Stmts[0]);
        Assert.IsType<IfExprNode>(let.Init);
    }

    [Fact]
    public void Parser_parses_for_loop()
    {
        var prog = Parser.Parse("for x in [1, 2, 3] { log(x); }");
        Assert.IsType<ForStmt>(prog.Stmts[0]);
    }

    [Fact]
    public void Parser_parses_fn_declaration()
    {
        var prog = Parser.Parse("fn add(a, b) { a + b }");
        Assert.IsType<FnDeclStmt>(prog.Stmts[0]);
    }

    [Fact]
    public void Parser_parses_try_catch()
    {
        var prog = Parser.Parse("try { throw \"e\"; } catch(e) { log(e); }");
        Assert.IsType<TryStmt>(prog.Stmts[0]);
    }

    [Fact]
    public void Parser_rejects_reserved_keyword_as_identifier()
    {
        Assert.Throws<ParseException>(() => Parser.Parse("let shared = 1;"));
    }

    [Fact]
    public void Parser_parses_map_with_string_key_type()
    {
        var prog = Parser.Parse("let m = #{ \"type\": \"foo\" };");
        Assert.IsType<LetStmt>(prog.Stmts[0]);
    }

    // ── 字符串插值（backtick template，TS 版无、C# 版补充并锁定）──

    [Fact]
    public async Task Interpolation_basic_expression()
    {
        var result = await RunAsync("complete(`hello ${1 + 1} world`)");
        Assert.Equal("hello 2 world", S(result));
    }

    [Fact]
    public async Task Interpolation_variables_and_methods()
    {
        var result = await RunAsync("let n = 7; complete(`n=${n} upper=${\"ab\".to_upper()}`)");
        Assert.Equal("n=7 upper=AB", S(result));
    }

    [Fact]
    public async Task Interpolation_escape_dollar_keeps_literal()
    {
        var result = await RunAsync("complete(`a\\${1 + 1}b`)");
        Assert.Equal("a${1 + 1}b", S(result));
    }

    [Fact]
    public async Task Interpolation_escape_backtick_and_map_inside()
    {
        var result = await RunAsync("complete(`a\\`b${\"#{x: 1}\".len()}`)");
        Assert.Equal("a`b7", S(result));
    }

    // ── semantics ──────────────────────────────────────────────

    [Fact]
    public async Task Unit_equality_check_with_eqeq()
    {
        var result = await RunAsync("let x = (); if x == () { complete(\"empty\") } else { complete(\"not\") }");
        Assert.Equal("empty", S(result));
    }

    [Fact]
    public async Task Plus_equal_string_concatenation()
    {
        var result = await RunAsync("let s = \"a\"; s += \"b\"; complete(s)");
        Assert.Equal("ab", S(result));
    }

    [Fact]
    public async Task Number_plus_string_fails()
    {
        var result = await RunAsync("let x = 1 + \"a\";");
        Assert.Equal("failed", result.Kind);
    }

    [Fact]
    public async Task String_indexing_yields_char()
    {
        var result = await RunAsync("let s = \"abc\"; let c = s[0]; complete(type_of(c))");
        Assert.Equal("char", S(result));
    }

    [Fact]
    public async Task Trim_modifies_in_place_and_returns_unit()
    {
        var result = await RunAsync("let s = \"  hi  \"; let r = s.trim(); complete(type_of(r))");
        Assert.Equal("()", S(result));
    }

    [Fact]
    public async Task For_loop_iterates_array()
    {
        var result = await RunAsync("let sum = 0; for x in [1, 2, 3] { sum += x; } complete(sum)");
        Assert.Equal(6L, L(result));
    }

    [Fact]
    public async Task While_loop_with_break()
    {
        var result = await RunAsync("let i = 0; while true { i += 1; if i >= 3 { break; } } complete(i)");
        Assert.Equal(3L, L(result));
    }

    [Fact]
    public async Task Fn_recursion_fib()
    {
        var result = await RunAsync("fn fib(n) { if n <= 1 { 1 } else { fib(n-1) + fib(n-2) } } complete(fib(5))");
        Assert.Equal(8L, L(result));
    }

    [Fact]
    public async Task Statement_if_with_unit_body_does_not_truncate_following_statements()
    {
        var host = new CannedTestHost();
        var result = await RunAsync("if true { log(\"branch\") } log(\"after\"); complete(\"ok\")", host);
        Assert.Equal("ok", S(result));
        Assert.Equal(["branch", "after"], host.Logs);
    }

    [Fact]
    public async Task For_loop_body_ending_with_if_statement_iterates_fully()
    {
        var host = new CannedTestHost();
        var result = await RunAsync("let n = 0; for x in [1, 2, 3] { n += 1; if x >= 0 { log(\"x\") } } complete(n)", host);
        Assert.Equal(3L, L(result));
        Assert.Equal(["x", "x", "x"], host.Logs);
    }

    [Fact]
    public async Task Operator_precedence_arithmetic_and_comparison()
    {
        var result = await RunAsync("complete(1 + 2 * 3 - 4 / 2)");
        Assert.Equal(5L, L(result));
        var cmp = await RunAsync("complete(1 + 1 == 2 && (3 < 4 || false))");
        Assert.True(B(cmp));
        var str = await RunAsync("complete(\"a\" + \"b\" == \"ab\")");
        Assert.True(B(str));
    }

    [Fact]
    public async Task Int_division_truncates_and_modulo()
    {
        Assert.Equal(3L, L(await RunAsync("complete(6 / 2)")));
        Assert.Equal(1L, L(await RunAsync("complete(7 % 2)")));
        var f = await RunAsync("complete(7 / 2.0)");
        Assert.Equal(RhaiKind.Float, f.Result!.Kind);
        Assert.Equal(3.5, f.Result!.D, 10);
        Assert.Equal("failed", (await RunAsync("complete(1 / 0)")).Kind);
    }

    [Fact]
    public async Task Unary_negation_and_not()
    {
        Assert.Equal(-4L, L(await RunAsync("complete(-4)")));
        Assert.False(B(await RunAsync("complete(!true)")));
        Assert.True(B(await RunAsync("complete(!())")));
    }

    [Fact]
    public async Task Array_and_map_literals_with_index_and_field()
    {
        var result = await RunAsync(
            "let a = [1, 2, 3]; a.push(4); let m = #{ name: \"x\", nested: #{ v: 2 } };" +
            "complete(m.nested.v + a[3] + a.len())");
        Assert.Equal(10L, L(result));
    }

    [Fact]
    public async Task Map_keys_preserve_insertion_order()
    {
        var r2 = await RunAsync("let m = #{ b: 1, a: 2 }; complete(to_string(m.keys()))");
        Assert.Equal("[b, a]", S(r2));
    }

    [Fact]
    public async Task String_method_chain()
    {
        var result = await RunAsync("complete(\"hello world\".replace(\"world\", \"rhai\").to_upper())");
        Assert.Equal("HELLO RHAI", S(result));
    }

    [Fact]
    public async Task Json_encode_and_fingerprint_shape()
    {
        var result = await RunAsync("complete(json_encode(#{ a: 1, b: [true, \"s\"] }))");
        Assert.Equal("{\"a\":1,\"b\":[true,\"s\"]}", S(result));
        var fp = await RunAsync("complete(fingerprint(\"abc\"))");
        Assert.Matches("^[0-9a-f]{16}$", S(fp));
    }

    // ── control tokens ─────────────────────────────────────────

    [Fact]
    public async Task Complete_cannot_be_caught()
    {
        var result = await RunAsync("try { complete(\"done\") } catch(e) { complete(\"caught\") }");
        Assert.Equal("done", S(result));
    }

    [Fact]
    public async Task Throw_can_be_caught()
    {
        var result = await RunAsync("try { throw \"boom\" } catch(e) { complete(e) }");
        Assert.Equal("boom", S(result));
    }

    [Fact]
    public async Task Return_inside_fn_and_block_expr()
    {
        var result = await RunAsync("fn f() { return 42; } complete(f())");
        Assert.Equal(42L, L(result));
        var viaIf = await RunAsync("let x = if true { return 7; } else { 0 }; complete(x)");
        Assert.Equal(7L, L(viaIf));
    }

    // ── runtime safety / limits ────────────────────────────────

    [Fact]
    public async Task Map_clear_then_to_string_no_crash()
    {
        var result = await RunAsync("let m = #{ a: 1, b: 2 }; m.clear(); complete(type_of(m))");
        Assert.Equal("completed", result.Kind);
    }

    [Fact]
    public async Task For_over_non_iterable_int_fails()
    {
        var result = await RunAsync("for x in 3 { log(\"no\"); }");
        Assert.Equal("failed", result.Kind);
    }

    [Fact]
    public async Task Trim_modifies_string_value()
    {
        var result = await RunAsync("let s = \"  hi  \"; s.trim(); complete(s)");
        Assert.Equal("hi", S(result));
    }

    [Fact]
    public async Task Exceeds_max_operations()
    {
        var result = await RunAsync("let i = 0; while true { i += 1; }", maxOps: 1_000);
        Assert.Equal("failed", result.Kind);
        Assert.Contains("exceeded maximum operations", result.Error);
    }

    [Fact]
    public async Task Exceeds_max_call_depth()
    {
        var result = await RunAsync("fn f(n) { f(n + 1) } f(0)");
        Assert.Equal("failed", result.Kind);
        Assert.Contains("exceeded maximum call depth", result.Error);
    }

    // ── 资源上限回归（pad / 自引用 / 深嵌套）─────────────────

    [Fact]
    public async Task String_pad_exceeds_max_length_fails()
    {
        var result = await RunAsync("\"a\".pad(2000000)");
        Assert.Equal("failed", result.Kind);
        Assert.Contains("string exceeds maximum length", result.Error);
    }

    [Fact]
    public async Task Array_pad_exceeds_max_size_fails()
    {
        var result = await RunAsync("let a = [1]; a.pad(200000, 0);");
        Assert.Equal("failed", result.Kind);
        Assert.Contains("array exceeds maximum size", result.Error);
    }

    [Fact]
    public async Task Pad_still_fills_within_limits()
    {
        var result = await RunAsync("let a = [1]; a.pad(3, 0); a.len()");
        Assert.Equal("completed", result.Kind);
        Assert.Equal(3, L(result));
    }

    [Fact]
    public async Task Self_reference_push_does_not_stack_overflow()
    {
        // 修复前：a.push(a) 构成自引用，后续 DeepClone/ToStr 无限递归（不可捕获的栈溢出）
        var result = await RunAsync("let a = []; a.push(a); a.to_string()");
        Assert.Equal("completed", result.Kind);
        Assert.Equal("[[]]", S(result));
    }

    [Fact]
    public async Task Self_reference_index_assign_does_not_stack_overflow()
    {
        var result = await RunAsync("let a = #{}; a[\"self\"] = a; type_of(a[\"self\"])");
        Assert.Equal("completed", result.Kind);
        Assert.Equal("map", S(result));
    }

    [Fact]
    public void Parser_rejects_deep_paren_nesting()
    {
        var src = new string('(', 300) + "1" + new string(')', 300);
        Assert.Throws<ParseException>(() => Parser.Parse(src));
    }

    [Fact]
    public void Parser_rejects_deep_block_nesting()
    {
        var src = new string('{', 300) + new string('}', 300);
        Assert.Throws<ParseException>(() => Parser.Parse(src));
    }

    [Fact]
    public async Task Eval_rejects_deep_binary_chain()
    {
        // 解析为迭代左折叠树（解析深度正常），求值递归深度由 EvalDepth 守卫封顶
        var src = string.Join(" + ", Enumerable.Repeat("1", 3000)) + ";";
        var result = await RunAsync(src);
        Assert.Equal("failed", result.Kind);
        Assert.Contains("exceeded maximum expression nesting depth", result.Error);
    }

    // ── meta extraction ────────────────────────────────────────

    [Fact]
    public void Meta_extracts_valid_meta()
    {
        var meta = Meta.ExtractMeta("let meta = #{ name: \"demo\", description: \"test\" };");
        Assert.Equal("demo", meta.Name);
        Assert.Equal("test", meta.Description);
    }

    [Fact]
    public void Meta_rejects_missing_meta()
    {
        Assert.Throws<MetaException>(() => Meta.ExtractMeta("let x = 1;"));
    }

    [Fact]
    public void Meta_rejects_meta_not_first()
    {
        Assert.Throws<MetaException>(() => Meta.ExtractMeta("let x = 1; let meta = #{ name: \"n\", description: \"d\" };"));
    }

    [Fact]
    public void Meta_rejects_empty_name()
    {
        Assert.Throws<MetaException>(() => Meta.ExtractMeta("let meta = #{ name: \"\", description: \"d\" };"));
    }

    [Fact]
    public void Meta_rejects_non_literal_meta()
    {
        Assert.Throws<MetaException>(() => Meta.ExtractMeta("let meta = some_fn();"));
    }

    [Fact]
    public void Meta_allows_comments_before_meta()
    {
        var meta = Meta.ExtractMeta("/* header */\n// line\nlet meta = #{ name: \"n\", description: \"d\" };");
        Assert.Equal("n", meta.Name);
    }

    // ── host mock ──────────────────────────────────────────────

    [Fact]
    public async Task Agent_returns_result_map()
    {
        var result = await RunAsync("let r = agent(\"hi\", #{duty: \"designer\"}); complete(r.success)");
        Assert.True(B(result));
    }

    [Fact]
    public async Task Agent_requires_duty()
    {
        var result = await RunAsync("agent(\"hi\", #{});");
        Assert.Equal("failed", result.Kind);
        Assert.Contains("duty", result.Error);
    }

    [Fact]
    public async Task Parallel_returns_array_in_order()
    {
        var result = await RunAsync("let rs = parallel([#{prompt: \"a\", duty: \"designer\"}, #{prompt: \"b\", duty: \"reviewer\"}]); complete(len(rs))");
        Assert.Equal(2L, L(result));
    }

    [Fact]
    public async Task Parallel_rejects_more_than_16_items()
    {
        var items = string.Join(", ",
            Enumerable.Range(0, 17).Select(i => $"#{{ prompt: \"p{i}\", duty: \"designer\" }}"));
        var result = await RunAsync($"parallel([{items}]);");
        Assert.Equal("failed", result.Kind);
        Assert.Contains("16", result.Error);
    }

    [Fact]
    public async Task Budget_reports_spent_from_host()
    {
        var host = new CannedTestHost();
        var result = await RunAsync("let b = budget(); complete(b.remaining)", host);
        Assert.Equal(128L, L(result));
    }

    [Fact]
    public async Task Pause_reports_kind_and_resumes_via_gate()
    {
        var host = new CannedTestHost();
        var result = await RunAsync("pause(\"backoff\", \"cool down\"); complete(\"resumed\")", host);
        Assert.Equal("resumed", S(result));
        // backoff 归一化为 back_off
        Assert.Equal("paused:back_off", host.PauseKinds.Single());
    }

    [Fact]
    public async Task Await_user_defaults_to_user_kind()
    {
        var host = new CannedTestHost();
        var result = await RunAsync("await_user(); complete(\"go\")", host);
        Assert.Equal("go", S(result));
        Assert.Equal("paused:user", host.PauseKinds.Single());
    }

    // ── disabled functions ─────────────────────────────────────

    [Theory]
    [InlineData("eval(\"1+1\");")]
    [InlineData("timestamp();")]
    [InlineData("sleep(1);")]
    [InlineData("exit();")]
    public async Task Disabled_functions_fail(string src)
    {
        var result = await RunAsync(src);
        Assert.Equal("failed", result.Kind);
    }

    // ── host tools（run_script 能力并入）───────────────────────

    [Fact]
    public async Task Read_file_maps_snake_case_args()
    {
        var host = new CannedTestHost();
        var out1 = await RunAsync("return read_file(\"a.ts\", #{ start_line: 2, end_line: 4 });", host);
        Assert.Equal("completed", out1.Kind);
        var call = host.ToolCalls.Single();
        Assert.Equal("read_file", call.Name);
        Assert.Equal("a.ts", (string?)call.Args["path"]);
        Assert.Equal(2L, (long?)call.Args["startLine"]);
        Assert.Equal(4L, (long?)call.Args["endLine"]);
        Assert.Equal("tool-ok", S(out1));
    }

    [Fact]
    public async Task Grep_file_search_and_terminal_arg_mapping()
    {
        var host = new CannedTestHost();
        const string src = """
            let g = grep_search("foo", #{ is_regexp: true, include_pattern: "**/*.ts", max_results: 5 });
            let f = file_search("src/**/*.rs", #{ exclude: "target", max_results: 3 });
            let t = run_terminal("git status", #{ cwd: ".", timeout_ms: 5000 });
            return g;
            """;
        var out1 = await RunAsync(src, host);
        Assert.Equal("completed", out1.Kind);
        Assert.Equal(["grep_search", "file_search", "run_terminal"], host.ToolCalls.Select(c => c.Name).ToArray());
        Assert.Equal("foo", (string?)host.ToolCalls[0].Args["query"]);
        Assert.True((bool?)host.ToolCalls[0].Args["isRegexp"]);
        Assert.Equal("**/*.ts", (string?)host.ToolCalls[0].Args["includePattern"]);
        Assert.Equal(5L, (long?)host.ToolCalls[0].Args["maxResults"]);
        Assert.Equal("src/**/*.rs", (string?)host.ToolCalls[1].Args["pattern"]);
        Assert.Equal("target", (string?)host.ToolCalls[1].Args["exclude"]);
        Assert.Equal(3L, (long?)host.ToolCalls[1].Args["maxResults"]);
        Assert.Equal("git status", (string?)host.ToolCalls[2].Args["command"]);
        Assert.Equal(".", (string?)host.ToolCalls[2].Args["cwd"]);
        Assert.Equal(5000L, (long?)host.ToolCalls[2].Args["timeout"]);
    }

    [Fact]
    public async Task Write_file_list_dir_get_errors_pass_through()
    {
        var host = new CannedTestHost();
        const string src = """
            write_file("out/x.txt", "hello");
            let d = list_dir("out");
            let e = get_errors(["a.ts", "b.ts"]);
            return d;
            """;
        var out1 = await RunAsync(src, host);
        Assert.Equal("completed", out1.Kind);
        Assert.Equal("out/x.txt", (string?)host.ToolCalls[0].Args["path"]);
        Assert.Equal("hello", (string?)host.ToolCalls[0].Args["content"]);
        Assert.Equal("out", (string?)host.ToolCalls[1].Args["path"]);
        Assert.Equal(["a.ts", "b.ts"], host.ToolCalls[2].Args["filePaths"]!.AsArray().Select(v => (string)v!).ToArray());
    }

    [Fact]
    public async Task Tool_failure_throws_script_error_with_code()
    {
        var host = new CannedTestHost
        {
            Responder = _ => new HostToolResult { Ok = false, ErrorCode = "TOOL_ERROR", ErrorMessage = "file not found" },
        };
        var out1 = await RunAsync("let x = read_file(\"missing.ts\"); return 1;", host);
        Assert.Equal("failed", out1.Kind);
        Assert.Contains("TOOL_ERROR", out1.Error);
        Assert.Contains("file not found", out1.Error);
    }

    [Fact]
    public async Task Structured_tool_result_maps_to_rhai_map()
    {
        var host = new CannedTestHost
        {
            Responder = _ => new HostToolResult
            {
                Ok = true,
                Value = new JsonObject { ["files"] = new JsonArray("a", "b"), ["count"] = 2, ["ok"] = true },
            },
        };
        var out1 = await RunAsync("let r = list_dir(\".\"); return r.count;", host);
        Assert.Equal("completed", out1.Kind);
        Assert.Equal(2L, L(out1));
    }

    [Fact]
    public async Task Telemetry_event_logs_line()
    {
        var host = new CannedTestHost();
        await RunAsync("telemetry_event(\"stage_done\", #{ n: 1 });", host);
        Assert.Contains(host.Logs, m => m.StartsWith("[telemetry] stage_done: {\"n\":1}"));
    }
}

/// <summary>Canned host：stub agent 结果 + 立即放行的 resume 门（TS makeCannedHost 对应物）。</summary>
internal sealed class CannedTestHost : IRhaiHost
{
    public List<string> Logs { get; } = [];
    public List<string> PauseKinds { get; } = [];
    public Func<string, HostToolResult>? Responder;
    public List<(string Name, JsonObject Args)> ToolCalls { get; } = [];

    public Task<RhaiValue> AgentAsync(AgentCallOpts opts, CancellationToken ct)
    {
        var m = new RhaiMap();
        m.Set("agent_id", RhaiValue.Str("w-test"));
        m.Set("success", RhaiValue.Bool(true));
        m.Set("output", RhaiValue.Str("ok"));
        m.Set("cancelled", RhaiValue.Bool(false));
        m.Set("tokens_used", RhaiValue.Int(0));
        m.Set("duration_ms", RhaiValue.Int(10));
        m.Set("export_path", RhaiValue.Unit);
        m.Set("skipped", RhaiValue.Bool(false));
        m.Set("last_error", RhaiValue.Unit);
        return Task.FromResult(RhaiValue.Map(m));
    }

    public Task<List<RhaiValue>> ParallelAsync(List<AgentCallOpts> optsArr, CancellationToken ct)
        => Task.FromResult(optsArr.Select(_ =>
        {
            var m = new RhaiMap();
            m.Set("agent_id", RhaiValue.Str("w-test"));
            m.Set("success", RhaiValue.Bool(true));
            m.Set("output", RhaiValue.Str("ok"));
            m.Set("cancelled", RhaiValue.Bool(false));
            m.Set("tokens_used", RhaiValue.Int(0));
            m.Set("duration_ms", RhaiValue.Int(10));
            m.Set("export_path", RhaiValue.Unit);
            m.Set("skipped", RhaiValue.Bool(false));
            m.Set("last_error", RhaiValue.Unit);
            return RhaiValue.Map(m);
        }).ToList());

    public void Phase(string title) { }

    public void Log(string message) => Logs.Add(message);

    public BudgetInfo Budget() => new(128, 0, 0, 128);

    public Task<string> WriteScratchAsync(string name, string content, CancellationToken ct)
        => Task.FromResult("scratch/stub");

    public Task<string> ReadScratchAsync(string name, CancellationToken ct) => Task.FromResult("");

    public Task<string> GitDiffSinceAsync(string commit, CancellationToken ct) => Task.FromResult("");

    public async Task WaitResumeAsync(CancellationToken ct)
    {
        // dry-run / 单测桩：立即放行（TS canned host waitResume: async () => {}）
        await Task.CompletedTask;
    }

    public void OnPause(string kind, string message) => PauseKinds.Add($"paused:{kind}");

    public Task<HostToolResult> CallToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        ToolCalls.Add((name, (JsonObject)JsonNode.Parse(args.ToJsonString())!));
        return Task.FromResult(Responder?.Invoke(name) ?? HostToolResult.OkResult(JsonValue.Create("tool-ok")));
    }
}
