using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Exporters;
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
                "crawl" => RunCrawl(rest),
                "pack" => RunPack(rest),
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
        string? saveProfile = null;
        var exact = false;
        var includeParents = false;
        var noOwners = false;
        var limit = 50;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--exact": exact = true; break;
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
        if (string.IsNullOrWhiteSpace(pattern))
            throw new ArgumentException("Missing search pattern. Example: chiralpacker find BBPod --game-dir <dir>");

        var tools = ToolLocator.Resolve();
        Console.WriteLine($"Opening DS2 game: {gameDir}");
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);

        var hits = EntityFinder.FindByTypePattern(
            game, pattern, exactType: exact, resolveOwners: !noOwners, includeParentGroups: includeParents, limit: limit);

        Console.WriteLine($"Matched {hits.Count} object(s) for '{pattern}':");
        foreach (var h in hits)
        {
            Console.WriteLine($"  {h.ObjectId,-14} {h.TypeName}");
            foreach (var owner in h.OwnerEntities)
                Console.WriteLine($"      <- owner {owner.EntityId} ({owner.EntityType}) .{owner.FieldPath}");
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
                Description: $"Auto-generated from `chiralpacker find {pattern}`",
                Roots: null,
                SeedTypes: seedTypes,
                StateMachineProfiles: []);
            PackerJson.WriteFile(outPath, profile);
            Console.WriteLine($"\nSaved patch-resilient profile -> {Path.GetFullPath(outPath)}");
        }

        return 0;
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
        var rootArgs = new List<string>();
        var allLods = false;
        var noPng = false;
        byte normalBlue = 128;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--root" when i + 1 < args.Length: rootArgs.Add(args[++i]); break;
                case "--profile" when i + 1 < args.Length: profileArg = args[++i]; break;
                case "--out" when i + 1 < args.Length: outDir = args[++i]; break;
                case "--name" when i + 1 < args.Length: bundleName = args[++i]; break;
                case "--all-lods": allLods = true; break;
                case "--no-png": noPng = true; break;
                case "--normal-blue" when i + 1 < args.Length: normalBlue = byte.Parse(args[++i]); break;
            }
        }

        gameDir ??= Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR");
        if (string.IsNullOrWhiteSpace(gameDir))
            throw new ArgumentException("Missing --game-dir (or CHIRALPACKER_GAME_DIR).");

        EntityProfile? profile = null;
        if (!string.IsNullOrWhiteSpace(profileArg))
            profile = EntityProfile.Load(profileArg);

        var tools = ToolLocator.Resolve();
        Console.WriteLine($"Opening DS2 game: {gameDir}");
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);

        var roots = ResolveRoots(game, rootArgs, profile, Console.WriteLine);
        if (roots.Count == 0)
            throw new ArgumentException("Specify at least one --root <g:i> or --profile <name|path>.");

        bundleName ??= profile?.Name ?? $"entity_{roots[0].GroupId}_{roots[0].ObjectIndex}";
        var targetRoot = Path.GetFullPath(Path.Combine(outDir ?? "out", bundleName));
        Directory.CreateDirectory(targetRoot);

        Console.WriteLine($"=== Step 1: Crawling {roots.Count} root(s) -> {targetRoot} ===");
        var crawl = EntityCrawler.Crawl(game, roots, new CrawlOptions(), Console.WriteLine);
        PackerJson.WriteFile(Path.Combine(targetRoot, "crawl_summary.json"), crawl);

        Console.WriteLine("=== Step 2: Exporting raw root entity JSONs ===");
        var rawEntDir = Path.Combine(targetRoot, "raw_entity_json");
        Directory.CreateDirectory(rawEntDir);
        foreach (var r in roots)
        {
            var obj = game.ReadObject(r, readSubgroups: false);
            var file = Path.Combine(rawEntDir, $"{obj.Type.Name}_{r.GroupId}_{r.ObjectIndex}.json");
            File.WriteAllText(file, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
        }

        Console.WriteLine($"=== Step 3: Exporting textures (DDS + PNG, normal B={normalBlue}) & materials.json ===");
        var texMat = TextureMaterialExporter.Export(game, crawl, targetRoot, exportPng: !noPng, normalBlueValue: normalBlue, Console.WriteLine);

        Console.WriteLine("=== Step 4: Exporting native .cast model & skeleton ===");
        var model = ModelExporter.Export(game, crawl, texMat, targetRoot, bundleName, allLods: allLods, Console.WriteLine);

        Console.WriteLine();
        Console.WriteLine($"Pack (Phase 2) complete -> {targetRoot}");
        Console.WriteLine($"  Model    : {model.CastPath ?? "(none)"} ({model.MeshesExported} meshes, {model.BonesExported} bones, {model.MaterialsLinked} materials)");
        Console.WriteLine($"  Textures : {texMat.DdsExported} DDS, {texMat.PngExported} PNG ({texMat.FailedTextures} failed/skipped)");
        if (model.Warnings.Count > 0)
            Console.WriteLine($"  Warnings : {model.Warnings.Count} (first: {model.Warnings[0]})");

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

    private static ObjectId ParseObjectId(string text)
    {
        var parts = text.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var g) || !int.TryParse(parts[1], out var idx))
            throw new ArgumentException($"Invalid ObjectId '{text}'. Expected <group>:<index> (e.g. 31126:88).");
        return new ObjectId(g, idx);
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
  chiralpacker find <pattern> --game-dir <dir> [--exact] [--parents] [--no-owners] [--limit N] [--save-profile <name>]
  chiralpacker crawl --game-dir <dir> (--root <g:i>... | --profile <name|path>) [--out <file.json>] [--max-depth N] [--max-probe-depth N] [--edges]
  chiralpacker pack  --game-dir <dir> (--root <g:i>... | --profile <name|path>) [--out <dir>] [--name <bundle>] [--all-lods] [--no-png] [--normal-blue 128]
""");
    }
}
