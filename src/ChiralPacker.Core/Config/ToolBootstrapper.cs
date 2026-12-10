using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ChiralPacker.Core.Config;

/// <summary>
/// Downloads open-source runtime tools into ./tools/ so fresh machines need zero manual setup:
/// - vgmstream-cli.exe (vgmstream/vgmstream-releases)
/// - wwiser.pyz (bnnm/wwiser)
/// - Embeddable Windows x64 Python (python.org, no system Python or tkinter needed)
/// </summary>
public static class ToolBootstrapper
{
    private const string VgmstreamLatestApi = "https://api.github.com/repos/vgmstream/vgmstream-releases/releases/latest";
    private const string WwiserLatestApi = "https://api.github.com/repos/bnnm/wwiser/releases/latest";
    private const string PythonEmbedUrl = "https://www.python.org/ftp/python/3.12.9/python-3.12.9-embed-amd64.zip";

    public static async Task SetupAllAsync(string toolsRoot, bool force, Action<string>? log, CancellationToken ct)
    {
        Directory.CreateDirectory(toolsRoot);
        using var http = CreateHttpClient();

        await EnsureVgmstreamAsync(http, toolsRoot, force, log, ct);
        await EnsureWwiserAsync(http, toolsRoot, force, log, ct);
        await EnsureEmbeddablePythonAsync(http, toolsRoot, force, log, ct);

        log?.Invoke("Tool bootstrap complete. Note: optional EdgeAnim tools (edgeanimdecompiler64.exe / Edgetosmd_i.exe) can be placed in tools/edgeanim/ if .smd conversion is desired.");
    }

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ChiralPacker", "1.0"));
        return http;
    }

    private static async Task EnsureVgmstreamAsync(HttpClient http, string toolsRoot, bool force, Action<string>? log, CancellationToken ct)
    {
        var targetDir = Path.Combine(toolsRoot, "vgmstream");
        if (!force && Directory.Exists(targetDir) &&
            Directory.EnumerateFiles(targetDir, "vgmstream-cli.exe", SearchOption.AllDirectories).Any())
        {
            log?.Invoke($"[skip] vgmstream-cli.exe already present in {targetDir}");
            return;
        }

        log?.Invoke("[fetch] Resolving latest vgmstream-win64.zip from GitHub...");
        var assetUrl = await ResolveGitHubAssetUrlAsync(http, VgmstreamLatestApi,
            name => name.Contains("win64", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase), ct);

        var tempZip = Path.Combine(Path.GetTempPath(), $"chiralpacker_vgmstream_{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileAsync(http, assetUrl, tempZip, log, ct);
            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
            Directory.CreateDirectory(targetDir);
            ZipFile.ExtractToDirectory(tempZip, targetDir, overwriteFiles: true);
            log?.Invoke($"[ok] vgmstream extracted to {targetDir}");
        }
        finally
        {
            if (File.Exists(tempZip)) File.Delete(tempZip);
        }
    }

    private static async Task EnsureWwiserAsync(HttpClient http, string toolsRoot, bool force, Action<string>? log, CancellationToken ct)
    {
        var targetDir = Path.Combine(toolsRoot, "wwiser");
        var targetFile = Path.Combine(targetDir, "wwiser.pyz");
        if (!force && File.Exists(targetFile))
        {
            log?.Invoke($"[skip] wwiser.pyz already present at {targetFile}");
            return;
        }

        log?.Invoke("[fetch] Resolving latest wwiser.pyz from GitHub...");
        var assetUrl = await ResolveGitHubAssetUrlAsync(http, WwiserLatestApi,
            name => name.Equals("wwiser.pyz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pyz", StringComparison.OrdinalIgnoreCase), ct);

        Directory.CreateDirectory(targetDir);
        await DownloadFileAsync(http, assetUrl, targetFile, log, ct);
        log?.Invoke($"[ok] wwiser.pyz saved to {targetFile}");
    }

    private static async Task EnsureEmbeddablePythonAsync(HttpClient http, string toolsRoot, bool force, Action<string>? log, CancellationToken ct)
    {
        var targetDir = Path.Combine(toolsRoot, "python");
        var targetExe = Path.Combine(targetDir, "python.exe");
        if (!force && File.Exists(targetExe))
        {
            log?.Invoke($"[skip] Embeddable Python already present at {targetExe}");
            return;
        }

        log?.Invoke($"[fetch] Downloading embeddable Python from {PythonEmbedUrl}...");
        var tempZip = Path.Combine(Path.GetTempPath(), $"chiralpacker_py_{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileAsync(http, PythonEmbedUrl, tempZip, log, ct);
            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
            Directory.CreateDirectory(targetDir);
            ZipFile.ExtractToDirectory(tempZip, targetDir, overwriteFiles: true);
            log?.Invoke($"[ok] Embeddable Python extracted to {targetDir}");
        }
        finally
        {
            if (File.Exists(tempZip)) File.Delete(tempZip);
        }
    }

    private static async Task<string> ResolveGitHubAssetUrlAsync(HttpClient http, string apiUrl, Func<string, bool> namePredicate, CancellationToken ct)
    {
        using var resp = await http.GetAsync(apiUrl, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        if (doc.RootElement.TryGetProperty("assets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (namePredicate(name))
                    return asset.GetProperty("browser_download_url").GetString()
                           ?? throw new InvalidOperationException($"Missing download URL for {name}");
            }
        }
        throw new InvalidOperationException($"No matching release asset found at {apiUrl}");
    }

    private static async Task DownloadFileAsync(HttpClient http, string url, string destPath, Action<string>? log, CancellationToken ct)
    {
        log?.Invoke($"  downloading {url}");
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(destPath);
        await input.CopyToAsync(output, ct);
    }
}
