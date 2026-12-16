using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

public sealed record OwnerEntityCandidate(
    string EntityId,
    string EntityType,
    int Hops,
    string Chain,
    int Score,
    string Verdict,        // "recommended" | "candidate" | "minimal_shell" | "caution_giant"
    bool IsRecommended,
    int ComponentCount,
    int AnimationComponents,
    int SoundComponents,
    int FxComponents,
    int PhysicsComponents,
    int LogicComponents,
    List<string> Reasons);

public sealed record OwnerEntityRankResult(
    string TargetId,
    string TargetType,
    int GroupsScanned,
    long ElapsedMs,
    List<OwnerEntityCandidate> Candidates);

/// <summary>
/// Generic reverse-tracer and ranker that finds all EntityResources owning a given
/// ArtPartsDataResource / ArtPartsModelResource / ModelPartResource / SkinnedModelResource / Mesh
/// and scores which Entity is the most suitable root for full asset export.
/// </summary>
public static class OwnerEntityRanker
{
    public static OwnerEntityRankResult FindBestOwnerEntities(
        DecimaGame game,
        ObjectId targetId,
        bool includeParentGroups = true,
        int maxHops = 6,
        int maxParentGroups = 48,
        Dictionary<int, IReadOnlyList<TypedObject>>? sharedGroupCache = null,
        Action<string>? log = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var groupCache = sharedGroupCache ?? new Dictionary<int, IReadOnlyList<TypedObject>>();

        var targetType = TryGetTypeName(game, targetId)
            ?? throw new KeyNotFoundException($"Object {targetId} not found in packfiles.");

        // Build StreamingGraph parent map (subgroup -> parent groups)
        var parentMap = new Dictionary<int, List<int>>();
        var groupObjCount = new Dictionary<int, int>();
        foreach (var g in game.Graph.Groups)
        {
            groupObjCount[g.Id] = g.Types.Count;
            foreach (var sub in g.SubGroups)
            {
                if (!parentMap.TryGetValue(sub.Id, out var list))
                    parentMap[sub.Id] = list = [];
                list.Add(g.Id);
            }
        }

        // Lazy reverse-edge index per group
        var indexedGroups = new HashSet<int>();
        var reverseEdges = new Dictionary<ObjectId, List<(ObjectId SrcId, string SrcType)>>();

        void EnsureGroupIndexed(int gid)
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

        // Reverse BFS from targetId to discover all owning *EntityResource objects
        var foundEntities = new Dictionary<ObjectId, (string TypeName, int Hops, string Chain)>();
        var visited = new HashSet<ObjectId> { targetId };
        var frontier = new List<(ObjectId Id, string Chain)> { (targetId, $"{targetType}({targetId})") };

        // If target itself is already an EntityResource, include it at hop 0
        if (targetType.EndsWith("EntityResource", StringComparison.Ordinal))
            foundEntities[targetId] = (targetType, 0, $"{targetType}({targetId})");

        for (var hop = 1; hop <= maxHops && frontier.Count > 0; hop++)
        {
            var groupsNeeded = new HashSet<int>();
            foreach (var (tid, _) in frontier)
            {
                groupsNeeded.Add(tid.GroupId);
                if (includeParentGroups && parentMap.TryGetValue(tid.GroupId, out var parents))
                {
                    foreach (var pid in parents.OrderBy(p => groupObjCount.GetValueOrDefault(p, int.MaxValue)).Take(maxParentGroups))
                        groupsNeeded.Add(pid);
                }
            }

            foreach (var gid in groupsNeeded.Where(g => !indexedGroups.Contains(g)))
            {
                log?.Invoke($"  Indexing group {gid} ({groupObjCount.GetValueOrDefault(gid)} objs) at hop {hop}/{maxHops}...");
                EnsureGroupIndexed(gid);
            }

            var nextFrontier = new List<(ObjectId Id, string Chain)>();
            foreach (var (tid, chain) in frontier)
            {
                if (!reverseEdges.TryGetValue(tid, out var incoming)) continue;
                foreach (var (srcId, srcType) in incoming)
                {
                    if (!groupsNeeded.Contains(srcId.GroupId)) continue;
                    if (!visited.Add(srcId)) continue;

                    var nextChain = $"{chain} <- {srcType}({srcId})";
                    if (srcType.EndsWith("EntityResource", StringComparison.Ordinal))
                    {
                        if (!foundEntities.ContainsKey(srcId))
                            foundEntities[srcId] = (srcType, hop, nextChain);
                        // Stop expanding past an EntityResource
                        continue;
                    }

                    if (hop < maxHops)
                        nextFrontier.Add((srcId, nextChain));
                }
            }

            frontier = nextFrontier;
        }

        // Profile and score every discovered EntityResource using O(1) StreamingGraph component types
        var scored = new List<OwnerEntityCandidate>();
        foreach (var (entId, (entType, hops, chain)) in foundEntities)
        {
            TypedObject? entObj = null;
            if (groupCache.TryGetValue(entId.GroupId, out var grpObjs))
            {
                var valid = Math.Min(game.ValidObjectCount(entId.GroupId), grpObjs.Count);
                if (entId.ObjectIndex >= 0 && entId.ObjectIndex < valid)
                    entObj = grpObjs[entId.ObjectIndex];
            }

            var compCount = 0;
            var animCount = 0;
            var soundCount = 0;
            var fxCount = 0;
            var physCount = 0;
            var logicCount = 0;
            var artModelCount = 0;

            if (entObj?["EntityComponentResources"] is IReadOnlyList<object?> compList)
            {
                foreach (var item in compList)
                {
                    if (item is not ObjectRef r) continue;
                    compCount++;
                    var ct = TryGetTypeName(game, r.Id) ?? "";
                    if (ct.Contains("Anim", StringComparison.OrdinalIgnoreCase) ||
                        ct.Contains("Skeleton", StringComparison.OrdinalIgnoreCase) ||
                        ct.Contains("Morpheme", StringComparison.OrdinalIgnoreCase) ||
                        ct.Contains("Pose", StringComparison.OrdinalIgnoreCase))
                        animCount++;
                    else if (ct.Contains("Sound", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Audio", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Wwise", StringComparison.OrdinalIgnoreCase))
                        soundCount++;
                    else if (ct.Contains("Effect", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Particle", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Light", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Vfx", StringComparison.OrdinalIgnoreCase))
                        fxCount++;
                    else if (ct.Contains("Physics", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Collision", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Ragdoll", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Mover", StringComparison.OrdinalIgnoreCase))
                        physCount++;
                    else if (ct.Contains("ArtParts", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Model", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Skinned", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Mesh", StringComparison.OrdinalIgnoreCase) ||
                             ct.Contains("Render", StringComparison.OrdinalIgnoreCase))
                        artModelCount++;
                    else if (!string.IsNullOrEmpty(ct))
                        logicCount++;
                }
            }

            var reasons = new List<string>();
            var score = 100 - (hops * 8);

            var isGiant = entType.Contains("PlayerEntity", StringComparison.OrdinalIgnoreCase) || compCount >= 120;
            var isShell = !isGiant && compCount <= 4 && animCount == 0 && soundCount == 0 && logicCount == 0;

            if (isGiant)
            {
                score -= 120;
                reasons.Add($"⚠ 玩家主实体/超大容器 ({compCount} 组件)，全量打包会拉出大量无关资产");
            }
            else if (isShell)
            {
                score -= 35;
                reasons.Add($"仅外观/静态展示壳 ({compCount} 组件，无动画/音效/逻辑)");
            }
            else
            {
                if (compCount is >= 5 and <= 85)
                {
                    score += 18;
                    reasons.Add($"组件规模完整 ({compCount} 个)");
                }
                else if (compCount > 85)
                {
                    score += 5;
                    reasons.Add($"大型复合实体 ({compCount} 组件)");
                }
            }

            if (animCount > 0) { score += 28; reasons.Add($"含动画组件×{animCount}"); }
            if (soundCount > 0) { score += 22; reasons.Add($"含音效组件×{soundCount}"); }
            if (fxCount > 0) { score += 14; reasons.Add($"含特效/灯光×{fxCount}"); }
            if (physCount > 0) { score += 10; reasons.Add($"含物理/碰撞×{physCount}"); }
            if (logicCount > 0) { score += Math.Min(20, logicCount * 4); reasons.Add($"含玩法逻辑×{logicCount}"); }
            if (artModelCount > 0) score += 6;
            if (entId.GroupId == targetId.GroupId) { score += 12; reasons.Add("与目标同组"); }

            var verdict = isGiant ? "caution_giant" : (isShell ? "minimal_shell" : "candidate");

            scored.Add(new OwnerEntityCandidate(
                EntityId: entId.ToString(),
                EntityType: entType,
                Hops: hops,
                Chain: chain,
                Score: score,
                Verdict: verdict,
                IsRecommended: false,
                ComponentCount: compCount,
                AnimationComponents: animCount,
                SoundComponents: soundCount,
                FxComponents: fxCount,
                PhysicsComponents: physCount,
                LogicComponents: logicCount,
                Reasons: reasons));
        }

        // Order best-first and mark top non-giant candidate as Recommended
        var ordered = scored
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Hops)
            .ThenByDescending(c => c.ComponentCount)
            .ToList();

        var bestIdx = ordered.FindIndex(c => c.Verdict != "caution_giant");
        if (bestIdx >= 0)
        {
            var top = ordered[bestIdx];
            ordered[bestIdx] = top with { Verdict = "recommended", IsRecommended = true };
        }

        sw.Stop();
        return new OwnerEntityRankResult(
            TargetId: targetId.ToString(),
            TargetType: targetType,
            GroupsScanned: indexedGroups.Count,
            ElapsedMs: sw.ElapsedMilliseconds,
            Candidates: ordered);
    }

    private static string? TryGetTypeName(DecimaGame game, ObjectId id)
    {
        if (!game.Graph.TryGroup(id.GroupId, out var grp)) return null;
        var valid = Math.Min(game.ValidObjectCount(id.GroupId), grp.Types.Count);
        return (id.ObjectIndex >= 0 && id.ObjectIndex < valid) ? grp.Types[id.ObjectIndex].Name : null;
    }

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
