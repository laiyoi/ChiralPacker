using System.Security.Cryptography;
using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Streaming;
using OdradekSharp.Ds2;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Exporters;

public sealed record FxExportResult(
    int ParticleAndLightConfigs,
    int RenderEffectsExported,
    int CurvesAndGradientsExported,
    int FxTexturesLinked,
    int ShadersExported = 0,
    int ShaderStreamsExported = 0);

/// <summary>
/// Exports VFX / Particle / Light configurations, associated RenderEffectResource JSONs,
/// CurveResource / Gradient / ParticleGPUEmissionPseudoSimpleCurveResource parameters,
/// and links them to the separated fx/textures/ assets in fx/fx_manifest.json.
/// </summary>
public static class FxExporter
{
    public static bool IsFxRefChain(string refChain) =>
        refChain.Contains("Particle", StringComparison.OrdinalIgnoreCase) ||
        refChain.Contains("EffectComponent", StringComparison.OrdinalIgnoreCase) ||
        refChain.Contains("ArtPartsEffect", StringComparison.OrdinalIgnoreCase) ||
        refChain.Contains("Vfx", StringComparison.OrdinalIgnoreCase) ||
        refChain.Contains("LensFlare", StringComparison.OrdinalIgnoreCase) ||
        refChain.Contains("WaterEffect", StringComparison.OrdinalIgnoreCase) ||
        refChain.Contains("OdradekEffect", StringComparison.OrdinalIgnoreCase);

    public static FxExportResult Export(
        DecimaGame game,
        CrawlResult crawl,
        TextureMaterialExportResult texMatResult,
        string outputRoot,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var fxNodes = crawl.Nodes.Where(IsParticleOrLightNode).ToList();
        var curveNodes = crawl.Nodes.Where(IsCurveOrGradientNode).ToList();
        var renderEffectNodes = crawl.Nodes.Where(n => n.TypeName == "RenderEffectResource").ToList();
        var shaderNodes = crawl.Nodes.Where(n => n.TypeName == "ShaderResource").ToList();

        if (fxNodes.Count == 0 && curveNodes.Count == 0 && renderEffectNodes.Count == 0 && shaderNodes.Count == 0)
            return new FxExportResult(0, 0, 0, 0, 0, 0);

        var fxRoot = Path.Combine(outputRoot, "fx");
        var particleJsonDir = Path.Combine(fxRoot, "particle_json");
        var renderEffectJsonDir = Path.Combine(fxRoot, "render_effect_json");
        var curvesJsonDir = Path.Combine(fxRoot, "curves_json");
        var shadersDir = Path.Combine(fxRoot, "shaders");
        Directory.CreateDirectory(particleJsonDir);
        Directory.CreateDirectory(renderEffectJsonDir);
        Directory.CreateDirectory(curvesJsonDir);

        var allIds = fxNodes.Concat(curveNodes).Concat(renderEffectNodes).Concat(shaderNodes)
            .Select(n => new ObjectId(n.GroupId, n.ObjectIndex))
            .Distinct()
            .ToList();

        var loaded = BatchReadObjects(game, allIds, ct);

        // 1. Export Particle / Light / Effect config JSONs
        var particleCount = 0;
        var fxItems = new List<Dictionary<string, object?>>();
        var fxRenderEffectIds = new HashSet<string>();

        foreach (var node in fxNodes)
        {
            ct.ThrowIfCancellationRequested();
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!loaded.TryGetValue(oid, out var obj)) continue;

            var abs = Path.Combine(particleJsonDir, $"{node.TypeName}_{oid.GroupId}_{oid.ObjectIndex}.json");
            if (!File.Exists(abs))
            {
                File.WriteAllText(abs, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                particleCount++;
            }

            var directRefs = new List<(string Path, ObjectId Target)>();
            CollectRefs(obj, "", directRefs);
            var linkedRe = new List<string>();
            var linkedCurves = new List<string>();
            var linkedTex = new List<string>();

            foreach (var (_, target) in directRefs)
            {
                var tid = target.ToString();
                if (loaded.TryGetValue(target, out var tobj))
                {
                    if (tobj.Type.Name == "RenderEffectResource")
                    {
                        linkedRe.Add(tid);
                        fxRenderEffectIds.Add(tid);
                    }
                    else if (IsCurveOrGradientType(tobj.Type.Name))
                    {
                        linkedCurves.Add(tid);
                    }
                }
                else if (texMatResult.TexturesById.TryGetValue(tid, out var texRec))
                {
                    linkedTex.Add(texRec.PngPath ?? texRec.DdsPath ?? tid);
                }
            }

            fxItems.Add(new Dictionary<string, object?>
            {
                ["object_id"] = oid.ToString(),
                ["type_name"] = node.TypeName,
                ["ref_chain"] = node.RefChain,
                ["json_path"] = Path.GetRelativePath(outputRoot, abs).Replace('\\', '/'),
                ["render_effects"] = linkedRe.Distinct().ToList(),
                ["curves"] = linkedCurves.Distinct().ToList(),
                ["direct_textures"] = linkedTex.Distinct().ToList()
            });
        }

        // 2. Export RenderEffectResource JSONs (tagging whether used by FX or Model)
        var reCount = 0;
        var reItems = new List<Dictionary<string, object?>>();
        var fxTexturesLinked = new HashSet<string>();

        foreach (var node in renderEffectNodes)
        {
            ct.ThrowIfCancellationRequested();
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!loaded.TryGetValue(oid, out var obj)) continue;

            var abs = Path.Combine(renderEffectJsonDir, $"RenderEffectResource_{oid.GroupId}_{oid.ObjectIndex}.json");
            if (!File.Exists(abs))
            {
                File.WriteAllText(abs, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                reCount++;
            }

            var isFx = fxRenderEffectIds.Contains(oid.ToString()) || IsFxRefChain(node.RefChain);
            var refs = new List<(string Path, ObjectId Target)>();
            CollectRefs(obj, "", refs);
            var boundTextures = new List<Dictionary<string, object?>>();

            foreach (var (path, target) in refs)
            {
                var tid = target.ToString();
                if (texMatResult.TexturesById.TryGetValue(tid, out var texRec))
                {
                    var exportPath = texRec.PngPath ?? texRec.DdsPath;
                    if (isFx && exportPath is not null) fxTexturesLinked.Add(exportPath);
                    boundTextures.Add(new Dictionary<string, object?>
                    {
                        ["binding_path"] = path,
                        ["texture_id"] = tid,
                        ["png_path"] = texRec.PngPath,
                        ["dds_path"] = texRec.DdsPath,
                        ["pixel_format"] = texRec.PixelFormat
                    });
                }
            }

            reItems.Add(new Dictionary<string, object?>
            {
                ["object_id"] = oid.ToString(),
                ["usage"] = isFx ? "fx" : "model_material",
                ["ref_chain"] = node.RefChain,
                ["json_path"] = Path.GetRelativePath(outputRoot, abs).Replace('\\', '/'),
                ["bound_textures"] = boundTextures
            });
        }

        // 3. Export CurveResource / Gradient / Particle curve JSONs
        var curveCount = 0;
        var curveItems = new List<Dictionary<string, object?>>();
        foreach (var node in curveNodes)
        {
            ct.ThrowIfCancellationRequested();
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!loaded.TryGetValue(oid, out var obj)) continue;

            var abs = Path.Combine(curvesJsonDir, $"{node.TypeName}_{oid.GroupId}_{oid.ObjectIndex}.json");
            if (!File.Exists(abs))
            {
                File.WriteAllText(abs, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                curveCount++;
            }

            curveItems.Add(new Dictionary<string, object?>
            {
                ["object_id"] = oid.ToString(),
                ["type_name"] = node.TypeName,
                ["ref_chain"] = node.RefChain,
                ["json_path"] = Path.GetRelativePath(outputRoot, abs).Replace('\\', '/')
            });
        }

        // 4. Export ShaderResource JSON descriptors + deduplicated streaming binary payloads
        var shaderCount = 0;
        var shaderStreamCount = 0;
        var shaderItems = new List<Dictionary<string, object?>>();
        var writtenStreamByLocator = new Dictionary<string, (string RelPath, int Length, string Sha256)>(StringComparer.Ordinal);
        if (shaderNodes.Count > 0)
        {
            Directory.CreateDirectory(shadersDir);
            foreach (var node in shaderNodes)
            {
                ct.ThrowIfCancellationRequested();
                var oid = new ObjectId(node.GroupId, node.ObjectIndex);
                if (!loaded.TryGetValue(oid, out var obj)) continue;

                var jsonAbs = Path.Combine(shadersDir, $"ShaderResource_{oid.GroupId}_{oid.ObjectIndex}.json");
                if (!File.Exists(jsonAbs))
                {
                    File.WriteAllText(jsonAbs, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                    shaderCount++;
                }

                var ds = obj["StreamingDataSource"] as TypedObject;
                var locator = ds?["Locator"]?.ToString();
                var channel = ds?["Channel"]?.ToString();
                var declaredLen = ds is not null && ds.Fields.TryGetValue("Length", out var lv) && lv is not null
                    ? Convert.ToInt32(lv)
                    : 0;

                string? streamRel = null;
                int actualLen = 0;
                string? streamSha = null;
                string streamStatus;

                if (ds is null || string.IsNullOrWhiteSpace(locator) || declaredLen <= 0)
                {
                    streamStatus = "no_streaming_payload";
                }
                else if (writtenStreamByLocator.TryGetValue(locator, out var cachedStream))
                {
                    streamRel = cachedStream.RelPath;
                    actualLen = cachedStream.Length;
                    streamSha = cachedStream.Sha256;
                    streamStatus = "exported_shared_locator_alias";
                }
                else
                {
                    try
                    {
                        var bytes = StreamingPayloadResolver.ReadDataSourceSafe(game, ds);
                        if (bytes.Length > 0)
                        {
                            var binAbs = Path.Combine(shadersDir, $"shader_loc_{locator}.bin");
                            File.WriteAllBytes(binAbs, bytes);
                            streamRel = Path.GetRelativePath(outputRoot, binAbs).Replace('\\', '/');
                            actualLen = bytes.Length;
                            streamSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                            writtenStreamByLocator[locator] = (streamRel, actualLen, streamSha);
                            shaderStreamCount++;
                            streamStatus = actualLen == declaredLen ? "exported_exact_length" : "exported_length_mismatch";
                        }
                        else
                        {
                            streamStatus = "read_empty";
                        }
                    }
                    catch (Exception ex)
                    {
                        streamStatus = $"read_failed: {ex.Message}";
                    }
                }

                shaderItems.Add(new Dictionary<string, object?>
                {
                    ["object_id"] = oid.ToString(),
                    ["ref_chain"] = node.RefChain,
                    ["json_path"] = Path.GetRelativePath(outputRoot, jsonAbs).Replace('\\', '/'),
                    ["channel"] = channel,
                    ["locator"] = locator,
                    ["declared_length"] = declaredLen,
                    ["actual_length"] = actualLen,
                    ["stream_path"] = streamRel,
                    ["stream_sha256"] = streamSha,
                    ["stream_status"] = streamStatus
                });
            }
        }

        PackerJson.WriteFile(Path.Combine(fxRoot, "fx_manifest.json"), new
        {
            schema_version = 1,
            particle_and_light_count = particleCount,
            render_effect_count = reCount,
            curve_and_gradient_count = curveCount,
            fx_texture_count = fxTexturesLinked.Count,
            shader_count = shaderCount,
            shader_stream_count = shaderStreamCount,
            fx_textures = fxTexturesLinked.OrderBy(x => x).ToList(),
            fx_configs = fxItems,
            render_effects = reItems,
            curves = curveItems,
            shaders = shaderItems
        });

        log?.Invoke($"FX exported -> fx/: {particleCount} particle/light configs, {reCount} RenderEffects, {curveCount} curves/gradients, {fxTexturesLinked.Count} FX textures, {shaderCount} shaders ({shaderStreamCount} unique streams)");
        return new FxExportResult(particleCount, reCount, curveCount, fxTexturesLinked.Count, shaderCount, shaderStreamCount);
    }

    private static bool IsParticleOrLightNode(CrawledNode n) =>
        n.Category == "LightAndFx" ||
        n.TypeName.Contains("EffectResource", StringComparison.OrdinalIgnoreCase) && n.TypeName != "RenderEffectResource" ||
        n.TypeName.Contains("EffectComponent", StringComparison.OrdinalIgnoreCase) ||
        n.TypeName.Contains("WaterEffect", StringComparison.OrdinalIgnoreCase);

    private static bool IsCurveOrGradientNode(CrawledNode n) => IsCurveOrGradientType(n.TypeName);

    private static bool IsCurveOrGradientType(string typeName) =>
        typeName.Contains("Curve", StringComparison.OrdinalIgnoreCase) ||
        typeName.Equals("Gradient", StringComparison.Ordinal) ||
        typeName.EndsWith("Gradient", StringComparison.Ordinal);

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
}
