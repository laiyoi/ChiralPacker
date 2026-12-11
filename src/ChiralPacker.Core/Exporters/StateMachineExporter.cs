using System.Globalization;
using ChiralPacker.Core.Config;
using OdradekSharp.Exe;

namespace ChiralPacker.Core.Exporters;

public sealed record StateMachineExportResult(
    string Status,
    int ProfilesAnalyzed,
    int StatesExtracted,
    string? OutputPath);

/// <summary>
/// Profile-driven native DS2.exe state-machine evidence extractor.
/// Never hardcodes Odradek offsets onto arbitrary entities; skips cleanly when no profile matches or DS2.exe is absent.
/// </summary>
public static class StateMachineExporter
{
    public static StateMachineExportResult Export(
        string gameDir,
        EntityProfile? profile,
        string outputRoot,
        Action<string>? log = null)
    {
        if (profile?.StateMachineProfiles is not { Count: > 0 })
            return new StateMachineExportResult("skipped_no_profile", 0, 0, null);

        var exePath = Path.Combine(gameDir, "DS2.exe");
        if (!File.Exists(exePath))
            return new StateMachineExportResult("skipped_missing_ds2_exe", 0, 0, null);

        log?.Invoke($"Analyzing DS2.exe state machines for {profile.StateMachineProfiles.Count} profile rule(s)...");
        var pe = new PeImage(exePath);
        var profileReports = new List<Dictionary<string, object?>>();
        var totalStates = 0;

        foreach (var rule in profile.StateMachineProfiles)
        {
            var vslot = ParseHexOrInt(rule.PlayAnimVtableOffset);
            var curOff = ParseHexOrInt(rule.CurrentAnimFieldOffset);
            var states = X64StateAnimAnalyzer.AnalyzeStatePrefix(pe, rule.StateClassPrefix, vslot, curOff, rule.MaxAnimIndex);
            totalStates += states.Count;

            profileReports.Add(new Dictionary<string, object?>
            {
                ["component_type"] = rule.ComponentType,
                ["state_class_prefix"] = rule.StateClassPrefix,
                ["play_anim_vtable_offset"] = $"0x{vslot:X}",
                ["current_anim_field_offset"] = $"0x{curOff:X}",
                ["evidence"] = "code_inference",
                ["state_count"] = states.Count,
                ["states"] = states.Select(s => new
                {
                    state_name = s.StateName,
                    class_name = s.ClassName,
                    vtable_rva = $"0x{s.VtableRva:X}",
                    played_indices = s.PlayedIndices,
                    checked_indices = s.CheckedIndices,
                    dynamic_call_count = s.DynamicCallCount
                }).ToList()
            });
        }

        var stateDir = Path.Combine(outputRoot, "state_machine");
        Directory.CreateDirectory(stateDir);
        var outAbs = Path.Combine(stateDir, "native_state_evidence.json");
        PackerJson.WriteFile(outAbs, new
        {
            schema_version = 1,
            evidence = "code_inference",
            exe_name = Path.GetFileName(exePath),
            profile_name = profile.Name,
            profiles = profileReports
        });

        var rel = Path.GetRelativePath(outputRoot, outAbs).Replace('\\', '/');
        log?.Invoke($"State machine evidence exported -> {rel} ({totalStates} state classes analyzed)");
        return new StateMachineExportResult("exported", profileReports.Count, totalStates, rel);
    }

    private static int ParseHexOrInt(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return int.Parse(s, CultureInfo.InvariantCulture);
    }
}
