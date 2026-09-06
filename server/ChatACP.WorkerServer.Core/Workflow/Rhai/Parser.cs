// parser.cs — Recursive-descent + Pratt binary operator parser for the
// ChatACP Rhai subset. Port of src/acp-module/workers/rhai/parser.ts.
// Deviation: InterpString tokens (backtick templates) are segmented here —
// literal parts unescaped, ${expr} fragments recursively parsed as expressions.

using System.Text;

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public sealed class ParseException(string msg, int line, int col)
    : Exception($"{msg} at line {line} col {col}")
{
    public int Line { get; } = line;
    public int Col { get; } = col;
}

public static class Parser
{
    public static Program Parse(string src)
    {
        var tokens = Lexer.Lex(src);
        var ctx = new ParseCtx(tokens);
        var stmts = new List<Stmt>();
        while (!Check(ctx, TokenType.Eof))
        {
            stmts.Add(ParseStmt(ctx));
        }
        return new Program(stmts);
    }

    private sealed class ParseCtx(List<Token> tokens)
    {
        public List<Token> Tokens = tokens;
        public int Pos;
        // 语句/表达式递归深度（防 `((((…`、`{{{…`、深嵌套字面量打爆栈）
        public int Depth;
    }

    private static Token Peek(ParseCtx ctx, int off = 0) =>
        ctx.Tokens[Math.Min(ctx.Pos + off, ctx.Tokens.Count - 1)];

    private static Token Advance(ParseCtx ctx) => ctx.Tokens[ctx.Pos++];

    private static bool Check(ParseCtx ctx, TokenType type) => Peek(ctx).Type == type;

    private static Token? Match(ParseCtx ctx, params TokenType[] types)
    {
        if (types.Contains(Peek(ctx).Type)) return Advance(ctx);
        return null;
    }

    private static Token Expect(ParseCtx ctx, TokenType type, string what)
    {
        if (Peek(ctx).Type != type)
        {
            var t = Peek(ctx);
            throw new ParseException($"expected {what} but got '{TokText(t)}'", t.Line, t.Col);
        }
        return Advance(ctx);
    }

    private static NodePos Pos(Token t) => new(t.Line, t.Col);

    private static string TokText(Token t) => t.Lexeme.Length > 0 ? t.Lexeme : t.Type.ToString();

    private static bool ReservedCheck(string ident) => RhaiTokens.ReservedKeywords.Contains(ident);

    // ── statements ─────────────────────────────────────────────

    private static Stmt ParseStmt(ParseCtx ctx)
    {
        // 块/控制流语句递归（ParseStmt↔ParseBlock）与表达式递归同用一计数器封顶
        if (++ctx.Depth > RhaiLimits.MaxParseDepth)
        {
            var t0 = Peek(ctx);
            throw new ParseException("exceeded maximum nesting depth", t0.Line, t0.Col);
        }
        try
        {
            return ParseStmtInner(ctx);
        }
        finally
        {
            ctx.Depth--;
        }
    }

    private static Stmt ParseStmtInner(ParseCtx ctx)
    {
        var t = Peek(ctx);

        switch (t.Type)
        {
            case TokenType.Let or TokenType.Const:
                return ParseLet(ctx);
            case TokenType.If:
                return ParseIfStmt(ctx);
            case TokenType.For:
                return ParseFor(ctx);
            case TokenType.While:
                return ParseWhile(ctx);
            case TokenType.Loop:
                return ParseLoop(ctx);
            case TokenType.Break:
            {
                var tk = Advance(ctx);
                Match(ctx, TokenType.Semicolon);
                return new BreakStmt(Pos(tk));
            }
            case TokenType.Continue:
            {
                var tk = Advance(ctx);
                Match(ctx, TokenType.Semicolon);
                return new ContinueStmt(Pos(tk));
            }
            case TokenType.Return:
            {
                var tk = Advance(ctx);
                Expr? value = null;
                if (!Check(ctx, TokenType.Semicolon) && !Check(ctx, TokenType.RBrace) && !Check(ctx, TokenType.Eof))
                {
                    value = ParseExpr(ctx);
                }
                Match(ctx, TokenType.Semicolon);
                return new ReturnStmt(value, Pos(tk));
            }
            case TokenType.Fn:
                return ParseFnDecl(ctx);
            case TokenType.Try:
                return ParseTry(ctx);
            case TokenType.Throw:
            {
                var tk = Advance(ctx);
                var value = ParseExpr(ctx);
                Match(ctx, TokenType.Semicolon);
                return new ThrowStmt(value, Pos(tk));
            }
            case TokenType.Reserved:
                throw new ParseException(
                    $"reserved keyword '{t.Lexeme}' cannot be used as a statement", t.Line, t.Col);
            default:
                return ParseExprOrAssign(ctx);
        }
    }

    private static Stmt ParseLet(ParseCtx ctx)
    {
        var kw = Advance(ctx);
        bool isConst = kw.Type == TokenType.Const;
        var nameTok = Expect(ctx, TokenType.Ident, "variable name");
        if (ReservedCheck(nameTok.Lexeme))
            throw new ParseException($"reserved keyword '{nameTok.Lexeme}' cannot be used as identifier", nameTok.Line, nameTok.Col);
        Expect(ctx, TokenType.Eq, "'='");
        var init = ParseExpr(ctx);
        Match(ctx, TokenType.Semicolon);
        return new LetStmt(nameTok.Lexeme, isConst, init, Pos(kw));
    }

    private static Stmt ParseIfStmt(ParseCtx ctx)
    {
        var kw = Advance(ctx);
        var cond = ParseExpr(ctx);
        var then = ParseBlock(ctx);
        Block? elseBlock = null;
        if (Match(ctx, TokenType.Else) is not null)
        {
            if (Check(ctx, TokenType.If))
            {
                var inner = ParseIfStmt(ctx);
                elseBlock = new Block([inner]);
            }
            else
            {
                elseBlock = ParseBlock(ctx);
            }
        }
        Match(ctx, TokenType.Semicolon);
        return new IfStmt(cond, then, elseBlock, Pos(kw));
    }

    private static Stmt ParseFor(ParseCtx ctx)
    {
        var kw = Advance(ctx);
        var varTok = Expect(ctx, TokenType.Ident, "loop variable");
        if (ReservedCheck(varTok.Lexeme))
            throw new ParseException($"reserved keyword '{varTok.Lexeme}' cannot be used as identifier", varTok.Line, varTok.Col);
        Expect(ctx, TokenType.In, "'in'");
        var iterable = ParseExpr(ctx);
        var body = ParseBlock(ctx);
        Match(ctx, TokenType.Semicolon);
        return new ForStmt(varTok.Lexeme, iterable, body, Pos(kw));
    }

    private static Stmt ParseWhile(ParseCtx ctx)
    {
        var kw = Advance(ctx);
        var cond = ParseExpr(ctx);
        var body = ParseBlock(ctx);
        Match(ctx, TokenType.Semicolon);
        return new WhileStmt(cond, body, Pos(kw));
    }

    private static Stmt ParseLoop(ParseCtx ctx)
    {
        var kw = Advance(ctx);
        var body = ParseBlock(ctx);
        Match(ctx, TokenType.Semicolon);
        return new LoopStmt(body, Pos(kw));
    }

    private static Stmt ParseFnDecl(ParseCtx ctx)
    {
        var kw = Advance(ctx);
        var nameTok = Expect(ctx, TokenType.Ident, "function name");
        if (ReservedCheck(nameTok.Lexeme))
            throw new ParseException($"reserved keyword '{nameTok.Lexeme}' cannot be used as function name", nameTok.Line, nameTok.Col);
        var paramList = ParseParamList(ctx, checkReserved: true);
        var body = ParseBlock(ctx);
        Match(ctx, TokenType.Semicolon);
        return new FnDeclStmt(nameTok.Lexeme, paramList, body, Pos(kw));
    }

    private static List<string> ParseParamList(ParseCtx ctx, bool checkReserved)
    {
        var paramList = new List<string>();
        if (Check(ctx, TokenType.Unit))
        {
            Advance(ctx);
        }
        else
        {
            Expect(ctx, TokenType.LParen, "'('");
            while (!Check(ctx, TokenType.RParen))
            {
                var pt = Expect(ctx, TokenType.Ident, "parameter name");
                if (checkReserved && ReservedCheck(pt.Lexeme))
                    throw new ParseException($"reserved keyword '{pt.Lexeme}' cannot be used as parameter name", pt.Line, pt.Col);
                paramList.Add(pt.Lexeme);
                if (Match(ctx, TokenType.Comma) is null) break;
            }
            Expect(ctx, TokenType.RParen, "')'");
        }
        return paramList;
    }

    private static Stmt ParseTry(ParseCtx ctx)
    {
        var kw = Advance(ctx);
        var body = ParseBlock(ctx);
        Expect(ctx, TokenType.Catch, "'catch'");
        Match(ctx, TokenType.LParen);
        var catchVarTok = Expect(ctx, TokenType.Ident, "catch variable");
        Match(ctx, TokenType.RParen);
        var catchBody = ParseBlock(ctx);
        Match(ctx, TokenType.Semicolon);
        return new TryStmt(body, catchVarTok.Lexeme, catchBody, Pos(kw));
    }

    private static Stmt ParseExprOrAssign(ParseCtx ctx)
    {
        var t = Peek(ctx);
        var expr = ParseExpr(ctx);

        if (Check(ctx, TokenType.Eq) || Check(ctx, TokenType.PlusEq))
        {
            var opTok = Advance(ctx);
            var op = opTok.Type == TokenType.Eq ? "=" : "+=";
            var value = ParseExpr(ctx);
            Match(ctx, TokenType.Semicolon);
            var target = ExprToTarget(expr);
            if (target is null)
            {
                throw new ParseException("invalid assignment target", expr.Pos.Line, expr.Pos.Col);
            }
            return new AssignStmt(target, op, value, Pos(t));
        }

        Match(ctx, TokenType.Semicolon);
        return new ExprStmt(expr, Pos(t));
    }

    private static AssignTarget? ExprToTarget(Expr expr) => expr switch
    {
        IdentExpr e => new AssignTarget.IdentTarget(e.Name),
        IndexExpr e => new AssignTarget.IndexTarget(e.Target, e.Index),
        FieldExpr e => new AssignTarget.FieldTarget(e.Target, e.Name),
        _ => null,
    };

    private static Block ParseBlock(ParseCtx ctx)
    {
        Expect(ctx, TokenType.LBrace, "'{'");
        var stmts = new List<Stmt>();
        while (!Check(ctx, TokenType.RBrace) && !Check(ctx, TokenType.Eof))
        {
            stmts.Add(ParseStmt(ctx));
        }
        Expect(ctx, TokenType.RBrace, "'}'");
        return new Block(stmts);
    }

    // ── expressions ────────────────────────────────────────────

    private static Expr ParseExpr(ParseCtx ctx)
    {
        if (++ctx.Depth > RhaiLimits.MaxParseDepth)
        {
            var t0 = Peek(ctx);
            throw new ParseException("exceeded maximum expression nesting depth", t0.Line, t0.Col);
        }
        try
        {
            return ParseIfExpr(ctx);
        }
        finally
        {
            ctx.Depth--;
        }
    }

    private static Expr ParseIfExpr(ParseCtx ctx)
    {
        if (!Check(ctx, TokenType.If)) return ParseOr(ctx);
        var kw = Advance(ctx);
        var cond = ParseOr(ctx);
        var then = ParseBlock(ctx);
        Expect(ctx, TokenType.Else, "'else'");
        Expr elseBranch;
        if (Check(ctx, TokenType.If))
        {
            elseBranch = ParseIfExpr(ctx);
        }
        else
        {
            elseBranch = new BlockExprNode(ParseBlock(ctx), Pos(kw));
        }
        return new IfExprNode(cond, new BlockExprNode(then, new NodePos(0, 0)), elseBranch, Pos(kw));
    }

    private static Expr ParseOr(ParseCtx ctx)
    {
        var left = ParseAnd(ctx);
        while (Match(ctx, TokenType.Or) is not null)
        {
            var op = Peek(ctx, -1);
            var right = ParseAnd(ctx);
            left = new BinaryExpr("||", left, right, Pos(op));
        }
        return left;
    }

    private static Expr ParseAnd(ParseCtx ctx)
    {
        var left = ParseEquality(ctx);
        while (Match(ctx, TokenType.And) is not null)
        {
            var op = Peek(ctx, -1);
            var right = ParseEquality(ctx);
            left = new BinaryExpr("&&", left, right, Pos(op));
        }
        return left;
    }

    private static Expr ParseEquality(ParseCtx ctx)
    {
        var left = ParseComparison(ctx);
        while (Check(ctx, TokenType.EqEq) || Check(ctx, TokenType.NotEq))
        {
            var op = Advance(ctx);
            var right = ParseComparison(ctx);
            left = new BinaryExpr(op.Lexeme, left, right, Pos(op));
        }
        return left;
    }

    private static Expr ParseComparison(ParseCtx ctx)
    {
        var left = ParseAdditive(ctx);
        while (Peek(ctx).Type is TokenType.Lt or TokenType.Gt or TokenType.LtEq or TokenType.GtEq)
        {
            var op = Advance(ctx);
            var right = ParseAdditive(ctx);
            left = new BinaryExpr(op.Lexeme, left, right, Pos(op));
        }
        return left;
    }

    private static Expr ParseAdditive(ParseCtx ctx)
    {
        var left = ParseMultiplicative(ctx);
        while (Peek(ctx).Type is TokenType.Plus or TokenType.Minus)
        {
            var op = Advance(ctx);
            var right = ParseMultiplicative(ctx);
            left = new BinaryExpr(op.Lexeme, left, right, Pos(op));
        }
        return left;
    }

    private static Expr ParseMultiplicative(ParseCtx ctx)
    {
        var left = ParseUnary(ctx);
        while (Peek(ctx).Type is TokenType.Star or TokenType.Slash or TokenType.Percent)
        {
            var op = Advance(ctx);
            var right = ParseUnary(ctx);
            left = new BinaryExpr(op.Lexeme, left, right, Pos(op));
        }
        return left;
    }

    private static Expr ParseUnary(ParseCtx ctx)
    {
        if (Check(ctx, TokenType.Not) || Check(ctx, TokenType.Minus))
        {
            var op = Advance(ctx);
            var operand = ParseUnary(ctx);
            return new UnaryExpr(op.Lexeme, operand, Pos(op));
        }
        return ParsePostfix(ctx);
    }

    private static Expr ParsePostfix(ParseCtx ctx)
    {
        var expr = ParsePrimary(ctx);
        for (; ; )
        {
            if (Check(ctx, TokenType.Dot))
            {
                Advance(ctx);
                var nameTok = Expect(ctx, TokenType.Ident, "field or method name");
                if (Check(ctx, TokenType.LParen) || Check(ctx, TokenType.Unit))
                {
                    if (Check(ctx, TokenType.Unit))
                    {
                        Advance(ctx);
                        expr = new MethodCallExpr(expr, nameTok.Lexeme, [], Pos(nameTok));
                    }
                    else
                    {
                        Advance(ctx);
                        var args = ParseArgList(ctx, TokenType.RParen, "')'");
                        expr = new MethodCallExpr(expr, nameTok.Lexeme, args, Pos(nameTok));
                    }
                }
                else
                {
                    expr = new FieldExpr(expr, nameTok.Lexeme, Pos(nameTok));
                }
            }
            else if (Check(ctx, TokenType.LBracket))
            {
                Advance(ctx);
                var index = ParseExpr(ctx);
                Expect(ctx, TokenType.RBracket, "']'");
                expr = new IndexExpr(expr, index, Pos(Peek(ctx)));
            }
            else if (Check(ctx, TokenType.LParen) || Check(ctx, TokenType.Unit))
            {
                if (Check(ctx, TokenType.Unit))
                {
                    Advance(ctx);
                    expr = new CallExpr(expr, [], Pos(Peek(ctx)));
                }
                else
                {
                    Advance(ctx);
                    var args = ParseArgList(ctx, TokenType.RParen, "')'");
                    expr = new CallExpr(expr, args, Pos(Peek(ctx)));
                }
            }
            else
            {
                break;
            }
        }
        return expr;
    }

    private static List<Expr> ParseArgList(ParseCtx ctx, TokenType endType, string endWhat)
    {
        var args = new List<Expr>();
        while (!Check(ctx, endType))
        {
            args.Add(ParseExpr(ctx));
            if (Match(ctx, TokenType.Comma) is null) break;
        }
        Expect(ctx, endType, endWhat);
        return args;
    }

    private static Expr ParsePrimary(ParseCtx ctx)
    {
        var t = Peek(ctx);

        if (t.Type == TokenType.Reserved)
        {
            throw new ParseException(
                "reserved keyword '" + t.Lexeme + "' cannot be used here. " +
                "Rhai reserves: shared, sync, async, await, spawn, go, thread, new, match, case, default, void, null, nil, exit, static, var. Rename the variable.",
                t.Line, t.Col);
        }

        switch (t.Type)
        {
            case TokenType.Unit:
                Advance(ctx);
                return new UnitLitExpr(Pos(t));
            case TokenType.Int:
                Advance(ctx);
                return new IntLitExpr(long.Parse(t.Lexeme, System.Globalization.CultureInfo.InvariantCulture), Pos(t));
            case TokenType.Float:
                Advance(ctx);
                return new FloatLitExpr(double.Parse(t.Lexeme, System.Globalization.CultureInfo.InvariantCulture), Pos(t));
            case TokenType.True:
                Advance(ctx);
                return new BoolLitExpr(true, Pos(t));
            case TokenType.False:
                Advance(ctx);
                return new BoolLitExpr(false, Pos(t));
            case TokenType.String:
                Advance(ctx);
                return new StringLitExpr(t.Lexeme, Pos(t));
            case TokenType.Char:
                Advance(ctx);
                return new CharLitExpr(t.Lexeme, Pos(t));
            case TokenType.InterpString:
                Advance(ctx);
                return BuildInterpString(t);
            case TokenType.Ident:
                Advance(ctx);
                return new IdentExpr(t.Lexeme, Pos(t));
            case TokenType.LParen:
            {
                Advance(ctx);
                var e = ParseExpr(ctx);
                Expect(ctx, TokenType.RParen, "')'");
                return e;
            }
            case TokenType.LBracket:
            {
                Advance(ctx);
                var elements = new List<Expr>();
                while (!Check(ctx, TokenType.RBracket))
                {
                    elements.Add(ParseExpr(ctx));
                    if (Match(ctx, TokenType.Comma) is null) break;
                }
                Expect(ctx, TokenType.RBracket, "']'");
                return new ArrayLitExpr(elements, Pos(t));
            }
            case TokenType.HashBrace:
            {
                Advance(ctx);
                var entries = new List<MapEntry>();
                while (!Check(ctx, TokenType.RBrace))
                {
                    string key;
                    if (Check(ctx, TokenType.String) || Check(ctx, TokenType.Ident))
                    {
                        key = Advance(ctx).Lexeme;
                    }
                    else
                    {
                        var tt = Peek(ctx);
                        throw new ParseException($"expected map key but got '{tt.Lexeme}'", tt.Line, tt.Col);
                    }
                    Expect(ctx, TokenType.Colon, "':'");
                    var value = ParseExpr(ctx);
                    entries.Add(new MapEntry(key, value));
                    if (Match(ctx, TokenType.Comma) is null) break;
                }
                Expect(ctx, TokenType.RBrace, "'}'");
                return new MapLitExpr(entries, Pos(t));
            }
            case TokenType.Fn:
            {
                Advance(ctx);
                var nameTok = Match(ctx, TokenType.Ident);
                var paramList = ParseParamList(ctx, checkReserved: false);
                var body = ParseBlock(ctx);
                return new FnExprNode(nameTok?.Lexeme, paramList, body, Pos(t));
            }
            case TokenType.If:
                return ParseIfExpr(ctx);
            default:
                throw new ParseException($"unexpected token '{TokText(t)}'", t.Line, t.Col);
        }
    }

    // ── backtick template strings ──────────────────────────────

    private static Expr BuildInterpString(Token t)
    {
        string raw = t.Lexeme;
        var parts = new List<object>();
        var literal = new StringBuilder();
        int i = 0;
        int n = raw.Length;
        while (i < n)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < n)
            {
                literal.Append(UnescapeChar(raw[i + 1], raw, i, out int consumed));
                i += consumed;
                continue;
            }
            if (c == '$' && i + 1 < n && raw[i + 1] == '{')
            {
                // find matching close brace (string-aware)
                int exprStart = i + 2;
                int depth = 1;
                int j = exprStart;
                for (; j < n && depth > 0; j++)
                {
                    char d = raw[j];
                    if (d == '"' || d == '\'')
                    {
                        j++;
                        while (j < n && raw[j] != d)
                        {
                            if (raw[j] == '\\' && j + 1 < n) j++;
                            j++;
                        }
                    }
                    else if (d == '`')
                    {
                        j++;
                        while (j < n && raw[j] != '`')
                        {
                            if (raw[j] == '\\' && j + 1 < n) j++;
                            j++;
                        }
                    }
                    else if (d == '{') depth++;
                    else if (d == '}') depth--;
                }
                if (depth != 0)
                    throw new ParseException("unterminated ${...} in template string", t.Line, t.Col);
                int exprEnd = j - 1; // index of the closing brace
                if (literal.Length > 0)
                {
                    parts.Add(literal.ToString());
                    literal.Clear();
                }
                string fragment = raw.Substring(exprStart, exprEnd - exprStart).Trim();
                if (fragment.Length == 0)
                    throw new ParseException("empty ${} interpolation in template string", t.Line, t.Col);
                parts.Add(ParseInterpFragment(fragment, t));
                i = j;
                continue;
            }
            literal.Append(c);
            i++;
        }
        if (literal.Length > 0) parts.Add(literal.ToString());
        return new InterpStrLit(parts, Pos(t));
    }

    private static Expr ParseInterpFragment(string fragment, Token t)
    {
        Program prog;
        try
        {
            prog = Parse(fragment);
        }
        catch (ParseException)
        {
            throw;
        }
        catch (LexException e)
        {
            throw new ParseException($"invalid interpolation expression: {e.Message}", t.Line, t.Col);
        }
        if (prog.Stmts.Count != 1 || prog.Stmts[0] is not ExprStmt es)
            throw new ParseException($"invalid interpolation expression: '${{{fragment}}}'", t.Line, t.Col);
        return es.Expr;
    }

    private static string UnescapeChar(char esc, string raw, int backslashIdx, out int consumed)
    {
        consumed = 2;
        switch (esc)
        {
            case 'n': return "\n";
            case 't': return "\t";
            case 'r': return "\r";
            case '\\': return "\\";
            case '"': return "\"";
            case '\'': return "'";
            case '0': return "\0";
            case '`': return "`";
            case '$': return "$";
            case '{': return "{";
            case '}': return "}";
            case 'u':
            {
                // \uXXXX (up to 4 hex chars available in raw)
                int start = backslashIdx + 2;
                int avail = Math.Min(4, raw.Length - start);
                string hex = avail > 0 ? raw.Substring(start, avail) : "";
                consumed = 2 + hex.Length;
                int code = 0;
                int.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out code);
                return ((char)code).ToString();
            }
            default: return esc.ToString();
        }
    }
}
