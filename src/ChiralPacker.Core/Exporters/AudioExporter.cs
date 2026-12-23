using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Formats.Wwise;
using OdradekSharp.Ds2;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Exporters;

public sealed class AudioExportOptions
{
    public string? WwiserCacheDir { get; init; }
    public string VariantMode { get; init; } = "default"; // default | all | stems
    public int MaxVariantsPerEvent { get; init; } = 16;
    public int RandomSamples { get; init; } = 3;
    public bool ExportHaptics { get; init; } = false;
    public bool ExportAudioLayers { get; init; } = false;
}

public sealed record AudioExportResult(
    int EventsFound,
    int UniqueWemsExported,
    int PortableTxtpsExported,
    int EventWavsRendered,
    int HapticWemsDetected,
    int UnresolvedCount,
    string WwiserMode);

/// <summary>
/// Full DS2 entity audio closure exporter:
/// - Collects animation-driven &amp; entity/component-driven GraphSoundResource / WwiseID cues
/// - Uses WwiseBankIndexer (Bus/AudioDevice-aware) + scoped wwiser + PortableTxtpRewriter + vgmstream
/// - Strips DualSense Wwise Motion haptic layers from audible mixes by default while keeping metadata/optional haptics.
/// </summary>
public static class AudioExporter
{
    public static AudioExportResult Export(
        DecimaGame game,
        CrawlResult crawl,
        ResolvedTools tools,
        string outputRoot,
        AudioExportOptions? options = null,
        Action<string>? log = null,
        CancellationToken ct = default,
        WwiseBankIndexer? preloadedBankIndexer = null,
        IReadOnlyList<string>? extraAudioRootIds = null)
    {
        options ??= new AudioExportOptions();

        var audioRoot = Path.Combine(outputRoot, "audio");
        var wemDir = Path.Combine(audioRoot, "wem");
        var txtpOutDir = Path.Combine(audioRoot, "txtp");
        var eventsWavDir = Path.Combine(audioRoot, "events_wav");
        var layersWavDir = Path.Combine(audioRoot, "layers_wav");
        var hapticsWavDir = Path.Combine(audioRoot, "haptics_wav");
        var graphJsonDir = Path.Combine(audioRoot, "audio_graph_json");

        foreach (var d in new[] { wemDir, txtpOutDir, eventsWavDir, graphJsonDir })
            Directory.CreateDirectory(d);

        // 1. Collect all WwiseIDs & GraphSoundResources from crawl (+ any animation-discovered sound events)
        var refChainsById = new Dictionary<ObjectId, string>();
        var audioIdSet = new HashSet<ObjectId>();
        foreach (var n in crawl.Nodes.Where(n => n.Category == "Audio" || n.TypeName is "MorphemeEventMappingsResource" or "SkeletonAnimationEventSound"))
        {
            var oid = new ObjectId(n.GroupId, n.ObjectIndex);
            audioIdSet.Add(oid);
            refChainsById.TryAdd(oid, n.RefChain);
        }

        var loaded = BatchReadObjects(game, audioIdSet.ToList(), ct);

        // Expand any extra audio roots (e.g. SkeletonAnimationEventSound payloads discovered via skeleton reverse-ref)
        if (extraAudioRootIds is { Count: > 0 })
        {
            var extraAdded = ExpandExtraAudioRoots(game, extraAudioRootIds, loaded, refChainsById, ct);
            if (extraAdded > 0)
                log?.Invoke($"  Expanded {extraAdded} additional audio object(s) from {extraAudioRootIds.Count} animation sound event payload(s)");
        }

        // Export audio_graph_json/
        foreach (var (oid, obj) in loaded)
        {
            var path = Path.Combine(graphJsonDir, $"{obj.Type.Name}_{oid.GroupId}_{oid.ObjectIndex}.json");
            if (!File.Exists(path))
                File.WriteAllText(path, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
        }

        // Map WwiseID uint -> GraphSound name(s) & ObjectIds
        var eventMeta = new Dictionary<uint, (List<string> Names, List<string> WwiseIdCoords, List<string> RefChains)>();
        var unresolved = new List<Dictionary<string, object?>>();

        foreach (var (oid, obj) in loaded.Where(kv => kv.Value.Type.Name == "WwiseID"))
        {
            if (obj["Id"] is not int rawId) continue;
            var uid = unchecked((uint)rawId);
            if (uid == 0) continue;

            if (!eventMeta.TryGetValue(uid, out var entry))
                eventMeta[uid] = entry = ([], [], []);
            var coord = oid.ToString();
            if (!entry.WwiseIdCoords.Contains(coord))
                entry.WwiseIdCoords.Add(coord);
            if (refChainsById.TryGetValue(oid, out var rc) && !entry.RefChains.Contains(rc))
                entry.RefChains.Add(rc);
        }

        // Enrich with GraphSoundResource ResourceNames
        foreach (var (oid, gs) in loaded.Where(kv => kv.Value.Type.Name == "GraphSoundResource"))
        {
            var rname = gs.Get<string>("ResourceName") ?? $"GraphSound_{oid.GroupId}_{oid.ObjectIndex}";
            var rc = refChainsById.GetValueOrDefault(oid, oid.ToString());

            // Trace GraphSound -> GraphProgram -> NodeConstants -> WwiseID
            var hitIds = TraceGraphSoundWwiseIds(gs, loaded);
            if (hitIds.Count == 0)
            {
                unresolved.Add(new Dictionary<string, object?>
                {
                    ["source_id"] = oid.ToString(),
                    ["resource_name"] = rname,
                    ["ref_chain"] = rc,
                    ["status"] = "unresolved",
                    ["evidence"] = "exact_reference",
                    ["unresolved_reason"] = "GraphSoundResource resolved to 0 WwiseID references"
                });
                continue;
            }
            foreach (var wid in hitIds)
            {
                if (!eventMeta.TryGetValue(wid, out var entry))
                    eventMeta[wid] = entry = ([], [], []);
                if (!entry.Names.Contains(rname)) entry.Names.Add(rname);
            }
        }

        if (eventMeta.Count == 0)
        {
            PackerJson.WriteFile(Path.Combine(audioRoot, "audio_event_map.json"), new { event_count = 0, events = Array.Empty<object>() });
            PackerJson.WriteFile(Path.Combine(audioRoot, "unresolved_audio_refs.json"), new { count = unresolved.Count, items = unresolved });
            return new AudioExportResult(0, 0, 0, 0, 0, unresolved.Count, "no_events");
        }

        // 2. Index all WwiseBankResources (for Event -> Bank, Bus -> AudioDevice, DIDX/DATA WEM extraction)
        var bankIndexer = preloadedBankIndexer ?? WwiseBankIndexer.LoadAllBanks(game, log, ct);
        var targetEventIds = eventMeta.Keys.ToHashSet();

        // 3. Acquire wwiser .txtp files (cache OR scoped on-demand on just the hit 1-3 banks)
        var txtpLookup = WwiserService.AcquireTxtpForEvents(bankIndexer, targetEventIds, tools, options.WwiserCacheDir, log, ct);

        try
        {
            // Collect all WEM IDs we'll need across all rewritten .txtp (plus fallback HIRC leaves if wwiser unavailable)
            var rewrittenByEvent = new Dictionary<uint, List<(string OrigFile, RewrittenTxtp Rewritten)>>();
            var allNeededWems = new HashSet<uint>();
            var allHapticWems = new HashSet<uint>();

            foreach (var eid in targetEventIds)
            {
                if (txtpLookup.TxtpFilesByEventId.TryGetValue(eid, out var files) && files.Count > 0)
                {
                    var list = new List<(string, RewrittenTxtp)>();
                    foreach (var f in files)
                    {
                        var rw = PortableTxtpRewriter.Rewrite(File.ReadAllText(f), bankIndexer, stripHaptics: true);
                        list.Add((f, rw));
                        foreach (var w in rw.AudibleWemIds) allNeededWems.Add(w);
                        foreach (var w in rw.HapticWemIds)
                        {
                            allHapticWems.Add(w);
                            if (options.ExportHaptics) allNeededWems.Add(w);
                        }
                    }
                    rewrittenByEvent[eid] = list;
                }
                else
                {
                    // Fallback: collect leaf media IDs directly from HIRC so raw .wem still exports even without wwiser
                    foreach (var w in bankIndexer.ResolveEventLeafMediaIds(eid))
                        allNeededWems.Add(w);
                }
            }

            // 4. Extract all deduplicated hit .wem files (from BNK DIDX/DATA + streaming WwiseWemResource)
            bankIndexer.IndexLooseWemsForIds(game, allNeededWems, log, ct);
            var exportedWemRel = new Dictionary<uint, string>();
            foreach (var wid in allNeededWems.OrderBy(x => x))
            {
                ct.ThrowIfCancellationRequested();
                if (bankIndexer.TryExtractWemBytes(game, wid, out var bytes, out _))
                {
                    var abs = Path.Combine(wemDir, $"{wid}.wem");
                    File.WriteAllBytes(abs, bytes);
                    exportedWemRel[wid] = Path.GetRelativePath(outputRoot, abs).Replace('\\', '/');
                }
                else
                {
                    unresolved.Add(new Dictionary<string, object?>
                    {
                        ["source_id"] = $"wem:{wid}",
                        ["status"] = "unresolved",
                        ["evidence"] = "exact_reference",
                        ["unresolved_reason"] = "WEM media ID not found in any BNK DIDX or WwiseWemResource"
                    });
                }
            }

            // Optional: render atomic dry stems (layers_wav/) or haptic wavs (haptics_wav/)
            var exportStems = options.ExportAudioLayers || options.VariantMode.Equals("stems", StringComparison.OrdinalIgnoreCase);
            if (exportStems && tools.VgmstreamCli is not null)
            {
                Directory.CreateDirectory(layersWavDir);
                foreach (var (wid, rel) in exportedWemRel)
                {
                    if (allHapticWems.Contains(wid) && !options.ExportHaptics) continue;
                    var wemAbs = Path.Combine(outputRoot, rel);
                    var wavAbs = Path.Combine(layersWavDir, $"{wid}.wav");
                    if (!File.Exists(wavAbs))
                        VgmstreamRenderer.RenderToWav(tools.VgmstreamCli, wemAbs, wavAbs, false, ct);
                }
            }
            if (options.ExportHaptics && tools.VgmstreamCli is not null && allHapticWems.Count > 0)
            {
                Directory.CreateDirectory(hapticsWavDir);
                foreach (var wid in allHapticWems)
                {
                    if (!exportedWemRel.TryGetValue(wid, out var rel)) continue;
                    var wemAbs = Path.Combine(outputRoot, rel);
                    var wavAbs = Path.Combine(hapticsWavDir, $"haptic_{wid}.wav");
                    if (!File.Exists(wavAbs))
                        VgmstreamRenderer.RenderToWav(tools.VgmstreamCli, wemAbs, wavAbs, false, ct);
                }
            }

            // 5. Write portable .txtp files & render event mixes via vgmstream-cli.exe
            var eventRecords = new List<Dictionary<string, object?>>();
            var portableTxtpCount = 0;
            var eventWavCount = 0;

            foreach (var (eid, meta) in eventMeta.OrderBy(kv => kv.Key))
            {
                ct.ThrowIfCancellationRequested();
                var baseLabel = SanitizeName(meta.Names.FirstOrDefault() ?? $"event_{eid}");
                var variantsOut = new List<Dictionary<string, object?>>();

                if (rewrittenByEvent.TryGetValue(eid, out var list) && list.Count > 0)
                {
                    // Deduplicate variants with identical audible TXTP body
                    var deduped = list
                        .GroupBy(x => x.Rewritten.ContentHash)
                        .Select(g => (Primary: g.First(), VariantCount: g.Count(), AllGameSyncs: g.Select(x => x.Rewritten.GameSyncs).Where(s => s is not null).Distinct().ToList()))
                        .ToList();

                    var renderLimit = options.VariantMode.Equals("all", StringComparison.OrdinalIgnoreCase)
                        ? deduped.Count
                        : Math.Min(deduped.Count, options.MaxVariantsPerEvent);

                    for (var vi = 0; vi < deduped.Count; vi++)
                    {
                        var (primary, mergedCount, allGs) = deduped[vi];
                        var rw = primary.Rewritten;
                        if (rw.AudibleWemIds.Count == 0 && rw.HapticWemIds.Count > 0)
                        {
                            variantsOut.Add(new Dictionary<string, object?>
                            {
                                ["status"] = "haptic_only",
                                ["haptic_wems"] = rw.HapticWemIds,
                                ["gamesyncs"] = allGs
                            });
                            continue;
                        }

                        var varSuffix = deduped.Count > 1 ? $"_v{vi + 1:D2}" : "";
                        var txtpAbs = Path.Combine(txtpOutDir, $"{baseLabel}_{eid}{varSuffix}.txtp");
                        File.WriteAllText(txtpAbs, rw.PortableContent, PackerJson.Utf8NoBom);
                        portableTxtpCount++;
                        var txtpRel = Path.GetRelativePath(outputRoot, txtpAbs).Replace('\\', '/');

                        var wavPaths = new List<string>();
                        if (vi < renderLimit && tools.VgmstreamCli is not null)
                        {
                            var samples = rw.HasRandomPools ? Math.Max(1, options.RandomSamples) : 1;
                            for (var s = 0; s < samples; s++)
                            {
                                var rSuffix = samples > 1 ? $"_r{s + 1:D2}" : "";
                                var wavAbs = Path.Combine(eventsWavDir, $"{baseLabel}_{eid}{varSuffix}{rSuffix}.wav");
                                if (VgmstreamRenderer.RenderToWav(tools.VgmstreamCli, txtpAbs, wavAbs, rw.HasLoop, ct))
                                {
                                    eventWavCount++;
                                    wavPaths.Add(Path.GetRelativePath(outputRoot, wavAbs).Replace('\\', '/'));
                                }
                            }
                        }

                        variantsOut.Add(new Dictionary<string, object?>
                        {
                            ["portable_txtp"] = txtpRel,
                            ["rendered_wavs"] = wavPaths,
                            ["merged_duplicate_variants"] = mergedCount,
                            ["has_random_pools"] = rw.HasRandomPools,
                            ["has_loop"] = rw.HasLoop,
                            ["gamesyncs"] = allGs,
                            ["statechunks"] = rw.StateChunks,
                            ["audible_wems"] = rw.AudibleWemIds,
                            ["stripped_haptic_wems"] = rw.HapticWemIds,
                            ["stripped_no_output_wems"] = rw.StrippedNoOutputWemIds
                        });
                    }
                }
                else
                {
                    // Fallback without TXTP (e.g. wwiser unavailable or event not in any BNK)
                    var leafWems = bankIndexer.ResolveEventLeafMediaIds(eid);
                    if (leafWems.Count == 0)
                    {
                        unresolved.Add(new Dictionary<string, object?>
                        {
                            ["source_id"] = $"wwise_event:{eid}",
                            ["names"] = meta.Names,
                            ["status"] = "unresolved",
                            ["evidence"] = "exact_reference",
                            ["unresolved_reason"] = "Event ID not found in any WwiseBankResource HIRC"
                        });
                    }
                    else
                    {
                        var wavPaths = new List<string>();
                        if (tools.VgmstreamCli is not null)
                        {
                            foreach (var lw in leafWems)
                            {
                                if (!exportedWemRel.TryGetValue(lw, out var rel)) continue;
                                var wavAbs = Path.Combine(eventsWavDir, $"{baseLabel}_{eid}_{lw}.wav");
                                if (VgmstreamRenderer.RenderToWav(tools.VgmstreamCli, Path.Combine(outputRoot, rel), wavAbs, false, ct))
                                {
                                    eventWavCount++;
                                    wavPaths.Add(Path.GetRelativePath(outputRoot, wavAbs).Replace('\\', '/'));
                                }
                            }
                        }
                        variantsOut.Add(new Dictionary<string, object?>
                        {
                            ["mode"] = "hirc_fallback_no_txtp",
                            ["audible_wems"] = leafWems,
                            ["rendered_wavs"] = wavPaths
                        });
                    }
                }

                eventRecords.Add(new Dictionary<string, object?>
                {
                    ["wwise_event_id"] = eid,
                    ["resource_names"] = meta.Names,
                    ["wwise_id_objects"] = meta.WwiseIdCoords,
                    ["variants"] = variantsOut
                });
            }

            PackerJson.WriteFile(Path.Combine(audioRoot, "audio_event_map.json"), new
            {
                schema_version = 1,
                wwiser_mode = txtpLookup.Mode,
                variant_policy = options.VariantMode,
                random_samples = options.RandomSamples,
                haptics_stripped_from_audible = true,
                event_count = eventRecords.Count,
                unique_wems_exported = exportedWemRel.Count,
                haptic_wems_detected = allHapticWems.Count,
                events = eventRecords
            });

            PackerJson.WriteFile(Path.Combine(audioRoot, "unresolved_audio_refs.json"), new
            {
                count = unresolved.Count,
                items = unresolved
            });

            log?.Invoke($"Audio exported: {eventRecords.Count} events, {exportedWemRel.Count} WEMs, {portableTxtpCount} portable TXTPs, {eventWavCount} event WAVs ({allHapticWems.Count} haptic WEMs stripped, {unresolved.Count} unresolved)");
            return new AudioExportResult(eventRecords.Count, exportedWemRel.Count, portableTxtpCount, eventWavCount, allHapticWems.Count, unresolved.Count, txtpLookup.Mode);
        }
        finally
        {
            if (txtpLookup.TempDirToCleanup is not null && Directory.Exists(txtpLookup.TempDirToCleanup))
            {
                try { Directory.Delete(txtpLookup.TempDirToCleanup, recursive: true); } catch { }
            }
        }
    }

    private static HashSet<uint> TraceGraphSoundWwiseIds(TypedObject gs, Dictionary<ObjectId, TypedObject> loaded)
    {
        var ids = new HashSet<uint>();
        if (gs["GraphProgram"] is not ObjectRef gpRef || !loaded.TryGetValue(gpRef.Id, out var gp)) return ids;
        if (gp["ExposedDataResource"] is not ObjectRef edRef || !loaded.TryGetValue(edRef.Id, out var nc)) return ids;

        var refs = new List<ObjectId>();
        CollectRefs(nc, refs);
        foreach (var rid in refs)
        {
            if (loaded.TryGetValue(rid, out var target) && target.Type.Name == "WwiseID" && target["Id"] is int rawId)
                ids.Add(unchecked((uint)rawId));
        }
        return ids;
    }

    private static void CollectRefs(object? value, List<ObjectId> output)
    {
        if (value is null) return;
        if (value is ObjectRef r) { output.Add(r.Id); return; }
        if (value is TypedObject to)
        {
            foreach (var v in to.Fields.Values) CollectRefs(v, output);
            return;
        }
        if (value is IReadOnlyList<object?> list)
        {
            foreach (var item in list) CollectRefs(item, output);
        }
    }

    private static int ExpandExtraAudioRoots(
        DecimaGame game,
        IReadOnlyList<string> extraRootIds,
        Dictionary<ObjectId, TypedObject> loaded,
        Dictionary<ObjectId, string> refChainsById,
        CancellationToken ct)
    {
        var visited = new HashSet<ObjectId>(loaded.Keys);
        var frontier = new List<(ObjectId Id, string RefChain)>();
        foreach (var raw in extraRootIds)
        {
            var parts = raw.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var g) || !int.TryParse(parts[1], out var idx))
                continue;
            var oid = new ObjectId(g, idx);
            if (!game.Graph.TryGroup(g, out var grp) || idx < 0 || idx >= grp.Types.Count) continue;
            var rc = $"anim_sound_event -> {oid}({grp.Types[idx].Name})";
            refChainsById.TryAdd(oid, rc);
            if (visited.Add(oid))
                frontier.Add((oid, rc));
        }

        var added = 0;
        for (var depth = 0; depth < 6 && frontier.Count > 0; depth++)
        {
            ct.ThrowIfCancellationRequested();
            var waveBatch = BatchReadObjects(game, frontier.Select(x => x.Id).Distinct().ToList(), ct);
            var nextFrontier = new List<(ObjectId Id, string RefChain)>();

            foreach (var (oid, rc) in frontier)
            {
                if (!waveBatch.TryGetValue(oid, out var obj)) continue;
                if (loaded.TryAdd(oid, obj)) added++;
                if (obj.Type.Name is "WwiseID" or "WwiseBankResource" or "WwiseWemResource") continue;

                var refs = new List<ObjectId>();
                CollectRefs(obj, refs);
                foreach (var tid in refs)
                {
                    if (!game.Graph.TryGroup(tid.GroupId, out var tg) || tid.ObjectIndex < 0 || tid.ObjectIndex >= tg.Types.Count)
                        continue;
                    var tt = tg.Types[tid.ObjectIndex].Name;
                    var isAudio = TraversalPolicy.Categorize(tt) == AssetCategory.Audio
                                  || tt is "SkeletonAnimationEventSound" or "MorphemeEventMappingsResource";
                    if (!isAudio) continue;

                    var nextRc = $"{rc} -> {tid}({tt})";
                    refChainsById.TryAdd(tid, nextRc);
                    if (visited.Add(tid))
                        nextFrontier.Add((tid, nextRc));
                }
            }

            frontier = nextFrontier;
        }

        return added;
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
                {
                    if (id.ObjectIndex < valid && id.ObjectIndex < objects.Count)
                        result[id] = objects[id.ObjectIndex];
                }
            }
            catch { }
        }
        return result;
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray());
        return s.Length > 72 ? s[..72] : s;
    }
}
