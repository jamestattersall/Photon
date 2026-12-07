using System.Globalization;

namespace Quark;

public sealed class QuarkParseException(int procedureId, int line, string message)
    : Exception($"Quark procedure {procedureId} line {line}: {message}")
{
    public int ProcedureId { get; } = procedureId;
    public int Line { get; } = line;
}

/// <summary>
/// Recursive-descent parser for Quark. Keywords are case-insensitive and statements have no separators.
/// Statements the interpreter doesn't support yet (type, report, select ...) are parsed as
/// <see cref="UnsupportedStmt"/>: the rest of their line is skipped (continuing onto the next
/// line after a trailing comma).
/// </summary>
public sealed class Parser
{
    private readonly int _procedureId;
    private readonly List<Token> _t;
    private readonly List<string> _warnings = [];
    private readonly Dictionary<string, LocalProcedure> _locals = [];
    private readonly HashSet<string> _definedNames = [];
    private int _p;

    private Parser(int procedureId, string source)
    {
        _procedureId = procedureId;
        _t = Lexer.Tokenize(source);
        // names of local procedures and functions, so calls before their definitions are recognised
        for (int i = 0; i < _t.Count - 1; i++)
            if ((_t[i].Is("procedure") || _t[i].Is("function")) && _t[i + 1].Kind == TokenKind.Word)
                _definedNames.Add(_t[i + 1].Text);
    }

    public static Procedure Parse(int procedureId, string source)
    {
        var parser = new Parser(procedureId, source);
        var body = new List<Stmt>();
        while (parser.Peek.Kind != TokenKind.End)
        {
            if (parser.Peek.Is("end") || parser.Peek.Is("}"))
            {
                parser.Warn($"unmatched {parser.Peek}");
                parser._p++;
                continue;
            }
            if (parser.TryStatement() is Stmt s) body.Add(s);
        }
        return new Procedure(procedureId, new BlockStmt(body, 1), parser._warnings) { Locals = parser._locals };
    }

    // ---- token helpers ------------------------------------------------------------

    private Token Peek => _t[_p];
    private Token PeekAt(int k) => _t[Math.Min(_p + k, _t.Count - 1)];
    private Token Next() => _t[_p < _t.Count - 1 ? _p++ : _p];

    private bool Accept(string word)
    {
        if (!Peek.Is(word)) return false;
        _p++;
        return true;
    }

    private void Expect(string word)
    {
        if (!Accept(word)) throw Error($"expected '{word}' but found {Peek}");
    }

    /// <summary>Optional keywords (then, do) are sometimes left out: warn and carry on.</summary>
    private void ExpectSoft(string word)
    {
        if (!Accept(word)) Warn($"line {Peek.Line}: missing '{word}'");
    }

    private QuarkParseException Error(string message) => new(_procedureId, Peek.Line, message);
    private void Warn(string message) => _warnings.Add(message);

    // ---- statements -----------------------------------------------------------------

    private Stmt? TryStatement()
    {
        Token tok = Peek;
        if (tok.Is(";")) { _p++; return null; }
        if (tok.Is("{")) return Block("}");
        if (tok.Kind == TokenKind.Variable) return Assignment();
        if (tok.Kind != TokenKind.Word) { Warn($"line {tok.Line}: unexpected {tok}"); _p++; return null; }

        if (tok.Is("global") && (PeekAt(1).Is("procedure") || PeekAt(1).Is("function")))
        {
            _p++;
            return Definition();
        }

        switch (tok.Text)
        {
            case "procedure": case "function": return Definition();
            case "begin": return Block("end");
            case "if": return If();
            case "for": return For();
            case "while": return While();
            case "scan": return Scan();
            case "inc": case "increment": _p++; return new IncStmt(Target(), 1, tok.Line);
            case "dec": case "decrement": _p++; return new IncStmt(Target(), -1, tok.Line);
            case "enq": _p++; return new EnqStmt(Expression(), tok.Line);
            case "break": _p++; return new BreakStmt(tok.Line);
            case "exit": _p++; return new ExitStmt(StartsExpressionOnLine(tok.Line) ? Expression() : null, tok.Line);
            case "select": return Fallback(Select);
            case "run": return Fallback(Run);
            // record locking was for Proton's own file database: nothing to do here
            case "lock": case "unlock": Unsupported(); return null;
            case "index": return Fallback(Index);
            case "sort": return Fallback(Sort);
            case "read": return Fallback(Read);
            case "type": return Output(report: false);
            case "report": case "rep": return Output(report: true);
        }

        // enq written without a space: enq32740
        if (tok.Text.StartsWith("enq") && tok.Text.Length > 3 && tok.Text[3..].All(char.IsDigit))
        {
            _p++;
            return new EnqStmt(new LiteralExpr(QValue.Number(int.Parse(tok.Text[3..])), tok.Line), tok.Line);
        }

        // name(args): a call to a procedure or function defined in this source. Other words followed by
        // '(' are statements this parser doesn't know (set(n) zero ...), skipped as before.
        if (_definedNames.Contains(tok.Text) && PeekAt(1).Is("(") && PeekAt(1).Line == tok.Line)
        {
            return new CallStmt((CallExpr)Primary(), tok.Line);
        }

        // var(n)[s] := e, item(n)[s] := e, C1.CA[s] := e
        if (IsAttributeStart())
        {
            int save = _p;
            var target = Primary();
            if (Accept(":=")) return new AssignStmt(target, Expression(), tok.Line);
            _p = save;
        }
        return Unsupported();
    }

    private BlockStmt Block(string close)
    {
        int line = Next().Line;
        var body = new List<Stmt>();
        while (!Peek.Is(close))
        {
            // blocks left open at the end of the procedure: Proton closes them
            if (Peek.Kind == TokenKind.End)
            {
                Warn($"missing '{close}' for block starting on line {line}");
                return new BlockStmt(body, line);
            }
            if (close == "end" && Peek.Is("}") || close == "}" && Peek.Is("end"))
            {
                Warn($"line {Peek.Line}: {Peek} closes block from line {line}");
                break;
            }
            if (TryStatement() is Stmt s) body.Add(s);
        }
        _p++;
        return new BlockStmt(body, line);
    }

    private Stmt Body()
    {
        while (Peek.Is(";")) _p++;
        if (Peek.Kind == TokenKind.End || Peek.Is("end") || Peek.Is("}") || Peek.Is("else"))
        {
            Warn($"line {Peek.Line}: empty statement");
            return new BlockStmt([], Peek.Line);
        }
        return TryStatement() ?? new BlockStmt([], Peek.Line);
    }

    private Stmt Assignment()
    {
        int line = Peek.Line;
        var target = Target();
        if (!Accept(":="))
        {
            if (Accept("=")) Warn($"line {line}: '=' used for ':='");
            else throw Error($"expected ':=' after {target switch { VariableExpr v => v.Name, _ => "target" }}");
        }
        return new AssignStmt(target, Expression(), line);
    }

    private Expr Target()
    {
        Token tok = Peek;
        if (tok.Kind == TokenKind.Variable)
        {
            _p++;
            Expr? index = null;
            if (Accept("[")) { index = Expression(); Expect("]"); }
            return new VariableExpr(tok.Text, index, tok.Line);
        }
        if (IsAttributeStart()) return Primary();
        throw Error($"expected a variable but found {tok}");
    }

    private Stmt If()
    {
        int line = Next().Line;
        var cond = Expression();
        ExpectSoft("then");
        var then = Body();
        Stmt? @else = null;
        if (Accept("else")) @else = Body();
        else if (Peek.Is("elseif")) @else = If();
        return new IfStmt(cond, then, @else, line);
    }

    private Stmt For()
    {
        int line = Next().Line;
        if (Peek.Kind != TokenKind.Variable) throw Error($"expected a variable after 'for' but found {Peek}");
        var v = (VariableExpr)Target();
        Expect("from");
        var from = Expression();
        int step = 1;
        if (Accept("downto")) step = -1;
        else
        {
            if (Accept("down")) step = -1;
            Expect("to");
        }
        var to = Expression();
        ExpectSoft("do");
        return new ForStmt(v, from, to, step, Body(), line);
    }

    private Stmt While()
    {
        int line = Next().Line;
        var cond = Expression();
        ExpectSoft("do");
        return new WhileStmt(cond, Body(), line);
    }

    private Stmt Scan()
    {
        int line = Next().Line;
        if (!IsAttributeStart()) throw Error($"expected an attribute after 'scan' but found {Peek}");
        var attr = (AttributeExpr)Primary();
        VariableExpr? loopVar = null;
        if (attr.Seq is VariableExpr { Index: null } v)
        {
            loopVar = v;
            attr = attr with { Seq = null };
        }
        else if (attr.Seq is not null) throw Error("scan needs a variable as the row index");

        ScanBound? from = null, to = null;
        if (Accept("from"))
        {
            from = Bound();
            // "from earliest do" with no 'to': run on to the other end
            to = Accept("to") ? Bound()
                : new ScanBound(from.Kind == ScanBoundKind.Earliest ? ScanBoundKind.Latest : ScanBoundKind.Earliest, null);
        }
        ExpectSoft("do");
        return new ScanStmt(attr, loopVar, from, to, Body(), line);
    }

    private ScanBound Bound()
    {
        bool endsBound = PeekAt(1).Is("to") || PeekAt(1).Is("do");
        if (endsBound && Accept("earliest")) return new ScanBound(ScanBoundKind.Earliest, null);
        if (endsBound && Accept("latest")) return new ScanBound(ScanBoundKind.Latest, null);
        if (Accept("element")) return new ScanBound(ScanBoundKind.Element, Expression());
        return new ScanBound(ScanBoundKind.Value, Expression());
    }

    /// <summary>
    /// procedure name($a, $b) body / function name($a) : $result body (after an optional 'global').
    /// The definition is recorded, not run where it stands. Code is hand-written and may have been
    /// saved unfinished, so a definition without a name is skipped and one without a body is empty.
    /// </summary>
    private Stmt? Definition()
    {
        Token kw = Next();
        if (Peek.Kind != TokenKind.Word || Peek.Line != kw.Line)
        {
            Warn($"line {kw.Line}: {kw.Text} without a name; skipped");
            return null;
        }
        string name = Next().Text;

        var parameters = new List<string>();
        if (Accept("("))
        {
            while (Peek.Kind == TokenKind.Variable || Peek.Is(","))
            {
                if (Peek.Kind == TokenKind.Variable) parameters.Add(Next().Text);
                else _p++;
            }
            if (!Accept(")")) Warn($"line {kw.Line}: {kw.Text} {name}: expected ')' but found {Peek}");
        }
        string? result = null;
        if (Accept(":"))
        {
            if (Peek.Kind == TokenKind.Variable) result = Next().Text;
            else Warn($"line {kw.Line}: {kw.Text} {name}: expected a result variable after ':'");
        }

        var body = Body();
        if (_locals.ContainsKey(name)) Warn($"line {kw.Line}: {kw.Text} {name} is defined more than once; the last one is used");
        _locals[name] = new LocalProcedure(name, parameters, result, body, kw.Line);
        return null;
    }

    // ---- select / index / sort -----------------------------------------------------------

    /// <summary>Parses a statement, or skips it as before (with a warning) if it's a form this parser doesn't know.</summary>
    /// <summary>read [*channel,] $v [, nl]: reads the next line of the open file into $v.</summary>
    private Stmt Read()
    {
        Token kw = Next();
        if (Accept("*"))
        {
            Primary();
            Accept(",");
        }
        var target = Target();
        if (Peek.Is(",") && PeekAt(1).Is("nl") && PeekAt(1).Line == kw.Line) _p += 2;
        return new ReadStmt(target, kw.Line);
    }

    private Stmt? Fallback(Func<Stmt> parse)
    {
        int start = _p;
        Token kw = Peek;
        try
        {
            return parse();
        }
        catch (QuarkParseException ex)
        {
            Warn($"line {kw.Line}: {kw.Text} skipped ({ex.Message})");
            _p = start;
            return Unsupported();
        }
    }

    private Stmt Select()
    {
        Token kw = Next();
        Expr? entityType = null;
        if (Accept("entity")) entityType = Primary();
        else if (WordNumber("entity") is int et) { _p++; entityType = new LiteralExpr(QValue.Number(et), kw.Line); }

        SelectKind kind;
        var args = new List<Expr>();
        if (Accept("all")) kind = SelectKind.All;
        else if (Accept("patient") || Accept("subject"))
        {
            kind = SelectKind.Subject;
            do { args.Add(Expression()); } while (Accept(","));
        }
        else if (Accept("index"))
        {
            kind = SelectKind.NamedIndex;
            args.Add(Expression());
        }
        else if (Accept("using"))
        {
            kind = SelectKind.UsingIndex;
            if (Accept("index")) args.Add(Expression());
            else if (WordNumber("index") is int ix) { _p++; args.Add(new LiteralExpr(QValue.Number(ix), kw.Line)); }
            else throw Error($"expected 'index' after 'select using' but found {Peek}");
            Accept("all");
        }
        else throw Error($"expected all, patient, subject, index or using after 'select' but found {Peek}");

        Stmt? body = Accept("do") ? Body() : null;
        if (body is null && Peek.Line == kw.Line && !EndsOutputItem(Peek)) throw Error($"unexpected {Peek} in select");
        return new SelectStmt(entityType, kind, args, body, kw.Line);
    }

    /// <summary>The number in a word such as entity40 or index15, if Peek is one.</summary>
    private int? WordNumber(string prefix) =>
        Peek.Kind == TokenKind.Word && Peek.Text.Length > prefix.Length && Peek.Text.StartsWith(prefix) &&
        Peek.Text[prefix.Length..].All(char.IsDigit) ? int.Parse(Peek.Text[prefix.Length..]) : null;

    /// <summary>run "PROG" followed by name = value parameters on the same line (p1 = 515 p2 = 515 fl = 32 st = 25).</summary>
    private Stmt Run()
    {
        Token kw = Next();
        var program = Primary();
        var parameters = new Dictionary<string, Expr>();
        while (Peek.Kind == TokenKind.Word && Peek.Line == kw.Line && PeekAt(1).Is("="))
        {
            string name = Next().Text;
            _p++;
            parameters[name] = Expression();
        }
        return new RunStmt(program, parameters, kw.Line);
    }

    private Stmt Index()
    {
        Token kw = Next();
        if (Accept("close"))
        {
            if (!Accept("all")) Expression();
            return new IndexStmt(null, true, kw.Line);
        }
        return new IndexStmt(Expression(), false, kw.Line);
    }

    private Stmt Sort()
    {
        Token kw = Next();
        var name = Expression();
        Expect("by");
        // keys are joined by 'and', so they are parsed below the level of the boolean operators
        var keys = new List<Expr> { Comparison() };
        while (Accept("and")) keys.Add(Comparison());
        return new SortStmt(name, keys, kw.Line);
    }

    // ---- type / report -----------------------------------------------------------------

    private static readonly HashSet<string> OutputWords =
        ["nl", "newline", "clear", "ceol", "fgnd", "bgnd", "bell", "idline", "index", "sep", "separator", "end", "notitle", "patient"];

    // static n / screen n: print view n's single row (screen is the same as static)
    private static readonly HashSet<string> OutputSettings = ["width", "title", "file", "static", "screen"];

    /// <summary>Words that start (or close) the next statement on the same line as a type/report.</summary>
    private static readonly HashSet<string> StatementWords =
        ["end", "if", "for", "while", "scan", "inc", "increment", "dec", "decrement", "enq", "break", "exit", "type", "report", "rep", "select", "index", "run"];

    /// <summary>
    /// type/report followed by comma-separated items. The statement runs on past the end of a line
    /// after a trailing comma, onto a line starting with a comma, or onto the next line when the
    /// keyword stands alone. One that can't be parsed is skipped, as before these were supported.
    /// </summary>
    private Stmt Output(bool report)
    {
        int start = _p;
        Token kw = Next();
        var items = new List<OutputItem>();

        bool hasItems = Peek.Line == kw.Line ? !EndsOutputItem(Peek) : IsReportItemStart();
        if (!hasItems) return new OutputStmt(report, items, kw.Line);

        try
        {
            while (true)
            {
                int line = Peek.Line;
                items.Add(OutputItem());
                if (Accept(","))
                {
                    // a trailing comma before a block's end: the statement is over
                    if (Peek.Kind == TokenKind.End || (Peek.Is("end") && Peek.Line != line && !PeekAt(1).Is(","))) break;
                    continue;
                }
                if (Peek.Line != _t[_p - 1].Line || EndsOutputItem(Peek) || Peek.Kind == TokenKind.Word && StatementWords.Contains(Peek.Text)) break;
                // options are often written without commas: report static 64 notitle, report x=80 tabular ...
                if (Peek.Kind == TokenKind.Word &&
                    (OutputWords.Contains(Peek.Text) || OutputSettings.Contains(Peek.Text) || Peek.Text is "tabular" or "trform" or "tab" || IsTabWord(Peek.Text) || IsPositionWord(Peek.Text) || IsWidthWord(Peek.Text) ||
                     (Peek.Text is "x" or "y" && PeekAt(1).Is("="))))
                    continue;
                // items without a comma between them on the same line
                if (Peek.Kind is TokenKind.String or TokenKind.Variable)
                {
                    Warn($"line {Peek.Line}: missing ',' in {kw.Text}");
                    continue;
                }
                // anything else left on the line is a form this parser doesn't know (report trform 568 only ...)
                throw Error($"unexpected {Peek} after {kw.Text} item");
            }
        }
        catch (QuarkParseException ex)
        {
            Warn($"line {kw.Line}: {kw.Text} skipped ({ex.Message})");
            _p = start;
            return Unsupported();
        }
        return new OutputStmt(report, items, kw.Line);
    }

    private static bool IsTabWord(string w) => w.Length > 3 && w.StartsWith("tab") && w[3..].All(char.IsDigit);

    /// <summary>width512: report width 512 written as one word.</summary>
    private static bool IsWidthWord(string w) => w.Length > 5 && w.StartsWith("width") && w[5..].All(char.IsDigit);

    private static bool IsTabularWord(string w) => w.Length > 7 && w.StartsWith("tabular") && w[7..].All(char.IsDigit);

    /// <summary>x15 / y9: a position written without = (type x15,y9,"text" is x=15, y=9).</summary>
    private static bool IsPositionWord(string w) => w.Length > 1 && w[0] is 'x' or 'y' && w[1..].All(char.IsDigit);

    /// <summary>A token that can't start an output item, so a type/report before it has none (or no more).</summary>
    private static bool EndsOutputItem(Token t) =>
        t.Kind == TokenKind.End || t.Is("else") || t.Is("}") || t.Is("begin") || t.Is("{") || t.Is(";");

    private OutputItem OutputItem()
    {
        Token tok = Peek;
        int line = tok.Line;
        if (tok.Is("*"))
        {
            _p++;
            return new ChannelItem(Expression(), line);
        }
        if (tok.Kind == TokenKind.Word)
        {
            Token next = PeekAt(1);
            bool alone = next.Is(",") || next.Line != line || EndsOutputItem(next) ||
                next.Kind == TokenKind.Word && (StatementWords.Contains(next.Text) || OutputWords.Contains(next.Text) ||
                                                OutputSettings.Contains(next.Text) || next.Text is "tabular" or "trform" || IsTabWord(next.Text) || IsPositionWord(next.Text) || IsWidthWord(next.Text));

            if (tok.Text is "x" or "y" && next.Is("="))
            {
                _p += 2;
                return new PositionItem(tok.Text[0], Expression(), line);
            }
            if (IsWidthWord(tok.Text))
            {
                _p++;
                return new SettingItem("width", new LiteralExpr(QValue.Number(int.Parse(tok.Text[5..])), line), line);
            }
            if (IsPositionWord(tok.Text))
            {
                _p++;
                return new PositionItem(tok.Text[0], new LiteralExpr(QValue.Number(int.Parse(tok.Text[1..])), line), line);
            }
            if (IsTabWord(tok.Text))
            {
                _p++;
                Expr column = new LiteralExpr(QValue.Number(int.Parse(tok.Text[3..])), line);
                while (Peek.Is("+") || Peek.Is("-"))   // tab17+29
                {
                    Token op = Next();
                    column = new BinaryExpr(op.Text, column, Multiplicative(), op.Line);
                }
                return new TabItem(column, line);
            }
            if (tok.Text == "tab" && !alone)
            {
                _p++;
                return new TabItem(Expression(), line);
            }
            if (OutputWords.Contains(tok.Text) && alone)
            {
                _p++;
                return new WordItem(tok.Text, line);
            }
            if (OutputSettings.Contains(tok.Text) && !alone)
            {
                _p++;
                return new SettingItem(tok.Text, Expression(), line);
            }
            // tabular n / trform n [from a to b | only a]: print view n's rows in that range (only: that one row)
            if (tok.Text is "tabular" or "trform" || IsTabularWord(tok.Text))
            {
                _p++;
                // tabular10+512: the view number written against the word
                var view = IsTabularWord(tok.Text) ? new LiteralExpr(QValue.Number(int.Parse(tok.Text[7..])), line) : Expression();
                while (IsTabularWord(tok.Text) && (Peek.Is("+") || Peek.Is("-")))
                {
                    Token op = Next();
                    view = new BinaryExpr(op.Text, view, Multiplicative(), op.Line);
                }
                ScanBound? from = null, to = null;
                if (Accept("only")) from = to = Bound();
                else if (Accept("from"))
                {
                    from = Bound();
                    if (Accept("to")) to = Bound();
                }
                return new TabularItem(view, from, to, line);
            }
            if (tok.Text == "ctrl" && next.Is("("))   // printer control codes: nothing to show
            {
                Primary();
                return new WordItem("ctrl", line);
            }
        }
        return new ValueItem(Expression(), line);
    }

    /// <summary>Skips a statement the interpreter doesn't handle: the rest of its line, or further after a trailing comma.</summary>
    private Stmt Unsupported()
    {
        Token kw = Next();
        int line = kw.Line;
        // report/type alone at the end of a line: its items start on the next line
        if (kw.Text is "report" or "rep" or "type" && Peek.Line != line && IsReportItemStart()) line = Peek.Line;
        while (Peek.Kind != TokenKind.End)
        {
            Token prev = _t[_p - 1];
            bool sameLine = Peek.Line == line || prev.Is(",") || Peek.Is(",");
            if (!sameLine) break;
            // report end / report *1, end close a report, not a block
            if (Peek.Is("end") && !(prev.Is("report") || prev.Is("rep") || prev.Is(","))) break;
            if (Peek.Is("}") || Peek.Is("else") || Peek.Is("begin") || Peek.Is("{")) break;
            line = Peek.Line;
            _p++;
        }
        return new UnsupportedStmt(kw.Text, kw.Line);
    }

    /// <summary>A report item such as "text", $v or *1, rather than the start of the next statement ($v := ...).</summary>
    private bool IsReportItemStart() =>
        Peek.Kind == TokenKind.String || Peek.Is("*") || Peek.Is("nl") ||
        (Peek.Kind == TokenKind.Variable && !PeekAt(1).Is(":=") && !PeekAt(1).Is("=") && !PeekAt(1).Is("["));

    private bool StartsExpressionOnLine(int line) =>
        Peek.Line == line && Peek.Kind != TokenKind.End && !Peek.Is("end") && !Peek.Is("}") && !Peek.Is("else");

    private bool IsAttributeStart() =>
        Peek.Kind == TokenKind.Word &&
        ((Peek.Text is "var" or "item" && PeekAt(1).Is("(")) || Peek.Text.Contains('.'));

    // ---- expressions ------------------------------------------------------------------

    private Expr Expression() => Or();

    private Expr Or()
    {
        var left = And();
        while (Peek.Is("or")) { int line = Next().Line; left = new BinaryExpr("or", left, And(), line); }
        return left;
    }

    private Expr And()
    {
        var left = Comparison();
        while (Peek.Is("and")) { int line = Next().Line; left = new BinaryExpr("and", left, Comparison(), line); }
        return left;
    }

    private static readonly HashSet<string> ComparisonOps = ["=", "<>", "<", ">", "<=", ">="];

    private Expr Comparison()
    {
        var left = Formatted();
        while (Peek.Kind == TokenKind.Op && ComparisonOps.Contains(Peek.Text))
        {
            Token op = Next();
            left = new BinaryExpr(op.Text, left, Formatted(), op.Line);
        }
        return left;
    }

    private Expr Formatted()
    {
        var value = Additive();
        while (Peek.Is("%"))
        {
            int line = Next().Line;
            Token spec = Peek;
            Expr specExpr = spec.Kind switch
            {
                TokenKind.Number => new LiteralExpr(QValue.Text(Next().Text), line),
                TokenKind.Variable => Target(),
                TokenKind.Word => new WordExpr(Next().Text, line),
                _ => throw Error($"expected a format after '%' but found {spec}"),
            };
            value = new FormatExpr(value, specExpr, line);
        }
        return value;
    }

    private Expr Additive()
    {
        var left = Multiplicative();
        while (Peek.Is("+") || Peek.Is("-"))
        {
            Token op = Next();
            left = new BinaryExpr(op.Text, left, Multiplicative(), op.Line);
        }
        return left;
    }

    private Expr Multiplicative()
    {
        var left = Unary();
        while (Peek.Is("*") || Peek.Is("/") || Peek.Is("mod") || Peek.Is("div"))
        {
            Token op = Next();
            left = new BinaryExpr(op.Text, left, Unary(), op.Line);
        }
        return left;
    }

    private Expr Unary()
    {
        if (Peek.Is("-") || Peek.Is("+") || Peek.Is("not"))
        {
            Token op = Next();
            return new UnaryExpr(op.Text, Unary(), op.Line);
        }
        return Power();
    }

    /// <summary>x ^ y, binding tighter than unary minus and right-associative.</summary>
    private Expr Power()
    {
        var left = Primary();
        if (!Peek.Is("^")) return left;
        int line = Next().Line;
        return new BinaryExpr("^", left, Unary(), line);
    }

    private Expr Primary()
    {
        Token tok = Peek;
        switch (tok.Kind)
        {
            case TokenKind.Number:
                _p++;
                return new LiteralExpr(QValue.Number(double.Parse(tok.Text, CultureInfo.InvariantCulture)), tok.Line);
            case TokenKind.Date:
                _p++;
                return new LiteralExpr(QValue.TryParseDate(tok.Text, out int day) ? QValue.Date(day) : QValue.Bad, tok.Line);
            case TokenKind.String:
                _p++;
                return new LiteralExpr(QValue.Text(tok.Text), tok.Line);
            case TokenKind.Variable:
                return Target();
            // #n: a lookup code; @n appears in the same places, its meaning is unconfirmed
            case TokenKind.Op when (tok.Text == "#" || tok.Text == "@") && PeekAt(1).Kind == TokenKind.Number:
                _p += 2;
                return new LiteralExpr(QValue.Lookup(int.Parse(PeekAt(-1).Text), null), tok.Line);
            case TokenKind.Op when tok.Text == "(":
                _p++;
                var inner = Expression();
                Expect(")");
                return inner;
            case TokenKind.Word:
                _p++;
                if (tok.Text is "var" or "item" && Peek.Is("("))
                {
                    _p++;
                    var id = Expression();
                    Expect(")");
                    return new AttributeExpr(id, null, OptionalIndex(), tok.Line);
                }
                if (tok.Text.Contains('.'))
                {
                    return new AttributeExpr(null, tok.Text, OptionalIndex(), tok.Line);
                }
                if (Peek.Is("(") && Peek.Line == tok.Line)
                {
                    _p++;
                    var args = new List<Expr>();
                    if (!Peek.Is(")"))
                    {
                        do { args.Add(Expression()); } while (Accept(","));
                    }
                    Expect(")");
                    return new CallExpr(tok.Text, args, tok.Line);
                }
                return new WordExpr(tok.Text, tok.Line);
            default:
                throw Error($"unexpected {tok} in expression");
        }
    }

    private Expr? OptionalIndex()
    {
        if (!Accept("[")) return null;
        var index = Expression();
        Expect("]");
        return index;
    }
}
