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
    public static string ResolveToolsRoot(string? explicitToolsDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitToolsDir))
            return Path.GetFullPath(explicitToolsDir);

        var envTools = Environment.GetEnvironmentVariable("CHIRALPACKER_TOOLS_DIR");
        if (!string.IsNullOrWhiteSpace(envTools))
            return Path.GetFullPath(envTools);

        var baseTools = Path.Combine(AppContext.BaseDirectory, "tools");
        if (Directory.Exists(baseTools))
            return baseTools;

        // When running from repo bin/Debug|Release/net10.0, check workspace-level tools/ as well.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools");
            if (Directory.Exists(candidate))
                return candidate;
        }

        return baseTools;
    }

    public static ResolvedTools Resolve(ToolOverrides? overrides = null)
    {
        overrides ??= new ToolOverrides();
        var toolsRoot = ResolveToolsRoot(overrides.ToolsDir);

        var typesJson = FindFirstFile(
            Path.Combine(AppContext.BaseDirectory, "Data", "types.json"),
            Path.Combine(Environment.CurrentDirectory, "Data", "types.json"));

        var extensionsJson = FindFirstFile(
            Path.Combine(AppContext.BaseDirectory, "Data", "extensions.json"),
            Path.Combine(Environment.CurrentDirectory, "Data", "extensions.json"));

        var vgmstream = FirstExisting(
            overrides.VgmstreamPath,
            Environment.GetEnvironmentVariable("CHIRALPACKER_VGMSTREAM"),
            FindRecursive(Path.Combine(toolsRoot, "vgmstream"), "vgmstream-cli.exe"),
            FindInPath("vgmstream-cli.exe"));

        var wwiserPyz = FirstExisting(
            overrides.WwiserPyzPath,
            Environment.GetEnvironmentVariable("CHIRALPACKER_WWISER"),
            Path.Combine(toolsRoot, "wwiser", "wwiser.pyz"));

        var wwiserCli = FirstExisting(
            overrides.WwiserCliScriptPath,
            Path.Combine(toolsRoot, "wwiser", "wwiser_cli.py"),
            Path.Combine(AppContext.BaseDirectory, "tools", "wwiser", "wwiser_cli.py"));

        var wwnamesDb = FirstExisting(
            overrides.WwnamesDbPath,
            Environment.GetEnvironmentVariable("CHIRALPACKER_WWNAMES_DB"),
            wwiserPyz is not null ? Path.Combine(Path.GetDirectoryName(wwiserPyz)!, "wwnames.db3") : null,
            Path.Combine(toolsRoot, "wwiser", "wwnames.db3"));

        var pythonExe = FirstExisting(
            overrides.PythonExePath,
            Environment.GetEnvironmentVariable("CHIRALPACKER_PYTHON"),
            Path.Combine(toolsRoot, "python", "python.exe"),
            FindInPath("python.exe"));

        var edgeDir = FirstExistingDir(
            overrides.EdgeAnimDir,
            Environment.GetEnvironmentVariable("CHIRALPACKER_EDGEANIM_DIR"),
            Path.Combine(toolsRoot, "edgeanim"));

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
