using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using CastNet;
using CastNet.Nodes;
using ChiralPacker.Core.Crawling;
using ChiralPacker.Core.Streaming;
using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Exporters;

public sealed record ModelExportResult(
    string? CastPath,
    int ModelsExported,
    int MeshesExported,
    int BonesExported,
    int MaterialsLinked,
    List<string> Warnings);

/// <summary>
/// Native C# Decima model/skeleton exporter to Cast v1 (.cast),
/// ported from odradek-game-ds2 (BaseSceneConverter / MeshToSceneConverter) and odradek-export-cast.
/// </summary>
public static class ModelExporter
{
    private const int EdgeAnimSkeletonTag = ('E' << 24) | ('S' << 16) | ('0' << 8) | '6';

    private sealed record MeshJob(
        ObjectId MeshId,
        string Name,
        ObjectId? SkeletonId,
        List<ObjectId> ShadingGroupIds,
        List<ObjectId> PrimitiveIds,
        TypedObject? StreamingDataSource,
        ushort[]? JointIndexList);

    public static ModelExportResult Export(
        DecimaGame game,
        CrawlResult crawl,
        TextureMaterialExportResult texMatResult,
        string outputRoot,
        string bundleName,
        bool allLods = false,
        IReadOnlyDictionary<ObjectId, string>? meshToPartName = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var neededIds = crawl.Nodes
            .Where(n => n.Category is "ModelMesh" or "Skeleton")
            .Select(n => new ObjectId(n.GroupId, n.ObjectIndex))
            .Distinct()
            .ToList();

        var loaded = BatchReadObjects(game, neededIds, ct);

        // Determine which meshes belong to LOD1+ so we only export LOD0 by default (unless allLods == true).
        // Recursively expand nested MultiMeshResource / LodMeshResource containers so LOD1+ sub-meshes
        // inside a MultiMeshResource are properly excluded while protecting any mesh shared by LOD0.
        var lod0Meshes = new HashSet<ObjectId>();
        var nonLod0Meshes = new HashSet<ObjectId>();
        if (!allLods)
        {
            foreach (var obj in loaded.Values.Where(o => o.Type.Name == "LodMeshResource"))
            {
                var runtimeMeshes = obj.GetList("RuntimeMeshes");
                for (var i = 0; i < runtimeMeshes.Count; i++)
                {
                    if (runtimeMeshes[i] is TypedObject part && part["Mesh"] is ObjectRef mr)
                    {
                        var targetSet = i == 0 ? lod0Meshes : nonLod0Meshes;
                        CollectNestedMeshIds(mr.Id, loaded, targetSet, depth: 0);
                    }
                }
            }
            nonLod0Meshes.ExceptWith(lod0Meshes);
        }

        // Collect concrete mesh jobs
        var jobs = new List<MeshJob>();
        foreach (var node in crawl.Nodes.Where(n => n.TypeName is "RegularSkinnedMeshResource" or "StaticMeshResource"))
        {
            var oid = new ObjectId(node.GroupId, node.ObjectIndex);
            if (!allLods && nonLod0Meshes.Contains(oid)) continue;
            if (!loaded.TryGetValue(oid, out var obj)) continue;

            var partPrefix = meshToPartName is not null && meshToPartName.TryGetValue(oid, out var pn) && !string.IsNullOrWhiteSpace(pn)
                ? $"{pn}_"
                : "";
            var renderTag = "";
            if (obj["DrawFlags"] is TypedObject df && df["RenderType"] is not null)
            {
                var rt = StreamingPayloadResolver.EnumName(df["RenderType"]);
                if (!string.IsNullOrEmpty(rt) && rt != "Default") renderTag = $"_{rt}";
            }

            if (node.TypeName == "RegularSkinnedMeshResource")
            {
                var skelId = obj["Skeleton"] is ObjectRef sr ? sr.Id : (ObjectId?)null;
                var sgIds = ExtractRefList(obj["ShadingGroups"]);
                var primIds = ExtractRefList(obj["Primitives"]);
                var ds = obj["StreamingDataSource"] as TypedObject;
                ushort[]? jointIndexList = null;
                if (obj["SkinnedMeshJointBindings"] is ObjectRef jbRef)
                {
                    if (!loaded.TryGetValue(jbRef.Id, out var jbObj))
                    {
                        try { jbObj = game.ReadObject(jbRef.Id, readSubgroups: false); } catch { }
                    }
                    if (jbObj is not null)
                    {
                        var rawList = jbObj.GetList("JointIndexList");
                        if (rawList.Count > 0)
                        {
                            jointIndexList = new ushort[rawList.Count];
                            for (var ji = 0; ji < rawList.Count; ji++)
                                jointIndexList[ji] = (ushort)Convert.ToInt32(rawList[ji] ?? 0);
                        }
                    }
                }
                jobs.Add(new MeshJob(oid, $"{partPrefix}{node.TypeName}_{oid.GroupId}_{oid.ObjectIndex}{renderTag}", skelId, sgIds, primIds, ds, jointIndexList));
            }
            else if (node.TypeName == "StaticMeshResource" && obj["MeshDescription"] is TypedObject desc)
            {
                var sgIds = ExtractRefList(desc["ShadingGroups"]);
                var primIds = ExtractRefList(desc["Primitives"]);
                var ds = desc["StreamingDataSource"] as TypedObject;
                jobs.Add(new MeshJob(oid, $"{partPrefix}{node.TypeName}_{oid.GroupId}_{oid.ObjectIndex}{renderTag}", null, sgIds, primIds, ds, null));
            }
        }

        if (jobs.Count == 0)
        {
            warnings.Add("No RegularSkinnedMeshResource or StaticMeshResource found to export.");
            return new ModelExportResult(null, 0, 0, 0, 0, warnings);
        }

        // Build Cast root via Cast.NET
        var root = new RootNode();
        var meta = root.AddNode<MetadataNode>();
        meta.Author = "ChiralPacker";
        meta.Software = "ChiralPacker (Decima DS2)";
        meta.UpAxis = "z";

        // Group mesh jobs by SkeletonId so meshes sharing a skeleton live under one Cast Model node
        var modelsExported = 0;
        var meshesExported = 0;
        var bonesExported = 0;
        var materialsLinked = 0;

        foreach (var skelGroup in jobs.GroupBy(j => j.SkeletonId))
        {
            ct.ThrowIfCancellationRequested();
            var modelNode = root.AddNode<ModelNode>();
            var skelId = skelGroup.Key;
            modelNode.Name = skelId.HasValue
                ? $"{bundleName}_skel_{skelId.Value.GroupId}_{skelId.Value.ObjectIndex}"
                : $"{bundleName}_static";
            modelNode.Position = Vector3.Zero;
            modelNode.Rotation = Quaternion.Identity;
            modelNode.Scale = Vector3.One;
            modelsExported++;

            if (skelId.HasValue && loaded.TryGetValue(skelId.Value, out var skelObj))
            {
                bonesExported += BuildSkeletonNode(modelNode, skelObj, warnings);
            }

            var materialNodes = new Dictionary<string, MaterialNode>();
            foreach (var job in skelGroup)
            {
                ct.ThrowIfCancellationRequested();
                var streamBytes = StreamingPayloadResolver.ReadDataSourceSafe(game, job.StreamingDataSource);
                var streamPos = 0;

                for (var pi = 0; pi < job.PrimitiveIds.Count; pi++)
                {
                    var primId = job.PrimitiveIds[pi];
                    if (!loaded.TryGetValue(primId, out var primObj))
                    {
                        warnings.Add($"Primitive {primId} missing for mesh {job.MeshId}");
                        continue;
                    }

                    if (primObj["VertexArray"] is not ObjectRef vaRef || !loaded.TryGetValue(vaRef.Id, out var vaObj) ||
                        primObj["IndexArray"] is not ObjectRef iaRef || !loaded.TryGetValue(iaRef.Id, out var iaObj))
                    {
                        warnings.Add($"VertexArray/IndexArray missing for primitive {primId}");
                        continue;
                    }

                    try
                    {
                        var meshNode = modelNode.AddNode<MeshNode>();
                        meshNode.Name = $"{job.Name}_p{pi}";

                        var startIndex = Convert.ToInt32(primObj["StartIndex"] ?? 0);
                        var endIndex = Convert.ToInt32(primObj["EndIndex"] ?? 0);

                        PopulateVertices(vaObj, streamBytes, ref streamPos, meshNode, job.JointIndexList, warnings);
                        PopulateIndices(iaObj, streamBytes, ref streamPos, startIndex, endIndex, meshNode);

                        if (pi < job.ShadingGroupIds.Count)
                        {
                            var sgKey = job.ShadingGroupIds[pi].ToString();
                            if (!materialNodes.TryGetValue(sgKey, out var matNode))
                            {
                                matNode = CreateMaterialNode(modelNode, sgKey, texMatResult);
                                materialNodes[sgKey] = matNode;
                                materialsLinked++;
                            }
                            meshNode.Material = matNode;
                        }

                        meshesExported++;
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"Failed primitive {primId} in {job.MeshId}: {ex.Message}");
                    }
                }
            }
        }

        var castPath = Path.Combine(outputRoot, "model", $"{bundleName}.cast");
        var castDir = Path.GetDirectoryName(castPath);
        if (!string.IsNullOrEmpty(castDir)) Directory.CreateDirectory(castDir);
        CastWriter.Save(castPath, root);
        var relPath = Path.GetRelativePath(outputRoot, castPath).Replace('\\', '/');

        log?.Invoke($"Model exported -> {relPath} ({modelsExported} models, {meshesExported} meshes, {bonesExported} bones, {materialsLinked} materials)");
        return new ModelExportResult(relPath, modelsExported, meshesExported, bonesExported, materialsLinked, warnings);
    }

    private static MaterialNode CreateMaterialNode(ModelNode modelNode, string sgKey, TextureMaterialExportResult texMatResult)
    {
        var matNode = modelNode.AddNode<MaterialNode>();
        if (texMatResult.MaterialsByShadingGroupId.TryGetValue(sgKey, out var matRec))
        {
            matNode.Name = matRec.Name;
            matNode.Type = "pbr";

            // Attach unpacked semantic PBR texture file nodes directly
            void AttachSlot(string castProp, string? relPath)
            {
                if (string.IsNullOrEmpty(relPath)) return;
                matNode.SetSlot(castProp, new FileNode { Path = "../" + relPath });
            }

            AttachSlot("albedo", matRec.PbrSlots.GetValueOrDefault("Color"));
            AttachSlot("normal", matRec.PbrSlots.GetValueOrDefault("Normal"));
            AttachSlot("roughness", matRec.PbrSlots.GetValueOrDefault("Roughness"));
            AttachSlot("ao", matRec.PbrSlots.GetValueOrDefault("AO"));
            AttachSlot("emissive", matRec.PbrSlots.GetValueOrDefault("Incandescence"));
        }
        else
        {
            matNode.Name = $"Material_{sgKey.Replace(':', '_')}";
            matNode.Type = "pbr";
        }
        return matNode;
    }

    private static int BuildSkeletonNode(ModelNode modelNode, TypedObject skelObj, List<string> warnings)
    {
        var joints = skelObj.GetList("Joints");
        var edgeBytes = skelObj["EdgeAnimSkeleton"] as byte[];
        if (joints.Count == 0 || edgeBytes is null || edgeBytes.Length < 48)
        {
            warnings.Add("Skeleton missing Joints or EdgeAnimSkeleton binary data.");
            return 0;
        }

        var tag = BinaryPrimitives.ReadInt32LittleEndian(edgeBytes.AsSpan(0, 4));
        if (tag != EdgeAnimSkeletonTag)
        {
            warnings.Add($"Unexpected EdgeAnimSkeleton tag: 0x{tag:X8}");
            return 0;
        }

        var numJoints = BinaryPrimitives.ReadInt16LittleEndian(edgeBytes.AsSpan(16, 2));
        var offsetBasePose = BinaryPrimitives.ReadInt32LittleEndian(edgeBytes.AsSpan(24, 4));
        var poseStart = offsetBasePose + 24;

        var skelNode = modelNode.AddNode<SkeletonNode>();
        var count = Math.Min(joints.Count, numJoints);

        for (var i = 0; i < count; i++)
        {
            if (joints[i] is not TypedObject jObj) continue;
            var name = jObj.Get<string>("Name") ?? $"bone_{i}";
            var parentIndex = Convert.ToInt32(jObj["ParentIndex"] ?? -1);

            var boneNode = skelNode.AddNode<BoneNode>();
            boneNode.Name = name;
            boneNode.ParentIndex = parentIndex;

            var off = poseStart + i * 48;
            if (off + 48 <= edgeBytes.Length)
            {
                var rx = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 0, 4));
                var ry = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 4, 4));
                var rz = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 8, 4));
                var rw = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 12, 4));
                var tx = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 16, 4));
                var ty = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 20, 4));
                var tz = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 24, 4));
                var sx = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 32, 4));
                var sy = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 36, 4));
                var sz = BinaryPrimitives.ReadSingleLittleEndian(edgeBytes.AsSpan(off + 40, 4));

                boneNode.LocalPosition = new Vector3(tx, ty, tz);
                boneNode.LocalRotation = new Quaternion(rx, ry, rz, rw);
                boneNode.Scale = new Vector3(sx, sy, sz);
            }
            else
            {
                boneNode.LocalPosition = Vector3.Zero;
                boneNode.LocalRotation = Quaternion.Identity;
                boneNode.Scale = Vector3.One;
            }
        }

        try { skelNode.CalculateWorldTransforms(); } catch { }
        return count;
    }

    private static void PopulateVertices(
        TypedObject vaObj,
        byte[] streamBytes,
        ref int streamPos,
        MeshNode meshNode,
        ushort[]? jointIndexList,
        List<string> warnings)
    {
        var count = Convert.ToInt32(vaObj["Count"] ?? 0);
        var isStreaming = vaObj["IsStreaming"] is bool b && b;
        var streams = vaObj.GetList("Streams");

        var uvLayers = new List<float[]>();
        var colorLayers = new List<uint[]>();
        var boneStreams = new List<(ushort[] Data, int Comps)>();
        var weightStreams = new List<(float[] Data, int Comps)>();

        foreach (var sObj in streams.OfType<TypedObject>())
        {
            var stride = Convert.ToInt32(sObj["Stride"] ?? 0);
            ReadOnlySpan<byte> view;
            if (isStreaming)
            {
                streamPos = StreamingPayloadResolver.AlignStreamOffset(streamPos, stride);
                var size = count * stride;
                if (streamPos + size > streamBytes.Length)
                    throw new InvalidDataException($"Streaming vertex buffer overflow ({streamPos + size} > {streamBytes.Length})");
                view = streamBytes.AsSpan(streamPos, size);
                streamPos += size;
            }
            else
            {
                var inlineData = sObj["Data"] as byte[] ?? [];
                view = inlineData.AsSpan();
            }

            foreach (var el in sObj.GetList("Elements").OfType<TypedObject>())
            {
                var offset = Convert.ToInt32(el["Offset"] ?? 0) & 0xFF;
                var comps = Convert.ToInt32(el["SlotsUsed"] ?? 0) & 0xFF;
                var storage = StreamingPayloadResolver.EnumName(el["StorageType"]);
                var semantic = StreamingPayloadResolver.EnumName(el["Element"]);

                switch (semantic)
                {
                    case "Pos":
                        meshNode.Positions = CastArrayProperty.Create<Vector3>(
                            MemoryMarshal.Cast<float, Vector3>(ReadFloatComponents(view, count, stride, offset, storage, comps, 3)));
                        break;
                    case "Normal":
                        meshNode.Normals = CastArrayProperty.Create<Vector3>(
                            MemoryMarshal.Cast<float, Vector3>(ReadFloatComponents(view, count, stride, offset, storage, comps, 3)));
                        break;
                    case "Tangent":
                        meshNode.Tangents = CastArrayProperty.Create<Vector3>(
                            MemoryMarshal.Cast<float, Vector3>(ReadFloatComponents(view, count, stride, offset, storage, comps, 3)));
                        break;
                    case "UV0" or "UV1" or "UV2" or "UV3" or "UV4" or "UV5" or "UV6":
                        var uvs = ReadFloatComponents(view, count, stride, offset, storage, comps, 2);
                        for (var i = 0; i < uvs.Length; i += 2)
                            uvs[i + 1] = 1.0f - uvs[i + 1]; // Flip V to match CastSceneExporter.java:116
                        uvLayers.Add(uvs);
                        break;
                    case "Color":
                        colorLayers.Add(ReadColorU32(view, count, stride, offset, storage, comps));
                        break;
                    case "BlendIndices" or "BlendIndices2" or "BlendIndices3":
                        boneStreams.Add((ReadUShortComponents(view, count, stride, offset, storage, comps), comps));
                        break;
                    case "BlendWeights" or "BlendWeights2" or "BlendWeights3":
                        weightStreams.Add((ReadFloatComponents(view, count, stride, offset, storage, comps, comps), comps));
                        break;
                }
            }
        }

        if (uvLayers.Count > 0)
        {
            for (var i = 0; i < uvLayers.Count; i++)
                meshNode.SetUVLayer(i, CastArrayProperty.Create<Vector2>(MemoryMarshal.Cast<float, Vector2>(uvLayers[i])));
        }

        if (colorLayers.Count > 0)
        {
            for (var i = 0; i < colorLayers.Count; i++)
                meshNode.SetColorLayer(i, CastArrayProperty.Create<uint>(colorLayers[i]));
        }

        if (boneStreams.Count > 0)
        {
            var totalBoneComps = boneStreams.Sum(x => x.Comps);
            var totalWeightComps = weightStreams.Sum(x => x.Comps);
            var hasExplicitWeights = weightStreams.Count > 0 && totalWeightComps > 0;
            var maxInf = hasExplicitWeights ? Math.Min(totalBoneComps, totalWeightComps) : totalBoneComps;
            if (maxInf > 0)
            {
                var mergedBones = new ushort[count * maxInf];
                var mergedWeights = new float[count * maxInf];
                for (var v = 0; v < count; v++)
                {
                    var dstB = v * maxInf;
                    var written = 0;
                    foreach (var (data, c) in boneStreams)
                    {
                        for (var k = 0; k < c && written < maxInf; k++)
                        {
                            var localIdx = data[v * c + k];
                            var mapped = (jointIndexList is not null && localIdx < jointIndexList.Length)
                                ? jointIndexList[localIdx]
                                : localIdx;
                            mergedBones[dstB + written++] = mapped;
                        }
                    }

                    if (hasExplicitWeights)
                    {
                        written = 0;
                        foreach (var (data, c) in weightStreams)
                        {
                            for (var k = 0; k < c && written < maxInf; k++)
                                mergedWeights[dstB + written++] = data[v * c + k];
                        }
                    }
                    else
                    {
                        // Implicit 1-bone rigid skinning (e.g. BlendIndices with SlotsUsed=1 and no BlendWeights stream)
                        mergedWeights[dstB] = 1.0f;
                    }
                }
                meshNode.MaximumWeightInfluence = maxInf;
                meshNode.WeightBones = CastArrayProperty.CreateIndices<ushort>(mergedBones);
                meshNode.WeightValues = CastArrayProperty.Create<float>(mergedWeights);
            }
        }
    }

    private static void PopulateIndices(
        TypedObject iaObj,
        byte[] streamBytes,
        ref int streamPos,
        int startIndex,
        int endIndex,
        MeshNode meshNode)
    {
        var totalCount = Convert.ToInt32(iaObj["Count"] ?? 0);
        var fmt = StreamingPayloadResolver.EnumName(iaObj["Format"]);
        if (string.IsNullOrEmpty(fmt)) fmt = "Index16";
        var stride = fmt == "Index32" ? 4 : 2;
        var isStreaming = iaObj["IsStreaming"] is bool b && b;

        ReadOnlySpan<byte> view;
        if (isStreaming)
        {
            streamPos = StreamingPayloadResolver.AlignStreamOffset(streamPos, stride);
            var size = totalCount * stride;
            if (streamPos + size > streamBytes.Length)
                throw new InvalidDataException($"Streaming index buffer overflow ({streamPos + size} > {streamBytes.Length})");
            view = streamBytes.AsSpan(streamPos, size);
            streamPos += size;
        }
        else
        {
            var inlineData = iaObj["Data"] as byte[] ?? [];
            view = inlineData.AsSpan();
        }

        var useCount = endIndex > startIndex ? (endIndex - startIndex) : totalCount;
        var indices = new uint[useCount];
        for (var i = 0; i < useCount; i++)
        {
            var off = (startIndex + i) * stride;
            indices[i] = stride == 4
                ? BinaryPrimitives.ReadUInt32LittleEndian(view.Slice(off, 4))
                : BinaryPrimitives.ReadUInt16LittleEndian(view.Slice(off, 2));
        }
        meshNode.Faces = CastArrayProperty.CreateIndices<uint>(indices);
    }

    internal static bool TryExtractPreviewPrimitive(
        TypedObject vaObj,
        TypedObject iaObj,
        byte[] streamBytes,
        ref int streamPos,
        int startIndex,
        int endIndex,
        out float[] positions,
        out float[]? normals,
        out uint[] indices)
    {
        positions = [];
        normals = null;
        indices = [];

        var count = Convert.ToInt32(vaObj["Count"] ?? 0);
        if (count <= 0) return false;
        var isStreaming = vaObj["IsStreaming"] is bool vb && vb;
        var streams = vaObj.GetList("Streams");

        foreach (var sObj in streams.OfType<TypedObject>())
        {
            var stride = Convert.ToInt32(sObj["Stride"] ?? 0);
            ReadOnlySpan<byte> view;
            if (isStreaming)
            {
                streamPos = StreamingPayloadResolver.AlignStreamOffset(streamPos, stride);
                var size = count * stride;
                if (streamPos + size > streamBytes.Length) return false;
                view = streamBytes.AsSpan(streamPos, size);
                streamPos += size;
            }
            else
            {
                var inlineData = sObj["Data"] as byte[] ?? [];
                view = inlineData.AsSpan();
            }

            foreach (var el in sObj.GetList("Elements").OfType<TypedObject>())
            {
                var offset = Convert.ToInt32(el["Offset"] ?? 0) & 0xFF;
                var comps = Convert.ToInt32(el["SlotsUsed"] ?? 0) & 0xFF;
                var storage = StreamingPayloadResolver.EnumName(el["StorageType"]);
                var semantic = StreamingPayloadResolver.EnumName(el["Element"]);
                if (semantic == "Pos")
                    positions = ReadFloatComponents(view, count, stride, offset, storage, comps, 3);
                else if (semantic == "Normal")
                    normals = ReadFloatComponents(view, count, stride, offset, storage, comps, 3);
            }
        }

        var totalCount = Convert.ToInt32(iaObj["Count"] ?? 0);
        var fmt = StreamingPayloadResolver.EnumName(iaObj["Format"]);
        if (string.IsNullOrEmpty(fmt)) fmt = "Index16";
        var iStride = fmt == "Index32" ? 4 : 2;
        var iStreaming = iaObj["IsStreaming"] is bool ib && ib;
        ReadOnlySpan<byte> iView;
        if (iStreaming)
        {
            streamPos = StreamingPayloadResolver.AlignStreamOffset(streamPos, iStride);
            var size = totalCount * iStride;
            if (streamPos + size > streamBytes.Length) return false;
            iView = streamBytes.AsSpan(streamPos, size);
            streamPos += size;
        }
        else
        {
            var inlineData = iaObj["Data"] as byte[] ?? [];
            iView = inlineData.AsSpan();
        }

        var useCount = endIndex > startIndex ? (endIndex - startIndex) : totalCount;
        if (useCount <= 0 || positions.Length == 0) return false;
        indices = new uint[useCount];
        for (var i = 0; i < useCount; i++)
        {
            var off = (startIndex + i) * iStride;
            if (off + iStride > iView.Length) return false;
            indices[i] = iStride == 4
                ? BinaryPrimitives.ReadUInt32LittleEndian(iView.Slice(off, 4))
                : BinaryPrimitives.ReadUInt16LittleEndian(iView.Slice(off, 2));
        }
        return true;
    }

    private static float[] ReadFloatComponents(ReadOnlySpan<byte> view, int count, int stride, int offset, string storage, int srcComps, int dstComps)
    {
        var output = new float[count * dstComps];
        Span<float> tmp = stackalloc float[4];

        for (var v = 0; v < count; v++)
        {
            tmp.Clear();
            var baseOff = v * stride + offset;
            ReadElementFloats(view, baseOff, storage, srcComps, tmp);
            for (var c = 0; c < dstComps; c++)
                output[v * dstComps + c] = tmp[c];
        }
        return output;
    }

    private static ushort[] ReadUShortComponents(ReadOnlySpan<byte> view, int count, int stride, int offset, string storage, int comps)
    {
        var output = new ushort[count * comps];
        for (var v = 0; v < count; v++)
        {
            var baseOff = v * stride + offset;
            for (var c = 0; c < comps; c++)
            {
                output[v * comps + c] = storage switch
                {
                    "UnsignedByte" => view[baseOff + c],
                    "UnsignedShort" => BinaryPrimitives.ReadUInt16LittleEndian(view.Slice(baseOff + c * 2, 2)),
                    "SignedShort" => (ushort)BinaryPrimitives.ReadInt16LittleEndian(view.Slice(baseOff + c * 2, 2)),
                    _ => view[baseOff + c]
                };
            }
        }
        return output;
    }

    private static uint[] ReadColorU32(ReadOnlySpan<byte> view, int count, int stride, int offset, string storage, int comps)
    {
        var output = new uint[count];
        Span<float> tmp = stackalloc float[4];
        for (var v = 0; v < count; v++)
        {
            tmp[0] = tmp[1] = tmp[2] = 0; tmp[3] = 1f;
            ReadElementFloats(view, v * stride + offset, storage, comps, tmp);
            uint r = (byte)Math.Clamp((int)MathF.Round(tmp[0] * 255f), 0, 255);
            uint g = (byte)Math.Clamp((int)MathF.Round(tmp[1] * 255f), 0, 255);
            uint b = (byte)Math.Clamp((int)MathF.Round(tmp[2] * 255f), 0, 255);
            uint a = (byte)Math.Clamp((int)MathF.Round(tmp[3] * 255f), 0, 255);
            output[v] = r | (g << 8) | (b << 16) | (a << 24);
        }
        return output;
    }

    private static void ReadElementFloats(ReadOnlySpan<byte> view, int baseOff, string storage, int comps, Span<float> dst)
    {
        if (storage is "X10Y10Z10W2Normalized" or "X10Y10Z10W2UNorm")
        {
            var packed = BinaryPrimitives.ReadUInt32LittleEndian(view.Slice(baseOff, 4));
            if (storage == "X10Y10Z10W2UNorm")
            {
                dst[0] = (packed & 0x3FFu) / 1023f;
                dst[1] = ((packed >> 10) & 0x3FFu) / 1023f;
                dst[2] = ((packed >> 20) & 0x3FFu) / 1023f;
                dst[3] = ((packed >> 30) & 0x3u) / 3f;
            }
            else
            {
                dst[0] = SignExtend10(packed & 0x3FFu) / 511f;
                dst[1] = SignExtend10((packed >> 10) & 0x3FFu) / 511f;
                dst[2] = SignExtend10((packed >> 20) & 0x3FFu) / 511f;
                dst[3] = SignExtend2((packed >> 30) & 0x3u);
            }
            return;
        }

        for (var c = 0; c < Math.Min(comps, 4); c++)
        {
            dst[c] = storage switch
            {
                "Float" => BinaryPrimitives.ReadSingleLittleEndian(view.Slice(baseOff + c * 4, 4)),
                "HalfFloat" => (float)BinaryPrimitives.ReadHalfLittleEndian(view.Slice(baseOff + c * 2, 2)),
                "UnsignedByte" => view[baseOff + c],
                "UnsignedByteNormalized" => view[baseOff + c] / 255f,
                "SignedShort" => BinaryPrimitives.ReadInt16LittleEndian(view.Slice(baseOff + c * 2, 2)),
                "SignedShortNormalized" => Math.Max(-1f, BinaryPrimitives.ReadInt16LittleEndian(view.Slice(baseOff + c * 2, 2)) / 32767f),
                "UnsignedShort" => BinaryPrimitives.ReadUInt16LittleEndian(view.Slice(baseOff + c * 2, 2)),
                "UnsignedShortNormalized" => BinaryPrimitives.ReadUInt16LittleEndian(view.Slice(baseOff + c * 2, 2)) / 65535f,
                _ => 0f
            };
        }
    }

    private static int SignExtend10(uint v) => (v & 0x200u) != 0 ? (int)(v | 0xFFFFFC00u) : (int)v;
    private static float SignExtend2(uint v) => v switch { 0 => 0f, 1 => 1f, 2 => -1f, _ => -1f };

    private static void CollectNestedMeshIds(ObjectId id, Dictionary<ObjectId, TypedObject> loaded, HashSet<ObjectId> output, int depth)
    {
        if (depth > 6 || !output.Add(id)) return;
        if (!loaded.TryGetValue(id, out var obj)) return;

        if (obj.Type.Name == "MultiMeshResource")
        {
            foreach (var item in obj.GetList("Meshes"))
                if (item is ObjectRef mr)
                    CollectNestedMeshIds(mr.Id, loaded, output, depth + 1);
        }
        else if (obj.Type.Name == "LodMeshResource")
        {
            foreach (var rm in obj.GetList("RuntimeMeshes").OfType<TypedObject>())
                if (rm["Mesh"] is ObjectRef mr)
                    CollectNestedMeshIds(mr.Id, loaded, output, depth + 1);
        }
    }

    private static List<ObjectId> ExtractRefList(object? value)
    {
        var list = new List<ObjectId>();
        if (value is IReadOnlyList<object?> items)
        {
            foreach (var item in items)
                if (item is ObjectRef r) list.Add(r.Id);
        }
        return list;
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
}
