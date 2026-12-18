using System.Data;

namespace DemoBuilder;

/// <summary>
/// Turns generated patients into Entities, Indexes and value rows, checking each value against
/// its attribute's data type and lookups, and bulk-writes them. Table rows are numbered as Proton
/// does: Seq 1 is the latest (by the table's date attribute).
/// </summary>
public sealed class ValueSink(string connectionString, DemoMetadata meta) : IDisposable
{
    private const int FlushAt = 200_000;
    private const int MaxText = 80;   // ValueTexts.Value is varchar(80)

    private readonly DataTable entities = Table(("Id", typeof(int)), ("EntityTypeId", typeof(short)), ("Name", typeof(string)), ("LastUpdated", typeof(DateTime)));
    private readonly DataTable indexes = Table(("IndexTypeId", typeof(short)), ("Term", typeof(string)), ("EntityId", typeof(int)));
    private readonly DataTable numbers = ValueTable("Value", typeof(float));
    private readonly DataTable texts = ValueTable("Value", typeof(string));
    private readonly DataTable dates = ValueTable("Value", typeof(DateTime));
    private readonly DataTable times = ValueTable("Value", typeof(TimeSpan));
    private readonly DataTable lookups = ValueTable("LookupId", typeof(int));
    private readonly DataTable longTexts = ValueTable("Value", typeof(string));
    private readonly DateTime now = DateTime.Now;

    public void Add(PatientData p)
    {
        entities.Rows.Add(p.Id, Screens.PatientEntityType, $"{p.Surname} {p.Forenames}", now);
        indexes.Rows.Add((short)1, $"{p.Surname} {p.Forenames}", p.Id);
        indexes.Rows.Add((short)2, p.HospitalNo, p.Id);
        indexes.Rows.Add((short)31, p.NhsNo.Replace(" ", ""), p.Id);

        foreach (var (attributeId, seq, value) in Values(p, meta))
        {
            switch (value)
            {
                case string s: texts.Rows.Add(p.Id, attributeId, seq, s); break;
                case double n: numbers.Rows.Add(p.Id, attributeId, seq, (float)n); break;
                case int n: numbers.Rows.Add(p.Id, attributeId, seq, (float)n); break;
                case LookupValue l: lookups.Rows.Add(p.Id, attributeId, seq, l.Id); break;
                case DateOnly d: dates.Rows.Add(p.Id, attributeId, seq, d.ToDateTime(TimeOnly.MinValue)); break;
                case LongText t: longTexts.Rows.Add(p.Id, attributeId, seq, t.Text); break;
                case TimeOnly t: times.Rows.Add(p.Id, attributeId, seq, t.ToTimeSpan()); break;
            }
        }

        if (numbers.Rows.Count + texts.Rows.Count + dates.Rows.Count + times.Rows.Count + lookups.Rows.Count > FlushAt) Flush();
    }

    /// <summary>
    /// A patient's values with their row numbers (static values are row 1; a table's rows are
    /// numbered latest first by its date attribute), each checked against its attribute.
    /// </summary>
    public static IEnumerable<(short AttributeId, short Seq, object Value)> Values(PatientData p, DemoMetadata meta)
    {
        foreach (var (attributeId, value) in p.Static)
        {
            Check(meta, attributeId, value);
            yield return (attributeId, 1, value);
        }

        foreach (var (tableId, rows) in p.Tables)
        {
            short dateAttribute = meta.TableDateAttributes.TryGetValue(tableId, out var d) && d > 0 ? d
                : throw new InvalidOperationException($"Table {tableId} has no date attribute");
            // latest first; rows on the same date keep the reverse of the order they were made in
            var ordered = rows.Select((row, i) => (row, i))
                .OrderByDescending(x => x.row.TryGetValue(dateAttribute, out var v) ? (DateOnly)v
                    : throw new InvalidOperationException($"A row of table {tableId} has no date"))
                .ThenByDescending(x => x.i);
            short seq = 1;
            foreach (var (row, _) in ordered)
            {
                foreach (var (attributeId, value) in row)
                {
                    Check(meta, attributeId, value);
                    yield return (attributeId, seq, value);
                }
                seq = checked((short)(seq + 1));
            }
        }
    }

    /// <summary>Throws unless the value suits its attribute's data type (and is one of its lookups).</summary>
    public static AttributeInfo Check(DemoMetadata meta, short attributeId, object value)
    {
        var a = meta.Attributes.TryGetValue(attributeId, out var info) ? info
            : throw new InvalidOperationException($"Attribute {attributeId} is not on any demo screen");
        switch (a.DataTypeId, value)
        {
            case (1, string s):
                if (s.Length > MaxText) throw new InvalidOperationException($"Text too long for attribute {attributeId}: '{s}'");
                return a;
            case (3, LookupValue l):
                if (!meta.HasLookup(l.Id)) throw new InvalidOperationException($"Lookup {l.Id} (attribute {attributeId}) is not in the demo");
                return a;
            case (2 or 7, double or int):
            case (4, DateOnly):
            case (6, LongText):
            case (8, TimeOnly):
                return a;
            default:
                throw new InvalidOperationException(
                    $"Attribute {attributeId} has data type {a.DataTypeId}: can't store a {value.GetType().Name} ({value})");
        }
    }

    public void Flush()
    {
        Write("Entities", entities);
        Write("Indexes", indexes);
        Write("ValueNumbers", numbers);
        Write("ValueTexts", texts);
        Write("ValueDates", dates);
        Write("ValueTimes", times);
        Write("ValueLookups", lookups);
        Write("ValueLongTexts", longTexts);
    }

    private void Write(string name, DataTable table)
    {
        TargetDatabase.BulkInsert(connectionString, name, table);
        table.Clear();
    }

    public void Dispose() => Flush();

    private static DataTable ValueTable(string valueColumn, Type valueType) =>
        Table(("EntityId", typeof(int)), ("AttributeId", typeof(short)), ("Seq", typeof(short)), (valueColumn, valueType));

    private static DataTable Table(params (string Name, Type Type)[] columns)
    {
        var t = new DataTable();
        foreach (var (name, type) in columns) t.Columns.Add(name, type);
        return t;
    }
}
