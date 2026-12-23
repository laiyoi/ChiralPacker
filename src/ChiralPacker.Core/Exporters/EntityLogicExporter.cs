using ChiralPacker.Core.Config;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Streaming;
using OdradekSharp.Ds2;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Exporters;

public sealed record GraphEntryPointRef(
    string ObjectId,
    string TypeName,
    string EntryPoint);

public sealed record EntityLogicExportResult(
    int ComponentJsonsExported,
    int SemanticPropertiesExtracted,
    int MaterialReverseRefsFound,
    Dictionary<ObjectId, string> MeshIdToPartName,
    List<string> ComponentTypeNames,
    int RootIncomingRefsFound = 0,
    List<string>? EntityTypeNames = null,
    List<GraphEntryPointRef>? GraphEntryPoints = null);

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
        var rigAndFactsDir = Path.Combine(rawEntDir, "rig_and_facts");
        Directory.CreateDirectory(compDir);

        var logicNodes = crawl.Nodes
            .Where(n => n.Category is "Entity" or "Component" or "Config" or "NodeGraph" or "Skeleton"
                        || n.TypeName is "ModelPartResource" or "LodMeshResource" or "MultiMeshResource"
                        || n.TypeName.Contains("GraphProgramResource", StringComparison.Ordinal)
                        || IsAuxiliaryRigOrFactNode(n))
            .ToList();

        var loaded = BatchReadObjects(game, logicNodes.Select(n => new ObjectId(n.GroupId, n.ObjectIndex)).Distinct().ToList(), ct);

        // 1. Export component/config/nodegraph JSONs and extract generic semantic properties
        var compCount = 0;
        var semPropCount = 0;
        var componentSummaries = new List<Dictionary<string, object?>>();
        var componentTypeNames = new HashSet<string>(StringComparer.Ordinal);
        var entityTypeNames = new HashSet<string>(StringComparer.Ordinal);
        var graphEntryPoints = new List<GraphEntryPointRef>();
        var seenGraphEntries = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in logicNodes.Where(n => n.Category == "Entity"))
            entityTypeNames.Add(node.TypeName);

        foreach (var node in logicNodes.Where(n => n.TypeName.Contains("GraphProgramResource", StringComparison.Ordinal)))
        {
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!loaded.TryGetValue(oid, out var gObj)) continue;

            var directEp = gObj.Get<string>("EntryPoint") ?? gObj.Get<string>("EntryPointName");
            if (!string.IsNullOrWhiteSpace(directEp) && seenGraphEntries.Add($"{oid}|{directEp}"))
                graphEntryPoints.Add(new GraphEntryPointRef(oid.ToString(), node.TypeName, directEp));

            foreach (var epItem in gObj.GetList("EntryPoints").OfType<TypedObject>())
            {
                var ep = epItem.Get<string>("EntryPoint") ?? epItem.Get<string>("EntryPointName");
                if (!string.IsNullOrWhiteSpace(ep) && seenGraphEntries.Add($"{oid}|{ep}"))
                    graphEntryPoints.Add(new GraphEntryPointRef(oid.ToString(), node.TypeName, ep));
            }
        }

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

        // 1.5 Export already-crawled Skeleton / SkeletonHelpers / ArtPartsModel / Mover / Fact raw JSONs
        var rigAndFactSummaries = new List<Dictionary<string, object?>>();
        var rigAndFactNodes = logicNodes
            .Where(n => n.Category == "Skeleton" || IsAuxiliaryRigOrFactNode(n))
            .ToList();
        if (rigAndFactNodes.Count > 0)
        {
            Directory.CreateDirectory(rigAndFactsDir);
            foreach (var node in rigAndFactNodes)
            {
                ct.ThrowIfCancellationRequested();
                var oid = new ObjectId(node.GroupId, node.ObjectIndex);
                if (!loaded.TryGetValue(oid, out var obj)) continue;

                var abs = Path.Combine(rigAndFactsDir, $"{node.TypeName}_{oid.GroupId}_{oid.ObjectIndex}.json");
                if (!File.Exists(abs))
                    File.WriteAllText(abs, JsonExporter.Export(obj), PackerJson.Utf8NoBom);

                rigAndFactSummaries.Add(new Dictionary<string, object?>
                {
                    ["object_id"] = oid.ToString(),
                    ["type_name"] = node.TypeName,
                    ["category"] = node.Category,
                    ["ref_chain"] = node.RefChain,
                    ["json_path"] = Path.GetRelativePath(outputRoot, abs).Replace('\\', '/')
                });
            }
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

        // 4. Root entity external Incoming references (root group + up to 48 smallest direct parent groups)
        var rootIds = new List<ObjectId>();
        foreach (var rs in crawl.Roots)
        {
            var parts = rs.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[0], out var rg) && int.TryParse(parts[1], out var ri))
                rootIds.Add(new ObjectId(rg, ri));
        }

        var rootIncomingRefs = new List<Dictionary<string, object?>>();
        if (rootIds.Count > 0)
        {
            var parentMap = new Dictionary<int, List<int>>();
            var groupObjCount = new Dictionary<int, int>();
            foreach (var g in game.Graph.Groups)
            {
                groupObjCount[g.Id] = g.Types.Count;
                foreach (var sub in g.SubGroups)
                {
                    if (!parentMap.TryGetValue(sub.Id, out var plist))
                        parentMap[sub.Id] = plist = [];
                    plist.Add(g.Id);
                }
            }

            foreach (var grp in rootIds.GroupBy(id => id.GroupId).OrderBy(g => g.Key))
            {
                ct.ThrowIfCancellationRequested();
                var targetSet = grp.ToHashSet();
                var scanGroups = new List<int> { grp.Key };
                if (parentMap.TryGetValue(grp.Key, out var parents))
                {
                    scanGroups.AddRange(parents
                        .Distinct()
                        .OrderBy(p => groupObjCount.GetValueOrDefault(p, int.MaxValue))
                        .Take(48));
                }

                try
                {
                    var hits = ReferenceScanner.FindReferences(game, targetSet, scanGroups);
                    foreach (var h in hits)
                    {
                        rootIncomingRefs.Add(new Dictionary<string, object?>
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
        }

        PackerJson.WriteFile(Path.Combine(rawEntDir, "components_summary.json"), new
        {
            schema_version = 1,
            component_count = componentSummaries.Count,
            rig_and_fact_count = rigAndFactSummaries.Count,
            semantic_property_count = semPropCount,
            model_parts = partInfos,
            components = componentSummaries,
            rig_and_facts = rigAndFactSummaries
        });

        PackerJson.WriteFile(Path.Combine(rawEntDir, "material_visibility_controllers.json"), new
        {
            schema_version = 1,
            scanned_targets = revTargets.Count,
            reverse_reference_count = reverseControllers.Count,
            references = reverseControllers
        });

        PackerJson.WriteFile(Path.Combine(rawEntDir, "root_incoming_refs.json"), new
        {
            schema_version = 1,
            roots = crawl.Roots,
            incoming_reference_count = rootIncomingRefs.Count,
            references = rootIncomingRefs
        });

        log?.Invoke($"Entity logic exported: {compCount} component JSONs, {rigAndFactSummaries.Count} rig/fact JSONs, {semPropCount} light/visibility/shader properties, {meshToPartName.Count} named mesh parts, {reverseControllers.Count} material/part reverse-refs, {rootIncomingRefs.Count} root incoming refs, {graphEntryPoints.Count} graph entry points");
        return new EntityLogicExportResult(
            compCount,
            semPropCount,
            reverseControllers.Count,
            meshToPartName,
            componentTypeNames.OrderBy(x => x).ToList(),
            rootIncomingRefs.Count,
            entityTypeNames.OrderBy(x => x).ToList(),
            graphEntryPoints);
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

    private static bool IsAuxiliaryRigOrFactNode(CrawledNode n) =>
        n.TypeName is "ArtPartsModelResource" or "ArtPartsDataResource"
            or "EnumFactDefinition" or "EnumFactEntry"
            or "NodeConstantsResource" or "GraphAnimationManagerResource"
            or "RuntimeAnimationStateResource" or "AnimationEventPayloadSet"
        || n.TypeName.Contains("GraphProgramResource", StringComparison.Ordinal)
        || n.TypeName.Contains("AnimationSetSelector", StringComparison.Ordinal)
        || n.TypeName.StartsWith("SkeletonAnimationEvent", StringComparison.Ordinal)
        || n.TypeName.EndsWith("MoverResource", StringComparison.Ordinal)
        || n.TypeName.EndsWith("Fact", StringComparison.Ordinal)
        || n.TypeName.EndsWith("FactValue", StringComparison.Ordinal)
        || n.TypeName.EndsWith("FactConditionResource", StringComparison.Ordinal);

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
