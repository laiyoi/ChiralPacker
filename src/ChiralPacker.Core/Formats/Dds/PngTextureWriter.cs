using System.Buffers.Binary;
using System.IO.Compression;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using ChiralPacker.Core.Streaming;

namespace ChiralPacker.Core.Formats.Dds;

/// <summary>
/// Decodes top-mip Decima textures (BC1-BC7 + uncompressed) into 32-bit RGBA PNGs using zero native dependencies.
/// For 2-channel normal maps (BC5 or flagged normal slots), fills Blue channel with 128 as required by DS2 assets.
/// </summary>
public static class PngTextureWriter
{
    public static bool WriteTopMipPng(ResolvedTexture tex, string outputPath, bool isNormalMap, byte normalBlueValue = 128)
    {
        if (tex.Surfaces.Count == 0) return false;
        var top = tex.Surfaces[0];
        var rgba = DecodeToRgba(top.Data, top.Width, top.Height, tex.PixelFormat);
        if (rgba is null) return false;

        // DS2 normal maps drop the blue channel (BC5 / RG). Fill Blue = 128 and Alpha = 255.
        var applyNormalBlue = isNormalMap || tex.PixelFormat is "BC5U" or "BC5S";
        if (applyNormalBlue)
        {
            for (var i = 0; i < rgba.Length; i += 4)
            {
                rgba[i + 2] = normalBlueValue;
                rgba[i + 3] = 255;
            }
        }

        WritePngRgba32(outputPath, top.Width, top.Height, rgba);
        return true;
    }

    private static byte[]? DecodeToRgba(byte[] data, int width, int height, string pixelFormat)
    {
        var pixelCount = width * height;
        var rgba = new byte[pixelCount * 4];

        switch (pixelFormat)
        {
            case "RGBA_8888":
                Buffer.BlockCopy(data, 0, rgba, 0, Math.Min(data.Length, rgba.Length));
                return rgba;

            case "RGBA_8888_REV":
                for (var i = 0; i + 3 < Math.Min(data.Length, rgba.Length); i += 4)
                {
                    rgba[i] = data[i + 2];
                    rgba[i + 1] = data[i + 1];
                    rgba[i + 2] = data[i];
                    rgba[i + 3] = data[i + 3];
                }
                return rgba;

            case "R_UNORM_8":
                for (var p = 0; p < Math.Min(pixelCount, data.Length); p++)
                {
                    var v = data[p];
                    rgba[p * 4] = v;
                    rgba[p * 4 + 1] = v;
                    rgba[p * 4 + 2] = v;
                    rgba[p * 4 + 3] = 255;
                }
                return rgba;

            case "R_UNORM_16":
                for (var p = 0; p < pixelCount && (p * 2 + 1) < data.Length; p++)
                {
                    var v = data[p * 2 + 1]; // high byte of LE uint16
                    rgba[p * 4] = v;
                    rgba[p * 4 + 1] = v;
                    rgba[p * 4 + 2] = v;
                    rgba[p * 4 + 3] = 255;
                }
                return rgba;

            case "RGBA_FLOAT_16":
                for (var p = 0; p < pixelCount && (p * 8 + 7) < data.Length; p++)
                {
                    for (var c = 0; c < 4; c++)
                    {
                        var h = BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(p * 8 + c * 2, 2));
                        rgba[p * 4 + c] = FloatToByte((float)h);
                    }
                }
                return rgba;

            case "R_FLOAT_16":
                for (var p = 0; p < pixelCount && (p * 2 + 1) < data.Length; p++)
                {
                    var v = FloatToByte((float)BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(p * 2, 2)));
                    rgba[p * 4] = v; rgba[p * 4 + 1] = v; rgba[p * 4 + 2] = v; rgba[p * 4 + 3] = 255;
                }
                return rgba;

            case "R_FLOAT_32":
                for (var p = 0; p < pixelCount && (p * 4 + 3) < data.Length; p++)
                {
                    var v = FloatToByte(BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(p * 4, 4)));
                    rgba[p * 4] = v; rgba[p * 4 + 1] = v; rgba[p * 4 + 2] = v; rgba[p * 4 + 3] = 255;
                }
                return rgba;
        }

        var bcnFormat = pixelFormat switch
        {
            "BC1" => CompressionFormat.Bc1,
            "BC2" => CompressionFormat.Bc2,
            "BC3" => CompressionFormat.Bc3,
            "BC4U" or "BC4S" => CompressionFormat.Bc4,
            "BC5U" or "BC5S" => CompressionFormat.Bc5,
            "BC6U" => CompressionFormat.Bc6U,
            "BC6S" => CompressionFormat.Bc6S,
            "BC7" => CompressionFormat.Bc7,
            _ => (CompressionFormat?)null
        };

        if (bcnFormat is null) return null;

        var decoder = new BcDecoder();
        var colors = decoder.DecodeRaw(data, width, height, bcnFormat.Value);
        for (var p = 0; p < Math.Min(pixelCount, colors.Length); p++)
        {
            var c = colors[p];
            rgba[p * 4] = c.r;
            rgba[p * 4 + 1] = c.g;
            rgba[p * 4 + 2] = c.b;
            rgba[p * 4 + 3] = c.a;
        }
        return rgba;
    }

    private static byte FloatToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);

    private static void WritePngRgba32(string path, int width, int height, byte[] rgba)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var fs = File.Create(path);
        // PNG signature
        fs.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        // IHDR
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(fs, "IHDR"u8, ihdr);

        // IDAT (zlib-compressed scanlines with filter byte 0)
        using var idatMs = new MemoryStream();
        using (var zlib = new ZLibStream(idatMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            var stride = width * 4;
            var rowBuf = new byte[stride + 1];
            rowBuf[0] = 0; // None filter
            for (var y = 0; y < height; y++)
            {
                Buffer.BlockCopy(rgba, y * stride, rowBuf, 1, stride);
                zlib.Write(rowBuf, 0, rowBuf.Length);
            }
        }
        WriteChunk(fs, "IDAT"u8, idatMs.ToArray());

        // IEND
        WriteChunk(fs, "IEND"u8, []);
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, byte[] data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);
        s.Write(type);
        if (data.Length > 0) s.Write(data);

        var crc = ComputeCrc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        s.Write(lenBuf);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[n] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in type)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (var b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
