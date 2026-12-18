using System.Data;

namespace DemoBuilder;

public sealed record AttributeInfo(short Id, short DataTypeId, short? TableId, short? LookupTypeId, float? Min, float? Max);

public sealed record LookupInfo(int Id, short LookupTypeId, string Name, string? Code);

/// <summary>
/// The demo's metadata: the rows to write (in order), and what the patient generator needs from
/// them (attribute types, table date attributes, lookups by name).
/// </summary>
public sealed class DemoMetadata
{
    public required List<(string Name, DataTable Table)> TablesToWrite { get; init; }
    public required Dictionary<short, AttributeInfo> Attributes { get; init; }
    public required Dictionary<short, short> TableDateAttributes { get; init; }
    public required List<LookupInfo> Lookups { get; init; }

    /// <summary>One of the metadata tables, by its database name (e.g. "Views").</summary>
    public DataTable Table(string name) => TablesToWrite.First(t => t.Name == name).Table;

    private HashSet<int>? lookupIds;
    public bool HasLookup(int id) => (lookupIds ??= [.. Lookups.Select(l => l.Id)]).Contains(id);

    private readonly Dictionary<(short, string), LookupValue> byName = [];

    /// <summary>The lookup an attribute may take, by its (sanitized) name, e.g. Lookup(4678, "Oral").</summary>
    public LookupValue Lookup(short attributeId, string name)
    {
        if (byName.TryGetValue((attributeId, name), out var found)) return found;
        var match = Candidates(attributeId).FirstOrDefault(l => string.Equals(l.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"No lookup named '{name}' for attribute {attributeId}");
        return byName[(attributeId, name)] = new LookupValue(match.Id);
    }

    /// <summary>A lookup by its code, e.g. a Read code "C10.." for the diagnosis list.</summary>
    public LookupValue LookupByCode(short attributeId, string code)
    {
        var match = Candidates(attributeId).FirstOrDefault(l => string.Equals(l.Code?.Trim(), code, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"No lookup with code '{code}' for attribute {attributeId}");
        return new LookupValue(match.Id);
    }

    // as Photon reads them: a lookup type, or for type -1 (Proton's dictionary) Ids from Min to Max
    private IEnumerable<LookupInfo> Candidates(short attributeId)
    {
        var a = Attributes.TryGetValue(attributeId, out var info) ? info
            : throw new InvalidOperationException($"Attribute {attributeId} is not in the demo metadata");
        return a.LookupTypeId switch
        {
            > 0 => Lookups.Where(l => l.LookupTypeId == a.LookupTypeId),
            -1 when a.Min.HasValue && a.Max.HasValue => Lookups.Where(l => l.LookupTypeId == -1 && l.Id >= a.Min && l.Id <= a.Max),
            _ => throw new InvalidOperationException($"Attribute {attributeId} has no lookups"),
        };
    }
}
