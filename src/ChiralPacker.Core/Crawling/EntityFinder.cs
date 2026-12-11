using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

public sealed record OwnerEntityHit(
    string EntityId,
    string EntityType,
    string FieldPath);

public sealed record FoundTypeObject(
    string ObjectId,
    string TypeName,
    List<OwnerEntityHit> OwnerEntities);

/// <summary>
/// Automates the GUI odradek discovery workflow:
/// 1) Search RTTI types by keyword (metadata-only, instant)
/// 2) Find instances in streaming_graph.core
/// 3) Reverse-scan their groups (and optional parent groups) to locate owning EntityResource(s).
/// </summary>
public static class EntityFinder
{
    public static List<string> FindMatchingTypeNames(DecimaGame game, string pattern)
    {
        var matches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in game.Graph.Groups)
        {
            foreach (var t in group.Types)
            {
                if (t.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    matches.Add(t.Name);
            }
        }
        return matches.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<FoundTypeObject> FindByTypePattern(
        DecimaGame game,
        string pattern,
        bool exactType = false,
        bool resolveOwners = true,
        bool includeParentGroups = false,
        int limit = 50)
    {
        var matchedTypes = exactType
            ? new List<string> { pattern }
            : FindMatchingTypeNames(game, pattern);

        var hits = new List<(ObjectId Id, string TypeName)>();
        foreach (var typeName in matchedTypes)
        {
            try
            {
                foreach (var (id, type) in game.FindObjects(typeName, includeDerived: false))
                {
                    hits.Add((id, type.Name));
                    if (hits.Count >= limit) break;
                }
            }
            catch
            {
                // Ignore non-compound types.
            }
            if (hits.Count >= limit) break;
        }

        if (!resolveOwners || hits.Count == 0)
        {
            return hits.Select(h => new FoundTypeObject(h.Id.ToString(), h.TypeName, [])).ToList();
        }

        // Batch reverse-reference scans per group so each group is read at most once.
        var ownersByTarget = new Dictionary<ObjectId, List<OwnerEntityHit>>();
        foreach (var grp in hits.GroupBy(h => h.Id.GroupId))
        {
            var targets = grp.Select(h => h.Id).ToHashSet();
            var groupsToScan = new List<int> { grp.Key };
            if (includeParentGroups)
                groupsToScan.AddRange(ReferenceScanner.FindParentGroups(game.Graph, grp.Key));

            var refHits = ReferenceScanner.FindReferences(game, targets, groupsToScan);
            foreach (var r in refHits)
            {
                if (!r.SourceType.EndsWith("EntityResource", StringComparison.Ordinal))
                    continue;
                if (!ownersByTarget.TryGetValue(r.TargetId, out var list))
                {
                    list = [];
                    ownersByTarget[r.TargetId] = list;
                }
                var entry = new OwnerEntityHit(r.SourceId.ToString(), r.SourceType, r.FieldPath);
                if (!list.Contains(entry)) list.Add(entry);
            }
        }

        return hits.Select(h => new FoundTypeObject(
            h.Id.ToString(),
            h.TypeName,
            ownersByTarget.GetValueOrDefault(h.Id) ?? [])).ToList();
    }

    /// <summary>
    /// Resolves patch-resilient <c>seed_types</c> into concrete root <see cref="ObjectId"/>s
    /// (preferring the owning EntityResource, falling back to the component itself).
    /// </summary>
    public static List<ObjectId> ResolveSeedTypes(DecimaGame game, IEnumerable<string> seedTypes, Action<string>? log = null)
    {
        var resolved = new List<ObjectId>();
        foreach (var seedType in seedTypes)
        {
            var found = FindByTypePattern(game, seedType, exactType: true, resolveOwners: true, includeParentGroups: false, limit: 32);
            foreach (var item in found)
            {
                if (item.OwnerEntities.Count > 0)
                {
                    foreach (var owner in item.OwnerEntities)
                    {
                        var oid = ParseId(owner.EntityId);
                        if (!resolved.Contains(oid))
                        {
                            resolved.Add(oid);
                            log?.Invoke($"  seed_type '{seedType}' ({item.ObjectId}) -> owner {owner.EntityId} ({owner.EntityType})");
                        }
                    }
                }
                else
                {
                    var oid = ParseId(item.ObjectId);
                    if (!resolved.Contains(oid))
                    {
                        resolved.Add(oid);
                        log?.Invoke($"  seed_type '{seedType}' -> direct {item.ObjectId}");
                    }
                }
            }
        }
        return resolved;
    }

    private static ObjectId ParseId(string s)
    {
        var parts = s.Split(':');
        return new ObjectId(int.Parse(parts[0]), int.Parse(parts[1]));
    }
}
