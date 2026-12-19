using System.Runtime.CompilerServices;
using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

/// <summary>
/// L1 in-memory inverted index from RTTI type name to valid <see cref="ObjectId"/> list,
/// built once per <see cref="DecimaGame"/> instance in a single pass over StreamingGraph metadata.
/// </summary>
public sealed class RttiTypeIndex
{
    private static readonly ConditionalWeakTable<DecimaGame, RttiTypeIndex> Cache = new();

    private readonly Dictionary<string, List<ObjectId>> _objectsByType;
    private readonly Dictionary<string, List<ObjectId>> _objectsByTypeIgnoreCase;

    public IReadOnlyList<string> SortedTypeNames { get; }
    public int TotalIndexedObjects { get; }

    private RttiTypeIndex(
        Dictionary<string, List<ObjectId>> objectsByType,
        Dictionary<string, List<ObjectId>> objectsByTypeIgnoreCase,
        List<string> sortedTypeNames,
        int totalIndexedObjects)
    {
        _objectsByType = objectsByType;
        _objectsByTypeIgnoreCase = objectsByTypeIgnoreCase;
        SortedTypeNames = sortedTypeNames;
        TotalIndexedObjects = totalIndexedObjects;
    }

    public static RttiTypeIndex GetOrBuild(DecimaGame game)
        => Cache.GetValue(game, Build);

    private static RttiTypeIndex Build(DecimaGame game)
    {
        var byType = new Dictionary<string, List<ObjectId>>(StringComparer.Ordinal);
        var total = 0;

        foreach (var group in game.Graph.Groups)
        {
            var valid = Math.Min(game.ValidObjectCount(group.Id), group.Types.Count);
            for (var i = 0; i < valid; i++)
            {
                var name = group.Types[i].Name;
                if (!byType.TryGetValue(name, out var list))
                {
                    list = [];
                    byType[name] = list;
                }
                list.Add(new ObjectId(group.Id, i));
                total++;
            }
        }

        var byTypeIgnoreCase = new Dictionary<string, List<ObjectId>>(byType.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, list) in byType)
        {
            if (!byTypeIgnoreCase.TryGetValue(name, out var merged))
                byTypeIgnoreCase[name] = list;
            else
            {
                var copy = new List<ObjectId>(merged.Count + list.Count);
                copy.AddRange(merged);
                copy.AddRange(list);
                byTypeIgnoreCase[name] = copy;
            }
        }

        var sortedNames = byType.Keys
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x, StringComparer.Ordinal)
            .ToList();

        return new RttiTypeIndex(byType, byTypeIgnoreCase, sortedNames, total);
    }

    public List<string> FindMatchingTypeNames(string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return [.. SortedTypeNames];

        var results = new List<string>();
        foreach (var name in SortedTypeNames)
        {
            if (name.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                results.Add(name);
        }
        return results;
    }

    public IReadOnlyList<ObjectId> GetObjects(string typeName, bool ignoreCase = false)
    {
        if (string.IsNullOrEmpty(typeName))
            return Array.Empty<ObjectId>();

        if (!ignoreCase)
            return _objectsByType.TryGetValue(typeName, out var exact) ? exact : Array.Empty<ObjectId>();

        return _objectsByTypeIgnoreCase.TryGetValue(typeName, out var list) ? list : Array.Empty<ObjectId>();
    }
}
