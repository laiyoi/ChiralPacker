using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Exporters;
using ChiralPacker.Core.Manifest;
using OdradekSharp.Ds2;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace ChiralPacker.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        var rest = args[1..];

        try
        {
            return cmd switch
            {
                "doctor" => RunDoctor(rest),
                "setup-tools" => await RunSetupToolsAsync(rest),
                "find" => RunFind(rest),
                "find-audio" => RunFindAudio(rest),
                "list-parts" => RunListParts(rest),
                "find-part" => RunFindPart(rest),
                "find-owner" => RunFindOwner(rest),
                "index" => RunIndex(rest),
                "crawl" => RunCrawl(rest),
                "dump" => RunDump(rest),
                "pack" => RunPack(rest),
                "ui" or "gui" => await UiServer.RunAsync(rest),
                _ => UnknownCommand(cmd)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] {ex.Message}");
            return 1;
        }
    }

    private static int RunDoctor(string[] args)
    {
        string? gameDir = null;
        string? toolsDir = null;
        var jsonOut = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--tools-dir" when i + 1 < args.Length: toolsDir = args[++i]; break;
                case "--json": jsonOut = true; break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        var report = EnvironmentDoctor.Diagnose(gameDir, new ToolOverrides(ToolsDir: toolsDir));

        if (jsonOut)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, PackerJson.Indented));
            return report.CoreReady ? 0 : 1;
        }

        Console.WriteLine($"ChiralPacker Doctor (tools root: {report.ToolsRoot})");
        Console.WriteLine(new string('-', 72));
        foreach (var c in report.Checks)
        {
            Console.WriteLine($"  [{c.Status,-20}] {c.Name,-26} {c.Detail}");
            if (c.Path is not null)
                Console.WriteLine($"                         -> {c.Path}");
        }
        return report.CoreReady ? 0 : 1;
    }

    private static async Task<int> RunSetupToolsAsync(string[] args)
    {
        string? toolsDir = null;
        var force = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tools-dir" when i + 1 < args.Length: toolsDir = args[++i]; break;
                case "--force": force = true; break;
            }
        }

        var root = ToolLocator.ResolveToolsRoot(toolsDir);
        Console.WriteLine($"Bootstrapping open-source tools into: {root}");
        await ToolBootstrapper.SetupAllAsync(root, force, Console.WriteLine, CancellationToken.None);
        return 0;
    }

    private static int RunFind(string[] args)
    {
        string? gameDir = null;
        string? pattern = null;
        string? incoming = null;
        string? saveProfile = null;
        var exact = false;
        var exactIncoming = false;
        var includeParents = false;
        var noOwners = false;
        var limit = 50;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--exact": exact = true; break;
                case "--incoming" when i + 1 < args.Length: incoming = args[++i]; break;
                case "--exact-incoming": exactIncoming = true; break;
                case "--parents": includeParents = true; break;
                case "--no-owners": noOwners = true; break;
                case "--limit" when i + 1 < args.Length: limit = int.Parse(args[++i]); break;
                case "--save-profile" when i + 1 < args.Length: saveProfile = args[++i]; break;
                default:
                    if (!args[i].StartsWith('-') && pattern is null)
                        pattern = args[i];
                    break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir (or CHIRALPACKER_GAME_DIR).");
        if (string.IsNullOrWhiteSpace(pattern) && string.IsNullOrWhiteSpace(incoming))
            throw new ArgumentException("Missing search pattern or --incoming. Example: chiralpacker find <type_pattern> --game-dir <dir> (or add --incoming <source_type_pattern>)");

        var tools = ToolLocator.Resolve();
        Console.WriteLine($"Opening DS2 game: {gameDir}");
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);

        var hits = EntityFinder.FindByTypePattern(
            game, pattern ?? "", exactType: exact, resolveOwners: !noOwners, includeParentGroups: includeParents, limit: limit,
            incomingTypePattern: incoming, exactIncomingType: exactIncoming);

        var searchDesc = string.IsNullOrWhiteSpace(incoming)
            ? $"'{pattern}'"
            : string.IsNullOrWhiteSpace(pattern)
                ? $"incoming '{incoming}'"
                : $"'{pattern}' with incoming '{incoming}'";
        Console.WriteLine($"Matched {hits.Count} object(s) for {searchDesc}:");
        foreach (var h in hits)
        {
            Console.WriteLine($"  {h.ObjectId,-14} {h.TypeName}");
            foreach (var owner in h.OwnerEntities)
                Console.WriteLine($"      <- owner {owner.EntityId} ({owner.EntityType}) .{owner.FieldPath}");
            foreach (var link in h.IncomingLinks ?? [])
                Console.WriteLine($"      <- incoming {link.SourceId} ({link.SourceType}) .{link.FieldPath}");
        }

        if (!string.IsNullOrWhiteSpace(saveProfile) && hits.Count > 0)
        {
            var seedTypes = hits.Select(h => h.TypeName).Distinct(StringComparer.Ordinal).ToList();
            var profileName = Path.GetFileNameWithoutExtension(saveProfile);
            var outPath = saveProfile.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? saveProfile
                : Path.Combine("profiles", $"{saveProfile}.json");

            var profile = new EntityProfile(
                Name: profileName,
                Description: $"Auto-generated from `chiralpacker find {searchDesc}`",
                Roots: null,
                SeedTypes: seedTypes,
                StateMachineProfiles: []);
            PackerJson.WriteFile(outPath, profile);
            Console.WriteLine($"\nSaved patch-resilient profile -> {Path.GetFullPath(outPath)}");
        }

        return 0;
    }

    private static int RunFindAudio(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            Console.Error.WriteLine("Usage: chiralpacker find-audio <audio_name_or_file> [--game-dir <dir>] [--sound-map <path>] [--exact] [--no-parents] [--no-owners] [--max-hops 6] [--max-parent-groups 64] [--limit 30]");
            return 1;
        }

        var query = args[0];
        string? gameDir = null;
        string? soundMapArg = null;
        var exact = false;
        var includeParents = true;
        var resolveOwners = true;
        var maxHops = 8;
        var maxParentGroups = 64;
        var limit = 30;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--sound-map" when i + 1 < args.Length: soundMapArg = args[++i]; break;
                case "--exact": exact = true; break;
                case "--parents": includeParents = true; break;
                case "--no-parents" or "--same-group": includeParents = false; break;
                case "--no-owners": resolveOwners = false; break;
                case "--max-hops" when i + 1 < args.Length: maxHops = int.Parse(args[++i]); break;
                case "--max-parent-groups" when i + 1 < args.Length: maxParentGroups = int.Parse(args[++i]); break;
                case "--limit" when i + 1 < args.Length: limit = int.Parse(args[++i]); break;
            }
        }

        var mapPath = AudioNameFinder.ResolveSoundMapPath(soundMapArg);
        if (mapPath is null)
        {
            Console.Error.WriteLine("[ERROR] Could not find sound_wem_mapping*.json. Pass --sound-map <path> or set CHIRALPACKER_SOUND_MAP.");
            return 1;
        }

        Console.WriteLine($"Using sound map: {mapPath}");
        var rawHits = AudioNameFinder.QueryMapping(mapPath, query, exact, limit);
        if (rawHits.Count == 0)
        {
            Console.WriteLine($"No audio entries matched '{query}'.");
            return 0;
        }

        Console.WriteLine($"Matched {rawHits.Count} audio entry(ies) for '{query}'.");

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        DecimaGame? game = null;
        try
        {
            if (resolveOwners && !string.IsNullOrWhiteSpace(gameDir))
            {
                var tools = ToolLocator.Resolve();
                Console.WriteLine($"Opening DS2 game to reverse-trace owning EntityResource(s) (max {maxHops} hops)...");
                game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);
            }
            else if (resolveOwners)
            {
                Console.WriteLine("(Note: --game-dir not provided; showing mapping coordinates only without EntityResource reverse-trace.)");
            }

            var resolved = AudioNameFinder.ResolveWithOwners(game, rawHits, maxHops, includeParents, maxParentGroups, Console.WriteLine);
            Console.WriteLine();
            foreach (var h in resolved)
            {
                var e = h.Entry;
                var wemPreview = string.Join(", ", e.AudioSources.Take(4).Select(s => s.WemId));
                if (e.AudioSources.Count > 4) wemPreview += $", ... (+{e.AudioSources.Count - 4})";
                Console.WriteLine($"[AUDIO] {e.ResourceName}  ({h.MatchReason})");
                Console.WriteLine($"  GraphProgram : {e.GraphProgram ?? "(none)"}   ExposedData: {e.ExposedDataResource ?? "(none)"}   WwiseID: {e.WwiseIdValue?.ToString() ?? "-"} ({e.WwiseIdCoord ?? "-"})");
                Console.WriteLine($"  TXTP         : {e.TxtpFilename ?? "(none)"}   WEMs: [{wemPreview}]");
                if (h.OwnerEntities.Count > 0)
                {
                    foreach (var o in h.OwnerEntities)
                        Console.WriteLine($"  [ENTITY] {o.EntityId} ({o.EntityType}, {o.Hops} hops)  chain: {o.Chain}");
                }
                else if (game is not null)
                {
                    Console.WriteLine("  [ENTITY] (no EntityResource found within search bounds; try higher --max-hops or --max-parent-groups)");
                }
            }
        }
        finally
        {
            game?.Dispose();
        }

        return 0;
    }

    private static int RunListParts(string[] args)
    {
        string? gameDir = null;
        string? profileArg = null;
        string? filterKw = null;
        string? outFile = null;
        var rootArgs = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--root" when i + 1 < args.Length: rootArgs.Add(args[++i]); break;
                case "--profile" when i + 1 < args.Length: profileArg = args[++i]; break;
                case "--filter" when i + 1 < args.Length: filterKw = args[++i]; break;
                case "--out" when i + 1 < args.Length: outFile = args[++i]; break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir (or CHIRALPACKER_GAME_DIR).");

        EntityProfile? profile = null;
        if (!string.IsNullOrWhiteSpace(profileArg))
            profile = EntityProfile.Load(profileArg);

        var tools = ToolLocator.Resolve();
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);
        var roots = ResolveRoots(game, rootArgs, profile, Console.WriteLine);
        if (roots.Count == 0)
            throw new ArgumentException("Specify at least one --root <g:i> or --profile <name|path>.");

        var parts = ModelPartFinder.ListParts(game, roots, filterKw, Console.WriteLine);
        Console.WriteLine($"\nListed {parts.Count} ModelPartResource(s):");
        foreach (var p in parts)
        {
            var label = p.PrimaryNames.Count > 0 ? string.Join(", ", p.PrimaryNames) : "(no TextureSet path)";
            var hiddenTag = p.IsHideByDefault ? " [hidden-default]" : "";
            Console.WriteLine($"  [PART] {p.PartId} ({label}){hiddenTag}");
            foreach (var tp in p.TexturePaths.Take(3))
                Console.WriteLine($"         tex: {tp}");
        }

        if (!string.IsNullOrWhiteSpace(outFile))
        {
            PackerJson.WriteFile(outFile, parts);
            Console.WriteLine($"\nSaved parts list JSON -> {Path.GetFullPath(outFile)}");
        }

        return 0;
    }

    private static int RunFindPart(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            Console.Error.WriteLine("Usage: chiralpacker find-part <texture_keyword> --game-dir <dir> [--group <gid>] [--limit 50] [--no-parents] [--max-hops 5]");
            return 1;
        }

        var keyword = args[0];
        string? gameDir = null;
        int? scopeGroup = null;
        var limit = 50;
        var includeParents = true;
        var maxHops = 5;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--group" when i + 1 < args.Length: scopeGroup = int.Parse(args[++i]); break;
                case "--limit" when i + 1 < args.Length: limit = int.Parse(args[++i]); break;
                case "--no-parents" or "--same-group": includeParents = false; break;
                case "--max-hops" when i + 1 < args.Length: maxHops = int.Parse(args[++i]); break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir (or CHIRALPACKER_GAME_DIR).");

        var tools = ToolLocator.Resolve();
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);
        var texIndex = TexturePathIndex.TryLoad(gameDir);
        var hits = ModelPartFinder.FindPartsByTexturePath(
            game, keyword, scopeGroup, includeParents, limit, maxHops, Console.WriteLine,
            textureIndex: texIndex);
        Console.WriteLine($"\nFound {hits.Count} TextureSet hit(s) matching '{keyword}':");
        foreach (var h in hits)
        {
            var shortName = h.MatchedPaths.FirstOrDefault() ?? "";
            var slash = shortName.LastIndexOfAny(['/', '\\']);
            if (slash >= 0) shortName = shortName[(slash + 1)..];
            Console.WriteLine($"[TEXSET] {h.TextureSetId}  ({shortName})");
            foreach (var p in h.MatchedPaths.Take(3))
                Console.WriteLine($"  path   : {p}");
            foreach (var mp in h.ModelPartIds)
                Console.WriteLine($"  [PART] {mp} ({shortName})");
            foreach (var ent in h.OwnerEntityIds.Take(4))
                Console.WriteLine($"  [ENTITY] {ent}");
        }

        return 0;
    }

    private static int RunFindOwner(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            Console.Error.WriteLine("Usage: chiralpacker find-owner <group:index> --game-dir <dir> [--no-parents] [--max-hops 6]");
            return 1;
        }

        var targetId = ParseObjectId(args[0]);
        string? gameDir = null;
        var includeParents = true;
        var maxHops = 6;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--no-parents" or "--same-group": includeParents = false; break;
                case "--max-hops" when i + 1 < args.Length: maxHops = int.Parse(args[++i]); break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir (or CHIRALPACKER_GAME_DIR).");

        var tools = ToolLocator.Resolve();
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);
        var res = OwnerEntityRanker.FindBestOwnerEntities(game, targetId, includeParents, maxHops, log: Console.WriteLine);

        Console.WriteLine($"\nTarget: {res.TargetId} ({res.TargetType}) — scanned {res.GroupsScanned} group(s) in {res.ElapsedMs}ms, found {res.Candidates.Count} owner EntityResource(s):");
        foreach (var c in res.Candidates)
        {
            var tag = c.Verdict switch
            {
                "recommended" => "[RECOMMENDED]",
                "caution_giant" => "[CAUTION-GIANT]",
                "minimal_shell" => "[SHELL]",
                _ => "[CANDIDATE]"
            };
            Console.WriteLine($"  {tag,-16} {c.EntityId,-12} score={c.Score,-4} hops={c.Hops}  {c.EntityType}  (comps={c.ComponentCount}, anim={c.AnimationComponents}, snd={c.SoundComponents}, fx={c.FxComponents}, logic={c.LogicComponents})");
            if (c.Reasons.Count > 0)
                Console.WriteLine($"                   reasons: {string.Join(" | ", c.Reasons)}");
            Console.WriteLine($"                   chain  : {c.Chain}");
        }
        return 0;
    }

    private static int RunDump(string[] args)
    {
        string? gameDir = null;
        string? outDir = null;
        var idArgs = new List<string>();
        var uuidArgs = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--out" when i + 1 < args.Length: outDir = args[++i]; break;
                case "--id" when i + 1 < args.Length: idArgs.Add(args[++i]); break;
                case "--ids" when i + 1 < args.Length: idArgs.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "--resolve-uuids" when i + 1 < args.Length: uuidArgs.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir.");
        outDir = Path.GetFullPath(outDir ?? "out/dump");
        Directory.CreateDirectory(outDir);

        var tools = ToolLocator.Resolve();
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);

        var ids = idArgs.Select(ParseObjectId).Distinct().ToList();
        var dumped = 0;
        foreach (var grp in ids.GroupBy(x => x.GroupId).OrderBy(g => g.Key))
        {
            var wanted = grp.Select(x => x.ObjectIndex).ToHashSet();
            var objects = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
            var valid = game.ValidObjectCount(grp.Key);
            foreach (var oid in grp)
            {
                if (oid.ObjectIndex >= valid || oid.ObjectIndex >= objects.Count)
                {
                    Console.WriteLine($"  [skip] {oid} out of range or past truncation ({valid})");
                    continue;
                }
                var obj = objects[oid.ObjectIndex];
                var file = Path.Combine(outDir, $"{obj.Type.Name}_{oid.GroupId}_{oid.ObjectIndex}.json");
                File.WriteAllText(file, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                Console.WriteLine($"  [ok] {oid} ({obj.Type.Name}) -> {Path.GetFileName(file)}");
                dumped++;
            }
        }

        if (uuidArgs.Count > 0)
        {
            var targetGuids = uuidArgs.Select(u => Guid.Parse(u)).ToHashSet();
            var matches = new List<Dictionary<string, object?>>();
            Console.WriteLine($"Scanning JointID & Skeleton objects for {targetGuids.Count} UUID(s)...");

            // 1. Scan all JointID objects across the game (fast metadata filter -> filtered group reads)
            var jointIdRefs = game.FindObjects("JointID", includeDerived: true).ToList();
            foreach (var grp in jointIdRefs.GroupBy(x => x.Id.GroupId).OrderBy(g => g.Key))
            {
                var wanted = grp.Select(x => x.Id.ObjectIndex).ToHashSet();
                var objects = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
                var valid = game.ValidObjectCount(grp.Key);
                foreach (var (oid, _) in grp)
                {
                    if (oid.ObjectIndex >= valid || oid.ObjectIndex >= objects.Count) continue;
                    var obj = objects[oid.ObjectIndex];
                    if (TryExtractObjectUuid(obj, out var g) && targetGuids.Contains(g))
                    {
                        var file = Path.Combine(outDir, $"{obj.Type.Name}_{oid.GroupId}_{oid.ObjectIndex}.json");
                        File.WriteAllText(file, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                        matches.Add(new Dictionary<string, object?>
                        {
                            ["uuid"] = g.ToString(),
                            ["matched_object_id"] = oid.ToString(),
                            ["matched_type"] = obj.Type.Name,
                            ["name"] = obj.Get<string>("Name") ?? obj.Get<string>("JointName"),
                            ["raw_json"] = Path.GetFileName(file)
                        });
                        Console.WriteLine($"  [UUID HIT] {g} -> {oid} ({obj.Type.Name})");
                    }
                }
            }

            // 2. Also check dumped Skeletons' Joints lists for matching Joint UUIDs or JointID refs
            PackerJson.WriteFile(Path.Combine(outDir, "uuid_resolution.json"), new
            {
                requested_uuids = uuidArgs,
                matches
            });
            Console.WriteLine($"UUID scan complete: {matches.Count} hit(s) written to uuid_resolution.json");
        }

        Console.WriteLine($"Dumped {dumped}/{ids.Count} raw object(s) -> {outDir}");
        return 0;
    }

    internal static bool TryExtractObjectUuid(TypedObject obj, out Guid guid)
    {
        if (obj["ObjectUUID"] is TypedObject uuidObj)
        {
            var bytes = new byte[16];
            var ok = true;
            for (var i = 0; i < 16; i++)
            {
                if (uuidObj[$"Data{i}"] is sbyte sb) bytes[i] = unchecked((byte)sb);
                else if (uuidObj[$"Data{i}"] is byte b) bytes[i] = b;
                else { ok = false; break; }
            }
            if (ok)
            {
                guid = new Guid(
                    BitConverter.ToUInt32(bytes, 0), BitConverter.ToUInt16(bytes, 4), BitConverter.ToUInt16(bytes, 6),
                    bytes[8], bytes[9], bytes[10], bytes[11], bytes[12], bytes[13], bytes[14], bytes[15]);
                return true;
            }
        }
        if (obj["ObjectUUID"] is UuidRef ur)
        {
            guid = ur.ToGuid();
            return true;
        }
        guid = Guid.Empty;
        return false;
    }

    private static int RunCrawl(string[] args)
    {
        string? gameDir = null;
        string? outFile = null;
        string? profileArg = null;
        var rootArgs = new List<string>();
        var maxDepth = 16;
        var maxProbeDepth = 3;
        var includeEdges = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--root" when i + 1 < args.Length: rootArgs.Add(args[++i]); break;
                case "--profile" when i + 1 < args.Length: profileArg = args[++i]; break;
                case "--out" when i + 1 < args.Length: outFile = args[++i]; break;
                case "--max-depth" when i + 1 < args.Length: maxDepth = int.Parse(args[++i]); break;
                case "--max-probe-depth" when i + 1 < args.Length: maxProbeDepth = int.Parse(args[++i]); break;
                case "--edges": includeEdges = true; break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir (or CHIRALPACKER_GAME_DIR environment variable).");

        EntityProfile? profile = null;
        if (!string.IsNullOrWhiteSpace(profileArg))
            profile = EntityProfile.Load(profileArg);

        var tools = ToolLocator.Resolve();
        Console.WriteLine($"Opening DS2 game: {gameDir}");
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);

        var roots = ResolveRoots(game, rootArgs, profile, Console.WriteLine);
        if (roots.Count == 0)
            throw new ArgumentException("Specify at least one --root <group:index> or --profile <name|path>.");

        Console.WriteLine($"Crawling {roots.Count} root(s): {string.Join(", ", roots)}");
        var options = new CrawlOptions
        {
            MaxDepth = maxDepth,
            MaxProbeDepth = maxProbeDepth,
            IncludeEdgesInReport = includeEdges
        };

        var result = EntityCrawler.Crawl(game, roots, options, Console.WriteLine);

        Console.WriteLine();
        Console.WriteLine($"Crawl completed in {result.Stats.ElapsedSeconds:F3}s:");
        Console.WriteLine($"  Total nodes          : {result.Stats.TotalNodes}");
        Console.WriteLine($"  Distinct groups      : {result.Stats.DistinctGroupsTouched} ({result.Stats.GroupReadPasses} filtered group reads)");
        Console.WriteLine($"  Cross-group edges    : {result.Stats.CrossGroupEdges}");
        Console.WriteLine($"  Warnings             : {result.Warnings.Count}");
        Console.WriteLine("  By category:");
        foreach (var (cat, count) in result.Stats.CountsByCategory)
            Console.WriteLine($"    {cat,-16} : {count}");

        if (!string.IsNullOrWhiteSpace(outFile))
        {
            PackerJson.WriteFile(outFile, result);
            Console.WriteLine($"\nSaved dependency preview JSON -> {Path.GetFullPath(outFile)}");
        }

        return 0;
    }

    private static int RunPack(string[] args)
    {
        string? gameDir = null;
        string? outDir = null;
        string? profileArg = null;
        string? bundleName = null;
        string? wwiserCache = null;
        string? toolsDir = null;
        string? vgmstreamOverride = null;
        string? wwiserOverride = null;
        string? edgeAnimDirOverride = null;
        var rootArgs = new List<string>();
        var allLods = false;
        var noPng = false;
        var noAudio = false;
        var noAnimations = false;
        var noExeAnalysis = false;
        var keepRawEdge = false;
        var exportHaptics = false;
        var exportAudioLayers = false;
        var audioVariants = "default";
        var randomSamples = 3;
        string? sharedDir = null;
        var noShared = false;
        var excludeCommonPaint = false;
        var flipNormalY = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--root" when i + 1 < args.Length: rootArgs.Add(args[++i]); break;
                case "--profile" when i + 1 < args.Length: profileArg = args[++i]; break;
                case "--out" when i + 1 < args.Length: outDir = args[++i]; break;
                case "--name" when i + 1 < args.Length: bundleName = args[++i]; break;
                case "--tools-dir" when i + 1 < args.Length: toolsDir = args[++i]; break;
                case "--wwiser-cache" when i + 1 < args.Length: wwiserCache = args[++i]; break;
                case "--vgmstream" when i + 1 < args.Length: vgmstreamOverride = args[++i]; break;
                case "--wwiser" when i + 1 < args.Length: wwiserOverride = args[++i]; break;
                case "--edgeanim-dir" when i + 1 < args.Length: edgeAnimDirOverride = args[++i]; break;
                case "--audio-variants" when i + 1 < args.Length: audioVariants = args[++i]; break;
                case "--random-samples" when i + 1 < args.Length: randomSamples = int.Parse(args[++i]); break;
                case "--all-lods": allLods = true; break;
                case "--no-png": noPng = true; break;
                case "--no-audio": noAudio = true; break;
                case "--no-animations": noAnimations = true; break;
                case "--no-exe-analysis": noExeAnalysis = true; break;
                case "--keep-raw-edge": keepRawEdge = true; break;
                case "--export-haptics": exportHaptics = true; break;
                case "--export-audio-layers": exportAudioLayers = true; break;
                case "--shared-dir" when i + 1 < args.Length: sharedDir = args[++i]; break;
                case "--no-shared": noShared = true; break;
                case "--exclude-common-paint": excludeCommonPaint = true; break;
                case "--flip-normal-y": flipNormalY = true; break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir (or CHIRALPACKER_GAME_DIR).");

        EntityProfile? profile = null;
        if (!string.IsNullOrWhiteSpace(profileArg))
            profile = EntityProfile.Load(profileArg);

        var tools = ToolLocator.Resolve(new ToolOverrides(
            ToolsDir: toolsDir,
            VgmstreamPath: vgmstreamOverride,
            WwiserPyzPath: wwiserOverride,
            EdgeAnimDir: edgeAnimDirOverride));

        Console.WriteLine($"Opening DS2 game: {gameDir}");
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);

        return ExecutePackInProcess(
            game,
            gameDir,
            tools,
            new PackInProcessRequest(
                Roots: rootArgs,
                Profile: profile,
                OutDir: outDir,
                BundleName: bundleName,
                SharedDir: sharedDir,
                NoShared: noShared,
                WwiserCacheDir: wwiserCache,
                AudioVariants: audioVariants,
                RandomSamples: randomSamples,
                AllLods: allLods,
                NoPng: noPng,
                NoAudio: noAudio,
                NoAnimations: noAnimations,
                NoExeAnalysis: noExeAnalysis,
                KeepRawEdge: keepRawEdge,
                ExportHaptics: exportHaptics,
                ExportAudioLayers: exportAudioLayers,
                ExcludeCommonPaint: excludeCommonPaint,
                FlipNormalY: flipNormalY),
            log: Console.WriteLine,
            preloadedBankIndexer: null,
            ct: CancellationToken.None);
    }

    internal sealed record PackInProcessRequest(
        IReadOnlyList<string> Roots,
        EntityProfile? Profile,
        string? OutDir,
        string? BundleName,
        string? SharedDir,
        bool NoShared,
        string? WwiserCacheDir,
        string AudioVariants,
        int RandomSamples,
        bool AllLods,
        bool NoPng,
        bool NoAudio,
        bool NoAnimations,
        bool NoExeAnalysis,
        bool KeepRawEdge,
        bool ExportHaptics,
        bool ExportAudioLayers,
        bool ExcludeCommonPaint,
        bool FlipNormalY);

    internal static int ExecutePackInProcess(
        DecimaGame game,
        string gameDir,
        ResolvedTools tools,
        PackInProcessRequest req,
        Action<string>? log,
        ChiralPacker.Core.Formats.Wwise.WwiseBankIndexer? preloadedBankIndexer,
        CancellationToken ct)
    {
        var roots = ResolveRoots(game, req.Roots, req.Profile, log);
        if (roots.Count == 0)
            throw new ArgumentException("Specify at least one --root <g:i> or --profile <name|path>.");

        var bundleName = string.IsNullOrWhiteSpace(req.BundleName)
            ? (req.Profile?.Name ?? $"entity_{roots[0].GroupId}_{roots[0].ObjectIndex}")
            : req.BundleName;
        var outRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(req.OutDir) ? "out" : req.OutDir);
        var targetRoot = Path.Combine(outRoot, bundleName);
        var sharedDir = req.SharedDir;
        if (!req.NoShared && string.IsNullOrWhiteSpace(sharedDir))
            sharedDir = Path.Combine(outRoot, "_shared");
        else if (req.NoShared)
            sharedDir = null;
        Directory.CreateDirectory(targetRoot);

        ct.ThrowIfCancellationRequested();
        log?.Invoke($"=== Step 1: Crawling {roots.Count} root(s) -> {targetRoot} ===");
        var crawl = EntityCrawler.Crawl(game, roots, new CrawlOptions { IncludeEdgesInReport = true }, log, ct);
        PackerJson.WriteFile(Path.Combine(targetRoot, "crawl_summary.json"), crawl);

        ct.ThrowIfCancellationRequested();
        log?.Invoke("=== Step 2: Exporting raw root entity JSONs, component logic & material reverse-refs ===");
        var rawEntDir = Path.Combine(targetRoot, "raw_entity_json");
        Directory.CreateDirectory(rawEntDir);
        foreach (var r in roots)
        {
            ct.ThrowIfCancellationRequested();
            var obj = game.ReadObject(r, readSubgroups: false);
            var file = Path.Combine(rawEntDir, $"{obj.Type.Name}_{r.GroupId}_{r.ObjectIndex}.json");
            File.WriteAllText(file, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
        }
        var logicRes = EntityLogicExporter.Export(game, crawl, targetRoot, log, ct);

        ct.ThrowIfCancellationRequested();
        log?.Invoke($"=== Step 3: Exporting packed DDS + PackingInfo-unpacked PNGs (normal Z=reconstruct{(req.FlipNormalY ? ", flipY" : "")}{(req.ExcludeCommonPaint ? ", exclude-common-paint" : "")}{(sharedDir is not null ? $", shared={sharedDir}" : "")}) & materials.json ===");
        var texMat = TextureMaterialExporter.Export(game, crawl, targetRoot, new TextureExportOptions
        {
            ExportPng = !req.NoPng,
            FlipNormalY = req.FlipNormalY,
            SharedDir = sharedDir,
            ExcludeCommonPaint = req.ExcludeCommonPaint
        }, log, ct);

        ct.ThrowIfCancellationRequested();
        log?.Invoke("=== Step 4: Exporting native .cast model & skeleton ===");
        var model = ModelExporter.Export(game, crawl, texMat, targetRoot, bundleName, allLods: req.AllLods, meshToPartName: logicRes.MeshIdToPartName, log, ct);

        ct.ThrowIfCancellationRequested();
        log?.Invoke("=== Step 4.5: Exporting VFX/Particle configs, RenderEffects & curves -> fx/ ===");
        var fxRes = FxExporter.Export(game, crawl, texMat, targetRoot, log, ct);

        AnimationExportResult? animRes = null;
        if (!req.NoAnimations)
        {
            ct.ThrowIfCancellationRequested();
            log?.Invoke("=== Step 5: Exporting animations, events & EdgeAnim clips ===");
            animRes = AnimationExporter.Export(game, crawl, tools, targetRoot, keepRawEdge: req.KeepRawEdge, log, ct);
        }

        AudioExportResult? audioRes = null;
        if (!req.NoAudio)
        {
            ct.ThrowIfCancellationRequested();
            log?.Invoke($"=== Step 6: Exporting audio closure (wwiser + bus haptic filter + vgmstream, random_samples={req.RandomSamples}) ===");
            audioRes = AudioExporter.Export(game, crawl, tools, targetRoot, new AudioExportOptions
            {
                WwiserCacheDir = req.WwiserCacheDir,
                VariantMode = req.AudioVariants,
                RandomSamples = req.RandomSamples,
                ExportHaptics = req.ExportHaptics,
                ExportAudioLayers = req.ExportAudioLayers
            }, log, ct, preloadedBankIndexer, extraAudioRootIds: animRes?.DiscoveredSoundEventIds);
        }

        StateMachineExportResult? stateRes = null;
        if (!req.NoExeAnalysis)
        {
            ct.ThrowIfCancellationRequested();
            log?.Invoke("=== Step 7: Analyzing native DS2.exe components/entities, event-label Xrefs, fullgame.dll graph exports & state machines ===");
            stateRes = StateMachineExporter.Export(
                gameDir,
                req.Profile,
                logicRes.ComponentTypeNames,
                animRes?.DiscoveredEventLabels,
                targetRoot,
                log,
                entityTypeNames: logicRes.EntityTypeNames,
                graphEntryPoints: logicRes.GraphEntryPoints);
        }

        ct.ThrowIfCancellationRequested();
        log?.Invoke("=== Step 8: Writing SHA-256 manifest.json ===");
        var manifestCount = ManifestBuilder.WriteManifest(
            targetRoot,
            bundleName,
            roots.Select(r => r.ToString()).ToList(),
            tools,
            new
            {
                model,
                entity_logic = new { logicRes.ComponentJsonsExported, logicRes.SemanticPropertiesExtracted, logicRes.MaterialReverseRefsFound, logicRes.RootIncomingRefsFound, graph_entry_points = logicRes.GraphEntryPoints?.Count ?? 0 },
                textures = new { texMat.DdsExported, texMat.PngExported, texMat.UnpackedChannelPngs, texMat.DeduplicatedDds, texMat.DeduplicatedPngs, texMat.FailedTextures, materials = texMat.MaterialsByShadingGroupId.Count },
                fx = fxRes,
                animations = animRes,
                audio = audioRes,
                state_machine = stateRes
            });

        log?.Invoke("");
        log?.Invoke($"Pack complete -> {targetRoot} ({manifestCount} files hashed in manifest.json)");
        log?.Invoke($"  Model      : {model.CastPath ?? "(none)"} ({model.MeshesExported} meshes, {model.BonesExported} bones, {model.MaterialsLinked} materials)");
        log?.Invoke($"  Textures   : {texMat.DdsExported} DDS, {texMat.PngExported} PNG ({texMat.FailedTextures} failed/skipped)");
        log?.Invoke($"  FX & Curves: {fxRes.ParticleAndLightConfigs} configs, {fxRes.RenderEffectsExported} RenderEffects, {fxRes.CurvesAndGradientsExported} curves, {fxRes.FxTexturesLinked} FX textures");
        if (animRes is not null)
            log?.Invoke($"  Animations : {animRes.TotalAnimations} clips ({animRes.SmdConverted} SMD, {animRes.RawEdgeSaved} raw EdgeAnim)");
        if (audioRes is not null)
            log?.Invoke($"  Audio      : {audioRes.EventsFound} events, {audioRes.UniqueWemsExported} WEMs, {audioRes.PortableTxtpsExported} TXTPs, {audioRes.EventWavsRendered} WAVs ({audioRes.HapticWemsDetected} haptic stripped)");
        if (stateRes is not null)
            log?.Invoke($"  NativeExe  : {stateRes.Status} ({stateRes.NativeComponentsDiscovered} C++ comps, {stateRes.EventLabelXrefsFound} event xrefs, {stateRes.StatesExtracted} profile states)");

        return 0;
    }

    internal static List<ObjectId> ResolveRoots(DecimaGame game, IEnumerable<string> rootArgs, EntityProfile? profile, Action<string>? log)
    {
        var roots = new List<ObjectId>();
        foreach (var r in rootArgs)
        {
            var oid = ParseObjectId(r);
            if (!roots.Contains(oid)) roots.Add(oid);
        }
        if (profile?.Roots is not null)
        {
            foreach (var r in profile.Roots)
            {
                var oid = ParseObjectId(r);
                if (!roots.Contains(oid)) roots.Add(oid);
            }
        }
        if (profile?.SeedTypes is { Count: > 0 })
        {
            log?.Invoke($"Resolving {profile.SeedTypes.Count} patch-resilient seed_type(s) from profile '{profile.Name}'...");
            foreach (var oid in EntityFinder.ResolveSeedTypes(game, profile.SeedTypes, log))
            {
                if (!roots.Contains(oid)) roots.Add(oid);
            }
        }
        return roots;
    }

    internal static ObjectId ParseObjectId(string text)
    {
        var parts = text.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var g) || !int.TryParse(parts[1], out var idx))
            throw new ArgumentException($"Invalid ObjectId '{text}'. Expected <group>:<index> (e.g. 31126:88).");
        return new ObjectId(g, idx);
    }

    private static int RunIndex(string[] args)
    {
        string? gameDir = null;
        string? cacheDir = null;
        var force = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--cache-dir" when i + 1 < args.Length: cacheDir = args[++i]; break;
                case "--force": force = true; break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir (or CHIRALPACKER_GAME_DIR).");

        if (!force)
        {
            var existing = TexturePathIndex.TryLoad(gameDir, cacheDir);
            if (existing is not null)
            {
                Console.WriteLine($"TextureSet index already up to date (use --force to rebuild):");
                Console.WriteLine($"  file         : {existing.FilePath}");
                Console.WriteLine($"  fingerprint  : {existing.Fingerprint}");
                Console.WriteLine($"  built_utc    : {existing.BuiltUtc:O}");
                Console.WriteLine($"  texture_sets : {existing.TextureSetCount}");
                Console.WriteLine($"  texture_paths: {existing.TexturePathCount}");
                return 0;
            }
        }

        var tools = ToolLocator.Resolve();
        Console.WriteLine($"Opening DS2 game: {gameDir}");
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lastReport = 0;
        var built = TexturePathIndex.BuildAndSave(game, gameDir, cacheDir, p =>
        {
            if (p.GroupsProcessed == p.TotalGroups || p.GroupsProcessed - lastReport >= 50)
            {
                lastReport = p.GroupsProcessed;
                Console.WriteLine($"  [{p.GroupsProcessed}/{p.TotalGroups} groups] {p.TextureSetsIndexed} TextureSets, {p.TexturePathsIndexed} paths...");
            }
        });
        sw.Stop();

        Console.WriteLine($"\nBuilt persistent TextureSet index in {sw.Elapsed.TotalSeconds:F2}s:");
        Console.WriteLine($"  file         : {built.FilePath}");
        Console.WriteLine($"  fingerprint  : {built.Fingerprint}");
        Console.WriteLine($"  texture_sets : {built.TextureSetCount}");
        Console.WriteLine($"  texture_paths: {built.TexturePathCount}");
        return 0;
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
ChiralPacker — Death Stranding 2 (Decima) Entity Asset Closure Packer

Usage:
  chiralpacker doctor [--game-dir <dir>] [--tools-dir <dir>] [--json]
  chiralpacker setup-tools [--tools-dir <dir>] [--force]
  chiralpacker find       [<pattern>] --game-dir <dir> [--incoming <pattern>] [--exact-incoming] [--exact] [--parents] [--no-owners] [--limit N] [--save-profile <name>]
  chiralpacker find-audio <audio_name_or_file> [--game-dir <dir>] [--sound-map <path>] [--exact] [--no-parents] [--no-owners] [--max-hops 8] [--limit 30]
  chiralpacker list-parts --game-dir <dir> (--root <g:i>... | --profile <name|path>) [--filter <kw>] [--out <file.json>]
  chiralpacker find-part  <texture_keyword> --game-dir <dir> [--group <gid>] [--limit 50] [--no-parents] [--max-hops 5]
  chiralpacker find-owner <group:index> --game-dir <dir> [--no-parents] [--max-hops 6]
  chiralpacker index      --game-dir <dir> [--force] [--cache-dir <dir>]
  chiralpacker crawl --game-dir <dir> (--root <g:i>... | --profile <name|path>) [--out <file.json>] [--max-depth N] [--max-probe-depth N] [--edges]
  chiralpacker dump  --game-dir <dir> --ids <g:i,...> [--resolve-uuids <uuid,...>] [--out <dir>]
  chiralpacker pack  --game-dir <dir> (--root <g:i>... | --profile <name|path>) [--out <dir>] [--name <bundle>] [--shared-dir <dir> | --no-shared] [--exclude-common-paint] [--all-lods] [--no-png] [--flip-normal-y]
  chiralpacker ui    [--port 5290] [--game-dir <dir>] [--no-open]
""");
    }
}
