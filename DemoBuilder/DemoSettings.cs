using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace DemoBuilder;

/// <summary>
/// Settings: appsettings.json beside the program, then any Name=value arguments
/// (e.g. <c>Patients=500 Seed=2</c>; a leading - or -- is ignored).
/// </summary>
public sealed class DemoSettings
{
    /// <summary>The real Proton copy. Only its metadata tables are read (views, attributes, lookups..), never patient values.</summary>
    public string SourceConnectionString { get; set; } = "";

    /// <summary>The demo database. Created if missing; emptied and rebuilt on every run.</summary>
    public string TargetConnectionString { get; set; } = "";

    public int Patients { get; set; } = 200;

    /// <summary>Years of history before EndDate.</summary>
    public int Years { get; set; } = 10;

    /// <summary>The same seed (and EndDate) gives the same patients.</summary>
    public int Seed { get; set; } = 1;

    /// <summary>The last date with data; today if not set.</summary>
    public DateOnly? EndDate { get; set; }

    /// <summary>Proton password of the demo user (UserStarters), case-sensitive.</summary>
    public string DemoPassword { get; set; } = "demo";

    /// <summary>
    /// Database: build the demo database (TargetConnectionString). Html: write the demo as one
    /// HTML file (HtmlFile) that runs in a browser without Photon's server or a database.
    /// </summary>
    public string Output { get; set; } = "Database";

    /// <summary>The single-file demo written when Output is Html.</summary>
    public string HtmlFile { get; set; } = "demo.html";

    public bool IsHtml => string.Equals(Output, "Html", StringComparison.OrdinalIgnoreCase);

    public static DemoSettings Load(string[] args)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        var settings = File.Exists(path)
            ? JsonSerializer.Deserialize<DemoSettings>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new()
            : new DemoSettings();

        foreach (string arg in args)
        {
            string a = arg.TrimStart('-', '/');
            int eq = a.IndexOf('=');
            if (eq <= 0) throw new ArgumentException($"Arguments are Name=value, e.g. Patients=300: '{arg}'");
            settings.Set(a[..eq], a[(eq + 1)..]);
        }
        settings.Validate();
        return settings;
    }

    private void Set(string name, string value)
    {
        var p = typeof(DemoSettings).GetProperty(name, BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance)
            ?? throw new ArgumentException($"Unknown setting '{name}'");
        Type t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
        object v = t == typeof(string) ? value
            : t == typeof(int) ? int.Parse(value, CultureInfo.InvariantCulture)
            : t == typeof(DateOnly) ? DateOnly.Parse(value, CultureInfo.InvariantCulture)
            : throw new ArgumentException($"Setting '{name}' can't be set from the command line");
        p.SetValue(this, v);
    }

    private void Validate()
    {
        if (Patients is < 1 or > 100_000) throw new ArgumentException("Patients must be 1 to 100000");
        if (Years is < 1 or > 30) throw new ArgumentException("Years must be 1 to 30");
        if (string.IsNullOrEmpty(DemoPassword)) throw new ArgumentException("DemoPassword is required");
        if (!IsHtml && !string.Equals(Output, "Database", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Output must be Database or Html");
        if (IsHtml && string.IsNullOrWhiteSpace(HtmlFile)) throw new ArgumentException("HtmlFile is required when Output is Html");

        var source = new SqlConnectionStringBuilder(SourceConnectionString);
        var target = new SqlConnectionStringBuilder(TargetConnectionString);
        if (string.IsNullOrWhiteSpace(source.InitialCatalog) || string.IsNullOrWhiteSpace(target.InitialCatalog))
            throw new ArgumentException("Both connection strings need an Initial Catalog (database name)");
        if (string.Equals(target.InitialCatalog, source.InitialCatalog, StringComparison.OrdinalIgnoreCase)
            && string.Equals(NormaliseServer(target.DataSource), NormaliseServer(source.DataSource), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The target database is the source database: refusing to overwrite it");
    }

    // ".", "(local)" and "localhost" are all this machine
    private static string NormaliseServer(string server)
    {
        string s = server.Trim();
        if (s.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        string host = s.Split('\\', ',')[0];
        string rest = s[host.Length..];
        if (host is "." or "(local)" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            host = Environment.MachineName;
        return host + rest;
    }
}
