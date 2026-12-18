using System.Data;

namespace DemoBuilder;

/// <summary>
/// Replaces real hospitals, sites and organisations in copied metadata (lookup names, captions,
/// comments) with fictional ones, then checks that none is left.
/// </summary>
public static class Sanitizer
{
    // whole values: site codes too short to replace inside other text
    private static readonly Dictionary<string, string> WholeValues = new(StringComparer.Ordinal)
    {
        ["SEAP"] = "EBP", ["SEAS"] = "EBS", ["WAK"] = "RIV", ["DEW"] = "WVL",
        ["HAL"] = "HIL", ["BEE"] = "BRK", ["HUD"] = "LAK", ["YP"] = "WP",
    };

    // anywhere in a value (case-sensitive)
    private static readonly (string Real, string Fictional)[] Parts =
    [
        (" (York)", ""), (" (not Leeds)", ""),   // site notes on drug and fluid names
        ("SJUH", "NGH"), ("LGI", "SGH"), ("LTHT ", ""), ("St James's", "Northgate"), ("St James", "Northgate"),
        ("Seacroft", "Eastbrook"), ("Dewsbury", "Westvale"), ("Wakefield", "Riverside"), ("Halifax", "Hillcrest"),
        ("Huddersfield", "Lakeside"), ("Harrogate", "Fairmoor"), ("Bradford", "Southfield"), ("Leeds", "Northgate"),
        ("York", "Eastbrook"), ("Hull", "Westvale"), ("Yorkshire", "Northshire"),
    ];

    // must not survive (checked case-insensitively, except the abbreviations)
    private static readonly string[] DeniedNames =
        ["Leeds", "Bradford", "York", "Harrogate", "Halifax", "Huddersfield", "Wakefield", "Dewsbury", "Seacroft",
         "Hull", "St James", "Jimmy", "Infirmary", "Calderdale", "Airedale", "Pinderfields"];
    private static readonly string[] DeniedCodes = ["SJUH", "LGI", "LTHT", "BRI", "HRI", "CRH"];

    public static string Clean(string value)
    {
        if (WholeValues.TryGetValue(value.Trim(), out var whole)) return whole;
        foreach (var (real, fictional) in Parts) value = value.Replace(real, fictional, StringComparison.Ordinal);
        return value;
    }

    public static void CleanTable(DataTable table, params string[] skipColumns)
    {
        var columns = table.Columns.Cast<DataColumn>()
            .Where(c => c.DataType == typeof(string) && !skipColumns.Contains(c.ColumnName)).ToList();
        foreach (DataRow row in table.Rows)
            foreach (var c in columns)
                if (row[c] is string s) row[c] = Clean(s);
    }

    /// <summary>Throws if a real place name or site code is still in any text column.</summary>
    public static void Check(string tableName, DataTable table, params string[] skipColumns)
    {
        var columns = table.Columns.Cast<DataColumn>()
            .Where(c => c.DataType == typeof(string) && !skipColumns.Contains(c.ColumnName)).ToList();
        foreach (DataRow row in table.Rows)
            foreach (var c in columns)
            {
                if (row[c] is not string s) continue;
                string? hit = DeniedNames.FirstOrDefault(n => s.Contains(n, StringComparison.OrdinalIgnoreCase))
                    ?? DeniedCodes.FirstOrDefault(n => ContainsCode(s, n));
                if (hit != null)
                    throw new InvalidOperationException($"Real name '{hit}' left in {tableName}.{c.ColumnName}: '{s}'. Add it to Sanitizer.");
            }
    }

    // an abbreviation as its own word (BRI, not "BRIDGE" or "fibrillation")
    private static bool ContainsCode(string s, string code)
    {
        int i = 0;
        while ((i = s.IndexOf(code, i, StringComparison.Ordinal)) >= 0)
        {
            bool startOk = i == 0 || !char.IsLetter(s[i - 1]);
            bool endOk = i + code.Length == s.Length || !char.IsLetter(s[i + code.Length]);
            if (startOk && endOk) return true;
            i += code.Length;
        }
        return false;
    }
}
