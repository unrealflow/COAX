// meta.cs — Extract and validate the `let meta = #{...};` first-statement
// from a Rhai workflow script. Port of src/acp-module/workers/rhai/meta.ts.
//
// Rules: first non-comment statement must be `let meta = #{...};` (pure
// literal); name non-empty ≤64 UTF-16 code units; description non-empty
// ≤1024 chars; when_to_use optional ≤2048; phases optional ≤64, unique
// titles ≤128 chars each.

using System.Text;

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public sealed class MetaPhase
{
    public required string Title { get; init; }
    public string? Detail { get; init; }
}

public sealed class WorkflowMeta
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public string? WhenToUse { get; init; }
    public List<MetaPhase> Phases { get; init; } = [];
}

public sealed class MetaException(string msg) : Exception(msg);

public static class Meta
{
    private const int MaxNameLen = 64;
    private const int MaxDescLen = 1024;
    private const int MaxWhenLen = 2048;
    private const int MaxPhases = 64;
    private const int MaxPhaseTitleLen = 128;
    private const int MaxPhaseDetailLen = 1024;
    private const int MetaProbeMaxOps = 100_000;

    public static bool FirstStatementIsMeta(string src)
    {
        var rest = src;
        while (true)
        {
            rest = rest.TrimStart();
            if (rest.StartsWith("//", StringComparison.Ordinal))
            {
                int nl = rest.IndexOf('\n');
                rest = nl >= 0 ? rest[(nl + 1)..] : "";
                continue;
            }
            if (rest.StartsWith("/*", StringComparison.Ordinal))
            {
                int end = rest.IndexOf("*/", StringComparison.Ordinal);
                if (end < 0) return false;
                rest = rest[(end + 2)..];
                continue;
            }
            break;
        }
        return rest.StartsWith("let meta", StringComparison.Ordinal)
            || rest.StartsWith("const meta", StringComparison.Ordinal);
    }

    public static WorkflowMeta ExtractMeta(string src)
    {
        if (!FirstStatementIsMeta(src))
        {
            throw new MetaException("first statement must be `let meta = #{ ... };`");
        }

        Program program;
        try
        {
            program = Parser.Parse(src);
        }
        catch (Exception e)
        {
            throw new MetaException($"script failed to parse: {e.Message}");
        }

        var stmts = program.Stmts;
        if (stmts.Count == 0)
        {
            throw new MetaException("first statement must be `let meta = #{ ... };`");
        }

        if (stmts[0] is not LetStmt first || first.Name != "meta")
        {
            // 解析器把 `const` 归一化为 Let（IsConst 标记）。
            throw new MetaException("first statement must be `let meta = #{ ... };`");
        }

        var metaVal = EvalLiteral(first.Init);
        if (metaVal.Kind != RhaiKind.Map)
        {
            throw new MetaException("meta is not a valid map literal");
        }

        var m = metaVal.M;
        var name = m.Get("name");
        if (name is null || !name.IsStringy || name.S.Trim().Length == 0)
        {
            throw new MetaException("meta.name must be a non-empty string");
        }
        if (name.S.Length > MaxNameLen)
        {
            throw new MetaException($"meta.name must be at most {MaxNameLen} UTF-16 code units (got {name.S.Length})");
        }

        var desc = m.Get("description");
        if (desc is null || !desc.IsStringy || desc.S.Trim().Length == 0)
        {
            throw new MetaException("meta.description must be a non-empty string");
        }
        if (desc.S.Length > MaxDescLen)
        {
            throw new MetaException($"meta.description must be at most {MaxDescLen} chars (got {desc.S.Length})");
        }

        string? whenToUse = null;
        if (m.Get("when_to_use") is { } whenRaw && whenRaw.IsStringy)
        {
            whenToUse = whenRaw.S;
            if (whenToUse.Length > MaxWhenLen)
            {
                throw new MetaException($"meta.when_to_use must be at most {MaxWhenLen} chars (got {whenToUse.Length})");
            }
        }

        var phases = new List<MetaPhase>();
        if (m.Get("phases") is { Kind: RhaiKind.Array } phasesRaw)
        {
            if (phasesRaw.A.Count > MaxPhases)
            {
                throw new MetaException($"meta.phases must contain at most {MaxPhases} entries (got {phasesRaw.A.Count})");
            }
            var titles = new HashSet<string>();
            foreach (var p in phasesRaw.A)
            {
                if (p.Kind != RhaiKind.Map) throw new MetaException("meta.phases[] must be maps");
                var title = p.M.Get("title");
                if (title is null || !title.IsStringy || title.S.Trim().Length == 0)
                {
                    throw new MetaException("meta.phases[].title must be a non-empty string");
                }
                if (title.S.Length > MaxPhaseTitleLen)
                {
                    throw new MetaException($"meta.phases[].title must be at most {MaxPhaseTitleLen} chars (got {title.S.Length})");
                }
                if (!titles.Add(title.S))
                {
                    throw new MetaException($"duplicate meta.phases[].title: \"{title.S}\"");
                }
                string? detail = null;
                if (p.M.Get("detail") is { } detailRaw && detailRaw.IsStringy)
                {
                    detail = detailRaw.S;
                    if (detail.Length > MaxPhaseDetailLen)
                    {
                        throw new MetaException($"meta.phases[].detail must be at most {MaxPhaseDetailLen} chars (got {detail.Length})");
                    }
                }
                phases.Add(new MetaPhase { Title = title.S, Detail = detail });
            }
        }

        return new WorkflowMeta { Name = name.S, Description = desc.S, WhenToUse = whenToUse, Phases = phases };
    }

    private static RhaiValue EvalLiteral(Expr expr)
    {
        int ops = 0;
        void Check()
        {
            ops++;
            if (ops > MetaProbeMaxOps) throw new MetaException("meta literal exceeds complexity limit");
        }
        RhaiValue Go(Expr e)
        {
            Check();
            switch (e)
            {
                case UnitLitExpr: return RhaiValue.Unit;
                case IntLitExpr i: return RhaiValue.Int(i.Value);
                case FloatLitExpr f: return RhaiValue.Float(f.Value);
                case BoolLitExpr b: return RhaiValue.Bool(b.Value);
                case StringLitExpr s: return RhaiValue.Str(s.Value);
                case CharLitExpr c: return RhaiValue.Char(c.Value);
                case ArrayLitExpr arr:
                {
                    var elements = arr.Elements.Select(Go).ToList();
                    return RhaiValue.Arr(elements);
                }
                case MapLitExpr map:
                {
                    var m = new RhaiMap();
                    foreach (var entry in map.Entries) m.Set(entry.Key, Go(entry.Value));
                    return RhaiValue.Map(m);
                }
                case UnaryExpr u:
                {
                    var v = Go(u.Operand);
                    if (u.Op == "-")
                    {
                        if (v.Kind == RhaiKind.Int) return RhaiValue.Int(-v.I);
                        if (v.Kind == RhaiKind.Float) return RhaiValue.Float(-v.D);
                    }
                    if (u.Op == "!")
                    {
                        if (v.Kind != RhaiKind.Bool)
                            throw new MetaException("invalid meta literal: ! requires a bool literal");
                        return RhaiValue.Bool(!v.B);
                    }
                    throw new MetaException($"invalid meta literal: unsupported unary {u.Op}");
                }
                default:
                    throw new MetaException($"invalid meta literal: {e.GetType().Name} is not a literal expression");
            }
        }
        return Go(expr);
    }
}
