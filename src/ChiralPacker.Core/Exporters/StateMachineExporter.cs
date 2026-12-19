using System.Buffers.Binary;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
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
    string? OutputPath,
    int FullgameGraphExportsResolved = 0);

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
        Action<string>? log = null,
        IReadOnlyList<string>? entityTypeNames = null,
        IReadOnlyList<GraphEntryPointRef>? graphEntryPoints = null)
    {
        var hasProfile = profile?.StateMachineProfiles is { Count: > 0 };
        var hasComponents = componentTypeNames is { Count: > 0 };
        var hasEntities = entityTypeNames is { Count: > 0 };
        var hasLabels = animationEventLabels is { Count: > 0 };
        var hasGraphs = graphEntryPoints is { Count: > 0 };

        if (!hasProfile && !hasComponents && !hasEntities && !hasLabels && !hasGraphs)
            return new StateMachineExportResult("skipped_nothing_to_analyze", 0, 0, 0, 0, null);

        var exePath = Path.Combine(gameDir, "DS2.exe");
        if (!File.Exists(exePath))
            return new StateMachineExportResult("skipped_missing_ds2_exe", 0, 0, 0, 0, null);

        log?.Invoke("Loading DS2.exe for generic RTTI discovery, event-label Xrefs & profile state analysis...");
        var pe = new PeImage(exePath);
        var exeFingerprint = BuildPeFingerprint(exePath, pe);

        // 1. Generic C++ runtime entity & component RTTI auto-discovery (strip trailing "Resource")
        var discoveredClasses = new List<Dictionary<string, object?>>();
        var vfuncOwnerMap = new Dictionary<uint, string>();
        var rttiResourceTypes = new HashSet<string>(StringComparer.Ordinal);
        if (entityTypeNames is not null)
        {
            foreach (var et in entityTypeNames)
                if (et.EndsWith("EntityResource", StringComparison.Ordinal))
                    rttiResourceTypes.Add(et);
        }
        if (componentTypeNames is not null)
        {
            foreach (var ctName in componentTypeNames)
                if (ctName.EndsWith("ComponentResource", StringComparison.Ordinal))
                    rttiResourceTypes.Add(ctName);
        }

        foreach (var resType in rttiResourceTypes.OrderBy(x => x, StringComparer.Ordinal))
        {
            var runtimeName = resType[..^"Resource".Length];
            var kind = resType.EndsWith("EntityResource", StringComparison.Ordinal) ? "entity" : "component";
            var matches = MsvcRttiScanner.FindClasses(pe, runtimeName + "@@", maxVfuncs: 80);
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
                    ["kind"] = kind,
                    ["resource_type"] = resType,
                    ["cpp_class"] = cls.DecoratedName,
                    ["vtable_count"] = cls.Vtables.Count,
                    ["primary_vtable_rva"] = primaryVt is not null ? $"0x{primaryVt.VtableRva:X}" : null,
                    ["primary_vfunc_count"] = primaryVt?.Functions.Count ?? 0,
                    ["primary_vfunc_rvas"] = primaryVt?.Functions.Select(vf => $"0x{vf:X}").ToList() ?? []
                });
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
            schema_version = 3,
            evidence = "code_inference",
            exe_name = Path.GetFileName(exePath),
            binary_fingerprint = exeFingerprint,
            profile_name = profile?.Name,
            discovered_cpp_components = discoveredClasses,
            animation_event_label_xrefs = eventXrefs,
            profile_state_machines = profileReports
        });

        // 4. Resolve GraphProgramResource EntryPoints against LocalCacheWinGame\fullgame.dll CacheLibraryExports table
        var fullgameResolved = 0;
        if (graphEntryPoints is { Count: > 0 })
        {
            var fullgamePath = Path.Combine(gameDir, "LocalCacheWinGame", "fullgame.dll");
            if (File.Exists(fullgamePath))
            {
                fullgameResolved = ExportFullgameGraphMappings(fullgamePath, graphEntryPoints, stateDir, log);
            }
        }

        var rel = Path.GetRelativePath(outputRoot, outAbs).Replace('\\', '/');
        log?.Invoke($"Native exe evidence -> {rel} ({discoveredClasses.Count} C++ classes, {totalXrefs} event-label xrefs, {totalStates} profile states, {fullgameResolved} fullgame.dll graph exports)");
        return new StateMachineExportResult("exported", profileReports.Count, totalStates, discoveredClasses.Count, totalXrefs, rel, fullgameResolved);
    }

    private static Dictionary<string, object?> BuildPeFingerprint(string filePath, PeImage pe)
    {
        var fi = new FileInfo(filePath);
        uint timestamp = 0;
        try
        {
            using var ms = new MemoryStream(pe.Data, writable: false);
            using var reader = new PEReader(ms);
            timestamp = unchecked((uint)reader.PEHeaders.CoffHeader.TimeDateStamp);
        }
        catch { }

        var sha256 = Convert.ToHexString(SHA256.HashData(pe.Data)).ToLowerInvariant();
        return new Dictionary<string, object?>
        {
            ["file_name"] = fi.Name,
            ["file_size_bytes"] = fi.Length,
            ["pe_timestamp_hex"] = $"0x{timestamp:X8}",
            ["pe_timestamp_utc"] = timestamp > 0 ? DateTimeOffset.FromUnixTimeSeconds(timestamp).UtcDateTime.ToString("O") : null,
            ["image_base"] = $"0x{pe.ImageBase:X}",
            ["sha256"] = sha256
        };
    }

    /// <summary>
    /// Matches GraphProgramResource EntryPoint ASCII strings against fullgame.dll's .data
    /// CacheLibraryExports registry ({ uint64 murmur3_h1, uint64 murmur3_h2, uint64 func_va }, seed=42).
    /// Patch-resilient: zero hardcoded RVAs.
    /// </summary>
    private static int ExportFullgameGraphMappings(
        string fullgamePath,
        IReadOnlyList<GraphEntryPointRef> entryPoints,
        string stateDir,
        Action<string>? log)
    {
        var fgPe = new PeImage(fullgamePath);
        var fgFp = BuildPeFingerprint(fullgamePath, fgPe);

        var targetsByH1 = new Dictionary<ulong, List<(ulong H2, GraphEntryPointRef Ref)>>();
        foreach (var ep in entryPoints)
        {
            var (h1, h2) = MurmurHash3X64_128(Encoding.ASCII.GetBytes(ep.EntryPoint), seed: 42);
            if (!targetsByH1.TryGetValue(h1, out var list))
                targetsByH1[h1] = list = [];
            list.Add((h2, ep));
        }

        var resolved = new List<Dictionary<string, object?>>();
        var matchedKeys = new HashSet<string>(StringComparer.Ordinal);
        var data = fgPe.Data;

        foreach (var sec in fgPe.Sections)
        {
            if (sec.Name is not (".data" or ".rdata")) continue;
            var start = sec.PointerToRawData;
            var len = Math.Min(sec.SizeOfRawData, data.Length - start);
            for (var off = 0; off + 24 <= len; off += 8)
            {
                var h1 = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(start + off, 8));
                if (!targetsByH1.TryGetValue(h1, out var candidates)) continue;

                var h2 = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(start + off + 8, 8));
                var funcVa = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(start + off + 16, 8));
                if (!fgPe.IsTextVa(funcVa)) continue;

                var funcRva = funcVa - fgPe.ImageBase;
                fgPe.TryRvaToOffset((uint)funcRva, out var fileOff);
                uint? funcEnd = null;
                foreach (var rf in fgPe.RuntimeFunctions)
                {
                    if (rf.BeginRva == (uint)funcRva) { funcEnd = rf.EndRva; break; }
                }

                foreach (var (expectedH2, epRef) in candidates)
                {
                    if (h2 != expectedH2) continue;
                    var key = $"{epRef.ObjectId}|{epRef.EntryPoint}|{funcVa:X}";
                    if (!matchedKeys.Add(key)) continue;

                    resolved.Add(new Dictionary<string, object?>
                    {
                        ["object_id"] = epRef.ObjectId,
                        ["type_name"] = epRef.TypeName,
                        ["entry_point"] = epRef.EntryPoint,
                        ["murmur3_h1"] = $"0x{h1:X16}",
                        ["murmur3_h2"] = $"0x{h2:X16}",
                        ["func_va"] = $"0x{funcVa:X}",
                        ["func_rva"] = $"0x{funcRva:X}",
                        ["func_file_offset"] = fileOff >= 0 ? $"0x{fileOff:X}" : null,
                        ["pdata_end_rva"] = funcEnd.HasValue ? $"0x{funcEnd.Value:X}" : null
                    });
                }
            }
        }

        PackerJson.WriteFile(Path.Combine(stateDir, "fullgame_graph_exports.json"), new
        {
            schema_version = 1,
            evidence = "direct_hash_registry_match",
            hash_algorithm = "MurmurHash3_x64_128(ascii_without_null, seed=42)",
            binary_fingerprint = fgFp,
            queried_entry_points = entryPoints.Count,
            resolved_count = resolved.Count,
            exports = resolved.OrderBy(r => r["entry_point"]?.ToString(), StringComparer.Ordinal).ToList()
        });

        log?.Invoke($"  fullgame.dll graph exports resolved: {resolved.Count}/{entryPoints.Count} EntryPoint(s)");
        return resolved.Count;
    }

    private static (ulong H1, ulong H2) MurmurHash3X64_128(ReadOnlySpan<byte> data, ulong seed)
    {
        const ulong c1 = 0x87c37b91114253d5UL;
        const ulong c2 = 0x4cf5ad432745937fUL;

        var h1 = seed;
        var h2 = seed;
        var len = data.Length;
        var nblocks = len / 16;

        for (var i = 0; i < nblocks; i++)
        {
            var k1 = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i * 16, 8));
            var k2 = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i * 16 + 8, 8));

            k1 *= c1; k1 = System.Numerics.BitOperations.RotateLeft(k1, 31); k1 *= c2; h1 ^= k1;
            h1 = System.Numerics.BitOperations.RotateLeft(h1, 27); h1 += h2; h1 = h1 * 5 + 0x52dce729;

            k2 *= c2; k2 = System.Numerics.BitOperations.RotateLeft(k2, 33); k2 *= c1; h2 ^= k2;
            h2 = System.Numerics.BitOperations.RotateLeft(h2, 31); h2 += h1; h2 = h2 * 5 + 0x38495ab5;
        }

        ulong tk1 = 0, tk2 = 0;
        var tail = nblocks * 16;
        switch (len & 15)
        {
            case 15: tk2 ^= (ulong)data[tail + 14] << 48; goto case 14;
            case 14: tk2 ^= (ulong)data[tail + 13] << 40; goto case 13;
            case 13: tk2 ^= (ulong)data[tail + 12] << 32; goto case 12;
            case 12: tk2 ^= (ulong)data[tail + 11] << 24; goto case 11;
            case 11: tk2 ^= (ulong)data[tail + 10] << 16; goto case 10;
            case 10: tk2 ^= (ulong)data[tail + 9] << 8; goto case 9;
            case 9:
                tk2 ^= data[tail + 8];
                tk2 *= c2; tk2 = System.Numerics.BitOperations.RotateLeft(tk2, 33); tk2 *= c1; h2 ^= tk2;
                goto case 8;
            case 8: tk1 ^= (ulong)data[tail + 7] << 56; goto case 7;
            case 7: tk1 ^= (ulong)data[tail + 6] << 48; goto case 6;
            case 6: tk1 ^= (ulong)data[tail + 5] << 40; goto case 5;
            case 5: tk1 ^= (ulong)data[tail + 4] << 32; goto case 4;
            case 4: tk1 ^= (ulong)data[tail + 3] << 24; goto case 3;
            case 3: tk1 ^= (ulong)data[tail + 2] << 16; goto case 2;
            case 2: tk1 ^= (ulong)data[tail + 1] << 8; goto case 1;
            case 1:
                tk1 ^= data[tail];
                tk1 *= c1; tk1 = System.Numerics.BitOperations.RotateLeft(tk1, 31); tk1 *= c2; h1 ^= tk1;
                break;
        }

        h1 ^= (ulong)len;
        h2 ^= (ulong)len;
        h1 += h2;
        h2 += h1;
        h1 = Fmix64(h1);
        h2 = Fmix64(h2);
        h1 += h2;
        h2 += h1;
        return (h1, h2);
    }

    private static ulong Fmix64(ulong k)
    {
        k ^= k >> 33;
        k *= 0xff51afd7ed558ccdUL;
        k ^= k >> 33;
        k *= 0xc4ceb9fe1a85ec53UL;
        k ^= k >> 33;
        return k;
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
