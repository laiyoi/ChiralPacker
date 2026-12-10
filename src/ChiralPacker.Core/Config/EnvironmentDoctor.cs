using OdradekSharp.Ds2;

namespace ChiralPacker.Core.Config;

public sealed record DoctorCheckItem(
    string Name,
    string Status,
    string? Path,
    string Detail);

public sealed record DoctorReport(
    string ToolsRoot,
    List<DoctorCheckItem> Checks)
{
    public bool CoreReady => Checks
        .Where(c => c.Name is "types.json" or "extensions.json")
        .All(c => c.Status == "OK");
}

public static class EnvironmentDoctor
{
    public static DoctorReport Diagnose(string? gameDir = null, ToolOverrides? overrides = null)
    {
        var tools = ToolLocator.Resolve(overrides);
        var checks = new List<DoctorCheckItem>
        {
            Check("types.json", tools.TypesJson, required: true,
                ok: "Decima RTTI type metadata ready",
                missing: "Missing Data/types.json (rebuild OdradekSharp)"),
            Check("extensions.json", tools.ExtensionsJson, required: true,
                ok: "Decima RTTI extension metadata ready",
                missing: "Missing Data/extensions.json (rebuild OdradekSharp)"),
            Check("wwiser_cli.py", tools.WwiserCliScript, required: false,
                ok: "Headless wwiser launcher ready (no tkinter required)",
                missing: "Missing tools/wwiser/wwiser_cli.py"),
            Check("vgmstream-cli.exe", tools.VgmstreamCli, required: false,
                ok: "Audio WEM/TXTP renderer ready",
                missing: "Missing. Run `chiralpacker setup-tools` to auto-download"),
            Check("wwiser.pyz", tools.WwiserPyz, required: false,
                ok: "Wwise Bank TXTP generator ready",
                missing: "Missing. Run `chiralpacker setup-tools` to auto-download"),
            Check("python.exe", tools.PythonExe, required: false,
                ok: "Python runtime for wwiser ready",
                missing: "Missing. Run `chiralpacker setup-tools` to auto-download embeddable Python"),
            Check("wwnames.db3", tools.WwnamesDb, required: false, optionalOnly: true,
                ok: "Wwise hash-to-name database ready (human-readable Event/Switch names)",
                missing: "Optional not present (wwiser works normally using numeric Event IDs)"),
            Check("edgeanimdecompiler64.exe", tools.EdgeAnimDecompiler, required: false, optionalOnly: true,
                ok: "EdgeAnim binary decompiler ready",
                missing: "Optional manual tool (place in tools/edgeanim/ for .smd export; degrades cleanly to raw .edgeanim)"),
            Check("Edgetosmd_i.exe", tools.EdgeToSmd, required: false, optionalOnly: true,
                ok: "EdgeAnim-to-SMD converter ready",
                missing: "Optional manual tool (place in tools/edgeanim/ for .smd export; degrades cleanly to raw .edgeanim)")
        };

        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            var graphPath = Path.Combine(gameDir, "LocalCacheWinGame", "package", "streaming_graph.core");
            var exePath = Path.Combine(gameDir, "DS2.exe");
            checks.Add(new DoctorCheckItem(
                "streaming_graph.core",
                File.Exists(graphPath) ? "OK" : "MISSING",
                File.Exists(graphPath) ? graphPath : null,
                File.Exists(graphPath) ? "DS2 streaming graph detected" : $"Not found under {gameDir}"));
            checks.Add(new DoctorCheckItem(
                "DS2.exe",
                DecimaGame.Supports(gameDir) ? "OK" : "OPTIONAL_MISSING",
                File.Exists(exePath) ? exePath : null,
                File.Exists(exePath) ? "DS2 executable ready for state-machine analysis" : "Not found (state-machine analysis will be skipped)"));
        }

        return new DoctorReport(tools.ToolsRoot, checks);
    }

    private static DoctorCheckItem Check(string name, string? path, bool required, string ok, string missing, bool optionalOnly = false)
    {
        if (path is not null)
            return new DoctorCheckItem(name, "OK", path, ok);
        var status = required ? "MISSING_REQUIRED" : (optionalOnly ? "OPTIONAL_MISSING" : "MISSING_DOWNLOADABLE");
        return new DoctorCheckItem(name, status, null, missing);
    }
}
