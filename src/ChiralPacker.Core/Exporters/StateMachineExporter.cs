using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ChiralPacker.Core.Config;
using OdradekSharp.Exe;

namespace ChiralPacker.Core.Exporters;

public sealed record StateMachineExportResult(
    string Status,
    int ProfilesAnalyzed,
    int StatesExtracted,
    int NativeComponentsDiscovered,
    int EventLabelXrefsFound,
    string? OutputPath);

/// <summary>
/// Generic native DS2.exe analyzer:
/// 1) Auto-discovers C++ runtime classes &amp; vtables for any entity's DS*ComponentResource types
/// 2) Generic RIP-relative string Xref scanner for any Animation Event Label (e.g. OdradekEnemyLightOn)
/// 3) Optional profile-driven state-machine animation index extraction (via profiles/*.json).
/// </summary>
public static class StateMachineExporter
{
    public static StateMachineExportResult Export(
        string gameDir,
        EntityProfile? profile,
        IReadOnlyList<string>? componentTypeNames,
        IReadOnlyList<string>? animationEventLabels,
        string outputRoot,
        Action<string>? log = null)
    {
        var hasProfile = profile?.StateMachineProfiles is { Count: > 0 };
        var hasComponents = componentTypeNames is { Count: > 0 };
        var hasLabels = animationEventLabels is { Count: > 0 };

        if (!hasProfile && !hasComponents && !hasLabels)
            return new StateMachineExportResult("skipped_nothing_to_analyze", 0, 0, 0, 0, null);

        var exePath = Path.Combine(gameDir, "DS2.exe");
        if (!File.Exists(exePath))
            return new StateMachineExportResult("skipped_missing_ds2_exe", 0, 0, 0, 0, null);

        log?.Invoke("Loading DS2.exe for generic RTTI discovery, event-label Xrefs & profile state analysis...");
        var pe = new PeImage(exePath);

        // 1. Generic C++ runtime component RTTI auto-discovery (strip trailing "Resource")
        var discoveredClasses = new List<Dictionary<string, object?>>();
        var vfuncOwnerMap = new Dictionary<uint, string>();

        if (componentTypeNames is not null)
        {
            foreach (var compType in componentTypeNames.Where(c => c.EndsWith("ComponentResource", StringComparison.Ordinal)))
            {
                var runtimeName = compType[..^"Resource".Length];
                var matches = MsvcRttiScanner.FindClasses(pe, runtimeName + "@@", maxVfuncs: 40);
                foreach (var cls in matches)
                {
                    var primaryVt = cls.Vtables.FirstOrDefault(v => v.Offset == 0);
                    if (primaryVt is not null)
                    {
                        foreach (var vf in primaryVt.Functions)
                            vfuncOwnerMap.TryAdd(vf, cls.DecoratedName);
                    }
                    discoveredClasses.Add(new Dictionary<string, object?>
                    {
                        ["resource_type"] = compType,
                        ["cpp_class"] = cls.DecoratedName,
                        ["vtable_count"] = cls.Vtables.Count,
                        ["primary_vtable_rva"] = primaryVt is not null ? $"0x{primaryVt.VtableRva:X}" : null,
                        ["primary_vfunc_count"] = primaryVt?.Functions.Count ?? 0
                    });
                }
            }
        }

        // 2. Generic Animation Event Label string Xref lookup in DS2.exe (.rdata -> .text RIP-relative lea)
        var eventXrefs = new List<Dictionary<string, object?>>();
        var totalXrefs = 0;
        if (animationEventLabels is { Count: > 0 })
        {
            var rdataStart = pe.RdataSection.PointerToRawData;
            var rdataLen = Math.Min(pe.RdataSection.SizeOfRawData, pe.Data.Length - rdataStart);
            var rdataSpan = pe.Data.AsSpan(rdataStart, Math.Max(0, rdataLen));

            var labelRvas = new Dictionary<uint, string>();
            foreach (var label in animationEventLabels.Where(l => l.Length >= 4))
            {
                var needle = Encoding.ASCII.GetBytes(label + "\0");
                var pos = 0;
                while (pos < rdataSpan.Length)
                {
                    var idx = rdataSpan[pos..].IndexOf(needle);
                    if (idx < 0) break;
                    var absOff = rdataStart + pos + idx;
                    // Ensure start boundary (null byte or section start)
                    if (absOff == rdataStart || pe.Data[absOff - 1] == 0)
                    {
                        if (pe.TryOffsetToRva(absOff, out var strRva))
                            labelRvas.TryAdd(strRva, label);
                    }
                    pos += idx + needle.Length;
                }
            }

            if (labelRvas.Count > 0)
            {
                var hitsByLabel = ScanTextRipRelativeXrefs(pe, labelRvas);
                foreach (var (label, hits) in hitsByLabel.OrderBy(kv => kv.Key))
                {
                    totalXrefs += hits.Count;
                    eventXrefs.Add(new Dictionary<string, object?>
                    {
                        ["event_label"] = label,
                        ["evidence"] = "code_inference",
                        ["xref_count"] = hits.Count,
                        ["xrefs"] = hits.Select(h => new
                        {
                            instruction_rva = $"0x{h.InstrRva:X}",
                            string_rva = $"0x{h.TargetRva:X}",
                            enclosing_function_rva = h.FuncBeginRva.HasValue ? $"0x{h.FuncBeginRva.Value:X}" : null,
                            vtable_owner_hint = h.FuncBeginRva.HasValue && vfuncOwnerMap.TryGetValue(h.FuncBeginRva.Value, out var owner) ? owner : null
                        }).ToList()
                    });
                }
            }
        }

        // 3. Optional profile-driven state machine animation index extraction
        var profileReports = new List<Dictionary<string, object?>>();
        var totalStates = 0;

        if (profile?.StateMachineProfiles is { Count: > 0 })
        {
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
        }

        var stateDir = Path.Combine(outputRoot, "state_machine");
        Directory.CreateDirectory(stateDir);
        var outAbs = Path.Combine(stateDir, "native_state_evidence.json");
        PackerJson.WriteFile(outAbs, new
        {
            schema_version = 2,
            evidence = "code_inference",
            exe_name = Path.GetFileName(exePath),
            profile_name = profile?.Name,
            discovered_cpp_components = discoveredClasses,
            animation_event_label_xrefs = eventXrefs,
            profile_state_machines = profileReports
        });

        var rel = Path.GetRelativePath(outputRoot, outAbs).Replace('\\', '/');
        log?.Invoke($"Native exe evidence -> {rel} ({discoveredClasses.Count} C++ components, {totalXrefs} event-label xrefs, {totalStates} profile states)");
        return new StateMachineExportResult("exported", profileReports.Count, totalStates, discoveredClasses.Count, totalXrefs, rel);
    }

    private readonly record struct RipXrefHit(uint InstrRva, uint TargetRva, uint? FuncBeginRva);

    /// <summary>
    /// Fast linear scan over .text for x64 RIP-relative `lea reg, [rip + disp32]` (REX.W 0x48/0x4C, opcode 0x8D, mod=00 rm=101)
    /// targeting any RVA in <paramref name="targetRvas"/>.
    /// </summary>
    private static Dictionary<string, List<RipXrefHit>> ScanTextRipRelativeXrefs(PeImage pe, Dictionary<uint, string> targetRvas)
    {
        var results = new Dictionary<string, List<RipXrefHit>>(StringComparer.Ordinal);
        var textOff = pe.TextSection.PointerToRawData;
        var textLen = Math.Min(pe.TextSection.SizeOfRawData, pe.Data.Length - textOff);
        var textVa = (uint)pe.TextSection.VirtualAddress;
        var data = pe.Data;

        for (var i = 0; i + 7 <= textLen; i++)
        {
            var b0 = data[textOff + i];
            if ((b0 != 0x48 && b0 != 0x4C) || data[textOff + i + 1] != 0x8D)
                continue;

            var modrm = data[textOff + i + 2];
            if ((modrm & 0xC7) != 0x05) // mod == 00, rm == 101 (RIP-relative)
                continue;

            var disp = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(textOff + i + 3, 4));
            var instrRva = textVa + (uint)i;
            var targetRva = unchecked((uint)(instrRva + 7 + disp));

            if (targetRvas.TryGetValue(targetRva, out var label))
            {
                var funcBegin = FindEnclosingFunctionBegin(pe, instrRva);
                if (!results.TryGetValue(label, out var list))
                    results[label] = list = [];
                list.Add(new RipXrefHit(instrRva, targetRva, funcBegin));
            }
        }
        return results;
    }

    private static uint? FindEnclosingFunctionBegin(PeImage pe, uint rva)
    {
        var funcs = pe.RuntimeFunctions;
        var lo = 0;
        var hi = funcs.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            var f = funcs[mid];
            if (rva < f.BeginRva) hi = mid - 1;
            else if (rva >= f.EndRva) lo = mid + 1;
            else return f.BeginRva;
        }
        return null;
    }

    private static int ParseHexOrInt(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return int.Parse(s, CultureInfo.InvariantCulture);
    }
}
