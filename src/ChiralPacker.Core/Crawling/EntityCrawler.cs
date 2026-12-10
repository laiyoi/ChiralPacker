using System.Diagnostics;
using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

/// <summary>
/// Cross-group, group-batched BFS dependency crawler for Decima entities.
/// Uses <see cref="DecimaGame.ReadGroupFiltered"/> with <c>readSubgroups: false</c>, which resolves
/// all cross-group <see cref="ObjectId"/> links via StreamingGraph metadata without recursively
/// loading entire subgroup graphs into memory.
/// </summary>
public static class EntityCrawler
{
    private sealed record FrontierItem(
        ObjectId Id,
        int Depth,
        int ProbeDepth,
        int ChildEntityDepth,
        bool IsRoot,
        string RefChain);

    public static CrawlResult Crawl(
        DecimaGame game,
        IReadOnlyList<ObjectId> roots,
        CrawlOptions? options = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        options ??= new CrawlOptions();
        var sw = Stopwatch.StartNew();

        var visited = new HashSet<ObjectId>();
        var nodes = new List<CrawledNode>();
        var edges = new List<CrawledEdge>();
        var warnings = new List<CrawlWarning>();
        var distinctGroups = new HashSet<int>();
        var groupReadPasses = 0;
        var crossGroupEdges = 0;

        var currentWave = new List<FrontierItem>();
        foreach (var root in roots)
        {
            if (!game.Graph.TryGroup(root.GroupId, out var g) || root.ObjectIndex < 0 || root.ObjectIndex >= g.Types.Count)
            {
                warnings.Add(new CrawlWarning(root.ToString(), "Root ObjectId out of range or group not found"));
                continue;
            }
            if (visited.Add(root))
            {
                var typeName = g.Types[root.ObjectIndex].Name;
                currentWave.Add(new FrontierItem(root, 0, 0, 0, true, $"{root}({typeName})"));
            }
        }

        while (currentWave.Count > 0 && nodes.Count < options.MaxNodes)
        {
            ct.ThrowIfCancellationRequested();
            var nextWave = new List<FrontierItem>();

            // Batch frontier items by GroupId so each group is parsed once per wave.
            foreach (var groupBatch in currentWave.GroupBy(x => x.Id.GroupId).OrderBy(g => g.Key))
            {
                ct.ThrowIfCancellationRequested();
                var gid = groupBatch.Key;
                distinctGroups.Add(gid);

                var batchList = groupBatch.ToList();
                var wantedIndices = batchList.Select(x => x.Id.ObjectIndex).ToHashSet();

                IReadOnlyList<TypedObject> objects;
                int validCount;
                try
                {
                    objects = game.ReadGroupFiltered(gid, wantedIndices, readSubgroups: false, collectPayload: true);
                    validCount = game.ValidObjectCount(gid);
                    groupReadPasses++;
                }
                catch (Exception ex)
                {
                    foreach (var item in batchList)
                        warnings.Add(new CrawlWarning(item.Id.ToString(), $"Group {gid} read failed: {ex.Message}"));
                    continue;
                }

                foreach (var item in batchList)
                {
                    if (nodes.Count >= options.MaxNodes)
                    {
                        warnings.Add(new CrawlWarning(item.Id.ToString(), $"Reached MaxNodes limit ({options.MaxNodes})"));
                        break;
                    }

                    var idx = item.Id.ObjectIndex;
                    if (idx >= validCount || idx >= objects.Count)
                    {
                        warnings.Add(new CrawlWarning(item.Id.ToString(),
                            $"Object index {idx} is past truncated ValidCount ({validCount}) in group {gid}"));
                        continue;
                    }

                    var obj = objects[idx];
                    var typeName = obj.Type.Name;
                    var category = TraversalPolicy.Categorize(typeName);
                    var decision = TraversalPolicy.Decide(typeName, category, item.IsRoot, item.ChildEntityDepth, options);

                    var displayName = ExtractDisplayName(obj);
                    var summary = ExtractSummary(obj, typeName, category);

                    nodes.Add(new CrawledNode(
                        ObjectId: item.Id.ToString(),
                        GroupId: item.Id.GroupId,
                        ObjectIndex: item.Id.ObjectIndex,
                        TypeName: typeName,
                        Category: category.ToString(),
                        Decision: decision.ToString(),
                        Depth: item.Depth,
                        RefChain: item.RefChain,
                        DisplayName: displayName,
                        Summary: summary));

                    if (decision is TraversalDecision.StopAndSkip or TraversalDecision.LeafOnly)
                        continue;

                    if (item.Depth >= options.MaxDepth)
                        continue;

                    // Walk all ObjectRef fields on this object
                    var refs = new List<(string Path, ObjectRef Ref)>();
                    CollectRefs(obj, "", refs);

                    foreach (var (fieldPath, r) in refs)
                    {
                        if (!game.Graph.TryGroup(r.Id.GroupId, out var targetGroup) ||
                            r.Id.ObjectIndex < 0 || r.Id.ObjectIndex >= targetGroup.Types.Count)
                        {
                            warnings.Add(new CrawlWarning(r.Id.ToString(), $"Dangling ref from {item.Id}.{fieldPath}"));
                            continue;
                        }

                        var isCrossGroup = r.Id.GroupId != item.Id.GroupId;
                        if (isCrossGroup) crossGroupEdges++;

                        if (options.IncludeEdgesInReport)
                        {
                            edges.Add(new CrawledEdge(
                                item.Id.ToString(),
                                r.Id.ToString(),
                                fieldPath,
                                r.PointerKind,
                                isCrossGroup));
                        }

                        var targetType = targetGroup.Types[r.Id.ObjectIndex].Name;
                        var targetCat = TraversalPolicy.Categorize(targetType);
                        var nextChildDepth = targetCat == AssetCategory.Entity
                            ? item.ChildEntityDepth + 1
                            : item.ChildEntityDepth;
                        var targetDecision = TraversalPolicy.Decide(targetType, targetCat, false, nextChildDepth, options);

                        if (targetDecision == TraversalDecision.StopAndSkip)
                            continue;

                        // Compute probe depth: DeepFollow/LeafOnly resets probe depth; BoundedProbe increments it.
                        int nextProbeDepth;
                        if (targetDecision is TraversalDecision.DeepFollow or TraversalDecision.LeafOnly)
                        {
                            nextProbeDepth = 0;
                        }
                        else
                        {
                            nextProbeDepth = item.ProbeDepth + 1;
                            if (nextProbeDepth > options.MaxProbeDepth)
                                continue;
                        }

                        if (visited.Add(r.Id))
                        {
                            nextWave.Add(new FrontierItem(
                                Id: r.Id,
                                Depth: item.Depth + 1,
                                ProbeDepth: nextProbeDepth,
                                ChildEntityDepth: nextChildDepth,
                                IsRoot: false,
                                RefChain: $"{item.RefChain}.{fieldPath} -> {r.Id}({targetType})"));
                        }
                    }
                }
            }

            currentWave = nextWave;
            log?.Invoke($"  wave complete: {nodes.Count} nodes collected, {currentWave.Count} queued in next wave");
        }

        sw.Stop();

        var byCategory = nodes
            .GroupBy(n => n.Category)
            .OrderByDescending(g => g.Count())
            .ToDictionary(g => g.Key, g => g.Count());

        var byType = nodes
            .GroupBy(n => n.TypeName)
            .OrderByDescending(g => g.Count())
            .ToDictionary(g => g.Key, g => g.Count());

        var stats = new CrawlStats(
            TotalNodes: nodes.Count,
            TotalEdges: edges.Count,
            CrossGroupEdges: crossGroupEdges,
            DistinctGroupsTouched: distinctGroups.Count,
            GroupReadPasses: groupReadPasses,
            ElapsedSeconds: Math.Round(sw.Elapsed.TotalSeconds, 3),
            CountsByCategory: byCategory,
            CountsByType: byType);

        return new CrawlResult(
            Roots: roots.Select(r => r.ToString()).ToList(),
            Stats: stats,
            Nodes: nodes,
            Edges: edges,
            Warnings: warnings);
    }

    private static void CollectRefs(object? value, string path, List<(string Path, ObjectRef Ref)> output)
    {
        if (value is null) return;

        if (value is ObjectRef r)
        {
            output.Add((path, r));
            return;
        }

        if (value is TypedObject to)
        {
            foreach (var kv in to.Fields)
            {
                if (TraversalPolicy.IsIgnoredField(kv.Key)) continue;
                var next = string.IsNullOrEmpty(path) ? kv.Key : $"{path}.{kv.Key}";
                CollectRefs(kv.Value, next, output);
            }
            return;
        }

        if (value is IReadOnlyList<object?> list)
        {
            for (var i = 0; i < list.Count; i++)
                CollectRefs(list[i], $"{path}[{i}]", output);
        }
    }

    private static string? ExtractDisplayName(TypedObject obj)
    {
        foreach (var field in new[] { "ResourceName", "Name", "Tag", "Text" })
        {
            if (obj[field] is string s && !string.IsNullOrWhiteSpace(s))
                return s;
        }
        return null;
    }

    private static Dictionary<string, object?>? ExtractSummary(TypedObject obj, string typeName, AssetCategory category)
    {
        var map = new Dictionary<string, object?>();

        if (typeName == "WwiseID" && obj["Id"] is int rawId)
        {
            map["wwise_id"] = unchecked((uint)rawId);
        }
        else if (typeName == "Texture")
        {
            if (obj["Header"] is TypedObject h)
            {
                map["width"] = h["Width"];
                map["height"] = h["Height"];
                map["num_mips"] = h["NumMips"];
                map["pixel_format"] = h["PixelFormat"]?.ToString();
                map["color_space"] = h["ColorSpace"]?.ToString();
            }
            if (obj["Data"] is TypedObject d)
            {
                map["embedded_size"] = d["EmbeddedSize"];
                map["streamed_size"] = d["StreamedSize"];
                map["streamed_mips"] = d["StreamedMips"];
            }
        }
        else if (typeName is "VertexArrayResource" or "IndexArrayResource" or "DataBufferResource")
        {
            map["count"] = obj["Count"];
            map["is_streaming"] = obj["IsStreaming"];
            if (obj["Format"] is not null) map["format"] = obj["Format"]?.ToString();
        }
        else if (typeName == "DSSimpleAnimationComponentResource")
        {
            map["animation_count"] = obj.GetList("AnimationResources").Count;
        }
        else if (typeName == "SkeletonAnimationResource")
        {
            map["duration"] = obj["ComputedDuration"];
            map["sample_rate"] = obj["SampleRate"];
            map["loop_mode"] = obj["LoopMode"]?.ToString();
        }
        else if (typeName == "Skeleton" || typeName == "SkeletonResource")
        {
            map["joint_count"] = obj.GetList("Joints").Count;
        }

        return map.Count > 0 ? map : null;
    }
}
