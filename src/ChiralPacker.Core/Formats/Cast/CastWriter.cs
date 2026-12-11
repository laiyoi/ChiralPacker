using System.Numerics;
using System.Text;

namespace ChiralPacker.Core.Formats.Cast;

/// <summary>
/// Pure C# binary serializer for DTZxPorter's Cast v1 format (.cast),
/// compatible with Blender io_model_cast and Unity Cast importers.
/// </summary>
public sealed class CastNode
{
    public const uint IdRoot = 0x746F6F72;     // "root"
    public const uint IdMetadata = 0x6174656D; // "meta"
    public const uint IdModel = 0x6C646F6D;    // "modl"
    public const uint IdMesh = 0x6873656D;     // "mesh"
    public const uint IdSkeleton = 0x6C656B73; // "skel"
    public const uint IdBone = 0x656E6F62;     // "bone"
    public const uint IdMaterial = 0x6C74616D; // "matl"
    public const uint IdFile = 0x656C6966;     // "file"

    private static ulong _nextHash = 0x1000000000000001UL;

    public uint NodeId { get; }
    public ulong Hash { get; }
    public List<CastProperty> Properties { get; } = [];
    public List<CastNode> Children { get; } = [];

    public CastNode(uint nodeId, ulong? hash = null)
    {
        NodeId = nodeId;
        Hash = hash ?? Interlocked.Increment(ref _nextHash);
    }

    public CastNode AddChild(uint nodeId)
    {
        var child = new CastNode(nodeId);
        Children.Add(child);
        return child;
    }

    public void SetString(string name, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + "\0");
        Properties.Add(new CastProperty((ushort)'s', name, 1, bytes));
    }

    public void SetUInt32(string name, uint value)
    {
        Properties.Add(new CastProperty((ushort)'i', name, 1, BitConverter.GetBytes(value)));
    }

    public void SetUInt64(string name, ulong value)
    {
        Properties.Add(new CastProperty((ushort)'l', name, 1, BitConverter.GetBytes(value)));
    }

    public void SetVec3(string name, Vector3 v)
    {
        var buf = new byte[12];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), v.X);
        BitConverter.TryWriteBytes(buf.AsSpan(4, 4), v.Y);
        BitConverter.TryWriteBytes(buf.AsSpan(8, 4), v.Z);
        Properties.Add(new CastProperty((ushort)'3', name, 1, buf));
    }

    public void SetVec4(string name, Vector4 v)
    {
        var buf = new byte[16];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), v.X);
        BitConverter.TryWriteBytes(buf.AsSpan(4, 4), v.Y);
        BitConverter.TryWriteBytes(buf.AsSpan(8, 4), v.Z);
        BitConverter.TryWriteBytes(buf.AsSpan(12, 4), v.W);
        Properties.Add(new CastProperty((ushort)'4', name, 1, buf));
    }

    public void SetVec2Array(string name, float[] interleavedXy)
    {
        var count = (uint)(interleavedXy.Length / 2);
        var buf = new byte[count * 8];
        Buffer.BlockCopy(interleavedXy, 0, buf, 0, buf.Length);
        Properties.Add(new CastProperty((ushort)'2', name, count, buf));
    }

    public void SetVec3Array(string name, float[] interleavedXyz)
    {
        var count = (uint)(interleavedXyz.Length / 3);
        var buf = new byte[count * 12];
        Buffer.BlockCopy(interleavedXyz, 0, buf, 0, buf.Length);
        Properties.Add(new CastProperty((ushort)'3', name, count, buf));
    }

    public void SetUInt16Array(string name, ushort[] values)
    {
        var buf = new byte[values.Length * 2];
        Buffer.BlockCopy(values, 0, buf, 0, buf.Length);
        Properties.Add(new CastProperty((ushort)'h', name, (uint)values.Length, buf));
    }

    public void SetUInt32Array(string name, uint[] values)
    {
        var buf = new byte[values.Length * 4];
        Buffer.BlockCopy(values, 0, buf, 0, buf.Length);
        Properties.Add(new CastProperty((ushort)'i', name, (uint)values.Length, buf));
    }

    public void SetFloatArray(string name, float[] values)
    {
        var buf = new byte[values.Length * 4];
        Buffer.BlockCopy(values, 0, buf, 0, buf.Length);
        Properties.Add(new CastProperty((ushort)'f', name, (uint)values.Length, buf));
    }

    public uint ComputeByteSize()
    {
        uint size = 24; // Node header: Id(4) + Size(4) + Hash(8) + PropCount(4) + ChildCount(4)
        foreach (var p in Properties)
            size += p.ComputeByteSize();
        foreach (var c in Children)
            size += c.ComputeByteSize();
        return size;
    }

    public void WriteTo(BinaryWriter bw)
    {
        bw.Write(NodeId);
        bw.Write(ComputeByteSize());
        bw.Write(Hash);
        bw.Write((uint)Properties.Count);
        bw.Write((uint)Children.Count);

        foreach (var p in Properties)
            p.WriteTo(bw);
        foreach (var c in Children)
            c.WriteTo(bw);
    }
}

public sealed record CastProperty(ushort TypeId, string Name, uint ArrayLength, byte[] Payload)
{
    public uint ComputeByteSize()
    {
        var nameLen = Encoding.UTF8.GetByteCount(Name);
        return (uint)(8 + nameLen + Payload.Length);
    }

    public void WriteTo(BinaryWriter bw)
    {
        var nameBytes = Encoding.UTF8.GetBytes(Name);
        bw.Write(TypeId);
        bw.Write((ushort)nameBytes.Length);
        bw.Write(ArrayLength);
        bw.Write(nameBytes);
        bw.Write(Payload);
    }
}

public static class CastFileWriter
{
    private const uint CastMagic = 0x74736163; // "cast"
    private const uint CastVersion = 1;

    public static void Write(string outputPath, CastNode root)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var fs = File.Create(outputPath);
        using var bw = new BinaryWriter(fs);

        bw.Write(CastMagic);
        bw.Write(CastVersion);
        bw.Write(1u); // root count
        bw.Write(0u); // flags
        root.WriteTo(bw);
    }
}
