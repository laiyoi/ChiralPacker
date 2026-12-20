using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Formats.Dds;
using ChiralPacker.Core.Streaming;
using OdradekSharp.Ds2;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Exporters;

public sealed record ExportedTextureRecord(
    string ObjectId,
    string Name,
    string PixelFormat,
    string TextureType,
    string ColorSpace,
    int Width,
    int Height,
    int NumMips,
    int StreamedMips,
    bool IsNormalMap,
    string? NormalZMode,
    string? DdsPath,
    string? PngPath,
    string Status,
    string? Error);

public sealed record UnpackedChannelTexture(
    string TextureSetId,
    string SourceTextureId,
    string SemanticType,
    string ArtistPath,
    string ColorSpace,
    int Width,
    int Height,
    string PngPath,
    string? PackedDdsPath,
    Dictionary<string, string> ChannelPacking,
    byte[]? ConstantRgba);

public sealed record MaterialTextureSlot(
    string SlotName,
    string TextureObjectId,
    string? SemanticType,
    string? DdsPath,
    string? PngPath,
    string PixelFormat,
    string ColorSpace,
    bool IsNormalMap);

public sealed record ExportedMaterialRecord(
    string ShadingGroupId,
    string? MaterialResourceId,
    string Name,
    string? ShaderType,
    string? RawJsonPath,
    Dictionary<string, string> PbrSlots,
    Dictionary<string, byte[]> ConstantSlots,
    List<MaterialTextureSlot> TextureSlots,
    Dictionary<string, object?> Parameters);

public sealed class TextureExportOptions
{
    public bool ExportPng { get; init; } = true;
    public bool FlipNormalY { get; init; } = false;
    public string? SharedDir { get; init; }
    public bool ExcludeCommonPaint { get; init; } = false;
}

public sealed record TextureMaterialExportResult(
    Dictionary<string, ExportedTextureRecord> TexturesById,
    Dictionary<string, ExportedMaterialRecord> MaterialsByShadingGroupId,
    int DdsExported,
    int PngExported,
    int UnpackedChannelPngs,
    int SharedReusedCount,
    int ExcludedCommonPaintCount,
    int FailedTextures,
    int DeduplicatedDds = 0,
    int DeduplicatedPngs = 0);

/// <summary>
/// Exports lossless full-resolution packed DDS textures (textures/packed_dds/),
/// unpacks TextureSet channels via PackingInfo into artist-named flat PNGs (textures/),
/// reconstructs tangent-space Normal Z from XY, detects 1x1/4x4 constant maps,
/// and writes standardized materials.json with direct `pbr_slots`.
/// </summary>
public static class TextureMaterialExporter
{
    public static TextureMaterialExportResult Export(
        DecimaGame game,
        CrawlResult crawl,
        string outputRoot,
        TextureExportOptions? options = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        options ??= new TextureExportOptions();
        var exportPng = options.ExportPng;
        var flipNormalY = options.FlipNormalY;
        var sharedRoot = !string.IsNullOrWhiteSpace(options.SharedDir) ? Path.GetFullPath(options.SharedDir) : null;
        var sharedTexDir = sharedRoot is not null ? Path.Combine(sharedRoot, "textures") : null;
        var sharedDdsDir = sharedTexDir is not null ? Path.Combine(sharedTexDir, "packed_dds") : null;
        if (sharedTexDir is not null) Directory.CreateDirectory(sharedTexDir);
        if (sharedDdsDir is not null) Directory.CreateDirectory(sharedDdsDir);

        var texturesDir = Path.Combine(outputRoot, "textures");
        var packedDdsDir = Path.Combine(texturesDir, "packed_dds");
        var shaderAuxDir = Path.Combine(texturesDir, "shader_aux");
        var fxTexturesDir = Path.Combine(outputRoot, "fx", "textures");
        var fxPackedDdsDir = Path.Combine(fxTexturesDir, "packed_dds");
        var materialsDir = Path.Combine(outputRoot, "materials");
        var rawMatJsonDir = Path.Combine(materialsDir, "raw_json");
        Directory.CreateDirectory(texturesDir);
        Directory.CreateDirectory(packedDdsDir);
        Directory.CreateDirectory(rawMatJsonDir);

        var texTypeNames = BuildEnumLookup(game, "ETextureSetType");
        var texChannelNames = BuildEnumLookup(game, "ETextureSetChannel");

        // 1. Pre-load all relevant Material & Texture objects batched by GroupId
        var neededIds = crawl.Nodes
            .Where(n => n.Category is "Texture" or "Material")
            .Select(n => new ObjectId(n.GroupId, n.ObjectIndex))
            .Distinct()
            .ToList();

        var loaded = BatchReadObjects(game, neededIds, ct);

        // Classify TextureSets: owned textures, common-shared (cm_*), and common-paint (cm_paint_*)
        var texturesOwnedBySet = new HashSet<ObjectId>();
        var commonSharedSets = new HashSet<ObjectId>();
        var commonPaintSets = new HashSet<ObjectId>();
        var commonSharedTextures = new HashSet<ObjectId>();
        var excludedPaintTextures = new HashSet<ObjectId>();

        foreach (var (tsId, obj) in loaded.Where(kv => kv.Value.Type.Name == "TextureSet"))
        {
            var descs = obj.GetList("TextureDesc").OfType<TypedObject>().ToList();
            var isPaint = IsCommonPaintTextureSet(descs);
            var isCommon = isPaint || IsCommonSharedTextureSet(descs);
            if (isPaint) commonPaintSets.Add(tsId);
            if (isCommon) commonSharedSets.Add(tsId);

            foreach (var entry in obj.GetList("Entries").OfType<TypedObject>())
            {
                if (entry["Texture"] is ObjectRef tr)
                {
                    texturesOwnedBySet.Add(tr.Id);
                    if (isCommon) commonSharedTextures.Add(tr.Id);
                    if (isPaint && options.ExcludeCommonPaint) excludedPaintTextures.Add(tr.Id);
                }
            }
        }

        // 2. Resolve & export all lossless packed DDS files (kept in textures/packed_dds/ or _shared/textures/packed_dds/)
        var resolvedCache = new Dictionary<ObjectId, ResolvedTexture>();
        var decodedRgbaCache = new Dictionary<ObjectId, (int Width, int Height, byte[] Rgba)>();
        var texturesById = new Dictionary<string, ExportedTextureRecord>();
        var usedPngNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Content-hash dedup maps scoped by target directory (key: "<dir>|<sha256>" -> absolute path)
        var ddsPathByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pngPathByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var ddsCount = 0;
        var pngCount = 0;
        var unpackedCount = 0;
        var sharedReused = 0;
        var dedupDdsCount = 0;
        var dedupPngCount = 0;
        var excludedPaintCount = 0;
        var failCount = 0;

        foreach (var node in crawl.Nodes.Where(n => n.TypeName == "Texture"))
        {
            ct.ThrowIfCancellationRequested();
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            var idStr = oid.ToString();
            if (texturesById.ContainsKey(idStr)) continue;

            if (options.ExcludeCommonPaint &&
                (excludedPaintTextures.Contains(oid) ||
                 node.RefChain.Contains("DynamicMeshPaint", StringComparison.OrdinalIgnoreCase)))
            {
                excludedPaintCount++;
                texturesById[idStr] = new ExportedTextureRecord(
                    idStr, node.DisplayName ?? idStr, "", "", "", 0, 0, 0, 0, false, null, null, null, "excluded_common_paint", null);
                continue;
            }

            if (!loaded.TryGetValue(oid, out var texObj))
            {
                failCount++;
                texturesById[idStr] = new ExportedTextureRecord(
                    idStr, node.DisplayName ?? idStr, "", "", "", 0, 0, 0, 0, false, null, null, null, "failed", "Object not loaded");
                continue;
            }

            try
            {
                var isStandalone = !texturesOwnedBySet.Contains(oid);
                var isFxStandalone = isStandalone && FxExporter.IsFxRefChain(node.RefChain);
                var useShared = sharedDdsDir is not null && !isFxStandalone && commonSharedTextures.Contains(oid);

                var ddsBase = SanitizeName($"{(isFxStandalone ? "fx" : "tex")}_{oid.GroupId}_{oid.ObjectIndex}");
                var targetDdsDir = useShared ? sharedDdsDir! : (isFxStandalone ? fxPackedDdsDir : packedDdsDir);
                Directory.CreateDirectory(targetDdsDir);
                var ddsAbs = Path.Combine(targetDdsDir, ddsBase + ".dds");

                var resolved = StreamingPayloadResolver.ResolveTexture(game, oid, texObj, id =>
                    loaded.TryGetValue(id, out var cached) ? cached : game.ReadObject(id, readSubgroups: false));

                if (resolved is null)
                {
                    failCount++;
                    texturesById[idStr] = new ExportedTextureRecord(
                        idStr, node.DisplayName ?? idStr, "", "", "", 0, 0, 0, 0, false, null, null, null, "skipped", "Unsupported pixel format or texture type");
                    continue;
                }

                resolvedCache[oid] = resolved;
                var isNormal = resolved.PixelFormat is "BC5U" or "BC5S" ||
                               resolved.Name.Contains("normal", StringComparison.OrdinalIgnoreCase) ||
                               resolved.Name.Contains("_nrm", StringComparison.OrdinalIgnoreCase);

                var ddsHashKey = $"{targetDdsDir}|{ComputeResolvedTextureHash(resolved)}";
                bool ddsOk;
                bool ddsDeduplicated = false;
                if (ddsPathByHash.TryGetValue(ddsHashKey, out var existingDdsAbs))
                {
                    ddsAbs = existingDdsAbs;
                    ddsOk = true;
                    ddsDeduplicated = true;
                    dedupDdsCount++;
                }
                else if (useShared && File.Exists(ddsAbs) && new FileInfo(ddsAbs).Length > 128)
                {
                    ddsOk = true;
                    sharedReused++;
                    ddsPathByHash[ddsHashKey] = ddsAbs;
                }
                else
                {
                    ddsOk = DdsWriter.Write(resolved, ddsAbs);
                    if (ddsOk)
                    {
                        ddsCount++;
                        ddsPathByHash[ddsHashKey] = ddsAbs;
                    }
                }
                string? ddsRel = ddsOk ? Path.GetRelativePath(outputRoot, ddsAbs).Replace('\\', '/') : null;

                // Standalone textures are archived separately:
                // - Particle/VFX textures -> fx/textures/fx_<g>_<i>.png
                // - Mesh shader auxiliary textures -> textures/shader_aux/shader_<g>_<i>.png
                string? pngRel = null;
                if (exportPng && isStandalone && resolved.TextureType is "2D" or "_2D")
                {
                    var decoded = PngTextureWriter.DecodeTopMipToRgba(resolved);
                    if (decoded is not null)
                    {
                        var (w, h, rgba) = decoded.Value;
                        if (isNormal || resolved.PixelFormat is "BC5U" or "BC5S")
                            PngTextureWriter.ReconstructNormalZInPlace(rgba, flipNormalY);

                        var targetPngDir = isFxStandalone ? fxTexturesDir : shaderAuxDir;
                        Directory.CreateDirectory(targetPngDir);
                        var pngHashKey = $"{targetPngDir}|{ComputeRgbaHash(w, h, rgba)}";
                        string pngAbs;
                        if (pngPathByHash.TryGetValue(pngHashKey, out var existingPngAbs))
                        {
                            pngAbs = existingPngAbs;
                            dedupPngCount++;
                        }
                        else
                        {
                            var prefix = isFxStandalone ? "fx" : "shader";
                            var pngName = MakeUniqueName(SanitizeName($"{prefix}_{oid.GroupId}_{oid.ObjectIndex}"), usedPngNames);
                            pngAbs = Path.Combine(targetPngDir, pngName + ".png");
                            PngTextureWriter.WritePngRgba32(pngAbs, w, h, rgba);
                            pngPathByHash[pngHashKey] = pngAbs;
                            pngCount++;
                        }
                        pngRel = Path.GetRelativePath(outputRoot, pngAbs).Replace('\\', '/');
                    }
                }

                texturesById[idStr] = new ExportedTextureRecord(
                    ObjectId: idStr,
                    Name: resolved.Name,
                    PixelFormat: resolved.PixelFormat,
                    TextureType: resolved.TextureType,
                    ColorSpace: resolved.ColorSpace,
                    Width: resolved.Width,
                    Height: resolved.Height,
                    NumMips: resolved.NumMips,
                    StreamedMips: resolved.StreamedMips,
                    IsNormalMap: isNormal,
                    NormalZMode: isNormal ? (flipNormalY ? "reconstruct_flip_y" : "reconstruct") : null,
                    DdsPath: ddsRel,
                    PngPath: pngRel,
                    Status: ddsDeduplicated ? "deduplicated" : (useShared && ddsOk ? "shared_reused" : (ddsOk ? "exported" : "failed")),
                    Error: ddsOk ? null : "DDS write returned false");
            }
            catch (Exception ex)
            {
                failCount++;
                texturesById[idStr] = new ExportedTextureRecord(
                    idStr, node.DisplayName ?? idStr, "", "", "", 0, 0, 0, 0, false, null, null, null, "failed", ex.Message);
            }
        }

        // 3. Unpack every TextureSet by PackingInfo into flat artist-named PNGs (with --shared-dir reuse & --exclude-common-paint)
        var unpackedBySetId = new Dictionary<ObjectId, List<UnpackedChannelTexture>>();
        var allUnpacked = new List<UnpackedChannelTexture>();

        if (exportPng)
        {
            foreach (var tsNode in crawl.Nodes.Where(n => n.TypeName == "TextureSet"))
            {
                ct.ThrowIfCancellationRequested();
                var tsId = new ObjectId(tsNode.GroupId, tsNode.ObjectIndex);
                if (options.ExcludeCommonPaint && commonPaintSets.Contains(tsId))
                {
                    excludedPaintCount++;
                    continue;
                }
                if (!loaded.TryGetValue(tsId, out var tsObj)) continue;

                var descs = tsObj.GetList("TextureDesc").OfType<TypedObject>().ToList();
                var entries = tsObj.GetList("Entries").OfType<TypedObject>().ToList();
                var useShared = sharedTexDir is not null && commonSharedSets.Contains(tsId);
                var targetPngDir = useShared ? sharedTexDir! : texturesDir;

                var sharedPrefix = DeriveSharedPrefix(descs) ?? $"ts_{tsId.GroupId}_{tsId.ObjectIndex}";
                var setList = new List<UnpackedChannelTexture>();

                foreach (var desc in descs)
                {
                    var semType = StreamingPayloadResolver.EnumName(desc["TextureType"]);
                    if (string.IsNullOrEmpty(semType) || semType == "Invalid") continue;

                    var artistPath = desc.Get<string>("Path") ?? "";
                    var gamma = desc["GammaSpace"] is bool gs && gs;
                    var colorSpace = gamma ? "sRGB" : "Linear";

                    TypedObject? matchEntry = null;
                    PackingChannelSlot?[]? matchSlots = null;
                    foreach (var entry in entries)
                    {
                        var packingInt = Convert.ToInt32(entry["PackingInfo"] ?? 0);
                        var slots = DecodePackingInfo(packingInt, texTypeNames, texChannelNames);
                        if (slots.Any(s => s is not null && s.TypeName.Equals(semType, StringComparison.Ordinal)))
                        {
                            matchEntry = entry;
                            matchSlots = slots;
                            break;
                        }
                    }

                    if (matchEntry is null || matchSlots is null || matchEntry["Texture"] is not ObjectRef texRef)
                        continue;
                    if (!resolvedCache.TryGetValue(texRef.Id, out var resolved))
                        continue;

                    var rawName = ExtractArtistBaseName(artistPath) ?? $"{sharedPrefix}_{semType}";
                    var cleanName = SanitizeName(rawName);
                    var sharedPngAbs = Path.Combine(targetPngDir, cleanName + ".png");

                    byte[]? constRgba = null;
                    Dictionary<string, string> packingDesc;
                    string pngAbs;

                    if (useShared && File.Exists(sharedPngAbs) && new FileInfo(sharedPngAbs).Length > 64)
                    {
                        // 0ms cache hit in _shared! Skip BC7 decode & PNG write completely.
                        pngAbs = sharedPngAbs;
                        sharedReused++;
                        packingDesc = DescribePacking(matchSlots);
                    }
                    else
                    {
                        if (!decodedRgbaCache.TryGetValue(texRef.Id, out var decoded))
                        {
                            var d = PngTextureWriter.DecodeTopMipToRgba(resolved);
                            if (d is null) continue;
                            decoded = d.Value;
                            decodedRgbaCache[texRef.Id] = decoded;
                        }

                        var unpackedRgba = UnpackSemanticChannels(decoded.Rgba, decoded.Width, decoded.Height, matchSlots, semType, flipNormalY, out packingDesc);
                        constRgba = TryDetectConstantRgba(unpackedRgba);

                        var pngHashKey = $"{targetPngDir}|{ComputeRgbaHash(decoded.Width, decoded.Height, unpackedRgba)}";
                        if (pngPathByHash.TryGetValue(pngHashKey, out var existingPngAbs))
                        {
                            // Pixel-identical image already written in this target directory; reuse path without creating _2.png.
                            pngAbs = existingPngAbs;
                            dedupPngCount++;
                        }
                        else
                        {
                            pngAbs = useShared
                                ? sharedPngAbs
                                : Path.Combine(targetPngDir, MakeUniqueName(cleanName, usedPngNames) + ".png");
                            PngTextureWriter.WritePngRgba32(pngAbs, decoded.Width, decoded.Height, unpackedRgba);
                            pngPathByHash[pngHashKey] = pngAbs;
                            pngCount++;
                            unpackedCount++;
                        }
                    }

                    var pngRel = Path.GetRelativePath(outputRoot, pngAbs).Replace('\\', '/');
                    texturesById.TryGetValue(texRef.Id.ToString(), out var packedRec);

                    var rec = new UnpackedChannelTexture(
                        TextureSetId: tsId.ToString(),
                        SourceTextureId: texRef.Id.ToString(),
                        SemanticType: semType,
                        ArtistPath: artistPath,
                        ColorSpace: colorSpace,
                        Width: resolved.Width,
                        Height: resolved.Height,
                        PngPath: pngRel,
                        PackedDdsPath: packedRec?.DdsPath,
                        ChannelPacking: packingDesc,
                        ConstantRgba: constRgba);

                    setList.Add(rec);
                    allUnpacked.Add(rec);
                }

                unpackedBySetId[tsId] = setList;
            }
        }

        // 4. Export raw JSONs for ShadingGroup / KJPRTMatResource / TextureSet and build materials.json
        var materialsBySg = new Dictionary<string, ExportedMaterialRecord>();
        foreach (var node in crawl.Nodes.Where(n => n.TypeName is "ShadingGroup" or "KJPRTMatResource" or "TextureSet"))
        {
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!loaded.TryGetValue(oid, out var obj)) continue;
            var jsonFile = Path.Combine(rawMatJsonDir, $"{node.TypeName}_{oid.GroupId}_{oid.ObjectIndex}.json");
            if (!File.Exists(jsonFile))
                File.WriteAllText(jsonFile, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
        }

        foreach (var sgNode in crawl.Nodes.Where(n => n.TypeName == "ShadingGroup"))
        {
            var sgId = new ObjectId(sgNode.GroupId, sgNode.ObjectIndex);
            if (!loaded.TryGetValue(sgId, out var sgObj)) continue;

            var sgIdStr = sgId.ToString();
            var slots = new List<MaterialTextureSlot>();
            var pbrSlots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var constSlots = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var parameters = new Dictionary<string, object?>();
            string? matResId = null;
            string? shaderType = null;
            string? rawJsonRel = Path.GetRelativePath(
                outputRoot,
                Path.Combine(rawMatJsonDir, $"ShadingGroup_{sgId.GroupId}_{sgId.ObjectIndex}.json")).Replace('\\', '/');

            var matRefs = new List<(string Path, ObjectId Target)>();
            CollectRefs(sgObj, "", matRefs);

            var seenTexInMat = new HashSet<string>();
            foreach (var (path, targetId) in matRefs)
            {
                if (!loaded.TryGetValue(targetId, out var targetObj)) continue;
                var tn = targetObj.Type.Name;

                if (tn.Contains("KJPRTMat", StringComparison.OrdinalIgnoreCase) || tn.Contains("RenderEffect", StringComparison.OrdinalIgnoreCase))
                {
                    matResId ??= targetId.ToString();
                    shaderType ??= tn;
                    ExtractScalarParams(targetObj, parameters);

                    var innerRefs = new List<(string Path, ObjectId Target)>();
                    CollectRefs(targetObj, "", innerRefs);
                    foreach (var (ip, itid) in innerRefs)
                        AddTextureOrSetSlots(itid, ip, loaded, texturesById, unpackedBySetId, slots, pbrSlots, constSlots, seenTexInMat);
                }
                else
                {
                    AddTextureOrSetSlots(targetId, path, loaded, texturesById, unpackedBySetId, slots, pbrSlots, constSlots, seenTexInMat);
                }
            }

            var matName = sgObj.Get<string>("Name") ?? $"Material_{sgId.GroupId}_{sgId.ObjectIndex}";
            // Fallback / upgrade: if Color is missing or only a tiny <=16px constant dummy texture,
            // promote the highest-resolution standalone sRGB TextureBinding.
            var curColorPath = pbrSlots.GetValueOrDefault("Color");
            var curColorDim = 0;
            if (!string.IsNullOrEmpty(curColorPath))
            {
                var curSlot = slots.FirstOrDefault(s => string.Equals(s.PngPath, curColorPath, StringComparison.OrdinalIgnoreCase));
                if (curSlot is not null && texturesById.TryGetValue(curSlot.TextureObjectId, out var curTex))
                    curColorDim = Math.Max(curTex.Width, curTex.Height);
            }
            var needBetterColor = string.IsNullOrEmpty(curColorPath) || constSlots.ContainsKey("Color") || (curColorDim > 0 && curColorDim <= 16);
            if (needBetterColor)
            {
                var bestSrgb = slots
                    .Where(s =>
                        !string.IsNullOrEmpty(s.PngPath) &&
                        !s.IsNormalMap &&
                        s.ColorSpace.Equals("sRGB", StringComparison.OrdinalIgnoreCase) &&
                        !s.PngPath.Contains("placeholder", StringComparison.OrdinalIgnoreCase) &&
                        !Path.GetFileName(s.PngPath).StartsWith("cm_", StringComparison.OrdinalIgnoreCase))
                    .Select(s => (Slot: s, Dim: texturesById.TryGetValue(s.TextureObjectId, out var t) ? Math.Max(t.Width, t.Height) : 0))
                    .Where(x => x.Dim > 16)
                    .OrderByDescending(x => x.Dim)
                    .FirstOrDefault();
                if (bestSrgb.Slot?.PngPath is not null)
                    pbrSlots["Color"] = bestSrgb.Slot.PngPath;
            }
            if (!pbrSlots.ContainsKey("Normal"))
            {
                var nrmFallback = slots.FirstOrDefault(s =>
                    !string.IsNullOrEmpty(s.PngPath) &&
                    s.IsNormalMap &&
                    !s.PngPath.Contains("placeholder", StringComparison.OrdinalIgnoreCase));
                if (nrmFallback?.PngPath is not null)
                    pbrSlots["Normal"] = nrmFallback.PngPath;
            }
            materialsBySg[sgIdStr] = new ExportedMaterialRecord(
                ShadingGroupId: sgIdStr,
                MaterialResourceId: matResId,
                Name: matName,
                ShaderType: shaderType,
                RawJsonPath: rawJsonRel,
                PbrSlots: pbrSlots,
                ConstantSlots: constSlots,
                TextureSlots: slots,
                Parameters: parameters);
        }

        PackerJson.WriteFile(Path.Combine(materialsDir, "materials.json"), new
        {
            schema_version = 2,
            normal_z_mode = flipNormalY ? "reconstruct_flip_y" : "reconstruct",
            shared_dir = sharedRoot is not null ? Path.GetRelativePath(outputRoot, sharedRoot).Replace('\\', '/') : null,
            common_paint_excluded = options.ExcludeCommonPaint,
            packed_dds_count = ddsCount,
            unpacked_png_count = unpackedCount,
            deduplicated_dds_count = dedupDdsCount,
            deduplicated_png_count = dedupPngCount,
            shared_reused_count = sharedReused,
            excluded_common_paint_count = excludedPaintCount,
            material_count = materialsBySg.Count,
            unpacked_textures = allUnpacked,
            packed_textures = texturesById.Values.OrderBy(t => t.ObjectId).ToList(),
            materials = materialsBySg.Values.OrderBy(m => m.ShadingGroupId).ToList()
        });

        log?.Invoke($"Textures exported: {ddsCount} packed DDS ({dedupDdsCount} dedup), {unpackedCount} unpacked PNGs (+{pngCount - unpackedCount} standalone, {dedupPngCount} dedup), {sharedReused} shared-reused, {excludedPaintCount} common-paint excluded, {failCount} failed; Materials: {materialsBySg.Count}");

        return new TextureMaterialExportResult(texturesById, materialsBySg, ddsCount, pngCount, unpackedCount, sharedReused, excludedPaintCount, failCount, dedupDdsCount, dedupPngCount);
    }

    private static bool IsCommonPaintTextureSet(List<TypedObject> descs) =>
        descs.Any(d =>
        {
            var p = d.Get<string>("Path") ?? "";
            return p.Contains("cm_paint_", StringComparison.OrdinalIgnoreCase);
        });

    private static bool IsCommonSharedTextureSet(List<TypedObject> descs) =>
        descs.Any(d =>
        {
            var p = d.Get<string>("Path") ?? "";
            return p.Contains("/cm_", StringComparison.OrdinalIgnoreCase) ||
                   p.Contains("\\cm_", StringComparison.OrdinalIgnoreCase) ||
                   p.Contains("/common/", StringComparison.OrdinalIgnoreCase);
        });

    private static Dictionary<string, string> DescribePacking(PackingChannelSlot?[] slots)
    {
        var map = new Dictionary<string, string>();
        var channelNames = new[] { "R", "G", "B", "A" };
        for (var c = 0; c < 4; c++)
            if (slots[c] is { } s)
                map[channelNames[c]] = $"{s.TypeName}.{s.ChannelLabel}";
        return map;
    }

    private sealed record PackingChannelSlot(string TypeName, int DstChannelIndex, string ChannelLabel);

    private static PackingChannelSlot?[] DecodePackingInfo(int packingInfo, Dictionary<int, string> typeNames, Dictionary<int, string> channelNames)
    {
        var slots = new PackingChannelSlot?[4];
        for (var c = 0; c < 4; c++)
        {
            var b = (packingInfo >> (c * 8)) & 0xFF;
            var typeVal = b & 0x0F;
            if (typeVal == 0) continue; // Invalid

            var typeName = typeNames.GetValueOrDefault(typeVal, $"Type_{typeVal}");
            int dstChan = 0;
            string chanLabel = "R";
            if ((b & 0x80) == 0)
            {
                dstChan = Math.Clamp((b >> 4) & 0x03, 0, 3);
                chanLabel = channelNames.GetValueOrDefault(dstChan, dstChan.ToString());
            }
            slots[c] = new PackingChannelSlot(typeName, dstChan, chanLabel);
        }
        return slots;
    }

    private static byte[] UnpackSemanticChannels(
        byte[] srcRgba,
        int width,
        int height,
        PackingChannelSlot?[] slots,
        string semanticType,
        bool flipNormalY,
        out Dictionary<string, string> packingDesc)
    {
        packingDesc = new Dictionary<string, string>();
        var channelNames = new[] { "R", "G", "B", "A" };
        var matches = new List<(int SrcChannel, int DstChannel)>();

        for (var srcC = 0; srcC < 4; srcC++)
        {
            var s = slots[srcC];
            if (s is null) continue;
            packingDesc[channelNames[srcC]] = $"{s.TypeName}.{s.ChannelLabel}";
            if (s.TypeName.Equals(semanticType, StringComparison.Ordinal))
                matches.Add((srcC, s.DstChannelIndex));
        }

        var pixelCount = width * height;
        var dst = new byte[pixelCount * 4];

        if (matches.Count == 1 && !semanticType.Equals("Normal", StringComparison.Ordinal))
        {
            // Single-channel grayscale map (Roughness / AO / Reflectance / Alpha / Mask_Alpha / Height)
            var srcC = matches[0].SrcChannel;
            for (var p = 0; p < pixelCount; p++)
            {
                var v = srcRgba[p * 4 + srcC];
                var o = p * 4;
                dst[o] = v; dst[o + 1] = v; dst[o + 2] = v; dst[o + 3] = 255;
            }
            return dst;
        }

        // Multi-channel map (Color, Normal, Mask, Misc_01, Incandescence, etc.)
        for (var p = 0; p < pixelCount; p++)
        {
            var o = p * 4;
            dst[o + 3] = 255;
            foreach (var (srcC, dstC) in matches)
                dst[o + dstC] = srcRgba[o + srcC];
        }

        if (semanticType.Equals("Normal", StringComparison.Ordinal))
            PngTextureWriter.ReconstructNormalZInPlace(dst, flipNormalY);

        return dst;
    }

    private static byte[]? TryDetectConstantRgba(byte[] rgba)
    {
        if (rgba.Length < 4 || rgba.Length > 64 * 64 * 4) return null;
        byte r0 = rgba[0], g0 = rgba[1], b0 = rgba[2], a0 = rgba[3];
        for (var i = 4; i + 3 < rgba.Length; i += 4)
        {
            if (rgba[i] != r0 || rgba[i + 1] != g0 || rgba[i + 2] != b0 || rgba[i + 3] != a0)
                return null;
        }
        return [r0, g0, b0, a0];
    }

    private static void AddTextureOrSetSlots(
        ObjectId id,
        string slotPath,
        Dictionary<ObjectId, TypedObject> loaded,
        Dictionary<string, ExportedTextureRecord> texturesById,
        Dictionary<ObjectId, List<UnpackedChannelTexture>> unpackedBySetId,
        List<MaterialTextureSlot> slots,
        Dictionary<string, string> pbrSlots,
        Dictionary<string, byte[]> constSlots,
        HashSet<string> seen)
    {
        if (!loaded.TryGetValue(id, out var obj)) return;
        if (obj.Type.Name == "Texture")
        {
            var idStr = id.ToString();
            if (seen.Add($"tex:{idStr}") && texturesById.TryGetValue(idStr, out var rec))
            {
                slots.Add(new MaterialTextureSlot(slotPath, idStr, rec.IsNormalMap ? "Normal" : null, rec.DdsPath, rec.PngPath, rec.PixelFormat, rec.ColorSpace, rec.IsNormalMap));
            }
        }
        else if (obj.Type.Name == "TextureSet" && unpackedBySetId.TryGetValue(id, out var unpackedList))
        {
            foreach (var u in unpackedList)
            {
                var key = $"ts:{id}:{u.SemanticType}";
                if (!seen.Add(key)) continue;

                var isPlaceholder = u.ArtistPath.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
                    || u.PngPath.Contains("placeholder", StringComparison.OrdinalIgnoreCase);
                if (!isPlaceholder)
                {
                    pbrSlots.TryAdd(u.SemanticType, u.PngPath);
                    if (u.ConstantRgba is not null)
                        constSlots.TryAdd(u.SemanticType, u.ConstantRgba);
                }

                slots.Add(new MaterialTextureSlot(
                    SlotName: $"{slotPath}.{u.SemanticType}",
                    TextureObjectId: u.SourceTextureId,
                    SemanticType: u.SemanticType,
                    DdsPath: u.PackedDdsPath,
                    PngPath: u.PngPath,
                    PixelFormat: texturesById.TryGetValue(u.SourceTextureId, out var tr) ? tr.PixelFormat : "",
                    ColorSpace: u.ColorSpace,
                    IsNormalMap: u.SemanticType.Equals("Normal", StringComparison.Ordinal)));
            }
        }
    }

    private static string? ExtractArtistBaseName(string artistPath)
    {
        if (string.IsNullOrWhiteSpace(artistPath)) return null;
        var clean = artistPath.StartsWith("work:", StringComparison.OrdinalIgnoreCase) ? artistPath[5..] : artistPath;
        var name = Path.GetFileNameWithoutExtension(clean.Replace('\\', '/'));
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string? DeriveSharedPrefix(List<TypedObject> descs)
    {
        foreach (var d in descs)
        {
            var name = ExtractArtistBaseName(d.Get<string>("Path") ?? "");
            if (string.IsNullOrEmpty(name)) continue;
            // Strip common suffix like _clr, _nmt, _alpha, _rgh, _occ, _rfl, _msk, _misc
            var idx = name.LastIndexOf('_');
            return idx > 3 ? name[..idx] : name;
        }
        return null;
    }

    private static string MakeUniqueName(string baseName, HashSet<string> used)
    {
        if (used.Add(baseName)) return baseName;
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName}_{i}";
            if (used.Add(candidate)) return candidate;
        }
    }

    private static Dictionary<int, string> BuildEnumLookup(DecimaGame game, string enumName)
    {
        var map = new Dictionary<int, string>();
        if (game.Types.Resolve(enumName) is EnumTypeInfo et)
        {
            foreach (var (name, val) in et.Values)
                map[(int)val] = name;
        }
        return map;
    }

    private static void ExtractScalarParams(TypedObject obj, Dictionary<string, object?> output)
    {
        foreach (var (k, v) in obj.Fields)
        {
            if (output.ContainsKey(k)) continue;
            if (v is float or double or int or bool or string)
                output[k] = v;
        }
    }

    private static Dictionary<ObjectId, TypedObject> BatchReadObjects(DecimaGame game, List<ObjectId> ids, CancellationToken ct)
    {
        var result = new Dictionary<ObjectId, TypedObject>();
        foreach (var grp in ids.GroupBy(id => id.GroupId).OrderBy(g => g.Key))
        {
            ct.ThrowIfCancellationRequested();
            var wanted = grp.Select(id => id.ObjectIndex).ToHashSet();
            try
            {
                var objects = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
                var valid = game.ValidObjectCount(grp.Key);
                foreach (var id in grp)
                    if (id.ObjectIndex < valid && id.ObjectIndex < objects.Count)
                        result[id] = objects[id.ObjectIndex];
            }
            catch { }
        }
        return result;
    }

    private static void CollectRefs(object? value, string path, List<(string Path, ObjectId Target)> output)
    {
        if (value is null) return;
        if (value is ObjectRef r) { output.Add((path, r.Id)); return; }
        if (value is TypedObject to)
        {
            foreach (var kv in to.Fields)
                CollectRefs(kv.Value, string.IsNullOrEmpty(path) ? kv.Key : $"{path}.{kv.Key}", output);
            return;
        }
        if (value is IReadOnlyList<object?> list)
        {
            for (var i = 0; i < list.Count; i++)
                CollectRefs(list[i], $"{path}[{i}]", output);
        }
    }

    private static string ComputeResolvedTextureHash(ResolvedTexture tex)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var meta = Encoding.UTF8.GetBytes($"{tex.PixelFormat}|{tex.TextureType}|{tex.Width}x{tex.Height}|{tex.NumMips}|{tex.Surfaces.Count}");
        hasher.AppendData(meta);
        Span<byte> dims = stackalloc byte[8];
        foreach (var s in tex.Surfaces)
        {
            BinaryPrimitives.WriteInt32LittleEndian(dims[..4], s.Width);
            BinaryPrimitives.WriteInt32LittleEndian(dims[4..], s.Height);
            hasher.AppendData(dims);
            hasher.AppendData(s.Data);
        }
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static string ComputeRgbaHash(int width, int height, byte[] rgba)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> dims = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(dims[..4], width);
        BinaryPrimitives.WriteInt32LittleEndian(dims[4..], height);
        hasher.AppendData(dims);
        hasher.AppendData(rgba);
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray();
        var s = new string(chars);
        return s.Length > 96 ? s[..96] : s;
    }
}
