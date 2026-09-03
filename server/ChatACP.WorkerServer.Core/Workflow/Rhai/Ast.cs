// ast.cs — AST node types for the ChatACP Rhai subset interpreter.
// Port of src/acp-module/workers/rhai/ast.ts.
// Deviation: StringLit is extended by InterpStrLit (backtick template with
// literal parts + embedded expressions, parser-resolved from InterpString).

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public sealed record NodePos(int Line, int Col);

public abstract record Expr(NodePos Pos);

public sealed record UnitLitExpr(NodePos Pos) : Expr(Pos);
public sealed record IntLitExpr(long Value, NodePos Pos) : Expr(Pos);
public sealed record FloatLitExpr(double Value, NodePos Pos) : Expr(Pos);
public sealed record BoolLitExpr(bool Value, NodePos Pos) : Expr(Pos);
public sealed record StringLitExpr(string Value, NodePos Pos) : Expr(Pos);
public sealed record CharLitExpr(string Value, NodePos Pos) : Expr(Pos);
/// <summary>Backtick template string: alternating literal chunks and ${expr} parts.</summary>
public sealed record InterpStrLit(IReadOnlyList<object> Parts, NodePos Pos) : Expr(Pos); // object = string | Expr
public sealed record ArrayLitExpr(IReadOnlyList<Expr> Elements, NodePos Pos) : Expr(Pos);
public sealed record MapEntry(string Key, Expr Value);
public sealed record MapLitExpr(IReadOnlyList<MapEntry> Entries, NodePos Pos) : Expr(Pos);
public sealed record IdentExpr(string Name, NodePos Pos) : Expr(Pos);
public sealed record IndexExpr(Expr Target, Expr Index, NodePos Pos) : Expr(Pos);
public sealed record FieldExpr(Expr Target, string Name, NodePos Pos) : Expr(Pos);
public sealed record CallExpr(Expr Callee, IReadOnlyList<Expr> Args, NodePos Pos) : Expr(Pos);
public sealed record MethodCallExpr(Expr Target, string Name, IReadOnlyList<Expr> Args, NodePos Pos) : Expr(Pos);
public sealed record BinaryExpr(string Op, Expr Left, Expr Right, NodePos Pos) : Expr(Pos);
public sealed record UnaryExpr(string Op, Expr Operand, NodePos Pos) : Expr(Pos);
public sealed record IfExprNode(Expr Cond, Expr Then, Expr? Else, NodePos Pos) : Expr(Pos);
public sealed record FnExprNode(string? Name, IReadOnlyList<string> Params, Block Body, NodePos Pos) : Expr(Pos);
/// <summary>块表达式：if 表达式的 then/else 分支由 blockToExpr 生成（Rhai 块即表达式）。</summary>
public sealed record BlockExprNode(Block Block, NodePos Pos) : Expr(Pos);

public abstract record Stmt(NodePos Pos);

public sealed record LetStmt(string Name, bool IsConst, Expr Init, NodePos Pos) : Stmt(Pos);
public abstract record AssignTarget
{
    private AssignTarget() { }
    public sealed record IdentTarget(string Name) : AssignTarget;
    public sealed record IndexTarget(Expr Target, Expr Index) : AssignTarget;
    public sealed record FieldTarget(Expr Target, string Name) : AssignTarget;
}
public sealed record AssignStmt(AssignTarget Target, string Op, Expr Value, NodePos Pos) : Stmt(Pos); // Op: "=" | "+="
public sealed record ExprStmt(Expr Expr, NodePos Pos) : Stmt(Pos);
public sealed record IfStmt(Expr Cond, Block Then, Block? Else, NodePos Pos) : Stmt(Pos);
public sealed record ForStmt(string VarName, Expr Iterable, Block Body, NodePos Pos) : Stmt(Pos);
public sealed record WhileStmt(Expr Cond, Block Body, NodePos Pos) : Stmt(Pos);
public sealed record LoopStmt(Block Body, NodePos Pos) : Stmt(Pos);
public sealed record BreakStmt(NodePos Pos) : Stmt(Pos);
public sealed record ContinueStmt(NodePos Pos) : Stmt(Pos);
public sealed record ReturnStmt(Expr? Value, NodePos Pos) : Stmt(Pos);
public sealed record FnDeclStmt(string Name, IReadOnlyList<string> Params, Block Body, NodePos Pos) : Stmt(Pos);
public sealed record TryStmt(Block Body, string CatchVar, Block CatchBody, NodePos Pos) : Stmt(Pos);
public sealed record ThrowStmt(Expr Value, NodePos Pos) : Stmt(Pos);

public sealed record Block(IReadOnlyList<Stmt> Stmts)
{
    public static readonly Block Empty = new(Array.Empty<Stmt>());
}

public sealed record Program(IReadOnlyList<Stmt> Stmts);
