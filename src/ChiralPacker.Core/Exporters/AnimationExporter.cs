using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Formats.EdgeAnim;
using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Exporters;

public sealed record AnimationExportResult(
    int SimpleAnimComponents,
    int TotalAnimations,
    int SmdConverted,
    int RawEdgeSaved,
    bool EdgeAnimToolchainAvailable,
    List<string> DiscoveredEventLabels,
    int SkeletonReverseAnimations = 0,
    List<string>? DiscoveredSoundEventIds = null);

/// <summary>
/// Exports DSSimpleAnimationComponentResource (preserving 0..N-1 index order), standalone SkeletonAnimationResource,
/// parsed Text/Tag/Sync/Sound event timelines (animation_map.json), and .smd clips via EdgeAnimRunner
/// (degrading cleanly to raw .edgeskel/.edgeanim when EdgeAnim executables are absent).
/// </summary>
public static class AnimationExporter
{
    public static AnimationExportResult Export(
        DecimaGame game,
        CrawlResult crawl,
        ResolvedTools tools,
        string outputRoot,
        bool keepRawEdge = false,
        Action<string>? log = null,
        CancellationToken ct = default,
        bool includeSkeletonReverseAnims = true)
    {
        var animRoot = Path.Combine(outputRoot, "animations");
        var clipsDir = Path.Combine(animRoot, "clips");
        var rawEdgeDir = Path.Combine(animRoot, "raw_edge");
        Directory.CreateDirectory(animRoot);

        var hasEdgeTools = tools.EdgeAnimDecompiler is not null && tools.EdgeToSmd is not null;
        var saveRaw = keepRawEdge || !hasEdgeTools;
        if (hasEdgeTools) Directory.CreateDirectory(clipsDir);
        if (saveRaw) Directory.CreateDirectory(rawEdgeDir);

        // 1. Inspect all DSSimpleAnimationComponentResource objects
        var compNodes = crawl.Nodes.Where(n => n.TypeName == "DSSimpleAnimationComponentResource").ToList();
        var coveredAnimIds = new HashSet<ObjectId>();
        var componentsOut = new List<Dictionary<string, object?>>();
        var allAnimsToDecode = new List<(string LabelPrefix, int? Index, AnimationInspector.AnimationInfo Info)>();
        var discoveredLabels = new HashSet<string>(StringComparer.Ordinal);
        var discoveredSoundEventIds = new HashSet<string>(StringComparer.Ordinal);

        for (var ci = 0; ci < compNodes.Count; ci++)
        {
            ct.ThrowIfCancellationRequested();
            var cNode = compNodes[ci];
            var cid = new ObjectId(cNode.GroupId, cNode.ObjectIndex);
            var compInfo = AnimationInspector.InspectSimpleAnimationComponent(game, cid);

            var animEntries = new List<Dictionary<string, object?>>();
            foreach (var a in compInfo.Animations)
            {
                coveredAnimIds.Add(a.Id);
                allAnimsToDecode.Add(($"comp{ci}_{a.Index:D3}", a.Index, a));
                animEntries.Add(BuildAnimMapEntry(game, a, discoveredLabels, discoveredSoundEventIds));
            }

            componentsOut.Add(new Dictionary<string, object?>
            {
                ["component_id"] = cid.ToString(),
                ["ref_chain"] = cNode.RefChain,
                ["event_mappings_id"] = compInfo.EventMappingsId?.ToString(),
                ["animation_count"] = compInfo.Animations.Count,
                ["animations"] = animEntries
            });
        }

        // 2. Also include any standalone SkeletonAnimationResource not inside a SimpleAnimComponent
        var standaloneOut = new List<Dictionary<string, object?>>();
        foreach (var node in crawl.Nodes.Where(n => n.TypeName == "SkeletonAnimationResource"))
        {
            ct.ThrowIfCancellationRequested();
            var aid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!coveredAnimIds.Add(aid)) continue;
            var info = AnimationInspector.InspectAnimation(game, aid);
            allAnimsToDecode.Add(("standalone", null, info));
            standaloneOut.Add(BuildAnimMapEntry(game, info, discoveredLabels, discoveredSoundEventIds));
        }

        // 2.5 Reverse-discover SkeletonAnimationResources referencing any crawled Skeleton (deduplicated against coveredAnimIds)
        var skeletonReverseOut = new List<Dictionary<string, object?>>();
        if (includeSkeletonReverseAnims)
        {
            var crawledSkeletons = crawl.Nodes
                .Where(n => n.TypeName is "Skeleton" or "SkeletonResource")
                .Select(n => new ObjectId(n.GroupId, n.ObjectIndex))
                .ToHashSet();

            if (crawledSkeletons.Count > 0)
            {
                var reverseAnimIds = FindAnimationsReferencingSkeletons(game, crawledSkeletons, coveredAnimIds, ct);
                if (reverseAnimIds.Count > 0)
                    log?.Invoke($"  Reverse-discovered {reverseAnimIds.Count} additional SkeletonAnimationResource(s) referencing {crawledSkeletons.Count} crawled Skeleton(s)");

                foreach (var aid in reverseAnimIds)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!coveredAnimIds.Add(aid)) continue;
                    var info = AnimationInspector.InspectAnimation(game, aid);
                    allAnimsToDecode.Add(("skelref", null, info));
                    skeletonReverseOut.Add(BuildAnimMapEntry(game, info, discoveredLabels, discoveredSoundEventIds));
                }
            }
        }

        // 3. Extract EdgeAnimSkeleton (.edgeskel) & Skeleton.Joints for each referenced skeleton
        var skelCache = new Dictionary<ObjectId, (string? EdgeSkelPath, List<SkeletonJointDef> Joints)>();
        var rawSaved = 0;
        var smdCount = 0;

        foreach (var (_, _, info) in allAnimsToDecode)
        {
            if (!info.SkeletonId.HasValue || skelCache.ContainsKey(info.SkeletonId.Value)) continue;
            var sid = info.SkeletonId.Value;
            var skelObj = game.ReadObject(sid, readSubgroups: false);
            var joints = new List<SkeletonJointDef>();
            var rawJoints = skelObj.GetList("Joints");
            for (var i = 0; i < rawJoints.Count; i++)
            {
                if (rawJoints[i] is TypedObject j)
                {
                    joints.Add(new SkeletonJointDef(
                        i,
                        j.Get<string>("Name") ?? $"bone_{i}",
                        Convert.ToInt32(j["ParentIndex"] ?? -1)));
                }
            }

            string? skelPath = null;
            if (skelObj["EdgeAnimSkeleton"] is byte[] skelBytes && skelBytes.Length > 0)
            {
                var targetDir = saveRaw ? rawEdgeDir : Path.GetTempPath();
                skelPath = Path.Combine(targetDir, $"Skeleton_{sid.GroupId}_{sid.ObjectIndex}.edgeskel");
                File.WriteAllBytes(skelPath, skelBytes);
                if (saveRaw) rawSaved++;
            }
            skelCache[sid] = (skelPath, joints);
        }

        // 4. Extract .edgeanim payloads & convert to .smd if EdgeAnim toolchain is present
        var animObjects = BatchReadObjects(game, allAnimsToDecode.Select(x => x.Info.Id).Distinct().ToList(), ct);
        foreach (var (prefix, _, info) in allAnimsToDecode)
        {
            ct.ThrowIfCancellationRequested();
            if (!animObjects.TryGetValue(info.Id, out var animObj)) continue;
            if (animObj["AnimationData"] is not byte[] animBytes || animBytes.Length == 0) continue;

            var labelSuffix = string.IsNullOrWhiteSpace(info.SummaryLabel)
                ? ""
                : "_" + SanitizeName(info.SummaryLabel);
            var baseName = $"{prefix}_anim_{info.Id.GroupId}_{info.Id.ObjectIndex}{labelSuffix}";

            string? edgeAnimPath = null;
            if (saveRaw)
            {
                edgeAnimPath = Path.Combine(rawEdgeDir, baseName + ".edgeanim");
                File.WriteAllBytes(edgeAnimPath, animBytes);
                rawSaved++;
            }

            if (hasEdgeTools && info.SkeletonId.HasValue &&
                skelCache.TryGetValue(info.SkeletonId.Value, out var skel) &&
                skel.EdgeSkelPath is not null)
            {
                var srcAnimPath = edgeAnimPath;
                var cleanupTempAnim = false;
                if (srcAnimPath is null)
                {
                    srcAnimPath = Path.Combine(Path.GetTempPath(), $"cp_{Guid.NewGuid():N}_{baseName}.edgeanim");
                    File.WriteAllBytes(srcAnimPath, animBytes);
                    cleanupTempAnim = true;
                }
                try
                {
                    var smdAbs = Path.Combine(clipsDir, baseName + ".smd");
                    if (EdgeAnimRunner.ConvertToSmd(tools.EdgeAnimDecompiler!, tools.EdgeToSmd!, skel.EdgeSkelPath, srcAnimPath, skel.Joints, smdAbs, ct))
                        smdCount++;
                }
                finally
                {
                    if (cleanupTempAnim && File.Exists(srcAnimPath))
                    {
                        try { File.Delete(srcAnimPath); } catch { }
                    }
                }
            }
        }

        var labelList = discoveredLabels.OrderBy(x => x, StringComparer.Ordinal).ToList();
        PackerJson.WriteFile(Path.Combine(animRoot, "animation_map.json"), new
        {
            schema_version = 2,
            edgeanim_toolchain_available = hasEdgeTools,
            smd_status = hasEdgeTools ? "exported" : "skipped_missing_edgeanim_toolchain",
            discovered_event_labels = labelList,
            simple_animation_components = componentsOut,
            standalone_animations = standaloneOut,
            skeleton_reverse_animations = skeletonReverseOut
        });

        var soundEventIdList = discoveredSoundEventIds.OrderBy(x => x, StringComparer.Ordinal).ToList();
        log?.Invoke($"Animations exported: {allAnimsToDecode.Count} clips ({compNodes.Count} components, {standaloneOut.Count} standalone, {skeletonReverseOut.Count} via skeleton reverse-ref), {smdCount} SMD converted, {rawSaved} raw EdgeAnim files, {labelList.Count} distinct event labels, {soundEventIdList.Count} sound event payload(s)");
        return new AnimationExportResult(compNodes.Count, allAnimsToDecode.Count, smdCount, rawSaved, hasEdgeTools, labelList, skeletonReverseOut.Count, soundEventIdList);
    }

    private static Dictionary<string, object?> BuildAnimMapEntry(
        DecimaGame game,
        AnimationInspector.AnimationInfo a,
        HashSet<string> discoveredLabels,
        HashSet<string> discoveredSoundEventIds)
    {
        var enrichedEvents = new List<Dictionary<string, object?>>();
        foreach (var e in a.Events)
        {
            string? label = e.Text;
            Dictionary<string, object?>? payloadFields = null;

            if (e.PayloadType == "SkeletonAnimationEventSound")
            {
                discoveredSoundEventIds.Add(e.PayloadId.ToString());
            }
            else
            {
                try
                {
                    var pObj = game.ReadObject(e.PayloadId, readSubgroups: false);
                    label ??= pObj.Get<string>("Label") ?? pObj.Get<string>("Text") ?? pObj.Get<string>("Tag") ?? pObj.Get<string>("Name");
                    payloadFields = new Dictionary<string, object?>();
                    foreach (var (k, v) in pObj.Fields)
                    {
                        if (v is string or bool or int or long or float or double or EnumValue or ObjectRef)
                            payloadFields[k] = v is EnumValue ev ? ev.Name : (v is ObjectRef orf ? orf.ToString() : v);
                    }
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(label))
                discoveredLabels.Add(label);

            enrichedEvents.Add(new Dictionary<string, object?>
            {
                ["start_time"] = e.StartTime,
                ["duration"] = e.Duration,
                ["payload_id"] = e.PayloadId.ToString(),
                ["payload_type"] = e.PayloadType,
                ["label"] = label,
                ["event_id"] = e.EventId,
                ["sound_name"] = e.SoundName,
                ["payload_fields"] = payloadFields
            });
        }

        return new Dictionary<string, object?>
        {
            ["index"] = a.Index,
            ["object_id"] = a.Id.ToString(),
            ["skeleton_id"] = a.SkeletonId?.ToString(),
            ["loop_mode"] = a.LoopMode,
            ["duration_sec"] = a.ComputedDuration,
            ["sample_rate"] = a.SampleRate,
            ["approx_frames"] = a.ApproxFrames,
            ["summary_label"] = a.SummaryLabel,
            ["events_resource_id"] = a.EventsId?.ToString(),
            ["events"] = enrichedEvents
        };
    }

    private static List<ObjectId> FindAnimationsReferencingSkeletons(
        DecimaGame game,
        HashSet<ObjectId> targetSkeletons,
        HashSet<ObjectId> alreadyCovered,
        CancellationToken ct)
    {
        // Build StreamingGraph subgroup -> parent groups map and collect all ancestor groups of target skeletons.
        var parentMap = new Dictionary<int, List<int>>();
        foreach (var g in game.Graph.Groups)
        {
            foreach (var sub in g.SubGroups)
            {
                if (!parentMap.TryGetValue(sub.Id, out var list))
                    parentMap[sub.Id] = list = [];
                list.Add(g.Id);
            }
        }

        var candidateGroups = new HashSet<int>();
        var queue = new Queue<int>();
        foreach (var skel in targetSkeletons)
        {
            if (candidateGroups.Add(skel.GroupId))
                queue.Enqueue(skel.GroupId);
        }
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!parentMap.TryGetValue(cur, out var parents)) continue;
            foreach (var p in parents)
            {
                if (candidateGroups.Add(p))
                    queue.Enqueue(p);
            }
        }

        // Filter all SkeletonAnimationResource objects to only those residing in candidateGroups.
        var allAnims = RttiTypeIndex.GetOrBuild(game).GetObjects("SkeletonAnimationResource");
        var byGroup = new Dictionary<int, List<ObjectId>>();
        foreach (var aid in allAnims)
        {
            if (!candidateGroups.Contains(aid.GroupId) || alreadyCovered.Contains(aid))
                continue;
            if (!byGroup.TryGetValue(aid.GroupId, out var list))
                byGroup[aid.GroupId] = list = [];
            list.Add(aid);
        }

        var matched = new List<ObjectId>();
        foreach (var (gid, animIds) in byGroup.OrderBy(kv => kv.Key))
        {
            ct.ThrowIfCancellationRequested();
            var wanted = animIds.Select(id => id.ObjectIndex).ToHashSet();
            try
            {
                var objects = game.ReadGroupFiltered(gid, wanted, readSubgroups: false, collectPayload: false);
                var valid = Math.Min(game.ValidObjectCount(gid), objects.Count);
                foreach (var aid in animIds)
                {
                    if (aid.ObjectIndex < 0 || aid.ObjectIndex >= valid) continue;
                    var obj = objects[aid.ObjectIndex];
                    if (obj["Skeleton"] is ObjectRef sr && targetSkeletons.Contains(sr.Id))
                        matched.Add(aid);
                }
            }
            catch
            {
                // Skip unreadable/unmounted optional language groups.
            }
        }

        return matched;
    }

    private static Dictionary<ObjectId, TypedObject> BatchReadObjects(DecimaGame game, List<ObjectId> ids, CancellationToken ct)
    {
        var result = new Dictionary<ObjectId, TypedObject>();
        foreach (var grp in ids.GroupBy(id => id.GroupId).OrderBy(g => g.Key))
        {
            ct.ThrowIfCancellationRequested();
            var wanted = grp.Select(id => id.ObjectIndex).ToHashSet();
            try
            {
                var objects = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
                var valid = game.ValidObjectCount(grp.Key);
                foreach (var id in grp)
                    if (id.ObjectIndex < valid && id.ObjectIndex < objects.Count)
                        result[id] = objects[id.ObjectIndex];
            }
            catch { }
        }
        return result;
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => invalid.Contains(c) || c is ' ' or ',' ? '_' : c).ToArray());
        return s.Length > 48 ? s[..48] : s;
    }
}
