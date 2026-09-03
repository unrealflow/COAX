// lexer.cs — Tokenizer for the ChatACP Rhai subset.
// Port of src/acp-module/workers/rhai/lexer.ts.
// Deviation (documented): backtick template strings are tokenized as
// InterpString with RAW inner content (escapes + ${expr} interpolation are
// resolved by the parser, which recursively parses the embedded expressions).

namespace ChatACP.WorkerServer.Core.Workflow.Rhai;

public sealed class LexException(string msg, int line, int col)
    : Exception($"{msg} at line {line} col {col}")
{
    public int Line { get; } = line;
    public int Col { get; } = col;
}

public static class Lexer
{
    public static List<Token> Lex(string src)
    {
        var tokens = new List<Token>();
        int pos = 0, line = 1, col = 1;
        int len = src.Length;

        char Peek(int off = 0) => pos + off < len ? src[pos + off] : '\0';
        bool AtEnd(int off = 0) => pos + off >= len;

        char Advance()
        {
            char c = src[pos++];
            if (c == '\n') { line++; col = 1; } else { col++; }
            return c;
        }

        void AddTok(TokenType type, string lexeme, int startLine, int startCol) =>
            tokens.Add(new Token(type, lexeme, startLine, startCol));

        static bool IsDigit(char c) => c is >= '0' and <= '9';
        static bool IsIdentStart(char c) => char.IsAsciiLetter(c) || c == '_';
        static bool IsIdentPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

        while (pos < len)
        {
            char c = Peek();

            if (c is ' ' or '\t' or '\r' or '\n') { Advance(); continue; }

            if (c == '/' && Peek(1) == '/')
            {
                while (!AtEnd() && Peek() != '\n') Advance();
                continue;
            }

            if (c == '/' && Peek(1) == '*')
            {
                Advance(); Advance();
                while (!AtEnd() && !(Peek() == '*' && Peek(1) == '/')) Advance();
                if (!AtEnd()) { Advance(); Advance(); }
                continue;
            }

            int startLine = line, startCol = col;

            if (c == '(' && Peek(1) == ')')
            {
                Advance(); Advance();
                AddTok(TokenType.Unit, "()", startLine, startCol);
                continue;
            }

            if (IsDigit(c))
            {
                string num = "";
                while (!AtEnd() && IsDigit(Peek())) num += Advance();
                if (Peek() == '.' && IsDigit(Peek(1)))
                {
                    num += Advance();
                    while (!AtEnd() && IsDigit(Peek())) num += Advance();
                    AddTok(TokenType.Float, num, startLine, startCol);
                }
                else
                {
                    AddTok(TokenType.Int, num, startLine, startCol);
                }
                continue;
            }

            if (c == '`')
            {
                Advance();
                var raw = new System.Text.StringBuilder();
                while (!AtEnd() && Peek() != '`')
                {
                    if (Peek() == '\\')
                    {
                        // keep the escape sequence raw — parser unescapes after
                        // ${...} segmentation so escaped \${ stays literal.
                        raw.Append(Advance());
                        if (!AtEnd()) raw.Append(Advance());
                    }
                    else
                    {
                        raw.Append(Advance());
                    }
                }
                if (AtEnd()) throw new LexException("unterminated string", startLine, startCol);
                Advance();
                AddTok(TokenType.InterpString, raw.ToString(), startLine, startCol);
                continue;
            }

            if (c == '"' || c == '\'')
            {
                char quote = c;
                Advance();
                string str = "";
                while (!AtEnd() && Peek() != quote)
                {
                    if (Peek() == '\\')
                    {
                        Advance();
                        char esc = Peek();
                        switch (esc)
                        {
                            case 'n': str += '\n'; break;
                            case 't': str += '\t'; break;
                            case 'r': str += '\r'; break;
                            case '\\': str += '\\'; break;
                            case '"': str += '"'; break;
                            case '\'': str += '\''; break;
                            case '0': str += '\0'; break;
                            case 'u':
                                {
                                    Advance();
                                    string hex = "";
                                    for (int i = 0; i < 4 && !AtEnd(); i++) hex += Advance();
                                    int code = 0;
                                    int.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
                                        System.Globalization.CultureInfo.InvariantCulture, out code);
                                    str += (char)code;
                                    continue; // skip trailing Advance(): hex loop already consumed it
                                }
                            default:
                                str += esc;
                                break;
                        }
                        Advance();
                    }
                    else
                    {
                        str += Advance();
                    }
                }
                if (AtEnd()) throw new LexException("unterminated string", startLine, startCol);
                Advance();
                if (quote == '\'')
                {
                    if (str.Length != 1)
                        throw new LexException($"character literal must be exactly 1 character (got {str.Length})", startLine, startCol);
                    AddTok(TokenType.Char, str, startLine, startCol);
                }
                else
                {
                    AddTok(TokenType.String, str, startLine, startCol);
                }
                continue;
            }

            if (IsIdentStart(c))
            {
                string ident = "";
                while (!AtEnd() && IsIdentPart(Peek())) ident += Advance();
                var kw = RhaiTokens.KeywordTokenType(ident);
                AddTok(kw ?? TokenType.Ident, ident, startLine, startCol);
                continue;
            }

            string two = new string(new[] { c, Peek(1) });
            switch (two)
            {
                case "+=": Advance(); Advance(); AddTok(TokenType.PlusEq, "+=", startLine, startCol); continue;
                case "==": Advance(); Advance(); AddTok(TokenType.EqEq, "==", startLine, startCol); continue;
                case "!=": Advance(); Advance(); AddTok(TokenType.NotEq, "!=", startLine, startCol); continue;
                case "<=": Advance(); Advance(); AddTok(TokenType.LtEq, "<=", startLine, startCol); continue;
                case ">=": Advance(); Advance(); AddTok(TokenType.GtEq, ">=", startLine, startCol); continue;
                case "&&": Advance(); Advance(); AddTok(TokenType.And, "&&", startLine, startCol); continue;
                case "||": Advance(); Advance(); AddTok(TokenType.Or, "||", startLine, startCol); continue;
            }

            TokenType? single = c switch
            {
                '+' => TokenType.Plus, '-' => TokenType.Minus, '*' => TokenType.Star,
                '/' => TokenType.Slash, '%' => TokenType.Percent,
                '=' => TokenType.Eq, '<' => TokenType.Lt, '>' => TokenType.Gt, '!' => TokenType.Not,
                '(' => TokenType.LParen, ')' => TokenType.RParen, '{' => TokenType.LBrace, '}' => TokenType.RBrace,
                '[' => TokenType.LBracket, ']' => TokenType.RBracket, ',' => TokenType.Comma, ';' => TokenType.Semicolon,
                ':' => TokenType.Colon, '.' => TokenType.Dot, '?' => TokenType.Question,
                _ => null,
            };
            if (single is not null)
            {
                Advance();
                AddTok(single.Value, c.ToString(), startLine, startCol);
                continue;
            }

            if (c == '#' && Peek(1) == '{')
            {
                Advance(); Advance();
                AddTok(TokenType.HashBrace, "#{", startLine, startCol);
                continue;
            }

            throw new LexException($"unexpected character '{c}'", startLine, startCol);
        }

        tokens.Add(new Token(TokenType.Eof, "", line, col));
        return tokens;
    }
}
