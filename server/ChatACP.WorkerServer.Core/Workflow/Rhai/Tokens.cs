// tokens.cs — Token types and reserved keywords for the ChatACP Rhai subset.
// Port of src/acp-module/workers/rhai/tokens.ts (syntax surface identical,
// plus backtick template strings — see Lexer.cs, documented deviation).

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public enum TokenType
{
    Eof,
    Int,
    Float,
    String,
    Char,
    InterpString,   // backtick template string (raw content; ${} split by parser)
    Ident,
    Let,
    Const,
    If,
    Else,
    For,
    In,
    While,
    Loop,
    Break,
    Continue,
    Fn,
    Return,
    Try,
    Catch,
    Throw,
    True,
    False,
    Unit,
    Plus,
    Minus,
    Star,
    Slash,
    Percent,
    PlusEq,
    Eq,
    EqEq,
    NotEq,
    Lt,
    Gt,
    LtEq,
    GtEq,
    And,
    Or,
    Not,
    LParen,
    RParen,
    LBrace,
    RBrace,
    LBracket,
    RBracket,
    HashBrace,
    Comma,
    Semicolon,
    Colon,
    Dot,
    Question,
    Reserved,
}

public sealed record Token(TokenType Type, string Lexeme, int Line, int Col);

public static class RhaiTokens
{
    public static readonly HashSet<string> ReservedKeywords = new()
    {
        "shared", "sync", "async", "await", "spawn", "go", "thread",
        "new", "match", "case", "default", "void", "null", "nil",
        "exit", "static", "var",
    };

    private static readonly Dictionary<string, TokenType> KeywordMap = new()
    {
        ["let"] = TokenType.Let,
        ["const"] = TokenType.Const,
        ["if"] = TokenType.If,
        ["else"] = TokenType.Else,
        ["for"] = TokenType.For,
        ["in"] = TokenType.In,
        ["while"] = TokenType.While,
        ["loop"] = TokenType.Loop,
        ["break"] = TokenType.Break,
        ["continue"] = TokenType.Continue,
        ["fn"] = TokenType.Fn,
        ["return"] = TokenType.Return,
        ["try"] = TokenType.Try,
        ["catch"] = TokenType.Catch,
        ["throw"] = TokenType.Throw,
        ["true"] = TokenType.True,
        ["false"] = TokenType.False,
    };

    public static TokenType? KeywordTokenType(string ident) =>
        ReservedKeywords.Contains(ident) ? TokenType.Reserved
        : KeywordMap.TryGetValue(ident, out var t) ? t
        : null;

    public const string ParenUnit = "()";
}
