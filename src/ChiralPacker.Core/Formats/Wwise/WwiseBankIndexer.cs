using System.Buffers.Binary;
using System.Text;
using ChiralPacker.Core.Streaming;
using OdradekSharp.Ds2;
using OdradekSharp.Io;
using OdradekSharp.Rtti;

namespace ChiralPacker.Core.Formats.Wwise;

public enum BusDeviceKind
{
    Unknown,
    System,
    WwiseMotion,
    NoOutput
}

public sealed record EmbeddedWemEntry(uint MediaId, ObjectId BankObjectId, uint BankId, int DataOffset, int Size);
public sealed record HircEventEntry(uint Id, uint BankId, ObjectId BankObjectId, List<uint> ActionIds);
public sealed record HircActionEntry(uint Id, uint BankId, ushort ActionType, uint ReferenceId);
public sealed record HircSoundEntry(uint Id, uint BankId, uint PluginId, byte StreamType, uint SourceId, uint OverrideBusId, uint DirectParentId);
public sealed record HircContainerEntry(uint Id, byte HircType, string TypeName, uint BankId, uint OverrideBusId, uint DirectParentId);
public sealed record HircBusEntry(uint Id, uint OverrideBusId, uint DeviceSharesetId);

public sealed record BusResolution(
    BusDeviceKind DeviceKind,
    uint? RootBusId,
    uint? AudioDeviceFxId,
    List<uint> BusChain);

/// <summary>
/// Lightweight Wwise v150 SoundBank indexer for DS2:
/// - Indexes Events, Actions, Sounds, Containers, DIDX/DATA embedded WEMs
/// - Parses CAkBus (0x08) and CAkAudioDevice (0x16) from Init/banks to deterministically classify
///   System (0x00AE0007) vs Wwise Motion / DualSense Haptics (0x01FB0007) vs No Output (0x00B50007).
/// </summary>
public sealed class WwiseBankIndexer
{
    public const uint FxIdSystem = 0x00AE0007;
    public const uint FxIdNoOutput = 0x00B50007;
    public const uint FxIdWwiseMotion = 0x01FB0007;

    public Dictionary<uint, List<HircEventEntry>> EventsById { get; } = [];
    public Dictionary<uint, HircActionEntry> ActionsById { get; } = [];
    public Dictionary<uint, HircSoundEntry> SoundsById { get; } = [];
    public Dictionary<uint, HircContainerEntry> ContainersById { get; } = [];
    public Dictionary<uint, List<uint>> ChildrenByParentId { get; } = [];
    public Dictionary<uint, HircBusEntry> BusesById { get; } = [];
    public Dictionary<uint, uint> AudioDeviceFxById { get; } = [];

    public Dictionary<uint, EmbeddedWemEntry> EmbeddedWemsByMediaId { get; } = [];
    public Dictionary<uint, byte[]> BankDataByBankId { get; } = [];
    public Dictionary<uint, ObjectId> BankObjIdByBankId { get; } = [];
    public Dictionary<uint, ObjectId> ExternalWemObjByMediaId { get; } = [];
    public ObjectId? InitBankObjectId { get; private set; }
    public uint? InitBankId { get; private set; }

    public static WwiseBankIndexer LoadAllBanks(DecimaGame game, Action<string>? log = null, CancellationToken ct = default)
    {
        var indexer = new WwiseBankIndexer();
        var bankRefs = game.FindObjects("WwiseBankResource", includeDerived: false).ToList();
        log?.Invoke($"Indexing {bankRefs.Count} WwiseBankResource objects (HIRC + Bus/AudioDevice + DIDX)...");

        foreach (var grp in bankRefs.GroupBy(b => b.Id.GroupId).OrderBy(g => g.Key))
        {
            ct.ThrowIfCancellationRequested();
            var wanted = grp.Select(b => b.Id.ObjectIndex).ToHashSet();
            var objects = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
            var valid = game.ValidObjectCount(grp.Key);

            foreach (var (bankObjId, _) in grp)
            {
                if (bankObjId.ObjectIndex >= valid || bankObjId.ObjectIndex >= objects.Count) continue;
                var bankObj = objects[bankObjId.ObjectIndex];
                if (bankObj["BankData"] is not byte[] data || data.Length < 16) continue;

                if (bankObj["WemIDs"] is int[] wemIds && bankObj["Wems"] is IReadOnlyList<object?> wemList)
                {
                    var count = Math.Min(wemIds.Length, wemList.Count);
                    for (var i = 0; i < count; i++)
                    {
                        if (wemList[i] is ObjectRef wr)
                            indexer.ExternalWemObjByMediaId.TryAdd(unchecked((uint)wemIds[i]), wr.Id);
                    }
                }

                indexer.ParseBank(bankObjId, data);
            }
        }

        log?.Invoke($"Indexed {indexer.BankDataByBankId.Count} banks: " +
                    $"{indexer.EventsById.Count} events, {indexer.SoundsById.Count} sounds, " +
                    $"{indexer.BusesById.Count} buses, {indexer.AudioDeviceFxById.Count} audio devices, " +
                    $"{indexer.EmbeddedWemsByMediaId.Count} embedded WEMs.");
        return indexer;
    }

    public BusResolution ClassifySoundBus(uint soundHircId)
    {
        uint busId = 0;
        var cur = soundHircId;
        var visitedNodes = new HashSet<uint>();

        while (cur != 0 && visitedNodes.Add(cur))
        {
            if (SoundsById.TryGetValue(cur, out var snd))
            {
                if (snd.OverrideBusId != 0) { busId = snd.OverrideBusId; break; }
                cur = snd.DirectParentId;
            }
            else if (ContainersById.TryGetValue(cur, out var cntr))
            {
                if (cntr.OverrideBusId != 0) { busId = cntr.OverrideBusId; break; }
                cur = cntr.DirectParentId;
            }
            else
            {
                break;
            }
        }

        if (busId == 0)
            return new BusResolution(BusDeviceKind.Unknown, null, null, []);

        var chain = new List<uint>();
        var visitedBuses = new HashSet<uint>();
        uint rootBus = busId;
        uint devShareset = 0;

        while (busId != 0 && visitedBuses.Add(busId))
        {
            chain.Add(busId);
            rootBus = busId;
            if (!BusesById.TryGetValue(busId, out var bus)) break;
            if (bus.OverrideBusId == 0)
            {
                devShareset = bus.DeviceSharesetId;
                break;
            }
            busId = bus.OverrideBusId;
        }

        uint? fxId = devShareset != 0 && AudioDeviceFxById.TryGetValue(devShareset, out var fx) ? fx : null;
        var kind = fxId switch
        {
            FxIdWwiseMotion => BusDeviceKind.WwiseMotion,
            FxIdNoOutput => BusDeviceKind.NoOutput,
            FxIdSystem => BusDeviceKind.System,
            _ => BusDeviceKind.Unknown
        };

        return new BusResolution(kind, rootBus, fxId, chain);
    }

    public HashSet<uint> FindBanksForEvents(IEnumerable<uint> eventIds)
    {
        var bankIds = new HashSet<uint>();
        foreach (var eid in eventIds)
        {
            if (EventsById.TryGetValue(eid, out var list))
            {
                foreach (var ev in list)
                    bankIds.Add(ev.BankId);
            }
        }
        return bankIds;
    }

    public List<uint> ResolveEventLeafMediaIds(uint eventId)
    {
        var mediaIds = new HashSet<uint>();
        if (!EventsById.TryGetValue(eventId, out var evList)) return [];

        var visited = new HashSet<uint>();
        foreach (var ev in evList)
        {
            foreach (var actId in ev.ActionIds)
            {
                if (!ActionsById.TryGetValue(actId, out var act)) continue;
                if ((act.ActionType & 0xFF00) == 0x0400) // Play
                    WalkLeafMediaIds(act.ReferenceId, visited, mediaIds);
            }
        }
        return mediaIds.ToList();
    }

    private void WalkLeafMediaIds(uint nodeId, HashSet<uint> visited, HashSet<uint> mediaIds)
    {
        if (nodeId == 0 || !visited.Add(nodeId)) return;
        if (SoundsById.TryGetValue(nodeId, out var snd))
        {
            if (snd.SourceId != 0) mediaIds.Add(snd.SourceId);
            return;
        }
        if (ChildrenByParentId.TryGetValue(nodeId, out var kids))
        {
            foreach (var kid in kids)
                WalkLeafMediaIds(kid, visited, mediaIds);
        }
    }

    public void IndexLooseWemsForIds(DecimaGame game, IEnumerable<uint> neededMediaIds, Action<string>? log = null, CancellationToken ct = default)
    {
        var missing = neededMediaIds
            .Where(id => id != 0 && !EmbeddedWemsByMediaId.ContainsKey(id) && !ExternalWemObjByMediaId.ContainsKey(id))
            .ToHashSet();
        if (missing.Count == 0) return;

        log?.Invoke($"Scanning WwiseWemResource objects for {missing.Count} streaming WEM ID(s)...");
        var wemObjs = game.FindObjects("WwiseWemResource", includeDerived: true).ToList();

        foreach (var grp in wemObjs.GroupBy(x => x.Id.GroupId).OrderBy(g => g.Key))
        {
            ct.ThrowIfCancellationRequested();
            if (missing.Count == 0) break;
            var wanted = grp.Select(x => x.Id.ObjectIndex).ToHashSet();
            var objects = game.ReadGroupFiltered(grp.Key, wanted, readSubgroups: false, collectPayload: true);
            var valid = game.ValidObjectCount(grp.Key);

            foreach (var (id, _) in grp)
            {
                if (id.ObjectIndex >= valid || id.ObjectIndex >= objects.Count) continue;
                var obj = objects[id.ObjectIndex];
                if (obj["WemID"] is int wid)
                {
                    var uwid = unchecked((uint)wid);
                    if (missing.Remove(uwid))
                        ExternalWemObjByMediaId[uwid] = id;
                }
            }
        }
    }

    public bool TryExtractWemBytes(DecimaGame game, uint mediaId, out byte[] bytes, out string sourceDesc)
    {
        if (EmbeddedWemsByMediaId.TryGetValue(mediaId, out var emb) &&
            BankDataByBankId.TryGetValue(emb.BankId, out var bankBytes) &&
            emb.DataOffset >= 0 && emb.Size > 0 && emb.DataOffset + emb.Size <= bankBytes.Length)
        {
            bytes = new byte[emb.Size];
            Buffer.BlockCopy(bankBytes, emb.DataOffset, bytes, 0, emb.Size);
            sourceDesc = $"embedded:{emb.BankObjectId}@{emb.DataOffset}+{emb.Size}";
            return true;
        }

        if (ExternalWemObjByMediaId.TryGetValue(mediaId, out var wemObjId))
        {
            var obj = game.ReadObject(wemObjId, readSubgroups: false);
            if (obj["WemData"] is byte[] inline && inline.Length > 0)
            {
                bytes = inline;
                sourceDesc = $"inline:{wemObjId}(len={inline.Length})";
                return true;
            }
            if (obj["StreamingDataSource"] is TypedObject sds)
            {
                var dsBytes = StreamingPayloadResolver.ReadDataSourceSafe(game, sds);
                if (dsBytes.Length > 0)
                {
                    bytes = dsBytes;
                    sourceDesc = $"stream_locator:{wemObjId}(len={dsBytes.Length})";
                    return true;
                }
                var loc = sds.Get<string>("Location");
                var off = sds["Offset"] is long l ? l : (sds["Offset"] is int ii ? ii : 0L);
                var len = sds["Length"] is int li ? li : (sds["Length"] is long ll ? (int)ll : 0);
                if (!string.IsNullOrEmpty(loc) && len > 0)
                {
                    var resolved = StreamingGraph.ResolveGamePath(game.Root, loc);
                    if (File.Exists(resolved))
                    {
                        using var df = DataFile.Open(resolved);
                        bytes = df.Read(off, len);
                        sourceDesc = $"stream:{wemObjId}({loc}@{off}+{len})";
                        return true;
                    }
                }
            }
        }

        bytes = [];
        sourceDesc = "";
        return false;
    }

    public const uint InitBankHash = 1355168291u; // Wwise FNV-1("Init")

    private void ParseBank(ObjectId bankObjId, byte[] data)
    {
        uint bankId = 0;
        var didxEntries = new List<(uint MediaId, int Offset, int Size)>();
        var dataChunkStart = -1;
        var pos = 0;
        var validEnd = 0;

        while (pos + 8 <= data.Length)
        {
            var b0 = data[pos];
            var b1 = data[pos + 1];
            var b2 = data[pos + 2];
            var b3 = data[pos + 3];
            // Stop at trailing zero/alignment padding bytes in Decima BankData
            if (b0 < 0x20 || b1 < 0x20 || b2 < 0x20 || b3 < 0x20) break;

            var tag = Encoding.ASCII.GetString(data, pos, 4);
            var sz = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4, 4));
            if (sz < 0 || pos + 8 + sz > data.Length) break;
            var bodyOff = pos + 8;

            if (tag == "BKHD" && sz >= 8)
            {
                bankId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(bodyOff + 4, 4));
                BankObjIdByBankId[bankId] = bankObjId;
            }
            else if (tag == "DIDX")
            {
                for (var i = 0; i + 12 <= sz; i += 12)
                {
                    var mid = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(bodyOff + i, 4));
                    var off = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(bodyOff + i + 4, 4));
                    var len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(bodyOff + i + 8, 4));
                    didxEntries.Add((mid, off, len));
                }
            }
            else if (tag == "DATA")
            {
                dataChunkStart = bodyOff;
            }
            else if (tag == "HIRC" && sz >= 4)
            {
                ParseHirc(bankId, bankObjId, data.AsSpan(bodyOff, sz));
            }

            pos += 8 + sz;
            validEnd = pos;
        }

        if (bankId != 0 && validEnd > 0)
        {
            BankDataByBankId[bankId] = validEnd == data.Length ? data : data[..validEnd];
            if (bankId == InitBankHash)
            {
                InitBankObjectId = bankObjId;
                InitBankId = bankId;
            }
        }

        if (dataChunkStart >= 0)
        {
            foreach (var (mid, off, len) in didxEntries)
                EmbeddedWemsByMediaId.TryAdd(mid, new EmbeddedWemEntry(mid, bankObjId, bankId, dataChunkStart + off, len));
        }
    }

    private bool ParseHirc(uint bankId, ObjectId bankObjId, ReadOnlySpan<byte> hirc)
    {
        var count = BinaryPrimitives.ReadUInt32LittleEndian(hirc.Slice(0, 4));
        var p = 4;
        var sawAudioDevice = false;

        for (uint i = 0; i < count && p + 9 <= hirc.Length; i++)
        {
            var htype = hirc[p];
            var hsz = BinaryPrimitives.ReadInt32LittleEndian(hirc.Slice(p + 1, 4));
            if (hsz < 4 || p + 5 + hsz > hirc.Length) break;
            var hid = BinaryPrimitives.ReadUInt32LittleEndian(hirc.Slice(p + 5, 4));
            var body = hirc.Slice(p + 9, hsz - 4);
            p += 5 + hsz;

            switch (htype)
            {
                case 2: ParseSound(hid, bankId, body); break;
                case 3: ParseAction(hid, bankId, body); break;
                case 4: ParseEvent(hid, bankId, bankObjId, body); break;
                case 5 or 6 or 7 or 9: ParseContainer(hid, htype, bankId, body); break;
                case 8: ParseBus(hid, body); break;
                case 21: // CAkAudioDevice (0x15)
                    if (body.Length >= 4)
                    {
                        AudioDeviceFxById[hid] = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(0, 4));
                        sawAudioDevice = true;
                    }
                    break;
            }
        }
        return sawAudioDevice;
    }

    private void ParseBus(uint hid, ReadOnlySpan<byte> body)
    {
        if (body.Length < 4) return;
        var overrideBusId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(0, 4));
        uint devShareset = 0;
        if (overrideBusId == 0 && body.Length >= 8)
            devShareset = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(4, 4));
        BusesById[hid] = new HircBusEntry(hid, overrideBusId, devShareset);
    }

    private void ParseEvent(uint hid, uint bankId, ObjectId bankObjId, ReadOnlySpan<byte> body)
    {
        if (body.Length < 1) return;
        var pos = 0;
        var n = ReadVarint(body, ref pos);
        var actions = new List<uint>();
        for (var i = 0; i < n && pos + 4 <= body.Length; i++)
        {
            actions.Add(BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pos, 4)));
            pos += 4;
        }
        if (!EventsById.TryGetValue(hid, out var list))
            EventsById[hid] = list = [];
        list.Add(new HircEventEntry(hid, bankId, bankObjId, actions));
    }

    private void ParseAction(uint hid, uint bankId, ReadOnlySpan<byte> body)
    {
        if (body.Length < 6) return;
        var actionType = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(0, 2));
        var refId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(2, 4));
        ActionsById.TryAdd(hid, new HircActionEntry(hid, bankId, actionType, refId));
    }

    private void ParseSound(uint hid, uint bankId, ReadOnlySpan<byte> body)
    {
        if (body.Length < 14) return;
        var pluginId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(0, 4));
        var streamType = body[4];
        var sourceId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(5, 4));
        var (overrideBus, parentId) = ParseNodeBaseParamsV150(body.Slice(14));
        SoundsById.TryAdd(hid, new HircSoundEntry(hid, bankId, pluginId, streamType, sourceId, overrideBus, parentId));
        if (parentId != 0) AddChild(parentId, hid);
    }

    private void ParseContainer(uint hid, byte htype, uint bankId, ReadOnlySpan<byte> body)
    {
        var typeName = htype switch
        {
            5 => "RanSeqCntr",
            6 => "SwitchCntr",
            7 => "ActorMixer",
            9 => "LayerCntr",
            _ => $"Hirc{htype}"
        };
        var (overrideBus, parentId) = ParseNodeBaseParamsV150(body);
        ContainersById.TryAdd(hid, new HircContainerEntry(hid, htype, typeName, bankId, overrideBus, parentId));
        if (parentId != 0) AddChild(parentId, hid);
    }

    private void AddChild(uint parentId, uint childId)
    {
        if (!ChildrenByParentId.TryGetValue(parentId, out var list))
            ChildrenByParentId[parentId] = list = [];
        if (!list.Contains(childId)) list.Add(childId);
    }

    private static (uint OverrideBusId, uint DirectParentId) ParseNodeBaseParamsV150(ReadOnlySpan<byte> s)
    {
        try
        {
            var p = 0;
            if (p + 2 > s.Length) return (0, 0);
            p++; // bIsOverrideParentFX
            var numFx = s[p++];
            if (numFx > 0)
            {
                if (p + 1 > s.Length) return (0, 0);
                p++; // bitsFXBypass
                p += numFx * 6;
            }
            if (p + 2 > s.Length) return (0, 0);
            p++; // bIsOverrideParentMetadata
            var numMeta = s[p++];
            p += numMeta * 6;
            if (p + 8 > s.Length) return (0, 0);
            var overrideBus = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(p, 4));
            var directParent = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(p + 4, 4));
            return (overrideBus, directParent);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static int ReadVarint(ReadOnlySpan<byte> s, ref int pos)
    {
        var result = 0;
        while (pos < s.Length)
        {
            var b = s[pos++];
            result = (result << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) break;
        }
        return result;
    }
}
