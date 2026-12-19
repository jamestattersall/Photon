using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Photon;
using Serilog;

namespace DemoBuilder;

/// <summary>
/// Writes the demo as one HTML file that runs without a server: Photon's page (index.html,
/// main.js, graphics.js, petite-vue, the CSS) inlined, with Web/demo-api.js answering its API
/// requests from the demo's data, embedded as gzipped JSON. The admin page (admin.html, admin.js)
/// is embedded too and opens over the main page. The page files are copied from Photon's wwwroot
/// when DemoBuilder is built, so the file matches the current front end.
/// There is no Windows login: the page asks only for the demo's Proton password.
///
/// The metadata goes in as the tables' rows (as the database holds them), and demo-api.js works
/// out the screens, menus and ID line from them as ProtonRepository does, so that changes made in
/// the admin page show on the screens.
/// </summary>
public sealed partial class HtmlWriter(DemoMetadata meta, string password, string sourceConnectionString)
{
    // the tables the admin page edits (AdminRepository.Specs), which the main page is drawn from
    private static readonly string[] MetadataTables =
        ["DataTypes", "EntityTypes", "IndexTypes", "Tables", "Attributes", "LookupTypes", "Lookups",
         "Views", "ViewAttributes", "ViewCaptions", "Menus", "MenuItems"];

    private readonly Dictionary<int, object> patients = [];
    private readonly List<object[]> indexes = [];
    // for AttributeUse: entities with row 1 of each attribute; rows and the latest date of each date attribute
    private readonly Dictionary<short, int> entitiesWithValue = [];
    private readonly Dictionary<short, (int Rows, DateOnly Latest)> dates = [];

    public void Add(PatientData p)
    {
        var values = new Dictionary<string, List<object?>>();
        var longTexts = new Dictionary<string, Dictionary<string, string>>();
        foreach (var (attributeId, seq, value) in ValueSink.Values(p, meta))
        {
            string key = attributeId.ToString(CultureInfo.InvariantCulture);
            if (!values.TryGetValue(key, out var list)) values[key] = list = [];
            while (list.Count < seq) list.Add(null);
            list[seq - 1] = Value(value);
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

    // a value as text as GetViewValues returns it (numbers as SQL casts a real to text, 6 significant
    // digits; ISO dates; hh:mm times; a long text as "Y", its text kept apart), except a lookup: its Id
    // (a JSON number), so that the page shows its current name
    private static object Value(object value) => value switch
    {
        string s => s,
        double n => ((float)n).ToString("G6", CultureInfo.InvariantCulture),
        int n => ((float)n).ToString("G6", CultureInfo.InvariantCulture),
        LookupValue l => l.Id,
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly t => t.ToString("HH:mm", CultureInfo.InvariantCulture),
        LongText => "Y",
        _ => throw new InvalidOperationException($"Unexpected value {value}"),
    };

    public void Write(string path)
    {
        byte[] data = CompressedData();
        string html = Page(Convert.ToBase64String(data), Convert.ToBase64String(Gzip(Encoding.UTF8.GetBytes(AdminPage()))));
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
            patientEntityTypeId = Screens.PatientEntityType,
            tables = MetadataTables.ToDictionary(name => name, name => TableRows(meta.Table(name))),
            // the admin page's tables as GET /Admin/Tables returns them (with their columns), and the child
            // rows each one's delete takes with it; its References and Extras are in demo-api.js
            admin = new
            {
                tables = AdminTables(),
                cascades = AdminRepository.DemoCascades(),
            },
            userStarter = UserStarter(),
            indexes,
            attributeUse = AttributeUses(),
            patients = patients.ToDictionary(p => p.Key.ToString(CultureInfo.InvariantCulture), p => p.Value),
        };

        // as Photon's endpoints serialize (camelCase); dictionary keys (column names) as they are
        return Gzip(JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static byte[] Gzip(byte[] bytes)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize))
        {
            gzip.Write(bytes);
        }
        return buffer.ToArray();
    }

    // a table's rows as column → value, as the database holds them
    private static List<Dictionary<string, object?>> TableRows(DataTable table) => [.. table.Rows.Cast<DataRow>()
        .Select(r => table.Columns.Cast<DataColumn>().ToDictionary(c => c.ColumnName, c => r[c] is DBNull ? null : r[c]))];

    // the specs and columns Photon's admin page gets; the columns come from the source database's
    // INFORMATION_SCHEMA (the demo's tables are made from the source's)
    private IEnumerable<AdminTable> AdminTables()
    {
        var specs = new AdminRepository(sourceConnectionString).GetTables().GetAwaiter().GetResult().ToList();
        foreach (var spec in specs)
        {
            if (!MetadataTables.Contains(spec.Name))
                throw new InvalidOperationException($"The admin page edits {spec.Name}, which the demo doesn't hold: add it to HtmlWriter.MetadataTables");
        }
        return specs;
    }

    private object UserStarter()
    {
        var u = meta.Table("UserStarters").Rows.Cast<DataRow>().First();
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

    // column values whatever their integer type (the tables are loaded from the source's SQL types)
    private static int I(DataRow r, string column) => r[column] is DBNull ? 0 : Convert.ToInt32(r[column], CultureInfo.InvariantCulture);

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

    private static string Web(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "web", file));

    // petite-vue as a function returning what it exports, so it shares an inline module script with the
    // page's own script without their top-level names meeting
    private static string PetiteVue()
    {
        string petiteVue = Web("petite-vue.js");
        var export = ExportList().Match(petiteVue);
        if (!export.Success) throw new InvalidOperationException("petite-vue.js: export list not found");
        string returns = string.Join(", ", export.Groups[1].Value.Split(',')
            .Select(e => e.Trim().Split(" as "))
            .Select(p => p.Length == 2 ? $"{p[1].Trim()}: {p[0].Trim()}" : p[0].Trim()));
        return petiteVue[..export.Index] + $"\nreturn {{ {returns} }};";
    }

    private static string Css() => $"<style>\n{SourceMap().Replace(Web("bootstrap.min.css"), "")}\n</style>";

    private static string Icon() =>
        "data:image/x-icon;base64," + Convert.ToBase64String(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "web", "favicon.ico")));

    private static string CheckModule(string module) => ModuleSyntax().IsMatch(module)
        ? throw new InvalidOperationException("An import or export is left in the inlined scripts") : module;

    private static string Page(string base64Data, string base64Admin)
    {
        string graphics = ExportKeyword().Replace(Web("graphics.js"), "") + "\nreturn { graphics };";
        string main = ImportLine().Replace(Web("main.js"), "");

        string module = CheckModule($$"""
            const { createApp, reactive } = (() => {
            {{PetiteVue()}}
            })();
            const { graphics } = (() => {
            {{graphics}}
            })();
            {{main}}
            """);

        string page = Web("index.html");
        page = Replace(page, "<title>Photon</title>", "<title>Photon (demonstration)</title>");
        page = Replace(page, """<link href="bootstrap.min.css" rel="stylesheet">""", Css());
        page = Replace(page, """href="favicon.ico" """, $"""href="{Icon()}" """);
        // the admin page opens over this one, sharing its data (demo-api.js)
        page = Replace(page, """@click="window.open('admin.html', '_blank')">""", """@click="window.photonApi.openAdmin()">""");
        page = Replace(page, """<script type="module" src="main.js"></script>""",
            $"""
            <script id="photon-demo-data" type="application/octet-stream">{base64Data}</script>
                <script id="photon-demo-admin" type="application/octet-stream">{base64Admin}</script>
                <script>{ScriptText(Web("demo-api.js"))}</script>
                <script type="module">{ScriptText(module)}</script>
            """);
        return page;
    }

    // admin.html with its script inlined, shown in a frame over the main page: its requests go to the
    // main page's photonApi (copied, so the frame's page never holds the main page's objects)
    private static string AdminPage()
    {
        string module = CheckModule($$"""
            const { createApp, reactive } = (() => {
            {{PetiteVue()}}
            })();
            {{ImportLine().Replace(Web("admin.js"), "")}}
            """);

        string page = Web("admin.html");
        page = Replace(page, "<title>Photon admin</title>", "<title>Photon admin (demonstration)</title>");
        page = Replace(page, """<link href="bootstrap.min.css" rel="stylesheet">""", Css());
        page = Replace(page, """href="favicon.ico" """, $"""href="{Icon()}" """);
        page = Replace(page, """<a class="btn btn-sm btn-outline-light" href="./">Back to Photon</a>""",
            """<a class="btn btn-sm btn-outline-light" href="#" onclick="parent.photonApi.closeAdmin(); return false">Back to Photon</a>""");
        page = Replace(page, """
                        Changes are written to the database straight away. ProtonImport's <i>load/update metadata</i>
                        re-syncs these tables from Proton, so it overwrites edits made here and deletes rows that aren't in Proton.
            """.Replace("\r\n", "\n").Trim(),
            "Demonstration: changes apply to this page's copy of the data, and show on the screens when you go back to Photon. They last until the page is reloaded.");
        page = Replace(page, """<script type="module" src="admin.js"></script>""",
            $$"""
            <script>{
                    const copy = x => x === undefined ? undefined : JSON.parse(JSON.stringify(x))
                    window.photonApi = {
                        get: async url => copy(await parent.photonApi.get(url)),
                        post: async (url, body) => copy(await parent.photonApi.post(url, copy(body))),
                    }
                }</script>
                <script type="module">{{ScriptText(module)}}</script>
            """);
        return page;
    }

    private static string Replace(string page, string find, string with)
    {
        // the page files may have either line ending
        string text = page.Replace("\r\n", "\n", StringComparison.Ordinal);
        find = find.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!text.Contains(find, StringComparison.Ordinal)) throw new InvalidOperationException($"Page: '{find}' not found");
        return text.Replace(find, with, StringComparison.Ordinal);
    }

    // "</script" inside a script would end it early
    private static string ScriptText(string js) => js.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
}
