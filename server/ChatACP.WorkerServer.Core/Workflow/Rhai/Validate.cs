// validate.cs — Compile + dry-run validation for Rhai workflow scripts.
// Port of src/acp-module/workers/rhai/validate.ts.
//
// lintScript: fast compile-only check (extractMeta + parse, no dry-run) —
// panel select / edit-debounce path. validateScript: full dry-run against a
// canned host (agent() calls return stub results) — 校验 button and before run.

using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public sealed class LintReport
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public int Phases { get; init; }
    public bool Ok { get; init; }
    public string? Error { get; init; }
}

public sealed class ValidationReport
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public int Phases { get; init; }
    public bool Ok { get; init; }
    public string? Summary { get; init; }
    public WorkflowMeta? Meta { get; init; }
    public string? Error { get; init; }
}

public static class Validate
{
    public static LintReport LintScript(string script)
    {
        WorkflowMeta meta;
        try
        {
            meta = Meta.ExtractMeta(script);
        }
        catch (Exception e)
        {
            return new LintReport { Name = "", Description = "", Phases = 0, Ok = false, Error = e.Message };
        }
        try
        {
            Parser.Parse(script);
        }
        catch (Exception e)
        {
            return new LintReport
            {
                Name = meta.Name, Description = meta.Description, Phases = meta.Phases.Count,
                Ok = false, Error = $"compile error: {e.Message}",
            };
        }
        return new LintReport
        { Name = meta.Name, Description = meta.Description, Phases = meta.Phases.Count, Ok = true };
    }

    public static async Task<ValidationReport> ValidateScript(string script, int agentBudget = 128)
    {
        WorkflowMeta meta;
        try
        {
            meta = Meta.ExtractMeta(script);
        }
        catch (Exception e)
        {
            return new ValidationReport
            {
                Name = "", Description = "", Phases = 0, Ok = false,
                Summary = Hints.WithRhaiHint(e.Message),
                Error = e.Message,
            };
        }

        try
        {
            Parser.Parse(script);
        }
        catch (Exception e)
        {
            return new ValidationReport
            {
                Name = meta.Name, Description = meta.Description, Phases = meta.Phases.Count,
                Ok = false, Summary = Hints.WithRhaiHint($"compile error: {e.Message}"),
                Meta = meta, Error = e.Message,
            };
        }

        var cannedHost = new CannedHost(agentBudget);
        var argsMap = new RhaiMap();
        argsMap.Set("input", RhaiValue.Str("stub"));

        bool dryRunOk = true;
        string? dryRunError = null;
        try
        {
            var outcome = await Interp.EvalScript(new EvalOptions
            {
                Src = script,
                Args = RhaiValue.Map(argsMap),
                Host = cannedHost,
                Ct = CancellationToken.None,
                AgentBudget = agentBudget,
            });
            if (outcome.Kind == "failed")
            {
                dryRunOk = false;
                dryRunError = Hints.WithRhaiHint(outcome.Error ?? "");
            }
            else if (outcome.Kind == "budget")
            {
                dryRunOk = false;
                dryRunError = outcome.Message;
            }
        }
        catch (Exception e)
        {
            dryRunOk = false;
            dryRunError = Hints.WithRhaiHint(e.Message);
        }

        return new ValidationReport
        {
            Name = meta.Name,
            Description = meta.Description,
            Phases = meta.Phases.Count,
            Ok = dryRunOk,
            Summary = dryRunOk ? $"OK: {meta.Name} — {meta.Description}" : $"dry-run error: {dryRunError}",
            Meta = meta,
            Error = dryRunError,
        };
    }

    private sealed class CannedHost(int agentBudget) : IRhaiHost
    {
        public Task<RhaiValue> AgentAsync(AgentCallOpts opts, CancellationToken ct)
            => Task.FromResult(RhaiValue.Map(MakeStubResult()));

        public Task<List<RhaiValue>> ParallelAsync(List<AgentCallOpts> optsArr, CancellationToken ct)
            => Task.FromResult(optsArr.Select(_ => RhaiValue.Map(MakeStubResult())).ToList());

        public void Phase(string title) { }
        public void Log(string message) { }

        public BudgetInfo Budget() => new(agentBudget, 0, 0, agentBudget);

        public Task<string> WriteScratchAsync(string name, string content, CancellationToken ct)
            => Task.FromResult("scratch/stub");

        public Task<string> ReadScratchAsync(string name, CancellationToken ct) => Task.FromResult("");

        public Task<string> GitDiffSinceAsync(string commit, CancellationToken ct) => Task.FromResult("");

        public Task WaitResumeAsync(CancellationToken ct) => Task.CompletedTask;

        public void OnPause(string kind, string message) { }

        // 宿主工具 dry-run 桩：返回空文本，让含 read_file / run_terminal 等调用的脚本通过校验。
        public Task<HostToolResult> CallToolAsync(string name, JsonObject args, CancellationToken ct)
            => Task.FromResult(HostToolResult.OkResult(JsonValue.Create("")));

        private static RhaiMap MakeStubResult()
        {
            var m = new RhaiMap();
            m.Set("agent_id", RhaiValue.Str("stub"));
            m.Set("success", RhaiValue.Bool(true));
            m.Set("output", RhaiValue.Str("stub"));
            m.Set("cancelled", RhaiValue.Bool(false));
            m.Set("tokens_used", RhaiValue.Int(0));
            m.Set("duration_ms", RhaiValue.Int(0));
            m.Set("export_path", RhaiValue.Unit);
            m.Set("skipped", RhaiValue.Bool(false));
            m.Set("last_error", RhaiValue.Unit);
            return m;
        }
    }
}
