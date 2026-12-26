using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Fml17InventoryMode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Protocol.Handlers.Forge;

// Keep wire IDs even for items that don't have a corresponding MCC ItemType.
internal sealed record Fml17ItemStack(int Id, int Count, short Damage, IReadOnlyDictionary<string, object>? Tags);

/// <summary>One tick's window packet, without its packet ID. Limits are shared across all slots.</summary>
internal ref struct Fml17StackReader(ReadOnlySpan<byte> payload, Fml17InventoryMode mode)
{
    private ReadOnlySpan<byte> remaining = payload;
    private int nbtBytesLeft = 2 * 1024 * 1024;
    private int tagsLeft = 32768;

    internal bool AtEnd => remaining.IsEmpty;
    internal ReadOnlySpan<byte> Remaining => remaining;

    private ReadOnlySpan<byte> Take(int length)
    {
        if ((uint)length > (uint)remaining.Length)
            throw new InvalidDataException();
        var result = remaining[..length];
        remaining = remaining[length..];
        return result;
    }

    internal byte ReadByte() => Take(1)[0];
    internal short ReadShort() => BinaryPrimitives.ReadInt16BigEndian(Take(2));
    private int ReadInt() => BinaryPrimitives.ReadInt32BigEndian(Take(4));

    internal Fml17ItemStack? ReadStack()
    {
        int id = mode == Fml17InventoryMode.standard ? ReadShort() : ReadInt();
        if (id == -1)
            return null;
        if (id < 0)
            throw new InvalidDataException();
        int count = ReadByte();
        short damage = ReadShort();
        int length = ReadShort();
        // Hodgepodge prefixes large compressed tags with 0x7fff and a 32-bit length.
        if (mode == Fml17InventoryMode.gtnh && length == short.MaxValue)
        {
            length = ReadInt();
            if (length < short.MaxValue)
                throw new InvalidDataException();
        }
        var tags = length == -1 ? null : ReadCompressedNbt(Take(length));
        // ModularUI 1.3.5 appends the full stack size after the NBT, even for a single item.
        if (mode == Fml17InventoryMode.gtnh)
            count = ReadStackSize();
        return new(id, count, damage, tags);
    }

    private int ReadStackSize()
    {
        int count = 0;
        for (int shift = 0; shift <= 28; shift += 7)
        {
            byte b = ReadByte();
            if (shift == 28 && b > 7)
                throw new InvalidDataException();
            count |= (b & 127) << shift;
            if (b < 128)
                return count;
        }
        throw new InvalidDataException();
    }

    private Dictionary<string, object> ReadCompressedNbt(ReadOnlySpan<byte> compressed)
    {
        // 1.7 prefixes a gzip member with a signed short. Check the trailer before allocating.
        if (compressed.Length < 18)
            throw new InvalidDataException();
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(compressed[^4..]);
        if (size < 4 || size > nbtBytesLeft)
            throw new InvalidDataException();
        nbtBytesLeft -= (int)size;
        byte[] bytes = new byte[size];
        using var source = new MemoryStream(compressed.ToArray(), writable: false);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        gzip.ReadExactly(bytes);
        if (gzip.ReadByte() != -1)
            throw new InvalidDataException();

        // Parse within this member only. A malformed tag must never consume the adjacent slot.
        var outer = remaining;
        remaining = bytes;
        if (ReadByte() != 10)
            throw new InvalidDataException();
        ReadUtf(); // root name
        var tags = ReadCompound(0);
        if (!AtEnd)
            throw new InvalidDataException();
        remaining = outer;
        return tags;
    }

    private Dictionary<string, object> ReadCompound(int depth)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        for (byte type = ReadByte(); type != 0; type = ReadByte())
        {
            string key = ReadUtf();
            result[key] = ReadTag(type, depth + 1);
        }
        return result;
    }

    private object ReadTag(byte type, int depth)
    {
        if (depth > 64 || --tagsLeft < 0)
            throw new InvalidDataException();
        switch (type)
        {
            case 1: return (sbyte)ReadByte();
            case 2: return ReadShort();
            case 3: return ReadInt();
            case 4: return BinaryPrimitives.ReadInt64BigEndian(Take(8));
            case 5: return BinaryPrimitives.ReadSingleBigEndian(Take(4));
            case 6: return BinaryPrimitives.ReadDoubleBigEndian(Take(8));
            case 7: return Take(ReadInt()).ToArray();
            case 8: return ReadUtf();
            case 9:
                byte child = ReadByte();
                int count = ReadInt();
                if ((uint)count > (uint)tagsLeft || child > 11 || (child == 0 && count != 0))
                    throw new InvalidDataException();
                var list = new object[count];
                for (int i = 0; i < count; i++)
                    list[i] = ReadTag(child, depth + 1);
                return list;
            case 10: return ReadCompound(depth);
            case 11:
                int length = ReadInt();
                if ((uint)length > (uint)(remaining.Length / 4))
                    throw new InvalidDataException();
                int[] values = new int[length];
                for (int i = 0; i < length; i++)
                    values[i] = ReadInt();
                return values;
            default: throw new InvalidDataException();
        }
    }

    // Java DataInput.readUTF encodes NUL and each UTF-16 surrogate separately.
    private string ReadUtf()
    {
        var bytes = Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2)));
        if (Ascii.IsValid(bytes))
            return Encoding.ASCII.GetString(bytes);
        var text = new StringBuilder(bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
        {
            int first = bytes[i];
            int extra = first switch { < 128 => 0, >= 192 and < 224 => 1, >= 224 and < 240 => 2, _ => -1 };
            if (extra < 0 || i + extra >= bytes.Length)
                throw new InvalidDataException();
            int code = first & (extra == 0 ? 127 : extra == 1 ? 31 : 15);
            for (int j = 0; j < extra; j++)
            {
                byte next = bytes[++i];
                if ((next & 192) != 128)
                    throw new InvalidDataException();
                code = (code << 6) | (next & 63);
            }
            text.Append((char)code);
        }
        return text.ToString();
    }
}
