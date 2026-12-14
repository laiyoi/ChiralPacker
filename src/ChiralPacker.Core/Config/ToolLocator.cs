namespace ChiralPacker.Core.Config;

public sealed record ToolOverrides(
    string? ToolsDir = null,
    string? VgmstreamPath = null,
    string? WwiserPyzPath = null,
    string? WwiserCliScriptPath = null,
    string? WwnamesDbPath = null,
    string? PythonExePath = null,
    string? EdgeAnimDir = null);

public sealed record ResolvedTools(
    string ToolsRoot,
    string? TypesJson,
    string? ExtensionsJson,
    string? VgmstreamCli,
    string? WwiserPyz,
    string? WwiserCliScript,
    string? WwnamesDb,
    string? PythonExe,
    string? EdgeAnimDecompiler,
    string? EdgeToSmd);

/// <summary>
/// Portable tool discovery with zero hardcoded host paths.
/// Resolution order: explicit CLI override -> env var -> bundled ./tools -> system PATH.
/// </summary>
public static class ToolLocator
{
    public static IReadOnlyList<string> ResolveToolRoots(string? explicitToolsDir = null)
    {
        var roots = new List<string>();
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            var full = Path.GetFullPath(p);
            if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                roots.Add(full);
        }

        if (!string.IsNullOrWhiteSpace(explicitToolsDir))
            Add(explicitToolsDir);

        var envTools = Environment.GetEnvironmentVariable("CHIRALPACKER_TOOLS_DIR");
        if (!string.IsNullOrWhiteSpace(envTools))
            Add(envTools);

        var baseTools = Path.Combine(AppContext.BaseDirectory, "tools");
        if (Directory.Exists(baseTools))
            Add(baseTools);

        // When running from repo bin/Debug|Release/net10.0, also include workspace-level tools/
        // (even if bin/.../tools already exists with copied wwiser_cli.py).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools");
            if (Directory.Exists(candidate))
                Add(candidate);
        }

        if (roots.Count == 0)
            Add(baseTools);

        return roots;
    }

    public static string ResolveToolsRoot(string? explicitToolsDir = null)
        => ResolveToolRoots(explicitToolsDir)[0];

    public static ResolvedTools Resolve(ToolOverrides? overrides = null)
    {
        overrides ??= new ToolOverrides();
        var toolRoots = ResolveToolRoots(overrides.ToolsDir);
        var toolsRoot = toolRoots[0];

        var typesJson = FindFirstFile(
            Path.Combine(AppContext.BaseDirectory, "Data", "types.json"),
            Path.Combine(Environment.CurrentDirectory, "Data", "types.json"));

        var extensionsJson = FindFirstFile(
            Path.Combine(AppContext.BaseDirectory, "Data", "extensions.json"),
            Path.Combine(Environment.CurrentDirectory, "Data", "extensions.json"));

        var vgmstream = FirstExisting(
            new[] { overrides.VgmstreamPath, Environment.GetEnvironmentVariable("CHIRALPACKER_VGMSTREAM") }
                .Concat(toolRoots.Select(r => FindRecursive(Path.Combine(r, "vgmstream"), "vgmstream-cli.exe")))
                .Append(FindInPath("vgmstream-cli.exe"))
                .ToArray());

        var wwiserPyz = FirstExisting(
            new[] { overrides.WwiserPyzPath, Environment.GetEnvironmentVariable("CHIRALPACKER_WWISER") }
                .Concat(toolRoots.Select(r => Path.Combine(r, "wwiser", "wwiser.pyz")))
                .ToArray());

        var wwiserCli = FirstExisting(
            new[] { overrides.WwiserCliScriptPath }
                .Concat(toolRoots.Select(r => Path.Combine(r, "wwiser", "wwiser_cli.py")))
                .Append(Path.Combine(AppContext.BaseDirectory, "tools", "wwiser", "wwiser_cli.py"))
                .ToArray());

        var wwnamesDb = FirstExisting(
            new[] { overrides.WwnamesDbPath, Environment.GetEnvironmentVariable("CHIRALPACKER_WWNAMES_DB"),
                    wwiserPyz is not null ? Path.Combine(Path.GetDirectoryName(wwiserPyz)!, "wwnames.db3") : null }
                .Concat(toolRoots.Select(r => Path.Combine(r, "wwiser", "wwnames.db3")))
                .ToArray());

        var pythonExe = FirstExisting(
            new[] { overrides.PythonExePath, Environment.GetEnvironmentVariable("CHIRALPACKER_PYTHON") }
                .Concat(toolRoots.Select(r => Path.Combine(r, "python", "python.exe")))
                .Append(FindInPath("python.exe"))
                .ToArray());

        var edgeDir = FirstExistingDir(
            new[] { overrides.EdgeAnimDir, Environment.GetEnvironmentVariable("CHIRALPACKER_EDGEANIM_DIR") }
                .Concat(toolRoots.Select(r => Path.Combine(r, "edgeanim")))
                .ToArray());

        var edgeDecomp = edgeDir is not null ? FindFirstFile(Path.Combine(edgeDir, "edgeanimdecompiler64.exe")) : null;
        var edgeToSmd = edgeDir is not null ? FindFirstFile(Path.Combine(edgeDir, "Edgetosmd_i.exe")) : null;

        return new ResolvedTools(
            ToolsRoot: toolsRoot,
            TypesJson: typesJson,
            ExtensionsJson: extensionsJson,
            VgmstreamCli: vgmstream,
            WwiserPyz: wwiserPyz,
            WwiserCliScript: wwiserCli,
            WwnamesDb: wwnamesDb,
            PythonExe: pythonExe,
            EdgeAnimDecompiler: edgeDecomp,
            EdgeToSmd: edgeToSmd);
    }

    private static string? FirstExisting(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                return Path.GetFullPath(c);
        }
        return null;
    }

    private static string? FirstExistingDir(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && Directory.Exists(c))
                return Path.GetFullPath(c);
        }
        return null;
    }

    private static string? FindFirstFile(params string[] candidates)
        => FirstExisting(candidates);

    private static string? FindRecursive(string rootDir, string fileName)
    {
        if (!Directory.Exists(rootDir)) return null;
        try
        {
            return Directory.EnumerateFiles(rootDir, fileName, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static string? FindInPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (var seg in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(seg.Trim(), exeName);
                if (File.Exists(full)) return Path.GetFullPath(full);
            }
            catch
            {
                // Ignore malformed PATH segments.
            }
        }
        return null;
    }
}
