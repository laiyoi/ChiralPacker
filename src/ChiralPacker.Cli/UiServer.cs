using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Exporters;
using ChiralPacker.Core.Formats.Wwise;
using OdradekSharp.Ds2;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace ChiralPacker.Cli;

internal static class UiServer
{
    private static readonly JsonSerializerOptions SnakeJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly object GameLock = new();
    private static readonly object TaskLock = new();

    private static DecimaGame? _cachedGame;
    private static string? _cachedGameDir;
    private static WwiseBankIndexer? _cachedBankIndexer;
    private static TexturePathIndex? _cachedTextureIndex;
    private static readonly object IndexLock = new();
    private static bool _indexBuilding;
    private static int _indexGroupsDone;
    private static int _indexGroupsTotal;
    private static int _indexSetsDone;
    private static int _indexPathsDone;
    private static string? _indexLastError;
    private static readonly Dictionary<int, IReadOnlyList<TypedObject>> _previewGroupCache = [];
    private static readonly LinkedList<int> _previewGroupLru = new();
    private const int PreviewGroupCacheLimit = 10;
    private static int _mountCount;
    private static CancellationTokenSource? _activeTaskCts;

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

        Console.WriteLine($"ChiralPacker Studio GUI running at {url}");
        Console.WriteLine($"HTML: {htmlPath}");
        Console.WriteLine("Persistent in-process DecimaGame cache enabled (zero redundant mounts).");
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
            CancelActiveTask();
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
            CancelActiveTask();
            lock (GameLock)
            {
                _cachedGame?.Dispose();
                _cachedGame = null;
                _cachedGameDir = null;
                _cachedBankIndexer = null;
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
                bool mounted;
                string? mountedDir;
                int mounts;
                bool banksCached;
                lock (GameLock)
                {
                    mounted = _cachedGame is not null;
                    mountedDir = _cachedGameDir;
                    mounts = _mountCount;
                    banksCached = _cachedBankIndexer is not null;
                }
                await WriteJsonAsync(res, new
                {
                    profiles,
                    default_game_dir = defaultGameDir,
                    default_sound_map = soundMap ?? "",
                    cwd = Environment.CurrentDirectory,
                    game_mounted = mounted,
                    mounted_game_dir = mountedDir ?? "",
                    mount_count = mounts,
                    banks_cached = banksCached
                });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/mount")
            {
                var doc = await ReadBodyJsonAsync(req);
                var gd = GetStr(doc, "gameDir") ?? defaultGameDir;
                if (string.IsNullOrWhiteSpace(gd))
                    throw new ArgumentException("请先填写游戏目录 (--game-dir)。");
                var sw = Stopwatch.StartNew();
                bool wasAlreadyMounted;
                string fullDir;
                int mounts;
                lock (GameLock)
                {
                    fullDir = Path.GetFullPath(gd);
                    wasAlreadyMounted = _cachedGame is not null && string.Equals(_cachedGameDir, fullDir, StringComparison.OrdinalIgnoreCase);
                    _ = GetOrOpenGame(gd);
                    mounts = _mountCount;
                }
                sw.Stop();
                await WriteJsonAsync(res, new
                {
                    ok = true,
                    mounted_game_dir = fullDir,
                    already_mounted = wasAlreadyMounted,
                    mount_count = mounts,
                    elapsed_ms = sw.ElapsedMilliseconds
                });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/doctor")
            {
                var gd = req.QueryString["gameDir"]?.Trim();
                if (string.IsNullOrWhiteSpace(gd)) gd = !string.IsNullOrWhiteSpace(_cachedGameDir) ? _cachedGameDir : defaultGameDir;
                var td = req.QueryString["toolsDir"]?.Trim();
                var report = EnvironmentDoctor.Diagnose(string.IsNullOrWhiteSpace(gd) ? null : gd, new ToolOverrides(ToolsDir: string.IsNullOrWhiteSpace(td) ? null : td));
                await WriteJsonAsync(res, report, SnakeJson);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/find")
            {
                var pattern = req.QueryString["pattern"]?.Trim() ?? "";
                var incoming = req.QueryString["incoming"]?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(pattern) && string.IsNullOrWhiteSpace(incoming))
                    throw new ArgumentException("请输入 RTTI 类型关键词，或填写 Incoming 链接来源类型关键词。");
                var gd = ResolveGameDir(req.QueryString["gameDir"], defaultGameDir);
                var exact = ParseBool(req.QueryString["exact"], false);
                var exactIncoming = ParseBool(req.QueryString["exactIncoming"], false);
                var parents = ParseBool(req.QueryString["parents"], false);
                var resolveOwners = !ParseBool(req.QueryString["noOwners"], false);
                var limit = ParseInt(req.QueryString["limit"], 60, 1, 500);

                var sw = Stopwatch.StartNew();
                object resultPayload;
                lock (GameLock)
                {
                    var game = GetOrOpenGame(gd);
                    TrimPreviewGroupCache();
                    var hits = EntityFinder.FindByTypePattern(game, pattern, exactType: exact, resolveOwners: resolveOwners, includeParentGroups: parents, limit: limit, out var matchedTypeCount,
                        incomingTypePattern: incoming, exactIncomingType: exactIncoming, sharedGroupCache: _previewGroupCache);
                    TrimPreviewGroupCache();
                    sw.Stop();
                    resultPayload = new
                    {
                        query = pattern,
                        incoming = incoming,
                        count = hits.Count,
                        matched_type_count = matchedTypeCount,
                        elapsed_ms = sw.ElapsedMilliseconds,
                        mount_count = _mountCount,
                        hits = hits.Select(h => new
                        {
                            object_id = h.ObjectId.ToString(),
                            type_name = h.TypeName,
                            owner_entities = h.OwnerEntities.Select(o => new
                            {
                                entity_id = o.EntityId.ToString(),
                                entity_type = o.EntityType,
                                field_path = o.FieldPath
                            }),
                            incoming_links = (h.IncomingLinks ?? []).Select(l => new
                            {
                                source_id = l.SourceId,
                                source_type = l.SourceType,
                                field_path = l.FieldPath
                            }).ToList()
                        }).ToList()
                    };
                }

                await WriteJsonAsync(res, resultPayload);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/find-audio")
            {
                var query = req.QueryString["query"]?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(query))
                    throw new ArgumentException("请输入音频名、文件名或 WEM ID。");
                var soundMapArg = req.QueryString["soundMap"]?.Trim();
                var mapPath = AudioNameFinder.ResolveSoundMapPath(string.IsNullOrWhiteSpace(soundMapArg) ? null : soundMapArg)
                    ?? throw new FileNotFoundException("未找到 sound_wem_mapping*.json，请在设置中指定路径。");

                var exact = ParseBool(req.QueryString["exact"], false);
                var includeParents = !ParseBool(req.QueryString["noParents"], false);
                var resolveOwners = !ParseBool(req.QueryString["noOwners"], false);
                var maxHops = ParseInt(req.QueryString["maxHops"], 8, 1, 15);
                var limit = ParseInt(req.QueryString["limit"], 40, 1, 200);
                var gd = req.QueryString["gameDir"]?.Trim();
                if (string.IsNullOrWhiteSpace(gd)) gd = !string.IsNullOrWhiteSpace(_cachedGameDir) ? _cachedGameDir : defaultGameDir;

                var sw = Stopwatch.StartNew();
                var rawHits = AudioNameFinder.QueryMapping(mapPath, query, exact, limit);
                object resultPayload;
                if (rawHits.Count == 0)
                {
                    sw.Stop();
                    resultPayload = new { query, sound_map = mapPath, count = 0, elapsed_ms = sw.ElapsedMilliseconds, mount_count = _mountCount, hits = Array.Empty<object>() };
                }
                else
                {
                    int mounts = _mountCount;
                    var resolved = (resolveOwners && !string.IsNullOrWhiteSpace(gd))
                        ? InvokeWithGame(gd, game =>
                        {
                            mounts = _mountCount;
                            return AudioNameFinder.ResolveWithOwners(game, rawHits, maxHops, includeParents, 64, log: null);
                        })
                        : AudioNameFinder.ResolveWithOwners(null, rawHits, maxHops, includeParents, 64, log: null);
                    sw.Stop();
                    resultPayload = new
                    {
                        query,
                        sound_map = mapPath,
                        count = resolved.Count,
                        elapsed_ms = sw.ElapsedMilliseconds,
                        mount_count = mounts,
                        hits = resolved.Select(h => new
                        {
                            resource_name = h.Entry.ResourceName,
                            match_reason = h.MatchReason,
                            graph_program = h.Entry.GraphProgram,
                            exposed_data = h.Entry.ExposedDataResource,
                            wwise_id = h.Entry.WwiseIdValue,
                            wwise_id_coord = h.Entry.WwiseIdCoord,
                            txtp_filename = h.Entry.TxtpFilename,
                            wem_ids = h.Entry.AudioSources.Select(s => s.WemId).Take(8).ToList(),
                            owner_entities = h.OwnerEntities.Select(o => new
                            {
                                entity_id = o.EntityId.ToString(),
                                entity_type = o.EntityType,
                                hops = o.Hops,
                                chain = o.Chain
                            }).ToList()
                        }).ToList()
                    };
                }

                await WriteJsonAsync(res, resultPayload);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/list-parts")
            {
                var rootsRaw = req.QueryString["roots"]?.Trim() ?? "";
                var filterKw = req.QueryString["filter"]?.Trim();
                var gd = ResolveGameDir(req.QueryString["gameDir"], defaultGameDir);
                var rootList = rootsRaw.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (rootList.Length == 0)
                    throw new ArgumentException("请输入目标实体/模型坐标（如 31126:64）。");

                var sw = Stopwatch.StartNew();
                object resultPayload;
                lock (GameLock)
                {
                    var game = GetOrOpenGame(gd);
                    var oids = Program.ResolveRoots(game, rootList, null, null);
                    var parts = ModelPartFinder.ListParts(game, oids, string.IsNullOrWhiteSpace(filterKw) ? null : filterKw, null);
                    sw.Stop();
                    resultPayload = new
                    {
                        roots = rootList,
                        filter = filterKw ?? "",
                        count = parts.Count,
                        elapsed_ms = sw.ElapsedMilliseconds,
                        mount_count = _mountCount,
                        parts = parts.Select(p => new
                        {
                            part_id = p.PartId,
                            primary_names = p.PrimaryNames,
                            is_hide_by_default = p.IsHideByDefault,
                            texture_paths = p.TexturePaths.Take(4).ToList()
                        }).ToList()
                    };
                }

                await WriteJsonAsync(res, resultPayload);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/find-part")
            {
                var keyword = req.QueryString["keyword"]?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(keyword))
                    throw new ArgumentException("请输入美术贴图路径关键词（如 grss、hood、boot、zipline）。");
                var gd = ResolveGameDir(req.QueryString["gameDir"], defaultGameDir);
                var groupStr = req.QueryString["group"]?.Trim();
                int? scopeGroup = int.TryParse(groupStr, out var gVal) ? gVal : null;
                var limit = ParseInt(req.QueryString["limit"], 50, 1, 200);
                var includeParents = !ParseBool(req.QueryString["noParents"], false);
                var maxHops = ParseInt(req.QueryString["maxHops"], 5, 1, 10);

                var sw = Stopwatch.StartNew();
                object resultPayload;
                lock (GameLock)
                {
                    var game = GetOrOpenGame(gd);
                    TrimPreviewGroupCache();
                    var texIdx = _cachedTextureIndex ??= TexturePathIndex.TryLoad(gd);
                    var hits = ModelPartFinder.FindPartsByTexturePath(
                        game, keyword, scopeGroup, includeParents, limit, maxHops, null,
                        textureIndex: texIdx, sharedGroupCache: _previewGroupCache);
                    TrimPreviewGroupCache();
                    sw.Stop();
                    resultPayload = new
                    {
                        keyword,
                        count = hits.Count,
                        elapsed_ms = sw.ElapsedMilliseconds,
                        mount_count = _mountCount,
                        used_texture_index = texIdx is not null,
                        hits = hits.Select(h => new
                        {
                            texture_set_id = h.TextureSetId,
                            matched_paths = h.MatchedPaths.Take(4).ToList(),
                            model_part_ids = h.ModelPartIds,
                            owner_entity_ids = h.OwnerEntityIds.Take(8).ToList()
                        }).ToList()
                    };
                }

                await WriteJsonAsync(res, resultPayload);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/index/status")
            {
                var gd = req.QueryString["gameDir"]?.Trim();
                if (string.IsNullOrWhiteSpace(gd)) gd = !string.IsNullOrWhiteSpace(_cachedGameDir) ? _cachedGameDir : defaultGameDir;
                TexturePathIndex? idx = null;
                if (!string.IsNullOrWhiteSpace(gd))
                {
                    lock (GameLock)
                    {
                        if (_cachedTextureIndex is not null &&
                            string.Equals(_cachedTextureIndex.Fingerprint, TexturePathIndex.ComputeGameFingerprint(gd), StringComparison.OrdinalIgnoreCase))
                        {
                            idx = _cachedTextureIndex;
                        }
                        else
                        {
                            idx = TexturePathIndex.TryLoad(gd);
                            if (idx is not null && string.Equals(_cachedGameDir, Path.GetFullPath(gd), StringComparison.OrdinalIgnoreCase))
                                _cachedTextureIndex = idx;
                        }
                    }
                }

                object payload;
                lock (IndexLock)
                {
                    payload = new
                    {
                        ready = idx is not null,
                        building = _indexBuilding,
                        groups_done = _indexGroupsDone,
                        groups_total = _indexGroupsTotal,
                        texture_sets = idx?.TextureSetCount ?? _indexSetsDone,
                        texture_paths = idx?.TexturePathCount ?? _indexPathsDone,
                        built_utc = idx?.BuiltUtc.ToString("O"),
                        file_path = idx?.FilePath ?? (string.IsNullOrWhiteSpace(gd) ? null : TexturePathIndex.GetIndexFilePath(gd)),
                        last_error = _indexLastError
                    };
                }
                await WriteJsonAsync(res, payload);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/index/build")
            {
                var body = await ReadBodyJsonAsync(req);
                var gd = ResolveGameDir(GetStr(body, "gameDir"), defaultGameDir);
                var force = GetBool(body, "force", false);

                bool alreadyBuilding;
                lock (IndexLock)
                {
                    alreadyBuilding = _indexBuilding;
                    if (!alreadyBuilding)
                    {
                        _indexBuilding = true;
                        _indexGroupsDone = 0;
                        _indexGroupsTotal = 0;
                        _indexSetsDone = 0;
                        _indexPathsDone = 0;
                        _indexLastError = null;
                    }
                }

                if (!alreadyBuilding)
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            TexturePathIndex built;
                            lock (GameLock)
                            {
                                var game = GetOrOpenGame(gd);
                                if (!force)
                                {
                                    var existing = TexturePathIndex.TryLoad(gd);
                                    if (existing is not null)
                                    {
                                        _cachedTextureIndex = existing;
                                        lock (IndexLock)
                                        {
                                            _indexSetsDone = existing.TextureSetCount;
                                            _indexPathsDone = existing.TexturePathCount;
                                            _indexBuilding = false;
                                        }
                                        return;
                                    }
                                }

                                built = TexturePathIndex.BuildAndSave(game, gd, onProgress: p =>
                                {
                                    lock (IndexLock)
                                    {
                                        _indexGroupsDone = p.GroupsProcessed;
                                        _indexGroupsTotal = p.TotalGroups;
                                        _indexSetsDone = p.TextureSetsIndexed;
                                        _indexPathsDone = p.TexturePathsIndexed;
                                    }
                                });
                                _cachedTextureIndex = built;
                            }
                            lock (IndexLock)
                            {
                                _indexSetsDone = built.TextureSetCount;
                                _indexPathsDone = built.TexturePathCount;
                                _indexBuilding = false;
                            }
                        }
                        catch (Exception ex)
                        {
                            lock (IndexLock)
                            {
                                _indexLastError = ex.Message;
                                _indexBuilding = false;
                            }
                        }
                    });
                }

                await WriteJsonAsync(res, new { started = !alreadyBuilding, building = true });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/find-owner")
            {
                var idStr = req.QueryString["id"]?.Trim() ?? "";
                if (!TryParseObjectId(idStr, out var oid))
                    throw new ArgumentException($"无效的对象坐标 '{idStr}'，应为 Group:Index（例如 499:117313）。");
                var gd = ResolveGameDir(req.QueryString["gameDir"], defaultGameDir);
                var includeParents = !ParseBool(req.QueryString["noParents"], false);
                var maxHops = ParseInt(req.QueryString["maxHops"], 6, 1, 12);

                OwnerEntityRankResult rank;
                int mounts;
                lock (GameLock)
                {
                    var game = GetOrOpenGame(gd);
                    TrimPreviewGroupCache();
                    rank = OwnerEntityRanker.FindBestOwnerEntities(game, oid, includeParents, maxHops, sharedGroupCache: _previewGroupCache);
                    TrimPreviewGroupCache();
                    mounts = _mountCount;
                }

                await WriteJsonAsync(res, new
                {
                    target_id = rank.TargetId,
                    target_type = rank.TargetType,
                    groups_scanned = rank.GroupsScanned,
                    elapsed_ms = rank.ElapsedMs,
                    mount_count = mounts,
                    candidates = rank.Candidates
                }, SnakeJson);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/profile/resolve")
            {
                var name = req.QueryString["name"]?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("缺少 profile 名称。");
                var gd = ResolveGameDir(req.QueryString["gameDir"], defaultGameDir);
                var profile = EntityProfile.Load(name);
                List<ObjectId> roots;
                lock (GameLock)
                {
                    var game = GetOrOpenGame(gd);
                    roots = Program.ResolveRoots(game, [], profile, null);
                }
                await WriteJsonAsync(res, new
                {
                    name = profile.Name,
                    description = profile.Description,
                    roots = roots.Select(r => r.ToString()).ToList(),
                    seed_types = profile.SeedTypes ?? []
                });
                return;
            }

            if (req.HttpMethod == "GET" && path is "/api/preview/entity" or "/api/preview/mesh")
            {
                var idStr = req.QueryString["id"]?.Trim() ?? "";
                var gd = ResolveGameDir(req.QueryString["gameDir"], defaultGameDir);
                if (!TryParseObjectId(idStr, out var oid))
                    throw new ArgumentException($"无效的对象坐标 '{idStr}'，应为 Group:Index（例如 499:478）。");

                byte[] payload;
                lock (GameLock)
                {
                    var game = GetOrOpenGame(gd);
                    TrimPreviewGroupCache();
                    if (path == "/api/preview/entity")
                    {
                        var info = EntityPreviewService.InspectEntity(game, oid, _previewGroupCache);
                        payload = JsonSerializer.SerializeToUtf8Bytes(info, SnakeJson);
                    }
                    else
                    {
                        var maxMeshes = ParseInt(req.QueryString["maxMeshes"], 96, 1, 256);
                        var mesh = EntityPreviewService.Extract3DPreview(game, oid, maxMeshes, _previewGroupCache);
                        payload = JsonSerializer.SerializeToUtf8Bytes(mesh, SnakeJson);
                    }
                    TrimPreviewGroupCache();
                }

                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = payload.Length;
                await res.OutputStream.WriteAsync(payload);
                res.Close();
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/stop")
            {
                CancelActiveTask();
                await WriteJsonAsync(res, new { ok = true });
                return;
            }

            if (req.HttpMethod == "POST" && path is "/api/pack" or "/api/crawl" or "/api/dump" or "/api/setup-tools")
            {
                var doc = await ReadBodyJsonAsync(req);
                res.ContentType = "text/event-stream; charset=utf-8";
                res.Headers.Add("Cache-Control", "no-cache");
                res.SendChunked = true;

                await RunInProcessStreamAsync(path, doc, defaultGameDir, res);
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

    private static async Task RunInProcessStreamAsync(string path, JsonElement body, string defaultGameDir, HttpListenerResponse res)
    {
        var cts = BeginActiveTask();
        var ct = cts.Token;
        var writeLock = new SemaphoreSlim(1, 1);

        void SendSync(object obj)
        {
            var line = "data: " + JsonSerializer.Serialize(obj) + "\n\n";
            var bytes = Encoding.UTF8.GetBytes(line);
            writeLock.Wait();
            try
            {
                res.OutputStream.Write(bytes, 0, bytes.Length);
                res.OutputStream.Flush();
            }
            catch { }
            finally
            {
                writeLock.Release();
            }
        }

        void Log(string msg) => SendSync(new { type = "stdout", text = msg });
        void LogErr(string msg) => SendSync(new { type = "stderr", text = msg });

        try
        {
            if (path == "/api/setup-tools")
            {
                var toolsDir = GetStr(body, "toolsDir");
                var force = GetBool(body, "force", false);
                var root = ToolLocator.ResolveToolsRoot(string.IsNullOrWhiteSpace(toolsDir) ? null : toolsDir);
                Log($"Bootstrapping open-source tools into: {root}");
                await ToolBootstrapper.SetupAllAsync(root, force, Log, ct);
                SendSync(new { type = "exit", code = 0 });
                return;
            }

            var gd = ResolveGameDir(GetStr(body, "gameDir"), defaultGameDir);
            var toolsDirOpt = GetStr(body, "toolsDir");
            var tools = ToolLocator.Resolve(new ToolOverrides(ToolsDir: string.IsNullOrWhiteSpace(toolsDirOpt) ? null : toolsDirOpt));

            await Task.Run(() =>
            {
                lock (GameLock)
                {
                    var wasMounted = _cachedGame is not null && string.Equals(_cachedGameDir, Path.GetFullPath(gd), StringComparison.OrdinalIgnoreCase);
                    var game = GetOrOpenGame(gd);
                    Log(wasMounted
                        ? $"[复用已挂载游戏实例] {Path.GetFullPath(gd)} (累计挂载次数: {_mountCount})"
                        : $"[首次挂载游戏] {Path.GetFullPath(gd)} (后续操作将直接复用，无需重新挂载)");

                    if (path == "/api/pack")
                    {
                        var profileName = GetStr(body, "profile");
                        EntityProfile? profile = !string.IsNullOrWhiteSpace(profileName) ? EntityProfile.Load(profileName) : null;
                        var roots = GetStrList(body, "roots");
                        var noAudio = GetBool(body, "noAudio", false);

                        WwiseBankIndexer? bankIndexer = null;
                        if (!noAudio)
                        {
                            if (_cachedBankIndexer is null)
                            {
                                _cachedBankIndexer = WwiseBankIndexer.LoadAllBanks(game, Log, ct);
                            }
                            else
                            {
                                Log("[复用已缓存 WwiseBank 索引] 跳过重复扫描 74 个音频库");
                            }
                            bankIndexer = _cachedBankIndexer;
                        }

                        var req = new Program.PackInProcessRequest(
                            Roots: roots,
                            Profile: profile,
                            OutDir: GetStr(body, "outDir"),
                            BundleName: GetStr(body, "bundleName"),
                            SharedDir: GetStr(body, "sharedDir"),
                            NoShared: GetBool(body, "noShared", false),
                            WwiserCacheDir: GetStr(body, "wwiserCache"),
                            AudioVariants: GetStr(body, "audioVariants") ?? "default",
                            RandomSamples: GetInt(body, "randomSamples", 3),
                            AllLods: GetBool(body, "allLods", false),
                            NoPng: GetBool(body, "noPng", false),
                            NoAudio: noAudio,
                            NoAnimations: GetBool(body, "noAnimations", false),
                            NoExeAnalysis: GetBool(body, "noExeAnalysis", false),
                            KeepRawEdge: GetBool(body, "keepRawEdge", false),
                            ExportHaptics: GetBool(body, "exportHaptics", false),
                            ExportAudioLayers: GetBool(body, "exportAudioLayers", false),
                            ExcludeCommonPaint: GetBool(body, "excludeCommonPaint", false),
                            FlipNormalY: GetBool(body, "flipNormalY", false));

                        Program.ExecutePackInProcess(game, gd, tools, req, Log, bankIndexer, ct);
                    }
                    else if (path == "/api/crawl")
                    {
                        var profileName = GetStr(body, "profile");
                        EntityProfile? profile = !string.IsNullOrWhiteSpace(profileName) ? EntityProfile.Load(profileName) : null;
                        var roots = Program.ResolveRoots(game, GetStrList(body, "roots"), profile, Log);
                        if (roots.Count == 0)
                            throw new ArgumentException("请指定至少一个 Root 坐标或 Profile。");

                        var opts = new CrawlOptions
                        {
                            MaxDepth = GetInt(body, "maxDepth", 16),
                            MaxProbeDepth = GetInt(body, "maxProbeDepth", 3),
                            IncludeEdgesInReport = GetBool(body, "edges", false)
                        };
                        Log($"Crawling {roots.Count} root(s): {string.Join(", ", roots)}");
                        var result = EntityCrawler.Crawl(game, roots, opts, Log, ct);
                        Log($"Crawl completed in {result.Stats.ElapsedSeconds:F3}s: {result.Stats.TotalNodes} nodes across {result.Stats.DistinctGroupsTouched} groups");
                        foreach (var (cat, count) in result.Stats.CountsByCategory)
                            Log($"  {cat,-16} : {count}");

                        var outFile = GetStr(body, "outFile");
                        if (!string.IsNullOrWhiteSpace(outFile))
                        {
                            PackerJson.WriteFile(outFile, result);
                            Log($"Saved -> {Path.GetFullPath(outFile)}");
                        }
                        SendSync(new
                        {
                            type = "crawl_result",
                            data = new
                            {
                                total_nodes = result.Stats.TotalNodes,
                                groups = result.Stats.DistinctGroupsTouched,
                                elapsed = result.Stats.ElapsedSeconds,
                                categories = result.Stats.CountsByCategory
                            }
                        });
                    }
                    else if (path == "/api/dump")
                    {
                        var ids = GetStrList(body, "ids").Select(Program.ParseObjectId).Distinct().ToList();
                        var uuids = GetStrList(body, "uuids");
                        var outDir = Path.GetFullPath(GetStr(body, "outDir") ?? "out/dump");
                        Directory.CreateDirectory(outDir);

                        var dumped = 0;
                        foreach (var grp in ids.GroupBy(x => x.GroupId).OrderBy(g => g.Key))
                        {
                            ct.ThrowIfCancellationRequested();
                            var wanted = grp.Select(x => x.ObjectIndex).ToHashSet();
                            var objects = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
                            var valid = game.ValidObjectCount(grp.Key);
                            foreach (var oid in grp)
                            {
                                if (oid.ObjectIndex >= valid || oid.ObjectIndex >= objects.Count)
                                {
                                    Log($"  [skip] {oid} out of range ({valid})");
                                    continue;
                                }
                                var obj = objects[oid.ObjectIndex];
                                var file = Path.Combine(outDir, $"{obj.Type.Name}_{oid.GroupId}_{oid.ObjectIndex}.json");
                                File.WriteAllText(file, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                                Log($"  [ok] {oid} ({obj.Type.Name}) -> {Path.GetFileName(file)}");
                                dumped++;
                            }
                        }

                        if (uuids.Count > 0)
                        {
                            var targetGuids = uuids.Select(Guid.Parse).ToHashSet();
                            var matches = new List<Dictionary<string, object?>>();
                            Log($"Scanning JointID objects for {targetGuids.Count} UUID(s)...");
                            var jointIdRefs = game.FindObjects("JointID", includeDerived: true).ToList();
                            foreach (var grp in jointIdRefs.GroupBy(x => x.Id.GroupId).OrderBy(g => g.Key))
                            {
                                ct.ThrowIfCancellationRequested();
                                var wanted = grp.Select(x => x.Id.ObjectIndex).ToHashSet();
                                var objects = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
                                var valid = game.ValidObjectCount(grp.Key);
                                foreach (var (oid, _) in grp)
                                {
                                    if (oid.ObjectIndex >= valid || oid.ObjectIndex >= objects.Count) continue;
                                    var obj = objects[oid.ObjectIndex];
                                    if (Program.TryExtractObjectUuid(obj, out var g) && targetGuids.Contains(g))
                                    {
                                        var file = Path.Combine(outDir, $"{obj.Type.Name}_{oid.GroupId}_{oid.ObjectIndex}.json");
                                        File.WriteAllText(file, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                                        matches.Add(new Dictionary<string, object?>
                                        {
                                            ["uuid"] = g.ToString(),
                                            ["matched_object_id"] = oid.ToString(),
                                            ["matched_type"] = obj.Type.Name,
                                            ["name"] = obj.Get<string>("Name") ?? obj.Get<string>("JointName"),
                                            ["raw_json"] = Path.GetFileName(file)
                                        });
                                        Log($"  [UUID HIT] {g} -> {oid} ({obj.Type.Name})");
                                    }
                                }
                            }
                            PackerJson.WriteFile(Path.Combine(outDir, "uuid_resolution.json"), new { requested_uuids = uuids, matches });
                            Log($"UUID scan complete: {matches.Count} hit(s) -> uuid_resolution.json");
                        }

                        Log($"Dumped {dumped}/{ids.Count} raw object(s) -> {outDir}");
                    }
                }
            }, ct);

            SendSync(new { type = "exit", code = 0 });
        }
        catch (OperationCanceledException)
        {
            LogErr("[任务已取消]");
            SendSync(new { type = "exit", code = -2 });
        }
        catch (Exception ex)
        {
            LogErr("[ERROR] " + ex.Message);
            SendSync(new { type = "exit", code = 1 });
        }
        finally
        {
            EndActiveTask(cts);
        }
    }

    private static T InvokeWithGame<T>(string gameDir, Func<DecimaGame, T> action)
    {
        lock (GameLock)
        {
            var game = GetOrOpenGame(gameDir);
            return action(game);
        }
    }

    private static DecimaGame GetOrOpenGame(string gameDir)
    {
        var full = Path.GetFullPath(gameDir);
        if (_cachedGame is not null && string.Equals(_cachedGameDir, full, StringComparison.OrdinalIgnoreCase))
            return _cachedGame;

        _cachedGame?.Dispose();
        _cachedBankIndexer = null;
        _cachedTextureIndex = null;
        _previewGroupCache.Clear();
        _previewGroupLru.Clear();
        var tools = ToolLocator.Resolve();
        _cachedGame = DecimaGame.Open(full, tools.TypesJson, tools.ExtensionsJson);
        _cachedGameDir = full;
        _mountCount++;
        // Pre-warm L1 RTTI inverted index in memory and load L2 persistent TextureSet index if present.
        _ = RttiTypeIndex.GetOrBuild(_cachedGame);
        _cachedTextureIndex = TexturePathIndex.TryLoad(full);
        return _cachedGame;
    }

    private static void TrimPreviewGroupCache()
    {
        foreach (var gid in _previewGroupCache.Keys)
        {
            if (!_previewGroupLru.Contains(gid))
                _previewGroupLru.AddLast(gid);
        }
        while (_previewGroupCache.Count > PreviewGroupCacheLimit && _previewGroupLru.First is { } oldest)
        {
            _previewGroupLru.RemoveFirst();
            _previewGroupCache.Remove(oldest.Value);
        }
    }

    private static string ResolveGameDir(string? requested, string defaultGameDir)
    {
        var gd = !string.IsNullOrWhiteSpace(requested)
            ? requested.Trim()
            : (!string.IsNullOrWhiteSpace(_cachedGameDir) ? _cachedGameDir : defaultGameDir);
        if (string.IsNullOrWhiteSpace(gd))
            throw new ArgumentException("请先在右上角设置中填写游戏目录 (--game-dir)。");
        return gd;
    }

    private static CancellationTokenSource BeginActiveTask()
    {
        lock (TaskLock)
        {
            _activeTaskCts?.Cancel();
            _activeTaskCts?.Dispose();
            _activeTaskCts = new CancellationTokenSource();
            return _activeTaskCts;
        }
    }

    private static void CancelActiveTask()
    {
        lock (TaskLock)
        {
            try { _activeTaskCts?.Cancel(); } catch { }
        }
    }

    private static void EndActiveTask(CancellationTokenSource cts)
    {
        lock (TaskLock)
        {
            if (ReferenceEquals(_activeTaskCts, cts))
            {
                _activeTaskCts.Dispose();
                _activeTaskCts = null;
            }
        }
    }

    private static async Task<JsonElement> ReadBodyJsonAsync(HttpListenerRequest req)
    {
        using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
        var body = await sr.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(body))
            return JsonDocument.Parse("{}").RootElement.Clone();
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, object payload, JsonSerializerOptions? opts = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, opts);
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static string? GetStr(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool GetBool(JsonElement el, string prop, bool def)
        => el.TryGetProperty(prop, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : def;

    private static int GetInt(JsonElement el, string prop, int def)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : def;

    private static List<string> GetStrList(JsonElement el, string prop)
    {
        var list = new List<string>();
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray())
            {
                var s = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
        }
        return list;
    }

    private static bool ParseBool(string? v, bool def)
        => v is null ? def : (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1");

    private static int ParseInt(string? v, int def, int min, int max)
        => int.TryParse(v, out var n) ? Math.Clamp(n, min, max) : def;

    private static bool TryParseObjectId(string text, out ObjectId id)
    {
        id = default;
        var parts = text.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var g) || !int.TryParse(parts[1], out var idx))
            return false;
        id = new ObjectId(g, idx);
        return true;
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
