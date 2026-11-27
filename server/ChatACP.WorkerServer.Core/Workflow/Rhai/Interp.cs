// interp.cs — Async evaluator for the ChatACP Rhai subset interpreter.
// Port of src/acp-module/workers/rhai/interp.ts + hostBridge.ts + hints.ts.
//
// Control flow: TS returns break/continue/return tokens up the block chain and
// throws throw/complete/pause/budget/cancelled; in C# every control token is an
// exception (ControlTokenException) caught at the same boundaries — loops catch
// break/continue, fn bodies/block-exprs catch return, try/catch catches throw
// only, and complete/pause/budget/cancelled propagate to EvalScript.
// Limits: MAX_OPS=10_000_000, call depth 64, string 1M, array/map 65_536,
// host calls 10_000, parallel ≤16.

using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public static class PauseKind
{
    public const string User = "user";
    public const string BackOff = "back_off";
    public const string NoProgress = "no_progress";
    public const string Verification = "verification";
    public const string Infra = "infra";

    public static readonly HashSet<string> Valid = new()
    { User, BackOff, "backoff", NoProgress, Verification, "blocked", Infra };

    public static string Normalize(string s)
    {
        if (s == "backoff") return BackOff;
        if (s == "blocked") return Verification;
        return Valid.Contains(s) ? s : User;
    }
}

public sealed class BudgetInfo(long total, long spent, long reserved, long remaining)
{
    public long Total { get; } = total;
    public long Spent { get; } = spent;
    public long Reserved { get; } = reserved;
    public long Remaining { get; } = remaining;
}

/// <summary>agent() 调用参数（workflowHost.ts doAgent 输入同构）。</summary>
public sealed class AgentCallOpts
{
    public required string Prompt { get; init; }
    public required string Duty { get; init; }
    public string? Label { get; init; }
    public string? Phase { get; init; }
    public string? CapabilityMode { get; init; }
    public JsonObject? OutputSchema { get; init; }
}

/// <summary>Host tool 桥接结果（bridge/hostTool.ts HostToolCallResult 镜像）。</summary>
public sealed class HostToolResult
{
    public bool Ok { get; init; }
    public JsonNode? Value { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }

    public static HostToolResult OkResult(JsonNode? value) => new() { Ok = true, Value = value };
    public static HostToolResult Fail(string code, string message) => new() { Ok = false, ErrorCode = code, ErrorMessage = message };
}

/// <summary>解释器宿主接口（workflowHost.ts createWorkflowHost 的产物实现它）。</summary>
public interface IRhaiHost
{
    Task<RhaiValue> AgentAsync(AgentCallOpts opts, CancellationToken ct);
    Task<List<RhaiValue>> ParallelAsync(List<AgentCallOpts> optsArr, CancellationToken ct);
    void Phase(string title);
    void Log(string message);
    BudgetInfo Budget();
    Task<string> WriteScratchAsync(string name, string content, CancellationToken ct);
    Task<string> ReadScratchAsync(string name, CancellationToken ct);
    Task<string> GitDiffSinceAsync(string commit, CancellationToken ct);
    Task WaitResumeAsync(CancellationToken ct);
    void OnPause(string kind, string message);
    Task<HostToolResult> CallToolAsync(string name, JsonObject args, CancellationToken ct);
}

public sealed class ControlTokenException(string kind, RhaiValue? value = null,
    string? message = null, string? pauseKind = null)
    : Exception(message ?? kind)
{
    public string Kind { get; } = kind;
    public RhaiValue? Value { get; } = value;
    public string? TokenMessage { get; } = message;
    public string? PauseKind { get; } = pauseKind;
}

public sealed class RhaiRuntimeException(string msg) : Exception(msg);

public sealed class EvalOutcome
{
    public required string Kind { get; init; }     // completed|paused|budget|cancelled|failed
    public RhaiValue? Result { get; init; }
    public string? PauseKind { get; init; }
    public string? Message { get; init; }
    public string? Error { get; init; }

    public static EvalOutcome Completed(RhaiValue result) => new() { Kind = "completed", Result = result };
    public static EvalOutcome Paused(string pauseKind, string message) => new() { Kind = "paused", PauseKind = pauseKind, Message = message };
    public static EvalOutcome Budget(string message) => new() { Kind = "budget", Message = message };
    public static EvalOutcome Cancelled() => new() { Kind = "cancelled" };
    public static EvalOutcome Failed(string error) => new() { Kind = "failed", Error = error };
}

public static class Hints
{
    /// <summary>withRhaiHint 移植（grok-build lib.rs 对齐）。</summary>
    public static string WithRhaiHint(string msg)
    {
        if (msg.Contains("Expression exceeds maximum complexity") || msg.Contains("maximum operations"))
        {
            return msg + "\nhint: a single expression nests too deep — usually one long chained `+` string concatenation. Split it into multiple `+=` statements.";
        }
        if (msg.Contains("reserved keyword"))
        {
            return msg + "\nhint: Rhai reserves identifiers it doesn't use — `shared`, `sync`, `async`, `await`, `spawn`, `go`, `thread`, `new`, `match`, `case`, `default`, `void`, `null`, `nil`, `exit`, `static`, `var` — rename the variable.";
        }
        if (msg.Contains("cannot access field") && msg.Contains("char"))
        {
            return msg + "\nhint: indexing a string yields a `char`, so field access on it fails — you likely indexed a string you expected to be an array (e.g. unparsed JSON in an agent output). Check with `type_of(x)`; slice strings with `s.sub_string(start, len)`.";
        }
        if (msg.Contains("method is not registered for type"))
        {
            return msg + "\nhint: the method does not exist on this type. Check the dialect reference for available methods.";
        }
        return msg;
    }
}

public static class RhaiLimits
{
    public const long MaxOps = 10_000_000;
    public const int MaxCallLevels = 64;
    public const int MaxStringLen = 1_000_000;
    public const int MaxArraySize = 65_536;
    public const int MaxMapSize = 65_536;
    public const int MaxHostCalls = 10_000;
    public const int MaxParallel = 16;
    // 表达式/语句嵌套与值嵌套深度上限：防深嵌套脚本把解析器/求值器/克隆打爆栈
    public const int MaxEvalDepth = 256;
    public const int MaxParseDepth = 256;
    public const int MaxValueDepth = 256;
}

public sealed class EvalOptions
{
    public required string Src { get; init; }
    public required RhaiValue Args { get; init; }
    public required IRhaiHost Host { get; init; }
    public required CancellationToken Ct { get; init; }
    public long MaxOps { get; init; } = RhaiLimits.MaxOps;
    public int AgentBudget { get; init; } = 128;
}

public sealed class InterpCtx
{
    public required IRhaiHost Host { get; init; }
    public required CancellationToken Ct { get; init; }
    public long Ops;
    public long MaxOps = RhaiLimits.MaxOps;
    public int CallLevel;
    public int HostCalls;
    public int EvalDepth;
}

public static class Interp
{
    public static async Task<EvalOutcome> EvalScript(EvalOptions opts)
    {
        Program program;
        try
        {
            program = Parser.Parse(opts.Src);
        }
        catch (Exception e)
        {
            return EvalOutcome.Failed(e.Message);
        }

        var ctx = new InterpCtx
        {
            Host = opts.Host,
            Ct = opts.Ct,
            MaxOps = opts.MaxOps,
        };

        var global = RhaiValues.NewScope();
        RhaiValues.ScopeDeclare(global, "args", opts.Args);
        InstallStdlib(global, ctx);
        InstallHostFns(global, ctx, opts.Host);

        try
        {
            var result = await ExecBlock(ctx, global, program.Stmts);
            return EvalOutcome.Completed(result ?? RhaiValue.Unit);
        }
        catch (ControlTokenException e)
        {
            return e.Kind switch
            {
                "complete" => EvalOutcome.Completed(e.Value ?? RhaiValue.Unit),
                "pause" => EvalOutcome.Paused(e.PauseKind!, e.TokenMessage!),
                "budget" => EvalOutcome.Budget(e.TokenMessage!),
                "cancelled" => EvalOutcome.Cancelled(),
                "throw" => EvalOutcome.Failed(Stdlib.ToStr(e.Value ?? RhaiValue.Unit)),
                "return" => EvalOutcome.Completed(e.Value ?? RhaiValue.Unit),
                _ => EvalOutcome.Failed(e.Message ?? e.Kind),
            };
        }
        catch (OperationCanceledException)
        {
            return EvalOutcome.Cancelled();
        }
        catch (Exception e)
        {
            return EvalOutcome.Failed(e.Message ?? e.ToString());
        }
    }

    private static void CheckOps(InterpCtx ctx, long n = 1)
    {
        ctx.Ops += n;
        if (ctx.Ops > ctx.MaxOps)
        {
            throw new RhaiRuntimeException("exceeded maximum operations limit");
        }
        if (ctx.Ct.IsCancellationRequested)
        {
            throw new ControlTokenException("cancelled");
        }
    }

    private static void CheckCallLevel(InterpCtx ctx)
    {
        if (ctx.CallLevel > RhaiLimits.MaxCallLevels)
        {
            throw new RhaiRuntimeException("exceeded maximum call depth");
        }
    }

    // ── blocks & statements ────────────────────────────────────

    private static async Task<RhaiValue?> ExecBlock(InterpCtx ctx, RhaiValues.RhaiScope scope, IReadOnlyList<Stmt> stmts)
    {
        var blockScope = RhaiValues.NewScope(scope);
        RhaiValue? lastValue = null;
        foreach (var stmt in stmts)
        {
            if (stmt is ExprStmt es)
            {
                lastValue = await EvalExpr(ctx, blockScope, es.Expr);
            }
            else
            {
                var r = await ExecStmt(ctx, blockScope, stmt);
                // 语句位 if/try 等返回的普通值只作为块末值候选，不得提前截断本块
                if (r is not null) lastValue = r;
            }
        }
        return lastValue;
    }

    private static async Task<RhaiValue?> ExecStmt(InterpCtx ctx, RhaiValues.RhaiScope scope, Stmt stmt)
    {
        CheckOps(ctx);
        switch (stmt)
        {
            case LetStmt let:
            {
                var val = await EvalExpr(ctx, scope, let.Init);
                RhaiValues.ScopeDeclare(scope, let.Name, RhaiValues.DeepClone(val), let.IsConst);
                return null;
            }
            case AssignStmt assign:
                return await ExecAssign(ctx, scope, assign);
            case ExprStmt es2:
                await EvalExpr(ctx, scope, es2.Expr);
                return null;
            case IfStmt ifStmt:
            {
                var cond = await EvalExpr(ctx, scope, ifStmt.Cond);
                if (RhaiValues.IsTruthy(cond))
                {
                    return await ExecBlock(ctx, scope, ifStmt.Then.Stmts);
                }
                if (ifStmt.Else is not null)
                {
                    return await ExecBlock(ctx, scope, ifStmt.Else.Stmts);
                }
                return null;
            }
            case ForStmt forStmt:
            {
                var iter = await EvalExpr(ctx, scope, forStmt.Iterable);
                if (iter.Kind == RhaiKind.Array)
                {
                    foreach (var el in iter.A.ToList())
                    {
                        var loopScope = RhaiValues.NewScope(scope);
                        RhaiValues.ScopeDeclare(loopScope, forStmt.VarName, RhaiValues.DeepClone(el));
                        try
                        {
                            await ExecBlock(ctx, loopScope, forStmt.Body.Stmts);
                        }
                        catch (ControlTokenException tok) when (tok.Kind == "break") { break; }
                        catch (ControlTokenException tok) when (tok.Kind == "continue") { continue; }
                        // 循环体返回值不影响循环推进，仅 break/continue/return 等控制令牌生效
                    }
                }
                else if (iter.Kind == RhaiKind.Str)
                {
                    foreach (var ch in IterateCodePoints(iter.S))
                    {
                        var loopScope = RhaiValues.NewScope(scope);
                        RhaiValues.ScopeDeclare(loopScope, forStmt.VarName, RhaiValue.Char(ch));
                        try
                        {
                            await ExecBlock(ctx, loopScope, forStmt.Body.Stmts);
                        }
                        catch (ControlTokenException tok) when (tok.Kind == "break") { break; }
                        catch (ControlTokenException tok) when (tok.Kind == "continue") { continue; }
                    }
                }
                else if (iter.Kind == RhaiKind.Map)
                {
                    foreach (var k in iter.M.OrderedKeys.ToList())
                    {
                        var loopScope = RhaiValues.NewScope(scope);
                        RhaiValues.ScopeDeclare(loopScope, forStmt.VarName, RhaiValue.Str(k));
                        try
                        {
                            await ExecBlock(ctx, loopScope, forStmt.Body.Stmts);
                        }
                        catch (ControlTokenException tok) when (tok.Kind == "break") { break; }
                        catch (ControlTokenException tok) when (tok.Kind == "continue") { continue; }
                    }
                }
                else
                {
                    throw new RhaiRuntimeException($"cannot iterate over {Stdlib.TypeOf(iter)} in for loop");
                }
                return null;
            }
            case WhileStmt whileStmt:
            {
                while (true)
                {
                    CheckOps(ctx, 10);
                    var cond = await EvalExpr(ctx, scope, whileStmt.Cond);
                    if (!RhaiValues.IsTruthy(cond)) break;
                    try
                    {
                        await ExecBlock(ctx, scope, whileStmt.Body.Stmts);
                    }
                    catch (ControlTokenException tok) when (tok.Kind == "break") { break; }
                    catch (ControlTokenException tok) when (tok.Kind == "continue") { continue; }
                }
                return null;
            }
            case LoopStmt loopStmt:
            {
                while (true)
                {
                    CheckOps(ctx, 10);
                    try
                    {
                        await ExecBlock(ctx, scope, loopStmt.Body.Stmts);
                    }
                    catch (ControlTokenException tok) when (tok.Kind == "break") { break; }
                    catch (ControlTokenException tok) when (tok.Kind == "continue") { continue; }
                }
                return null;
            }
            case BreakStmt:
                throw new ControlTokenException("break");
            case ContinueStmt:
                throw new ControlTokenException("continue");
            case ReturnStmt ret:
            {
                if (ret.Value is not null)
                {
                    var v = await EvalExpr(ctx, scope, ret.Value);
                    throw new ControlTokenException("return", v);
                }
                throw new ControlTokenException("return", RhaiValue.Unit);
            }
            case FnDeclStmt fnDecl:
            {
                var fn = new RhaiFn
                {
                    Name = fnDecl.Name,
                    Params = fnDecl.Params,
                    Body = fnDecl.Body,
                    Closure = scope,
                };
                RhaiValues.ScopeDeclare(scope, fnDecl.Name, RhaiValue.Fn(fn));
                return null;
            }
            case TryStmt tryStmt:
            {
                try
                {
                    return await ExecBlock(ctx, scope, tryStmt.Body.Stmts);
                }
                catch (ControlTokenException e) when (e.Kind == "throw")
                {
                    var catchScope = RhaiValues.NewScope(scope);
                    RhaiValues.ScopeDeclare(catchScope, tryStmt.CatchVar, e.Value ?? RhaiValue.Unit);
                    return await ExecBlock(ctx, catchScope, tryStmt.CatchBody.Stmts);
                }
                catch (Exception e) when (e is not ControlTokenException && e is not OperationCanceledException)
                {
                    var catchScope = RhaiValues.NewScope(scope);
                    RhaiValues.ScopeDeclare(catchScope, tryStmt.CatchVar, RhaiValue.Str(e.Message ?? e.ToString()));
                    return await ExecBlock(ctx, catchScope, tryStmt.CatchBody.Stmts);
                }
            }
            case ThrowStmt throwStmt:
            {
                var v = await EvalExpr(ctx, scope, throwStmt.Value);
                throw new ControlTokenException("throw", v);
            }
            default:
                return null;
        }
    }

    /// <summary>JS for..of 字符串迭代按 Unicode code point 切分（代理对成组）。</summary>
    private static System.Collections.Generic.IEnumerable<string> IterateCodePoints(string s)
    {
        int i = 0;
        while (i < s.Length)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                yield return s.Substring(i, 2);
                i += 2;
            }
            else
            {
                yield return s[i].ToString();
                i += 1;
            }
        }
    }

    private static async Task<RhaiValue?> ExecAssign(InterpCtx ctx, RhaiValues.RhaiScope scope, AssignStmt stmt)
    {
        var val = await EvalExpr(ctx, scope, stmt.Value);
        switch (stmt.Target)
        {
            case AssignTarget.IdentTarget ident:
            {
                RhaiValue v = val;
                if (stmt.Op == "+=")
                {
                    var cur = RhaiValues.ScopeGet(scope, ident.Name);
                    if (cur is null) throw new RhaiRuntimeException($"undefined variable '{ident.Name}'");
                    v = DoPlus(cur, val);
                }
                if (!RhaiValues.ScopeSet(scope, ident.Name, RhaiValues.DeepClone(v)))
                {
                    throw new RhaiRuntimeException($"cannot assign to immutable variable '{ident.Name}'");
                }
                return null;
            }
            case AssignTarget.IndexTarget index:
            {
                var obj = await EvalExpr(ctx, scope, index.Target);
                var idx = await EvalExpr(ctx, scope, index.Index);
                if (obj.Kind == RhaiKind.Array && idx.Kind == RhaiKind.Int)
                {
                    if (idx.I >= 0 && idx.I < obj.A.Count)
                    {
                        // 存入前 DeepClone：阻断 `a[0] = a` 自引用环
                        obj.A[(int)idx.I] = stmt.Op == "+="
                            ? DoPlus(obj.A[(int)idx.I], val)
                            : RhaiValues.DeepClone(val);
                    }
                }
                else if (obj.Kind == RhaiKind.Map && idx.IsStringy)
                {
                    if (stmt.Op == "+=")
                    {
                        var cur = obj.M.Get(idx.S);
                        obj.M.Set(idx.S, cur is not null ? DoPlus(cur, val) : RhaiValues.DeepClone(val));
                    }
                    else
                    {
                        obj.M.Set(idx.S, RhaiValues.DeepClone(val));
                    }
                }
                else if (obj.Kind == RhaiKind.Str && idx.Kind == RhaiKind.Int)
                {
                    throw new RhaiRuntimeException("string index assignment is not supported; strings are value types");
                }
                return null;
            }
            case AssignTarget.FieldTarget field:
            {
                var obj = await EvalExpr(ctx, scope, field.Target);
                if (obj.Kind == RhaiKind.Map)
                {
                    if (stmt.Op == "+=")
                    {
                        var cur = obj.M.Get(field.Name);
                        obj.M.Set(field.Name, cur is not null ? DoPlus(cur, val) : RhaiValues.DeepClone(val));
                    }
                    else
                    {
                        obj.M.Set(field.Name, RhaiValues.DeepClone(val));
                    }
                }
                return null;
            }
            default:
                return null;
        }
    }

    private static RhaiValue DoPlus(RhaiValue a, RhaiValue b)
    {
        if (a.Kind == RhaiKind.Str || b.Kind == RhaiKind.Str)
        {
            if (a.IsStringy)
            {
                if (b.IsStringy)
                {
                    var result = a.S + b.S;
                    if (result.Length > RhaiLimits.MaxStringLen)
                        throw new RhaiRuntimeException("string exceeds maximum length");
                    return RhaiValue.Str(result);
                }
                throw new RhaiRuntimeException($"cannot concatenate string with {Stdlib.TypeOf(b)}; use to_string()");
            }
        }
        if (a.Kind is RhaiKind.Int or RhaiKind.Float && b.Kind is RhaiKind.Int or RhaiKind.Float)
        {
            bool isFloat = a.Kind == RhaiKind.Float || b.Kind == RhaiKind.Float;
            if (isFloat)
            {
                return RhaiValue.Float(Num(a) + Num(b));
            }
            return RhaiValue.Int(a.I + b.I);
        }
        if (a.Kind == RhaiKind.Array && b.Kind == RhaiKind.Array)
        {
            var result = new List<RhaiValue>(a.A.Count + b.A.Count);
            result.AddRange(a.A);
            result.AddRange(b.A);
            if (result.Count > RhaiLimits.MaxArraySize)
                throw new RhaiRuntimeException("array exceeds maximum size");
            return RhaiValue.Arr(result);
        }
        throw new RhaiRuntimeException($"cannot add {Stdlib.TypeOf(a)} and {Stdlib.TypeOf(b)}");
    }

    private static double Num(RhaiValue v) => v.Kind == RhaiKind.Int ? v.I : v.D;

    // ── expressions ────────────────────────────────────────────

    private static async Task<RhaiValue> EvalExpr(InterpCtx ctx, RhaiValues.RhaiScope scope, Expr expr)
    {
        CheckOps(ctx);
        // 深嵌套表达式（如超长左折叠二元链）会线性加深递归，必须与解析深度一样封顶
        if (++ctx.EvalDepth > RhaiLimits.MaxEvalDepth)
            throw new RhaiRuntimeException("exceeded maximum expression nesting depth");
        try
        {
            return await EvalExprInner(ctx, scope, expr);
        }
        finally
        {
            ctx.EvalDepth--;
        }
    }

    private static async Task<RhaiValue> EvalExprInner(InterpCtx ctx, RhaiValues.RhaiScope scope, Expr expr)
    {
        switch (expr)
        {
            case UnitLitExpr: return RhaiValue.Unit;
            case IntLitExpr e: return RhaiValue.Int(e.Value);
            case FloatLitExpr e: return RhaiValue.Float(e.Value);
            case BoolLitExpr e: return RhaiValue.Bool(e.Value);
            case StringLitExpr e: return RhaiValue.Str(e.Value);
            case CharLitExpr e: return RhaiValue.Char(e.Value);
            case InterpStrLit e:
            {
                var sb = new System.Text.StringBuilder();
                foreach (var part in e.Parts)
                {
                    if (part is string lit) sb.Append(lit);
                    else if (part is Expr pe) sb.Append(Stdlib.ToStr(await EvalExpr(ctx, scope, pe)));
                }
                if (sb.Length > RhaiLimits.MaxStringLen)
                    throw new RhaiRuntimeException("string exceeds maximum length");
                return RhaiValue.Str(sb.ToString());
            }
            case IdentExpr e:
            {
                var v = RhaiValues.ScopeGet(scope, e.Name);
                if (v is null) throw new RhaiRuntimeException($"undefined variable '{e.Name}'");
                return v;
            }
            case ArrayLitExpr e:
            {
                var elements = new List<RhaiValue>(e.Elements.Count);
                foreach (var el in e.Elements)
                {
                    var v = await EvalExpr(ctx, scope, el);
                    elements.Add(RhaiValues.DeepClone(v));
                }
                if (elements.Count > RhaiLimits.MaxArraySize)
                    throw new RhaiRuntimeException("array exceeds maximum size");
                return RhaiValue.Arr(elements);
            }
            case MapLitExpr e:
            {
                var m = new RhaiMap();
                foreach (var entry in e.Entries)
                {
                    var v = await EvalExpr(ctx, scope, entry.Value);
                    m.Set(entry.Key, RhaiValues.DeepClone(v));
                    if (m.Count > RhaiLimits.MaxMapSize)
                        throw new RhaiRuntimeException("map exceeds maximum size");
                }
                return RhaiValue.Map(m);
            }
            case IndexExpr e:
            {
                var obj = await EvalExpr(ctx, scope, e.Target);
                var idx = await EvalExpr(ctx, scope, e.Index);
                if (obj.Kind == RhaiKind.Array)
                {
                    if (idx.Kind == RhaiKind.Int)
                    {
                        if (idx.I < 0 || idx.I >= obj.A.Count) return RhaiValue.Unit;
                        return obj.A[(int)idx.I];
                    }
                    throw new RhaiRuntimeException($"array index must be int (got {Stdlib.TypeOf(idx)})");
                }
                if (obj.Kind == RhaiKind.Map)
                {
                    if (idx.IsStringy) return obj.M.Get(idx.S) ?? RhaiValue.Unit;
                    throw new RhaiRuntimeException($"map index must be string (got {Stdlib.TypeOf(idx)})");
                }
                if (obj.Kind == RhaiKind.Str)
                {
                    if (idx.Kind == RhaiKind.Int)
                    {
                        if (idx.I < 0 || idx.I >= obj.S.Length) return RhaiValue.Unit;
                        return RhaiValue.Char(obj.S[(int)idx.I].ToString());
                    }
                    throw new RhaiRuntimeException("string index must be int");
                }
                throw new RhaiRuntimeException($"cannot index {Stdlib.TypeOf(obj)}");
            }
            case FieldExpr e:
            {
                var obj = await EvalExpr(ctx, scope, e.Target);
                if (obj.Kind == RhaiKind.Map)
                {
                    return obj.M.Get(e.Name) ?? RhaiValue.Unit;
                }
                throw new RhaiRuntimeException($"cannot access field '{e.Name}' on {Stdlib.TypeOf(obj)}");
            }
            case BinaryExpr e:
                return await EvalBinary(ctx, scope, e);
            case UnaryExpr e:
            {
                var v = await EvalExpr(ctx, scope, e.Operand);
                if (e.Op == "!") return RhaiValue.Bool(!RhaiValues.IsTruthy(v));
                if (e.Op == "-")
                {
                    if (v.Kind == RhaiKind.Int) return RhaiValue.Int(-v.I);
                    if (v.Kind == RhaiKind.Float) return RhaiValue.Float(-v.D);
                    throw new RhaiRuntimeException($"cannot negate {Stdlib.TypeOf(v)}");
                }
                throw new RhaiRuntimeException($"unknown unary operator {e.Op}");
            }
            case IfExprNode e:
            {
                var cond = await EvalExpr(ctx, scope, e.Cond);
                if (RhaiValues.IsTruthy(cond))
                {
                    return await EvalExpr(ctx, scope, e.Then);
                }
                if (e.Else is not null)
                {
                    return await EvalExpr(ctx, scope, e.Else);
                }
                return RhaiValue.Unit;
            }
            case CallExpr e:
                return await EvalCall(ctx, scope, e);
            case MethodCallExpr e:
                return await EvalMethodCall(ctx, scope, e);
            case FnExprNode e:
            {
                var fn = new RhaiFn
                {
                    Name = e.Name,
                    Params = e.Params,
                    Body = e.Body,
                    Closure = scope,
                };
                return RhaiValue.Fn(fn);
            }
            case BlockExprNode e:
            {
                try
                {
                    var r = await ExecBlock(ctx, scope, e.Block.Stmts);
                    return r ?? RhaiValue.Unit;
                }
                catch (ControlTokenException tok) when (tok.Kind == "return")
                {
                    return tok.Value ?? RhaiValue.Unit;
                }
            }
            default:
                throw new RhaiRuntimeException($"unknown expression type {expr.GetType().Name}");
        }
    }

    private static async Task<RhaiValue> EvalBinary(InterpCtx ctx, RhaiValues.RhaiScope scope, BinaryExpr expr)
    {
        if (expr.Op == "&&")
        {
            var l = await EvalExpr(ctx, scope, expr.Left);
            if (!RhaiValues.IsTruthy(l)) return RhaiValue.Bool(false);
            return RhaiValue.Bool(RhaiValues.IsTruthy(await EvalExpr(ctx, scope, expr.Right)));
        }
        if (expr.Op == "||")
        {
            var l = await EvalExpr(ctx, scope, expr.Left);
            if (RhaiValues.IsTruthy(l)) return RhaiValue.Bool(true);
            return RhaiValue.Bool(RhaiValues.IsTruthy(await EvalExpr(ctx, scope, expr.Right)));
        }
        var lv = await EvalExpr(ctx, scope, expr.Left);
        var rv = await EvalExpr(ctx, scope, expr.Right);
        switch (expr.Op)
        {
            case "+": return DoPlus(lv, rv);
            case "-":
                if (lv.Kind is RhaiKind.Int or RhaiKind.Float && rv.Kind is RhaiKind.Int or RhaiKind.Float)
                {
                    bool isF = lv.Kind == RhaiKind.Float || rv.Kind == RhaiKind.Float;
                    return isF ? RhaiValue.Float(Num(lv) - Num(rv)) : RhaiValue.Int(lv.I - rv.I);
                }
                throw new RhaiRuntimeException($"cannot subtract {Stdlib.TypeOf(lv)} and {Stdlib.TypeOf(rv)}");
            case "*":
                if (lv.Kind is RhaiKind.Int or RhaiKind.Float && rv.Kind is RhaiKind.Int or RhaiKind.Float)
                {
                    bool isF = lv.Kind == RhaiKind.Float || rv.Kind == RhaiKind.Float;
                    return isF ? RhaiValue.Float(Num(lv) * Num(rv)) : RhaiValue.Int(lv.I * rv.I);
                }
                throw new RhaiRuntimeException($"cannot multiply {Stdlib.TypeOf(lv)} and {Stdlib.TypeOf(rv)}");
            case "/":
                if (lv.Kind is RhaiKind.Int or RhaiKind.Float && rv.Kind is RhaiKind.Int or RhaiKind.Float)
                {
                    if (Num(rv) == 0) throw new RhaiRuntimeException("division by zero");
                    bool isF = lv.Kind == RhaiKind.Float || rv.Kind == RhaiKind.Float
                        || (lv.Kind == RhaiKind.Int && rv.Kind == RhaiKind.Int && lv.I % rv.I != 0);
                    return isF ? RhaiValue.Float(Num(lv) / Num(rv)) : RhaiValue.Int(lv.I / rv.I);
                }
                throw new RhaiRuntimeException($"cannot divide {Stdlib.TypeOf(lv)} and {Stdlib.TypeOf(rv)}");
            case "%":
                if (lv.Kind == RhaiKind.Int && rv.Kind == RhaiKind.Int)
                {
                    if (rv.I == 0) throw new RhaiRuntimeException("modulo by zero");
                    return RhaiValue.Int(lv.I % rv.I);
                }
                throw new RhaiRuntimeException($"cannot modulo {Stdlib.TypeOf(lv)} and {Stdlib.TypeOf(rv)}");
            case "==": return RhaiValue.Bool(RhaiValues.RhaiEquals(lv, rv));
            case "!=": return RhaiValue.Bool(!RhaiValues.RhaiEquals(lv, rv));
            case "<": return RhaiValue.Bool(CompareLt(lv, rv));
            case ">": return RhaiValue.Bool(CompareLt(rv, lv));
            case "<=": return RhaiValue.Bool(!CompareLt(rv, lv));
            case ">=": return RhaiValue.Bool(!CompareLt(lv, rv));
            default: throw new RhaiRuntimeException($"unknown operator {expr.Op}");
        }
    }

    private static bool CompareLt(RhaiValue a, RhaiValue b)
    {
        if (a.Kind is RhaiKind.Int or RhaiKind.Float && b.Kind is RhaiKind.Int or RhaiKind.Float)
        {
            return Num(a) < Num(b);
        }
        if (a.Kind == RhaiKind.Str && b.Kind == RhaiKind.Str) return string.CompareOrdinal(a.S, b.S) < 0;
        if (a.Kind == RhaiKind.Char && b.Kind == RhaiKind.Char) return string.CompareOrdinal(a.S, b.S) < 0;
        if (a.Kind == RhaiKind.Bool && b.Kind == RhaiKind.Bool) return !a.B && b.B;
        throw new RhaiRuntimeException($"cannot compare {Stdlib.TypeOf(a)} and {Stdlib.TypeOf(b)}");
    }

    private static async Task<RhaiValue> EvalCall(InterpCtx ctx, RhaiValues.RhaiScope scope, CallExpr expr)
    {
        if (expr.Callee is not IdentExpr ident)
        {
            var fn = await EvalExpr(ctx, scope, expr.Callee);
            // TS: Promise.all 并发求值参数
            var argTasks = expr.Args.Select(a => EvalExpr(ctx, scope, a)).ToList();
            var args = new List<RhaiValue>(argTasks.Count);
            foreach (var t in argTasks) args.Add(await t);
            return await CallFnDirect(ctx, fn, args);
        }
        var name = ident.Name;
        var fnVal = RhaiValues.ScopeGet(scope, name);
        if (fnVal is not null && fnVal.Kind == RhaiKind.Fn)
        {
            var args2 = new List<RhaiValue>(expr.Args.Count);
            foreach (var a in expr.Args) args2.Add(await EvalExpr(ctx, scope, a));
            return await CallFnDirect(ctx, fnVal, args2);
        }
        throw new RhaiRuntimeException($"undefined function '{name}'");
    }

    private static async Task<RhaiValue> CallFnDirect(InterpCtx ctx, RhaiValue fnVal, IReadOnlyList<RhaiValue> args)
    {
        if (fnVal.Kind != RhaiKind.Fn) throw new RhaiRuntimeException($"cannot call {Stdlib.TypeOf(fnVal)}");
        var fn = fnVal.F;
        if (fn.IsHost && fn.HostCall is not null)
        {
            ctx.HostCalls++;
            if (ctx.HostCalls > RhaiLimits.MaxHostCalls)
                throw new RhaiRuntimeException("exceeded maximum host calls");
            ctx.Ct.ThrowIfCancellationRequested();
            return await fn.HostCall(args.ToArray(), ctx.Ct);
        }
        CheckCallLevel(ctx);
        ctx.CallLevel++;
        try
        {
            var fnScope = RhaiValues.NewScope(fn.Closure);
            for (int i = 0; i < fn.Params.Count; i++)
            {
                RhaiValues.ScopeDeclare(fnScope, fn.Params[i],
                    i < args.Count ? RhaiValues.DeepClone(args[i]) : RhaiValue.Unit);
            }
            var r = await ExecBlock(ctx, fnScope, fn.Body.Stmts);
            return r ?? RhaiValue.Unit;
        }
        catch (ControlTokenException tok) when (tok.Kind == "return")
        {
            return tok.Value ?? RhaiValue.Unit;
        }
        // throw / pause / cancelled 等控制令牌一律向调用方传播
        finally
        {
            ctx.CallLevel--;
        }
    }

    private static async Task<RhaiValue> EvalMethodCall(InterpCtx ctx, RhaiValues.RhaiScope scope, MethodCallExpr expr)
    {
        var target = await EvalExpr(ctx, scope, expr.Target);
        var args = new List<RhaiValue>(expr.Args.Count);
        foreach (var a in expr.Args) args.Add(await EvalExpr(ctx, scope, a));
        var name = expr.Name;
        var result = Stdlib.CallStringMethod(target, name, args);
        if (result is not null) return result.Value;
        result = Stdlib.CallArrayMethod(target, name, args);
        if (result is not null) return result.Value;
        result = Stdlib.CallMapMethod(target, name, args);
        if (result is not null) return result.Value;
        switch (name)
        {
            case "to_string": return RhaiValue.Str(Stdlib.ToStr(target));
            case "len": return RhaiValue.Int(Stdlib.LenOf(target));
            default:
                throw new RhaiRuntimeException($"method '{name}' is not registered for type '{Stdlib.TypeOf(target)}'");
        }
    }

    // ── stdlib install ─────────────────────────────────────────

    private static RhaiValue HostFn(string name, IReadOnlyList<string> paramList,
        Func<RhaiValue[], CancellationToken, Task<RhaiValue>> hostCall)
    {
        return RhaiValue.Fn(new RhaiFn
        {
            Name = name,
            Params = paramList,
            Body = Block.Empty,
            IsHost = true,
            HostCall = hostCall,
        });
    }

    private static RhaiValue Arg(IReadOnlyList<RhaiValue> args, int i) =>
        i < args.Count ? args[i] : RhaiValue.Unit;

    private static void InstallStdlib(RhaiValues.RhaiScope scope, InterpCtx ctx)
    {
        RhaiValues.ScopeDeclare(scope, "type_of", HostFn("type_of", ["x"],
            (args, _) => Task.FromResult(RhaiValue.Str(Stdlib.TypeOf(Arg(args, 0))))));
        RhaiValues.ScopeDeclare(scope, "to_string", HostFn("to_string", ["x"],
            (args, _) => Task.FromResult(RhaiValue.Str(Stdlib.ToStr(Arg(args, 0))))));
        RhaiValues.ScopeDeclare(scope, "len", HostFn("len", ["x"],
            (args, _) => Task.FromResult(RhaiValue.Int(Stdlib.LenOf(Arg(args, 0))))));
        RhaiValues.ScopeDeclare(scope, "print", HostFn("print", ["msg"],
            (args, _) => { ctx.Host.Log(Stdlib.ToStr(Arg(args, 0))); return Task.FromResult(RhaiValue.Unit); }));
        RhaiValues.ScopeDeclare(scope, "debug", HostFn("debug", ["msg"],
            (args, _) => { ctx.Host.Log(Stdlib.ToStr(Arg(args, 0))); return Task.FromResult(RhaiValue.Unit); }));
        RhaiValues.ScopeDeclare(scope, "json_encode", HostFn("json_encode", ["v"],
            (args, _) => Task.FromResult(RhaiValue.Str(Stdlib.JsonEncode(Arg(args, 0))))));
        RhaiValues.ScopeDeclare(scope, "fingerprint", HostFn("fingerprint", ["text"],
            (args, _) => Task.FromResult(RhaiValue.Str(Stdlib.Fingerprint(Stdlib.ToStr(Arg(args, 0)))))));
    }

    // ── host fns（workflowHost / hostBridge 桥）────────────────

    private static readonly HashSet<string> ValidDuties = new()
    { "designer", "developer", "reviewer", "designer+reviewer" };

    private static JsonNode? RhaiToJsValue(RhaiValue v) => Stdlib.RhaiToJs(v);

    public static void InstallHostFns(RhaiValues.RhaiScope scope, InterpCtx ctx, IRhaiHost host)
    {
        RhaiValues.ScopeDeclare(scope, "agent", HostFn("agent", ["prompt", "opts"], async (args, ct) =>
        {
            var prompt = Arg(args, 0);
            if (!prompt.IsStringy)
                throw new RhaiRuntimeException("agent() first argument must be a string prompt");
            if (args.Length < 2 || Arg(args, 1).Kind != RhaiKind.Map)
                throw new RhaiRuntimeException("agent() requires an opts map with duty as second argument");
            var optsMap = Arg(args, 1).M;
            var dutyVal = optsMap.Get("duty");
            if (dutyVal is null || !dutyVal.IsStringy)
                throw new RhaiRuntimeException("agent() opts must include duty (string)");
            var duty = dutyVal.S;
            if (!ValidDuties.Contains(duty))
                throw new RhaiRuntimeException($"agent() duty '{duty}' is not valid (must be designer/developer/reviewer/designer+reviewer)");
            var opts = new AgentCallOpts
            {
                Prompt = prompt.S,
                Duty = duty,
                Label = StrOpt(optsMap, "label"),
                Phase = StrOpt(optsMap, "phase"),
                CapabilityMode = StrOpt(optsMap, "capability_mode"),
                OutputSchema = optsMap.Get("output_schema") is { } schemaVal ? RhaiToJsValue(schemaVal) as JsonObject : null,
            };
            foreach (var u in new[] { "isolation_worktree", "fork_context", "resume_from", "agent_type", "max_output_tokens" })
            {
                if (optsMap.Has(u))
                    throw new RhaiRuntimeException($"agent() opts.{u} is unsupported in ChatACP (zero-spawn, no child agents)");
            }
            return await host.AgentAsync(opts, ct);
        }));

        RhaiValues.ScopeDeclare(scope, "parallel", HostFn("parallel", ["items"], async (args, ct) =>
        {
            var items = Arg(args, 0);
            if (items.Kind != RhaiKind.Array)
                throw new RhaiRuntimeException("parallel() requires an array of opts maps");
            if (items.A.Count > RhaiLimits.MaxParallel)
                throw new RhaiRuntimeException($"parallel() exceeds maximum of 16 items (got {items.A.Count})");
            var optsArray = new List<AgentCallOpts>(items.A.Count);
            foreach (var item in items.A)
            {
                if (item.Kind != RhaiKind.Map)
                    throw new RhaiRuntimeException("parallel() items must be opts maps");
                var promptVal = item.M.Get("prompt");
                if (promptVal is null || !promptVal.IsStringy)
                    throw new RhaiRuntimeException("parallel() each item must have a prompt");
                var dutyVal = item.M.Get("duty");
                if (dutyVal is null || !dutyVal.IsStringy)
                    throw new RhaiRuntimeException("parallel() each item must have a duty");
                if (!ValidDuties.Contains(dutyVal.S))
                    throw new RhaiRuntimeException($"parallel() duty '{dutyVal.S}' is not valid");
                optsArray.Add(new AgentCallOpts
                {
                    Prompt = promptVal.S,
                    Duty = dutyVal.S,
                    Label = StrOpt(item.M, "label"),
                    Phase = StrOpt(item.M, "phase"),
                    OutputSchema = item.M.Get("output_schema") is { } sv ? RhaiToJsValue(sv) as JsonObject : null,
                });
            }
            var results = await host.ParallelAsync(optsArray, ct);
            return RhaiValue.Arr(results);
        }));

        RhaiValues.ScopeDeclare(scope, "phase", HostFn("phase", ["title"], (args, _) =>
        {
            host.Phase(Stdlib.ToStr(Arg(args, 0)));
            return Task.FromResult(RhaiValue.Unit);
        }));

        RhaiValues.ScopeDeclare(scope, "log", HostFn("log", ["msg"], (args, _) =>
        {
            host.Log(Stdlib.ToStr(Arg(args, 0)));
            return Task.FromResult(RhaiValue.Unit);
        }));

        RhaiValues.ScopeDeclare(scope, "complete", HostFn("complete", ["value"], (args, _) =>
        {
            throw new ControlTokenException("complete", Arg(args, 0));
        }));

        RhaiValues.ScopeDeclare(scope, "pause", HostFn("pause", ["kind", "msg"], async (args, ct) =>
        {
            var kindStr = Arg(args, 0).IsStringy ? Arg(args, 0).S : "user";
            var msg = args.Length > 1 ? Stdlib.ToStr(Arg(args, 1)) : "paused";
            var pk = PauseKind.Normalize(kindStr);
            host.OnPause(pk, msg);
            await host.WaitResumeAsync(ct);
            return RhaiValue.Unit;
        }));

        RhaiValues.ScopeDeclare(scope, "await_user", HostFn("await_user", ["kind", "msg"], async (args, ct) =>
        {
            var msg = args.Length > 1 ? Stdlib.ToStr(Arg(args, 1)) : "awaiting user input";
            host.OnPause(PauseKind.User, msg);
            await host.WaitResumeAsync(ct);
            return RhaiValue.Unit;
        }));

        RhaiValues.ScopeDeclare(scope, "budget", HostFn("budget", [], (args, _) =>
        {
            var b = host.Budget();
            var m = new RhaiMap();
            m.Set("total", RhaiValue.Int(b.Total));
            m.Set("spent", RhaiValue.Int(b.Spent));
            m.Set("reserved", RhaiValue.Int(b.Reserved));
            m.Set("remaining", RhaiValue.Int(b.Remaining));
            return Task.FromResult(RhaiValue.Map(m));
        }));

        RhaiValues.ScopeDeclare(scope, "write_scratch_file", HostFn("write_scratch_file", ["name", "content"],
            async (args, ct) => RhaiValue.Str(await host.WriteScratchAsync(Stdlib.ToStr(Arg(args, 0)), Stdlib.ToStr(Arg(args, 1)), ct))));

        RhaiValues.ScopeDeclare(scope, "read_scratch_file", HostFn("read_scratch_file", ["name"],
            async (args, ct) => RhaiValue.Str(await host.ReadScratchAsync(Stdlib.ToStr(Arg(args, 0)), ct))));

        RhaiValues.ScopeDeclare(scope, "git_diff_since", HostFn("git_diff_since", ["commit"],
            async (args, ct) => RhaiValue.Str(await host.GitDiffSinceAsync(Stdlib.ToStr(Arg(args, 0)), ct))));

        RhaiValues.ScopeDeclare(scope, "telemetry_event", HostFn("telemetry_event", ["name", "fields"], (args, _) =>
        {
            var name = Stdlib.ToStr(Arg(args, 0));
            var fields = args.Length > 1 ? Stdlib.JsonEncode(Arg(args, 1)) : "{}";
            host.Log($"[telemetry] {name}: {fields}");
            return Task.FromResult(RhaiValue.Unit);
        }));

        // ---- Host tools（read_file / list_dir / grep_search / write_file /
        // run_terminal …）。取代已移除的 run_script MCP 工具。
        async Task<RhaiValue> RunTool(string name, JsonObject req, CancellationToken ct)
        {
            var r = await host.CallToolAsync(name, req, ct);
            if (r is null || !r.Ok)
            {
                var code = string.IsNullOrEmpty(r?.ErrorCode) ? "" : $"{r!.ErrorCode}: ";
                throw new RhaiRuntimeException(Hints.WithRhaiHint($"{name} failed: {code}{r?.ErrorMessage ?? "unknown error"}"));
            }
            return ToolValueToRhai(r!.Value);
        }

        static string StrArg(RhaiValue v) => v.Kind == RhaiKind.Unit ? "" : Stdlib.ToStr(v);
        static RhaiMap? MapOpt(RhaiValue v) => v.Kind == RhaiKind.Map ? v.M : null;
        static long? IntOpt(RhaiMap m, string key) =>
            m.Get(key) is { Kind: RhaiKind.Int } v ? v.I : null;
        static string? StrOpt(RhaiMap m, string key) =>
            m.Get(key) is { } v && v.IsStringy ? v.S : null;
        static bool? BoolOpt(RhaiMap m, string key) =>
            m.Get(key) is { Kind: RhaiKind.Bool } v ? v.B : null;

        RhaiValues.ScopeDeclare(scope, "read_file", HostFn("read_file", ["path", "opts"], async (args, ct) =>
        {
            var p = StrArg(Arg(args, 0));
            if (p.Length == 0) throw new RhaiRuntimeException("read_file requires a path");
            var req = new JsonObject { ["path"] = p };
            if (MapOpt(Arg(args, 1)) is { } o)
            {
                var s = IntOpt(o, "start_line");
                var e = IntOpt(o, "end_line");
                if (s is not null) req["startLine"] = s;
                if (e is not null) req["endLine"] = e;
            }
            return await RunTool("read_file", req, ct);
        }));

        RhaiValues.ScopeDeclare(scope, "list_dir", HostFn("list_dir", ["path"], async (args, ct) =>
        {
            var p = StrArg(Arg(args, 0));
            var req = new JsonObject();
            if (p.Length > 0) req["path"] = p;
            return await RunTool("list_dir", req, ct);
        }));

        RhaiValues.ScopeDeclare(scope, "create_directory", HostFn("create_directory", ["path"], async (args, ct) =>
        {
            var p = StrArg(Arg(args, 0));
            if (p.Length == 0) throw new RhaiRuntimeException("create_directory requires a path");
            return await RunTool("create_directory", new JsonObject { ["path"] = p }, ct);
        }));

        RhaiValues.ScopeDeclare(scope, "file_search", HostFn("file_search", ["pattern", "opts"], async (args, ct) =>
        {
            var pattern = StrArg(Arg(args, 0));
            if (pattern.Length == 0) throw new RhaiRuntimeException("file_search requires a glob pattern");
            var req = new JsonObject { ["pattern"] = pattern };
            if (MapOpt(Arg(args, 1)) is { } o)
            {
                var ex = StrOpt(o, "exclude");
                var mr = IntOpt(o, "max_results");
                if (ex is not null) req["exclude"] = ex;
                if (mr is not null) req["maxResults"] = mr;
            }
            return await RunTool("file_search", req, ct);
        }));

        RhaiValues.ScopeDeclare(scope, "grep_search", HostFn("grep_search", ["query", "opts"], async (args, ct) =>
        {
            var query = StrArg(Arg(args, 0));
            if (query.Length == 0) throw new RhaiRuntimeException("grep_search requires a query");
            var req = new JsonObject { ["query"] = query };
            if (MapOpt(Arg(args, 1)) is { } o)
            {
                var re = BoolOpt(o, "is_regexp");
                var inc = StrOpt(o, "include_pattern");
                var mr = IntOpt(o, "max_results");
                if (re is not null) req["isRegexp"] = re;
                if (inc is not null) req["includePattern"] = inc;
                if (mr is not null) req["maxResults"] = mr;
            }
            return await RunTool("grep_search", req, ct);
        }));

        RhaiValues.ScopeDeclare(scope, "get_errors", HostFn("get_errors", ["file_paths"], async (args, ct) =>
        {
            var a = Arg(args, 0);
            List<string>? filePaths = null;
            if (a.Kind == RhaiKind.Array)
            {
                filePaths = a.A.Select(Stdlib.ToStr).Where(s => s.Length > 0).ToList();
            }
            else
            {
                var s = StrArg(a);
                if (s.Length > 0) filePaths = [s];
            }
            var req = new JsonObject();
            if (filePaths is not null)
            {
                var arr = new JsonArray();
                foreach (var p in filePaths) arr.AddValue(p);
                req["filePaths"] = arr;
            }
            return await RunTool("get_errors", req, ct);
        }));

        RhaiValues.ScopeDeclare(scope, "write_file", HostFn("write_file", ["path", "content"], async (args, ct) =>
        {
            var p = StrArg(Arg(args, 0));
            if (p.Length == 0) throw new RhaiRuntimeException("write_file requires a path");
            var content = Arg(args, 1).Kind == RhaiKind.Unit ? "" : Stdlib.ToStr(Arg(args, 1));
            return await RunTool("write_file", new JsonObject { ["path"] = p, ["content"] = content }, ct);
        }));

        RhaiValues.ScopeDeclare(scope, "run_terminal", HostFn("run_terminal", ["command", "opts"], async (args, ct) =>
        {
            var command = StrArg(Arg(args, 0));
            if (command.Length == 0) throw new RhaiRuntimeException("run_terminal requires a command");
            var req = new JsonObject { ["command"] = command };
            if (MapOpt(Arg(args, 1)) is { } o)
            {
                var cwd = StrOpt(o, "cwd");
                var t = IntOpt(o, "timeout_ms");
                if (cwd is not null) req["cwd"] = cwd;
                if (t is not null) req["timeout"] = t;
            }
            return await RunTool("run_terminal", req, ct);
        }));

        foreach (var name in new[] { "timestamp", "sleep", "exit", "eval" })
        {
            var fnName = name;
            RhaiValues.ScopeDeclare(scope, name, HostFn(name, [], (_, _) =>
            {
                var hints = new Dictionary<string, string>
                {
                    ["timestamp"] = "timestamp() is unavailable: workflow scripts must be deterministic. Pass timestamps via args.",
                    ["sleep"] = "sleep() is unavailable in workflow scripts — host calls already block until done.",
                    ["exit"] = "exit() is unavailable — end a workflow with complete(value) or pause(kind, msg).",
                    ["eval"] = "eval() is disabled for security.",
                };
                throw new RhaiRuntimeException(Hints.WithRhaiHint(hints.GetValueOrDefault(fnName, $"{fnName}() is unavailable")));
            }));
        }
    }

    /// <summary>Host tool result value → Rhai value（null→()、标量/array/map 递归）。</summary>
    public static RhaiValue ToolValueToRhai(JsonNode? v)
    {
        if (v is null) return RhaiValue.Unit;
        switch (v)
        {
            case JsonValue jv:
                // JsonValue 底层既可能是 JsonElement（parse 产物），也可能是装箱原始值
                //（new JsonObject{["k"]=2} → int 装箱）—— TryGetValue<long> 对 int 装箱
                // 不成立，须逐类型尝试 + JsonElement kind 兜底。
                if (jv.TryGetValue<bool>(out var bv)) return RhaiValue.Bool(bv);
                if (jv.TryGetValue<long>(out var lv)) return RhaiValue.Int(lv);
                if (jv.TryGetValue<int>(out var iv)) return RhaiValue.Int(iv);
                if (jv.TryGetValue<double>(out var dv)) return RhaiValue.FromNumber(dv);
                if (jv.TryGetValue<string>(out var sv)) return RhaiValue.Str(sv);
                if (jv.TryGetValue<System.Text.Json.JsonElement>(out var el))
                {
                    switch (el.ValueKind)
                    {
                        case System.Text.Json.JsonValueKind.Number:
                            if (el.TryGetInt64(out var l2)) return RhaiValue.Int(l2);
                            return RhaiValue.FromNumber(el.GetDouble());
                        case System.Text.Json.JsonValueKind.True: return RhaiValue.Bool(true);
                        case System.Text.Json.JsonValueKind.False: return RhaiValue.Bool(false);
                        case System.Text.Json.JsonValueKind.String: return RhaiValue.Str(el.GetString() ?? "");
                    }
                }
                return RhaiValue.Unit;
            case JsonArray arr:
                var list = new List<RhaiValue>(arr.Count);
                foreach (var item in arr) list.Add(ToolValueToRhai(item));
                return RhaiValue.Arr(list);
            case JsonObject obj:
                var m = new RhaiMap();
                foreach (var (k, val) in obj) m.Set(k, ToolValueToRhai(val));
                return RhaiValue.Map(m);
            default:
                return RhaiValue.Str(v.ToJsonString());
        }
    }
}
