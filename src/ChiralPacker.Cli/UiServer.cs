using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Exporters;
using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Cli;

internal static class UiServer
{
    private static readonly JsonSerializerOptions SnakeJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly object ProcessLock = new();
    private static readonly object GameLock = new();
    private static Process? _activeProcess;
    private static DecimaGame? _cachedGame;
    private static string? _cachedGameDir;

    public static async Task<int> RunAsync(string[] args)
    {
        var port = 5290;
        var openBrowser = true;
        var defaultGameDir = Environment.GetEnvironmentVariable("CHIRALPACKER_GAME_DIR") ?? "";

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
                    port = p;
                    i++;
                    break;
                case "--game-dir" when i + 1 < args.Length:
                    defaultGameDir = args[++i];
                    break;
                case "--no-open":
                    openBrowser = false;
                    break;
            }
        }

        var htmlPath = LocateHtmlPath();
        if (htmlPath is null)
        {
            Console.Error.WriteLine("[ERROR] Could not locate ui/index.html.");
            return 1;
        }

        var url = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();

        Console.WriteLine($"ChiralPacker GUI running at {url}");
        Console.WriteLine($"HTML: {htmlPath}");
        Console.WriteLine("Press Ctrl+C to stop.");

        if (openBrowser)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
                // Ignore headless/browser launch failure
            }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            StopActiveProcess();
            listener.Stop();
        };

        try
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch (HttpListenerException) when (cts.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => HandleRequestAsync(ctx, htmlPath, defaultGameDir));
            }
        }
        finally
        {
            StopActiveProcess();
            lock (GameLock)
            {
                _cachedGame?.Dispose();
                _cachedGame = null;
                _cachedGameDir = null;
            }
        }

        return 0;
    }

    private static async Task HandleRequestAsync(HttpListenerContext ctx, string htmlPath, string defaultGameDir)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            var path = req.Url?.AbsolutePath ?? "/";

            if (req.HttpMethod == "GET" && (path == "/" || path == "/index.html"))
            {
                var bytes = await File.ReadAllBytesAsync(htmlPath);
                res.ContentType = "text/html; charset=utf-8";
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes);
                res.Close();
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/info")
            {
                var profiles = DiscoverProfiles();
                var soundMap = AudioNameFinder.ResolveSoundMapPath();
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    profiles,
                    default_game_dir = defaultGameDir,
                    default_sound_map = soundMap ?? "",
                    cwd = Environment.CurrentDirectory,
                    exe_path = Environment.ProcessPath
                });
                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = payload.Length;
                await res.OutputStream.WriteAsync(payload);
                res.Close();
                return;
            }

            if (req.HttpMethod == "GET" && path is "/api/preview/entity" or "/api/preview/mesh")
            {
                var idStr = req.QueryString["id"]?.Trim() ?? "";
                var gd = req.QueryString["gameDir"]?.Trim();
                if (string.IsNullOrWhiteSpace(gd)) gd = defaultGameDir;
                if (string.IsNullOrWhiteSpace(gd))
                    throw new ArgumentException("请先在顶部填写游戏目录 (--game-dir)。");
                if (!TryParseObjectId(idStr, out var oid))
                    throw new ArgumentException($"无效的对象坐标 '{idStr}'，应为 Group:Index（例如 499:478）。");

                byte[] payload;
                lock (GameLock)
                {
                    var game = GetOrOpenGame(gd);
                    if (path == "/api/preview/entity")
                    {
                        var info = EntityPreviewService.InspectEntity(game, oid);
                        payload = JsonSerializer.SerializeToUtf8Bytes(info, SnakeJson);
                    }
                    else
                    {
                        var maxMeshes = int.TryParse(req.QueryString["maxMeshes"], out var mm) ? Math.Clamp(mm, 1, 256) : 96;
                        var mesh = EntityPreviewService.Extract3DPreview(game, oid, maxMeshes);
                        payload = JsonSerializer.SerializeToUtf8Bytes(mesh, SnakeJson);
                    }
                }

                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = payload.Length;
                await res.OutputStream.WriteAsync(payload);
                res.Close();
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/stop")
            {
                StopActiveProcess();
                var payload = Encoding.UTF8.GetBytes("{\"ok\":true}");
                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = payload.Length;
                await res.OutputStream.WriteAsync(payload);
                res.Close();
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/run")
            {
                using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
                var body = await sr.ReadToEndAsync();
                using var doc = JsonDocument.Parse(body);
                var cmdArgs = new List<string>();
                if (doc.RootElement.TryGetProperty("args", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var s = el.GetString();
                        if (!string.IsNullOrEmpty(s)) cmdArgs.Add(s);
                    }
                }

                res.ContentType = "text/event-stream; charset=utf-8";
                res.Headers.Add("Cache-Control", "no-cache");
                res.SendChunked = true;

                await RunChildStreamAsync(cmdArgs, res);
                res.Close();
                return;
            }

            res.StatusCode = 404;
            res.Close();
        }
        catch (Exception ex)
        {
            try
            {
                res.StatusCode = 500;
                var err = Encoding.UTF8.GetBytes(ex.Message);
                await res.OutputStream.WriteAsync(err);
                res.Close();
            }
            catch { }
        }
    }

    private static async Task RunChildStreamAsync(List<string> cmdArgs, HttpListenerResponse res)
    {
        StopActiveProcess();

        var procPath = Environment.ProcessPath;
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WorkingDirectory = Environment.CurrentDirectory
        };

        if (!string.IsNullOrEmpty(procPath) && Path.GetFileNameWithoutExtension(procPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = procPath;
            psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        }
        else if (!string.IsNullOrEmpty(procPath))
        {
            psi.FileName = procPath;
        }
        else
        {
            psi.FileName = "dotnet";
            psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        }

        foreach (var a in cmdArgs)
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        lock (ProcessLock) _activeProcess = proc;

        var writeLock = new SemaphoreSlim(1, 1);
        async Task SendEventAsync(object obj)
        {
            var line = "data: " + JsonSerializer.Serialize(obj) + "\n\n";
            var bytes = Encoding.UTF8.GetBytes(line);
            await writeLock.WaitAsync();
            try
            {
                await res.OutputStream.WriteAsync(bytes);
                await res.OutputStream.FlushAsync();
            }
            catch { }
            finally
            {
                writeLock.Release();
            }
        }

        try
        {
            proc.Start();
            var tOut = Task.Run(async () =>
            {
                while (await proc.StandardOutput.ReadLineAsync() is { } line)
                    await SendEventAsync(new { type = "stdout", text = line });
            });
            var tErr = Task.Run(async () =>
            {
                while (await proc.StandardError.ReadLineAsync() is { } line)
                    await SendEventAsync(new { type = "stderr", text = line });
            });

            await Task.WhenAll(tOut, tErr);
            await proc.WaitForExitAsync();
            await SendEventAsync(new { type = "exit", code = proc.ExitCode });
        }
        catch (Exception ex)
        {
            await SendEventAsync(new { type = "stderr", text = "[UiServer] " + ex.Message });
            await SendEventAsync(new { type = "exit", code = -1 });
        }
        finally
        {
            lock (ProcessLock)
            {
                if (ReferenceEquals(_activeProcess, proc))
                    _activeProcess = null;
            }
        }
    }

    private static DecimaGame GetOrOpenGame(string gameDir)
    {
        var full = Path.GetFullPath(gameDir);
        if (_cachedGame is not null && string.Equals(_cachedGameDir, full, StringComparison.OrdinalIgnoreCase))
            return _cachedGame;

        _cachedGame?.Dispose();
        var tools = ToolLocator.Resolve();
        _cachedGame = DecimaGame.Open(full, tools.TypesJson, tools.ExtensionsJson);
        _cachedGameDir = full;
        return _cachedGame;
    }

    private static bool TryParseObjectId(string text, out ObjectId id)
    {
        id = default;
        var parts = text.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var g) || !int.TryParse(parts[1], out var idx))
            return false;
        id = new ObjectId(g, idx);
        return true;
    }

    private static void StopActiveProcess()
    {
        lock (ProcessLock)
        {
            if (_activeProcess is { HasExited: false } p)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
            }
            _activeProcess = null;
        }
    }

    private static string? LocateHtmlPath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.CurrentDirectory, "ui", "index.html"),
            Path.Combine(AppContext.BaseDirectory, "ui", "index.html"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "ui", "index.html"))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static List<string> DiscoverProfiles()
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new[]
        {
            Path.Combine(Environment.CurrentDirectory, "profiles"),
            Path.Combine(AppContext.BaseDirectory, "profiles")
        };
        foreach (var d in dirs)
        {
            if (!Directory.Exists(d)) continue;
            foreach (var f in Directory.EnumerateFiles(d, "*.json"))
                results.Add(Path.GetFileNameWithoutExtension(f));
        }
        return results.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
