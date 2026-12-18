using System.Data;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ProtonImport.DataContext;
using Serilog;

namespace DemoBuilder;

/// <summary>
/// The demo database: created with ProtonImport's EF model and Sql/Schema.sql (the same schema
/// and functions Photon uses), then emptied and refilled on every run. A dbo.DemoBuildInfo
/// table marks it as built here; an existing database holding data without that mark is never touched.
/// </summary>
public sealed partial class TargetDatabase(string connectionString)
{
    // every table of the EF model (Proton2Context), emptied before a build
    private static readonly string[] ProtonTables =
    [
        "ValueNumbers", "ValueTexts", "ValueDates", "ValueTimes", "ValueLookups", "ValueEntities", "ValueLongTexts",
        "Indexes", "Entities", "ViewAttributes", "ViewCaptions", "Views", "MenuItems", "Menus", "UserStarters",
        "Lookups", "LookupTypes", "Attributes", "Tables", "IndexTypes", "EntityTypes", "DataTypes", "QuarkProcedures",
    ];

    private const string SchemaResource = "ProtonImport.Sql.Schema.sql";

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex GoSeparator();

    private string Database => new SqlConnectionStringBuilder(connectionString).InitialCatalog;

    public void Prepare()
    {
        if (DatabaseExists()) CheckIsDemoDatabase();

        Log.Information("Creating database {Database} and its tables if needed..", Database);
        var options = new DbContextOptionsBuilder<Proton2Context>().UseSqlServer(connectionString).Options;
        using (var ctx = new Proton2Context(options))
        {
            ctx.Database.EnsureCreated();
        }

        ApplySchemaScript();

        Execute(@"IF OBJECT_ID(N'dbo.DemoBuildInfo', N'U') IS NULL
CREATE TABLE dbo.DemoBuildInfo (
    BuiltAt datetime2(0) NOT NULL, Patients int NOT NULL, Years int NOT NULL, Seed int NOT NULL,
    EndDate date NOT NULL, SourceDatabase sysname NOT NULL)");

        Log.Information("Emptying the demo tables..");
        foreach (string table in ProtonTables) Execute($"TRUNCATE TABLE dbo.[{table}]");
        Execute("TRUNCATE TABLE dbo.DemoBuildInfo");
    }

    private bool DatabaseExists()
    {
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" };
        using var cn = new SqlConnection(master.ConnectionString);
        cn.Open();
        using var cmd = new SqlCommand("SELECT DB_ID(@name)", cn);
        cmd.Parameters.AddWithValue("@name", Database);
        return cmd.ExecuteScalar() is not DBNull and not null;
    }

    // an existing database is rebuilt only if it was made here, or holds no patients
    private void CheckIsDemoDatabase()
    {
        bool marked = Scalar<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.DemoBuildInfo', N'U') IS NULL THEN 0 ELSE 1 END") == 1;
        if (marked) return;
        bool hasEntities = Scalar<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.Entities', N'U') IS NULL THEN 0 ELSE 1 END") == 1;
        if (hasEntities && Scalar<int>("SELECT COUNT(*) FROM (SELECT TOP 1 1 x FROM dbo.Entities) e") > 0)
            throw new InvalidOperationException(
                $"Database {Database} already holds patients and was not built by DemoBuilder: refusing to overwrite it. Choose another TargetConnectionString.");
    }

    private void ApplySchemaScript()
    {
        using Stream stream = typeof(Proton2Context).Assembly.GetManifestResourceStream(SchemaResource)
            ?? throw new InvalidOperationException($"Embedded resource {SchemaResource} not found in ProtonImport");
        using StreamReader reader = new(stream);

        Log.Information("Applying Schema.sql (database functions and procedures)..");
        using var cn = new SqlConnection(connectionString);
        cn.Open();
        foreach (string batch in GoSeparator().Split(reader.ReadToEnd()))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            try
            {
                using var cmd = new SqlCommand(batch, cn) { CommandTimeout = 0 };
                cmd.ExecuteNonQuery();
            }
            catch (SqlException ex)
            {
                Log.Warning(ex, "Schema.sql batch failed (continuing)");
            }
        }
    }

    public void WriteMetadata(DemoMetadata meta)
    {
        foreach (var (name, table) in meta.TablesToWrite)
        {
            BulkInsert(connectionString, name, table);
        }
    }

    public void WriteBuildInfo(DemoSettings s, DateOnly end, string sourceDb)
    {
        using var cn = new SqlConnection(connectionString);
        cn.Open();
        using var cmd = new SqlCommand(
            "INSERT dbo.DemoBuildInfo (BuiltAt, Patients, Years, Seed, EndDate, SourceDatabase) VALUES (SYSDATETIME(), @p, @y, @s, @e, @src)", cn);
        cmd.Parameters.AddWithValue("@p", s.Patients);
        cmd.Parameters.AddWithValue("@y", s.Years);
        cmd.Parameters.AddWithValue("@s", s.Seed);
        cmd.Parameters.AddWithValue("@e", end.ToDateTime(TimeOnly.MinValue));
        cmd.Parameters.AddWithValue("@src", sourceDb);
        cmd.ExecuteNonQuery();
    }

    public void LogCounts()
    {
        foreach (string table in ProtonTables)
        {
            int n = Scalar<int>($"SELECT COUNT(*) FROM dbo.[{table}]");
            if (n > 0) Log.Information("  {Table,-16} {Rows,10:N0}", table, n);
        }
    }

    public static void BulkInsert(string connectionString, string tableName, DataTable table)
    {
        if (table.Rows.Count == 0) return;
        using var bulk = new SqlBulkCopy(connectionString, SqlBulkCopyOptions.TableLock)
        {
            DestinationTableName = $"dbo.[{tableName}]",
            BulkCopyTimeout = 0,
            BatchSize = 50_000,
        };
        foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        bulk.WriteToServer(table);
    }

    private void Execute(string sql)
    {
        using var cn = new SqlConnection(connectionString);
        cn.Open();
        using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 0 };
        cmd.ExecuteNonQuery();
    }

    private T Scalar<T>(string sql)
    {
        using var cn = new SqlConnection(connectionString);
        cn.Open();
        using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 0 };
        return (T)Convert.ChangeType(cmd.ExecuteScalar()!, typeof(T));
    }
}
