using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Serilog;

namespace DemoBuilder;

/// <summary>
/// Writes the demo as one HTML file that runs without a server: Photon's page (index.html,
/// main.js, graphics.js, petite-vue, the CSS) inlined, with Web/demo-api.js answering its API
/// requests from the demo's data, embedded as gzipped JSON. The page files are copied from
/// Photon's wwwroot when DemoBuilder is built, so the file matches the current front end.
/// There is no Windows login: the page asks only for the demo's Proton password.
/// </summary>
public sealed partial class HtmlWriter(DemoMetadata meta, string password)
{
    private readonly Dictionary<int, object> patients = [];
    private readonly List<object[]> indexes = [];
    // for AttributeUse: entities with row 1 of each attribute; rows and the latest date of each date attribute
    private readonly Dictionary<short, int> entitiesWithValue = [];
    private readonly Dictionary<short, (int Rows, DateOnly Latest)> dates = [];
    private Dictionary<int, string>? lookupNames;

    public void Add(PatientData p)
    {
        var values = new Dictionary<string, List<string?>>();
        var longTexts = new Dictionary<string, Dictionary<string, string>>();
        foreach (var (attributeId, seq, value) in ValueSink.Values(p, meta))
        {
            string key = attributeId.ToString(CultureInfo.InvariantCulture);
            if (!values.TryGetValue(key, out var list)) values[key] = list = [];
            while (list.Count < seq) list.Add(null);
            list[seq - 1] = Text(value);
            if (value is LongText t)
            {
                if (!longTexts.TryGetValue(key, out var texts)) longTexts[key] = texts = [];
                texts[seq.ToString(CultureInfo.InvariantCulture)] = t.Text;
            }
            if (seq == 1) entitiesWithValue[attributeId] = entitiesWithValue.GetValueOrDefault(attributeId) + 1;
            if (value is DateOnly d)
            {
                var (rows, latest) = dates.GetValueOrDefault(attributeId);
                dates[attributeId] = (rows + 1, d > latest ? d : latest);
            }
        }
        patients[p.Id] = new { v = values, t = longTexts };
        // as ValueSink writes the Indexes table
        indexes.Add([1, $"{p.Surname} {p.Forenames}", p.Id]);
        indexes.Add([2, p.HospitalNo, p.Id]);
        indexes.Add([31, p.NhsNo.Replace(" ", "", StringComparison.Ordinal), p.Id]);
    }

    // values as GetViewValues returns them: numbers as SQL casts a real to text (6 significant digits),
    // ISO dates, hh:mm times, lookup names; a long text shows as "Y" (its text is fetched separately)
    private string Text(object value) => value switch
    {
        string s => s,
        double n => ((float)n).ToString("G6", CultureInfo.InvariantCulture),
        int n => ((float)n).ToString("G6", CultureInfo.InvariantCulture),
        LookupValue l => (lookupNames ??= meta.Lookups.ToDictionary(x => x.Id, x => x.Name))[l.Id],
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly t => t.ToString("HH:mm", CultureInfo.InvariantCulture),
        LongText => "Y",
        _ => throw new InvalidOperationException($"Unexpected value {value}"),
    };

    public void Write(string path)
    {
        byte[] data = CompressedData();
        string html = Page(Convert.ToBase64String(data));
        string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (folder is not null) Directory.CreateDirectory(folder);
        File.WriteAllText(path, html, new UTF8Encoding(false));
        Log.Information("Wrote {Path}: {Size:N1} MB ({Data:N1} MB of it compressed data)",
            Path.GetFullPath(path), html.Length / 1048576.0, data.Length * 4 / 3 / 1048576.0);
    }

    // ------------------------------------------------------------------ data

    private byte[] CompressedData()
    {
        var data = new
        {
            password,
            loginMessage = "Demonstration with fictional patients. Proton password: " + password,
            entityTypes = EntityTypes(),
            viewAttributeIds = Rows("Views").Select(v => new object[]
            {
                I(v, "Id"),
                Rows("ViewAttributes").Where(a => I(a, "ViewId") == I(v, "Id")).Select(a => I(a, "AttributeId")).Distinct().ToArray(),
            }),
            menus = Menus(),
            userStarter = UserStarter(),
            indexes,
            idLine = Rows("ViewAttributes").Where(a => I(a, "ViewId") == Screens.IdLineView).OrderBy(a => I(a, "X")).Select(a => new
            {
                attributeId = I(a, "AttributeId"),
                x = I(a, "X"),
                dataTypeId = I(AttributeRow(I(a, "AttributeId")), "DataTypeId"),
                format = S(AttributeRow(I(a, "AttributeId")), "Format"),
            }),
            attributes = Attributes(),
            lookups = meta.Lookups.Select(l => new object?[] { l.Id, l.LookupTypeId, l.Name, l.Code }),
            tableDates = meta.TableDateAttributes.ToDictionary(t => t.Key.ToString(CultureInfo.InvariantCulture), t => t.Value),
            attributeUse = AttributeUses(),
            patients = patients.ToDictionary(p => p.Key.ToString(CultureInfo.InvariantCulture), p => p.Value),
        };

        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize))
        {
            JsonSerializer.Serialize(gzip, data);
        }
        return buffer.ToArray();
    }

    // ProtonRepository.GetEntityTypes / GetViews: views with a name in the entity type's tables, by name
    private object[] EntityTypes() => [.. Rows("EntityTypes").Select(et => new
    {
        id = I(et, "Id"),
        name = S(et, "Name"),
        defaultIndexTypeId = I(et, "DefaultIndexTypeId"),
        idlineViewId = I(et, "IdLineViewId"),
        indexTypes = Rows("IndexTypes").Where(t => I(t, "EntityTypeId") == I(et, "Id"))
            .Select(t => new { name = S(t, "Name"), id = I(t, "Id") }),
        views = Rows("Views")
            .Where(v => (S(v, "Name") ?? "").Length > 0
                && Rows("Tables").Any(t => I(t, "Id") == I(v, "TableId") && I(t, "EntityTypeId") == I(et, "Id")))
            .OrderBy(v => S(v, "Name"), StringComparer.InvariantCultureIgnoreCase)
            .Select(v => new
            {
                id = I(v, "Id"),
                name = S(v, "Name"),
                nRows = I(v, "NRows"),
                tableId = I(v, "TableId"),
                dateAttributeId = (int)meta.TableDateAttributes.GetValueOrDefault((short)I(v, "TableId")),
                captions = Rows("ViewCaptions").Where(c => I(c, "ViewId") == I(v, "Id"))
                    .Select(c => new { text = S(c, "Caption") ?? "", x = I(c, "X"), y = I(c, "Y") }),
                viewAttributes = Rows("ViewAttributes").Where(a => I(a, "ViewId") == I(v, "Id")).Select(a =>
                {
                    var attribute = AttributeRow(I(a, "AttributeId"));
                    string? comment = S(attribute, "Comment");
                    return new
                    {
                        attributeId = I(a, "AttributeId"),
                        dataTypeId = I(attribute, "DataTypeId"),
                        name = S(attribute, "Name") + (comment is null ? "" : " " + comment),
                        displayLength = I(attribute, "DisplayLength"),
                        x = I(a, "X"),
                        y = I(a, "Y"),
                        tableId = NI(attribute, "TableId"),
                        calculated = false,   // the demo has no Quark
                    };
                }),
            }),
    })];

    // ProtonRepository.GetMenu: items 0-8 with a name that do something
    private Dictionary<string, object> Menus()
    {
        string[] functions = ["SCRN", "CHGE", "1", "2", "3", "5", "6", "RUNT", "RUNQ"];
        return Rows("Menus").ToDictionary(m => I(m, "Id").ToString(CultureInfo.InvariantCulture), m => (object)new
        {
            id = I(m, "Id"),
            name = S(m, "Name"),
            menuItems = Rows("MenuItems")
                .Where(i => I(i, "MenuId") == I(m, "Id") && I(i, "Seq") < 9 && (S(i, "Name") ?? "").Length > 0
                    && (functions.Contains(S(i, "Function")) || I(i, "NextMenuId") != 0 || I(i, "StartMenuId") != 0))
                .Select(i => new
                {
                    seq = I(i, "Seq"),
                    name = S(i, "Name"),
                    priv1 = I(i, "Priv1"),
                    priv2 = 0,
                    function = S(i, "Function"),
                    flags = 0,
                    parameter1 = I(i, "Parameter1"),
                    parameter2 = I(i, "Parameter2"),
                    parameter3 = I(i, "Parameter3"),
                    parameter4 = I(i, "Parameter4"),
                    nextMenuId = I(i, "NextMenuId"),
                    startMenuId = I(i, "StartMenuId"),
                    forEdit = false,
                }),
        });
    }

    private object UserStarter()
    {
        var u = Rows("UserStarters").First();
        int functionId = I(u, "FunctionId"), parameter = I(u, "Parameter");
        return new
        {
            priv = I(u, "Priv"),
            functionId,
            parameter,
            entityTypeId = I(u, "EntityTypeId"),
            indexTypeId = I(u, "IndexTypeId"),
            menuId = functionId == 1 ? parameter : 0,
        };
    }

    // ProtonRepository.GetAttributeConfig's columns (Quark is cleared in the demo), plus what demo-api.js needs
    private Dictionary<string, object> Attributes() => Rows("Attributes").ToDictionary(
        a => I(a, "Id").ToString(CultureInfo.InvariantCulture),
        a => (object)new
        {
            id = I(a, "Id"),
            name = S(a, "Name"),
            comment = S(a, "Comment"),
            dataType = S(Rows("DataTypes").First(t => I(t, "Id") == I(a, "DataTypeId")), "Name"),
            lookupType = NI(a, "LookupTypeId") is int lt ? S(Rows("LookupTypes").FirstOrDefault(t => I(t, "Id") == lt), "Name") : null,
            lookupTypeId = NI(a, "LookupTypeId"),
            max = NF(a, "Max"),
            min = NF(a, "Min"),
            quark = (int?)null,
            dateAttributeId = NI(a, "DateAttributeId"),
            tableId = NI(a, "TableId"),
            dataTypeId = I(a, "DataTypeId"),
            format = S(a, "Format"),
        });

    // the AttributeUse procedure: entities with a value, the latest date in its table and rows per entity
    private Dictionary<string, object> AttributeUses() => meta.Attributes.Values.ToDictionary(
        a => a.Id.ToString(CultureInfo.InvariantCulture),
        a =>
        {
            int count = entitiesWithValue.GetValueOrDefault(a.Id);
            short dateAttribute = a.TableId is short t ? meta.TableDateAttributes.GetValueOrDefault(t) : (short)0;
            var (rows, latest) = dateAttribute > 0 ? dates.GetValueOrDefault(dateAttribute) : (0, default);
            return (object)new
            {
                nEntities = count,
                latest = latest.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                perEntity = dateAttribute > 0 ? (count == 0 ? 0 : rows / count) : 1,
            };
        });

    private IEnumerable<DataRow> Rows(string table) => meta.Table(table).Rows.Cast<DataRow>();

    private readonly Dictionary<int, DataRow> attributeRows = [];
    private DataRow AttributeRow(int id)
    {
        if (attributeRows.Count == 0) foreach (var a in Rows("Attributes")) attributeRows[I(a, "Id")] = a;
        return attributeRows[id];
    }

    // column values whatever their integer type (the tables are loaded from the source's SQL types)
    private static int I(DataRow r, string column) => r[column] is DBNull ? 0 : Convert.ToInt32(r[column], CultureInfo.InvariantCulture);
    private static int? NI(DataRow r, string column) => r[column] is DBNull ? null : Convert.ToInt32(r[column], CultureInfo.InvariantCulture);
    private static float? NF(DataRow r, string column) => r[column] is DBNull ? null : Convert.ToSingle(r[column], CultureInfo.InvariantCulture);
    private static string? S(DataRow? r, string column) => r is null || r[column] is DBNull ? null : (string)r[column];

    // ------------------------------------------------------------------ page

    [GeneratedRegex(@"export\s*\{([^}]*)\}\s*;?\s*$")]
    private static partial Regex ExportList();

    [GeneratedRegex(@"^\s*import\s.*$", RegexOptions.Multiline)]
    private static partial Regex ImportLine();

    [GeneratedRegex(@"^\s*export\s+", RegexOptions.Multiline)]
    private static partial Regex ExportKeyword();

    [GeneratedRegex(@"^\s*(import|export)\s", RegexOptions.Multiline)]
    private static partial Regex ModuleSyntax();

    [GeneratedRegex(@"/\*#\s*sourceMappingURL=[^*]*\*/")]
    private static partial Regex SourceMap();

    private static string Page(string base64Data)
    {
        string web = Path.Combine(AppContext.BaseDirectory, "web");
        string Read(string file) => File.ReadAllText(Path.Combine(web, file));

        // petite-vue and graphics.js become functions returning what they export, so the three modules
        // share one inline module script without their top-level names meeting
        string petiteVue = Read("petite-vue.js");
        var export = ExportList().Match(petiteVue);
        if (!export.Success) throw new InvalidOperationException("petite-vue.js: export list not found");
        string returns = string.Join(", ", export.Groups[1].Value.Split(',')
            .Select(e => e.Trim().Split(" as "))
            .Select(p => p.Length == 2 ? $"{p[1].Trim()}: {p[0].Trim()}" : p[0].Trim()));
        petiteVue = petiteVue[..export.Index] + $"\nreturn {{ {returns} }};";

        string graphics = ExportKeyword().Replace(Read("graphics.js"), "") + "\nreturn { graphics };";
        string main = ImportLine().Replace(Read("main.js"), "");

        string module = $$"""
            const { createApp, reactive } = (() => {
            {{petiteVue}}
            })();
            const { graphics } = (() => {
            {{graphics}}
            })();
            {{main}}
            """;
        if (ModuleSyntax().IsMatch(module)) throw new InvalidOperationException("An import or export is left in the inlined scripts");

        string css = SourceMap().Replace(Read("bootstrap.min.css"), "");
        string icon = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(web, "favicon.ico")));

        string page = Read("index.html");
        page = Replace(page, "<title>Photon</title>", "<title>Photon (demonstration)</title>");
        page = Replace(page, """<link href="bootstrap.min.css" rel="stylesheet">""", $"<style>\n{css}\n</style>");
        page = Replace(page, """href="favicon.ico" """, $"""href="data:image/x-icon;base64,{icon}" """);
        // the Admin link needs Photon's server
        page = Replace(page, """@click="window.open('admin.html', '_blank')">""", ">");
        page = Replace(page, """<script type="module" src="main.js"></script>""",
            $"""
            <script id="photon-demo-data" type="application/octet-stream">{base64Data}</script>
                <script>{ScriptText(Read("demo-api.js"))}</script>
                <script type="module">{ScriptText(module)}</script>
            """);
        return page;
    }

    private static string Replace(string page, string find, string with) =>
        page.Contains(find, StringComparison.Ordinal) ? page.Replace(find, with, StringComparison.Ordinal)
        : throw new InvalidOperationException($"index.html: '{find}' not found");

    // "</script" inside a script would end it early
    private static string ScriptText(string js) => js.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
}
