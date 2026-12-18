using Dapper;
using Microsoft.Data.SqlClient;
using Serilog;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Transactions;

namespace Photon;

public class ProtonRepository
{
    private readonly string _connectionString;
    public ProtonRepository(string connectionString)
    {
        _connectionString = connectionString;
        SqlMapper.AddTypeHandler(new SqlDateOnlyTypeHandler());
        SqlMapper.AddTypeHandler(new SqlTimeOnlyTypeHandler());
    }
    public async Task<UserStarter> TryLogin(string pwd, string? userName = null)
    {
        var encrypted = Decrypt(pwd);
        UserStarter? userStarter;
        using (var cn = new SqlConnection(_connectionString))
        {
            await cn.OpenAsync();
            // The SQL login and database user the app connects as (under IIS with Integrated Security,
            // the app pool identity, not the person logging in): needs no table permissions to read.
            var (sqlLogin, dbUser) = await cn.QuerySingleAsync<(string, string)>("SELECT SUSER_SNAME(), USER_NAME()");
            Log.Information("Logged into database {Database} on {Server} for {UserName} as SQL login {SqlLogin} (database user {DbUser}).",
                cn.Database, cn.DataSource, userName, sqlLogin, dbUser);
            userStarter = await cn.QueryFirstOrDefaultAsync<UserStarter>("SELECT top 1 * FROM UserStarters WHERE UserCode COLLATE Latin1_General_CS_AS = @userCode COLLATE Latin1_General_CS_AS",
                new { userCode = encrypted });
        }

        if (userStarter != null)
        {
            Log.Information("Proton password in the database matches the input for {UserName}.", userName);
            Log.Information("Loading metadata for {UserName}: menu {MenuId}, entity type {EntityTypeId}.",
                userName, userStarter.MenuId, userStarter.EntityTypeId);
            // MenuId is 0 when the user's starter function isn't a menu: use the first menu instead
            var menuId = userStarter.MenuId;
            if (menuId == 0)
            {
                menuId = await GetSingleAsync<int?>("SELECT MIN(Id) FROM Menus", new { }) ?? 0;
            }
            userStarter.Menu = await GetMenu(menuId);
        }
        return userStarter!;
    }

    public async Task<IEnumerable<ViewText>> GetViewCaptions(int viewId)
    {

        return await GetResultAsync<ViewText>(
            "SELECT Caption text, x,y FROM ViewCaptions WHERE ViewId=@viewId",
            new { ViewId = viewId }
        );
    }

    public async Task<IEnumerable<ViewValue>> GetViewValues(int viewId, int entityId, int page = 0)
    {
        return await GetResultAsync<ViewValue>(
            "SELECT attributeId, Seq, Value Text  FROM GetViewValues(@viewId, @entityId, @page)",
            new { ViewId = viewId, EntityId = entityId, Page = page }
        );
    }

    public async Task<IEnumerable<IdValue>> GetIdValues(int entityId)
    {
        return await GetResultAsync<IdValue>(
            "SELECT Value text, x FROM GetEntityIdLine(@entityId)",
            new {EntityId = entityId }
        );
    }
    public async Task<string> GetLongText(int entityId, int attributeId, int seq)
    {
        using var connection = new SqlConnection(_connectionString);

        var result = await connection.ExecuteScalarAsync<string>("SELECT Value FROM ValueLongTexts WHERE EntityId=@EntityId AND AttributeId=@AttributeId AND Seq=@Seq",
                new { EntityId = entityId, AttributeId = attributeId, Seq = seq });

        if (result is null)
        {
            return "String not found.";
        }

        return result;
    }
    public async Task<AttributeConfig> GetAttributeConfig(int attributeId)
    {
        using var cn = new SqlConnection(_connectionString);

        using var multi = await cn.QueryMultipleAsync(@"
SELECT a.Id,  a.Name, a.Comment, t.Name [DataType] , [Max], [Min], a.LookupTypeId, lt.Name LookupType, a.Quark, a.DateAttributeId
FROM Attributes a 
LEFT JOIN DataTypes t on t.Id=a.DataTypeId
LEFT JOIN LookupTypes lt on lt.Id=a.LookupTypeId
WHERE a.Id=@AttributeId

SELECT top 20 l.Id, l.Name 
FROM Attributes a
INNER JOIN Lookups l on (a.LookupTypeId>0 AND l.LookupTypeId=a.LookupTypeId) OR (a.lookupTypeId=-1 AND l.id>=a.Min AND l.id <=a.max)
WHERE a.Id=@attributeId",
        new { AttributeId = attributeId });

        AttributeConfig attributeConfig = await multi.ReadFirstAsync<AttributeConfig>();
        attributeConfig.Lookups = [.. await multi.ReadAsync<IndexType>()];
        return attributeConfig;
    }
    public async Task<IEnumerable<IndexType>> GetFilteredLookups(int attributeId, string? searchTerm, int nRows)
    {
        return await GetResultAsync<IndexType>(@"
SELECT top(@NRows) l.id, l.Name
FROM Attributes a
INNER JOIN Lookups l on (a.LookupTypeId>0 AND l.LookupTypeId=a.LookupTypeId) OR (a.lookupTypeId=-1 AND l.id>=a.Min AND l.id <=a.max)
WHERE a.Id=@AttributeId
AND l.Name like @SearchTerm + '%'
ORDER BY l.Name",
        new { AttributeId = attributeId, SearchTerm = AnsiSearchTerm(searchTerm), NRows = nRows });
    }
    // the lookups an attribute may take: its lookup type, or for type -1 (Proton's dictionary) Ids Min..Max
    private const string AttributeLookups = @"
FROM Attributes a
INNER JOIN Lookups l on (a.LookupTypeId>0 AND l.LookupTypeId=a.LookupTypeId) OR (a.lookupTypeId=-1 AND l.id>=a.Min AND l.id <=a.max)
WHERE a.Id=@AttributeId";

    /// <summary>
    /// For the lookup picker: how many lookups an attribute may take and the longest name, with
    /// all of them when there are no more than <paramref name="maxItems"/> (otherwise the page searches).
    /// </summary>
    public async Task<LookupInfo> GetLookupInfo(int attributeId, int maxItems)
    {
        using var cn = new SqlConnection(_connectionString);
        var info = await cn.QuerySingleAsync<LookupInfo>(
            "SELECT COUNT(*) [Count], ISNULL(MAX(LEN(l.Name)), 0) MaxLength" + AttributeLookups,
            new { AttributeId = attributeId });
        if (info.Count <= maxItems)
        {
            info.Items = [.. await cn.QueryAsync<LookupItem>(
                "SELECT l.Id, l.Name, l.Code" + AttributeLookups + " ORDER BY l.Name",
                new { AttributeId = attributeId })];
        }
        return info;
    }

    /// <summary>
    /// Lookups whose name contains the term or whose code starts with it; names starting with it first.
    /// </summary>
    public async Task<IEnumerable<LookupItem>> SearchLookups(int attributeId, string? term, int nRows)
    {
        // the term is matched literally: escape LIKE's wildcards
        string literal = (term ?? "").Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
        return await GetResultAsync<LookupItem>(@"
SELECT TOP (@NRows) l.Id, l.Name, l.Code" + AttributeLookups + @"
AND (l.Name LIKE '%' + @Term + '%' OR l.Code LIKE @Term + '%')
ORDER BY CASE WHEN l.Name LIKE @Term + '%' THEN 0 ELSE 1 END, l.Name",
            new { AttributeId = attributeId, Term = AnsiSearchTerm(literal), NRows = Math.Clamp(nRows, 1, 500) });
    }

    public async Task<IEnumerable<IndexType>> GetLookups(int attributeId, int page, int nRows)
    {
        return await GetResultAsync<IndexType>(@"
SELECT l.Id, l.Name 
FROM Attributes a
INNER JOIN Lookups l on (a.LookupTypeId>0 AND l.LookupTypeId=a.LookupTypeId) OR (a.lookupTypeId=-1 AND l.id>=a.Min AND l.id <=a.max)
WHERE a.Id=@AttributeId
ORDER BY l.Name
OFFSET @StartRow ROWS 
FETCH NEXT @NRows ROWS ONLY",
       new { AttributeId = attributeId, StartRow = page * nRows, NRows = nRows });
    }

    public async Task<IEnumerable<ViewAttribute>> GetViewAttributes(int viewId)
    {
        return await GetResultAsync<ViewAttribute>(@"
SELECT AttributeId, a.Name + CASE WHEN a.Comment IS NULL THEN '' ELSE ' ' + a.Comment END [Name], v.X, v.Y, a.DataTypeId, a.DisplayLength,
    a.TableId, CAST(CASE WHEN ISNULL(a.Quark, 0) <> 0 THEN 1 ELSE 0 END AS bit) Calculated
FROM ViewAttributes v 
INNER JOIN Attributes a ON a.Id=v.AttributeId
WHERE v.ViewId = @ViewId",
        new { ViewId = viewId });
    }

    public async Task<IEnumerable<IndexType>> GetIndexTypes(int entityTypeId)
    {
        return await GetResultAsync<IndexType>(
            "SELECT Id, Name FROM IndexTypes WHERE EntityTypeId=@EntityTypeId",
            new { EntityTypeId = entityTypeId }
        );
    }

    public async Task<IEnumerable<EntityType>> GetEntityTypes()
    {
        var ets = await GetResultAsync<EntityType>(
            "SELECT Id, Name, DefaultIndexTypeId, idlineViewId FROM EntityTypes",
            new { }
        );

        foreach (EntityType et in ets)
        {
            et.IndexTypes = await GetIndexTypes(et.Id);
            et.Views = await GetViews(et.Id);
        }

        return ets;
    }

    public async Task<IEnumerable<View>> GetViews(int entityTypeId)
    {
        var vs = await GetResultAsync<View>(@"
SELECT v.Id, v.Name, v.nRows, t.DateAttributeId, v.TableId
FROM Views v
INNER JOIN Tables t ON t.Id = v.TableId
WHERE t.EntityTypeId = @entityTypeId
AND NOT v.Name = ''
ORDER BY v.Name",
        new { EntityTypeId = entityTypeId });

        foreach (View v in vs)
        {
            v.Captions = await GetViewCaptions(v.Id);
            v.ViewAttributes = await GetViewAttributes(v.Id);
        }

        return vs;
    }

    public async Task<IEnumerable<Index>> GetIndexes(int indexTypeId = 1, int page = 0, int nRows = 16, string searchTerm = "")
    {

        if (int.TryParse(searchTerm.Trim(), out int eid))
        {
            return await GetResultAsync<Index>(@"
SELECT Term, EntityId 
FROM Indexes 
WHERE IndexTypeId=@IndexTypeId 
AND EntityId = @entityId",
            new { IndexTypeId = indexTypeId, entityId = eid });
        }
        else
        {
            return await GetResultAsync<Index>(@"
SELECT Term, EntityId 
FROM Indexes 
WHERE IndexTypeId=@IndexTypeId 
AND Term LIKE @term + '%'
ORDER BY Term
OFFSET @startRow ROWS 
FETCH NEXT @Nrows ROWS ONLY",
            new { IndexTypeId = indexTypeId, term = AnsiSearchTerm(searchTerm), StartRow = page * nRows, Nrows = nRows });
        }
    }

    /// <summary>
    /// Search terms compared with varchar(255) columns (Indexes.Term, Lookups.Name).
    /// Dapper sends strings as nvarchar by default; comparing that with a varchar column makes
    /// SQL Server convert the column, which can turn an index seek into a scan.
    /// </summary>
    private static DbString AnsiSearchTerm(string? term) =>
        new() { Value = term, IsAnsi = true, Length = 255 };

    public async Task<IEnumerable<DatedValue>> GetDatedValues(int entityId, short attributeId)
    {
        return await GetResultAsync<DatedValue>(@"
SELECT d.Value [date], n.Value 
FROM ValueNumbers n
INNER JOIN Attributes a on a.Id=n.AttributeId
INNER JOIN Tables t ON t.Id=a.TableId
INNER JOIN ValueDates d on d.EntityId=n.EntityId and d.AttributeId=t.DateAttributeId and d.seq=n.seq
WHERE n.EntityId = @EntityId
AND n.AttributeId = @AttributeId
ORDER BY d.Value",
        new { EntityId = entityId, AttributeId = attributeId });

    }

    public async Task<Menu> GetMenu(int menuId)
    {

        using var cn = new SqlConnection(_connectionString);

        using var multi = await cn.QueryMultipleAsync(@"
SELECT Id, Name FROM Menus WHERE Id=@Id
SELECT Seq, Name, Priv1 , [Function], Flags, Parameter1, Parameter2, Parameter3, Parameter4, NextMenuId, StartMenuId
FROM MenuItems 
WHERE MenuId=@Id
AND Seq < 9
AND LEN([Name]) > 0
AND (
[Function] IN('SCRN', 'CHGE', '1', '2', '3', '5', '6', 'RUNT', 'RUNQ')
OR NextMenuId <> 0 
OR StartMenuId <> 0)",
        new { Id = menuId, MenuId = menuId });

        Menu menu = await multi.ReadFirstAsync<Menu>();
        menu.MenuItems = [.. await multi.ReadAsync<MenuItem>()];
        return menu;
    }

    public async Task<AttributeUse?> GetAttributeUse(int attributeId)
    {
        using var cn = new SqlConnection(_connectionString);

        var parameters = new DynamicParameters();
        parameters.Add("@AttributeId", attributeId);

        var res = await cn.QuerySingleOrDefaultAsync<AttributeUse>("AttributeUse", parameters, commandType: CommandType.StoredProcedure);
        return res;
    }
    public async Task<int> NPages(short viewId, int entityId)
    {
        return await GetSingleAsync<int>(@"
SELECT MAX(CEILING(CAST(d.seq AS FLOAT)/v.NRows)) AS NRows
FROM Views v
INNER JOIN Tables t ON t.Id=v.TableId
INNER JOIN ValueDates d ON d.EntityId=@EntityId AND d.AttributeId=t.DateAttributeId
WHERE v.id=@ViewId
GROUP BY v.NRows",
      new { EntityId = entityId, ViewId = viewId });
    }

    private async Task<IEnumerable<T>> GetResultAsync<T>(string sql, object parameters)
    {

        using var cn = new SqlConnection(_connectionString);
        try
        {
            return await cn.QueryAsync<T>(sql, parameters);
        }
        catch (Exception ex)
        {
            throw (new Exception(ex.Message));
        }
    }

    private async Task<T> GetSingleAsync<T>(string sql, object parameters)
    {

        using var cn = new SqlConnection(_connectionString);
        try
        {
            return await cn.QueryFirstOrDefaultAsync<T>(sql, parameters);
        }
        catch (Exception ex)
        {
            throw (new Exception(ex.Message));
        }
    }

    static string Decrypt(string input)
    {
        var chars = input.ToCharArray();
        byte[] bytes = new byte[chars.Length];
        for (int i = 0; i < chars.Length; i++)
        {
            bytes[i] = Encoding.ASCII.GetBytes(chars[i].ToString())[0];
            //decrypt using XOR 31 (c# ^ 31) 
            bytes[i] ^= 31;
        }
        return Encoding.ASCII.GetString(bytes);
    }
}

public class Entity
{
    public int Id { get; set; }
    public required string Name { get; set; }
}

public class EntityType
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public int DefaultIndexTypeId { get; set; }
    public int IdlineViewId { get; set; }
    public IEnumerable<View> Views { get; set; } = [];
    public IEnumerable<IndexType> IndexTypes { get; set; } = [];
}

public class ViewText
{
    public required string Text { get; set; }
    public byte X { get; set; }
    public byte Y { get; set; }
}

public class IdValue
{
    public required string Text { get; set; }
    public byte X { get; set; }
    public byte Y { get; set; }
    public short DataTypeId { get; set; }
    public short AttributeId { get; set; }
}

public class ViewValue
{
    public short AttributeId { get; set; }
    public int Seq { get; set; }
    public required string Text { get; set; }
}

/// <summary>For the lookup picker: the number of lookups, the longest name, and all of them if few.</summary>
public class LookupInfo
{
    public int Count { get; set; }
    public int MaxLength { get; set; }
    public List<LookupItem>? Items { get; set; }
}

public class LookupItem
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? Code { get; set; }
}




public class AttributeConfig
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? Comment { get; set; }
    public required string DataType { get; set; }
    public string? LookupType { get; set; }
    public int? LookupTypeId { get; set; }
    public float? Max { get; set; }
    public float? Min { get; set; }
    public short? Quark { get; set; }
    public short? DateAttributeId { get; set; }
    public IEnumerable<IndexType> Lookups { get; set; } = [];
}

public class AttributeUse
{
    public int NEntities { get; set; }
    public DateOnly Latest { get; set; }
    public int PerEntity { get; set; }
}

public class Index
{
    public required string Term { get; set; }
    public int EntityId { get; set; }
}

public class IndexType
{
    public required string Name { get; set; }
    public int Id { get; set; }
}

public class View
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public byte NRows { get; set; }
    public short? DateAttributeId { get; set; }
    /// <summary>The table whose rows the view shows (and whose attributes can be changed in it).</summary>
    public short TableId { get; set; }
    public IEnumerable<ViewText> Captions { get; set; } = [];
    public IEnumerable<ViewAttribute> ViewAttributes { get; set; } = [];
}

public class ViewAttribute
{
    public int AttributeId { get; set; }
    public byte DataTypeId { get; set; }
    public string? Name { get; set; }
    public byte DisplayLength { get; set; }
    public byte X { get; set; }
    public byte Y { get; set; }
    public short? TableId { get; set; }
    /// <summary>Has a Quark procedure: worked out, not stored, so it can't be changed.</summary>
    public bool Calculated { get; set; }
}

public class DatedValue
{
    public DateOnly Date { get; set; }
    public float Value { get; set; }
}

public class UserStarter
{
    public int Priv { get; set; }
    public int FunctionId { get; set; }
    public int Parameter { get; set; }
    public int EntityTypeId { get; set; }
    public int IndexTypeId { get; set; }

    public int MenuId
    {
        get
        {
            if (FunctionId == 1) return Parameter;
            else return 0;
        }
    }
    public Menu? Menu { get; set; }
}

public class Menu
{
    public short Id { get; set; }
    public string? Name { get; set; }
    public List<MenuItem> MenuItems { get; set; } = [];
}

public class MenuItem
{
    public byte Seq { get; set; }
    public required string Name { get; set; }
    public byte Priv1 { get; set; }
    public byte Priv2 { get; set; }
    public string? Function { get; set; }
    public byte Flags { get; set; }
    public int? Parameter1 { get; set; }
    public int? Parameter2 { get; set; }
    public int? Parameter3 { get; set; }
    public int? Parameter4 { get; set; }
    public int? NextMenuId { get; set; }
    public int? StartMenuId { get; set; }
    public bool ForEdit
    {
        get
        {
            return (Flags & 32) == 32;
        }
    }
}

public class SqlDateOnlyTypeHandler : SqlMapper.TypeHandler<DateOnly>
{
    public override void SetValue(IDbDataParameter parameter, DateOnly date)
        => parameter.Value = date.ToDateTime(new TimeOnly(0, 0));
    public override DateOnly Parse(object value) => DateOnly.FromDateTime((DateTime)value);
}

public class SqlTimeOnlyTypeHandler : SqlMapper.TypeHandler<TimeOnly>
{
    public override void SetValue(IDbDataParameter parameter, TimeOnly time)
    {
        parameter.Value = time.ToString();
    }

    public override TimeOnly Parse(object value) => TimeOnly.FromTimeSpan((TimeSpan)value);
}
