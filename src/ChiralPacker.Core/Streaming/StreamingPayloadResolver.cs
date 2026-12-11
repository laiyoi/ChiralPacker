using OdradekSharp.Ds2;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Streaming;

public sealed record DecodedTextureSurface(
    int Width,
    int Height,
    byte[] Data);

public sealed record ResolvedTexture(
    ObjectId ObjectId,
    string Name,
    string PixelFormat,
    string TextureType,
    string ColorSpace,
    int Width,
    int Height,
    int NumMips,
    int NumSurfaces,
    int StreamedMips,
    int EmbeddedSize,
    int StreamedSize,
    List<DecodedTextureSurface> Surfaces);

/// <summary>
/// Resolves Decima streaming binary payloads from .core.stream via <see cref="DecimaGame.ReadDataSource"/>:
/// - Texture: merges top streamed mips (standalone or via TextureSetParent + StreamingMipOffsets) with EmbeddedData
/// - Mesh: sequential 16-byte/stride-LCM aligned slices for streaming VertexArrayResource &amp; IndexArrayResource.
/// </summary>
public static class StreamingPayloadResolver
{
    public static byte[] ReadDataSourceSafe(DecimaGame game, TypedObject? dataSource)
    {
        if (dataSource is null) return [];
        if (!dataSource.Fields.TryGetValue("Length", out var lenObj) || lenObj is null) return [];
        var length = Convert.ToInt32(lenObj);
        if (length <= 0) return [];
        if (!dataSource.Fields.TryGetValue("Channel", out var chObj) || Convert.ToInt64(chObj ?? -1) == -1)
            return [];
        if (!dataSource.Fields.ContainsKey("Locator") || dataSource.Fields["Locator"] is null)
            return [];
        return game.ReadDataSource(dataSource);
    }

    public static ResolvedTexture? ResolveTexture(
        DecimaGame game,
        ObjectId texId,
        TypedObject texObj,
        Func<ObjectId, TypedObject?>? objectLoader = null)
    {
        if (texObj["Header"] is not TypedObject header || texObj["Data"] is not TypedObject data)
            return null;

        var pixelFormat = EnumName(header["PixelFormat"]);
        var textureType = EnumName(header["Type"]);
        if (string.IsNullOrEmpty(textureType)) textureType = "2D";
        var colorSpace = EnumName(header["ColorSpace"]);
        if (string.IsNullOrEmpty(colorSpace)) colorSpace = "Linear";

        var blockInfo = GetBlockInfo(pixelFormat);
        if (blockInfo is null)
            return null;

        // Top 2 bits of width/height are flags in DS2 (TextureToTextureConverter.java:32-33)
        var width = Convert.ToInt32(header["Width"]!) & 0x3FFF;
        var height = Convert.ToInt32(header["Height"]!) & 0x3FFF;
        var numMips = Convert.ToInt32(header["NumMips"]!) & 0xFF;
        var numSurfaces = Convert.ToInt32(header["NumSurfaces"]!) & 0xFFFF;
        var streamedMips = Convert.ToInt32(data["StreamedMips"] ?? 0);
        var embeddedSize = Convert.ToInt32(data["EmbeddedSize"] ?? 0);
        var streamedSize = Convert.ToInt32(data["StreamedSize"] ?? 0);
        var embeddedBytes = data["EmbeddedData"] as byte[] ?? [];

        TypedObject? textureSet = null;
        if (texObj["TextureSetParent"] is ObjectRef tsRef)
        {
            textureSet = objectLoader is not null
                ? objectLoader(tsRef.Id)
                : game.ReadObject(tsRef.Id, readSubgroups: false);
        }

        var dataSource = (textureSet is not null ? textureSet["StreamingDataSource"] : texObj["StreamingDataSource"]) as TypedObject;
        var streamedBytes = ReadDataSourceSafe(game, dataSource);
        var mipOffsets = AsInts(texObj["StreamingMipOffsets"]);

        var surfaces = new List<DecodedTextureSurface>();
        var embeddedPos = 0;
        var streamedPos = 0;

        for (var mip = 0; mip < numMips; mip++)
        {
            var mipW = Math.Max(width >> mip, blockInfo.Value.BlockWidth);
            var mipH = Math.Max(height >> mip, blockInfo.Value.BlockHeight);
            var surfaceSize = ComputeSurfaceSize(mipW, mipH, blockInfo.Value);

            var elements = textureType switch
            {
                "2DArray" or "_2DArray" => Math.Max(1, numSurfaces),
                "3D" or "_3D" => 1 << Math.Max(0, numSurfaces - mip),
                "CubeMap" => 6,
                _ => 1
            };

            for (var el = 0; el < elements; el++)
            {
                var surf = new byte[surfaceSize];
                if (mip >= streamedMips)
                {
                    var avail = Math.Min(surfaceSize, Math.Max(0, embeddedBytes.Length - embeddedPos));
                    if (avail > 0)
                        Buffer.BlockCopy(embeddedBytes, embeddedPos, surf, 0, avail);
                    embeddedPos += surfaceSize;
                }
                else if (textureSet is null)
                {
                    var avail = Math.Min(surfaceSize, Math.Max(0, streamedBytes.Length - streamedPos));
                    if (avail > 0)
                        Buffer.BlockCopy(streamedBytes, streamedPos, surf, 0, avail);
                    streamedPos += surfaceSize;
                }
                else
                {
                    var offset = mip < mipOffsets.Length ? mipOffsets[mip] : streamedPos;
                    var avail = Math.Min(surfaceSize, Math.Max(0, streamedBytes.Length - offset));
                    if (avail > 0)
                        Buffer.BlockCopy(streamedBytes, offset, surf, 0, avail);
                }
                surfaces.Add(new DecodedTextureSurface(mipW, mipH, surf));
            }
        }

        var name = texObj.Get<string>("Name") ?? $"Texture_{texId.GroupId}_{texId.ObjectIndex}";
        return new ResolvedTexture(
            ObjectId: texId,
            Name: name,
            PixelFormat: pixelFormat,
            TextureType: textureType,
            ColorSpace: colorSpace,
            Width: width,
            Height: height,
            NumMips: numMips,
            NumSurfaces: numSurfaces,
            StreamedMips: streamedMips,
            EmbeddedSize: embeddedSize,
            StreamedSize: streamedSize,
            Surfaces: surfaces);
    }

    /// <summary>Aligns buffer position to lcm(granularity, 16) matching BaseSceneConverter.java:188-202.</summary>
    public static int AlignStreamOffset(int position, int granularity)
    {
        var a = granularity;
        var b = 16;
        while (b != 0)
        {
            var t = b;
            b = a % b;
            a = t;
        }
        var target = (granularity << 4) / Math.Max(1, a);
        return ((position + target - 1) / target) * target;
    }

    public readonly record struct BlockInfo(int BlockWidth, int BlockHeight, int BytesPerBlock, bool IsCompressed);

    public static BlockInfo? GetBlockInfo(string pixelFormat) => pixelFormat switch
    {
        "R_UNORM_8" => new BlockInfo(1, 1, 1, false),
        "R_UNORM_16" or "R_FLOAT_16" => new BlockInfo(1, 1, 2, false),
        "RGBA_8888" or "RGBA_8888_REV" or "R_FLOAT_32" => new BlockInfo(1, 1, 4, false),
        "RGBA_FLOAT_16" => new BlockInfo(1, 1, 8, false),
        "BC1" or "BC4U" or "BC4S" => new BlockInfo(4, 4, 8, true),
        "BC2" or "BC3" or "BC5U" or "BC5S" or "BC6U" or "BC6S" or "BC7" => new BlockInfo(4, 4, 16, true),
        _ => null
    };

    public static int ComputeSurfaceSize(int width, int height, BlockInfo info)
    {
        var bw = (width + info.BlockWidth - 1) / info.BlockWidth;
        var bh = (height + info.BlockHeight - 1) / info.BlockHeight;
        return bw * bh * info.BytesPerBlock;
    }

    public static string EnumName(object? value) =>
        value is EnumValue ev ? ev.Name : value?.ToString() ?? "";

    private static int[] AsInts(object? value) => value switch
    {
        int[] a => a,
        IReadOnlyList<object?> l => l.Select(v => Convert.ToInt32(v ?? 0)).ToArray(),
        _ => []
    };
}
