using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal readonly record struct Fml17FluidStack(string FluidName, int Amount);

internal sealed record Fml17TileSnapshot(
    int X,
    int Y,
    int Z,
    byte Action,
    string? Id,
    IReadOnlyList<Fml17FluidStack> Liquids,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Minimal MC 1.7.10 S35UpdateTileEntity (0x35) cache and TConstruct SmelteryPacket (disc=13) encoder.
/// Verified against TConstruct-1.14.126-GTNH.jar via javap:
///   SmelteryLogic writes S35 with NBTTagList "Liquids" containing {FluidName, Amount}.
///   SmelteryPacket (channel="TConstruct", disc=13): int dim, int x, int y, int z, bool shift, int fluidId.
/// </summary>
internal sealed class Fml17Smeltery
{
    internal const byte SmelteryPacketDiscriminator = 13;
    internal const byte SmelteryGuiPacketDiscriminator = 12;
    internal const string TConstructChannel = "TConstruct";

    private readonly ConcurrentDictionary<(int X, int Y, int Z), Fml17TileSnapshot> tiles = new();

    internal void Reset() => tiles.Clear();

    internal bool TryGetTile(int x, int y, int z, out Fml17TileSnapshot? snapshot) =>
        tiles.TryGetValue((x, y, z), out snapshot);

    internal IReadOnlyCollection<Fml17TileSnapshot> AllTiles() => [.. tiles.Values];

    internal bool HandleLegacyS35(Queue<byte> packetData)
    {
        if (packetData.Count < 13) // int(4) + short(2) + int(4) + byte(1) + short(2)
            return false;

        byte[] raw = new byte[packetData.Count];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = packetData.Dequeue();

        return HandleLegacyS35Bytes(raw);
    }

    internal bool HandleLegacyS35Bytes(ReadOnlySpan<byte> raw)
    {
        if (!TryParseLegacyS35(raw, out var snap) || snap == null)
            return false;

        // Only retain interesting tile entities (with liquids or TConstruct/smeltery id) to bound memory.
        if (snap.Liquids.Count > 0 ||
            (snap.Id != null && (snap.Id.Contains("Smeltery", StringComparison.OrdinalIgnoreCase) ||
                                 snap.Id.Contains("Tank", StringComparison.OrdinalIgnoreCase) ||
                                 snap.Id.Contains("Cast", StringComparison.OrdinalIgnoreCase))))
        {
            tiles[(snap.X, snap.Y, snap.Z)] = snap;
        }
        return true;
    }

    internal static bool TryParseLegacyS35(ReadOnlySpan<byte> raw, out Fml17TileSnapshot? snapshot)
    {
        snapshot = null;
        if (raw.Length < 13)
            return false;

        int x = BinaryPrimitives.ReadInt32BigEndian(raw.Slice(0, 4));
        int y = BinaryPrimitives.ReadInt16BigEndian(raw.Slice(4, 2));
        int z = BinaryPrimitives.ReadInt32BigEndian(raw.Slice(6, 4));
        byte action = raw[10];
        short nbtLen = BinaryPrimitives.ReadInt16BigEndian(raw.Slice(11, 2));

        if (nbtLen <= 0)
        {
            snapshot = new Fml17TileSnapshot(x, y, z, action, null, [], DateTimeOffset.UtcNow);
            return true;
        }

        if (13 + nbtLen > raw.Length)
            return false;

        ReadOnlySpan<byte> gz = raw.Slice(13, nbtLen);
        Dictionary<string, object>? nbt;
        try
        {
            nbt = ReadGzipNbtCompound(gz);
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (EndOfStreamException)
        {
            return false;
        }

        string? id = nbt != null && nbt.TryGetValue("id", out var idObj) && idObj is string s ? s : null;
        var liquids = ExtractLiquids(nbt);
        snapshot = new Fml17TileSnapshot(x, y, z, action, id, liquids, DateTimeOffset.UtcNow);
        return true;
    }

    internal static IReadOnlyList<Fml17FluidStack> ExtractLiquids(Dictionary<string, object>? nbt)
    {
        if (nbt == null)
            return [];

        var result = new List<Fml17FluidStack>();
        if (nbt.TryGetValue("Liquids", out var liqObj) && liqObj is List<object> liqList)
        {
            foreach (var entry in liqList)
            {
                if (entry is Dictionary<string, object> d &&
                    TryExtractFluidStack(d, out var stack))
                {
                    result.Add(stack);
                }
            }
        }
        else if (nbt.TryGetValue("Tank", out var tankObj) && tankObj is Dictionary<string, object> tankDict &&
                 TryExtractFluidStack(tankDict, out var tankStack))
        {
            result.Add(tankStack);
        }
        else if (TryExtractFluidStack(nbt, out var selfStack))
        {
            result.Add(selfStack);
        }
        return result;
    }

    private static bool TryExtractFluidStack(Dictionary<string, object> dict, out Fml17FluidStack stack)
    {
        stack = default;
        if (!dict.TryGetValue("FluidName", out var nameObj) || nameObj is not string fluidName || fluidName.Length == 0)
            return false;
        int amount = dict.TryGetValue("Amount", out var amtObj) ? ToInt(amtObj) : 0;
        if (amount <= 0)
            return false;
        stack = new Fml17FluidStack(fluidName, amount);
        return true;
    }

    private static int ToInt(object val) => val switch
    {
        int i => i,
        short s => s,
        byte b => b,
        sbyte sb => sb,
        long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
        _ => 0
    };

    /// <summary>
    /// Encode TConstruct SmelteryPacket (disc=13):
    ///   byte 13 | int32_be dimension | int32_be x | int32_be y | int32_be z | bool shift | int32_be fluidID
    /// </summary>
    internal static byte[] BuildSelectFluidPayload(int dimension, int x, int y, int z, int fluidId, bool shiftPressed = false)
    {
        byte[] buf = new byte[22];
        buf[0] = SmelteryPacketDiscriminator;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), dimension);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(5, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(9, 4), y);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(13, 4), z);
        buf[17] = shiftPressed ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(18, 4), fluidId);
        return buf;
    }

    internal static Dictionary<string, object>? ReadGzipNbtCompound(ReadOnlySpan<byte> compressed)
    {
        if (compressed.Length < 18)
            throw new InvalidDataException("gzip_too_short");

        uint expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(compressed[^4..]);
        if (expectedSize < 4 || expectedSize > 4 * 1024 * 1024)
            throw new InvalidDataException("gzip_size_out_of_range");

        byte[] data = new byte[expectedSize];
        using (var source = new MemoryStream(compressed.ToArray(), writable: false))
        using (var gzip = new GZipStream(source, CompressionMode.Decompress))
        {
            gzip.ReadExactly(data);
        }

        var reader = new SimpleNbtReader(data);
        if (reader.ReadByte() != 10)
            return null;
        reader.ReadUtf(); // root name
        return reader.ReadCompound(0);
    }

    private sealed class SimpleNbtReader(byte[] buffer)
    {
        private int offset;
        private int tagsLeft = 4096;

        public byte ReadByte()
        {
            if (offset >= buffer.Length)
                throw new EndOfStreamException();
            return buffer[offset++];
        }

        private short ReadShort()
        {
            if (offset + 2 > buffer.Length)
                throw new EndOfStreamException();
            short v = BinaryPrimitives.ReadInt16BigEndian(buffer.AsSpan(offset, 2));
            offset += 2;
            return v;
        }

        private int ReadInt()
        {
            if (offset + 4 > buffer.Length)
                throw new EndOfStreamException();
            int v = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset, 4));
            offset += 4;
            return v;
        }

        private long ReadLong()
        {
            if (offset + 8 > buffer.Length)
                throw new EndOfStreamException();
            long v = BinaryPrimitives.ReadInt64BigEndian(buffer.AsSpan(offset, 8));
            offset += 8;
            return v;
        }

        public string ReadUtf()
        {
            int len = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(offset, 2));
            offset += 2;
            if (offset + len > buffer.Length)
                throw new EndOfStreamException();
            string s = Encoding.UTF8.GetString(buffer, offset, len);
            offset += len;
            return s;
        }

        public Dictionary<string, object> ReadCompound(int depth)
        {
            if (depth > 32)
                throw new InvalidDataException("nbt_too_deep");
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            while (true)
            {
                byte type = ReadByte();
                if (type == 0)
                    return dict;
                string key = ReadUtf();
                dict[key] = ReadTag(type, depth + 1);
            }
        }

        private object ReadTag(byte type, int depth)
        {
            if (depth > 32 || --tagsLeft < 0)
                throw new InvalidDataException("nbt_limit");
            switch (type)
            {
                case 1: return (sbyte)ReadByte();
                case 2: return ReadShort();
                case 3: return ReadInt();
                case 4: return ReadLong();
                case 5:
                    int fb = ReadInt();
                    return BitConverter.Int32BitsToSingle(fb);
                case 6:
                    long db = ReadLong();
                    return BitConverter.Int64BitsToDouble(db);
                case 7:
                {
                    int len = ReadInt();
                    if (len < 0 || offset + len > buffer.Length)
                        throw new InvalidDataException("bad_byte_array");
                    byte[] arr = new byte[len];
                    Buffer.BlockCopy(buffer, offset, arr, 0, len);
                    offset += len;
                    return arr;
                }
                case 8: return ReadUtf();
                case 9:
                {
                    byte elemType = ReadByte();
                    int len = ReadInt();
                    if (len < 0 || len > 1024)
                        throw new InvalidDataException("bad_list_len");
                    var list = new List<object>(len);
                    for (int i = 0; i < len; i++)
                        list.Add(ReadTag(elemType, depth + 1));
                    return list;
                }
                case 10: return ReadCompound(depth);
                case 11:
                {
                    int len = ReadInt();
                    if (len < 0 || len > 1024 || offset + len * 4 > buffer.Length)
                        throw new InvalidDataException("bad_int_array");
                    int[] arr = new int[len];
                    for (int i = 0; i < len; i++)
                        arr[i] = ReadInt();
                    return arr;
                }
                default:
                    throw new InvalidDataException($"unknown_nbt_tag_{type}");
            }
        }
    }
}
