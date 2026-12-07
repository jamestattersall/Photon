using System.Collections.Concurrent;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using Quark;
using Serilog;

namespace Photon;

/// <summary>
/// Calculated attributes: attributes whose Attributes.Quark names a Quark procedure. Their values
/// aren't stored; Proton calculates them when a screen is displayed, once per row, so this does the
/// same for each page of ViewValues using the Quark interpreter.
///
/// Procedures and attribute names are cached for the life of the app, so restart Photon after
/// re-importing Quark procedures or metadata.
/// </summary>
public sealed class QuarkService(string connectionString)
{
    // property classes rather than records: Dapper's constructor mapping needs exact column types
    private sealed class CalculatedAttribute { public short AttributeId { get; set; } public int Quark { get; set; } public int DataTypeId { get; set; } }
    private sealed class ViewHead { public int NRows { get; set; } public int DateAttributeId { get; set; } }
    private sealed class ValueRow { public int EntityId { get; set; } public int Seq { get; set; } public int Kind { get; set; } public double? N { get; set; } public string? T { get; set; } }
    private sealed class AttributeName { public string Name { get; set; } = ""; public int Id { get; set; } }
    private sealed record ViewInfo(int NRows, int DateAttributeId, IReadOnlyList<CalculatedAttribute> Calculated);

    private readonly ConcurrentDictionary<int, ViewInfo> _views = new();
    private readonly ConcurrentDictionary<int, Procedure?> _procedures = new();
    private readonly ConcurrentDictionary<int, QuarkView?> _layouts = new();
    private readonly ConcurrentDictionary<string, byte> _logged = new();
    private Dictionary<string, int>? _attributeIds;
    private Dictionary<int, LookupRow>? _lookups;

    /// <summary>Adds the calculated values for one page of a view to the stored values from GetViewValues.</summary>
    public async Task<IEnumerable<ViewValue>> AddCalculatedValues(int viewId, int entityId, int page, IEnumerable<ViewValue> stored)
    {
        var view = await GetViewInfo(viewId);
        if (view.Calculated.Count == 0 || entityId <= 0) return stored;

        var results = stored.ToList();
        await using var cn = new SqlConnection(connectionString);
        await cn.OpenAsync();
        var host = new EntityHost(this, cn, entityId);

        var rows = PageRows(view, page, host, results);
        if (rows.Count == 0) return results;

        var calculatedIds = view.Calculated.Select(c => c.AttributeId).ToHashSet();
        results.RemoveAll(v => calculatedIds.Contains(v.AttributeId));

        // one run per display, so global variables are shared across its rows and attributes
        var run = new QuarkRun(host);
        foreach (var attr in view.Calculated)
        {
            foreach (int seq in rows)
            {
                try
                {
                    string? text = DisplayText(run.Calculate(attr.Quark, attr.AttributeId, seq), attr.DataTypeId);
                    if (!string.IsNullOrEmpty(text)) results.Add(new ViewValue { AttributeId = attr.AttributeId, Seq = seq, Text = text });
                }
                catch (QuarkRuntimeException ex)
                {
                    LogOnce($"run:{ex.ProcedureId}:{ex.Message}", () =>
                        Log.Warning("Calculating attribute {AttributeId} (entity {EntityId}, row {Seq}): {Message}", attr.AttributeId, entityId, seq, ex.Message));
                }
            }
        }
        return results;
    }

    /// <summary>The longest a procedure run from a menu may take.</summary>
    public static readonly TimeSpan RunTimeLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Runs a procedure for one entity (a RUNT/RUNQ menu item). A negative Id is a user-specific
    /// procedure, run by its absolute value. type output starts at screen column x, row y (where the
    /// previous run's output ended); report output comes back as text documents. Nothing is written
    /// back to the database.
    /// </summary>
    public async Task<QuarkRunResult> RunProcedure(int procedureId, int entityId, int x = 0, int y = ScreenOutput.FirstRow,
        IReadOnlyList<string>? answers = null, int p2 = 0, int p3 = 0, int p4 = 0, bool compileOnly = false, int sessionNumber = 0)
    {
        int id = Math.Abs(procedureId);
        var result = new QuarkRunResult { ProcedureId = id };
        await using var cn = new SqlConnection(connectionString);
        await cn.OpenAsync();

        var (error, parseWarnings) = Compile(cn, id);
        if (error is not null)
        {
            result.Error = error;
            return result;
        }
        // the Compile menu item (RUNQ, Parameter3 = 1): report whether it compiles, without running it
        if (compileOnly)
        {
            result.Ok = true;
            result.ExitMessage = $"Procedure {id} compiled" + (parseWarnings.Count > 0 ? $" with {parseWarnings.Count} warning(s)" : "");
            result.Warnings.AddRange(parseWarnings.Select(w => $"Procedure {id}: {w}"));
            return result;
        }

        var host = new EntityHost(this, cn, entityId, result.Warnings);
        // multi-patient reports (select) take far more steps than a calculated value
        // prompt()/yes(): the run stops at the first unanswered question; the page asks it and runs the
        // procedure again with one more answer (runs write nothing back, so each replay reaches the same point)
        var run = new QuarkRun(host, maxSteps: 100_000_000, maxTime: RunTimeLimit)
        {
            Answers = answers ?? [],
            // uno: one number for the whole run (the page sends the same one with every replay)
            SessionNumber = sessionNumber > 0 ? sessionNumber : Random.Shared.Next(10000, 100000),
            // p1-p4: the menu item's Parameter1 (this procedure, as the menu gives it) and Parameter2-4
            Parameters = new Dictionary<string, QValue>
            {
                ["p1"] = QValue.Number(procedureId),
                ["p2"] = QValue.Number(p2),
                ["p3"] = QValue.Number(p3),
                ["p4"] = QValue.Number(p4),
            },
        };
        run.Output.Screen.X = Math.Max(0, x);
        run.Output.Screen.Y = Math.Max(0, y);
        try
        {
            run.Run(id);
            result.ExitMessage = run.ExitMessage;
            result.Ok = true;
        }
        catch (QuarkInputNeeded q)
        {
            result.Input = new QuarkInput { Kind = q.Kind, Question = q.Question };
        }
        catch (QuarkRuntimeException ex)
        {
            result.Error = ex.Message;
            Log.Warning("Running Quark procedure {Id} (entity {EntityId}): {Message}", id, entityId, ex.Message);
        }

        // output written before an error is still returned
        var screen = run.Output.Screen;
        result.Screen = new QuarkScreen { Cleared = screen.Cleared, Segments = screen.Segments, X = screen.X, Y = screen.Y };
        result.View = run.Output.View;
        result.Reports = [.. run.Output.Reports.Select(r => new QuarkReport { Channel = r.Channel, Title = r.NoTitle ? null : r.Title, File = r.File, Text = r.Text })];
        // run "UPDT": nothing is written yet, so show what would have changed
        if (run.Output.Updates.Count > 0 && result.Input is null)
        {
            result.Updates = run.Output.Updates;
            result.Reports.Add(new QuarkReport { Title = "Updates not saved", Text = DescribeUpdates(cn, run.Output.Updates) });
            result.Warnings.Add($"{run.Output.Updates.Count} update(s) from run \"UPDT\" were not saved: Photon doesn't write to the database yet");
        }
        return result;
    }

    /// <summary>The changes run "UPDT" asked for, as text: one block per entity and new row.</summary>
    private string DescribeUpdates(SqlConnection cn, List<PendingUpdate> updates)
    {
        var sb = new System.Text.StringBuilder("These changes were NOT saved: Photon doesn't write to the database yet.\n");
        foreach (var group in updates.GroupBy(u => (u.EntityId, u.NewRow, u.TableId)))
        {
            var (entity, row, table) = group.Key;
            sb.Append('\n').Append($"Entity {entity}: ")
              .Append(row == 0 ? "set" : table > 0 ? $"new row in table {table}" : "new value").Append('\n');
            foreach (var u in group)
            {
                string name = GetAttributeName(cn, u.AttributeId) ?? $"item {u.AttributeId}";
                sb.Append($"  {name,-10} ({u.AttributeId}) := {u.Value.Replace("\n", "\n" + new string(' ', 24))}\n");
            }
        }
        return sb.ToString();
    }

    /// <summary>Rows on this page: the seqs of the view's date attribute, else rows that have values, else row 1.</summary>
    private static List<int> PageRows(ViewInfo view, int page, EntityHost host, List<ViewValue> stored)
    {
        int nRows = Math.Max(view.NRows, 1);
        int first = page * nRows + 1, last = first + nRows - 1;
        IEnumerable<int> seqs = view.DateAttributeId > 0
            ? host.Values(view.DateAttributeId).Keys
            : stored.Select(v => v.Seq);
        var rows = seqs.Where(s => s >= first && s <= last).Distinct().Order().ToList();
        if (rows.Count == 0 && page == 0 && view.DateAttributeId <= 0) rows.Add(1);
        return rows;
    }

    /// <summary>Text as GetViewValues returns it: dates yyyy-MM-dd for date attributes, times hh:mm.</summary>
    private static string? DisplayText(QValue v, int dataTypeId)
    {
        if (v.IsBad || v.IsEmpty) return null;
        if (dataTypeId == 4)   // date attributes: the format the page expects (it formats for display)
        {
            QValue d = v.ToDate();
            if (!d.IsBad) return d.AsDateOnly().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return v.ToString();
    }

    /// <summary>
    /// Forgets the cached views and attribute names, after the admin page changes metadata.
    /// (Parsed procedures are kept: their source isn't edited there.)
    /// </summary>
    public void ClearMetadataCache()
    {
        _views.Clear();
        _layouts.Clear();
        _attributeIds = null;
        _lookups = null;
    }

    private async Task<ViewInfo> GetViewInfo(int viewId)
    {
        if (_views.TryGetValue(viewId, out var info)) return info;
        await using var cn = new SqlConnection(connectionString);
        using var multi = await cn.QueryMultipleAsync(@"
SELECT CAST(v.NRows AS int) NRows, CAST(ISNULL(t.DateAttributeId, 0) AS int) DateAttributeId
FROM Views v LEFT JOIN Tables t ON t.Id = v.TableId
WHERE v.Id = @viewId;

SELECT DISTINCT va.AttributeId, CAST(ABS(a.Quark) AS int) Quark, CAST(a.DataTypeId AS int) DataTypeId
FROM ViewAttributes va
INNER JOIN Attributes a ON a.Id = va.AttributeId
WHERE va.ViewId = @viewId AND a.Quark IS NOT NULL AND a.Quark <> 0;",
            new { viewId });
        var head = await multi.ReadSingleOrDefaultAsync<ViewHead>() ?? new ViewHead();
        var calculated = (await multi.ReadAsync<CalculatedAttribute>()).ToList();
        info = new ViewInfo(head.NRows, head.DateAttributeId, calculated);
        _views[viewId] = info;
        return info;
    }

    private Procedure? GetProcedure(SqlConnection cn, int id) => _procedures.GetOrAdd(id, _ =>
    {
        string? source = cn.QuerySingleOrDefault<string>("SELECT Source FROM QuarkProcedures WHERE Id = @id", new { id });
        if (source is null)
        {
            Log.Warning("Quark procedure {Id} not found in QuarkProcedures", id);
            return null;
        }
        try
        {
            var proc = Parser.Parse(id, source);
            foreach (string w in proc.Warnings) Log.Debug("Quark procedure {Id}: {Warning}", id, w);
            return proc;
        }
        catch (QuarkParseException ex)
        {
            Log.Warning("{Message}", ex.Message);
            return null;
        }
    });

    /// <summary>Compiles (parses) a procedure without running it: the parse error, if any, and the parser's warnings.</summary>
    private (string? Error, IReadOnlyList<string> Warnings) Compile(SqlConnection cn, int id)
    {
        string? source = cn.QuerySingleOrDefault<string>("SELECT Source FROM QuarkProcedures WHERE Id = @id", new { id });
        if (source is null) return ($"Procedure {id} not found", []);
        try
        {
            return (null, Parser.Parse(id, source).Warnings);
        }
        catch (QuarkParseException ex)
        {
            return (ex.Message, []);
        }
    }

    private int? GetAttributeId(SqlConnection cn, string name)
    {
        var ids = _attributeIds ??= cn.Query<AttributeName>("SELECT Name, CAST(Id AS int) Id FROM Attributes")
            .GroupBy(a => a.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        return ids.TryGetValue(name, out int id) ? id : null;
    }

    /// <summary>A lookup by Id (Ids are unique across lookup types; the dictionary, type -1, has negative Ids), or null.</summary>
    private LookupRow? GetLookup(SqlConnection cn, int id)
    {
        var lookups = _lookups ??= cn.Query<LookupRow>("SELECT Id, CAST(LookupTypeId AS int) LookupTypeId, Name FROM Lookups")
            .GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
        return lookups.GetValueOrDefault(id);
    }

    private sealed class LookupRow { public int Id { get; set; } public int LookupTypeId { get; set; } public string? Name { get; set; } }

    /// <summary>
    /// A view's captions and attributes, for report static / tabular. Its rows are dated by its table's
    /// date attribute, else by the first of its attributes that has one.
    /// </summary>
    private QuarkView? GetLayout(SqlConnection cn, int viewId) => _layouts.GetOrAdd(viewId, _ =>
    {
        if (viewId is <= 0 or > short.MaxValue) return null;
        using var multi = cn.QueryMultiple(@"
SELECT CAST(v.NRows AS int) NRows, CAST(ISNULL(t.DateAttributeId, 0) AS int) DateAttributeId
FROM Views v LEFT JOIN Tables t ON t.Id = v.TableId WHERE v.Id = @viewId;
SELECT CAST(X AS int) X, CAST(Y AS int) Y, Caption Text FROM ViewCaptions WHERE ViewId = @viewId ORDER BY Y, X;
SELECT CAST(va.AttributeId AS int) AttributeId, CAST(va.X AS int) X, CAST(va.Y AS int) Y,
       CAST(ISNULL(a.DisplayLength, 0) AS int) Length, a.[Format], CAST(ABS(ISNULL(a.Quark, 0)) AS int) Quark,
       CAST(ISNULL(a.DateAttributeId, 0) AS int) DateAttributeId
FROM ViewAttributes va INNER JOIN Attributes a ON a.Id = va.AttributeId WHERE va.ViewId = @viewId ORDER BY va.Y, va.X;",
            new { viewId = (short)viewId });
        var head = multi.ReadSingleOrDefault<ViewHead>();
        if (head is null) return null;
        var captions = multi.Read<CaptionRow>().Select(c => new QuarkViewCaption(c.X, c.Y, c.Text?.TrimEnd() ?? "")).ToList();
        var fields = multi.Read<FieldRow>().ToList();
        int dateAttribute = head.DateAttributeId > 0 ? head.DateAttributeId : fields.FirstOrDefault(f => f.DateAttributeId > 0)?.DateAttributeId ?? 0;
        return new QuarkView(viewId, head.NRows, dateAttribute, captions,
            [.. fields.Select(f => new QuarkViewField(f.AttributeId, f.X, f.Y, f.Length, string.IsNullOrWhiteSpace(f.Format) ? null : f.Format.Trim(), f.Quark))]);
    });

    private sealed class CaptionRow { public int X { get; set; } public int Y { get; set; } public string? Text { get; set; } }

    private sealed class FieldRow
    {
        public int AttributeId { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Length { get; set; }
        public string? Format { get; set; }
        public int Quark { get; set; }
        public int DateAttributeId { get; set; }
    }

    private string? GetAttributeName(SqlConnection cn, int attributeId)
    {
        GetAttributeId(cn, "");
        return _attributeIds!.FirstOrDefault(kv => kv.Value == attributeId).Key;
    }

    private void LogOnce(string key, Action log)
    {
        if (_logged.TryAdd(key, 0)) log();
    }

    /// <summary>The interpreter's view of one entity: its values (read per attribute, on demand) and the shared caches.</summary>
    /// <summary>
    /// The interpreter's view of the database: the values of the current entity (the run's entity, or
    /// the one a select is visiting), read per attribute on demand, and entity lookups for select.
    /// </summary>
    private sealed class EntityHost(QuarkService service, SqlConnection cn, int entityId, List<string>? warnings = null) : IQuarkHost
    {
        // values a select visits are read for this many entities at a time, one query per attribute
        private const int Batch = 200;

        private readonly Dictionary<(int Entity, int Attribute), IReadOnlyDictionary<int, QValue>> _values = [];
        private int[] _selection = [];
        private Dictionary<int, int> _selectionIndex = [];
        private int _batchStart = -1;

        public int CurrentEntity { get; set; } = entityId;

        // all of an attribute's rows, whatever its type; a number paired with a lookup (a qualifier such as '<') is the number.
        // {0} is the entity condition: "= @entityId" or "IN (...)" (whole numbers from the database, so safe to inline)
        private const string ValuesSql = @"
SELECT EntityId, CAST(Seq AS int) Seq, 1 Kind, CAST(Value AS float) N, CAST(NULL AS varchar(max)) T FROM ValueNumbers WHERE EntityId {0} AND AttributeId = @attributeId
UNION ALL SELECT EntityId, Seq, 2, DATEDIFF(day, '18600101', Value), NULL FROM ValueDates WHERE EntityId {0} AND AttributeId = @attributeId
UNION ALL SELECT EntityId, Seq, 3, DATEPART(hour, Value) * 60 + DATEPART(minute, Value), NULL FROM ValueTimes WHERE EntityId {0} AND AttributeId = @attributeId
UNION ALL SELECT EntityId, Seq, 4, NULL, Value FROM ValueTexts WHERE EntityId {0} AND AttributeId = @attributeId
UNION ALL SELECT v.EntityId, v.Seq, 5, v.LookupId, l.Name FROM ValueLookups v LEFT JOIN Lookups l ON l.Id = v.LookupId WHERE v.EntityId {0} AND v.AttributeId = @attributeId
UNION ALL SELECT EntityId, Seq, 6, LinkedEntityId, NULL FROM ValueEntities WHERE EntityId {0} AND AttributeId = @attributeId";

        public IReadOnlyDictionary<int, QValue> Values(int attributeId)
        {
            int entity = CurrentEntity;
            if (_values.TryGetValue((entity, attributeId), out var cached)) return cached;
            if (entity <= 0 || attributeId is <= 0 or > short.MaxValue) return new Dictionary<int, QValue>();

            // in a select, read this attribute for the whole batch of entities around the current one
            int[] entities = [entity];
            if (_selectionIndex.TryGetValue(entity, out int position) && _selection.Length > 1)
            {
                int start = position / Batch * Batch;
                if (start != _batchStart)
                {
                    // a new batch: forget the previous one's values (but keep the run's own entity)
                    foreach (var key in _values.Keys.Where(k => k.Entity != entityId).ToList()) _values.Remove(key);
                    _batchStart = start;
                }
                entities = _selection[start..Math.Min(start + Batch, _selection.Length)];
            }

            string condition = entities.Length == 1 ? "= @entityId" : $"IN ({string.Join(",", entities)})";
            var byEntity = entities.Distinct().ToDictionary(e => e, _ => new Dictionary<int, QValue>());
            foreach (var row in cn.Query<ValueRow>(string.Format(ValuesSql, condition), new { entityId = entity, attributeId = (short)attributeId }).OrderBy(r => r.Kind))
            {
                if (!byEntity.TryGetValue(row.EntityId, out var values) || values.ContainsKey(row.Seq)) continue;   // lowest Kind wins: a number over its qualifier lookup
                values[row.Seq] = row.Kind switch
                {
                    1 or 6 => QValue.Number(row.N ?? 0),
                    2 => QValue.Date(row.N ?? 0),
                    3 => QValue.Time(row.N ?? 0),
                    4 => QValue.Text(row.T?.TrimEnd()),
                    _ => QValue.Lookup((int)(row.N ?? 0), LookupName(row.T)),
                };
            }
            foreach (var (e, values) in byEntity) _values[(e, attributeId)] = values;
            return byEntity[entity];
        }

        public void BeginSelect(IReadOnlyList<int> entities)
        {
            _selection = [.. entities];
            _selectionIndex = [];
            for (int i = 0; i < _selection.Length; i++) _selectionIndex.TryAdd(_selection[i], i);
            _batchStart = -1;
        }

        // ---- select ------------------------------------------------------------------------

        private sealed class EntityTypeRow { public int DefaultIndexTypeId { get; set; } public int KeyIndexTypeId { get; set; } }
        private sealed class IndexTypeRow { public int Id { get; set; } public string? Prefix { get; set; } }

        /// <summary>Entity type 0: the type of the current entity (else of the run's entity), else patients.</summary>
        private int EntityType(int entityTypeId)
        {
            if (entityTypeId > 0) return entityTypeId;
            int entity = CurrentEntity > 0 ? CurrentEntity : entityId;
            return entity <= 0 ? 1 : cn.QuerySingleOrDefault<int?>("SELECT CAST(EntityTypeId AS int) FROM Entities WHERE Id = @entity", new { entity }) ?? 1;
        }

        public IReadOnlyList<int> AllEntities(int entityTypeId) =>
            [.. cn.Query<int>("SELECT Id FROM Entities WHERE EntityTypeId = @type ORDER BY Id", new { type = (short)EntityType(entityTypeId) })];

        /// <summary>
        /// A subject spec: a leading index prefix picks the index type ("%UK": Status UK), otherwise the
        /// entity type's default index is searched, then its key index. Terms match on their leading
        /// characters, case-insensitively; * matches any characters and ? any one.
        /// </summary>
        public IReadOnlyList<int> FindEntities(int entityTypeId, string spec)
        {
            int type = EntityType(entityTypeId);
            var indexTypes = cn.Query<IndexTypeRow>("SELECT CAST(Id AS int) Id, Prefix FROM IndexTypes WHERE EntityTypeId = @type", new { type = (short)type }).ToList();

            List<int> candidates;
            string term = spec;
            var prefixed = indexTypes.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Prefix) && spec.StartsWith(t.Prefix!.Trim(), StringComparison.Ordinal));
            if (prefixed is not null)
            {
                candidates = [prefixed.Id];
                term = spec[prefixed.Prefix!.Trim().Length..].Trim();
            }
            else
            {
                var et = cn.QuerySingleOrDefault<EntityTypeRow>(
                    "SELECT CAST(DefaultIndexTypeId AS int) DefaultIndexTypeId, CAST(KeyIndexTypeId AS int) KeyIndexTypeId FROM EntityTypes WHERE Id = @type", new { type = (short)type });
                candidates = [.. new[] { et?.DefaultIndexTypeId ?? 0, et?.KeyIndexTypeId ?? 0 }.Where(i => i > 0).Distinct()];
            }

            var pattern = new System.Text.StringBuilder();
            foreach (char c in term)
            {
                pattern.Append(c switch
                {
                    '*' => "%",
                    '?' => "_",
                    '%' or '_' or '[' or '\\' => "\\" + c,
                    _ => c.ToString(),
                });
            }
            pattern.Append('%');
            // varchar, like the Indexes.Term column, so the search can use its index
            var like = new DbString { Value = pattern.ToString(), IsAnsi = true, Length = Math.Max(pattern.Length, 100) };

            foreach (int indexType in candidates)
            {
                var found = cn.Query<int>(@"
SELECT EntityId FROM Indexes WHERE IndexTypeId = @indexType AND Term LIKE @like ESCAPE '\'
GROUP BY EntityId ORDER BY MIN(Term), EntityId", new { indexType = (short)indexType, like }).ToList();
                if (found.Count > 0) return found;
            }
            return [];
        }

        public IReadOnlyList<int> IndexEntities(int indexTypeId) =>
            indexTypeId is <= 0 or > short.MaxValue ? [] :
            [.. cn.Query<int>("SELECT EntityId FROM Indexes WHERE IndexTypeId = @indexTypeId GROUP BY EntityId ORDER BY MIN(Term), EntityId",
                new { indexTypeId = (short)indexTypeId })];

        // some lookup names carry a code after a bar ("AVF          |257472005"): Proton shows, and Quark compares, the part before it
        private static string? LookupName(string? name) => name?.Split('|')[0].TrimEnd();

        public int? AttributeId(string name) => service.GetAttributeId(cn, name);

        public string? AttributeName(int attributeId) => service.GetAttributeName(cn, attributeId);

        public IReadOnlyList<int> EntitiesWithValue(int attributeId, string value) =>
            attributeId is <= 0 or > short.MaxValue || value.Length == 0 ? [] :
            [.. cn.Query<int>(@"
SELECT EntityId FROM ValueTexts WHERE AttributeId = @attributeId AND Seq = 1 AND Value = @text
UNION SELECT EntityId FROM ValueNumbers WHERE AttributeId = @attributeId AND Seq = 1 AND @isNumber = 1 AND Value = @number",
                new
                {
                    attributeId = (short)attributeId,
                    text = new DbString { Value = value, IsAnsi = true, Length = 80 },
                    isNumber = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? 1 : 0,
                    number = n,
                })];

        public Procedure? Procedure(int id) => service.GetProcedure(cn, id);

        public string? CompileError(int id) => service.Compile(cn, id).Error;

        public IReadOnlyList<(int X, string Text)> IdLine() =>
            CurrentEntity <= 0 ? [] :
            [.. cn.Query<IdLinePart>("SELECT Value Text, CAST(x AS int) X FROM GetEntityIdLine(@entity) ORDER BY x", new { entity = CurrentEntity })
                .Select(p => (p.X, p.Text?.TrimEnd() ?? ""))];

        private sealed class IdLinePart { public string? Text { get; set; } public int X { get; set; } }

        /// <summary>
        /// Functions that read the database: dict(n) is dictionary entry n (lookup type -1, Id -n);
        /// ncode(x) is the lookup with Id x in a lookup type above 0. Both give the lookup (its name as text).
        /// </summary>
        public QValue? CallFunction(string name, IReadOnlyList<QValue> args)
        {
            switch (name)
            {
                case "dict":
                case "ncode":
                {
                    if (args.Count == 0 || args[0].IsBad || args[0].IsEmpty || !args[0].TryNumber(out double n)) return QValue.Bad;
                    int id = name == "dict" ? -(int)Math.Abs(n) : (int)n;
                    var lookup = service.GetLookup(cn, id);
                    bool ok = lookup is not null && (name == "dict" ? lookup.LookupTypeId == -1 : lookup.LookupTypeId > 0);
                    return ok ? QValue.Lookup(id, LookupName(lookup!.Name)) : QValue.Bad;
                }
            }
            return null;
        }

        public QuarkView? View(int viewId) => service.GetLayout(cn, viewId);

        public QValue? Word(string word) => word switch
        {
            "term" => QValue.False,
            "lock" => QValue.True,   // record locking always succeeds: nothing is written back
            _ => null,
        };

        public void Warn(int procedureId, int line, string message)
        {
            string text = $"Procedure {procedureId} line {line}: {message}";
            if (warnings is not null && !warnings.Contains(text)) warnings.Add(text);
            service.LogOnce($"warn:{procedureId}:{line}:{message}", () =>
                Log.Warning("Quark procedure {Id} line {Line}: {Message}", procedureId, line, message));
        }
    }
}

/// <summary>Outcome of running a Quark procedure from a menu item.</summary>
public sealed class QuarkRunResult
{
    public int ProcedureId { get; set; }
    public bool Ok { get; set; }
    public string? ExitMessage { get; set; }
    public string? Error { get; set; }
    public List<string> Warnings { get; set; } = [];
    public QuarkScreen Screen { get; set; } = new();
    public List<QuarkReport> Reports { get; set; } = [];

    /// <summary>Set when the procedure asked a question that hasn't been answered: ask it and run again.</summary>
    public QuarkInput? Input { get; set; }

    /// <summary>The screen run "SCRN" asked to display (view, menu, flags, entity), if any.</summary>
    public ScreenRequest? View { get; set; }

    /// <summary>Changes run "UPDT" asked for (not saved).</summary>
    public List<PendingUpdate> Updates { get; set; } = [];
}

/// <summary>A question from prompt() (Kind "prompt": text answer) or yes() (Kind "yes": yes/no).</summary>
public sealed class QuarkInput
{
    public string Kind { get; set; } = "";
    public string Question { get; set; } = "";
}

/// <summary>
/// POST /RunQuark: the procedure, the entity, where type output continues, the answers so far, and the
/// menu item's Parameter2-4 (the procedure's p2-p4).
/// </summary>
public sealed record RunQuarkRequest(int ProcedureId, int EntityId, int X, int Y, List<string>? Answers, int P2 = 0, int P3 = 0, int P4 = 0,
    bool CompileOnly = false, int SessionNumber = 0);

/// <summary>type output: text to draw on the view, and where the cursor ended for the next run.</summary>
public sealed class QuarkScreen
{
    /// <summary>type clear was used: blank the view and earlier output first.</summary>
    public bool Cleared { get; set; }    public List<ScreenSegment> Segments { get; set; } = [];
    public int X { get; set; }
    public int Y { get; set; } = ScreenOutput.FirstRow;
}

/// <summary>A report written by report statements (one per channel, or per report end).</summary>
public sealed class QuarkReport
{
    public int Channel { get; set; }
    public string? Title { get; set; }
    public string? File { get; set; }
    public string Text { get; set; } = "";
}
