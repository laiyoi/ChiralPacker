using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ChiralPacker.Core.Config;

namespace ChiralPacker.Core.Formats.Wwise;

/// <summary>
/// Acquires wwiser-generated .txtp files for target Wwise Event IDs via:
/// 1) Fast cache mode (--wwiser-cache pointing to pre-generated txtp directory), OR
/// 2) Cold-start scoped on-demand mode: dumps ONLY the 1-3 hit .bnk files + Init bank to a temp dir,
///    runs wwiser_cli.py + wwiser.pyz with relative `-go "txtp"` (avoiding both tkinter &amp; path bugs).
/// </summary>
public static class WwiserService
{
    private static readonly Regex EventIdPattern = new(@"CAkEvent\[\d+\]\s+(\d+)", RegexOptions.Compiled);

    public sealed record TxtpLookupResult(
        Dictionary<uint, List<string>> TxtpFilesByEventId,
        string Mode,
        string? TempDirToCleanup);

    public static TxtpLookupResult AcquireTxtpForEvents(
        WwiseBankIndexer bankIndexer,
        IReadOnlySet<uint> targetEventIds,
        ResolvedTools tools,
        string? wwiserCacheDir = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        // Mode 1: Optional pre-built cache
        if (!string.IsNullOrWhiteSpace(wwiserCacheDir))
        {
            var txtpDir = Directory.Exists(Path.Combine(wwiserCacheDir, "txtp"))
                ? Path.Combine(wwiserCacheDir, "txtp")
                : wwiserCacheDir;

            if (Directory.Exists(txtpDir))
            {
                log?.Invoke($"Scanning pre-built wwiser cache: {txtpDir}");
                var hitBanks = bankIndexer.FindBanksForEvents(targetEventIds);
                var bankPrefixes = hitBanks
                    .Where(bid => bankIndexer.BankObjIdByBankId.ContainsKey(bid))
                    .Select(bid =>
                    {
                        var oid = bankIndexer.BankObjIdByBankId[bid];
                        return $"WwiseBankResource_{oid.GroupId}_{oid.ObjectIndex}-";
                    })
                    .ToList();

                var map = IndexTxtpDirForEvents(txtpDir, targetEventIds, bankPrefixes, ct);
                log?.Invoke($"  cache hit: {map.Count}/{targetEventIds.Count} events matched ({map.Values.Sum(l => l.Count)} .txtp files)");
                return new TxtpLookupResult(map, "external_cache", null);
            }
        }

        // Mode 2: Cold-start scoped on-demand wwiser run (only hit banks + Init bank)
        if (tools.PythonExe is null || tools.WwiserPyz is null)
        {
            log?.Invoke("[warn] python.exe or wwiser.pyz not available; skipping TXTP generation (run `chiralpacker setup-tools`).");
            return new TxtpLookupResult([], "unavailable_missing_wwiser", null);
        }

        var neededBankIds = bankIndexer.FindBanksForEvents(targetEventIds);
        if (neededBankIds.Count == 0)
            return new TxtpLookupResult([], "no_banks_matched", null);

        if (bankIndexer.InitBankId.HasValue)
            neededBankIds.Add(bankIndexer.InitBankId.Value);

        var tempWork = Path.Combine(Path.GetTempPath(), $"chiralpacker_wwiser_{Guid.NewGuid():N}");
        var tempTxtp = Path.Combine(tempWork, "txtp");
        Directory.CreateDirectory(tempWork);

        var dumpedNames = new List<string>();
        foreach (var bid in neededBankIds)
        {
            if (!bankIndexer.BankDataByBankId.TryGetValue(bid, out var bytes) ||
                !bankIndexer.BankObjIdByBankId.TryGetValue(bid, out var oid))
                continue;
            var bnkName = $"WwiseBankResource_{oid.GroupId}_{oid.ObjectIndex}.bnk";
            var bnkPath = Path.Combine(tempWork, bnkName);
            File.WriteAllBytes(bnkPath, bytes);
            dumpedNames.Add(bnkName);
        }

        // Copy optional wwnames.db3 next to banks if available (wwiser works fine even without it)
        if (tools.WwnamesDb is not null && File.Exists(tools.WwnamesDb))
        {
            try { File.Copy(tools.WwnamesDb, Path.Combine(tempWork, "wwnames.db3"), overwrite: true); } catch { }
        }

        log?.Invoke($"Running scoped wwiser on {dumpedNames.Count} bank(s) in {tempWork}...");
        var entryArgs = tools.WwiserCliScript is not null && File.Exists(tools.WwiserCliScript)
            ? $"\"{tools.WwiserCliScript}\" \"{tools.WwiserPyz}\""
            : $"\"{tools.WwiserPyz}\"";
        var bankArgs = string.Join(" ", dumpedNames.Select(n => $"\"{n}\""));

        // IRONCLAD RULE: WorkingDirectory = tempWork, -go MUST be relative ("txtp")!
        var psi = new ProcessStartInfo
        {
            FileName = tools.PythonExe,
            Arguments = $"{entryArgs} -g -go \"txtp\" {bankArgs}",
            WorkingDirectory = tempWork,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start python for wwiser.");
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) stderr.AppendLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        while (!proc.WaitForExit(250))
            ct.ThrowIfCancellationRequested();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
        {
            log?.Invoke($"[warn] wwiser exited with code {proc.ExitCode}: {stderr.ToString().Trim()}");
            return new TxtpLookupResult([], "wwiser_failed", tempWork);
        }

        var result = IndexTxtpDirForEvents(tempTxtp, targetEventIds, null, ct);
        if (result.Count == 0 && (stdout.Length > 0 || stderr.Length > 0))
            log?.Invoke($"  [wwiser diag] {stdout.ToString().Trim()} {stderr.ToString().Trim()}");
        log?.Invoke($"  scoped wwiser complete: {result.Count}/{targetEventIds.Count} events matched ({result.Values.Sum(l => l.Count)} .txtp files)");
        return new TxtpLookupResult(result, "scoped_on_demand", tempWork);
    }

    private static Dictionary<uint, List<string>> IndexTxtpDirForEvents(
        string txtpDir,
        IReadOnlySet<uint> targetEventIds,
        List<string>? bankFilePrefixes,
        CancellationToken ct)
    {
        var map = new Dictionary<uint, List<string>>();
        if (!Directory.Exists(txtpDir)) return map;

        foreach (var file in Directory.EnumerateFiles(txtpDir, "*.txtp"))
        {
            ct.ThrowIfCancellationRequested();
            if (bankFilePrefixes is { Count: > 0 })
            {
                var fname = Path.GetFileName(file);
                if (!bankFilePrefixes.Any(p => fname.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    continue;
            }

            string content;
            try { content = File.ReadAllText(file); }
            catch { continue; }

            var m = EventIdPattern.Match(content);
            if (!m.Success || !uint.TryParse(m.Groups[1].Value, out var eid)) continue;
            if (!targetEventIds.Contains(eid)) continue;

            if (!map.TryGetValue(eid, out var list))
                map[eid] = list = [];
            list.Add(file);
        }

        foreach (var list in map.Values)
            list.Sort(StringComparer.OrdinalIgnoreCase);
        return map;
    }
}
