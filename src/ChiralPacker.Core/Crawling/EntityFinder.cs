using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

public sealed record OwnerEntityHit(
    string EntityId,
    string EntityType,
    string FieldPath);

public sealed record IncomingLinkHit(
    string SourceId,
    string SourceType,
    string FieldPath);

public sealed record FoundTypeObject(
    string ObjectId,
    string TypeName,
    List<OwnerEntityHit> OwnerEntities,
    List<IncomingLinkHit>? IncomingLinks = null);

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
        int limit = 50,
        string? incomingTypePattern = null,
        bool exactIncomingType = false,
        Dictionary<int, IReadOnlyList<TypedObject>>? sharedGroupCache = null)
        => FindByTypePattern(game, pattern, exactType, resolveOwners, includeParentGroups, limit, out _,
            incomingTypePattern, exactIncomingType, sharedGroupCache);

    /// <summary>
    /// Same as the base <c>FindByTypePattern</c> overload but also reports how many RTTI type names
    /// matched the pattern before the instance limit was applied. When <paramref name="incomingTypePattern"/>
    /// is set the search is inverted: references held by objects of the matching incoming source types
    /// are walked and their targets are filtered by <paramref name="pattern"/>.
    /// </summary>
    public static List<FoundTypeObject> FindByTypePattern(
        DecimaGame game,
        string pattern,
        bool exactType,
        bool resolveOwners,
        bool includeParentGroups,
        int limit,
        out int matchedTypeCount,
        string? incomingTypePattern = null,
        bool exactIncomingType = false,
        Dictionary<int, IReadOnlyList<TypedObject>>? sharedGroupCache = null)
    {
        var incomingPattern = incomingTypePattern?.Trim();
        List<(ObjectId Id, string TypeName, List<IncomingLinkHit>? IncomingLinks)> hits;

        if (!string.IsNullOrWhiteSpace(incomingPattern))
        {
            hits = FindByIncomingLinks(game, pattern, exactType, limit, incomingPattern, exactIncomingType,
                sharedGroupCache, out matchedTypeCount);
        }
        else
        {
            var matchedTypes = exactType
                ? new List<string> { pattern }
                : FindMatchingTypeNames(game, pattern);
            matchedTypeCount = matchedTypes.Count;

            hits = [];
            if (exactType || matchedTypes.Count <= 1)
            {
                foreach (var typeName in matchedTypes)
                {
                    if (hits.Count >= limit) break;
                    try
                    {
                        foreach (var (id, type) in game.FindObjects(typeName, includeDerived: false))
                        {
                            hits.Add((id, type.Name, null));
                            if (hits.Count >= limit) break;
                        }
                    }
                    catch
                    {
                        // Ignore non-compound types.
                    }
                }
            }
            else
            {
                // Round-robin across matched types so a high-count type cannot starve the
                // remaining matched types out of the limited result window.
                var enumerators = new List<IEnumerator<(ObjectId Id, ClassTypeInfo Type)>>();
                try
                {
                    foreach (var typeName in matchedTypes)
                    {
                        try
                        {
                            enumerators.Add(game.FindObjects(typeName, includeDerived: false).GetEnumerator());
                        }
                        catch
                        {
                            // Ignore non-compound types.
                        }
                    }

                    var active = new List<IEnumerator<(ObjectId Id, ClassTypeInfo Type)>>(enumerators);
                    while (hits.Count < limit && active.Count > 0)
                    {
                        for (var i = 0; i < active.Count && hits.Count < limit; i++)
                        {
                            var enumerator = active[i];
                            bool hasNext;
                            try
                            {
                                hasNext = enumerator.MoveNext();
                            }
                            catch
                            {
                                // FindObjects is a lazy iterator: non-compound types throw on first MoveNext.
                                hasNext = false;
                            }

                            if (!hasNext)
                            {
                                active.RemoveAt(i--);
                                continue;
                            }

                            var (id, type) = enumerator.Current;
                            hits.Add((id, type.Name, null));
                        }
                    }
                }
                finally
                {
                    foreach (var enumerator in enumerators)
                    {
                        try { enumerator.Dispose(); }
                        catch { /* best-effort cleanup */ }
                    }
                }
            }
        }

        if (!resolveOwners || hits.Count == 0)
        {
            return hits.Select(h => new FoundTypeObject(h.Id.ToString(), h.TypeName, [], h.IncomingLinks)).ToList();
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
            ownersByTarget.GetValueOrDefault(h.Id) ?? [],
            h.IncomingLinks)).ToList();
    }

    /// <summary>
    /// Inverted search: walks every reference held by objects whose type matches
    /// <paramref name="incomingPattern"/> and returns the referenced targets matching
    /// <paramref name="pattern"/>. Reading the source groups (instead of all target candidates)
    /// avoids scanning huge target type populations.
    /// </summary>
    private static List<(ObjectId Id, string TypeName, List<IncomingLinkHit>? IncomingLinks)> FindByIncomingLinks(
        DecimaGame game,
        string pattern,
        bool exactType,
        int limit,
        string incomingPattern,
        bool exactIncomingType,
        Dictionary<int, IReadOnlyList<TypedObject>>? sharedGroupCache,
        out int matchedTypeCount)
    {
        var targetPattern = pattern?.Trim() ?? "";
        var sourceTypes = exactIncomingType
            ? new List<string> { incomingPattern }
            : FindMatchingTypeNames(game, incomingPattern);

        var sources = new List<(ObjectId Id, string TypeName)>();
        foreach (var sourceType in sourceTypes)
        {
            try
            {
                foreach (var (id, type) in game.FindObjects(sourceType, includeDerived: false))
                    sources.Add((id, type.Name));
            }
            catch
            {
                // Ignore non-compound types.
            }
        }

        var groupCache = sharedGroupCache ?? new Dictionary<int, IReadOnlyList<TypedObject>>();
        var incomingByTarget = new Dictionary<ObjectId, List<IncomingLinkHit>>();
        var targetOrder = new List<(ObjectId Id, string TypeName)>();

        foreach (var grp in sources.GroupBy(s => s.Id.GroupId))
        {
            if (!game.Graph.TryGroup(grp.Key, out _)) continue;
            if (!groupCache.TryGetValue(grp.Key, out var objects))
            {
                objects = game.ReadGroup(grp.Key, readSubgroups: false);
                groupCache[grp.Key] = objects;
            }

            var valid = Math.Min(game.ValidObjectCount(grp.Key), objects.Count);
            foreach (var source in grp)
            {
                if (source.Id.ObjectIndex < 0 || source.Id.ObjectIndex >= valid) continue;

                var refs = new List<(ObjectId TargetId, string FieldPath)>();
                CollectIncomingRefs(objects[source.Id.ObjectIndex], "", refs);
                foreach (var (targetId, fieldPath) in refs)
                {
                    var targetType = TryGetObjectTypeName(game, targetId);
                    if (targetType is null || !MatchesTargetType(targetType, targetPattern, exactType)) continue;

                    if (!incomingByTarget.TryGetValue(targetId, out var links))
                    {
                        links = [];
                        incomingByTarget[targetId] = links;
                        targetOrder.Add((targetId, targetType));
                    }

                    var hit = new IncomingLinkHit(source.Id.ToString(), source.TypeName, fieldPath);
                    if (!links.Contains(hit)) links.Add(hit);
                }
            }
        }

        matchedTypeCount = targetOrder
            .Select(t => t.TypeName)
            .Distinct(StringComparer.Ordinal)
            .Count();

        // Deterministic round-robin across target types: no single type consumes the whole limit.
        var queues = targetOrder
            .GroupBy(t => t.TypeName, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new Queue<(ObjectId Id, string TypeName)>(g))
            .ToList();

        var selected = new List<(ObjectId Id, string TypeName, List<IncomingLinkHit>? IncomingLinks)>();
        while (selected.Count < limit && queues.Count > 0)
        {
            for (var i = 0; i < queues.Count && selected.Count < limit; i++)
            {
                var queue = queues[i];
                if (queue.Count == 0)
                {
                    queues.RemoveAt(i--);
                    continue;
                }

                var item = queue.Dequeue();
                selected.Add((item.Id, item.TypeName, incomingByTarget[item.Id]));
            }
        }

        return selected;
    }

    private static void CollectIncomingRefs(
        object? value,
        string path,
        List<(ObjectId TargetId, string FieldPath)> refs)
    {
        if (value is null) return;

        if (value is ObjectRef r)
        {
            refs.Add((r.Id, path));
            return;
        }

        if (value is TypedObject to)
        {
            foreach (var kv in to.Fields)
            {
                var nextPath = string.IsNullOrEmpty(path) ? kv.Key : $"{path}.{kv.Key}";
                CollectIncomingRefs(kv.Value, nextPath, refs);
            }
            return;
        }

        if (value is IReadOnlyList<object?> list)
        {
            for (var i = 0; i < list.Count; i++)
                CollectIncomingRefs(list[i], $"{path}[{i}]", refs);
        }
    }

    private static string? TryGetObjectTypeName(DecimaGame game, ObjectId id)
    {
        if (!game.Graph.TryGroup(id.GroupId, out var group)) return null;
        var valid = Math.Min(game.ValidObjectCount(id.GroupId), group.Types.Count);
        return id.ObjectIndex >= 0 && id.ObjectIndex < valid ? group.Types[id.ObjectIndex].Name : null;
    }

    private static bool MatchesTargetType(string targetType, string pattern, bool exactType)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;
        return exactType
            ? targetType.Equals(pattern, StringComparison.OrdinalIgnoreCase)
            : targetType.Contains(pattern, StringComparison.OrdinalIgnoreCase);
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
