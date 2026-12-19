using Dapper;
using Microsoft.Data.SqlClient;
using Serilog;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Photon;

/// <summary>
/// Create, edit and delete Proton metadata (attributes, views, lookups, menus, ...) for the admin page
/// (wwwroot/admin.html, endpoints under /Admin).
///
/// Only the tables described in <see cref="Specs"/> can be touched. Their columns (names, SQL types,
/// nullability, lengths) are read from INFORMATION_SCHEMA, so every table and column name that ends up
/// in SQL comes from the database itself, never from the request; values are always parameters.
///
/// Note: ProtonImport's "load/update metadata" syncs these tables from Proton and deletes rows that
/// aren't in Proton, so edits made here are lost when metadata is next loaded.
/// </summary>
public sealed class AdminRepository(string connectionString)
{
    // Menu functions Photon understands (see ProtonRepository.GetMenu)
    private static readonly string[] MenuFunctions = ["SCRN", "CHGE", "1", "2", "3", "5", "6", "RUNT", "RUNQ"];

    private static readonly AdminTable[] Specs =
    [
        new() {
            Name = "EntityTypes", Title = "Entity types", Singular = "Entity type",
            Links = new() { ["KeyIndexTypeId"] = "IndexTypes", ["DefaultIndexTypeId"] = "IndexTypes", ["IdLineViewId"] = "Views", ["IdAttributeId"] = "Attributes" },
            Help = new() { ["IdLineViewId"] = "View whose attributes form the ID line shown above every screen" },
            Children = [new("IndexTypes", "EntityTypeId", "Index types"), new("Tables", "EntityTypeId", "Tables"), new("Menus", "EntityTypeId", "Menus")],
            References = [
                ("index types", "SELECT 1 FROM dbo.IndexTypes WHERE EntityTypeId = @Id"),
                ("tables", "SELECT 1 FROM dbo.Tables WHERE EntityTypeId = @Id"),
                ("attributes", "SELECT 1 FROM dbo.Attributes WHERE EntityTypeId = @Id"),
                ("views", "SELECT 1 FROM dbo.Views WHERE EntityTypeId = @Id"),
                ("menus", "SELECT 1 FROM dbo.Menus WHERE EntityTypeId = @Id"),
                ("entities (data)", "SELECT 1 FROM dbo.Entities WHERE EntityTypeId = @Id")],
        },
        new() {
            Name = "IndexTypes", Title = "Index types", Singular = "Index type",
            Links = new() { ["EntityTypeId"] = "EntityTypes", ["IdLineViewId"] = "Views" },
            References = [
                ("entity types (key or default index)", "SELECT 1 FROM dbo.EntityTypes WHERE KeyIndexTypeId = @Id OR DefaultIndexTypeId = @Id"),
                ("index entries (data)", "SELECT 1 FROM dbo.Indexes WHERE IndexTypeId = @Id")],
        },
        new() {
            Name = "Tables", Title = "Tables", Singular = "Table",
            Links = new() { ["EntityTypeId"] = "EntityTypes", ["DateAttributeId"] = "Attributes" },
            Help = new() { ["DateAttributeId"] = "Date attribute that dates each row of the table (0 = not dated)" },
            Children = [new("Attributes", "TableId", "Attributes"), new("Views", "TableId", "Views")],
            References = [
                ("attributes", "SELECT 1 FROM dbo.Attributes WHERE TableId = @Id"),
                ("views", "SELECT 1 FROM dbo.Views WHERE TableId = @Id")],
        },
        new() {
            Name = "Attributes", Title = "Attributes", Singular = "Attribute",
            SearchColumns = ["Comment"],
            Links = new() { ["DataTypeId"] = "DataTypes", ["EntityTypeId"] = "EntityTypes", ["TableId"] = "Tables", ["LookupTypeId"] = "LookupTypes", ["DateAttributeId"] = "Attributes" },
            Help = new() {
                ["Quark"] = "Id of the Quark procedure that calculates this attribute (negative = user-specific procedure); blank or 0 = stored value",
                ["LookupTypeId"] = "-1 = the lookups whose Id is between Min and Max",
                ["Format"] = ".NET format string for dates and times, e.g. dd/MM/yyyy",
                ["DisplayLength"] = "Width on screen, in characters",
            },
            Children = [new("ViewAttributes", "AttributeId", "Used in views")],
            References = [
                ("views", "SELECT 1 FROM dbo.ViewAttributes WHERE AttributeId = @Id"),
                ("tables (as their date attribute)", "SELECT 1 FROM dbo.Tables WHERE DateAttributeId = @Id"),
                ("attributes (as their date attribute)", "SELECT 1 FROM dbo.Attributes WHERE DateAttributeId = @Id AND Id <> @Id"),
                ("entity types (as their Id attribute)", "SELECT 1 FROM dbo.EntityTypes WHERE IdAttributeId = @Id")],
        },
        new() {
            Name = "Views", Title = "Views", Singular = "View",
            Links = new() { ["TableId"] = "Tables", ["EntityTypeId"] = "EntityTypes" },
            Help = new() { ["NRows"] = "Rows of the table shown per page (1 = not tabular)" },
            Children = [new("ViewAttributes", "ViewId", "Attributes on this view"), new("ViewCaptions", "ViewId", "Captions")],
            References = [
                ("entity types (as their ID line)", "SELECT 1 FROM dbo.EntityTypes WHERE IdLineViewId = @Id"),
                ("index types (as their ID line)", "SELECT 1 FROM dbo.IndexTypes WHERE IdLineViewId = @Id")],
            Cascade = [("ViewAttributes", "ViewId"), ("ViewCaptions", "ViewId")],
        },
        new() {
            Name = "ViewAttributes", Title = "View attributes", Singular = "View attribute", Listed = false,
            Key = ["ViewId", "Seq"], Label = null,
            Links = new() { ["ViewId"] = "Views", ["AttributeId"] = "Attributes" },
            Help = new() { ["X"] = "Column (0-79)", ["Y"] = "Line (first row, for a tabular view)" },
            Extras = new() {
                ["DisplayLength"] = "(SELECT a.DisplayLength FROM dbo.Attributes a WHERE a.Id = t.AttributeId)",
                ["Comment"] = "(SELECT a.Comment FROM dbo.Attributes a WHERE a.Id = t.AttributeId)",
            },
            GridExtras = ["Comment"],
        },
        new() {
            Name = "ViewCaptions", Title = "View captions", Singular = "View caption", Listed = false,
            Key = ["ViewId", "Seq"], Label = "Caption",
            Links = new() { ["ViewId"] = "Views" },
            Help = new() { ["X"] = "Column (0-79)", ["Y"] = "Line" },
        },
        new() {
            Name = "LookupTypes", Title = "Lookup types", Singular = "Lookup type",
            Children = [new("Lookups", "LookupTypeId", "Lookups"), new("Attributes", "LookupTypeId", "Attributes using it")],
            References = [
                ("lookups", "SELECT 1 FROM dbo.Lookups WHERE LookupTypeId = @Id"),
                ("attributes", "SELECT 1 FROM dbo.Attributes WHERE LookupTypeId = @Id")],
        },
        new() {
            Name = "Lookups", Title = "Lookups", Singular = "Lookup",
            SearchColumns = ["Code"],
            Links = new() { ["LookupTypeId"] = "LookupTypes" },
            References = [("values (data)", "SELECT 1 FROM dbo.ValueLookups WHERE LookupId = @Id")],
        },
        new() {
            Name = "Menus", Title = "Menus", Singular = "Menu",
            Links = new() { ["EntityTypeId"] = "EntityTypes" },
            Children = [new("MenuItems", "MenuId", "Items")],
            References = [
                ("other menus' items", "SELECT 1 FROM dbo.MenuItems WHERE (NextMenuId = @Id OR StartMenuId = @Id) AND MenuId <> @Id"),
                ("user starters (start menu)", "SELECT 1 FROM dbo.UserStarters WHERE FunctionId = 1 AND Parameter = @Id")],
            Cascade = [("MenuItems", "MenuId")],
        },
        new() {
            Name = "MenuItems", Title = "Menu items", Singular = "Menu item", Listed = false,
            Key = ["MenuId", "Seq"],
            Links = new() { ["MenuId"] = "Menus", ["NextMenuId"] = "Menus", ["StartMenuId"] = "Menus" },
            Choices = new() { ["Function"] = MenuFunctions },
            // bit 32 of a SCRN item: Proton's data entry menus set it, its retrieval menus don't (main.js doMenuItem)
            Bits = new() { ["Flags"] = [new(32, "Allow edits: the screen opens ready for changing values (SCRN items)")] },
            Extras = new() { ["Edits"] = "CASE WHEN t.[Function] = 'SCRN' AND (t.Flags & 32) = 32 THEN 'Yes' ELSE '' END" },
            GridExtras = ["Edits"],
            Help = new() {
                ["Seq"] = "Position in the menu; Photon shows items 0-8",
                ["Function"] = "SCRN = show a view, CHGE = edit a view, RUNT/RUNQ = run a Quark procedure, 1/2/3/5/6 = Proton functions",
                ["Priv1"] = "Privilege needed to use the item",
                ["Parameter1"] = "SCRN/CHGE: view Id; RUNT/RUNQ: procedure Id (0 = ask)",
                ["Parameter3"] = "RUNQ: 1 = compile only",
                ["NextMenuId"] = "Menu to open (0 = none)",
            },
        },
        new() {
            Name = "DataTypes", Title = "Data types", Singular = "Data type", ReadOnly = true,
        },
    ];

    private static readonly Dictionary<string, AdminTable> ByName = Specs.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _columnsLock = new(1, 1);
    private bool _columnsLoaded;

    private sealed class ColumnRow
    {
        public string TABLE_NAME { get; set; } = "";
        public string COLUMN_NAME { get; set; } = "";
        public string DATA_TYPE { get; set; } = "";
        public string IS_NULLABLE { get; set; } = "";
        public int? CHARACTER_MAXIMUM_LENGTH { get; set; }
    }

    /// <summary>The editable tables with their columns, for the admin page.</summary>
    /// <summary>
    /// For DemoBuilder's single-file demo (which compiles this file): each table's Cascade as [child table, column].
    /// Its References and Extras are SQL, so DemoBuilder/Web/demo-api.js repeats them: change both.
    /// </summary>
    public static Dictionary<string, string[][]> DemoCascades() => Specs.Where(s => s.Cascade.Length > 0)
        .ToDictionary(s => s.Name, s => s.Cascade.Select(c => new[] { c.Table, c.Column }).ToArray());

    public async Task<IEnumerable<AdminTable>> GetTables()
    {
        await LoadColumns();
        return Specs.Where(s => s.Columns.Count > 0);
    }

    private async Task LoadColumns()
    {
        if (_columnsLoaded) return;
        await _columnsLock.WaitAsync();
        try
        {
            if (_columnsLoaded) return;
            using var cn = new SqlConnection(connectionString);
            var rows = await cn.QueryAsync<ColumnRow>(@"
SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE, IS_NULLABLE, CHARACTER_MAXIMUM_LENGTH
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME IN @Names
ORDER BY TABLE_NAME, ORDINAL_POSITION", new { Names = Specs.Select(s => s.Name).ToArray() });

            foreach (var g in rows.GroupBy(r => r.TABLE_NAME, StringComparer.OrdinalIgnoreCase))
            {
                if (!ByName.TryGetValue(g.Key, out var spec)) continue;
                spec.Columns = [.. g.Select(r => new AdminColumn
                {
                    Name = r.COLUMN_NAME,
                    SqlType = r.DATA_TYPE.ToLowerInvariant(),
                    Nullable = r.IS_NULLABLE == "YES",
                    MaxLength = r.CHARACTER_MAXIMUM_LENGTH,
                    IsKey = spec.Key.Contains(r.COLUMN_NAME, StringComparer.OrdinalIgnoreCase),
                    Link = spec.Links.GetValueOrDefault(r.COLUMN_NAME),
                })];
            }
            _columnsLoaded = true;
        }
        finally
        {
            _columnsLock.Release();
        }
    }

    private async Task<AdminTable> Spec(string table)
    {
        await LoadColumns();
        if (!ByName.TryGetValue(table, out var spec) || spec.Columns.Count == 0)
            throw new AdminException($"Unknown table '{table}'.");
        return spec;
    }

    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>One page of rows, filtered by exact column values (e.g. ViewId=12) and a search term.</summary>
    public async Task<AdminPage> GetRows(string table, int page, int nRows, string? search, IEnumerable<KeyValuePair<string, string>> filters)
    {
        var t = await Spec(table);
        nRows = Math.Clamp(nRows, 1, 1000);
        var p = new DynamicParameters();
        var where = new List<string>();

        int i = 0;
        foreach (var (name, value) in filters)
        {
            var c = t.Column(name) ?? throw new AdminException($"Unknown column '{name}'.");
            p.Add($"f{i}", ConvertText(c, value));
            where.Add($"t.{Q(c.Name)} = @f{i}");
            i++;
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            search = search.Trim();
            var any = new List<string>();
            if (long.TryParse(search, out var n))
            {
                p.Add("qn", n);
                any.Add($"t.{Q(t.Key[^1])} = @qn");
            }
            p.Add("q", "%" + EscapeLike(search) + "%");
            foreach (var col in new[] { t.Label }.Concat(t.SearchColumns))
            {
                if (col is not null && t.Column(col) is { IsText: true } c) any.Add($"t.{Q(c.Name)} LIKE @q ESCAPE '\\'");
            }
            if (any.Count > 0) where.Add("(" + string.Join(" OR ", any) + ")");
        }

        var whereSql = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";
        var extra = new StringBuilder();
        foreach (var c in t.Columns.Where(c => c.Link is not null))
        {
            var target = ByName[c.Link!];
            if (target.Label is null) continue;
            extra.Append($",\n (SELECT TOP 1 x.{Q(target.Label)} FROM dbo.{Q(target.Name)} x WHERE x.{Q(target.Key[0])} = t.{Q(c.Name)}) AS {Q(c.Name + "__label")}");
            // the linked row's first search column (an attribute's Comment), shown under the field with the label
            if (target.SearchColumns.Length > 0)
                extra.Append($",\n (SELECT TOP 1 CAST(x.{Q(target.SearchColumns[0])} AS nvarchar(300)) FROM dbo.{Q(target.Name)} x WHERE x.{Q(target.Key[0])} = t.{Q(c.Name)}) AS {Q(c.Name + "__detail")}");
        }
        foreach (var (name, sql) in t.Extras) extra.Append($",\n {sql} AS {Q(name)}");

        var orderBy = string.Join(", ", t.Key.Select(k => "t." + Q(k)));
        p.Add("skip", page * nRows);
        p.Add("take", nRows);

        using var cn = new SqlConnection(connectionString);
        using var multi = await cn.QueryMultipleAsync($@"
SELECT COUNT(*) FROM dbo.{Q(t.Name)} t {whereSql};
SELECT t.*{extra}
FROM dbo.{Q(t.Name)} t
{whereSql}
ORDER BY {orderBy}
OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", p);

        var total = await multi.ReadSingleAsync<int>();
        var rows = (await multi.ReadAsync()).Select(r => new Dictionary<string, object?>((IDictionary<string, object?>)r)).ToList();
        return new AdminPage(total, rows);
    }

    /// <summary>
    /// Id and label pairs for a picker: by Id when the search is a number, else the label or one of the
    /// table's text SearchColumns (an attribute's Comment, a lookup's Code) contains the search. Label
    /// matches come first. Detail is the first text search column, so a match on it can be seen.
    /// </summary>
    public async Task<IEnumerable<AdminOption>> GetOptions(string table, string? search, int nRows = 30)
    {
        var t = await Spec(table);
        if (t.Label is null || t.Key.Length != 1) throw new AdminException($"{t.Title} can't be picked from a list.");

        var key = Q(t.Key[0]);
        var label = Q(t.Label);
        var searchColumns = t.SearchColumns.Where(s => t.Column(s) is { IsText: true }).Select(Q).ToList();
        var detail = searchColumns.Count > 0 ? $"CAST({searchColumns[0]} AS nvarchar(300))" : "CAST(NULL AS nvarchar(300))";
        search = search?.Trim() ?? "";
        using var cn = new SqlConnection(connectionString);
        if (long.TryParse(search, out var n))
        {
            return await cn.QueryAsync<AdminOption>($@"
SELECT TOP (@nRows) CAST({key} AS bigint) Id, CAST({label} AS nvarchar(300)) Label, {detail} Detail
FROM dbo.{Q(t.Name)}
WHERE {key} = @n OR CAST({key} AS varchar(20)) LIKE @prefix
ORDER BY CASE WHEN {key} = @n THEN 0 ELSE 1 END, {key}", new { nRows, n, prefix = search + "%" });
        }
        var where = string.Join(" OR ", new[] { label }.Concat(searchColumns).Select(c => $"{c} LIKE @q ESCAPE '\\'"));
        return await cn.QueryAsync<AdminOption>($@"
SELECT TOP (@nRows) CAST({key} AS bigint) Id, CAST({label} AS nvarchar(300)) Label, {detail} Detail
FROM dbo.{Q(t.Name)}
WHERE {where}
ORDER BY CASE WHEN {label} LIKE @prefix ESCAPE '\' THEN 0 WHEN {label} LIKE @q ESCAPE '\' THEN 1 ELSE 2 END, {label}",
            new { nRows, q = "%" + EscapeLike(search) + "%", prefix = EscapeLike(search) + "%" });
    }

    /// <summary>
    /// A free key for a new row: the next Id, or for (ViewId, Seq) style keys the next Seq within the
    /// parent given in <paramref name="filters"/>.
    /// </summary>
    public async Task<Dictionary<string, object?>> NextKey(string table, IEnumerable<KeyValuePair<string, string>> filters)
    {
        var t = await Spec(table);
        var key = new Dictionary<string, object?>();
        var p = new DynamicParameters();
        var where = new List<string>();
        var given = filters.ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < t.Key.Length - 1; i++)
        {
            var c = t.Column(t.Key[i])!;
            if (!given.TryGetValue(c.Name, out var v)) throw new AdminException($"{c.Name} is needed to find the next {t.Key[^1]}.");
            var value = ConvertText(c, v);
            key[c.Name] = value;
            p.Add($"k{i}", value);
            where.Add($"{Q(c.Name)} = @k{i}");
        }
        var last = t.Column(t.Key[^1])!;
        using var cn = new SqlConnection(connectionString);
        // Seq-style keys start at 0 when the parent has none (menus use 0-8); Ids start at 1
        var next = await cn.ExecuteScalarAsync<long>(
            $"SELECT COALESCE(MAX(CAST({Q(last.Name)} AS bigint)) + 1, {(t.Key.Length > 1 ? 0 : 1)}) FROM dbo.{Q(t.Name)}" +
            (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : ""), p);
        key[last.Name] = next;
        return key;
    }

    /// <summary>Inserts a row (<paramref name="request"/>.Key null) or updates the row with that key (which the row may change).</summary>
    public async Task<Dictionary<string, object?>> Save(string table, AdminSaveRequest request, string user)
    {
        var t = await Spec(table);
        if (t.ReadOnly) throw new AdminException($"{t.Title} can't be edited.");

        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in t.Columns)
        {
            if (request.Row.TryGetValue(c.Name, out var e)) values[c.Name] = Convert(c, e);
            else if (request.Key is null) values[c.Name] = Convert(c, default);   // insert: missing = blank
        }
        foreach (var k in t.Key)
        {
            if (!values.TryGetValue(k, out var v) || v is null) throw new AdminException($"{k} is required.");
        }

        using var cn = new SqlConnection(connectionString);
        await cn.OpenAsync();
        using var tx = cn.BeginTransaction();

        // links must point at something that exists (0 and negative values mean "none" in Proton)
        foreach (var c in t.Columns.Where(c => c.Link is not null))
        {
            if (!values.TryGetValue(c.Name, out var v) || v is null || System.Convert.ToInt64(v) <= 0) continue;
            var target = ByName[c.Link!];
            var exists = await cn.ExecuteScalarAsync<int>(
                $"SELECT COUNT(*) FROM dbo.{Q(target.Name)} WHERE {Q(target.Key[0])} = @v", new { v }, tx);
            if (exists == 0) throw new AdminException($"{c.Name}: there is no {target.Singular.ToLowerInvariant()} with Id {v}.");
        }

        var newKey = t.Key.ToDictionary(k => k, k => values[k], StringComparer.OrdinalIgnoreCase);
        var p = new DynamicParameters();
        foreach (var (name, v) in values) p.Add("v_" + name, v);
        var keyWhere = string.Join(" AND ", t.Key.Select(k => $"{Q(k)} = @k_{k}"));

        bool keyChanged = true;
        if (request.Key is not null)
        {
            keyChanged = false;
            foreach (var k in t.Key)
            {
                if (!request.Key.TryGetValue(k, out var e)) throw new AdminException($"The key {k} of the row to update is missing.");
                var old = Convert(t.Column(k)!, e);
                p.Add("k_" + k, old);
                if (System.Convert.ToInt64(old) != System.Convert.ToInt64(values[k])) keyChanged = true;
            }
        }

        if (keyChanged)
        {
            var np = new DynamicParameters();
            foreach (var k in t.Key) np.Add("n_" + k, values[k]);
            var taken = await cn.ExecuteScalarAsync<int>(
                $"SELECT COUNT(*) FROM dbo.{Q(t.Name)} WHERE " + string.Join(" AND ", t.Key.Select(k => $"{Q(k)} = @n_{k}")), np, tx);
            if (taken > 0) throw new AdminException($"There is already a {t.Singular.ToLowerInvariant()} with {KeyText(newKey)}.");
        }

        if (request.Key is null)
        {
            var cols = values.Keys.ToList();
            await cn.ExecuteAsync(
                $"INSERT INTO dbo.{Q(t.Name)} ({string.Join(", ", cols.Select(Q))}) VALUES ({string.Join(", ", cols.Select(c => "@v_" + c))})", p, tx);
        }
        else
        {
            var set = string.Join(", ", values.Keys.Select(c => $"{Q(c)} = @v_{c}"));
            var n = await cn.ExecuteAsync($"UPDATE dbo.{Q(t.Name)} SET {set} WHERE {keyWhere}", p, tx);
            if (n == 0) throw new AdminException("That row no longer exists (deleted by someone else?).");

            // keep children pointing at a parent whose Id changed (e.g. a view's attributes and captions)
            if (keyChanged && t.Key.Length == 1)
            {
                foreach (var (childTable, column) in t.Cascade)
                {
                    await cn.ExecuteAsync($"UPDATE dbo.{Q(childTable)} SET {Q(column)} = @v_{t.Key[0]} WHERE {Q(column)} = @k_{t.Key[0]}", p, tx);
                }
            }
        }

        tx.Commit();
        Log.Information("Admin {User} {Action} {Table} {Key}: {Values}", user, request.Key is null ? "created" : "updated",
            t.Name, KeyText(newKey), JsonSerializer.Serialize(values));
        return newKey;
    }

    /// <summary>
    /// Deletes a row and its dependent rows (a view's attributes and captions, a menu's items). Refuses,
    /// listing what refers to it, if anything else uses the row.
    /// </summary>
    public async Task Delete(string table, Dictionary<string, JsonElement> key, string user)
    {
        var t = await Spec(table);
        if (t.ReadOnly) throw new AdminException($"{t.Title} can't be edited.");

        var p = new DynamicParameters();
        var keyValues = new Dictionary<string, object?>();
        foreach (var k in t.Key)
        {
            if (!key.TryGetValue(k, out var e)) throw new AdminException($"The key {k} is missing.");
            var v = Convert(t.Column(k)!, e);
            keyValues[k] = v;
            p.Add("k_" + k, v);
        }
        if (t.Key.Length == 1) p.Add("Id", keyValues[t.Key[0]]);

        using var cn = new SqlConnection(connectionString);
        await cn.OpenAsync();

        var usedBy = new List<string>();
        foreach (var (what, sql) in t.References)
        {
            if (await cn.ExecuteScalarAsync<int?>($"SELECT CASE WHEN EXISTS ({sql}) THEN 1 END", p) == 1) usedBy.Add(what);
        }
        if (t.Name == "Attributes")
        {
            // the attribute's values, in the value tables of its data type
            var valueTables = await cn.QueryAsync<string>(@"
SELECT x.Name FROM dbo.Attributes a
INNER JOIN dbo.DataTypes dt ON dt.Id = a.DataTypeId
CROSS APPLY (VALUES (dt.ValueTable), (dt.AltValueTable)) x(Name)
WHERE a.Id = @Id AND x.Name > '' AND OBJECT_ID(N'dbo.' + QUOTENAME(x.Name), N'U') IS NOT NULL", p);
            foreach (var vt in valueTables.Distinct())
            {
                if (await cn.ExecuteScalarAsync<int?>($"SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.{Q(vt)} WHERE AttributeId = @Id) THEN 1 END", p, commandTimeout: 600) == 1)
                    usedBy.Add($"values in {vt} (data)");
            }
        }
        if (usedBy.Count > 0)
            throw new AdminException($"This {t.Singular.ToLowerInvariant()} can't be deleted: it is used by {string.Join(", ", usedBy)}.");

        using var tx = cn.BeginTransaction();
        foreach (var (childTable, column) in t.Cascade)
        {
            await cn.ExecuteAsync($"DELETE FROM dbo.{Q(childTable)} WHERE {Q(column)} = @Id", p, tx);
        }
        var n = await cn.ExecuteAsync($"DELETE FROM dbo.{Q(t.Name)} WHERE " + string.Join(" AND ", t.Key.Select(k => $"{Q(k)} = @k_{k}")), p, tx);
        if (n == 0) throw new AdminException("That row no longer exists (deleted by someone else?).");
        tx.Commit();
        Log.Information("Admin {User} deleted {Table} {Key}", user, t.Name, KeyText(keyValues));
    }

    private static string KeyText(Dictionary<string, object?> key) => string.Join(", ", key.Select(k => $"{k.Key} {k.Value}"));

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");

    private static object? ConvertText(AdminColumn c, string text) => Convert(c, JsonSerializer.SerializeToElement(text));

    /// <summary>A JSON value from the page, as the column's .NET type; blank is null (or "" for a non-null text column).</summary>
    private static object? Convert(AdminColumn c, JsonElement e)
    {
        string? s = e.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => null,
            JsonValueKind.String => e.GetString(),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            _ => e.GetRawText(),
        };

        if (c.IsText)
        {
            if (string.IsNullOrEmpty(s)) return c.Nullable ? null : "";
            if (c.MaxLength is > 0 && s.Length > c.MaxLength)
                throw new AdminException($"{c.Name} is longer than {c.MaxLength} characters.");
            return s;
        }

        s = s?.Trim();
        if (string.IsNullOrEmpty(s))
        {
            if (c.Nullable) return null;
            throw new AdminException($"{c.Name} is required.");
        }

        var inv = CultureInfo.InvariantCulture;
        object? value = c.SqlType switch
        {
            "tinyint" => byte.TryParse(s, NumberStyles.Integer, inv, out var b) ? b : null,
            "smallint" => short.TryParse(s, NumberStyles.Integer, inv, out var sh) ? sh : null,
            "int" => int.TryParse(s, NumberStyles.Integer, inv, out var i) ? i : null,
            "bigint" => long.TryParse(s, NumberStyles.Integer, inv, out var l) ? l : null,
            "real" => float.TryParse(s, NumberStyles.Float, inv, out var f) ? f : null,
            "float" => double.TryParse(s, NumberStyles.Float, inv, out var d) ? d : null,
            "bit" => s is "1" or "true" or "True" ? true : s is "0" or "false" or "False" ? false : null,
            _ => throw new AdminException($"{c.Name} ({c.SqlType}) can't be edited here."),
        };
        return value ?? throw new AdminException(c.SqlType switch
        {
            "tinyint" => $"{c.Name} must be a whole number from 0 to 255.",
            "smallint" => $"{c.Name} must be a whole number from -32768 to 32767.",
            "int" or "bigint" => $"{c.Name} must be a whole number.",
            "bit" => $"{c.Name} must be yes or no.",
            _ => $"{c.Name} must be a number.",
        });
    }
}

/// <summary>A user-facing problem with an admin request (bad value, unknown table, row in use); returned as 400.</summary>
public sealed class AdminException(string message) : Exception(message);

public sealed class AdminTable
{
    public required string Name { get; init; }
    public required string Title { get; init; }
    public required string Singular { get; init; }
    public string[] Key { get; init; } = ["Id"];
    /// <summary>Column that names a row in lists and pickers (null: none).</summary>
    public string? Label { get; init; } = "Name";
    public string[] SearchColumns { get; init; } = [];
    public bool ReadOnly { get; init; }
    /// <summary>Shown in the page's table list; otherwise reached from the parent row (a view's attributes, a menu's items).</summary>
    public bool Listed { get; init; } = true;
    /// <summary>Column → table whose Id it holds.</summary>
    public Dictionary<string, string> Links { get; init; } = [];
    public Dictionary<string, string> Help { get; init; } = [];
    /// <summary>Column → suggested values.</summary>
    public Dictionary<string, string[]> Choices { get; init; } = [];
    /// <summary>Column → named bits of its value, shown as checkboxes under its field.</summary>
    public Dictionary<string, AdminBit[]> Bits { get; init; } = [];
    /// <summary>Tables listed under a row of this table: the child rows whose Column is this row's Id.</summary>
    public AdminChild[] Children { get; init; } = [];
    /// <summary>Read-only computed columns added to each row: name → SQL expression over alias t (server constants only).</summary>
    [JsonIgnore] public Dictionary<string, string> Extras { get; init; } = [];
    /// <summary>Extras also shown as (read-only) columns in the page's grids, after the table's own columns.</summary>
    public string[] GridExtras { get; init; } = [];
    /// <summary>What stops a delete: description → SQL returning a row if this row (@Id) is in use.</summary>
    [JsonIgnore] public (string What, string Sql)[] References { get; init; } = [];
    /// <summary>Child rows deleted with this row, and re-pointed when its Id changes.</summary>
    [JsonIgnore] public (string Table, string Column)[] Cascade { get; init; } = [];
    public List<AdminColumn> Columns { get; set; } = [];

    public AdminColumn? Column(string name) => Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
}

public sealed record AdminChild(string Table, string Column, string Title);

/// <summary>A bit of a flags column (Value: the bit, e.g. 32) and what it means.</summary>
public sealed record AdminBit(int Value, string Label);

public sealed class AdminColumn
{
    public required string Name { get; init; }
    public required string SqlType { get; init; }
    public bool Nullable { get; init; }
    public int? MaxLength { get; init; }
    public bool IsKey { get; init; }
    public string? Link { get; init; }
    public bool IsText => SqlType is "varchar" or "nvarchar" or "char" or "nchar" or "text" or "ntext";
}

public sealed record AdminPage(int Total, List<Dictionary<string, object?>> Rows);

public sealed class AdminOption
{
    public long Id { get; set; }
    public string? Label { get; set; }
    /// <summary>The first of the table's search columns (an attribute's Comment), or null.</summary>
    public string? Detail { get; set; }
}

public sealed record AdminSaveRequest(Dictionary<string, JsonElement>? Key, Dictionary<string, JsonElement> Row);
