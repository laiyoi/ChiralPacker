using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using OdradekSharp.Ds2;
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
                "crawl" => RunCrawl(rest),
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

        if (!string.IsNullOrWhiteSpace(profileArg))
        {
            var profile = EntityProfile.Load(profileArg);
            rootArgs.AddRange(profile.Roots);
        }

        if (rootArgs.Count == 0)
            throw new ArgumentException("Specify at least one --root <group:index> or --profile <name|path>.");

        var roots = rootArgs.Select(ParseObjectId).Distinct().ToList();
        var tools = ToolLocator.Resolve();

        Console.WriteLine($"Opening DS2 game: {gameDir}");
        using var game = DecimaGame.Open(gameDir, tools.TypesJson, tools.ExtensionsJson);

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
  chiralpacker crawl --game-dir <dir> (--root <g:i>... | --profile <name|path>) [--out <file.json>] [--max-depth N] [--max-probe-depth N] [--edges]
""");
    }
}
