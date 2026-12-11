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
    bool EdgeAnimToolchainAvailable);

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
        CancellationToken ct = default)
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
                animEntries.Add(BuildAnimMapEntry(a));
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
            standaloneOut.Add(BuildAnimMapEntry(info));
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

        PackerJson.WriteFile(Path.Combine(animRoot, "animation_map.json"), new
        {
            schema_version = 1,
            edgeanim_toolchain_available = hasEdgeTools,
            smd_status = hasEdgeTools ? "exported" : "skipped_missing_edgeanim_toolchain",
            simple_animation_components = componentsOut,
            standalone_animations = standaloneOut
        });

        log?.Invoke($"Animations exported: {allAnimsToDecode.Count} clips ({compNodes.Count} components), {smdCount} SMD converted, {rawSaved} raw EdgeAnim files saved");
        return new AnimationExportResult(compNodes.Count, allAnimsToDecode.Count, smdCount, rawSaved, hasEdgeTools);
    }

    private static Dictionary<string, object?> BuildAnimMapEntry(AnimationInspector.AnimationInfo a) => new()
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
        ["events"] = a.Events.Select(e => new
        {
            start_time = e.StartTime,
            duration = e.Duration,
            payload_id = e.PayloadId.ToString(),
            payload_type = e.PayloadType,
            text = e.Text,
            event_id = e.EventId,
            sound_name = e.SoundName
        }).ToList()
    };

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
