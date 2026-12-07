namespace Quark;

/// <summary>
/// What a Quark run needs from its surroundings: the current entity's values, attribute names,
/// other procedures, and somewhere to report problems. One host per run (e.g. per screen display).
/// </summary>
public interface IQuarkHost
{
    /// <summary>Attribute Id for a name such as "C1.CA" (case-insensitive), or null if unknown.</summary>
    int? AttributeId(string name);

    /// <summary>The current entity's values for an attribute, by seq (1 = latest row). Empty if none.</summary>
    IReadOnlyDictionary<int, QValue> Values(int attributeId);

    /// <summary>A parsed procedure by (positive) Id, or null if it doesn't exist or doesn't parse.</summary>
    Procedure? Procedure(int id);

    /// <summary>Why procedure id doesn't compile (missing, or the parse error), or null if it compiles. Used by run "RUNQ" p3=1.</summary>
    string? CompileError(int id) => Procedure(id) is null ? $"procedure {id} not found or doesn't parse" : null;

    /// <summary>Functions the interpreter doesn't implement itself (dbitem, ncode ...). Null if unknown.</summary>
    QValue? CallFunction(string name, IReadOnlyList<QValue> args) => null;

    /// <summary>Bare words other than the built-in ones (p1, p2, term ...). Null if unknown.</summary>
    QValue? Word(string word) => null;

    /// <summary>The entity whose values Values() returns. select changes it for each entity it visits.</summary>
    int CurrentEntity { get => 0; set { } }

    /// <summary>Entities for select: entityTypeId 0 means the current entity's type (else patients).</summary>
    IReadOnlyList<int> AllEntities(int entityTypeId) => [];

    /// <summary>Entities whose index term matches a subject spec such as "%UK" (prefix % = Status index) or "SMITH*".</summary>
    IReadOnlyList<int> FindEntities(int entityTypeId, string spec) => [];

    /// <summary>Entities in an index type, in term order (select using index n).</summary>
    IReadOnlyList<int> IndexEntities(int indexTypeId) => [];

    /// <summary>A select is about to visit these entities, so values can be fetched for several at once.</summary>
    void BeginSelect(IReadOnlyList<int> entities) { }

    /// <summary>The current entity's ID line: each value's text and its column. Used by report idline.</summary>
    IReadOnlyList<(int X, string Text)> IdLine() => [];

    /// <summary>Entities whose value of an attribute (row 1) is this text, ignoring case: run "UPDT" record 03.</summary>
    IReadOnlyList<int> EntitiesWithValue(int attributeId, string value) => [];

    /// <summary>An attribute's name (such as "ID.HNO") for messages, or null if unknown.</summary>
    string? AttributeName(int attributeId) => null;

    /// <summary>A view's layout, for report static/screen and report/type tabular/trform. Null if unknown.</summary>
    QuarkView? View(int viewId) => null;

    /// <summary>A problem that doesn't stop the run (unsupported statement, unknown function ...).</summary>
    void Warn(int procedureId, int line, string message);
}

/// <summary>A caption on a view, at screen column X, line Y.</summary>
public sealed record QuarkViewCaption(int X, int Y, string Text);

/// <summary>
/// An attribute on a view, at screen column X, line Y (a tabular view's first row). Length: its display
/// width (0 = unlimited); Format: a .NET date/time format; Quark: the procedure that calculates it (0 = stored).
/// </summary>
public sealed record QuarkViewField(int AttributeId, int X, int Y, int Length, string? Format, int Quark);

/// <summary>
/// A view's layout. DateAttributeId dates its rows (the table's date attribute, else its attributes'):
/// report tabular n from date a to date b picks rows by it. 0 = not dated.
/// </summary>
public sealed record QuarkView(int Id, int NRows, int DateAttributeId, IReadOnlyList<QuarkViewCaption> Captions, IReadOnlyList<QuarkViewField> Fields);
