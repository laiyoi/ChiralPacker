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
    byte? NormalBlueFill,
    string? DdsPath,
    string? PngPath,
    string Status,
    string? Error);

public sealed record MaterialTextureSlot(
    string SlotName,
    string TextureObjectId,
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
    List<MaterialTextureSlot> TextureSlots,
    Dictionary<string, object?> Parameters);

public sealed record TextureMaterialExportResult(
    Dictionary<string, ExportedTextureRecord> TexturesById,
    Dictionary<string, ExportedMaterialRecord> MaterialsByShadingGroupId,
    int DdsExported,
    int PngExported,
    int FailedTextures);

/// <summary>
/// Exports deduplicated full-resolution DDS &amp; PNG textures (with B=128 normal map fill),
/// raw material JSONs, and standardized materials.json.
/// </summary>
public static class TextureMaterialExporter
{
    public static TextureMaterialExportResult Export(
        DecimaGame game,
        CrawlResult crawl,
        string outputRoot,
        bool exportPng = true,
        byte normalBlueValue = 128,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var texturesDir = Path.Combine(outputRoot, "textures");
        var materialsDir = Path.Combine(outputRoot, "materials");
        var rawMatJsonDir = Path.Combine(materialsDir, "raw_json");
        Directory.CreateDirectory(texturesDir);
        Directory.CreateDirectory(rawMatJsonDir);

        // 1. Pre-load all relevant Material & Texture objects batched by GroupId
        var neededIds = crawl.Nodes
            .Where(n => n.Category is "Texture" or "Material")
            .Select(n => new ObjectId(n.GroupId, n.ObjectIndex))
            .Distinct()
            .ToList();

        var loaded = BatchReadObjects(game, neededIds, ct);

        // Identify which Texture ObjectIds are used as Normal maps (from TextureSet descriptions / names / BC5 format)
        var normalTextureIds = DetectNormalTextures(loaded);

        // 2. Export all deduplicated Texture objects
        var texturesById = new Dictionary<string, ExportedTextureRecord>();
        var ddsCount = 0;
        var pngCount = 0;
        var failCount = 0;

        foreach (var node in crawl.Nodes.Where(n => n.TypeName == "Texture"))
        {
            ct.ThrowIfCancellationRequested();
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            var idStr = oid.ToString();
            if (texturesById.ContainsKey(idStr)) continue;

            if (!loaded.TryGetValue(oid, out var texObj))
            {
                failCount++;
                texturesById[idStr] = new ExportedTextureRecord(
                    idStr, node.DisplayName ?? idStr, "", "", "", 0, 0, 0, 0, false, null, null, null, "failed", "Object not loaded");
                continue;
            }

            try
            {
                var resolved = StreamingPayloadResolver.ResolveTexture(game, oid, texObj, id =>
                    loaded.TryGetValue(id, out var cached) ? cached : game.ReadObject(id, readSubgroups: false));

                if (resolved is null)
                {
                    failCount++;
                    texturesById[idStr] = new ExportedTextureRecord(
                        idStr, node.DisplayName ?? idStr, "", "", "", 0, 0, 0, 0, false, null, null, null, "skipped", "Unsupported pixel format or texture type");
                    continue;
                }

                var isNormal = normalTextureIds.Contains(oid) ||
                               resolved.PixelFormat is "BC5U" or "BC5S" ||
                               resolved.Name.Contains("normal", StringComparison.OrdinalIgnoreCase) ||
                               resolved.Name.Contains("_nrm", StringComparison.OrdinalIgnoreCase);

                var safeBase = SanitizeName($"tex_{oid.GroupId}_{oid.ObjectIndex}_{resolved.Name}");
                var ddsAbs = Path.Combine(texturesDir, safeBase + ".dds");
                var ddsOk = DdsWriter.Write(resolved, ddsAbs);
                string? ddsRel = null;
                if (ddsOk)
                {
                    ddsCount++;
                    ddsRel = Path.GetRelativePath(outputRoot, ddsAbs).Replace('\\', '/');
                }

                string? pngRel = null;
                if (exportPng && resolved.TextureType is "2D" or "_2D")
                {
                    var pngAbs = Path.Combine(texturesDir, safeBase + ".png");
                    if (PngTextureWriter.WriteTopMipPng(resolved, pngAbs, isNormal, normalBlueValue))
                    {
                        pngCount++;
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
                    NormalBlueFill: isNormal ? normalBlueValue : null,
                    DdsPath: ddsRel,
                    PngPath: pngRel,
                    Status: ddsOk ? "exported" : "failed",
                    Error: ddsOk ? null : "DDS write returned false");
            }
            catch (Exception ex)
            {
                failCount++;
                texturesById[idStr] = new ExportedTextureRecord(
                    idStr, node.DisplayName ?? idStr, "", "", "", 0, 0, 0, 0, false, null, null, null, "failed", ex.Message);
            }
        }

        // 3. Export raw JSONs for ShadingGroup / KJPRTMatResource / TextureSet and build materials.json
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

                    // Collect Texture & TextureSet refs inside the material resource
                    var innerRefs = new List<(string Path, ObjectId Target)>();
                    CollectRefs(targetObj, "", innerRefs);
                    foreach (var (ip, itid) in innerRefs)
                    {
                        AddTextureOrSetSlots(itid, ip, loaded, texturesById, slots, seenTexInMat);
                    }
                }
                else
                {
                    AddTextureOrSetSlots(targetId, path, loaded, texturesById, slots, seenTexInMat);
                }
            }

            var matName = sgObj.Get<string>("Name") ?? $"Material_{sgId.GroupId}_{sgId.ObjectIndex}";
            materialsBySg[sgIdStr] = new ExportedMaterialRecord(
                ShadingGroupId: sgIdStr,
                MaterialResourceId: matResId,
                Name: matName,
                ShaderType: shaderType,
                RawJsonPath: rawJsonRel,
                TextureSlots: slots,
                Parameters: parameters);
        }

        PackerJson.WriteFile(Path.Combine(materialsDir, "materials.json"), new
        {
            schema_version = 1,
            normal_blue_fill_policy = normalBlueValue,
            texture_count = texturesById.Count,
            material_count = materialsBySg.Count,
            textures = texturesById.Values.OrderBy(t => t.ObjectId).ToList(),
            materials = materialsBySg.Values.OrderBy(m => m.ShadingGroupId).ToList()
        });

        log?.Invoke($"Textures exported: {ddsCount} DDS, {pngCount} PNG ({failCount} failed/skipped); Materials: {materialsBySg.Count}");

        return new TextureMaterialExportResult(texturesById, materialsBySg, ddsCount, pngCount, failCount);
    }

    private static void AddTextureOrSetSlots(
        ObjectId id,
        string slotPath,
        Dictionary<ObjectId, TypedObject> loaded,
        Dictionary<string, ExportedTextureRecord> texturesById,
        List<MaterialTextureSlot> slots,
        HashSet<string> seen)
    {
        if (!loaded.TryGetValue(id, out var obj)) return;
        if (obj.Type.Name == "Texture")
        {
            var idStr = id.ToString();
            if (seen.Add(idStr) && texturesById.TryGetValue(idStr, out var rec))
            {
                slots.Add(new MaterialTextureSlot(slotPath, idStr, rec.DdsPath, rec.PngPath, rec.PixelFormat, rec.ColorSpace, rec.IsNormalMap));
            }
        }
        else if (obj.Type.Name == "TextureSet")
        {
            var entries = obj.GetList("Entries");
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i] is TypedObject entry && entry["Texture"] is ObjectRef tr)
                {
                    var idStr = tr.Id.ToString();
                    if (seen.Add(idStr) && texturesById.TryGetValue(idStr, out var rec))
                    {
                        slots.Add(new MaterialTextureSlot($"{slotPath}.TextureSet[{i}]", idStr, rec.DdsPath, rec.PngPath, rec.PixelFormat, rec.ColorSpace, rec.IsNormalMap));
                    }
                }
            }
        }
    }

    private static HashSet<ObjectId> DetectNormalTextures(Dictionary<ObjectId, TypedObject> loaded)
    {
        var normals = new HashSet<ObjectId>();
        foreach (var obj in loaded.Values)
        {
            if (obj.Type.Name != "TextureSet") continue;
            var descs = obj.GetList("TextureDesc");
            var hasNormalDesc = descs.Any(d => d is TypedObject dt &&
                (dt["TextureType"]?.ToString()?.Contains("Normal", StringComparison.OrdinalIgnoreCase) == true ||
                 dt.Get<string>("Path")?.Contains("normal", StringComparison.OrdinalIgnoreCase) == true));

            foreach (var entry in obj.GetList("Entries"))
            {
                if (entry is not TypedObject et || et["Texture"] is not ObjectRef tr) continue;
                if (loaded.TryGetValue(tr.Id, out var texObj) && texObj["Header"] is TypedObject h)
                {
                    var pf = StreamingPayloadResolver.EnumName(h["PixelFormat"]);
                    if (pf is "BC5U" or "BC5S" || (hasNormalDesc && pf == "BC7" && (texObj.Get<string>("Name")?.Contains("nrm", StringComparison.OrdinalIgnoreCase) == true)))
                        normals.Add(tr.Id);
                }
            }
        }
        return normals;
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
                {
                    if (id.ObjectIndex < valid && id.ObjectIndex < objects.Count)
                        result[id] = objects[id.ObjectIndex];
                }
            }
            catch
            {
                // Skip unreadable groups cleanly.
            }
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

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray();
        var s = new string(chars);
        return s.Length > 96 ? s[..96] : s;
    }
}
