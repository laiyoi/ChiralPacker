using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ChiralPacker.Core.Crawling;

namespace ChiralPacker.Cli;

internal static class UiServer
{
    private static readonly object ProcessLock = new();
    private static Process? _activeProcess;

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
