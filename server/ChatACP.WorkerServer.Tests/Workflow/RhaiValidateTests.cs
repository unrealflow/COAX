using ChatACP.WorkerServer.Core;
using Xunit;
// RhaiValidateTests.cs — lint / dry-run validation / script size limit.
// Ported from src/__tests__/rhai/rhaiLint.test.ts + WORKFLOW_TOO_LARGE gate.

using System.Text;
using ChatACP.WorkerServer.Core.Workflow;
using ChatACP.WorkerServer.Core.Workflow.Rhai;

namespace ChatACP.WorkerServer.Tests.Workflow;

public class RhaiValidateTests
{
    [Fact]
    public async Task Lint_valid_script_ok_with_meta()
    {
        var report = Validate.LintScript(
            "let meta = #{ name: \"lint-ok\", description: \"fast check\" };\ncomplete(1);\n");
        Assert.True(report.Ok);
        Assert.Null(report.Error);
        Assert.Equal("lint-ok", report.Name);
        Assert.Equal("fast check", report.Description);
        await Task.CompletedTask;
    }

    [Fact]
    public void Lint_missing_meta_not_ok()
    {
        var report = Validate.LintScript("complete(1);\n");
        Assert.False(report.Ok);
        Assert.NotNull(report.Error);
    }

    [Fact]
    public void Lint_syntax_error_not_ok_with_error()
    {
        var report = Validate.LintScript("let meta = #{ name: \"x\", description: \"y\" };\nlet {{{\n");
        Assert.False(report.Ok);
        Assert.NotNull(report.Error);
    }

    [Fact]
    public void Lint_counts_phases_without_executing_body()
    {
        var report = Validate.LintScript(
            "let meta = #{ name: \"p\", description: \"d\", phases: [#{ title: \"a\" }, #{ title: \"b\" }] };\n" +
            "for i in [1, 2, 3] { log(to_string(i)); }\n");
        Assert.True(report.Ok);
        Assert.Equal(2, report.Phases);
    }

    [Fact]
    public async Task Validate_dry_run_passes_default_chain()
    {
        var report = await Validate.ValidateScript(DefaultScripts.DefaultChainScript);
        Assert.True(report.Ok, report.Error);
        Assert.Equal("default-chain", report.Name);
    }

    [Fact]
    public async Task Validate_dry_run_reports_missing_duty()
    {
        const string script = """
            let meta = #{ name: "bad", description: "no duty" };
            agent("hi", #{});
            complete("unreachable");
            """;
        var report = await Validate.ValidateScript(script);
        Assert.False(report.Ok);
        Assert.Contains("duty", report.Error);
    }

    [Fact]
    public async Task Validate_dry_run_stubs_agent_and_tools()
    {
        const string script = """
            let meta = #{ name: "stubbed", description: "canned host" };
            let r = agent("hi", #{ duty: "designer" });
            let f = read_file("a.ts");
            if type_of(f) != "string" { throw "tool stub broken"; }
            complete(#{ out: r.output, file: f });
            """;
        var report = await Validate.ValidateScript(script);
        Assert.True(report.Ok, report.Error);
    }

    [Fact]
    public async Task Validate_dry_run_fails_on_runtime_error()
    {
        const string script = """
            let meta = #{ name: "boom", description: "throws" };
            throw "dry boom";
            """;
        var report = await Validate.ValidateScript(script);
        Assert.False(report.Ok);
        Assert.Contains("dry boom", report.Error);
    }

    [Fact]
    public void Script_over_256kib_is_too_large()
    {
        var big = new StringBuilder("let meta = #{ name: \"big\", description: \"big\" };\n");
        big.Append("// ").Append('x', 300 * 1024);
        Assert.True(Encoding.UTF8.GetByteCount(big.ToString()) > WorkflowLibrary.MaxScriptBytes);
    }

    [Fact]
    public void Default_chain_script_is_verbatim_and_valid()
    {
        Assert.Equal("链条（设计→实现→审查）", DefaultScripts.BuiltinDefaultChainName);
        Assert.Equal("builtin:default-chain", DefaultScripts.BuiltinDefaultChainId);
        Assert.Matches("let meta = #\\{", DefaultScripts.DefaultChainScript);
    }
}
