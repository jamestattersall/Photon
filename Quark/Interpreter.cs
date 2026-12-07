namespace Quark;

public sealed class QuarkRuntimeException(int procedureId, int line, string message)
    : Exception($"Quark procedure {procedureId} line {line}: {message}")
{
    public int ProcedureId { get; } = procedureId;
    public int Line { get; } = line;
}

/// <summary>The procedure asked a question (Kind "prompt" or "yes") that hasn't been answered yet.</summary>
public sealed class QuarkInputNeeded(string kind, string question) : Exception($"{kind}({question})")
{
    public string Kind { get; } = kind;
    public string Question { get; } = question;
}

/// <summary>
/// Runs Quark procedures for one entity. Global variables live as long as this object, so
/// one instance per screen display shares them across every row and attribute of that display.
/// Values assigned to attributes (var(n)[s] := x) are kept here only; nothing is written back.
/// </summary>
public sealed class QuarkRun(IQuarkHost host, int maxSteps = 500_000, int maxDepth = 32, TimeSpan? maxTime = null)
{
    private readonly System.Diagnostics.Stopwatch _clock = new();

    // named entity lists built by index "name" and visited by select index "name" (Proton kept these as files)
    private readonly Dictionary<string, List<int>> _lists = new(StringComparer.OrdinalIgnoreCase);
    private sealed class Variable
    {
        public QValue Value = QValue.Empty;
        public Dictionary<string, QValue>? Elements;
    }

    private sealed class BreakSignal : Exception;
    private sealed class ExitSignal : Exception;

    /// <summary>
    /// One procedure run (top level, enq, run "RUNQ", or a local procedure call): its $% variables and
    /// parameters, and the p1, p2 ... it was run with (null: the words go to the host).
    /// </summary>
    private sealed class Frame(Procedure procedure, IReadOnlyDictionary<string, QValue>? runParameters)
    {
        public Procedure Procedure { get; } = procedure;
        public Dictionary<string, Variable> Locals { get; } = [];
        public IReadOnlyDictionary<string, QValue>? RunParameters { get; } = runParameters;
    }

    /// <summary>The p1, p2 ... of the running procedure: those of the current call, else the run's.</summary>
    private IReadOnlyDictionary<string, QValue>? RunParameters => _frames.Count > 0 ? _frames.Peek().RunParameters : Parameters;

    private readonly Dictionary<string, Variable> _globals = [];
    private readonly Stack<Frame> _frames = [];
    private readonly Dictionary<(int Entity, int Attribute, int Seq), QValue> _assigned = [];
    private readonly Dictionary<int, int> _scanRows = [];   // attribute -> seq of the row being scanned
    private readonly HashSet<(int, int, string)> _warned = [];
    private int _steps, _depth;

    /// <summary>Message of the last exit "..." statement, if any.</summary>
    public string? ExitMessage { get; private set; }

    /// <summary>What type and report statements wrote. Set Screen.X/Y before running to continue earlier output.</summary>
    public QuarkOutput Output { get; } = new();

    /// <summary>
    /// Answers to prompt() and yes(), in the order they are asked. When the procedure asks a question
    /// beyond these, the run stops with <see cref="QuarkInputNeeded"/> so the caller can ask the user
    /// and run again with one more answer. Null: questions get default answers (no / empty) instead.
    /// </summary>
    public IReadOnlyList<string>? Answers { get; init; }

    /// <summary>
    /// The words p1, p2 ... : parameters the procedure was run with (a RUNT/RUNQ menu item's Parameter1-4;
    /// p1 is the procedure Id). When set, an unset pN is 0. Null: pN words go to the host as before.
    /// </summary>
    public IReadOnlyDictionary<string, QValue>? Parameters { get; init; }

    /// <summary>The word uno: a unique session number, used by procedures to name temporary files. 0: not set.</summary>
    public int SessionNumber { get; init; }

    private int _answered;

    /// <summary>
    /// Runs the procedure that calculates an attribute for one row: $item is the attribute,
    /// $elem the row (seq), and the value left in $result is returned.
    /// </summary>
    public QValue Calculate(int procedureId, int attributeId, int seq)
    {
        SetVariable("$item", QValue.Number(attributeId));
        SetVariable("$elem", QValue.Number(seq));
        SetVariable("$result", QValue.Empty);
        Run(procedureId);
        return GetVariable("$result");
    }

    /// <summary>Runs a procedure (e.g. from a RUNT/RUNQ menu item). Negative Ids (user-specific procedures) are run by their absolute value.</summary>
    public void Run(int procedureId)
    {
        _steps = 0;
        _depth = 0;
        _answered = 0;
        ExitMessage = null;
        _clock.Restart();
        try
        {
            Call(Math.Abs(procedureId), procedureId, 0);
        }
        catch (ExitSignal) { }
        catch (BreakSignal) { }
    }

    public QValue GetVariable(string name) => _globals.TryGetValue(name, out var v) ? v.Value : QValue.Empty;

    public void SetVariable(string name, QValue value)
    {
        if (!_globals.TryGetValue(name, out var v)) _globals[name] = v = new Variable();
        v.Value = value;
    }

    // ---- statements -------------------------------------------------------------------

    /// <summary>Runs procedure id (the top level, enq, or run "RUNQ"). It keeps the caller's p1, p2 ... unless given its own.</summary>
    private void Call(int id, int callerId, int line, IReadOnlyDictionary<string, QValue>? runParameters = null)
    {
        var proc = host.Procedure(id) ?? throw new QuarkRuntimeException(callerId, line, $"procedure {id} not found or doesn't parse");
        if (++_depth > maxDepth) throw new QuarkRuntimeException(id, line, $"procedures nested more than {maxDepth} deep");
        _frames.Push(new Frame(proc, runParameters ?? RunParameters));
        try { Exec(proc.Body, proc.Id); }
        finally
        {
            _frames.Pop();
            _depth--;
        }
    }

    /// <summary>
    /// Calls a procedure or function defined in the running procedure's source. A plain variable
    /// argument is passed by reference (so arrays can be passed and results returned through it);
    /// any other argument is passed by value. Returns a function's result variable, else empty.
    /// </summary>
    private QValue CallLocal(LocalProcedure local, IReadOnlyList<Expr> args, int procId, int line)
    {
        var frame = new Frame(_frames.Peek().Procedure, RunParameters);
        for (int i = 0; i < local.Parameters.Count; i++)
        {
            frame.Locals[local.Parameters[i]] = i >= args.Count ? new Variable()
                : args[i] is VariableExpr { Index: null } v ? FindVariable(v.Name, create: true)!
                : new Variable { Value = Eval(args[i], procId) };
        }
        if (args.Count > local.Parameters.Count)
            Warn(procId, line, $"{local.Name} takes {local.Parameters.Count} argument(s) but was given {args.Count}; the rest are ignored");

        if (++_depth > maxDepth) throw new QuarkRuntimeException(procId, line, $"procedures nested more than {maxDepth} deep");
        _frames.Push(frame);
        try
        {
            Exec(local.Body, procId);
            return local.Result is null ? QValue.Empty : FindVariable(local.Result, create: false)?.Value ?? QValue.Empty;
        }
        finally
        {
            _frames.Pop();
            _depth--;
        }
    }

    private LocalProcedure? FindLocal(string name) =>
        _frames.Count > 0 && _frames.Peek().Procedure.Locals.TryGetValue(name, out var local) ? local : null;

    /// <summary>$% variables and parameters belong to the current call; other variables are global.</summary>
    private Variable? FindVariable(string name, bool create)
    {
        var scope = _globals;
        if (_frames.Count > 0)
        {
            var locals = _frames.Peek().Locals;
            if (name.StartsWith("$%") || locals.ContainsKey(name)) scope = locals;
        }
        if (!scope.TryGetValue(name, out var variable) && create) scope[name] = variable = new Variable();
        return variable;
    }

    private void Step(int procId, int line)
    {
        if (++_steps > maxSteps) throw new QuarkRuntimeException(procId, line, $"stopped after {maxSteps} steps (endless loop?)");
        if (maxTime is TimeSpan limit && (_steps & 4095) == 0 && _clock.Elapsed > limit)
            throw new QuarkRuntimeException(procId, line, $"stopped after {limit.TotalMinutes:0.#} minutes");
    }

    private void Exec(Stmt stmt, int procId)
    {
        Step(procId, stmt.Line);
        switch (stmt)
        {
            case BlockStmt b:
                foreach (var s in b.Body) Exec(s, procId);
                break;

            case AssignStmt a:
                Assign(a.Target, Eval(a.Value, procId), procId);
                break;

            case IfStmt i:
                if (Eval(i.Condition, procId).IsTrue) Exec(i.Then, procId);
                else if (i.Else is not null) Exec(i.Else, procId);
                break;

            case ForStmt f:
            {
                double from = Number(Eval(f.From, procId), procId, f.Line);
                double to = Number(Eval(f.To, procId), procId, f.Line);
                try
                {
                    for (double x = from; f.Step > 0 ? x <= to : x >= to; x += f.Step)
                    {
                        Step(procId, f.Line);
                        Assign(f.Variable, QValue.Number(x), procId);
                        Exec(f.Body, procId);
                    }
                }
                catch (BreakSignal) { }
                break;
            }

            case WhileStmt w:
                try
                {
                    while (Eval(w.Condition, procId).IsTrue)
                    {
                        Step(procId, w.Line);
                        Exec(w.Body, procId);
                    }
                }
                catch (BreakSignal) { }
                break;

            case ScanStmt s:
                Scan(s, procId);
                break;

            case IncStmt inc:
            {
                QValue current = Eval(inc.Target, procId);
                double n = current.IsEmpty ? 0 : Number(current, procId, inc.Line);
                Assign(inc.Target, QValue.Number(n + inc.Delta), procId);
                break;
            }

            case EnqStmt e:
                Call((int)Math.Abs(Number(Eval(e.Procedure, procId), procId, e.Line)), procId, e.Line);
                break;

            case BreakStmt:
                throw new BreakSignal();

            case ExitStmt x:
                ExitMessage = x.Message is null ? null : Eval(x.Message, procId).ToString();
                throw new ExitSignal();

            case OutputStmt o:
                WriteOutput(o, procId);
                break;

            case CallStmt c:
                Eval(c.Call, procId);
                break;

            case SelectStmt sel:
                Select(sel, procId);
                break;

            case RunStmt r:
            {
                string program = Eval(r.Program, procId).ToString().Trim().ToUpperInvariant();
                if (program == "SLCT")
                {
                    // the user selects a patient; the answer is its entity Id (0 or empty: none selected)
                    if (NextAnswer("patient", "Select a patient", procId, r.Line) is string answer &&
                        int.TryParse(answer, out int entity) && entity > 0)
                        host.CurrentEntity = entity;
                }
                else if (program == "SCRN")
                {
                    // display view p1 (menu st, flags fl) for the current entity. As in Proton, the procedure
                    // waits while the user is on the screen and carries on when they leave it, so it is
                    // handled like a question: the run stops with the screen to show, and the page runs it
                    // again with an answer once the user continues. Output typed before it stays on screen.
                    int Param(string name) => r.Parameters.TryGetValue(name, out var e) ? Column(e, procId) ?? 0 : 0;
                    int view = Param("p1");
                    if (view <= 0)
                    {
                        Warn(procId, r.Line, "run \"SCRN\" without a view (p1); skipped");
                        break;
                    }
                    Output.View = new ScreenRequest(view, Param("st"), Param("fl"), host.CurrentEntity);
                    NextAnswer("screen", $"view {view}", procId, r.Line);
                }
                else if (program is "RUNQ" or "RUNT")
                {
                    // run procedure p1 with its own parameters p1, p2 ... (p1 is its Id; unset pN are 0),
                    // sharing global variables as enq does
                    var parameters = new Dictionary<string, QValue>();
                    foreach (var (name, expr) in r.Parameters)
                        if (name.Length == 2 && name[0] == 'p' && char.IsDigit(name[1])) parameters[name] = Eval(expr, procId);
                    if (!parameters.TryGetValue("p1", out var p1) || !p1.TryNumber(out double target) || p1.IsBad || target == 0)
                    {
                        Warn(procId, r.Line, $"run \"{program}\" without a procedure (p1); skipped");
                        break;
                    }
                    int id = (int)Math.Abs(target);
                    // RUNQ with p3=1 compiles the procedure (as the Compile menu item does) without running it
                    if (program == "RUNQ" && parameters.TryGetValue("p3", out var p3) && p3.TryNumber(out double mode) && mode == 1)
                    {
                        if (host.CompileError(id) is string error) Warn(procId, r.Line, $"compiling procedure {id}: {error}");
                        break;
                    }
                    // it runs as a program of its own, so its exit returns here rather than ending the caller
                    try { Call(id, procId, r.Line, parameters); }
                    catch (ExitSignal) { }
                }
                else if (program == "UPDT") ReadUpdateFile(procId, r.Line);
                else Warn(procId, r.Line, $"run \"{program}\" (a Proton program) is not supported; skipped");
                break;
            }

            case IndexStmt ix when !ix.Close:
            {
                string name = Eval(ix.Name!, procId).ToString().Trim();
                int entity = host.CurrentEntity;
                if (name.Length == 0 || entity <= 0) break;
                if (!_lists.TryGetValue(name, out var list)) _lists[name] = list = [];
                if (!list.Contains(entity)) list.Add(entity);
                break;
            }

            case IndexStmt:
                break;   // index close: the list stays available to select index

            case SortStmt so:
                Sort(so, procId);
                break;

            case ReadStmt rd:
                // files (open/read) aren't supported: every read finds the end of the file, so
                // while not bad($line) loops end at once
                Warn(procId, rd.Line, "files aren't supported; read gives end of file (bad)");
                Assign(rd.Target, QValue.Bad, procId);
                break;

            case UnsupportedStmt u:
                Warn(procId, u.Line, $"'{u.Keyword}' is not supported yet; skipped");
                break;
        }
    }

    private void Scan(ScanStmt s, int procId)
    {
        int attr = AttributeId(s.Attribute, procId);
        var order = RowsInRange(AttributeValues(attr), s.From, s.To, procId, s.Line);
        bool hadRow = _scanRows.TryGetValue(attr, out int outerRow);
        try
        {
            foreach (int seq in order)
            {
                Step(procId, s.Line);
                _scanRows[attr] = seq;
                if (s.Variable is not null) Assign(s.Variable, QValue.Number(seq), procId);
                Exec(s.Body, procId);
            }
        }
        catch (BreakSignal) { }
        finally
        {
            if (hadRow) _scanRows[attr] = outerRow; else _scanRows.Remove(attr);
        }
    }

    /// <summary>
    /// The rows (seqs) of an attribute's values that lie between two bounds, in the order from → to:
    /// element bounds pick by seq (seq 1 is the latest row), value bounds by the row's value (a date).
    /// Without both bounds, every row, latest first. Shared by scan and report tabular.
    /// </summary>
    private List<int> RowsInRange(IReadOnlyDictionary<int, QValue> values, ScanBound? from, ScanBound? to, int procId, int line)
    {
        IEnumerable<int> seqs = values.Keys.Order();
        bool ascending = true;   // seq 1 is the latest row, so ascending = latest to earliest

        if (from is not null && to is not null)
        {
            if (from.Kind == ScanBoundKind.Element || to.Kind == ScanBoundKind.Element)
            {
                int max = values.Count == 0 ? 0 : values.Keys.Max();
                double ElementOf(ScanBound b) => b.Kind switch
                {
                    ScanBoundKind.Latest => 1,
                    ScanBoundKind.Earliest => max,
                    _ => Number(Eval(b.Value!, procId), procId, line),
                };
                double a = ElementOf(from), z = ElementOf(to);
                ascending = a <= z;
                seqs = seqs.Where(q => q >= Math.Min(a, z) && q <= Math.Max(a, z));
            }
            else
            {
                double KeyOf(ScanBound b) => b.Kind switch
                {
                    ScanBoundKind.Earliest => double.NegativeInfinity,
                    ScanBoundKind.Latest => double.PositiveInfinity,
                    _ => Number(Eval(b.Value!, procId), procId, line),
                };
                double a = KeyOf(from), z = KeyOf(to);
                ascending = a >= z;   // from a later date to an earlier one = latest rows first
                bool bounded = from.Kind == ScanBoundKind.Value || to.Kind == ScanBoundKind.Value;
                if (bounded)
                {
                    double lo = Math.Min(a, z), hi = Math.Max(a, z);
                    seqs = seqs.Where(q => values[q].TryNumber(out double k) && k >= lo && k <= hi);
                }
            }
        }
        return (ascending ? seqs : seqs.Reverse()).ToList();
    }

    // ---- select / sort --------------------------------------------------------------------

    private void Select(SelectStmt s, int procId)
    {
        int entityType = s.EntityType is null ? 0 : Column(s.EntityType, procId) ?? 0;
        IReadOnlyList<int> entities;
        switch (s.Kind)
        {
            case SelectKind.All:
                entities = host.AllEntities(entityType);
                break;
            case SelectKind.Subject:
            {
                var found = new List<int>();
                foreach (var arg in s.Args)
                {
                    string spec = Eval(arg, procId).ToString().Trim();
                    if (spec.Length == 0) continue;
                    foreach (int e in host.FindEntities(entityType, spec))
                        if (!found.Contains(e)) found.Add(e);
                }
                entities = found;
                break;
            }
            case SelectKind.NamedIndex:
            {
                string name = Eval(s.Args[0], procId).ToString().Trim();
                if (_lists.TryGetValue(name, out var list)) entities = [.. list];   // a copy: the body may add to it
                else
                {
                    Warn(procId, s.Line, $"index '{name}' was not created in this run (Proton's saved indexes aren't available); nothing selected");
                    entities = [];
                }
                break;
            }
            default:
                entities = Column(s.Args[0], procId) is int indexType ? host.IndexEntities(indexType) : [];
                break;
        }

        if (s.Body is null)
        {
            // select without do: the first match becomes the current entity
            if (entities.Count > 0) host.CurrentEntity = entities[0];
            else Warn(procId, s.Line, "select found nothing; the current entity is unchanged");
            return;
        }

        int saved = host.CurrentEntity;
        var savedRows = new Dictionary<int, int>(_scanRows);   // an outer scan's rows belong to the outer entity
        host.BeginSelect(entities);
        try
        {
            foreach (int entity in entities)
            {
                Step(procId, s.Line);
                host.CurrentEntity = entity;
                _scanRows.Clear();
                Exec(s.Body, procId);
            }
        }
        catch (BreakSignal) { }
        finally
        {
            host.CurrentEntity = saved;
            _scanRows.Clear();
            foreach (var (k, v) in savedRows) _scanRows[k] = v;
        }
    }

    /// <summary>sort name by key and key ...: orders a named list by each entity's key values.</summary>
    private void Sort(SortStmt s, int procId)
    {
        string name = Eval(s.Name, procId).ToString().Trim();
        if (!_lists.TryGetValue(name, out var list))
        {
            Warn(procId, s.Line, $"index '{name}' was not created in this run; nothing to sort");
            return;
        }
        int saved = host.CurrentEntity;
        var savedRows = new Dictionary<int, int>(_scanRows);   // an outer scan's rows belong to the outer entity
        var keyed = new List<(int Entity, QValue[] Keys)>(list.Count);
        host.BeginSelect(list);
        try
        {
            foreach (int entity in list)
            {
                Step(procId, s.Line);
                host.CurrentEntity = entity;
                _scanRows.Clear();
                keyed.Add((entity, [.. s.Keys.Select(k => Eval(k, procId))]));
            }
        }
        finally
        {
            host.CurrentEntity = saved;
            _scanRows.Clear();
            foreach (var (k, v) in savedRows) _scanRows[k] = v;
        }
        keyed.Sort((a, b) =>
        {
            for (int i = 0; i < a.Keys.Length; i++)
            {
                // values that can't be compared (missing, mixed types) are ordered by their text
                int c = QValue.Compare(a.Keys[i], b.Keys[i])
                        ?? string.Compare(a.Keys[i].ToString(), b.Keys[i].ToString(), StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
            }
            return 0;
        });
        list.Clear();
        list.AddRange(keyed.Select(k => k.Entity));
    }

    // ---- type / report -------------------------------------------------------------------

    /// <summary>The cursor and text operations shared by the screen and a report.</summary>
    private interface ITextTarget
    {
        int X { get; set; }
        int Y { get; set; }
        void Write(string text);
        void NewLine();
    }

    private sealed class ScreenTarget(ScreenOutput s) : ITextTarget
    {
        public int X { get => s.X; set => s.X = value; }
        public int Y { get => s.Y; set => s.Y = value; }
        public void Write(string text) => s.Write(text);
        public void NewLine() => s.NewLine();
    }

    private sealed class ReportTarget(ReportDocument d) : ITextTarget
    {
        public int X { get => d.X; set => d.X = value; }
        public int Y { get => d.Y; set => d.Y = value; }
        public void Write(string text) => d.Write(text);
        public void NewLine() => d.NewLine();
    }

    private void WriteOutput(OutputStmt o, int procId)
    {
        // report *n, ...: the channel applies to this statement only
        int channel = 0;
        foreach (var c in o.Items.OfType<ChannelItem>())
            channel = Column(c.Channel, procId) ?? 0;

        ScreenOutput screen = Output.Screen;
        ReportDocument? doc = o.Report ? Output.Report(channel) : null;
        ITextTarget target = doc is null ? new ScreenTarget(screen) : new ReportTarget(doc);
        int width = doc?.Width ?? ScreenOutput.Width;

        foreach (var item in o.Items)
        {
            switch (item)
            {
                case ChannelItem:
                    break;

                case ValueItem v:
                    target.Write(Eval(v.Value, procId).ToString());
                    break;

                case PositionItem p:
                {
                    if (Column(p.Value, procId) is int n)
                    {
                        if (p.Axis == 'x') target.X = n; else target.Y = n;
                    }
                    break;
                }

                case TabItem t:
                    if (Column(t.Column, procId) is int col) target.X = col;
                    break;

                case SettingItem s when s.Name is "static" or "screen":
                    // report static n / report screen n: view n's single row (seq 1)
                    WriteView(target, s.Value, null, null, single: true, procId, s.Line);
                    break;

                case SettingItem s when doc is not null:
                {
                    QValue value = Eval(s.Value, procId);
                    switch (s.Name)
                    {
                        case "width": if (value.TryNumber(out double w) && w > 0) doc.Width = width = (int)w; break;
                        case "title": doc.Title = value.ToString(); break;
                        case "file": doc.File = value.ToString(); break;
                        default: Warn(procId, s.Line, $"report {s.Name} is not supported yet; skipped"); break;
                    }
                    break;
                }

                case SettingItem s:
                    Warn(procId, s.Line, $"type {s.Name} is not supported; skipped");
                    break;

                case TabularItem t:
                    // report tabular n [from a to b | only a]: view n's rows in that range
                    WriteView(target, t.View, t.From, t.To, single: false, procId, t.Line);
                    break;

                case WordItem w:
                    switch (w.Word)
                    {
                        case "nl": case "newline": target.NewLine(); break;
                        case "sep": case "separator":
                            if (target.X > 0) target.NewLine();
                            target.Write(new string('-', width));
                            target.NewLine();
                            break;
                        case "clear": if (doc is null) screen.Clear(); break;
                        case "ceol": if (doc is null) screen.ClearToEndOfLine(); break;
                        case "fgnd": if (doc is null) screen.Bright = true; break;
                        case "bgnd": if (doc is null) screen.Bright = false; break;
                        case "end": if (doc is not null) doc.Closed = true; break;
                        case "notitle": if (doc is not null) doc.NoTitle = true; break;
                        case "idline":
                            // the view already shows the ID line; a report gets it written on the current line
                            if (doc is not null)
                            {
                                int x0 = doc.X;
                                foreach (var (x, text) in host.IdLine())
                                {
                                    doc.X = x0 + x;
                                    doc.Write(text);
                                }
                            }
                            break;
                        case "patient": target.Write(host.CurrentEntity.ToString()); break;
                        case "index": case "ctrl": case "bell": break;
                        default: Warn(procId, w.Line, $"{(o.Report ? "report" : "type")} {w.Word} is not supported yet; skipped"); break;
                    }
                    break;
            }
        }
    }

    // views printed inside calculated attributes of views being printed: a limit, so a view can't print itself forever
    [ThreadStatic] private static int _viewDepth;

    /// <summary>
    /// Prints a view for the current entity, as Proton lays it out on screen: its captions and its
    /// attributes' values at their columns, starting on the cursor's line (the next line if it has
    /// text). single: row 1 only (report static/screen). Otherwise (report tabular/trform) the rows in
    /// from..to, picked by seq (element bounds) or by the view's date attribute (date bounds), each
    /// below the last as on a tabular screen. Captions are printed once. The cursor ends on the line after.
    /// </summary>
    private void WriteView(ITextTarget target, Expr viewExpr, ScanBound? from, ScanBound? to, bool single, int procId, int line)
    {
        if (Column(viewExpr, procId) is not int viewId || viewId <= 0) return;
        if (host.View(viewId) is not QuarkView view)
        {
            Warn(procId, line, $"view {viewId} not found; nothing printed");
            return;
        }

        List<int> rows;
        if (single) rows = [1];
        else
        {
            // a dated view's rows are its date attribute's; otherwise the rows its attributes have values in
            IReadOnlyDictionary<int, QValue> keys;
            if (view.DateAttributeId > 0) keys = AttributeValues(view.DateAttributeId);
            else
            {
                var seqs = new Dictionary<int, QValue>();
                foreach (var f in view.Fields.Where(f => f.Quark == 0))
                    foreach (int seq in AttributeValues(f.AttributeId).Keys) seqs[seq] = QValue.Empty;
                keys = seqs;
                if (from?.Kind == ScanBoundKind.Value || to?.Kind == ScanBoundKind.Value)
                    Warn(procId, line, $"view {viewId} has no date attribute, so its rows can't be picked by date");
            }
            rows = RowsInRange(keys, from, to, procId, line);
        }

        int baseY = target.X > 0 ? target.Y + 1 : target.Y;
        int last = baseY - 1;

        void Put(int y, int x, string text)
        {
            if (text.Length == 0) return;
            target.Y = y;
            target.X = x;
            target.Write(text);
            last = Math.Max(last, y);
        }

        QuarkRun? calculator = null;   // one run for the view's calculated attributes, sharing its globals
        string Text(QuarkViewField f, int seq)
        {
            QValue value;
            if (f.Quark == 0) value = AttributeValues(f.AttributeId).GetValueOrDefault(seq) ?? QValue.Empty;
            else if (_viewDepth >= 3) value = QValue.Empty;
            else
            {
                calculator ??= new QuarkRun(host);
                _viewDepth++;
                try { value = calculator.Calculate(f.Quark, f.AttributeId, seq); }
                catch (QuarkRuntimeException) { value = QValue.Bad; }
                finally { _viewDepth--; }
            }
            return ViewText(value, f);
        }

        // lines are relative to the view's top line, so the view keeps its shape
        int fieldTop = view.Fields.Count > 0 ? view.Fields.Min(f => f.Y) : 0;
        int captionTop = view.Captions.Count > 0 ? view.Captions.Min(c => c.Y) : fieldTop;

        if (single)
        {
            int top = Math.Min(fieldTop, captionTop);
            foreach (var c in view.Captions) Put(baseY + c.Y - top, c.X, c.Text);
            foreach (var f in view.Fields) Put(baseY + f.Y - top, f.X, Text(f, 1));
        }
        else
        {
            // a tabular view: its rows repeat on the NRows lines from the first attribute's line (the band).
            // Attributes below the band show more of the selected row on screen (a drug's route, doctor ...):
            // printed, they go on the line(s) after each row, with their captions after the headings.
            int band = Math.Max(view.NRows, 1);
            var rowFields = view.Fields.Where(f => f.Y < fieldTop + band).ToList();
            var detailFields = view.Fields.Where(f => f.Y >= fieldTop + band).ToList();
            int rowHeight = rowFields.Count > 0 ? rowFields.Max(f => f.Y) - fieldTop + 1 : 0;
            int detailTop = detailFields.Count > 0 ? detailFields.Min(f => f.Y) : 0;
            int detailHeight = detailFields.Count > 0 ? detailFields.Max(f => f.Y) - detailTop + 1 : 0;

            var headings = view.Captions.Where(c => c.Y < fieldTop).ToList();
            var bandCaptions = view.Captions.Where(c => c.Y >= fieldTop && c.Y < fieldTop + band).ToList();
            var detailCaptions = view.Captions.Where(c => c.Y >= fieldTop + band).ToList();

            int y = baseY;
            if (headings.Count > 0)
            {
                foreach (var c in headings) Put(baseY + c.Y - captionTop, c.X, c.Text);
                y = baseY + fieldTop - captionTop;
            }
            if (detailCaptions.Count > 0)
            {
                int top = detailCaptions.Min(c => c.Y);
                foreach (var c in detailCaptions) Put(y + c.Y - top, c.X, c.Text);
                y += detailCaptions.Max(c => c.Y) - top + 1;
            }
            foreach (var c in bandCaptions) Put(y + c.Y - fieldTop, c.X, c.Text);

            foreach (int seq in rows)
            {
                Step(procId, line);
                foreach (var f in rowFields) Put(y + f.Y - fieldTop, f.X, Text(f, seq));
                y += rowHeight;
                foreach (var f in detailFields) Put(y + f.Y - detailTop, f.X, Text(f, seq));
                y += detailHeight;
            }
            last = Math.Max(last, y - 1);
        }
        target.Y = last + 1;
        target.X = 0;
    }

    /// <summary>A value as a view shows it: dates and times in the attribute's format (dd.MM.yy without one), cut to its display length.</summary>
    private static string ViewText(QValue v, QuarkViewField f)
    {
        if (v.IsBad || v.IsEmpty) return "";
        string text = v.ToString();
        if (f.Format is not null)
        {
            try
            {
                if (v.Kind == QKind.Date) text = v.AsDateOnly().ToString(f.Format, System.Globalization.CultureInfo.InvariantCulture);
                else if (v.Kind == QKind.Time) text = new TimeOnly((int)v.Num / 60 % 24, (int)v.Num % 60).ToString(f.Format, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (FormatException) { }
        }
        text = text.TrimEnd();
        return f.Length > 0 && text.Length > f.Length ? text[..f.Length] : text;
    }

    /// <summary>A position, column or channel: a whole number from 0, or null (with a warning) if the value isn't a number.</summary>
    private int? Column(Expr e, int procId)
    {
        QValue v = Eval(e, procId);
        if (v.TryNumber(out double n) && !v.IsBad && !v.IsEmpty) return Math.Max(0, (int)n);
        Warn(procId, e.Line, $"'{v}' is not a number; position ignored");
        return null;
    }

    private void Assign(Expr target, QValue value, int procId)
    {
        switch (target)
        {
            case VariableExpr v:
                var variable = FindVariable(v.Name, create: true)!;
                if (v.Index is null) variable.Value = value;
                else (variable.Elements ??= [])[Eval(v.Index, procId).ToString()] = value;
                break;
            case AttributeExpr a:
                _assigned[(host.CurrentEntity, AttributeId(a, procId), Seq(a, procId))] = value;
                break;
            default:
                throw new QuarkRuntimeException(procId, target.Line, "can't assign to this");
        }
    }

    // ---- expressions -------------------------------------------------------------------

    private QValue Eval(Expr expr, int procId)
    {
        switch (expr)
        {
            case LiteralExpr l:
                return l.Value;

            case VariableExpr v:
                if (FindVariable(v.Name, create: false) is not Variable variable) return QValue.Empty;
                if (v.Index is null) return variable.Value;
                return variable.Elements?.GetValueOrDefault(Eval(v.Index, procId).ToString()) ?? QValue.Empty;

            case AttributeExpr a:
            {
                int id = AttributeId(a, procId);
                return id == 0 ? QValue.Empty : AttributeValues(id).GetValueOrDefault(Seq(a, procId)) ?? QValue.Empty;
            }

            case WordExpr w:
                return Word(w, procId);

            case CallExpr c:
                return Call(c, procId);

            case UnaryExpr u:
            {
                QValue x = Eval(u.Operand, procId);
                return u.Op switch
                {
                    "not" => QValue.Bool(!x.IsTrue),
                    "-" => x.TryNumber(out double n) && !x.IsBad && !x.IsEmpty ? QValue.Number(-n) : QValue.Bad,
                    _ => x,
                };
            }

            case BinaryExpr b:
                return Binary(b, procId);

            case FormatExpr f:
            {
                QValue spec = Eval(f.Spec, procId);
                return Eval(f.Value, procId).Format(spec.ToString());
            }

            default:
                throw new QuarkRuntimeException(procId, expr.Line, "unknown expression");
        }
    }

    private QValue Binary(BinaryExpr b, int procId)
    {
        if (b.Op == "and") return QValue.Bool(Eval(b.Left, procId).IsTrue && Eval(b.Right, procId).IsTrue);
        if (b.Op == "or") return QValue.Bool(Eval(b.Left, procId).IsTrue || Eval(b.Right, procId).IsTrue);

        QValue l = Eval(b.Left, procId), r = Eval(b.Right, procId);
        switch (b.Op)
        {
            case "=": return QValue.Bool(QValue.Compare(l, r) == 0);
            case "<>": return QValue.Bool(QValue.Compare(l, r) is not 0);
            case "<": return QValue.Bool(QValue.Compare(l, r) < 0);
            case ">": return QValue.Bool(QValue.Compare(l, r) > 0);
            case "<=": return QValue.Bool(QValue.Compare(l, r) <= 0);
            case ">=": return QValue.Bool(QValue.Compare(l, r) >= 0);
        }

        // arithmetic: a missing or bad operand gives bad, so calculations from missing data show nothing
        if (l.IsBad || r.IsBad || l.IsEmpty || r.IsEmpty) return QValue.Bad;
        bool lNum = l.TryNumber(out double x), rNum = r.TryNumber(out double y);
        if (!lNum || !rNum)
        {
            return b.Op == "+" ? QValue.Text(l.ToString() + r.ToString()) : QValue.Bad;
        }

        switch (b.Op)
        {
            case "+":
                if (l.Kind == QKind.Date && r.Kind != QKind.Date) return QValue.Date(x + y);
                if (r.Kind == QKind.Date && l.Kind != QKind.Date) return QValue.Date(x + y);
                if (l.Kind == QKind.Time && r.Kind != QKind.Time) return QValue.Time(x + y);
                return QValue.Number(x + y);
            case "-":
                if (l.Kind == QKind.Date && r.Kind != QKind.Date) return QValue.Date(x - y);
                if (l.Kind == QKind.Time && r.Kind != QKind.Time) return QValue.Time(x - y);
                return QValue.Number(x - y);
            case "*": return QValue.Number(x * y);
            case "/": return y == 0 ? QValue.Bad : QValue.Number(x / y);
            case "mod": return y == 0 ? QValue.Bad : QValue.Number(Math.Truncate(x) % Math.Truncate(y));
            case "div": return y == 0 ? QValue.Bad : QValue.Number(Math.Truncate(Math.Truncate(x) / Math.Truncate(y)));
            case "^":
            {
                double p = Math.Pow(x, y);
                return double.IsFinite(p) ? QValue.Number(p) : QValue.Bad;
            }
        }
        throw new QuarkRuntimeException(procId, b.Line, $"unknown operator {b.Op}");
    }

    private QValue Word(WordExpr w, int procId)
    {
        switch (w.Word)
        {
            case "today": return QValue.Date(DateOnly.FromDateTime(DateTime.Today));
            case "now": return QValue.Time(DateTime.Now.Hour * 60 + DateTime.Now.Minute);
            case "earliest": return QValue.Date(QValue.Earliest);
            case "latest": return QValue.Date(QValue.Latest);
            case "true": return QValue.True;
            case "false": return QValue.False;
            case "patient": return QValue.Number(host.CurrentEntity);   // the current entity's Id (0: none selected)
            case "uno" when SessionNumber > 0: return QValue.Number(SessionNumber);
        }
        if (RunParameters is { } parameters && w.Word.Length == 2 && w.Word[0] == 'p' && char.IsDigit(w.Word[1]))
            return parameters.TryGetValue(w.Word, out var p) ? p : QValue.Number(0);
        if (host.Word(w.Word) is QValue v) return v;
        Warn(procId, w.Line, $"unknown word '{w.Word}'");
        return QValue.Empty;
    }

    private QValue Call(CallExpr c, int procId)
    {
        // procedures and functions defined in the procedure's own source come before the built-in ones
        if (FindLocal(c.Function) is LocalProcedure local) return CallLocal(local, c.Args, procId, c.Line);

        // elements(var(n)) / entries(var(n)): number of rows of an attribute, so its argument is not evaluated as a value
        if (c.Function is "elements" or "entries" && c.Args is [AttributeExpr attr])
        {
            var values = AttributeValues(AttributeId(attr, procId));
            return QValue.Number(values.Count == 0 ? 0 : values.Keys.Max());
        }

        // dseg(text, separator, $array [, flags]): splits text at each separator into $array[1], $array[2] ...
        // (replacing its elements) and returns the number of parts. The array is written, so it isn't evaluated.
        if (c.Function == "dseg" && c.Args.Count >= 3 && c.Args[2] is VariableExpr { Index: null } array)
        {
            string text = Eval(c.Args[0], procId).ToString();
            string separator = Eval(c.Args[1], procId).ToString();
            if (c.Args.Count > 3) Warn(procId, c.Line, "dseg flags aren't known yet; ignored");
            string[] parts = text.Length == 0 ? [] : separator.Length == 0 ? [text] : text.Split(separator);
            var variable = FindVariable(array.Name, create: true)!;
            variable.Elements = [];
            for (int i = 0; i < parts.Length; i++) variable.Elements[(i + 1).ToString()] = QValue.Text(parts[i]);
            return QValue.Number(parts.Length);
        }

        var args = c.Args.Select(a => Eval(a, procId)).ToList();
        QValue Arg(int i) => i < args.Count ? args[i] : QValue.Empty;

        switch (c.Function)
        {
            case "real": return Arg(0).IsBad ? QValue.Bad : Arg(0).ToNumber();
            case "int":
            {
                QValue n = Arg(0).ToNumber();
                return n.IsBad ? n : QValue.Number(Math.Truncate(n.Num));
            }
            case "text": return Arg(0).IsBad ? QValue.Bad : QValue.Text(Arg(0).ToString());
            case "date": return args.Count == 0 ? Word(new WordExpr("today", c.Line), procId) : Arg(0).ToDate();
            case "bad": return QValue.Bool(Arg(0).IsBad);
            case "eq":
            case "equal":
                // equal(x, a, b ...): x matches any of a, b ...; * and ? are wildcards in text
                return QValue.Bool(args.Skip(1).Any(p => Matches(Arg(0), p)));
            case "yes":
            {
                string? answer = NextAnswer("yes", Arg(0).ToString(), procId, c.Line);
                return QValue.Bool(answer is not null && answer.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase));
            }
            case "prompt":
                return QValue.Text(NextAnswer("prompt", Arg(0).ToString(), procId, c.Line) ?? "");
            case "con": return QValue.Text(string.Concat(args.Select(a => a.ToString())));
            case "pos":
            {
                // pos(text, part): position of part in text, from 1; 0 if it isn't there
                string part = Arg(1).ToString();
                return QValue.Number(part.Length == 0 ? 0 : Arg(0).ToString().IndexOf(part, StringComparison.Ordinal) + 1);
            }
            case "sub":
            case "subscript":
            {
                // sub(x, a, b ...): position of x in the list a, b ... (from 1); 0 if it isn't there
                for (int i = 1; i < args.Count; i++)
                    if (QValue.Compare(Arg(0), args[i]) == 0) return QValue.Number(i);
                return QValue.Number(0);
            }
            case "code":
                // code(x): a lookup's Id
                return Arg(0).Kind switch
                {
                    QKind.Lookup => QValue.Number(Arg(0).Num),
                    QKind.Number => Arg(0),
                    QKind.Empty => QValue.Empty,
                    _ => QValue.Bad,
                };
            case "time":
                return ToTime(Arg(0));
            case "len": return QValue.Number(Arg(0).ToString().Length);
            case "seg":
            {
                // seg(text, from, to): the characters at positions from to to (from 1, both included);
                // without to, from there to the end. seg($line,3,6) is 4 characters; seg($s,$i,$i) is one.
                string s = Arg(0).ToString();
                int start = (int)Number(Arg(1), procId, c.Line) - 1;
                int length = args.Count > 2 ? (int)Number(Arg(2), procId, c.Line) - start : s.Length;
                if (start < 0) { length += start; start = 0; }
                if (start >= s.Length || length <= 0) return QValue.Text("");
                return QValue.Text(s.Substring(start, Math.Min(length, s.Length - start)));
            }
            case "log":
            case "sqrt":
            case "exp":
            case "abs":
            {
                QValue n = Arg(0).ToNumber();
                if (n.IsBad || Arg(0).IsEmpty) return QValue.Bad;
                return c.Function switch
                {
                    "log" => n.Num > 0 ? QValue.Number(Math.Log(n.Num)) : QValue.Bad,   // natural log assumed
                    "sqrt" => n.Num >= 0 ? QValue.Number(Math.Sqrt(n.Num)) : QValue.Bad,
                    "exp" => QValue.Number(Math.Exp(n.Num)),
                    _ => QValue.Number(Math.Abs(n.Num)),
                };
            }
        }

        if (host.CallFunction(c.Function, args) is QValue result) return result;
        Warn(procId, c.Line, $"'{c.Function}' is not defined in this procedure or not supported yet; result is bad");
        return QValue.Bad;
    }

    // ---- helpers -------------------------------------------------------------------------

    /// <summary>
    /// time(x): a time from text such as "0940", "940", "9:40" or "09.40" (or a number hhmm), shown
    /// as hh:mm (time(seg($line,3,6))%5 = "09:40"). Bad if it isn't a valid time, like date("").
    /// </summary>
    private static QValue ToTime(QValue v)
    {
        if (v.Kind == QKind.Time) return v;
        if (v.IsBad || v.IsEmpty) return QValue.Bad;
        string s = v.Kind == QKind.Number ? ((long)v.Num).ToString(System.Globalization.CultureInfo.InvariantCulture) : v.ToString().Trim();
        int hours, minutes;
        var parts = s.Split(':', '.');
        if (parts.Length == 2 && int.TryParse(parts[0], out hours) && int.TryParse(parts[1], out minutes)) { }
        else if (s.Length is >= 3 and <= 4 && s.All(char.IsDigit))
        {
            hours = int.Parse(s[..^2]);
            minutes = int.Parse(s[^2..]);
        }
        else return QValue.Bad;
        return hours is >= 0 and < 24 && minutes is >= 0 and < 60 ? QValue.Time(hours * 60 + minutes) : QValue.Bad;
    }

    /// <summary>
    /// The answer to the next question the procedure asks (prompt, yes, or a patient selection).
    /// Answers come in the order the questions are asked; the first unanswered one stops the run so
    /// the caller can ask it. Without answers (calculated attributes) questions can't be asked: null.
    /// </summary>
    private string? NextAnswer(string kind, string question, int procId, int line)
    {
        if (Answers is null)
        {
            Warn(procId, line, $"{kind} \"{question}\" can't be asked here; no answer");
            return null;
        }
        if (_answered >= Answers.Count) throw new QuarkInputNeeded(kind, question);
        return Answers[_answered++];
    }

    /// <summary>For equal(): text patterns with * or ? match case-insensitively; anything else compares as =.</summary>
    private static bool Matches(QValue value, QValue pattern)
    {
        if (pattern.Kind == QKind.Text && pattern.ToString() is string p && (p.Contains('*') || p.Contains('?')))
        {
            string regex = "^" + System.Text.RegularExpressions.Regex.Escape(p.TrimEnd()).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(value.ToString().TrimEnd(), regex,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
        }
        return QValue.Compare(value, pattern) == 0;
    }

    private int AttributeId(AttributeExpr a, int procId)
    {
        if (a.Name is not null)
        {
            if (host.AttributeId(a.Name) is int id) return id;
            Warn(procId, a.Line, $"unknown attribute '{a.Name}'");
            return 0;
        }
        return (int)Number(Eval(a.Id!, procId), procId, a.Line);
    }

    private int Seq(AttributeExpr a, int procId)
    {
        if (a.Seq is not null) return (int)Number(Eval(a.Seq, procId), procId, a.Line);
        // no [seq]: the row being scanned for this attribute, otherwise row 1
        return _scanRows.GetValueOrDefault(AttributeId(a, procId), 1);
    }

    /// <summary>An attribute's values, including any assigned during this run.</summary>
    private IReadOnlyDictionary<int, QValue> AttributeValues(int attributeId)
    {
        var stored = attributeId == 0 ? new Dictionary<int, QValue>() : host.Values(attributeId);
        int entity = host.CurrentEntity;
        if (!_assigned.Keys.Any(k => k.Entity == entity && k.Attribute == attributeId)) return stored;
        var merged = new Dictionary<int, QValue>(stored);
        foreach (var ((ent, attr, seq), value) in _assigned)
        {
            if (ent == entity && attr == attributeId) merged[seq] = value;
        }
        return merged;
    }

    private static double Number(QValue v, int procId, int line)
    {
        if (v.TryNumber(out double n) && !v.IsBad) return n;
        throw new QuarkRuntimeException(procId, line, $"'{v}' is not a number");
    }

    /// <summary>
    /// run "UPDT": Proton imported an update file (UNO.upd or update.dat) written by report statements.
    /// Here the file is never written: its lines are read from the report and become Output.Updates.
    /// Records: 02 header (ignored); 03aaaaa value: the entity whose attribute a is value; 04aaaaa value:
    /// carry on only if the entity's attribute a is value; 05aaaaa value: set attribute a (row 1);
    /// 06ttttt: start a new row in table t; 07aaaaa value: insert a new value of attribute a (in that row); 98 text: another
    /// line of the previous 07 value. 08 and 10 aren't supported yet: their group is skipped.
    /// </summary>
    private void ReadUpdateFile(int procId, int line)
    {
        var file = Output.Reports.LastOrDefault(d => d.File is string f &&
                       (f.Trim().EndsWith(".upd", StringComparison.OrdinalIgnoreCase) || f.Trim().Equals("update.dat", StringComparison.OrdinalIgnoreCase)))
                   ?? Output.Reports.LastOrDefault(d => d.File is not null);
        if (file is null)
        {
            Warn(procId, line, "run \"UPDT\": no update file was written (report file ...); nothing to update");
            return;
        }
        Output.Reports.Remove(file);   // it was input for UPDT, not a report to show

        int entity = host.CurrentEntity, table = 0, newRow = 0;
        bool skipping = false;          // after a failed 03/04 (until the next 03) or an unsupported group
        PendingUpdate? last = null;     // the 07 value that 98 lines continue
        int Attribute(string record) => record.Length >= 7 && int.TryParse(record.AsSpan(2, 5), out int a) ? a : 0;
        string Value(string record) => record.Length > 7 ? record[7..].Trim() : "";

        foreach (string record in file.Lines)
        {
            if (record.Length < 2) continue;
            string code = record[..2];
            if (code == "98")
            {
                if (!skipping && last is not null)
                {
                    int i = Output.Updates.LastIndexOf(last);
                    last = last with { Value = last.Value.Length == 0 ? record[2..].TrimEnd() : last.Value + "\n" + record[2..].TrimEnd() };
                    Output.Updates[i] = last;
                }
                continue;
            }
            last = null;
            switch (code)
            {
                case "02":
                    break;
                case "03":
                {
                    skipping = false;
                    table = 0;
                    var found = host.EntitiesWithValue(Attribute(record), Value(record));
                    if (found.Count == 1) entity = found[0];
                    else
                    {
                        Warn(procId, line, $"run \"UPDT\": {(found.Count == 0 ? "no" : "more than one")} entity with {Name(Attribute(record))} = '{Value(record)}'; its updates skipped");
                        skipping = true;
                    }
                    break;
                }
                case "04":
                {
                    if (skipping) break;
                    int saved = host.CurrentEntity;
                    host.CurrentEntity = entity;
                    string actual = AttributeValues(Attribute(record)).GetValueOrDefault(1, QValue.Empty).ToString().Trim();
                    host.CurrentEntity = saved;
                    if (!actual.Equals(Value(record), StringComparison.OrdinalIgnoreCase))
                    {
                        Warn(procId, line, $"run \"UPDT\": entity {entity} has {Name(Attribute(record))} = '{actual}', not '{Value(record)}'; its updates skipped");
                        skipping = true;
                    }
                    break;
                }
                case "05":
                    if (skipping || entity <= 0) break;
                    Output.Updates.Add(last = new PendingUpdate(entity, 0, 0, Attribute(record), Value(record)));
                    break;
                case "06":
                    if (skipping && table < 0) skipping = false;   // the end of an unsupported group
                    if (skipping || entity <= 0) break;
                    table = Attribute(record);
                    newRow++;
                    break;
                case "07":
                    if (skipping || entity <= 0) break;
                    // a new value in the row 06 started; without an 06, a new row of its own
                    Output.Updates.Add(last = new PendingUpdate(entity, Math.Max(table, 0), table > 0 ? newRow : ++newRow, Attribute(record), Value(record)));
                    break;
                default:
                    // 08 (delete a row?) and 10 (find a row?): not known well enough to apply; skip to the next 06 or 03
                    Warn(procId, line, $"run \"UPDT\": record {code} is not supported yet; its group skipped");
                    if (!skipping) { skipping = true; table = -1; }
                    break;
            }
        }

        string Name(int attributeId) => host.AttributeName(attributeId) ?? $"item {attributeId}";
    }

    private void Warn(int procId, int line, string message)
    {
        if (_warned.Add((procId, line, message))) host.Warn(procId, line, message);
    }
}
