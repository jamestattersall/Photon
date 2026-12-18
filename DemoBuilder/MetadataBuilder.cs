using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;
using Serilog;

namespace DemoBuilder;

/// <summary>
/// Reads the metadata the demo's screens need from the source database (never patient values),
/// applies <see cref="Screens"/>, adds the menus and demo user, and sanitizes the text.
/// </summary>
public static class MetadataBuilder
{
    public static DemoMetadata Build(string sourceConnectionString, string demoPassword)
    {
        using var cn = new SqlConnection(sourceConnectionString);
        cn.Open();

        // ---- views: copied, then custom
        short[] copiedIds = [.. Screens.Copied.Select(v => v.Id)];
        DataTable views = Load(cn, $"SELECT * FROM Views WHERE Id IN ({Ids(copiedIds)})");
        DataTable viewAttributes = Load(cn, $"SELECT * FROM ViewAttributes WHERE ViewId IN ({Ids(copiedIds)})");
        DataTable captions = Load(cn, $"SELECT * FROM ViewCaptions WHERE ViewId IN ({Ids(copiedIds)})");

        foreach (var spec in Screens.Copied)
        {
            DataRow view = views.Select($"Id = {spec.Id}").SingleOrDefault()
                ?? throw new InvalidOperationException($"View {spec.Id} is not in the source database");
            if (spec.Name != null) view["Name"] = spec.Name;
            if (spec.NRows.HasValue) view["NRows"] = spec.NRows.Value;
            foreach (short a in spec.DropAttributes ?? [])
                Delete(viewAttributes, $"ViewId = {spec.Id} AND AttributeId = {a}");
            foreach (short seq in spec.DropCaptions ?? [])
                Delete(captions, $"ViewId = {spec.Id} AND Seq = {seq}");
            foreach (var (seq, text) in spec.RenameCaptions ?? [])
                captions.Select($"ViewId = {spec.Id} AND Seq = {seq}").Single()["Caption"] = text;
        }

        foreach (var cv in Screens.Custom)
        {
            DataRow v = views.NewRow();
            v["Id"] = cv.Id; v["Name"] = cv.Name; v["NRows"] = cv.NRows; v["NItems"] = (short)cv.Attributes.Length;
            v["TableId"] = cv.TableId; v["EntityTypeId"] = Screens.PatientEntityType;
            views.Rows.Add(v);
            short seq = 0;
            foreach (var (attributeId, x, y) in cv.Attributes)
            {
                DataRow va = viewAttributes.NewRow();
                va["ViewId"] = cv.Id; va["Seq"] = seq++; va["AttributeId"] = attributeId; va["X"] = x; va["Y"] = y;
                viewAttributes.Rows.Add(va);
            }
            seq = 0;
            foreach (var (text, x, y) in cv.Captions)
            {
                DataRow c = captions.NewRow();
                c["ViewId"] = cv.Id; c["Seq"] = seq++; c["Caption"] = text; c["X"] = x; c["Y"] = y;
                captions.Rows.Add(c);
            }
        }

        // ---- entity type, index types
        DataTable entityTypes = Load(cn, $"SELECT * FROM EntityTypes WHERE Id = {Screens.PatientEntityType}");
        if (entityTypes.Rows.Count != 1) throw new InvalidOperationException("The source has no patient entity type");
        entityTypes.Rows[0]["IdLineViewId"] = Screens.IdLineView;
        DataTable indexTypes = Load(cn, $"SELECT * FROM IndexTypes WHERE Id IN ({Ids(Screens.IndexTypes)})");
        foreach (DataRow r in indexTypes.Rows) r["IdLineViewId"] = (short)0;   // the entity type's ID line

        // ---- tables
        short[] tableIds = [.. views.Rows.Cast<DataRow>().Select(r => (short)r["TableId"]).Distinct()];
        DataTable tables = Load(cn, $"SELECT * FROM Tables WHERE Id IN ({Ids(tableIds)})");
        foreach (var (id, name, dateAttributeId) in Screens.NewTables)
        {
            if (tables.Select($"Id = {id}").Length > 0) continue;
            DataRow t = tables.NewRow();
            t["Id"] = id; t["EntityTypeId"] = Screens.PatientEntityType; t["Name"] = name; t["DateAttributeId"] = dateAttributeId;
            tables.Rows.Add(t);
        }
        foreach (var (id, name) in Screens.TableNames)
            foreach (DataRow r in tables.Select($"Id = {id}")) r["Name"] = name;
        var missingTables = tableIds.Where(id => tables.Select($"Id = {id}").Length == 0).ToList();
        if (missingTables.Count > 0) throw new InvalidOperationException($"Tables not found: {string.Join(", ", missingTables)}");

        // ---- attributes: those on the views, the tables' date attributes and the entity type's Id attribute
        var attributeIds = viewAttributes.Rows.Cast<DataRow>().Select(r => (short)r["AttributeId"])
            .Concat(tables.Rows.Cast<DataRow>().Select(r => (short)r["DateAttributeId"]).Where(id => id > 0))
            .Append((short)entityTypes.Rows[0]["IdAttributeId"])
            .Distinct().ToHashSet();
        var newIds = Screens.NewAttributes.Select(a => a.Id).ToHashSet();
        DataTable attributes = Load(cn, $"SELECT * FROM Attributes WHERE Id IN ({Ids(attributeIds.Except(newIds))})");
        foreach (var na in Screens.NewAttributes)
        {
            DataRow a = attributes.NewRow();
            a["Id"] = na.Id; a["DataTypeId"] = na.DataTypeId; a["EntityTypeId"] = Screens.PatientEntityType; a["TableId"] = na.TableId;
            a["Name"] = na.Name; a["Comment"] = na.Comment; a["DisplayLength"] = na.DisplayLength;
            a["Format"] = (object?)na.Format ?? DBNull.Value; a["LookupTypeId"] = (object?)na.LookupTypeId ?? DBNull.Value;
            attributes.Rows.Add(a);
        }
        var missingAttributes = attributeIds.Where(id => attributes.Select($"Id = {id}").Length == 0).ToList();
        if (missingAttributes.Count > 0) throw new InvalidOperationException($"Attributes not found: {string.Join(", ", missingAttributes)}");

        foreach (DataRow a in attributes.Rows)
        {
            a["Quark"] = DBNull.Value;   // no Quark procedures in the demo: values are stored instead
            if (a["DateAttributeId"] is short d && !attributeIds.Contains(d)) a["DateAttributeId"] = DBNull.Value;
            if (Screens.AttributeChanges.TryGetValue((short)a["Id"], out var change))
            {
                if (change.DisplayLength.HasValue) a["DisplayLength"] = change.DisplayLength.Value;
                if (change.Min.HasValue) a["Min"] = change.Min.Value;
                if (change.Max.HasValue) a["Max"] = change.Max.Value;
                if (change.Comment != null) a["Comment"] = change.Comment;
            }
        }

        // ---- lookups: whole lookup types, and the dictionary (type -1) ranges the attributes use
        var attributeInfos = attributes.Rows.Cast<DataRow>().Select(r => new AttributeInfo(
            (short)r["Id"], (short)r["DataTypeId"], NullableShort(r["TableId"]), NullableShort(r["LookupTypeId"]),
            r["Min"] is float mn ? mn : null, r["Max"] is float mx ? mx : null)).ToDictionary(a => a.Id);

        var lookupTypeIds = attributeInfos.Values.Where(a => a.LookupTypeId.HasValue).Select(a => a.LookupTypeId!.Value).Distinct().ToList();
        DataTable lookupTypes = Load(cn, $"SELECT * FROM LookupTypes WHERE Id IN ({Ids(lookupTypeIds)})");

        var where = new StringBuilder($"LookupTypeId IN ({Ids(lookupTypeIds.Where(t => t > 0))})");
        foreach (var a in attributeInfos.Values.Where(a => a.LookupTypeId == -1 && a.Min.HasValue && a.Max.HasValue))
            where.Append($" OR (LookupTypeId = -1 AND Id BETWEEN {(int)a.Min!.Value} AND {(int)a.Max!.Value})");
        DataTable lookups = Load(cn, $"SELECT * FROM Lookups WHERE {where}");

        DataTable dataTypes = Load(cn, "SELECT * FROM DataTypes");

        // ---- menus and the demo user (column sets from the source's tables)
        DataTable menus = Load(cn, "SELECT TOP 0 * FROM Menus");
        DataTable menuItems = Load(cn, "SELECT TOP 0 * FROM MenuItems");
        var tabularViews = views.Rows.Cast<DataRow>().Where(r => (short)r["TableId"] != -1).Select(r => (short)r["Id"]).ToHashSet();
        var viewIds = views.Rows.Cast<DataRow>().Select(r => (short)r["Id"]).ToHashSet();
        foreach (var m in Screens.Menus)
        {
            DataRow menu = menus.NewRow();
            menu["Id"] = m.Id; menu["Name"] = m.Name; menu["EntityTypeId"] = Screens.PatientEntityType;
            menus.Rows.Add(menu);
            foreach (var item in m.Items)
            {
                if (item.Function == "SCRN" && !viewIds.Contains(item.Parameter1))
                    throw new InvalidOperationException($"Menu {m.Id} item '{item.Name}' shows view {item.Parameter1}, which is not in the demo");
                DataRow mi = menuItems.NewRow();
                mi["MenuId"] = m.Id; mi["Seq"] = item.Seq; mi["Name"] = item.Name; mi["Function"] = item.Function;
                mi["Flags"] = (byte)(item.Function == "" ? 0 : item.Function == "SCRN" ? 5 : 1);
                mi["Priv1"] = (byte)0; mi["Priv2"] = (byte)0;
                mi["NextMenuId"] = item.NextMenuId;
                // a screen with rows to page through brings up the tabular menu, as in Proton
                mi["StartMenuId"] = item.Function == "SCRN" && tabularViews.Contains(item.Parameter1) ? Screens.TabularMenu : item.StartMenuId;
                mi["Parameter1"] = item.Parameter1; mi["Parameter2"] = (short)0; mi["Parameter3"] = (short)0; mi["Parameter4"] = (short)0;
                menuItems.Rows.Add(mi);
            }
        }

        DataTable userStarters = Load(cn, "SELECT TOP 0 * FROM UserStarters");
        DataRow user = userStarters.NewRow();
        user["Id"] = (short)1; user["UserCode"] = Obfuscate(demoPassword); user["UserName"] = "Demo user";
        user["FunctionId"] = (short)1; user["Priv"] = (short)255; user["Parameter"] = Screens.Menus[0].Id;
        user["EntityTypeId"] = Screens.PatientEntityType; user["IdLineViewId"] = Screens.IdLineView; user["IndexTypeId"] = (short)1;
        userStarters.Rows.Add(user);

        var toWrite = new List<(string, DataTable)>
        {
            ("DataTypes", dataTypes), ("EntityTypes", entityTypes), ("IndexTypes", indexTypes), ("Tables", tables),
            ("Attributes", attributes), ("LookupTypes", lookupTypes), ("Lookups", lookups),
            ("Views", views), ("ViewAttributes", viewAttributes), ("ViewCaptions", captions),
            ("Menus", menus), ("MenuItems", menuItems), ("UserStarters", userStarters),
        };
        foreach (var (name, table) in toWrite)
        {
            string[] skip = name == "UserStarters" ? ["UserCode"] : [];
            Sanitizer.CleanTable(table, skip);
            Sanitizer.Check(name, table, skip);
        }

        Log.Information("Metadata: {Views} views, {Attributes} attributes, {Tables} tables, {Lookups} lookups, {Menus} menus",
            views.Rows.Count, attributes.Rows.Count, tables.Rows.Count, lookups.Rows.Count, menus.Rows.Count);

        return new DemoMetadata
        {
            TablesToWrite = toWrite,
            Attributes = attributeInfos,
            TableDateAttributes = tables.Rows.Cast<DataRow>().ToDictionary(r => (short)r["Id"], r => (short)r["DateAttributeId"]),
            Lookups = [.. lookups.Rows.Cast<DataRow>().Select(r => new LookupInfo(
                (int)r["Id"], (short)r["LookupTypeId"], (string)r["Name"], r["Code"] as string))],
        };
    }

    private static DataTable Load(SqlConnection cn, string sql)
    {
        using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 300 };
        using var reader = cmd.ExecuteReader();
        var table = new DataTable();
        table.Load(reader);
        foreach (DataColumn c in table.Columns) { c.ReadOnly = false; c.AllowDBNull = true; }
        return table;
    }

    private static void Delete(DataTable table, string filter)
    {
        foreach (DataRow r in table.Select(filter)) r.Delete();
        table.AcceptChanges();
    }

    // Ids are numbers from this program, never text from the database or user
    private static string Ids<T>(IEnumerable<T> ids) where T : struct
    {
        string s = string.Join(", ", ids);
        return s.Length == 0 ? "NULL" : s;
    }

    private static short? NullableShort(object o) => o is short s ? s : null;

    // UserStarters.UserCode holds the Proton password XORed with 31 (ProtonRepository.Decrypt)
    private static string Obfuscate(string password) => new([.. password.Select(c => (char)(c ^ 31))]);
}
