using System.Numerics;
using System.Runtime.InteropServices;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Streaming;
using OdradekSharp.Ds2;
using OdradekSharp.Export;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Exporters;

public sealed record PreviewComponentItem(string Id, string TypeName);

public sealed record EntityPreviewInfo(
    string Id,
    string TypeName,
    string? ObjectUuid,
    int ComponentCount,
    string? ConstantUpdate,
    string? UpdateFrequency,
    List<PreviewComponentItem> Components,
    List<string> ArtPartsDataIds,
    List<string> SkeletonIds,
    List<ModelPartInfo> ModelParts,
    string RawJson,
    bool RawJsonTruncated);

public sealed record PreviewMeshPart(
    string Name,
    string MeshId,
    string? PartId,
    bool HiddenByDefault,
    int VertexCount,
    int TriangleCount,
    string PositionsBase64,
    string NormalsBase64,
    string IndicesBase64);

public sealed record Model3DPreview(
    string RootId,
    int TotalParts,
    int TotalVertices,
    int TotalTriangles,
    float[] BoundsMin,
    float[] BoundsMax,
    List<PreviewMeshPart> Parts,
    List<string> Warnings);

/// <summary>
/// Generic, fast in-memory Entity inspector &amp; LOD0 3D mesh preview extractor for the Web GUI.
/// Works on any EntityResource, ArtPartsDataResource, ArtPartsModelResource, SkinnedModelResource,
/// ModelPartResource, LodMeshResource, RegularSkinnedMeshResource, or StaticMeshResource.
/// </summary>
public static class EntityPreviewService
{
    public static EntityPreviewInfo InspectEntity(DecimaGame game, ObjectId rootId)
    {
        var groupCache = new Dictionary<int, IReadOnlyList<TypedObject>>();

        TypedObject? ReadObj(ObjectId id)
        {
            if (!game.Graph.TryGroup(id.GroupId, out _)) return null;
            if (!groupCache.TryGetValue(id.GroupId, out var objs))
            {
                objs = game.ReadGroup(id.GroupId, readSubgroups: false);
                groupCache[id.GroupId] = objs;
            }
            var valid = Math.Min(game.ValidObjectCount(id.GroupId), objs.Count);
            return (id.ObjectIndex >= 0 && id.ObjectIndex < valid) ? objs[id.ObjectIndex] : null;
        }

        var rootObj = ReadObj(rootId)
            ?? throw new KeyNotFoundException($"Object {rootId} not found in packfiles.");

        var components = new List<PreviewComponentItem>();
        var artPartsDataIds = new HashSet<string>(StringComparer.Ordinal);
        var skeletonIds = new HashSet<string>(StringComparer.Ordinal);

        if (rootObj["EntityComponentResources"] is IReadOnlyList<object?> compList)
        {
            foreach (var item in compList)
            {
                if (item is ObjectRef r)
                {
                    var co = ReadObj(r.Id);
                    var ct = co?.Type.Name ?? "(unresolved)";
                    components.Add(new PreviewComponentItem(r.Id.ToString(), ct));
                    if (co is not null)
                    {
                        if (ct == "ArtPartsDataResource") artPartsDataIds.Add(r.Id.ToString());
                        if (co["ArtPartsDataResource"] is ObjectRef ap) artPartsDataIds.Add(ap.Id.ToString());
                        if (co["Skeleton"] is ObjectRef sk) skeletonIds.Add(sk.Id.ToString());
                    }
                }
            }
        }
        else if (rootObj.Type.Name == "ArtPartsDataResource")
        {
            artPartsDataIds.Add(rootId.ToString());
        }

        var parts = ModelPartFinder.ListParts(game, [rootId]);

        var rawJson = JsonExporter.Export(rootObj);
        var truncated = false;
        if (rawJson.Length > 180_000)
        {
            rawJson = rawJson[..180_000] + "\n... (truncated for preview)";
            truncated = true;
        }

        string? uuid = null;
        if (rootObj["ObjectUUID"] is TypedObject uo)
        {
            var bytes = new byte[16];
            var ok = true;
            for (var i = 0; i < 16; i++)
            {
                if (uo[$"Data{i}"] is sbyte sb) bytes[i] = unchecked((byte)sb);
                else if (uo[$"Data{i}"] is byte b) bytes[i] = b;
                else { ok = false; break; }
            }
            if (ok)
                uuid = new Guid(
                    BitConverter.ToUInt32(bytes, 0), BitConverter.ToUInt16(bytes, 4), BitConverter.ToUInt16(bytes, 6),
                    bytes[8], bytes[9], bytes[10], bytes[11], bytes[12], bytes[13], bytes[14], bytes[15]).ToString();
        }

        return new EntityPreviewInfo(
            Id: rootId.ToString(),
            TypeName: rootObj.Type.Name,
            ObjectUuid: uuid,
            ComponentCount: components.Count,
            ConstantUpdate: rootObj["ConstantUpdate"] is not null ? StreamingPayloadResolver.EnumName(rootObj["ConstantUpdate"]) : null,
            UpdateFrequency: rootObj["UpdateFrequency"] is not null ? StreamingPayloadResolver.EnumName(rootObj["UpdateFrequency"]) : null,
            Components: components,
            ArtPartsDataIds: artPartsDataIds.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            SkeletonIds: skeletonIds.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            ModelParts: parts,
            RawJson: rawJson,
            RawJsonTruncated: truncated);
    }

    public static Model3DPreview Extract3DPreview(DecimaGame game, ObjectId rootId, int maxMeshes = 96)
    {
        var warnings = new List<string>();
        var groupCache = new Dictionary<int, IReadOnlyList<TypedObject>>();

        TypedObject? ReadObj(ObjectId id)
        {
            if (!game.Graph.TryGroup(id.GroupId, out _)) return null;
            if (!groupCache.TryGetValue(id.GroupId, out var objs))
            {
                objs = game.ReadGroup(id.GroupId, readSubgroups: false);
                groupCache[id.GroupId] = objs;
            }
            var valid = Math.Min(game.ValidObjectCount(id.GroupId), objs.Count);
            return (id.ObjectIndex >= 0 && id.ObjectIndex < valid) ? objs[id.ObjectIndex] : null;
        }

        // Collect LOD0 mesh resources structurally from rootId (skipping LOD1+ and heavy non-model branches)
        var visited = new HashSet<ObjectId> { rootId };
        var queue = new Queue<(ObjectId Id, int Depth, string? PartId, string? PartLabel, bool Hidden)>();
        queue.Enqueue((rootId, 0, null, null, false));

        var meshJobs = new List<(ObjectId MeshId, string? PartId, string? PartLabel, bool Hidden)>();
        var seenMeshes = new HashSet<ObjectId>();

        while (queue.Count > 0 && meshJobs.Count < maxMeshes)
        {
            var (curId, depth, partId, partLabel, hidden) = queue.Dequeue();
            var obj = ReadObj(curId);
            if (obj is null) continue;
            var tName = obj.Type.Name;

            if (tName is "RegularSkinnedMeshResource" or "StaticMeshResource")
            {
                if (seenMeshes.Add(curId))
                    meshJobs.Add((curId, partId, partLabel, hidden));
                continue;
            }

            if (tName == "LodMeshResource")
            {
                // Only take LOD0 (index 0) for fast crisp preview
                var runtimeMeshes = obj.GetList("RuntimeMeshes");
                if (runtimeMeshes.Count > 0 && runtimeMeshes[0] is TypedObject rm && rm["Mesh"] is ObjectRef mr && visited.Add(mr.Id))
                    queue.Enqueue((mr.Id, depth + 1, partId, partLabel, hidden));
                continue;
            }

            if (tName == "MultiMeshResource")
            {
                var mmRefs = new HashSet<ObjectId>();
                CollectRefs(obj, mmRefs);
                foreach (var mr in mmRefs)
                {
                    if (visited.Add(mr))
                        queue.Enqueue((mr, depth + 1, partId, partLabel, hidden));
                }
                continue;
            }

            if (tName == "ModelPartResource" || tName.EndsWith("ModelPartResource", StringComparison.Ordinal))
            {
                var pHidden = hidden || (obj["IsHideAndDisableDefault"] is true);
                var pId = curId.ToString();
                if (obj["MeshResource"] is ObjectRef mr && visited.Add(mr.Id))
                    queue.Enqueue((mr.Id, depth + 1, pId, partLabel, pHidden));
                if (obj["ChildModelPartResources"] is IReadOnlyList<object?> children)
                {
                    foreach (var c in children)
                    {
                        if (c is ObjectRef cr && visited.Add(cr.Id))
                            queue.Enqueue((cr.Id, depth + 1, pId, partLabel, pHidden));
                    }
                }
                continue;
            }

            if (depth >= 8) continue;

            // Only traverse model-bearing structural types
            var follow = depth == 0 ||
                tName.EndsWith("EntityResource", StringComparison.Ordinal) ||
                tName.Contains("ModelResource", StringComparison.Ordinal) ||
                tName.Contains("ArtParts", StringComparison.Ordinal) ||
                tName.Contains("SkinnedModel", StringComparison.Ordinal);

            if (!follow) continue;

            var refs = new HashSet<ObjectId>();
            CollectRefs(obj, refs);
            foreach (var r in refs)
            {
                if (visited.Add(r))
                    queue.Enqueue((r, depth + 1, partId, partLabel, hidden));
            }
        }

        // Also enrich ModelPart labels if we found parts
        var partNames = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var pi in ModelPartFinder.ListParts(game, [rootId]))
            {
                if (pi.PrimaryNames.Count > 0)
                    partNames[pi.PartId] = pi.PrimaryNames[0];
            }
        }
        catch { }

        var partsOut = new List<PreviewMeshPart>();
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        var totalVerts = 0;
        var totalTris = 0;

        // Read primitives, VertexArrays & IndexArrays with collectPayload=true (needed for inline vertex/index buffers)
        var primNeeded = new HashSet<ObjectId>();
        foreach (var (meshId, _, _, _) in meshJobs)
        {
            var meshObj = ReadObj(meshId);
            if (meshObj is null) continue;
            var pids = meshObj.Type.Name == "RegularSkinnedMeshResource"
                ? ExtractRefList(meshObj["Primitives"])
                : (meshObj.Type.Name == "StaticMeshResource" && meshObj["MeshDescription"] is TypedObject d0 ? ExtractRefList(d0["Primitives"]) : []);
            foreach (var p in pids)
            {
                primNeeded.Add(p);
                var po = ReadObj(p);
                if (po?["VertexArray"] is ObjectRef va) primNeeded.Add(va.Id);
                if (po?["IndexArray"] is ObjectRef ia) primNeeded.Add(ia.Id);
            }
        }
        var payloadObjs = new Dictionary<ObjectId, TypedObject>();
        foreach (var grp in primNeeded.GroupBy(id => id.GroupId))
        {
            var wanted = grp.Select(id => id.ObjectIndex).ToHashSet();
            var objs = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
            var valid = Math.Min(game.ValidObjectCount(grp.Key), objs.Count);
            foreach (var id in grp)
                if (id.ObjectIndex < valid) payloadObjs[id] = objs[id.ObjectIndex];
        }

        foreach (var (meshId, partId, _, hidden) in meshJobs)
        {
            var meshObj = ReadObj(meshId);
            if (meshObj is null) continue;

            List<ObjectId> primIds;
            TypedObject? ds;
            if (meshObj.Type.Name == "RegularSkinnedMeshResource")
            {
                primIds = ExtractRefList(meshObj["Primitives"]);
                ds = meshObj["StreamingDataSource"] as TypedObject;
            }
            else if (meshObj.Type.Name == "StaticMeshResource" && meshObj["MeshDescription"] is TypedObject desc)
            {
                primIds = ExtractRefList(desc["Primitives"]);
                ds = desc["StreamingDataSource"] as TypedObject;
            }
            else continue;

            var streamBytes = StreamingPayloadResolver.ReadDataSourceSafe(game, ds);
            var streamPos = 0;

            for (var pi = 0; pi < primIds.Count; pi++)
            {
                if (!payloadObjs.TryGetValue(primIds[pi], out var primObj)) continue;
                if (primObj["VertexArray"] is not ObjectRef vaRef || primObj["IndexArray"] is not ObjectRef iaRef) continue;
                if (!payloadObjs.TryGetValue(vaRef.Id, out var vaObj) || !payloadObjs.TryGetValue(iaRef.Id, out var iaObj)) continue;

                var startIdx = Convert.ToInt32(primObj["StartIndex"] ?? 0);
                var endIdx = Convert.ToInt32(primObj["EndIndex"] ?? 0);

                if (!ModelExporter.TryExtractPreviewPrimitive(vaObj, iaObj, streamBytes, ref streamPos, startIdx, endIdx,
                        out var pos, out var norm, out var idx))
                {
                    warnings.Add($"Skipped primitive {primIds[pi]} of {meshId}");
                    continue;
                }

                if (norm is null || norm.Length != pos.Length)
                    norm = ComputeVertexNormals(pos, idx);

                for (var i = 0; i + 2 < pos.Length; i += 3)
                {
                    var v = new Vector3(pos[i], pos[i + 1], pos[i + 2]);
                    if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) continue;
                    min = Vector3.Min(min, v);
                    max = Vector3.Max(max, v);
                }

                var label = partId is not null && partNames.TryGetValue(partId, out var pn)
                    ? $"{pn} ({partId})_p{pi}"
                    : (partId is not null ? $"Part_{partId}_p{pi}" : $"{meshId}_p{pi}");

                var vCount = pos.Length / 3;
                var tCount = idx.Length / 3;
                totalVerts += vCount;
                totalTris += tCount;

                partsOut.Add(new PreviewMeshPart(
                    Name: label,
                    MeshId: meshId.ToString(),
                    PartId: partId,
                    HiddenByDefault: hidden,
                    VertexCount: vCount,
                    TriangleCount: tCount,
                    PositionsBase64: Convert.ToBase64String(MemoryMarshal.AsBytes(pos.AsSpan())),
                    NormalsBase64: Convert.ToBase64String(MemoryMarshal.AsBytes(norm.AsSpan())),
                    IndicesBase64: Convert.ToBase64String(MemoryMarshal.AsBytes(idx.AsSpan()))));
            }
        }

        if (!float.IsFinite(min.X)) { min = Vector3.Zero; max = Vector3.One; }

        return new Model3DPreview(
            RootId: rootId.ToString(),
            TotalParts: partsOut.Count,
            TotalVertices: totalVerts,
            TotalTriangles: totalTris,
            BoundsMin: [min.X, min.Y, min.Z],
            BoundsMax: [max.X, max.Y, max.Z],
            Parts: partsOut,
            Warnings: warnings);
    }

    private static float[] ComputeVertexNormals(float[] pos, uint[] idx)
    {
        var norm = new float[pos.Length];
        var vCount = pos.Length / 3;
        for (var i = 0; i + 2 < idx.Length; i += 3)
        {
            int i0 = (int)idx[i], i1 = (int)idx[i + 1], i2 = (int)idx[i + 2];
            if (i0 >= vCount || i1 >= vCount || i2 >= vCount) continue;
            var p0 = new Vector3(pos[i0 * 3], pos[i0 * 3 + 1], pos[i0 * 3 + 2]);
            var p1 = new Vector3(pos[i1 * 3], pos[i1 * 3 + 1], pos[i1 * 3 + 2]);
            var p2 = new Vector3(pos[i2 * 3], pos[i2 * 3 + 1], pos[i2 * 3 + 2]);
            var n = Vector3.Cross(p1 - p0, p2 - p0);
            foreach (var vi in new[] { i0, i1, i2 })
            {
                norm[vi * 3] += n.X;
                norm[vi * 3 + 1] += n.Y;
                norm[vi * 3 + 2] += n.Z;
            }
        }
        for (var v = 0; v < vCount; v++)
        {
            var n = new Vector3(norm[v * 3], norm[v * 3 + 1], norm[v * 3 + 2]);
            var len = n.Length();
            if (len > 1e-6f) n /= len;
            else n = Vector3.UnitY;
            norm[v * 3] = n.X;
            norm[v * 3 + 1] = n.Y;
            norm[v * 3 + 2] = n.Z;
        }
        return norm;
    }

    private static List<ObjectId> ExtractRefList(object? val)
    {
        var list = new List<ObjectId>();
        if (val is IReadOnlyList<object?> arr)
        {
            foreach (var item in arr)
            {
                if (item is ObjectRef r) list.Add(r.Id);
            }
        }
        return list;
    }

    private static void CollectRefs(object? value, HashSet<ObjectId> refs)
    {
        if (value is null) return;
        if (value is ObjectRef r) { refs.Add(r.Id); return; }
        if (value is TypedObject to)
        {
            foreach (var kv in to.Fields)
                CollectRefs(kv.Value, refs);
            return;
        }
        if (value is IReadOnlyList<object?> list)
        {
            for (var i = 0; i < list.Count; i++)
                CollectRefs(list[i], refs);
        }
    }
}
