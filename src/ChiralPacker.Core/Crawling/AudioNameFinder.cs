using System.Text.Json;
using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

public sealed record AudioSourceEntry(
    long WemId,
    string? SourceType,
    string? BankFile,
    string? WemResCoord);

public sealed record AudioMapEntry(
    string ResourceName,
    string? GraphProgram,
    string? ExposedDataResource,
    long? WwiseIdValue,
    string? WwiseIdCoord,
    string? TxtpFilename,
    List<AudioSourceEntry> AudioSources);

public sealed record AudioOwnerChain(
    string EntityId,
    string EntityType,
    int Hops,
    string Chain);

public sealed record AudioSearchHit(
    AudioMapEntry Entry,
    string MatchReason,
    List<AudioOwnerChain> OwnerEntities);

/// <summary>
/// Resolves human-readable audio filenames / WEM IDs / TXTP names via an Odradek-wwise-namer
/// sound_wem_mapping*.json file, and optionally traces reverse references upward in DecimaGame
/// to locate the owning EntityResource(s) suitable for `chiralpacker pack --root`.
/// </summary>
public static class AudioNameFinder
{
    public static string? ResolveSoundMapPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;

        var env = Environment.GetEnvironmentVariable("CHIRALPACKER_SOUND_MAP");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return Path.GetFullPath(env);

        var cwd = Environment.CurrentDirectory;
        var baseDir = AppContext.BaseDirectory;
        var candidateDirs = new[]
        {
            cwd,
            Path.Combine(cwd, "tools"),
            Path.GetFullPath(Path.Combine(cwd, "..", "Odradek-wwise-namer")),
            baseDir
        };

        var fileNames = new[]
        {
            "sound_wem_mapping.json",
            "sound_wem_mapping_new.json",
            "sound_wem_mapping_export.json"
        };

        foreach (var dir in candidateDirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var fn in fileNames)
            {
                var p = Path.Combine(dir, fn);
                if (File.Exists(p)) return p;
            }
        }

        return null;
    }

    public static List<(AudioMapEntry Entry, string Reason)> QueryMapping(
        string mapPath,
        string rawQuery,
        bool exact = false,
        int limit = 30)
    {
        // Normalize: allow pasting full path or filename with .wav / .wem / .ogg / .txtp / .bnk
        var q = rawQuery.Trim().Trim('"');
        if (q.Contains('\\') || q.Contains('/'))
            q = Path.GetFileName(q);

        var stem = q;
        foreach (var ext in new[] { ".wav", ".ogg", ".wem", ".txtp", ".bnk", ".mp3", ".flac" })
        {
            if (stem.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                stem = stem[..^ext.Length];
                break;
            }
        }

        // Also strip trailing _v1 / _mix0 / _layer0 suffixes if present when doing stem match
        var isNumeric = long.TryParse(stem, out var numVal);

        using var fs = File.OpenRead(mapPath);
        using var doc = JsonDocument.Parse(fs);

        var results = new List<(AudioMapEntry, string)>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var resName = el.TryGetProperty("ResourceName", out var rn) ? rn.GetString() ?? "" : "";
            var txtp = el.TryGetProperty("TXTP_Filename", out var tf) ? tf.GetString() : null;
            long? wwiseVal = el.TryGetProperty("WwiseID_Value", out var wv) && wv.ValueKind == JsonValueKind.Number
                ? wv.GetInt64()
                : null;

            string? reason = null;

            if (exact)
            {
                if (resName.Equals(stem, StringComparison.OrdinalIgnoreCase) ||
                    resName.Equals(q, StringComparison.OrdinalIgnoreCase))
                    reason = "ResourceName(exact)";
                else if (txtp is not null && (txtp.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                                              Path.GetFileNameWithoutExtension(txtp).Equals(stem, StringComparison.OrdinalIgnoreCase)))
                    reason = "TXTP_Filename(exact)";
                else if (isNumeric && wwiseVal == numVal)
                    reason = "WwiseID_Value(exact)";
            }
            else
            {
                if (resName.Contains(stem, StringComparison.OrdinalIgnoreCase))
                    reason = "ResourceName";
                else if (txtp is not null && txtp.Contains(stem, StringComparison.OrdinalIgnoreCase))
                    reason = "TXTP_Filename";
                else if (isNumeric && wwiseVal == numVal)
                    reason = "WwiseID_Value";
            }

            List<AudioSourceEntry>? parsedSources = null;
            if (reason is null && el.TryGetProperty("AudioSources", out var srcArr) && srcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in srcArr.EnumerateArray())
                {
                    if (isNumeric && s.TryGetProperty("WemID", out var wid) && wid.ValueKind == JsonValueKind.Number && wid.GetInt64() == numVal)
                    {
                        reason = $"WemID({numVal})";
                        break;
                    }
                    if (!exact && s.TryGetProperty("BankFile", out var bf) && bf.GetString() is { } bank &&
                        bank.Contains(stem, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = $"BankFile({bank})";
                        break;
                    }
                }
            }

            if (reason is null) continue;

            parsedSources = ParseSources(el);
            var entry = new AudioMapEntry(
                ResourceName: resName,
                GraphProgram: el.TryGetProperty("GraphProgram", out var gp) ? gp.GetString() : null,
                ExposedDataResource: el.TryGetProperty("ExposedDataResource", out var ed) ? ed.GetString() : null,
                WwiseIdValue: wwiseVal,
                WwiseIdCoord: el.TryGetProperty("WwiseID_Coord", out var wc) ? wc.GetString() : null,
                TxtpFilename: txtp,
                AudioSources: parsedSources);

            results.Add((entry, reason));
            if (results.Count >= limit) break;
        }

        return results;
    }

    public static List<AudioSearchHit> ResolveWithOwners(
        DecimaGame? game,
        List<(AudioMapEntry Entry, string Reason)> matches,
        int maxHops = 8,
        bool includeParentGroups = true,
        int maxParentGroupsPerHop = 64,
        Action<string>? log = null)
    {
        if (game is null || matches.Count == 0)
            return matches.Select(m => new AudioSearchHit(m.Entry, m.Reason, [])).ToList();

        // Collect seed ObjectIds per match: prefer exact GraphProgram; only fall back to WwiseIdCoord
        // when GraphProgram is absent (multiple entities often share the same underlying WwiseID event).
        var seedsPerMatch = new List<(AudioMapEntry Entry, string Reason, List<ObjectId> Seeds)>();
        foreach (var (entry, reason) in matches)
        {
            var seeds = new List<ObjectId>();
            if (TryParseId(entry.GraphProgram, out var gpId))
                seeds.Add(gpId);
            else if (TryParseId(entry.WwiseIdCoord, out var wId))
                seeds.Add(wId);
            seedsPerMatch.Add((entry, reason, seeds));
        }

        var allUniqueSeeds = seedsPerMatch.SelectMany(x => x.Seeds).Distinct().ToList();
        if (allUniqueSeeds.Count == 0)
            return matches.Select(m => new AudioSearchHit(m.Entry, m.Reason, [])).ToList();

        // Precompute group -> parent groups map from StreamingGraph metadata (instant, no disk reads)
        var parentGroupsMap = new Dictionary<int, List<int>>();
        var groupObjCount = new Dictionary<int, int>();
        foreach (var g in game.Graph.Groups)
        {
            groupObjCount[g.Id] = game.ValidObjectCount(g.Id);
            foreach (var sg in g.SubGroups)
            {
                if (!parentGroupsMap.TryGetValue(sg.Id, out var plist))
                {
                    plist = [];
                    parentGroupsMap[sg.Id] = plist;
                }
                plist.Add(g.Id);
            }
        }

        // Cache indexed groups so each group is ReadGroup()'d at most once across all hops!
        // reverseEdges[targetId] -> list of (sourceId, sourceType)
        // animToSkeleton[animId] -> skeletonId (generic bridge for animation-event-driven sounds)
        var indexedGroups = new HashSet<int>();
        var reverseEdges = new Dictionary<ObjectId, List<(ObjectId SourceId, string SourceType)>>();
        var animToSkeleton = new Dictionary<ObjectId, ObjectId>();
        var skeletonIds = new HashSet<ObjectId>();

        void EnsureGroupIndexed(int gid)
        {
            if (!indexedGroups.Add(gid)) return;
            if (!game.Graph.TryGroup(gid, out _)) return;
            var objects = game.ReadGroup(gid, readSubgroups: false);
            var valid = game.ValidObjectCount(gid);
            var count = Math.Min(valid, objects.Count);
            for (var i = 0; i < count; i++)
            {
                var obj = objects[i];
                var sourceId = new ObjectId(gid, i);
                var sourceType = obj.Type.Name;
                if (sourceType == "Skeleton")
                    skeletonIds.Add(sourceId);
                else if (sourceType.EndsWith("AnimationResource", StringComparison.Ordinal) &&
                         obj["Skeleton"] is ObjectRef skelRef)
                    animToSkeleton[sourceId] = skelRef.Id;

                var targets = new HashSet<ObjectId>();
                CollectObjectRefs(obj, targets);
                foreach (var tid in targets)
                {
                    if (!reverseEdges.TryGetValue(tid, out var list))
                    {
                        list = [];
                        reverseEdges[tid] = list;
                    }
                    list.Add((sourceId, sourceType));
                }
            }
        }

        var ownersBySeed = new Dictionary<ObjectId, List<AudioOwnerChain>>();
        var frontier = new Dictionary<ObjectId, List<(ObjectId Seed, string Chain)>>();
        var visitedPerSeed = new Dictionary<ObjectId, HashSet<ObjectId>>();

        foreach (var sid in allUniqueSeeds)
        {
            visitedPerSeed[sid] = [sid];
            frontier[sid] = [(sid, $"{sid}")];
        }

        for (var hop = 1; hop <= maxHops && frontier.Count > 0; hop++)
        {
            // Determine all groups that could hold incoming references to current frontier objects:
            // each target's own group + (if enabled) its parent groups in StreamingGraph.
            var groupsNeeded = new HashSet<int>();
            foreach (var tid in frontier.Keys)
            {
                groupsNeeded.Add(tid.GroupId);
                if (includeParentGroups && parentGroupsMap.TryGetValue(tid.GroupId, out var parents))
                {
                    // Sort smaller/focused asset groups before huge world-sector groups
                    var orderedParents = parents
                        .OrderBy(pid => groupObjCount.GetValueOrDefault(pid, int.MaxValue))
                        .ToList();
                    if (orderedParents.Count > maxParentGroupsPerHop)
                    {
                        log?.Invoke($"  [note] Group {tid.GroupId} has {orderedParents.Count} parent groups; scanning {maxParentGroupsPerHop} smallest groups (pass --max-parent-groups to raise).");
                    }
                    foreach (var pid in orderedParents.Take(maxParentGroupsPerHop))
                        groupsNeeded.Add(pid);
                }
            }

            var unindexed = groupsNeeded.Where(g => !indexedGroups.Contains(g)).OrderBy(g => groupObjCount.GetValueOrDefault(g, 0)).ToList();
            log?.Invoke($"  Reverse-tracing hop {hop}/{maxHops}: {frontier.Count} target(s), indexing {unindexed.Count} new group(s) ({groupsNeeded.Count} total)...");
            foreach (var gid in unindexed)
                EnsureGroupIndexed(gid);

            var nextFrontier = new Dictionary<ObjectId, List<(ObjectId Seed, string Chain)>>();
            foreach (var (targetId, origins) in frontier)
            {
                if (!reverseEdges.TryGetValue(targetId, out var incoming)) continue;
                var targetIsSkeleton = skeletonIds.Contains(targetId);
                foreach (var (sourceId, sourceType) in incoming)
                {
                    if (!groupsNeeded.Contains(sourceId.GroupId)) continue;
                    // When stepping upward from a Skeleton bridge, skip bouncing back into other animations
                    if (targetIsSkeleton && sourceType.EndsWith("AnimationResource", StringComparison.Ordinal))
                        continue;

                    foreach (var (seed, chain) in origins)
                    {
                        var vis = visitedPerSeed[seed];
                        if (!vis.Add(sourceId)) continue;

                        var newChain = $"{chain} <- {sourceType}({sourceId})";
                        if (sourceType.EndsWith("EntityResource", StringComparison.Ordinal))
                        {
                            if (!ownersBySeed.TryGetValue(seed, out var olist))
                            {
                                olist = [];
                                ownersBySeed[seed] = olist;
                            }
                            if (!olist.Any(o => o.EntityId == sourceId.ToString()))
                                olist.Add(new AudioOwnerChain(sourceId.ToString(), sourceType, hop, newChain));
                        }
                        else if (hop < maxHops)
                        {
                            if (!nextFrontier.TryGetValue(sourceId, out var nlist))
                            {
                                nlist = [];
                                nextFrontier[sourceId] = nlist;
                            }
                            if (nlist.Count < 12)
                                nlist.Add((seed, newChain));

                            // Generic Animation -> Skeleton bridge: an animation's outgoing .Skeleton ref
                            // leads directly to the owning ArtPartsModelResource / SkinnedModelResource / EntityResource!
                            if (animToSkeleton.TryGetValue(sourceId, out var skelId) && vis.Add(skelId))
                            {
                                skeletonIds.Add(skelId);
                                var skelChain = $"{newChain} -[Skeleton]-> Skeleton({skelId})";
                                if (!nextFrontier.TryGetValue(skelId, out var slist))
                                {
                                    slist = [];
                                    nextFrontier[skelId] = slist;
                                }
                                if (slist.Count < 12)
                                    slist.Add((seed, skelChain));
                            }
                        }
                    }
                }
            }

            frontier = nextFrontier;
        }

        return seedsPerMatch.Select(x =>
        {
            var merged = new List<AudioOwnerChain>();
            foreach (var sid in x.Seeds)
            {
                if (!ownersBySeed.TryGetValue(sid, out var list)) continue;
                foreach (var o in list)
                {
                    if (!merged.Any(m => m.EntityId == o.EntityId))
                        merged.Add(o);
                }
            }
            return new AudioSearchHit(x.Entry, x.Reason, merged.OrderBy(o => o.Hops).ToList());
        }).ToList();
    }

    private static void CollectObjectRefs(object? value, HashSet<ObjectId> targets)
    {
        if (value is null) return;
        if (value is ObjectRef r)
        {
            targets.Add(r.Id);
            return;
        }
        if (value is TypedObject to)
        {
            foreach (var kv in to.Fields)
                CollectObjectRefs(kv.Value, targets);
            return;
        }
        if (value is IReadOnlyList<object?> list)
        {
            for (var i = 0; i < list.Count; i++)
                CollectObjectRefs(list[i], targets);
        }
    }

    private static List<AudioSourceEntry> ParseSources(JsonElement el)
    {
        var list = new List<AudioSourceEntry>();
        if (!el.TryGetProperty("AudioSources", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var s in arr.EnumerateArray())
        {
            var wid = s.TryGetProperty("WemID", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt64() : 0;
            var st = s.TryGetProperty("SourceType", out var t) ? t.GetString() : null;
            var bf = s.TryGetProperty("BankFile", out var b) ? b.GetString() : null;
            var wc = s.TryGetProperty("WemRes_Coord", out var c) ? c.GetString() : null;
            list.Add(new AudioSourceEntry(wid, st, bf, wc));
        }
        return list;
    }

    private static bool TryParseId(string? s, out ObjectId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = s.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var g) || !int.TryParse(parts[1], out var idx))
            return false;
        id = new ObjectId(g, idx);
        return true;
    }
}
