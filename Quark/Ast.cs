namespace Quark;

// ---- expressions -------------------------------------------------------------------

public abstract record Expr(int Line);

public sealed record LiteralExpr(QValue Value, int Line) : Expr(Line);

/// <summary>$name or $name[index].</summary>
public sealed record VariableExpr(string Name, Expr? Index, int Line) : Expr(Line);

/// <summary>var(id)[seq], item(id)[seq], or an attribute name such as C1.CA[seq]. Seq defaults to 1 (or the row being scanned).</summary>
public sealed record AttributeExpr(Expr? Id, string? Name, Expr? Seq, int Line) : Expr(Line);

/// <summary>A bare word: today, now, earliest, latest, true, false, term, p1.. etc.</summary>
public sealed record WordExpr(string Word, int Line) : Expr(Line);

public sealed record CallExpr(string Function, IReadOnlyList<Expr> Args, int Line) : Expr(Line);

public sealed record UnaryExpr(string Op, Expr Operand, int Line) : Expr(Line);

public sealed record BinaryExpr(string Op, Expr Left, Expr Right, int Line) : Expr(Line);

/// <summary>value % spec, e.g. %10 (date dd.MM.yyyy) or %2.1 (number).</summary>
public sealed record FormatExpr(Expr Value, Expr Spec, int Line) : Expr(Line);

// ---- statements ----------------------------------------------------------------------

public abstract record Stmt(int Line);

public sealed record BlockStmt(IReadOnlyList<Stmt> Body, int Line) : Stmt(Line);

/// <summary>$v := e, $v[i] := e, or var(n)[s] := e (sets a value for this run only).</summary>
public sealed record AssignStmt(Expr Target, Expr Value, int Line) : Stmt(Line);

public sealed record IfStmt(Expr Condition, Stmt Then, Stmt? Else, int Line) : Stmt(Line);

/// <summary>for $v from a to b do / for $v from a down to b do (Step -1).</summary>
public sealed record ForStmt(VariableExpr Variable, Expr From, Expr To, int Step, Stmt Body, int Line) : Stmt(Line);

public sealed record WhileStmt(Expr Condition, Stmt Body, int Line) : Stmt(Line);

public enum ScanBoundKind { Earliest, Latest, Element, Value }

public sealed record ScanBound(ScanBoundKind Kind, Expr? Value);

/// <summary>scan var(n)[$v] [from a to b] do ... : visits the rows of attribute n, setting $v to each seq.</summary>
public sealed record ScanStmt(AttributeExpr Attribute, VariableExpr? Variable, ScanBound? From, ScanBound? To, Stmt Body, int Line) : Stmt(Line);

/// <summary>inc $v / dec $v (also indexed).</summary>
public sealed record IncStmt(Expr Target, int Delta, int Line) : Stmt(Line);

/// <summary>enq n: runs another procedure, sharing the global variables.</summary>
public sealed record EnqStmt(Expr Procedure, int Line) : Stmt(Line);

public sealed record BreakStmt(int Line) : Stmt(Line);

public sealed record ExitStmt(Expr? Message, int Line) : Stmt(Line);

// ---- type / report ---------------------------------------------------------------------

public abstract record OutputItem(int Line);

/// <summary>A value to write: "text", $v, C1.CA, date(x)%8 ...</summary>
public sealed record ValueItem(Expr Value, int Line) : OutputItem(Line);

/// <summary>x = e (column) or y = e (row).</summary>
public sealed record PositionItem(char Axis, Expr Value, int Line) : OutputItem(Line);

/// <summary>tab20 / tab e: moves to a column.</summary>
public sealed record TabItem(Expr Column, int Line) : OutputItem(Line);

/// <summary>*n: the report channel for this statement.</summary>
public sealed record ChannelItem(Expr Channel, int Line) : OutputItem(Line);

/// <summary>A bare word: nl, newline, clear, ceol, fgnd, bgnd, idline, index, sep, separator, end, notitle, patient, ctrl.</summary>
public sealed record WordItem(string Word, int Line) : OutputItem(Line);

/// <summary>A report setting with a value: width n, title e, file e; static n / screen n print view n's row 1.</summary>
public sealed record SettingItem(string Name, Expr Value, int Line) : OutputItem(Line);

/// <summary>tabular n / trform n [from a to b | only a]: prints view n's rows in that range (From = To for only).</summary>
public sealed record TabularItem(Expr View, ScanBound? From, ScanBound? To, int Line) : OutputItem(Line);

/// <summary>type ... (Report false: writes on the screen) or report ... (Report true: writes to a report).</summary>
public sealed record OutputStmt(bool Report, IReadOnlyList<OutputItem> Items, int Line) : Stmt(Line);

/// <summary>
/// read [*n,] $v: reads the next line of the open file into $v, which is bad at the end of the file.
/// Files aren't supported, so every read is at the end of the file.
/// </summary>
public sealed record ReadStmt(Expr Target, int Line) : Stmt(Line);

/// <summary>A statement the interpreter doesn't support yet (select, index, update ...). Skipped at run time.</summary>
public sealed record UnsupportedStmt(string Keyword, int Line) : Stmt(Line);

// ---- select / index / sort ----------------------------------------------------------

public enum SelectKind { All, Subject, NamedIndex, UsingIndex }

/// <summary>
/// select [entity n] all | patient/subject spec, ... | index name | using index n [do body].
/// With a body, it runs once per matching entity; without one, the first match becomes the current entity.
/// </summary>
public sealed record SelectStmt(Expr? EntityType, SelectKind Kind, IReadOnlyList<Expr> Args, Stmt? Body, int Line) : Stmt(Line);

/// <summary>index name: adds the current entity to a named list. index close name / index close all: no effect.</summary>
public sealed record IndexStmt(Expr? Name, bool Close, int Line) : Stmt(Line);

/// <summary>sort name by key and key ...: orders a named list by values of each entity.</summary>
public sealed record SortStmt(Expr Name, IReadOnlyList<Expr> Keys, int Line) : Stmt(Line);

/// <summary>run "PROG" p1=e p2=e ...: runs one of Proton's programs (SLCT: select a patient; SCRN: display a screen; RUNQ/RUNT: run procedure p1).</summary>
public sealed record RunStmt(Expr Program, IReadOnlyDictionary<string, Expr> Parameters, int Line) : Stmt(Line);

/// <summary>name(args) as a statement: calls a local procedure (or a function, discarding its value).</summary>
public sealed record CallStmt(CallExpr Call, int Line) : Stmt(Line);

/// <summary>
/// [global] procedure name($a, $b) body, or [global] function name($a) : $result body, defined
/// within a procedure's source and called by name. Parameters and $% variables are local to a call.
/// </summary>
public sealed record LocalProcedure(string Name, IReadOnlyList<string> Parameters, string? Result, Stmt Body, int Line);

/// <summary>A parsed procedure: its top-level statements and the local procedures it defines.</summary>
public sealed record Procedure(int Id, BlockStmt Body, IReadOnlyList<string> Warnings)
{
    public IReadOnlyDictionary<string, LocalProcedure> Locals { get; init; } = new Dictionary<string, LocalProcedure>();
}
