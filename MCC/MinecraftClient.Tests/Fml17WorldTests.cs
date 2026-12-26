using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MinecraftClient.CommandHandler;
using MinecraftClient.Commands;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Tests;

public sealed class Fml17WorldTests
{
    private static byte[] CompressZlib(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(data);
        return ms.ToArray();
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt16BE(Stream s, short value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt16BE(Stream s, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt32BE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt64BE(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteVarInt(Stream s, int value)
    {
        uint v = (uint)value;
        while (v >= 0x80)
        {
            s.WriteByte((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        s.WriteByte((byte)v);
    }

    private static void WriteVarString(Stream s, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        WriteVarInt(s, utf8.Length);
        s.Write(utf8);
    }

    private static void SetNibble(byte[] arr, int index, int value)
    {
        int byteIndex = index >> 1;
        if ((index & 1) == 0)
            arr[byteIndex] = (byte)((arr[byteIndex] & 0xF0) | (value & 0x0F));
        else
            arr[byteIndex] = (byte)((arr[byteIndex] & 0x0F) | ((value & 0x0F) << 4));
    }

    private static byte[] BuildChunkApiPayload(params (string ManagerId, byte[] Data)[] managers)
    {
        using var ms = new MemoryStream();
        WriteInt32LE(ms, managers.Length);
        foreach (var (id, data) in managers)
        {
            byte[] idBytes = Encoding.UTF8.GetBytes(id);
            WriteInt32LE(ms, idBytes.Length);
            ms.Write(idBytes);
            WriteInt32LE(ms, data.Length);
            ms.Write(data);
        }
        return ms.ToArray();
    }

    private static byte[] BuildEndlessBlockIds(ushort subChunkMask, Dictionary<int, (int Mode, Dictionary<int, int> Blocks)> sections)
    {
        using var ms = new MemoryStream();
        int blockMasks = 0;
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) == 0)
                continue;
            int mode = sections.TryGetValue(s, out var cfg) ? cfg.Mode : 0;
            blockMasks |= (mode & 3) << (s * 2);
        }
        WriteInt32BE(ms, blockMasks);
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) == 0)
                continue;
            var (mode, blocks) = sections.TryGetValue(s, out var cfg) ? cfg : (0, new Dictionary<int, int>());
            byte[] b1 = new byte[4096];
            byte[] b2Low = new byte[2048];
            byte[] b2High = new byte[2048];
            byte[] b3 = new byte[4096];
            foreach (var (idx, id) in blocks)
            {
                b1[idx] = (byte)(id & 0xFF);
                SetNibble(b2Low, idx, (id >> 8) & 0xF);
                SetNibble(b2High, idx, (id >> 12) & 0xF);
                b3[idx] = (byte)((id >> 16) & 0xFF);
            }
            ms.Write(b1);
            if (mode >= 1) ms.Write(b2Low);
            if (mode >= 2) ms.Write(b2High);
            if (mode == 3) ms.Write(b3);
        }
        return ms.ToArray();
    }

    private static byte[] BuildEndlessMetadata(ushort subChunkMask, Dictionary<int, (int Mode, Dictionary<int, ushort> Metas)> sections)
    {
        using var ms = new MemoryStream();
        int metaMasks = 0;
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) == 0)
                continue;
            int mode = sections.TryGetValue(s, out var cfg) ? cfg.Mode : 1;
            metaMasks |= (mode & 3) << (s * 2);
        }
        WriteInt32BE(ms, metaMasks);
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) == 0)
                continue;
            var (mode, metas) = sections.TryGetValue(s, out var cfg) ? cfg : (1, new Dictionary<int, ushort>());
            byte[] m1Low = new byte[2048];
            byte[] m1High = new byte[2048];
            byte[] m2 = new byte[4096];
            foreach (var (idx, meta) in metas)
            {
                SetNibble(m1Low, idx, meta & 0xF);
                SetNibble(m1High, idx, (meta >> 4) & 0xF);
                m2[idx] = (byte)((meta >> 8) & 0xFF);
            }
            ms.Write(m1Low);
            if (mode != 1) ms.Write(m1High);
            if (mode != 1 && mode != 2) ms.Write(m2);
        }
        return ms.ToArray();
    }

    private static byte[] BuildS21(int chunkX, int chunkZ, bool forceUpdate, ushort subChunkMask, byte[] uncompressed)
    {
        byte[] compressed = uncompressed.Length == 0 ? [] : CompressZlib(uncompressed);
        using var ms = new MemoryStream();
        WriteInt32BE(ms, chunkX);
        WriteInt32BE(ms, chunkZ);
        ms.WriteByte(forceUpdate ? (byte)1 : (byte)0);
        WriteUInt16BE(ms, subChunkMask);
        WriteInt32BE(ms, uncompressed.Length);
        WriteInt32BE(ms, compressed.Length);
        ms.Write(compressed);
        return ms.ToArray();
    }

    private static byte[] BuildS26(bool skylight, params (int ChunkX, int ChunkZ, ushort Mask, byte[] Uncompressed)[] chunks)
    {
        using var combined = new MemoryStream();
        foreach (var c in chunks)
            combined.Write(c.Uncompressed);
        byte[] compressed = combined.Length == 0 ? [] : CompressZlib(combined.ToArray());

        using var ms = new MemoryStream();
        WriteInt16BE(ms, (short)chunks.Length);
        foreach (var c in chunks)
            WriteInt32BE(ms, c.Uncompressed.Length);
        WriteInt32BE(ms, compressed.Length);
        ms.WriteByte(skylight ? (byte)1 : (byte)0);
        ms.Write(compressed);
        foreach (var c in chunks)
        {
            WriteInt32BE(ms, c.ChunkX);
            WriteInt32BE(ms, c.ChunkZ);
            WriteUInt16BE(ms, c.Mask);
        }
        return ms.ToArray();
    }

    private static byte[] RegistryPacket(params (string Key, int Id)[] entries)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write7BitEncodedInt(entries.Length);
        foreach (var (key, id) in entries)
        {
            writer.Write(key);
            writer.Write7BitEncodedInt(id);
        }
        return stream.ToArray();
    }

    [Fact]
    public void DecodesEndlessIdsChunkDataAcrossAllBitWidthsSkipsUnknownManagersAndUnloads()
    {
        var world = new Fml17World();
        ushort mask = (1 << 0) | (1 << 4); // sections y=0 (0..15) and y=4 (64..79)
        int idx0 = (1 << 8) | (2 << 4) | 3; // local (3, 1, 2)
        int idx1 = (2 << 8) | (5 << 4) | 7; // local (7, 2, 5)
        int idx4 = (0 << 8) | (0 << 4) | 1; // local (1, 64, 0)

        byte[] blockIds = BuildEndlessBlockIds(mask, new()
        {
            [0] = (Mode: 2, Blocks: new() { [idx0] = 3080, [idx1] = 5000 }),
            [4] = (Mode: 3, Blocks: new() { [idx4] = 70000 })
        });
        byte[] metas = BuildEndlessMetadata(mask, new()
        {
            [0] = (Mode: 1, Metas: new() { [idx0] = 7, [idx1] = 15 }),
            [4] = (Mode: 3, Metas: new() { [idx4] = 1024 })
        });
        byte[] payload = BuildChunkApiPayload(
            ("endlessids:biome", new byte[512]),
            ("endlessids:blockid", blockIds),
            ("endlessids:metadata", metas),
            ("gregtech:clientmeta", [0, 0, 0, 0]));

        Assert.True(world.ApplyChunkData(BuildS21(chunkX: 2, chunkZ: -3, forceUpdate: true, mask, payload)));
        Assert.Equal(1, world.LoadedChunkCount);
        Assert.Contains("endlessids:blockid", world.SeenManagers);
        Assert.Contains("gregtech:clientmeta", world.SeenManagers);

        // Chunk (2, -3) -> world x in [32..47], z in [-48..-33]
        Assert.True(world.TryGetBlock(32 + 3, 1, -48 + 2, out var b0));
        Assert.Equal(new Fml17BlockState(3080, 7), b0);
        Assert.True(world.TryGetBlock(32 + 7, 2, -48 + 5, out var b1));
        Assert.Equal(new Fml17BlockState(5000, 15), b1);
        Assert.True(world.TryGetBlock(32 + 1, 64, -48 + 0, out var b4));
        Assert.Equal(new Fml17BlockState(70000, 1024), b4);
        // Empty section returns air (0, 0)
        Assert.True(world.TryGetBlock(32, 100, -48, out var air));
        Assert.Equal(new Fml17BlockState(0, 0), air);

        // Partial update of section 0 preserves section 4
        byte[] partialIds = BuildEndlessBlockIds(1 << 0, new() { [0] = (Mode: 0, Blocks: new() { [idx0] = 1 }) });
        byte[] partialMetas = BuildEndlessMetadata(1 << 0, new() { [0] = (Mode: 1, Metas: new() { [idx0] = 0 }) });
        Assert.True(world.ApplyChunkData(BuildS21(2, -3, forceUpdate: false, 1 << 0,
            BuildChunkApiPayload(("endlessids:blockid", partialIds), ("endlessids:metadata", partialMetas)))));
        Assert.True(world.TryGetBlock(32 + 3, 1, -48 + 2, out var updated));
        Assert.Equal(new Fml17BlockState(1, 0), updated);
        Assert.True(world.TryGetBlock(32 + 1, 64, -48 + 0, out var preserved));
        Assert.Equal(new Fml17BlockState(70000, 1024), preserved);

        // Unload chunk (forceUpdate=true, mask=0)
        Assert.True(world.ApplyChunkData(BuildS21(2, -3, forceUpdate: true, 0, [])));
        Assert.Equal(0, world.LoadedChunkCount);
        Assert.False(world.TryGetBlock(32 + 3, 1, -48 + 2, out _));
    }

    [Fact]
    public void DecodesMapChunkBulkAndBlockChangesWithNegativeCoordinates()
    {
        var world = new Fml17World();
        int idx = (4 << 8) | (15 << 4) | 15; // local (15, 68, 15) inside section 4
        byte[] chunkA = BuildChunkApiPayload(
            ("endlessids:blockid", BuildEndlessBlockIds(1 << 4, new() { [4] = (1, new() { [idx] = 954 }) })),
            ("endlessids:metadata", BuildEndlessMetadata(1 << 4, new() { [4] = (1, new() { [idx] = 3 }) })));
        byte[] chunkB = BuildChunkApiPayload(
            ("endlessids:blockid", BuildEndlessBlockIds(1 << 0, new() { [0] = (0, new() { [0] = 13 }) })),
            ("endlessids:metadata", BuildEndlessMetadata(1 << 0, new() { [0] = (1, new()) })));

        byte[] bulk = BuildS26(skylight: true, (-1, -1, 1 << 4, chunkA), (0, 0, 1 << 0, chunkB));
        Assert.True(world.ApplyMapChunkBulk(bulk));
        Assert.Equal(2, world.LoadedChunkCount);

        // Chunk (-1, -1) local (15, 68, 15) = world (-1, 68, -1)
        Assert.True(world.TryGetBlock(-1, 68, -1, out var negBlock));
        Assert.Equal(new Fml17BlockState(954, 3), negBlock);
        Assert.True(world.TryGetBlock(0, 0, 0, out var originBlock));
        Assert.Equal(new Fml17BlockState(13, 0), originBlock);

        // S23 single block change at (-1, 68, -1) with gregtech:clientmeta no-op manager
        using (var s23 = new MemoryStream())
        {
            WriteInt64BE(s23, Fml17World.EncodeBlockPos(-1, 68, -1));
            WriteInt32BE(s23, 3);
            WriteVarString(s23, "endlessids:blockid");
            WriteInt32BE(s23, 3080);
            WriteVarString(s23, "endlessids:metadata");
            WriteUInt16BE(s23, 2);
            WriteVarString(s23, "gregtech:clientmeta");
            Assert.True(world.ApplyBlockChange(s23.ToArray()));
        }
        Assert.True(world.TryGetBlock(-1, 68, -1, out var afterS23));
        Assert.Equal(new Fml17BlockState(3080, 2), afterS23);

        // S22 multi-block change in chunk (0, 0): update (0, 0, 0) and (2, 70, 3)
        using (var s22 = new MemoryStream())
        {
            WriteInt32BE(s22, 0);
            WriteInt32BE(s22, 0);
            WriteVarInt(s22, 2);
            WriteUInt16BE(s22, (ushort)((0 << 12) | (0 << 8) | 0));
            WriteInt32BE(s22, 2);
            WriteVarString(s22, "endlessids:blockid");
            WriteInt32BE(s22, 1);
            WriteVarString(s22, "endlessids:metadata");
            WriteUInt16BE(s22, 0);
            WriteUInt16BE(s22, (ushort)((2 << 12) | (3 << 8) | 70));
            WriteInt32BE(s22, 2);
            WriteVarString(s22, "endlessids:blockid");
            WriteInt32BE(s22, 4100);
            WriteVarString(s22, "endlessids:metadata");
            WriteUInt16BE(s22, 9);
            Assert.True(world.ApplyMultiBlockChange(s22.ToArray()));
        }
        Assert.True(world.TryGetBlock(0, 0, 0, out var m1));
        Assert.Equal(new Fml17BlockState(1, 0), m1);
        Assert.True(world.TryGetBlock(2, 70, 3, out var m2));
        Assert.Equal(new Fml17BlockState(4100, 9), m2);

        // Empty S22 with ChunkAPI int32(0) null-subpacket quirk
        using (var emptyS22 = new MemoryStream())
        {
            WriteInt32BE(emptyS22, 0);
            WriteInt32BE(emptyS22, 0);
            WriteInt32BE(emptyS22, 0);
            Assert.True(world.ApplyMultiBlockChange(emptyS22.ToArray()));
        }
    }

    [Fact]
    public void RejectsMalformedPacketsWithoutCorruptingLoadedWorldAndFormatsFmlWorldCommand()
    {
        var world = new Fml17World();
        Assert.False(world.ApplyChunkData([1, 2, 3]));
        Assert.False(world.ApplyMapChunkBulk([0, 1, 0]));
        Assert.False(world.ApplyBlockChange([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 3, (byte)'b', (byte)'a', (byte)'d']));
        Assert.Equal(3, world.InvalidPacketCount);

        // Load one chunk with gravel at (0, 63, 0) and logs4:3 at (1, 63, 0)
        int underIdx = (15 << 8) | (0 << 4) | 0; // section 3, y=63
        int nextIdx = (15 << 8) | (0 << 4) | 1;  // section 3, (1, 63, 0)
        byte[] chunk = BuildChunkApiPayload(
            ("endlessids:blockid", BuildEndlessBlockIds(1 << 3, new() { [3] = (1, new() { [underIdx] = 13, [nextIdx] = 954 }) })),
            ("endlessids:metadata", BuildEndlessMetadata(1 << 3, new() { [3] = (1, new() { [underIdx] = 0, [nextIdx] = 3 }) })));
        Assert.True(world.ApplyChunkData(BuildS21(0, 0, forceUpdate: true, 1 << 3, chunk)));
        world.LastPosition = new Fml17Inventory.Position(0, new Location(0.5, 64.0 + 1.62f, 0.5), 0, 0, true);

        Assert.True(Fml17Registry.TryParse(RegistryPacket(
            ("\u0001minecraft:gravel", 13),
            ("\u0001BiomesOPlenty:logs4", 954)), out var registry));
        var catalog = Fml17ItemCatalog.LoadFromJson("""
        {
          "schema_version": 1,
          "format": "gtnh-companion-item-catalog",
          "entries": [
            { "name": "minecraft:gravel", "damage": 0, "plain": "沙砾" },
            { "name": "BiomesOPlenty:logs4", "damage": 3, "plain": "桃花心木原木" }
          ]
        }
        """).Catalog!;

        var summary = new CmdResult();
        Assert.Equal(1, FmlWorld.Summary(summary, world, registry, catalog));
        Assert.Contains("1 chunks loaded", summary.result);
        Assert.Contains("沙砾", summary.result);

        var at = new CmdResult();
        Assert.Equal(1, FmlWorld.At(at, world, registry, catalog, 1, 63, 0));
        Assert.Contains("桃花心木原木 [BiomesOPlenty:logs4] (id=954, meta=3)", at.result);

        var near = new CmdResult();
        Assert.Equal(1, FmlWorld.Near(near, world, registry, catalog, 2));
        Assert.Contains("under: 沙砾", near.result);
        Assert.Contains("桃花心木原木", near.result);

        world.Reset();
        Assert.Equal(0, world.LoadedChunkCount);
    }
}
