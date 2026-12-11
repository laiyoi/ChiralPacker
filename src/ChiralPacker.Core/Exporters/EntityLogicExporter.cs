using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Streaming;
using OdradekSharp.Ds2;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Exporters;

public sealed record EntityLogicExportResult(
    int ComponentJsonsExported,
    int SemanticPropertiesExtracted,
    int MaterialReverseRefsFound,
    Dictionary<ObjectId, string> MeshIdToPartName,
    List<string> ComponentTypeNames);

/// <summary>
/// 100% generic, entity-agnostic Decima logic &amp; visibility exporter:
/// - Exports all Entity/Component/Config/NodeGraph JSONs into raw_entity_json/components/
/// - Reflects over component fields to extract Light/Color/Intensity/Visibility/Alpha/ModelPart/Shader properties
/// - Maps ModelPartResource names onto concrete mesh ObjectIds (for readable .cast mesh naming)
/// - Reverse-scans ModelPartResource &amp; ShadingGroup targets to surface external material/visibility controllers.
/// </summary>
public static class EntityLogicExporter
{
    private static readonly string[] SemanticKeywords =
    [
        "Light", "Color", "Intensity", "Emissive", "Visibility",
        "Alpha", "ModelPart", "Shader", "Variable", "Material", "Opacity"
    ];

    public static EntityLogicExportResult Export(
        DecimaGame game,
        CrawlResult crawl,
        string outputRoot,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var rawEntDir = Path.Combine(outputRoot, "raw_entity_json");
        var compDir = Path.Combine(rawEntDir, "components");
        Directory.CreateDirectory(compDir);

        var logicNodes = crawl.Nodes
            .Where(n => n.Category is "Entity" or "Component" or "Config" or "NodeGraph"
                        || n.TypeName is "ModelPartResource" or "LodMeshResource" or "MultiMeshResource")
            .ToList();

        var loaded = BatchReadObjects(game, logicNodes.Select(n => new ObjectId(n.GroupId, n.ObjectIndex)).Distinct().ToList(), ct);

        // 1. Export component/config/nodegraph JSONs and extract generic semantic properties
        var compCount = 0;
        var semPropCount = 0;
        var componentSummaries = new List<Dictionary<string, object?>>();
        var componentTypeNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in logicNodes.Where(n => n.Category is "Component" or "Config" or "NodeGraph"))
        {
            ct.ThrowIfCancellationRequested();
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!loaded.TryGetValue(oid, out var obj)) continue;

            componentTypeNames.Add(node.TypeName);
            var abs = Path.Combine(compDir, $"{node.TypeName}_{oid.GroupId}_{oid.ObjectIndex}.json");
            if (!File.Exists(abs))
            {
                File.WriteAllText(abs, JsonExporter.Export(obj), PackerJson.Utf8NoBom);
                compCount++;
            }

            var extracted = new Dictionary<string, object?>();
            foreach (var (fieldName, fieldVal) in obj.Fields)
            {
                if (fieldVal is null) continue;
                if (SemanticKeywords.Any(k => fieldName.Contains(k, StringComparison.OrdinalIgnoreCase)))
                {
                    extracted[fieldName] = ConvertToJsonFriendly(fieldVal, depth: 0);
                    semPropCount++;
                }
            }

            componentSummaries.Add(new Dictionary<string, object?>
            {
                ["object_id"] = oid.ToString(),
                ["type_name"] = node.TypeName,
                ["category"] = node.Category,
                ["ref_chain"] = node.RefChain,
                ["json_path"] = Path.GetRelativePath(outputRoot, abs).Replace('\\', '/'),
                ["semantic_properties"] = extracted
            });
        }

        // 2. Build generic ModelPartResource -> concrete Mesh ObjectId name map
        var meshToPartName = new Dictionary<ObjectId, string>();
        var partInfos = new List<Dictionary<string, object?>>();

        foreach (var node in logicNodes.Where(n => n.TypeName == "ModelPartResource"))
        {
            var pid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!loaded.TryGetValue(pid, out var partObj)) continue;

            var partName = partObj.Get<string>("Name") ?? partObj.Get<string>("PartName") ?? $"Part_{pid.GroupId}_{pid.ObjectIndex}";
            var meshRef = partObj["MeshResource"] as ObjectRef;
            var resolvedMeshes = new List<string>();

            if (meshRef is not null)
            {
                CollectConcreteMeshes(meshRef.Id, loaded, partName, meshToPartName, resolvedMeshes, depth: 0);
            }

            partInfos.Add(new Dictionary<string, object?>
            {
                ["part_id"] = pid.ToString(),
                ["part_name"] = partName,
                ["mesh_resource"] = meshRef?.Id.ToString(),
                ["resolved_meshes"] = resolvedMeshes
            });
        }

        // 3. Generic reverse-reference scan on ModelPartResource & ShadingGroup targets (same group)
        var revTargets = crawl.Nodes
            .Where(n => n.TypeName is "ModelPartResource" or "ShadingGroup")
            .Select(n => new ObjectId(n.GroupId, n.ObjectIndex))
            .Distinct()
            .ToList();

        var reverseControllers = new List<Dictionary<string, object?>>();
        foreach (var grp in revTargets.GroupBy(id => id.GroupId).OrderBy(g => g.Key))
        {
            ct.ThrowIfCancellationRequested();
            var targetSet = grp.ToHashSet();
            try
            {
                var hits = ReferenceScanner.FindReferences(game, targetSet, [grp.Key]);
                foreach (var h in hits)
                {
                    reverseControllers.Add(new Dictionary<string, object?>
                    {
                        ["target_id"] = h.TargetId.ToString(),
                        ["target_type"] = game.ObjectType(h.TargetId).Name,
                        ["referrer_id"] = h.SourceId.ToString(),
                        ["referrer_type"] = h.SourceType,
                        ["field_path"] = h.FieldPath,
                        ["pointer_kind"] = h.PointerKind
                    });
                }
            }
            catch { }
        }

        PackerJson.WriteFile(Path.Combine(rawEntDir, "components_summary.json"), new
        {
            schema_version = 1,
            component_count = componentSummaries.Count,
            semantic_property_count = semPropCount,
            model_parts = partInfos,
            components = componentSummaries
        });

        PackerJson.WriteFile(Path.Combine(rawEntDir, "material_visibility_controllers.json"), new
        {
            schema_version = 1,
            scanned_targets = revTargets.Count,
            reverse_reference_count = reverseControllers.Count,
            references = reverseControllers
        });

        log?.Invoke($"Entity logic exported: {compCount} component JSONs, {semPropCount} light/visibility/shader properties, {meshToPartName.Count} named mesh parts, {reverseControllers.Count} material/part reverse-refs");
        return new EntityLogicExportResult(compCount, semPropCount, reverseControllers.Count, meshToPartName, componentTypeNames.OrderBy(x => x).ToList());
    }

    private static void CollectConcreteMeshes(
        ObjectId id,
        Dictionary<ObjectId, TypedObject> loaded,
        string partName,
        Dictionary<ObjectId, string> meshToPartName,
        List<string> resolvedMeshes,
        int depth)
    {
        if (depth > 4) return;
        if (!loaded.TryGetValue(id, out var obj))
        {
            meshToPartName.TryAdd(id, partName);
            resolvedMeshes.Add(id.ToString());
            return;
        }

        if (obj.Type.Name is "RegularSkinnedMeshResource" or "StaticMeshResource")
        {
            meshToPartName.TryAdd(id, partName);
            resolvedMeshes.Add(id.ToString());
            return;
        }

        if (obj.Type.Name == "LodMeshResource")
        {
            foreach (var rm in obj.GetList("RuntimeMeshes").OfType<TypedObject>())
            {
                if (rm["Mesh"] is ObjectRef mr)
                    CollectConcreteMeshes(mr.Id, loaded, partName, meshToPartName, resolvedMeshes, depth + 1);
            }
        }
        else if (obj.Type.Name == "MultiMeshResource")
        {
            foreach (var item in obj.GetList("Meshes"))
            {
                if (item is ObjectRef mr)
                    CollectConcreteMeshes(mr.Id, loaded, partName, meshToPartName, resolvedMeshes, depth + 1);
            }
        }
    }

    private static object? ConvertToJsonFriendly(object? val, int depth)
    {
        if (val is null) return null;
        if (val is string or bool or int or long or uint or ulong or float or double or short or ushort or byte or sbyte)
            return val;
        if (val is EnumValue ev) return ev.Name;
        if (val is ObjectRef r) return r.ToString();
        if (val is UuidRef u) return u.ToGuid().ToString();
        if (depth >= 3) return val.ToString();

        if (val is TypedObject to)
        {
            var dict = new Dictionary<string, object?>();
            foreach (var (k, v) in to.Fields)
                dict[k] = ConvertToJsonFriendly(v, depth + 1);
            return dict;
        }
        if (val is IReadOnlyList<object?> list)
        {
            return list.Take(64).Select(x => ConvertToJsonFriendly(x, depth + 1)).ToList();
        }
        return val.ToString();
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
}
