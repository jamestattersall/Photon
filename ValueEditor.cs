using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using Serilog;

namespace Photon;

/// <summary>A value of one attribute in a row, as the page shows it (GetViewValues' text); LookupId for a lookup.</summary>
public record RowValue(short AttributeId, string? Text, int? LookupId = null);

/// <summary>
/// Save one row of a view's table. Seq is the row (1 = latest); 0 adds a row (dated tables only).
/// Values: the attributes to change (empty text clears one). Original: the row's values as the page
/// showed them, checked against the database so that a row changed (or moved) meanwhile isn't overwritten.
/// </summary>
public record SaveRowRequest(short ViewId, int EntityId, int Seq, List<RowValue> Values, List<RowValue>? Original);

public record DeleteRowRequest(short ViewId, int EntityId, int Seq, List<RowValue>? Original);

/// <summary>Ok, or why not (Conflict: the row has changed since it was shown). Seq: where the row is now.</summary>
public record RowResult(bool Ok, string Message, int Seq = 0, bool Conflict = false);

/// <summary>
/// Changes patient values (POST /SaveRow, /DeleteRow), one row of a view's table at a time, in a
/// transaction. A table's rows are numbered latest first by its date attribute (Seq 1 = latest),
/// for every attribute of the table, so adding a row or changing its date renumbers the rows.
/// Only attributes of the view's own table, not calculated (Quark), of a type the page can edit.
/// </summary>
public partial class ValueEditor(string connectionString)
{
    // every value table: a row's values are in these, whatever their type
    private static readonly string[] ValueTables =
        ["ValueTexts", "ValueNumbers", "ValueLookups", "ValueDates", "ValueTimes", "ValueLongTexts", "ValueEntities"];

    private static readonly HashSet<short> EditableTypes = [1, 2, 3, 4, 6, 7, 8];

    private sealed class ViewInfo
    {
        public short TableId { get; set; }
        public short NRows { get; set; }
        public short DateAttributeId { get; set; }
        public bool IsDated => DateAttributeId > 0;
    }

    private sealed class AttributeInfo
    {
        public short Id { get; set; }
        public required string Name { get; set; }
        public short DataTypeId { get; set; }
        public bool Calculated { get; set; }
    }

    private sealed class EditException(string message, bool conflict = false) : Exception(message)
    {
        public bool Conflict { get; } = conflict;
    }

    private const string ChangedMessage =
        "This row has been changed since it was shown (perhaps by someone else). It has been reloaded: please make the change again.";

    public async Task<RowResult> SaveRow(SaveRowRequest request, string user)
    {
        try
        {
            using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync();
            using var tx = cn.BeginTransaction();
            await LockEntity(cn, tx, request.EntityId);

            var view = await GetView(cn, tx, request.ViewId);
            var attributes = await GetAttributes(cn, tx, request.ViewId, view.TableId);

            int seq = request.Seq;
            bool isNew = seq == 0;
            if (!view.IsDated)
            {
                // a table without a date holds one row
                if (seq > 1) throw new EditException("This screen has only one row.");
                seq = 1;
                isNew = false;
            }
            if (seq < 0) throw new EditException("No such row.");

            if (!isNew)
            {
                var current = await CheckOriginal(cn, tx, request.ViewId, request.EntityId, seq, view, attributes, request.Original);
                if (view.IsDated && current.Count == 0) throw new EditException(ChangedMessage, conflict: true);
            }

            // parse everything first, so nothing is written unless every value is good
            var errors = new List<string>();
            var parsed = new List<(AttributeInfo Attribute, ParsedValue? Value)>();
            foreach (var v in request.Values)
            {
                if (!attributes.TryGetValue(v.AttributeId, out var a))
                    throw new EditException($"Attribute {v.AttributeId} can't be changed on this screen.");
                if (a.Calculated || !EditableTypes.Contains(a.DataTypeId))
                    throw new EditException($"{a.Name} can't be changed.");
                try
                {
                    parsed.Add((a, await Parse(cn, tx, a, v)));
                }
                catch (EditException ex)
                {
                    errors.Add($"{a.Name}: {ex.Message}");
                }
            }
            if (view.IsDated)
            {
                var date = parsed.FirstOrDefault(p => p.Attribute.Id == view.DateAttributeId);
                bool dateCleared = date.Attribute is not null && date.Value is null;
                if ((isNew && date.Value is null) || dateCleared) errors.Add("The date is required.");
            }
            if (errors.Count > 0) throw new EditException(string.Join(" ", errors));
            if (parsed.Count == 0) throw new EditException("Nothing to save.");

            if (isNew)
            {
                // a free row number after the last; renumbering then puts the row in date order
                seq = await cn.ExecuteScalarAsync<int>(
                    "SELECT ISNULL(MAX(Seq), 0) + 1 FROM (" + string.Join(" UNION ALL ", ValueTables.Select(t =>
                        $"SELECT Seq FROM {t} WHERE EntityId = @EntityId AND AttributeId IN (SELECT Id FROM Attributes WHERE TableId = @TableId)")) + ") s",
                    new { request.EntityId, view.TableId }, tx);
                if (seq > short.MaxValue) throw new EditException("This table has too many rows.");
            }

            foreach (var (a, value) in parsed) await Write(cn, tx, request.EntityId, a.Id, seq, value);

            int newSeq = view.IsDated ? await Renumber(cn, tx, request.EntityId, view, seq, isNew) : seq;
            tx.Commit();

            Log.Information("{User} {Action} row {Seq} (now {NewSeq}) of table {TableId} for entity {EntityId} on view {ViewId}: attributes {Attributes}",
                user, isNew ? "added" : "changed", isNew ? 0 : seq, newSeq, view.TableId, request.EntityId, request.ViewId,
                string.Join(",", parsed.Select(p => p.Attribute.Id)));
            return new RowResult(true, isNew ? "Row added." : "Row saved.", newSeq);
        }
        catch (EditException ex)
        {
            return new RowResult(false, ex.Message, request.Seq, ex.Conflict);
        }
    }

    public async Task<RowResult> DeleteRow(DeleteRowRequest request, string user)
    {
        try
        {
            using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync();
            using var tx = cn.BeginTransaction();
            await LockEntity(cn, tx, request.EntityId);

            var view = await GetView(cn, tx, request.ViewId);
            // the one row of an undated table holds values shown on other screens too: clear fields instead
            if (!view.IsDated) throw new EditException("Rows can only be deleted from screens with dated rows.");
            if (request.Seq < 1) throw new EditException("No such row.");
            var attributes = await GetAttributes(cn, tx, request.ViewId, view.TableId);
            var current = await CheckOriginal(cn, tx, request.ViewId, request.EntityId, request.Seq, view, attributes, request.Original);
            if (current.Count == 0) throw new EditException(ChangedMessage, conflict: true);

            // the whole row, including attributes of the table that this screen doesn't show; later rows move up
            foreach (string t in ValueTables)
            {
                await cn.ExecuteAsync($@"
DELETE FROM {t} WHERE EntityId = @EntityId AND Seq = @Seq AND AttributeId IN (SELECT Id FROM Attributes WHERE TableId = @TableId);
UPDATE {t} SET Seq = Seq - 1 WHERE EntityId = @EntityId AND Seq > @Seq AND AttributeId IN (SELECT Id FROM Attributes WHERE TableId = @TableId);",
                    new { request.EntityId, request.Seq, view.TableId }, tx);
            }
            tx.Commit();

            Log.Information("{User} deleted row {Seq} of table {TableId} for entity {EntityId} on view {ViewId}",
                user, request.Seq, view.TableId, request.EntityId, request.ViewId);
            return new RowResult(true, "Row deleted.", Math.Max(1, request.Seq - 1));
        }
        catch (EditException ex)
        {
            return new RowResult(false, ex.Message, request.Seq, ex.Conflict);
        }
    }

    // one edit at a time per entity, so rows aren't renumbered under another edit
    private static async Task LockEntity(SqlConnection cn, SqlTransaction tx, int entityId)
    {
        var p = new DynamicParameters();
        p.Add("@Resource", $"Photon.Entity.{entityId}");
        p.Add("@LockMode", "Exclusive");
        p.Add("@LockOwner", "Transaction");
        p.Add("@LockTimeout", 10000);
        p.Add("@Result", dbType: DbType.Int32, direction: ParameterDirection.ReturnValue);
        await cn.ExecuteAsync("sp_getapplock", p, tx, commandType: CommandType.StoredProcedure);
        if (p.Get<int>("@Result") < 0) throw new EditException("This patient is being changed by someone else: try again.");
    }

    private static async Task<ViewInfo> GetView(SqlConnection cn, SqlTransaction tx, short viewId) =>
        await cn.QuerySingleOrDefaultAsync<ViewInfo>(@"
SELECT v.TableId, v.NRows, t.DateAttributeId
FROM Views v INNER JOIN Tables t ON t.Id = v.TableId
WHERE v.Id = @ViewId", new { ViewId = viewId }, tx)
        ?? throw new EditException($"View {viewId} not found.");

    // the view's attributes in its own table: the ones a row edit may change (if not calculated)
    private static async Task<Dictionary<short, AttributeInfo>> GetAttributes(SqlConnection cn, SqlTransaction tx, short viewId, short tableId) =>
        (await cn.QueryAsync<AttributeInfo>(@"
SELECT DISTINCT a.Id, a.Name, a.DataTypeId, CAST(CASE WHEN ISNULL(a.Quark, 0) <> 0 THEN 1 ELSE 0 END AS bit) Calculated
FROM ViewAttributes va INNER JOIN Attributes a ON a.Id = va.AttributeId
WHERE va.ViewId = @ViewId AND a.TableId = @TableId", new { ViewId = viewId, TableId = tableId }, tx))
        .ToDictionary(a => a.Id);

    /// <summary>
    /// The row's values now, as GetViewValues gives them to the page; throws unless they are what the
    /// page showed (Original) for every attribute of the view's table.
    /// </summary>
    private static async Task<Dictionary<short, string>> CheckOriginal(SqlConnection cn, SqlTransaction tx, short viewId, int entityId, int seq,
        ViewInfo view, Dictionary<short, AttributeInfo> attributes, List<RowValue>? original)
    {
        if (original is null) throw new EditException("The row's original values are missing.");
        int page = (seq - 1) / Math.Max((int)view.NRows, 1);
        var current = (await cn.QueryAsync<(short AttributeId, string Value)>(
                "SELECT AttributeId, Value FROM dbo.GetViewValues(@ViewId, @EntityId, @Page) WHERE Seq = @Seq",
                new { ViewId = viewId, EntityId = entityId, Page = page, Seq = seq }, tx))
            .Where(v => attributes.ContainsKey(v.AttributeId))
            .GroupBy(v => v.AttributeId)
            .ToDictionary(g => g.Key, g => g.First().Value);
        var shown = original.Where(o => attributes.ContainsKey(o.AttributeId))
            .GroupBy(o => o.AttributeId).ToDictionary(g => g.Key, g => g.First().Text);
        // calculated values aren't stored (Photon works them out for the page), so aren't compared
        foreach (short id in attributes.Values.Where(a => !a.Calculated).Select(a => a.Id))
        {
            string now = current.GetValueOrDefault(id) ?? "", before = shown.GetValueOrDefault(id) ?? "";
            if (!string.Equals(now, before, StringComparison.Ordinal)) throw new EditException(ChangedMessage, conflict: true);
        }
        return current;
    }

    // ------------------------------------------------------------------ values

    /// <summary>A value ready to store: in its type's table, and for a qualified number its qualifier.</summary>
    private sealed record ParsedValue(string Table, object Value, int? QualifierLookupId = null);

    [GeneratedRegex(@"^\s*([<>])?\s*([-+]?(?:\d+\.?\d*|\.\d+))\s*$")]
    private static partial Regex QualifiedNumber();

    [GeneratedRegex(@"^\s*(\d{1,2}):?(\d{2})\s*$")]
    private static partial Regex TimeOfDay();

    private const int MaxText = 80;   // ValueTexts.Value is varchar(80)

    /// <summary>The value to store, or null to clear it. Throws EditException (its message names the problem).</summary>
    private static async Task<ParsedValue?> Parse(SqlConnection cn, SqlTransaction tx, AttributeInfo a, RowValue v)
    {
        string text = a.DataTypeId == 6 ? v.Text ?? "" : (v.Text ?? "").Trim();
        if (text.Length == 0 && v.LookupId is null) return null;

        switch (a.DataTypeId)
        {
            case 1:
                if (text.Length > MaxText) throw new EditException($"at most {MaxText} characters.");
                return new("ValueTexts", text);

            case 2:
                return new("ValueNumbers", Number(text));

            case 3:
                {
                    int id = v.LookupId ?? await LookupByName(cn, tx, a.Id, text)
                        ?? throw new EditException($"'{text}' is not one of the choices.");
                    if (!await IsLookupOf(cn, tx, a.Id, id)) throw new EditException("not one of the choices.");
                    return new("ValueLookups", id);
                }

            case 4:
                if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    || date.Year < 1800 || date.Year > 2200)
                    throw new EditException("not a date.");
                return new("ValueDates", date.ToDateTime(TimeOnly.MinValue));

            case 6:
                return new("ValueLongTexts", text);

            case 7:
                {
                    // a number, optionally after < or > (a qualifier lookup), or one of the attribute's lookups alone
                    var m = QualifiedNumber().Match(text);
                    if (m.Success)
                    {
                        float n = Number(m.Groups[2].Value);
                        int? qualifier = null;
                        if (m.Groups[1].Success)
                        {
                            qualifier = await LookupByName(cn, tx, a.Id, m.Groups[1].Value)
                                ?? throw new EditException($"'{m.Groups[1].Value}' can't qualify this number.");
                        }
                        return new("ValueNumbers", n, qualifier);
                    }
                    int lookup = await LookupByName(cn, tx, a.Id, text)
                        ?? throw new EditException("a number, optionally starting with < or > (e.g. 42, <10, >5.5).");
                    return new("ValueLookups", lookup);
                }

            case 8:
                {
                    // a time of day, or a word such as PRE or POST (kept with the texts, as Proton does)
                    var m = TimeOfDay().Match(text);
                    if (m.Success)
                    {
                        int h = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), min = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                        if (h > 23 || min > 59) throw new EditException("not a time (hh:mm).");
                        return new("ValueTimes", new TimeSpan(h, min, 0));
                    }
                    if (text.Length > MaxText || text.Any(char.IsDigit)) throw new EditException("a time (hh:mm), or a word such as PRE or POST.");
                    return new("ValueTexts", text.ToUpperInvariant());
                }

            default:
                throw new EditException("can't be changed.");
        }
    }

    private static float Number(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || !double.IsFinite(d)
            || Math.Abs(d) > float.MaxValue)
            throw new EditException("not a number.");
        return (float)d;   // ValueNumbers.Value is a real
    }

    private const string AttributeLookups = @"
FROM Attributes a
INNER JOIN Lookups l ON (a.LookupTypeId > 0 AND l.LookupTypeId = a.LookupTypeId) OR (a.LookupTypeId = -1 AND l.Id >= a.Min AND l.Id <= a.Max)
WHERE a.Id = @AttributeId";

    private static async Task<int?> LookupByName(SqlConnection cn, SqlTransaction tx, short attributeId, string name) =>
        await cn.QueryFirstOrDefaultAsync<int?>("SELECT TOP 1 l.Id" + AttributeLookups + " AND LTRIM(RTRIM(l.Name)) = @Name ORDER BY l.Id",
            new { AttributeId = attributeId, Name = new DbString { Value = name.Trim(), IsAnsi = true, Length = 255 } }, tx);

    private static async Task<bool> IsLookupOf(SqlConnection cn, SqlTransaction tx, short attributeId, int lookupId) =>
        await cn.ExecuteScalarAsync<int>("SELECT COUNT(*)" + AttributeLookups + " AND l.Id = @LookupId",
            new { AttributeId = attributeId, LookupId = lookupId }, tx) > 0;

    // replaces the attribute's value in the row: whatever table it was in before, then the new one
    private static async Task Write(SqlConnection cn, SqlTransaction tx, int entityId, short attributeId, int seq, ParsedValue? value)
    {
        var key = new { EntityId = entityId, AttributeId = attributeId, Seq = (short)seq };
        await cn.ExecuteAsync(string.Join("\n", ValueTables.Select(t =>
            $"DELETE FROM {t} WHERE EntityId = @EntityId AND AttributeId = @AttributeId AND Seq = @Seq;")), key, tx);
        if (value is null) return;

        string column = value.Table == "ValueLookups" ? "LookupId" : "Value";
        await cn.ExecuteAsync($"INSERT INTO {value.Table} (EntityId, AttributeId, Seq, {column}) VALUES (@EntityId, @AttributeId, @Seq, @Value)",
            new { key.EntityId, key.AttributeId, key.Seq, value.Value }, tx);
        if (value.QualifierLookupId is int qualifier)
            await cn.ExecuteAsync("INSERT INTO ValueLookups (EntityId, AttributeId, Seq, LookupId) VALUES (@EntityId, @AttributeId, @Seq, @LookupId)",
                new { key.EntityId, key.AttributeId, key.Seq, LookupId = qualifier }, tx);
    }

    /// <summary>
    /// Numbers the entity's rows of the table latest first by date (rows on the same date keep their
    /// order; a new row goes first among them), and returns the given row's new number.
    /// </summary>
    private static async Task<int> Renumber(SqlConnection cn, SqlTransaction tx, int entityId, ViewInfo view, int seq, bool isNew)
    {
        string rows = string.Join(" UNION ", ValueTables.Select(t =>
            $"SELECT Seq FROM {t} WHERE EntityId = @EntityId AND AttributeId IN (SELECT Id FROM Attributes WHERE TableId = @TableId)"));
        // each UPDATE moves all the rows at once: SQL Server checks the primary keys at the end of the statement
        string updates = string.Join("\n", ValueTables.Select(t => $@"
UPDATE v SET Seq = m.NewSeq FROM {t} v INNER JOIN @map m ON m.OldSeq = v.Seq
WHERE v.EntityId = @EntityId AND m.OldSeq <> m.NewSeq AND v.AttributeId IN (SELECT Id FROM Attributes WHERE TableId = @TableId);"));
        return await cn.ExecuteScalarAsync<int>($@"
DECLARE @map TABLE (OldSeq smallint PRIMARY KEY, NewSeq smallint NOT NULL);
INSERT INTO @map (OldSeq, NewSeq)
SELECT r.Seq, CAST(ROW_NUMBER() OVER (ORDER BY CASE WHEN d.Value IS NULL THEN 1 ELSE 0 END, d.Value DESC,
    CASE WHEN r.Seq = @NewRow THEN 0 ELSE 1 END, r.Seq) AS smallint)
FROM ({rows}) r
LEFT JOIN ValueDates d ON d.EntityId = @EntityId AND d.AttributeId = @DateAttributeId AND d.Seq = r.Seq;
{updates}
SELECT NewSeq FROM @map WHERE OldSeq = @Seq;",
            new { EntityId = entityId, view.TableId, view.DateAttributeId, Seq = (short)seq, NewRow = isNew ? seq : -1 }, tx);
    }
}
