using System.Globalization;
using System.Text;

namespace Server.Templates.Jinja;

// Tokenizer + parser for the Jinja subset. The chunk lexer splits the template into text /
// output / statement chunks applying trim_blocks + lstrip_blocks + {%- -%} whitespace control
// (the server's environment settings); ExprParser is a precedence-climbing parser over the
// expression grammar.
internal enum TokKind { Ident, Number, Str, Op, End }

internal readonly struct Tok(TokKind kind, string text, object? value = null)
{
    public TokKind Kind { get; } = kind;
    public string Text { get; } = text;
    public object? Value { get; } = value;
}

internal static class ExprLexer
{
    private static readonly string[] TwoChar = ["==", "!=", "<=", ">=", "//"];

    public static List<Tok> Tokenize(string s)
    {
        var toks = new List<Tok>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (char.IsDigit(c) || (c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                toks.Add(ReadNumber(s, ref i));
                continue;
            }
            if (c is '\'' or '"') { toks.Add(ReadString(s, ref i)); continue; }
            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                toks.Add(new Tok(TokKind.Ident, s[start..i]));
                continue;
            }
            var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (Array.IndexOf(TwoChar, two) >= 0) { toks.Add(new Tok(TokKind.Op, two)); i += 2; continue; }
            if ("+-*/%~()[]{},:.|<>=!".IndexOf(c) >= 0) { toks.Add(new Tok(TokKind.Op, c.ToString())); i++; continue; }
            throw new JinTemplateException($"unexpected character '{c}' in expression");
        }
        toks.Add(new Tok(TokKind.End, ""));
        return toks;
    }

    private static Tok ReadNumber(string s, ref int i)
    {
        var start = i;
        var isFloat = false;
        while (i < s.Length && char.IsDigit(s[i])) i++;
        if (i < s.Length && s[i] == '.') { isFloat = true; i++; while (i < s.Length && char.IsDigit(s[i])) i++; }
        if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
        {
            isFloat = true; i++;
            if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
            while (i < s.Length && char.IsDigit(s[i])) i++;
        }
        var text = s[start..i];
        return isFloat
            ? new Tok(TokKind.Number, text, double.Parse(text, CultureInfo.InvariantCulture))
            : new Tok(TokKind.Number, text, long.Parse(text, CultureInfo.InvariantCulture));
    }

    private static Tok ReadString(string s, ref int i)
    {
        var quote = s[i++];
        var sb = new StringBuilder();
        while (i < s.Length && s[i] != quote)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                i++;
                sb.Append(s[i] switch
                {
                    'n' => '\n', 't' => '\t', 'r' => '\r', 'b' => '\b', 'f' => '\f', 'v' => '\v',
                    '0' => '\0', 'a' => '\a', '\\' => '\\', '\'' => '\'', '"' => '"',
                    _ => "\\" + s[i],
                });
                i++;
            }
            else sb.Append(s[i++]);
        }
        i++; // closing quote
        return new Tok(TokKind.Str, sb.ToString(), sb.ToString());
    }
}

internal sealed class ExprParser(List<Tok> tokens)
{
    public List<Tok> Tokens { get; } = tokens;
    public int Pos { get; set; }

    public ExprParser(string source) : this(ExprLexer.Tokenize(source)) { }

    private Tok Peek => Pos < Tokens.Count ? Tokens[Pos] : new Tok(TokKind.End, "");
    private Tok PeekAt(int n) => Pos + n < Tokens.Count ? Tokens[Pos + n] : new Tok(TokKind.End, "");
    private bool AtEnd => Peek.Kind == TokKind.End;
    private Tok Next() => Tokens[Pos++];
    private bool IsOp(string o) => Peek.Kind == TokKind.Op && Peek.Text == o;
    private bool IsKw(string k) => Peek.Kind == TokKind.Ident && Peek.Text == k;
    private bool IsKwAt(int n, string k) => PeekAt(n).Kind == TokKind.Ident && PeekAt(n).Text == k;
    private bool MatchOp(string o) { if (IsOp(o)) { Pos++; return true; } return false; }
    private bool MatchKw(string k) { if (IsKw(k)) { Pos++; return true; } return false; }

    public void ExpectOp(string o) { if (!MatchOp(o)) throw new JinTemplateException($"expected '{o}'"); }
    public void ExpectKeyword(string k) { if (!MatchKw(k)) throw new JinTemplateException($"expected '{k}'"); }
    public void ConsumeKeyword(string k) => ExpectKeyword(k);
    public string ReadIdent() { if (Peek.Kind != TokKind.Ident) throw new JinTemplateException("expected a name"); return Next().Text; }
    public bool IsOpPeek(string o) => IsOp(o);

    public int FindOp(string o)
    {
        for (var j = Pos; j < Tokens.Count; j++)
            if (Tokens[j].Kind == TokKind.Op && Tokens[j].Text == o) return j;
        return -1;
    }

    public Expr ParseExpression() => ParseCond();

    private Expr ParseCond()
    {
        var expr = ParseOr();
        if (MatchKw("if"))
        {
            var cond = ParseOr();
            Expr? elseExpr = MatchKw("else") ? ParseCond() : null;
            return new CondExpr(cond, expr, elseExpr);
        }
        return expr;
    }

    private Expr ParseOr()
    {
        var left = ParseAnd();
        while (MatchKw("or")) left = new BinaryExpr("or", left, ParseAnd());
        return left;
    }

    private Expr ParseAnd()
    {
        var left = ParseNot();
        while (MatchKw("and")) left = new BinaryExpr("and", left, ParseNot());
        return left;
    }

    private Expr ParseNot()
    {
        if (MatchKw("not")) return new UnaryExpr("not", ParseNot());
        return ParseCompare();
    }

    private Expr ParseCompare()
    {
        var left = ParseConcat();
        while (true)
        {
            string? op = null;
            foreach (var candidate in new[] { "==", "!=", "<=", ">=", "<", ">" })
                if (MatchOp(candidate)) { op = candidate; break; }
            if (op is not null) { left = new BinaryExpr(op, left, ParseConcat()); continue; }
            if (MatchKw("in")) { left = new BinaryExpr("in", left, ParseConcat()); continue; }
            if (IsKw("not") && IsKwAt(1, "in")) { Pos += 2; left = new UnaryExpr("not", new BinaryExpr("in", left, ParseConcat())); continue; }
            if (MatchKw("is"))
            {
                var negated = MatchKw("not");
                var name = ReadIdent();
                var args = ParseOptionalParenArgs();
                left = new TestExpr(left, name, args, negated);
                continue;
            }
            break;
        }
        return left;
    }

    private Expr ParseConcat()
    {
        var left = ParseAdd();
        while (MatchOp("~")) left = new BinaryExpr("~", left, ParseAdd());
        return left;
    }

    private Expr ParseAdd()
    {
        var left = ParseMul();
        while (true)
        {
            if (MatchOp("+")) left = new BinaryExpr("+", left, ParseMul());
            else if (MatchOp("-")) left = new BinaryExpr("-", left, ParseMul());
            else break;
        }
        return left;
    }

    private Expr ParseMul()
    {
        var left = ParseUnary();
        while (true)
        {
            string? op = null;
            foreach (var candidate in new[] { "//", "*", "/", "%" })
                if (MatchOp(candidate)) { op = candidate; break; }
            if (op is null) break;
            left = new BinaryExpr(op, left, ParseUnary());
        }
        return left;
    }

    private Expr ParseUnary()
    {
        if (MatchOp("-")) return new UnaryExpr("-", ParseUnary());
        if (MatchOp("+")) return ParseUnary();
        return ParsePostfix();
    }

    private Expr ParsePostfix()
    {
        var expr = ParsePrimary();
        while (true)
        {
            if (MatchOp(".")) { expr = new GetAttrExpr(expr, ReadIdent()); continue; }
            if (IsOp("[")) { Pos++; expr = ParseSubscript(expr); continue; }
            if (IsOp("(")) { Pos++; var (args, kw) = ParseCallArgs(); expr = new CallExpr(expr, args, kw); continue; }
            if (MatchOp("|")) { var name = ReadIdent(); var args = ParseOptionalParenArgs(); expr = new FilterExpr(expr, name, args); continue; }
            break;
        }
        return expr;
    }

    private Expr ParseSubscript(Expr target)
    {
        Expr? start = null, stop = null, step = null;
        var slice = false;
        if (!IsOp("]") && !IsOp(":")) start = ParseExpression();
        if (MatchOp(":"))
        {
            slice = true;
            if (!IsOp("]") && !IsOp(":")) stop = ParseExpression();
            if (MatchOp(":")) { if (!IsOp("]")) step = ParseExpression(); }
        }
        ExpectOp("]");
        if (slice) return new SliceExpr(target, start, stop, step);
        return new GetItemExpr(target, start ?? throw new JinTemplateException("empty subscript"));
    }

    private Expr ParsePrimary()
    {
        var tok = Peek;
        switch (tok.Kind)
        {
            case TokKind.Number: Next(); return new LiteralExpr(tok.Value);
            case TokKind.Str: Next(); return new LiteralExpr(tok.Value);
            case TokKind.Ident:
                Next();
                return tok.Text switch
                {
                    "true" or "True" => new LiteralExpr(true),
                    "false" or "False" => new LiteralExpr(false),
                    "none" or "None" => new LiteralExpr(null),
                    _ => new NameExpr(tok.Text),
                };
            case TokKind.Op when tok.Text == "(":
                Next();
                if (MatchOp(")")) return new TupleExpr([]);
                var first = ParseExpression();
                if (IsOp(","))
                {
                    var items = new List<Expr> { first };
                    while (MatchOp(",")) { if (IsOp(")")) break; items.Add(ParseExpression()); }
                    ExpectOp(")");
                    return new TupleExpr(items);
                }
                ExpectOp(")");
                return first;
            case TokKind.Op when tok.Text == "[":
                Next();
                var list = new List<Expr>();
                if (!IsOp("]"))
                {
                    list.Add(ParseExpression());
                    while (MatchOp(",")) { if (IsOp("]")) break; list.Add(ParseExpression()); }
                }
                ExpectOp("]");
                return new ListExpr(list);
            case TokKind.Op when tok.Text == "{":
                Next();
                var entries = new List<(Expr, Expr)>();
                if (!IsOp("}"))
                {
                    entries.Add(ParseDictEntry());
                    while (MatchOp(",")) { if (IsOp("}")) break; entries.Add(ParseDictEntry()); }
                }
                ExpectOp("}");
                return new DictExpr(entries);
            default:
                throw new JinTemplateException($"unexpected token '{tok.Text}' in expression");
        }
    }

    private (Expr, Expr) ParseDictEntry()
    {
        var key = ParseExpression();
        ExpectOp(":");
        return (key, ParseExpression());
    }

    private (List<Expr>, List<(string, Expr)>) ParseCallArgs()
    {
        var args = new List<Expr>();
        var kw = new List<(string, Expr)>();
        if (!IsOp(")"))
        {
            while (true)
            {
                if (Peek.Kind == TokKind.Ident && PeekAt(1).Kind == TokKind.Op && PeekAt(1).Text == "=")
                {
                    var name = ReadIdent();
                    ExpectOp("=");
                    kw.Add((name, ParseExpression()));
                }
                else args.Add(ParseExpression());
                if (!MatchOp(",")) break;
                if (IsOp(")")) break;
            }
        }
        ExpectOp(")");
        return (args, kw);
    }

    public List<Expr> ParseOptionalParenArgs()
    {
        var args = new List<Expr>();
        if (!MatchOp("(")) return args;
        if (!IsOp(")"))
        {
            args.Add(ParseExpression());
            while (MatchOp(",")) { if (IsOp(")")) break; args.Add(ParseExpression()); }
        }
        ExpectOp(")");
        return args;
    }

    public List<string> ParseTargets()
    {
        var names = new List<string> { ReadIdent() };
        while (MatchOp(",")) names.Add(ReadIdent());
        return names;
    }
}

internal enum ChunkKind { Text, Output, Block, Raw }

internal readonly struct Chunk(ChunkKind kind, string text)
{
    public ChunkKind Kind { get; } = kind;
    public string Text { get; } = text;
}

internal sealed class ChunkParser(string source)
{
    // The server renders with trim_blocks=True and lstrip_blocks=True (server/template.py).
    private const bool TrimBlocks = true;
    private const bool LstripBlocks = true;

    private readonly List<Chunk> _chunks = LexChunks(source);
    private int _pos;

    public List<Node> Parse()
    {
        var body = ParseBody(new HashSet<string>());
        if (_pos < _chunks.Count) throw new JinTemplateException($"unexpected '{{% {_chunks[_pos].Text} %}}");
        return body;
    }

    private List<Node> ParseBody(HashSet<string> stop)
    {
        var nodes = new List<Node>();
        while (_pos < _chunks.Count)
        {
            var chunk = _chunks[_pos];
            if (chunk.Kind == ChunkKind.Block)
            {
                var keyword = FirstKeyword(chunk.Text);
                if (stop.Contains(keyword)) break;
                _pos++;
                var parsed = ParseStatement(keyword, chunk.Text);
                if (parsed is not null) nodes.Add(parsed);
                continue;
            }
            _pos++;
            switch (chunk.Kind)
            {
                case ChunkKind.Text: nodes.Add(new TextNode(chunk.Text)); break;
                case ChunkKind.Raw: nodes.Add(new RawNode(chunk.Text)); break;
                case ChunkKind.Output: nodes.Add(new OutputNode(new ExprParser(chunk.Text).ParseExpression())); break;
            }
        }
        return nodes;
    }

    private Node? ParseStatement(string keyword, string content) => keyword switch
    {
        "if" => ParseIf(content),
        "for" => ParseFor(content),
        "set" => ParseSet(content),
        "macro" => ParseMacro(content),
        "filter" => ParseFilter(content),
        _ => throw new JinTemplateException($"unsupported statement '{{% {content} %}}'"),
    };

    private IfNode ParseIf(string content)
    {
        var branches = new List<(Expr, List<Node>)>();
        var parser = new ExprParser(content);
        parser.ConsumeKeyword("if");
        var cond = parser.ParseExpression();
        branches.Add((cond, ParseBody(new HashSet<string> { "elif", "else", "endif" })));
        List<Node>? elseBody = null;
        while (true)
        {
            var kw = PeekKeyword();
            if (kw == "elif")
            {
                var text = _chunks[_pos++].Text;
                var p = new ExprParser(text);
                p.ConsumeKeyword("elif");
                branches.Add((p.ParseExpression(), ParseBody(new HashSet<string> { "elif", "else", "endif" })));
            }
            else if (kw == "else")
            {
                _pos++;
                elseBody = ParseBody(new HashSet<string> { "endif" });
            }
            else if (kw == "endif") { _pos++; break; }
            else throw new JinTemplateException("unterminated 'if'");
        }
        return new IfNode(branches, elseBody);
    }

    private ForNode ParseFor(string content)
    {
        var parser = new ExprParser(content);
        parser.ConsumeKeyword("for");
        var targets = parser.ParseTargets();
        parser.ExpectKeyword("in");
        var iterable = parser.ParseExpression();
        var body = ParseBody(new HashSet<string> { "else", "endfor" });
        List<Node>? elseBody = null;
        var kw = PeekKeyword();
        if (kw == "else") { _pos++; elseBody = ParseBody(new HashSet<string> { "endfor" }); kw = PeekKeyword(); }
        if (kw != "endfor") throw new JinTemplateException("unterminated 'for'");
        _pos++;
        return new ForNode(targets, iterable, body, elseBody);
    }

    private SetNode ParseSet(string content)
    {
        var parser = new ExprParser(content);
        parser.ConsumeKeyword("set");
        var eq = parser.FindOp("=");
        if (eq < 0) throw new JinTemplateException("malformed 'set'");
        var left = parser.Tokens.Skip(parser.Pos).Take(eq - parser.Pos).ToList();
        var right = parser.Tokens.Skip(eq + 1).ToList();
        var value = new ExprParser(right).ParseExpression();
        return BuildSetTarget(left, value);
    }

    private static SetNode BuildSetTarget(List<Tok> left, Expr value)
    {
        var names = left.Where(t => t.Kind == TokKind.Ident).Select(t => t.Text).ToList();
        var hasDot = left.Any(t => t.Kind == TokKind.Op && t.Text == ".");
        var hasComma = left.Any(t => t.Kind == TokKind.Op && t.Text == ",");
        if (hasDot && names.Count == 2) return new SetNode(names[0], names[1], null, value);
        if (hasComma) return new SetNode(null, null, names, value);
        if (names.Count == 1) return new SetNode(names[0], null, null, value);
        throw new JinTemplateException("malformed 'set' target");
    }

    private MacroNode ParseMacro(string content)
    {
        var parser = new ExprParser(content);
        parser.ConsumeKeyword("macro");
        var name = parser.ReadIdent();
        parser.ExpectOp("(");
        var parameters = new List<(string, Expr?)>();
        if (!parser.IsOpPeek(")"))
        {
            while (true)
            {
                var pname = parser.ReadIdent();
                Expr? def = null;
                if (parser.IsOpPeek("=")) { parser.Pos++; def = parser.ParseExpression(); }
                parameters.Add((pname, def));
                if (!parser.IsOpPeek(",")) break;
                parser.Pos++;
                if (parser.IsOpPeek(")")) break;
            }
        }
        parser.ExpectOp(")");
        var body = ParseBody(new HashSet<string> { "endmacro" });
        if (PeekKeyword() != "endmacro") throw new JinTemplateException("unterminated 'macro'");
        _pos++;
        return new MacroNode(name, parameters, body);
    }

    private FilterNode ParseFilter(string content)
    {
        var parser = new ExprParser(content);
        parser.ConsumeKeyword("filter");
        var name = parser.ReadIdent();
        var args = parser.ParseOptionalParenArgs();
        var body = ParseBody(new HashSet<string> { "endfilter" });
        if (PeekKeyword() != "endfilter") throw new JinTemplateException("unterminated 'filter'");
        _pos++;
        return new FilterNode(name, args, body);
    }

    private string PeekKeyword() =>
        _pos < _chunks.Count && _chunks[_pos].Kind == ChunkKind.Block ? FirstKeyword(_chunks[_pos].Text) : "";

    private static string FirstKeyword(string content)
    {
        var i = 0;
        while (i < content.Length && !char.IsWhiteSpace(content[i])) i++;
        return content[..i];
    }

    // ---- chunk lexer with whitespace control ----

    private static List<Chunk> LexChunks(string src)
    {
        var chunks = new List<Chunk>();
        var i = 0;
        var stripLeading = false;
        var skipNewline = false;
        while (true)
        {
            var tag = FindTagStart(src, i);
            var text = src[i..tag];
            if (stripLeading) { text = TrimStartAll(text); stripLeading = false; }
            else if (skipNewline) { text = SkipOneNewline(text); skipNewline = false; }

            var isBlock = false;
            if (tag < src.Length)
            {
                var open = src.Substring(tag, 2);
                isBlock = open is "{%" or "{#";
                if (src[tag + 2] == '-') text = TrimEndAll(text);
                else if (LstripBlocks && isBlock) text = LstripLine(text);
            }
            if (text.Length > 0) chunks.Add(new Chunk(ChunkKind.Text, text));
            if (tag >= src.Length) break;

            var openTag = src.Substring(tag, 2);
            var close = openTag switch { "{{" => "}}", "{%" => "%}", _ => "#}" };
            var contentStart = tag + 2;
            if (src[contentStart] == '-') contentStart++;
            var contentEnd = FindClose(src, contentStart, close);
            var rstrip = src[contentEnd - 1] == '-';
            var content = src[contentStart..contentEnd].Trim();
            var after = contentEnd + 2;

            if (rstrip) stripLeading = true;
            else if (TrimBlocks && isBlock) skipNewline = true;

            if (openTag == "{{") chunks.Add(new Chunk(ChunkKind.Output, content));
            else if (openTag == "{#") { /* comment */ }
            else if (content == "raw" || content.StartsWith("raw "))
            {
                var (literal, next) = ReadRaw(src, after);
                chunks.Add(new Chunk(ChunkKind.Raw, literal));
                i = next;
                continue;
            }
            else chunks.Add(new Chunk(ChunkKind.Block, content));
            i = after;
        }
        return chunks;
    }

    private static (string, int) ReadRaw(string src, int from)
    {
        var j = from;
        while (j < src.Length)
        {
            var k = src.IndexOf("{%", j, StringComparison.Ordinal);
            if (k < 0) break;
            var cs = k + 2;
            if (cs < src.Length && src[cs] == '-') cs++;
            var ce = FindClose(src, cs, "%}");
            if (src[cs..ce].Trim() == "endraw") return (src[from..k], ce + 2);
            j = ce + 2;
        }
        throw new JinTemplateException("unterminated 'raw'");
    }

    private static int FindTagStart(string src, int from)
    {
        var best = src.Length;
        foreach (var marker in new[] { "{{", "{%", "{#" })
        {
            var idx = src.IndexOf(marker, from, StringComparison.Ordinal);
            if (idx >= 0 && idx < best) best = idx;
        }
        return best;
    }

    private static int FindClose(string src, int from, string close)
    {
        var i = from;
        while (i < src.Length)
        {
            var c = src[i];
            if (c is '\'' or '"')
            {
                var quote = c; i++;
                while (i < src.Length && src[i] != quote)
                {
                    if (src[i] == '\\') i++;
                    i++;
                }
                i++;
                continue;
            }
            if (i + 1 < src.Length && src[i] == close[0] && src[i + 1] == close[1]) return i;
            i++;
        }
        throw new JinTemplateException($"unterminated block (missing '{close}')");
    }

    private static string TrimStartAll(string s) => s.TrimStart(' ', '\t', '\r', '\n');
    private static string TrimEndAll(string s) => s.TrimEnd(' ', '\t', '\r', '\n');

    private static string SkipOneNewline(string s)
    {
        if (s.StartsWith("\r\n", StringComparison.Ordinal)) return s[2..];
        if (s.StartsWith('\n')) return s[1..];
        return s;
    }

    private static string LstripLine(string s)
    {
        var nl = s.LastIndexOf('\n');
        var tail = nl < 0 ? s : s[(nl + 1)..];
        foreach (var c in tail) if (c != ' ' && c != '\t') return s;
        return nl < 0 ? "" : s[..(nl + 1)];
    }
}
