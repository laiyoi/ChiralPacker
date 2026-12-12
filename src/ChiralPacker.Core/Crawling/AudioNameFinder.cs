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
        int maxHops = 5,
        bool includeParentGroups = false,
        Action<string>? log = null)
    {
        if (game is null || matches.Count == 0)
            return matches.Select(m => new AudioSearchHit(m.Entry, m.Reason, [])).ToList();

        // Collect seed ObjectIds per match
        var seedsPerMatch = new List<(AudioMapEntry Entry, string Reason, ObjectId? Seed)>();
        foreach (var (entry, reason) in matches)
        {
            ObjectId? seed = null;
            if (TryParseId(entry.GraphProgram, out var gpId)) seed = gpId;
            else if (TryParseId(entry.WwiseIdCoord, out var wId)) seed = wId;
            seedsPerMatch.Add((entry, reason, seed));
        }

        // Batch upward reverse-reference BFS per group (reads each group cleanly)
        var ownersBySeed = new Dictionary<ObjectId, List<AudioOwnerChain>>();
        foreach (var grp in seedsPerMatch.Where(x => x.Seed.HasValue).GroupBy(x => x.Seed!.Value.GroupId))
        {
            var groupsToScan = new List<int> { grp.Key };
            if (includeParentGroups)
                groupsToScan.AddRange(ReferenceScanner.FindParentGroups(game.Graph, grp.Key));

            // Track reverse paths from each seed
            // frontier: currentTargetId -> list of (seedId, pathString)
            var frontier = new Dictionary<ObjectId, List<(ObjectId Seed, string Chain)>>();
            var visitedPerSeed = new Dictionary<ObjectId, HashSet<ObjectId>>();

            foreach (var item in grp)
            {
                var sid = item.Seed!.Value;
                if (!visitedPerSeed.ContainsKey(sid))
                    visitedPerSeed[sid] = [sid];
                if (!frontier.TryGetValue(sid, out var list))
                {
                    list = [];
                    frontier[sid] = list;
                }
                if (!list.Any(x => x.Seed == sid))
                    list.Add((sid, $"{sid}"));
            }

            for (var hop = 1; hop <= maxHops && frontier.Count > 0; hop++)
            {
                var targetSet = frontier.Keys.ToHashSet();
                log?.Invoke($"  Reverse-tracing group {grp.Key} hop {hop}/{maxHops} ({targetSet.Count} target(s))...");
                var refHits = ReferenceScanner.FindReferences(game, targetSet, groupsToScan);
                var nextFrontier = new Dictionary<ObjectId, List<(ObjectId Seed, string Chain)>>();

                foreach (var r in refHits)
                {
                    if (!frontier.TryGetValue(r.TargetId, out var origins)) continue;
                    foreach (var (seed, chain) in origins)
                    {
                        var vis = visitedPerSeed[seed];
                        if (!vis.Add(r.SourceId)) continue;

                        var newChain = $"{chain} <- {r.SourceType}({r.SourceId})";
                        if (r.SourceType.EndsWith("EntityResource", StringComparison.Ordinal))
                        {
                            if (!ownersBySeed.TryGetValue(seed, out var olist))
                            {
                                olist = [];
                                ownersBySeed[seed] = olist;
                            }
                            if (!olist.Any(o => o.EntityId == r.SourceId.ToString()))
                                olist.Add(new AudioOwnerChain(r.SourceId.ToString(), r.SourceType, hop, newChain));
                        }
                        else if (hop < maxHops)
                        {
                            if (!nextFrontier.TryGetValue(r.SourceId, out var nlist))
                            {
                                nlist = [];
                                nextFrontier[r.SourceId] = nlist;
                            }
                            if (nlist.Count < 8) // cap fanout per node
                                nlist.Add((seed, newChain));
                        }
                    }
                }

                frontier = nextFrontier;
            }
        }

        return seedsPerMatch.Select(x => new AudioSearchHit(
            x.Entry,
            x.Reason,
            x.Seed.HasValue ? ownersBySeed.GetValueOrDefault(x.Seed.Value) ?? [] : [])).ToList();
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
