using System.Security.Cryptography;
using System.Text;
using ChiralPacker.Core.Config;
using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Crawling;

public sealed record TextureIndexProgress(
    int GroupsProcessed,
    int TotalGroups,
    int TextureSetsIndexed,
    int TexturePathsIndexed);

public sealed record TextureIndexEntry(
    ObjectId TextureSetId,
    string[] Paths);

/// <summary>
/// L2 persistent index mapping every TextureSet coordinate (Group:Index) in a DS2 install
/// to its artist texture filenames (<c>TextureDesc[].Path</c>).
/// Stored in local <c>.cache/texture_index_&lt;fingerprint&gt;.tsv</c> (UTF-8 without BOM),
/// automatically keyed to <c>streaming_graph.core</c> size + UTC timestamp.
/// </summary>
public sealed class TexturePathIndex
{
    public const int SchemaVersion = 1;

    private readonly List<TextureIndexEntry> _entries;

    public string Fingerprint { get; }
    public string FilePath { get; }
    public DateTime BuiltUtc { get; }
    public int TextureSetCount => _entries.Count;
    public int TexturePathCount { get; }
    public IReadOnlyList<TextureIndexEntry> Entries => _entries;

    private TexturePathIndex(
        string fingerprint,
        string filePath,
        DateTime builtUtc,
        List<TextureIndexEntry> entries,
        int texturePathCount)
    {
        Fingerprint = fingerprint;
        FilePath = filePath;
        BuiltUtc = builtUtc;
        _entries = entries;
        TexturePathCount = texturePathCount;
    }

    public static string ResolveCacheDir(string? explicitCacheDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitCacheDir))
            return Path.GetFullPath(explicitCacheDir.Trim());

        var env = Environment.GetEnvironmentVariable("CHIRALPACKER_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());

        var cwd = Environment.CurrentDirectory;
        if (File.Exists(Path.Combine(cwd, "ChiralPacker.sln")) || Directory.Exists(Path.Combine(cwd, "ui")))
            return Path.Combine(cwd, ".cache");

        return Path.Combine(AppContext.BaseDirectory, ".cache");
    }

    public static string ComputeGameFingerprint(string gameDir)
    {
        var full = Path.GetFullPath(gameDir);
        var candidates = new[]
        {
            Path.Combine(full, "LocalCacheWinGame", "package", "streaming_graph.core"),
            Path.Combine(full, "package", "streaming_graph.core"),
            Path.Combine(full, "streaming_graph.core")
        };

        var graphFile = candidates.FirstOrDefault(File.Exists);
        string raw;
        if (graphFile is not null)
        {
            var fi = new FileInfo(graphFile);
            raw = $"v{SchemaVersion}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        }
        else
        {
            raw = $"v{SchemaVersion}|dir|{full.ToLowerInvariant()}";
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public static string GetIndexFilePath(string gameDir, string? cacheDir = null)
    {
        var dir = ResolveCacheDir(cacheDir);
        var fp = ComputeGameFingerprint(gameDir);
        return Path.Combine(dir, $"texture_index_{fp}.tsv");
    }

    public static TexturePathIndex? TryLoad(string gameDir, string? cacheDir = null)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return null;

        var expectedFp = ComputeGameFingerprint(gameDir);
        var path = Path.Combine(ResolveCacheDir(cacheDir), $"texture_index_{expectedFp}.tsv");
        if (!File.Exists(path)) return null;

        try
        {
            var entries = new List<TextureIndexEntry>();
            var totalPaths = 0;
            var versionOk = false;
            var fpOk = false;
            var builtUtc = File.GetLastWriteTimeUtc(path);

            using var sr = new StreamReader(path, PackerJson.Utf8NoBom);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (line.Length == 0) continue;
                if (line[0] == '#')
                {
                    if (line.StartsWith("# version=", StringComparison.Ordinal))
                        versionOk = int.TryParse(line["# version=".Length..], out var v) && v == SchemaVersion;
                    else if (line.StartsWith("# fingerprint=", StringComparison.Ordinal))
                        fpOk = string.Equals(line["# fingerprint=".Length..].Trim(), expectedFp, StringComparison.OrdinalIgnoreCase);
                    else if (line.StartsWith("# built_utc=", StringComparison.Ordinal) &&
                             DateTime.TryParse(line["# built_utc=".Length..].Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
                        builtUtc = dt;
                    continue;
                }

                var parts = line.Split('\t');
                if (parts.Length < 2) continue;
                var colon = parts[0].IndexOf(':');
                if (colon <= 0) continue;
                if (!int.TryParse(parts[0].AsSpan(0, colon), out var gid) ||
                    !int.TryParse(parts[0].AsSpan(colon + 1), out var idx))
                    continue;

                var paths = new string[parts.Length - 1];
                Array.Copy(parts, 1, paths, 0, paths.Length);
                entries.Add(new TextureIndexEntry(new ObjectId(gid, idx), paths));
                totalPaths += paths.Length;
            }

            if (!versionOk || !fpOk) return null;
            return new TexturePathIndex(expectedFp, path, builtUtc, entries, totalPaths);
        }
        catch
        {
            return null;
        }
    }

    public static TexturePathIndex BuildAndSave(
        DecimaGame game,
        string gameDir,
        string? cacheDir = null,
        Action<TextureIndexProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        var fp = ComputeGameFingerprint(gameDir);
        var dir = ResolveCacheDir(cacheDir);
        Directory.CreateDirectory(dir);
        var targetPath = Path.Combine(dir, $"texture_index_{fp}.tsv");
        var tempPath = targetPath + ".tmp";

        var rtti = RttiTypeIndex.GetOrBuild(game);
        var allSets = rtti.GetObjects("TextureSet");
        var byGroup = allSets
            .GroupBy(id => id.GroupId)
            .OrderBy(g => g.Key)
            .ToList();

        var bag = new System.Collections.Concurrent.ConcurrentBag<TextureIndexEntry>();
        var totalPaths = 0;
        var totalSets = 0;
        var doneGroups = 0;
        var totalGroups = byGroup.Count;
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
            CancellationToken = ct
        };

        Parallel.ForEach(byGroup, parallelOpts, grp =>
        {
            var gid = grp.Key;
            var wanted = grp.Select(id => id.ObjectIndex).ToHashSet();
            var objs = game.ReadGroupFiltered(gid, wanted, readSubgroups: false, collectPayload: true);
            var valid = Math.Min(game.ValidObjectCount(gid), objs.Count);
            var localSets = 0;
            var localPaths = 0;

            foreach (var oid in grp)
            {
                if (oid.ObjectIndex < 0 || oid.ObjectIndex >= valid) continue;
                var paths = ExtractTextureSetPaths(objs[oid.ObjectIndex]);
                if (paths.Length == 0) continue;

                bag.Add(new TextureIndexEntry(oid, paths));
                localSets++;
                localPaths += paths.Length;
            }

            var setsNow = localSets > 0 ? Interlocked.Add(ref totalSets, localSets) : Volatile.Read(ref totalSets);
            var pathsNow = localPaths > 0 ? Interlocked.Add(ref totalPaths, localPaths) : Volatile.Read(ref totalPaths);
            var doneNow = Interlocked.Increment(ref doneGroups);
            if (doneNow == totalGroups || doneNow % 50 == 0)
                onProgress?.Invoke(new TextureIndexProgress(doneNow, totalGroups, setsNow, pathsNow));
        });

        var entries = bag
            .OrderBy(e => e.TextureSetId.GroupId)
            .ThenBy(e => e.TextureSetId.ObjectIndex)
            .ToList();

        var builtUtc = DateTime.UtcNow;
        using (var sw = new StreamWriter(tempPath, append: false, PackerJson.Utf8NoBom))
        {
            sw.WriteLine("# ChiralPacker TextureSet Path Index");
            sw.WriteLine($"# version={SchemaVersion}");
            sw.WriteLine($"# fingerprint={fp}");
            sw.WriteLine($"# built_utc={builtUtc:O}");
            sw.WriteLine($"# texture_sets={entries.Count}");
            sw.WriteLine($"# texture_paths={totalPaths}");

            foreach (var entry in entries)
            {
                sw.Write(entry.TextureSetId.GroupId);
                sw.Write(':');
                sw.Write(entry.TextureSetId.ObjectIndex);
                foreach (var p in entry.Paths)
                {
                    sw.Write('\t');
                    sw.Write(p.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '));
                }
                sw.WriteLine();
            }
        }

        File.Move(tempPath, targetPath, overwrite: true);
        return new TexturePathIndex(fp, targetPath, builtUtc, entries, totalPaths);
    }

    public List<(ObjectId SetId, List<string> Paths)> Search(
        string keyword,
        int? scopeGroupId = null,
        int limit = 50)
    {
        var results = new List<(ObjectId SetId, List<string> Paths)>();
        if (string.IsNullOrWhiteSpace(keyword) || limit <= 0) return results;

        var kw = keyword.Trim();
        foreach (var entry in _entries)
        {
            if (scopeGroupId.HasValue && entry.TextureSetId.GroupId != scopeGroupId.Value)
                continue;

            List<string>? matched = null;
            for (var i = 0; i < entry.Paths.Length; i++)
            {
                var p = entry.Paths[i];
                if (p.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    matched ??= [];
                    matched.Add(p);
                }
            }

            if (matched is not null)
            {
                results.Add((entry.TextureSetId, matched));
                if (results.Count >= limit) break;
            }
        }

        return results;
    }

    private static string[] ExtractTextureSetPaths(TypedObject texSet)
    {
        if (texSet["TextureDesc"] is not IReadOnlyList<object?> descs || descs.Count == 0)
            return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(descs.Count);
        foreach (var item in descs)
        {
            if (item is TypedObject td && td.Get<string>("Path") is { Length: > 0 } path && seen.Add(path))
                list.Add(path);
        }
        return list.Count == 0 ? Array.Empty<string>() : list.ToArray();
    }
}
