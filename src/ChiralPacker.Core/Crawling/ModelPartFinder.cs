using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

public sealed record ModelPartInfo(
    string PartId,
    string TypeName,
    int? NameHash,
    bool IsHideByDefault,
    string? MeshId,
    List<string> TexturePaths,
    List<string> PrimaryNames,
    string? OwnerChain);

public sealed record TexturePathPartHit(
    string TextureSetId,
    List<string> MatchedPaths,
    List<string> ModelPartIds,
    List<string> OwnerEntityIds);

/// <summary>
/// Generic, zero-export ModelPart discovery tool:
/// 1) ListParts: Given any EntityResource / SkinnedModelResource / ArtParts* / ModelPartResource,
///    collects all ModelPartResources and resolves their downstream TextureSet.TextureDesc[].Path
///    artist filenames without decoding textures, meshes, or animations.
/// 2) FindPartsByTexturePath: Searches TextureSet.TextureDesc[].Path by keyword (scoped to a group
///    or across the game) and reverse-traces upward to the owning ModelPartResource(s) &amp; EntityResource(s).
/// </summary>
public static class ModelPartFinder
{
    private static readonly string[] CommonOverlayMarkers =
    [
        "/common/", "common_paint", "blood", "mud", "rust", "dirt", "rain", "wet",
        "chiral_tar", "tar_", "snow", "damage", "scratch", "noise", "detail_", "default_"
    ];

    private static string? TryGetTypeName(DecimaGame game, ObjectId id)
    {
        if (!game.Graph.TryGroup(id.GroupId, out var grp)) return null;
        var valid = Math.Min(game.ValidObjectCount(id.GroupId), grp.Types.Count);
        return (id.ObjectIndex >= 0 && id.ObjectIndex < valid) ? grp.Types[id.ObjectIndex].Name : null;
    }

    private static TypedObject? ReadObjCached(
        DecimaGame game,
        ObjectId id,
        Dictionary<int, IReadOnlyList<TypedObject>> groupCache)
    {
        if (!game.Graph.TryGroup(id.GroupId, out _)) return null;
        if (!groupCache.TryGetValue(id.GroupId, out var objs))
        {
            objs = game.ReadGroup(id.GroupId, readSubgroups: false);
            groupCache[id.GroupId] = objs;
        }
        var valid = Math.Min(game.ValidObjectCount(id.GroupId), objs.Count);
        return (id.ObjectIndex >= 0 && id.ObjectIndex < valid) ? objs[id.ObjectIndex] : null;
    }

    private static bool IsStructuralContainerType(string tName) =>
        tName.EndsWith("EntityResource", StringComparison.Ordinal) ||
        tName.Contains("ModelResource", StringComparison.Ordinal) ||
        tName.Contains("ArtParts", StringComparison.Ordinal) ||
        tName.Contains("SkinnedModel", StringComparison.Ordinal) ||
        tName.Contains("Equipment", StringComparison.Ordinal) ||
        tName.Contains("Costume", StringComparison.Ordinal) ||
        tName.Contains("Prefab", StringComparison.Ordinal) ||
        tName == "ModelPartResource" ||
        tName.EndsWith("ModelPartResource", StringComparison.Ordinal);

    private static bool IsDownstreamMaterialPathType(string tName) =>
        tName is not ("Texture" or "VertexArrayResource" or "IndexArrayResource" or "ShaderResource"
            or "Skeleton" or "SkinnedMeshBoneBoundingBoxes" or "TextureSetPreset" or "TextureSetPresetPacking") &&
        (tName == "TextureSet" ||
         tName.Contains("Mesh", StringComparison.Ordinal) ||
         tName.Contains("Shading", StringComparison.Ordinal) ||
         tName.Contains("RenderEffect", StringComparison.Ordinal) ||
         tName.Contains("Material", StringComparison.Ordinal) ||
         tName.Contains("ModelPart", StringComparison.Ordinal) ||
         tName.Contains("Texture", StringComparison.Ordinal));

    public static List<ModelPartInfo> ListParts(
        DecimaGame game,
        IReadOnlyList<ObjectId> roots,
        string? filterKeyword = null,
        Action<string>? log = null,
        Dictionary<int, IReadOnlyList<TypedObject>>? sharedGroupCache = null)
    {
        var groupCache = sharedGroupCache ?? new Dictionary<int, IReadOnlyList<TypedObject>>();

        // Phase 1: Lightweight BFS using O(1) StreamingGraph type pre-filtering + cached ReadGroup
        var modelPartIds = new List<(ObjectId Id, string Chain)>();
        var seenParts = new HashSet<ObjectId>();
        var visited = new HashSet<ObjectId>();
        var queue = new Queue<(ObjectId Id, int Depth, string Chain)>();

        foreach (var r in roots)
        {
            if (visited.Add(r))
                queue.Enqueue((r, 0, r.ToString()));
        }

        while (queue.Count > 0)
        {
            var (curId, depth, chain) = queue.Dequeue();
            var obj = ReadObjCached(game, curId, groupCache);
            if (obj is null) continue;
            var tName = obj.Type.Name;

            if (tName == "ModelPartResource" || tName.EndsWith("ModelPartResource", StringComparison.Ordinal))
            {
                if (seenParts.Add(curId))
                    modelPartIds.Add((curId, chain));
                if (depth < 8 && obj["ChildModelPartResources"] is IReadOnlyList<object?> children)
                {
                    foreach (var c in children)
                    {
                        if (c is ObjectRef cr && visited.Add(cr.Id))
                            queue.Enqueue((cr.Id, depth + 1, $"{chain} -> {cr.Id}"));
                    }
                }
                continue;
            }

            if (depth >= 7) continue;
            if (depth > 0 && !IsStructuralContainerType(tName)) continue;

            var refs = new HashSet<ObjectId>();
            CollectRefs(obj, refs);
            foreach (var nextId in refs)
            {
                var nt = TryGetTypeName(game, nextId);
                if (nt is not null && IsStructuralContainerType(nt) && visited.Add(nextId))
                    queue.Enqueue((nextId, depth + 1, $"{chain} -> {tName}({nextId})"));
            }
        }

        log?.Invoke($"Discovered {modelPartIds.Count} ModelPartResource(s); resolving downstream TextureSet artist paths...");

        // Phase 2: Downstream walk from all discovered ModelPartResources -> TextureSet using cached groups + O(1) type pruning
        var partToTexPaths = ResolveDownstreamTexturePathsBatched(game, modelPartIds.Select(x => x.Id).ToList(), groupCache);

        var results = new List<ModelPartInfo>();
        foreach (var (partId, chain) in modelPartIds)
        {
            var partObj = ReadObjCached(game, partId, groupCache);
            if (partObj is null) continue;

            int? nameHash = partObj["NameHash"] switch
            {
                int i => i,
                uint u => unchecked((int)u),
                _ => null
            };
            var hideByDefault = partObj["IsHideAndDisableDefault"] is true;
            var meshId = (partObj["MeshResource"] as ObjectRef)?.Id.ToString();

            var texPaths = partToTexPaths.GetValueOrDefault(partId) ?? [];
            var primaryNames = ExtractPrimaryNames(texPaths);

            if (!string.IsNullOrWhiteSpace(filterKeyword))
            {
                var hit = partId.ToString().Contains(filterKeyword, StringComparison.OrdinalIgnoreCase)
                          || texPaths.Any(p => p.Contains(filterKeyword, StringComparison.OrdinalIgnoreCase))
                          || (nameHash?.ToString().Contains(filterKeyword, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!hit) continue;
            }

            results.Add(new ModelPartInfo(
                PartId: partId.ToString(),
                TypeName: partObj.Type.Name,
                NameHash: nameHash,
                IsHideByDefault: hideByDefault,
                MeshId: meshId,
                TexturePaths: texPaths,
                PrimaryNames: primaryNames,
                OwnerChain: chain));
        }

        return results;
    }

    public static List<TexturePathPartHit> FindPartsByTexturePath(
        DecimaGame game,
        string keyword,
        int? scopeGroupId = null,
        bool includeParentGroups = true,
        int limit = 50,
        int maxHops = 5,
        Action<string>? log = null,
        TexturePathIndex? textureIndex = null,
        Dictionary<int, IReadOnlyList<TypedObject>>? sharedGroupCache = null)
    {
        var matchedSets = new List<(ObjectId SetId, List<string> Paths)>();

        if (textureIndex is not null)
        {
            log?.Invoke($"Searching persistent TextureSet index ({textureIndex.TextureSetCount} sets, {textureIndex.TexturePathCount} paths) for '{keyword}'...");
            matchedSets = textureIndex.Search(keyword, scopeGroupId, limit);
        }
        else if (scopeGroupId.HasValue)
        {
            var gid = scopeGroupId.Value;
            log?.Invoke($"Scanning TextureSet objects in group {gid} for '{keyword}'...");
            if (game.Graph.TryGroup(gid, out var grp))
            {
                var valid = Math.Min(game.ValidObjectCount(gid), grp.Types.Count);
                var wanted = new HashSet<int>();
                for (var i = 0; i < valid; i++)
                    if (grp.Types[i].Name == "TextureSet") wanted.Add(i);

                if (wanted.Count > 0)
                {
                    var objs = game.ReadGroupFiltered(gid, wanted, readSubgroups: false, collectPayload: true);
                    foreach (var i in wanted.OrderBy(x => x))
                    {
                        if (i >= objs.Count) continue;
                        var paths = ExtractTextureSetPaths(objs[i])
                            .Where(p => p.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (paths.Count > 0)
                        {
                            matchedSets.Add((new ObjectId(gid, i), paths));
                            if (matchedSets.Count >= limit) break;
                        }
                    }
                }
            }
        }
        else
        {
            log?.Invoke($"Scanning TextureSet objects across game for '{keyword}' (limit {limit})...");
            var allSets = RttiTypeIndex.GetOrBuild(game).GetObjects("TextureSet");
            foreach (var grp in allSets.GroupBy(id => id.GroupId).OrderBy(g => g.Key))
            {
                var wanted = grp.Select(id => id.ObjectIndex).ToHashSet();
                var objs = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
                var valid = Math.Min(game.ValidObjectCount(grp.Key), objs.Count);
                foreach (var oid in grp)
                {
                    if (oid.ObjectIndex >= valid) continue;
                    var o = objs[oid.ObjectIndex];
                    var paths = ExtractTextureSetPaths(o)
                        .Where(p => p.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (paths.Count > 0)
                    {
                        matchedSets.Add((oid, paths));
                        if (matchedSets.Count >= limit) break;
                    }
                }
                if (matchedSets.Count >= limit) break;
            }
        }

        if (matchedSets.Count == 0) return [];

        log?.Invoke($"Matched {matchedSets.Count} TextureSet(s); reverse-tracing upward to ModelPartResource(s)...");

        // Build parent group map once from StreamingGraph metadata
        var parentMap = new Dictionary<int, List<int>>();
        var groupObjCount = new Dictionary<int, int>();
        foreach (var g in game.Graph.Groups)
        {
            groupObjCount[g.Id] = game.ValidObjectCount(g.Id);
            foreach (var sg in g.SubGroups)
            {
                if (!parentMap.TryGetValue(sg.Id, out var plist))
                    parentMap[sg.Id] = plist = [];
                plist.Add(g.Id);
            }
        }

        var groupCache = sharedGroupCache ?? new Dictionary<int, IReadOnlyList<TypedObject>>();
        var indexedGroups = new HashSet<int>();
        var reverseEdges = new Dictionary<ObjectId, List<(ObjectId SourceId, string SourceType)>>();

        void EnsureIndexed(int gid)
        {
            if (!indexedGroups.Add(gid)) return;
            if (!game.Graph.TryGroup(gid, out _)) return;
            if (!groupCache.TryGetValue(gid, out var objs))
            {
                objs = game.ReadGroup(gid, readSubgroups: false);
                groupCache[gid] = objs;
            }
            var valid = Math.Min(game.ValidObjectCount(gid), objs.Count);
            for (var i = 0; i < valid; i++)
            {
                var o = objs[i];
                var sid = new ObjectId(gid, i);
                var stype = o.Type.Name;
                var refs = new HashSet<ObjectId>();
                CollectRefs(o, refs);
                foreach (var tid in refs)
                {
                    if (!reverseEdges.TryGetValue(tid, out var list))
                        reverseEdges[tid] = list = [];
                    list.Add((sid, stype));
                }
            }
        }

        // Reverse BFS from all matched TextureSets
        var partsBySeed = new Dictionary<ObjectId, HashSet<string>>();
        var entitiesBySeed = new Dictionary<ObjectId, HashSet<string>>();
        var frontier = new Dictionary<ObjectId, HashSet<ObjectId>>(); // currentNode -> set of seed TextureSets
        var visitedPerSeed = new Dictionary<ObjectId, HashSet<ObjectId>>();

        foreach (var (sid, _) in matchedSets)
        {
            visitedPerSeed[sid] = [sid];
            frontier[sid] = [sid];
            partsBySeed[sid] = [];
            entitiesBySeed[sid] = [];
        }

        for (var hop = 1; hop <= maxHops && frontier.Count > 0; hop++)
        {
            var groupsNeeded = new HashSet<int>();
            foreach (var tid in frontier.Keys)
            {
                groupsNeeded.Add(tid.GroupId);
                if (includeParentGroups && parentMap.TryGetValue(tid.GroupId, out var parents))
                {
                    foreach (var pid in parents.OrderBy(p => groupObjCount.GetValueOrDefault(p, int.MaxValue)).Take(48))
                        groupsNeeded.Add(pid);
                }
            }

            foreach (var gid in groupsNeeded.Where(g => !indexedGroups.Contains(g)))
                EnsureIndexed(gid);

            var nextFrontier = new Dictionary<ObjectId, HashSet<ObjectId>>();
            foreach (var (tid, seeds) in frontier)
            {
                if (!reverseEdges.TryGetValue(tid, out var incoming)) continue;
                foreach (var (srcId, srcType) in incoming)
                {
                    if (!groupsNeeded.Contains(srcId.GroupId)) continue;
                    foreach (var seed in seeds)
                    {
                        if (!visitedPerSeed[seed].Add(srcId)) continue;

                        if (srcType == "ModelPartResource" || srcType.EndsWith("ModelPartResource", StringComparison.Ordinal))
                        {
                            partsBySeed[seed].Add(srcId.ToString());
                        }
                        if (srcType.EndsWith("EntityResource", StringComparison.Ordinal))
                        {
                            entitiesBySeed[seed].Add($"{srcId}({srcType})");
                            continue; // stop expanding past EntityResource
                        }

                        if (hop < maxHops)
                        {
                            if (!nextFrontier.TryGetValue(srcId, out var nset))
                                nextFrontier[srcId] = nset = [];
                            if (nset.Count < 12) nset.Add(seed);
                        }
                    }
                }
            }
            frontier = nextFrontier;
        }

        return matchedSets.Select(m => new TexturePathPartHit(
            TextureSetId: m.SetId.ToString(),
            MatchedPaths: m.Paths,
            ModelPartIds: partsBySeed[m.SetId].OrderBy(x => x, StringComparer.Ordinal).ToList(),
            OwnerEntityIds: entitiesBySeed[m.SetId].OrderBy(x => x, StringComparer.Ordinal).ToList())).ToList();
    }

    private static Dictionary<ObjectId, List<string>> ResolveDownstreamTexturePathsBatched(
        DecimaGame game,
        List<ObjectId> partIds,
        Dictionary<int, IReadOnlyList<TypedObject>> groupCache)
    {
        var pathsByPart = new Dictionary<ObjectId, HashSet<string>>();
        var visitedByPart = new Dictionary<ObjectId, HashSet<ObjectId>>();
        var frontier = new Dictionary<ObjectId, HashSet<ObjectId>>(); // nodeId -> set of origin partIds

        foreach (var pid in partIds)
        {
            pathsByPart[pid] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            visitedByPart[pid] = [pid];
            if (!frontier.TryGetValue(pid, out var set)) frontier[pid] = set = [];
            set.Add(pid);
        }

        for (var depth = 0; depth <= 5 && frontier.Count > 0; depth++)
        {
            var nextFrontier = new Dictionary<ObjectId, HashSet<ObjectId>>();

            foreach (var (curId, origins) in frontier)
            {
                var obj = ReadObjCached(game, curId, groupCache);
                if (obj is null) continue;
                var tName = obj.Type.Name;

                if (tName == "TextureSet")
                {
                    var tsPaths = ExtractTextureSetPaths(obj);
                    foreach (var orig in origins)
                        foreach (var p in tsPaths)
                            pathsByPart[orig].Add(p);
                    continue;
                }

                if (depth >= 5) continue;

                var refs = new HashSet<ObjectId>();
                CollectRefs(obj, refs);
                foreach (var nextId in refs)
                {
                    var nt = TryGetTypeName(game, nextId);
                    if (nt is null || !IsDownstreamMaterialPathType(nt)) continue;
                    foreach (var orig in origins)
                    {
                        if (!visitedByPart[orig].Add(nextId)) continue;
                        if (!nextFrontier.TryGetValue(nextId, out var nset)) nextFrontier[nextId] = nset = [];
                        nset.Add(orig);
                    }
                }
            }

            frontier = nextFrontier;
        }

        var result = new Dictionary<ObjectId, List<string>>();
        foreach (var (pid, set) in pathsByPart)
            result[pid] = set.OrderBy(p => IsCommonOverlay(p) ? 1 : 0).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        return result;
    }

    private static List<string> ExtractTextureSetPaths(TypedObject texSet)
    {
        var list = new List<string>();
        if (texSet["TextureDesc"] is IReadOnlyList<object?> descs)
        {
            foreach (var item in descs)
            {
                if (item is TypedObject td && td.Get<string>("Path") is { Length: > 0 } path)
                    list.Add(path);
            }
        }
        return list;
    }

    private static List<string> ExtractPrimaryNames(List<string> texPaths)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in texPaths)
        {
            var file = p;
            var slash = file.LastIndexOfAny(['/', '\\']);
            if (slash >= 0) file = file[(slash + 1)..];
            var dot = file.LastIndexOf('.');
            if (dot > 0) file = file[..dot];
            // Strip channel suffixes like _clr, _nmt, _occ, _rgh, _rfl, _msk, _alp, _v00
            foreach (var suf in new[] { "_clr", "_nmt", "_occ", "_rgh", "_rfl", "_msk", "_mask", "_alp", "_alpha", "_misc", "_emi", "_emissive" })
            {
                if (file.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                {
                    file = file[..^suf.Length];
                    break;
                }
            }
            if (seen.Add(file))
                names.Add(file);
            if (names.Count >= 4) break;
        }
        return names;
    }

    private static bool IsCommonOverlay(string path) =>
        CommonOverlayMarkers.Any(m => path.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static void CollectRefs(object? value, HashSet<ObjectId> refs)
    {
        if (value is null) return;
        if (value is ObjectRef r) { refs.Add(r.Id); return; }
        if (value is TypedObject to)
        {
            foreach (var kv in to.Fields)
                CollectRefs(kv.Value, refs);
            return;
        }
        if (value is IReadOnlyList<object?> list)
        {
            for (var i = 0; i < list.Count; i++)
                CollectRefs(list[i], refs);
        }
    }
}
