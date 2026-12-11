using System.Buffers.Binary;
using ChiralPacker.Core.Streaming;

namespace ChiralPacker.Core.Formats.Dds;

/// <summary>
/// Writes standard DX10 DDS files matching odradek-export-dds (DdsWriter.java).
/// </summary>
public static class DdsWriter
{
    private const uint DdsMagic = 0x20534444; // "DDS "
    private const uint DdsHeaderSize = 124;
    private const uint DdsPixelFormatSize = 32;
    private const uint DdpfFourcc = 0x4;
    private const uint FourCcDx10 = 0x30315844; // "DX10"

    private const uint DdsdCaps = 0x1;
    private const uint DdsdHeight = 0x2;
    private const uint DdsdWidth = 0x4;
    private const uint DdsdPitch = 0x8;
    private const uint DdsdPixelFormat = 0x1000;
    private const uint DdsdMipMapCount = 0x20000;
    private const uint DdsdLinearSize = 0x80000;
    private const uint DdsdDepth = 0x800000;

    private const uint DdscapsComplex = 0x8;
    private const uint DdscapsTexture = 0x1000;
    private const uint DdscapsMipmap = 0x400000;

    private const uint Ddscaps2CubemapAllFaces = 0xFE00;
    private const uint Ddscaps2Volume = 0x200000;

    public static bool Write(ResolvedTexture tex, string outputPath)
    {
        var dxgi = MapDxgiFormat(tex.PixelFormat, tex.ColorSpace);
        var blockInfo = StreamingPayloadResolver.GetBlockInfo(tex.PixelFormat);
        if (dxgi == 0 || blockInfo is null || tex.Surfaces.Count == 0)
            return false;

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var fs = File.Create(outputPath);
        using var bw = new BinaryWriter(fs);

        var is3D = tex.TextureType is "3D" or "_3D";
        var isCube = tex.TextureType == "CubeMap";
        var isArray = tex.TextureType is "2DArray" or "_2DArray";

        var flags = DdsdCaps | DdsdHeight | DdsdWidth | DdsdPixelFormat;
        if (tex.NumMips > 0) flags |= DdsdMipMapCount;
        if (is3D) flags |= DdsdDepth;
        flags |= blockInfo.Value.IsCompressed ? DdsdLinearSize : DdsdPitch;

        var pitchOrLinear = blockInfo.Value.IsCompressed
            ? StreamingPayloadResolver.ComputeSurfaceSize(tex.Width, tex.Height, blockInfo.Value)
            : tex.Width * blockInfo.Value.BytesPerBlock;

        var depth = is3D ? (1 << tex.NumSurfaces) : 1;
        var caps = DdscapsTexture;
        if (tex.NumMips > 1) caps |= DdscapsComplex | DdscapsMipmap;
        if (isCube) caps |= DdscapsComplex;

        var caps2 = isCube ? Ddscaps2CubemapAllFaces : (is3D ? Ddscaps2Volume : 0u);

        // DDS_HEADER (4 + 124 bytes)
        bw.Write(DdsMagic);
        bw.Write(DdsHeaderSize);
        bw.Write(flags);
        bw.Write((uint)tex.Height);
        bw.Write((uint)tex.Width);
        bw.Write((uint)pitchOrLinear);
        bw.Write((uint)depth);
        bw.Write((uint)tex.NumMips);
        for (var i = 0; i < 11; i++) bw.Write(0u); // dwReserved1[11]

        // DDS_PIXELFORMAT (32 bytes)
        bw.Write(DdsPixelFormatSize);
        bw.Write(DdpfFourcc);
        bw.Write(FourCcDx10);
        bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);

        bw.Write(caps);
        bw.Write(caps2);
        bw.Write(0u); // dwCaps3
        bw.Write(0u); // dwCaps4
        bw.Write(0u); // dwReserved2

        // DDS_HEADER_DXT10 (20 bytes)
        bw.Write(dxgi);
        bw.Write(is3D ? 4u : 3u); // RESOURCE_DIMENSION_TEXTURE3D / TEXTURE2D
        bw.Write(isCube ? 0x4u : 0u); // MISC_TEXTURECUBE
        bw.Write((uint)(isArray ? Math.Max(1, tex.NumSurfaces) : 1));
        bw.Write(0u); // miscFlags2

        // Surface data
        if (is3D)
        {
            foreach (var surf in tex.Surfaces)
                bw.Write(surf.Data);
        }
        else
        {
            var elements = isArray ? Math.Max(1, tex.NumSurfaces) : (isCube ? 6 : 1);
            for (var el = 0; el < elements; el++)
            {
                for (var mip = 0; mip < tex.NumMips; mip++)
                {
                    var idx = mip * elements + el;
                    if (idx < tex.Surfaces.Count)
                        bw.Write(tex.Surfaces[idx].Data);
                }
            }
        }

        return true;
    }

    public static uint MapDxgiFormat(string pixelFormat, string colorSpace)
    {
        var srgb = colorSpace.Equals("sRGB", StringComparison.OrdinalIgnoreCase);
        return pixelFormat switch
        {
            "R_UNORM_8" => 61,
            "R_UNORM_16" => 56,
            "RGBA_8888" => srgb ? 29u : 28u,
            "RGBA_8888_REV" => srgb ? 91u : 87u,
            "RGBA_FLOAT_16" => 10,
            "R_FLOAT_16" => 54,
            "R_FLOAT_32" => 41,
            "BC1" => srgb ? 72u : 71u,
            "BC2" => srgb ? 75u : 74u,
            "BC3" => srgb ? 78u : 77u,
            "BC4U" => 80,
            "BC4S" => 81,
            "BC5U" => 83,
            "BC5S" => 84,
            "BC6U" => 95,
            "BC6S" => 96,
            "BC7" => srgb ? 99u : 98u,
            _ => 0
        };
    }
}
