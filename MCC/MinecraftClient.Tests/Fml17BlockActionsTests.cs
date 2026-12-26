using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers;
using MinecraftClient.Protocol.Handlers.Forge;
using Fml17InventoryMode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Tests;

public sealed class Fml17BlockActionsTests
{
    private static Fml17Registry MakeRegistry(params (int Id, string Name)[] blocks)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write7BitEncodedInt(blocks.Length);
        foreach (var (id, name) in blocks)
        {
            writer.Write($"\u0001{name}");
            writer.Write7BitEncodedInt(id);
        }
        writer.Flush();
        Assert.True(Fml17Registry.TryParse(ms.ToArray(), out var registry));
        return registry!;
    }

    private static Fml17World CreateWorldWithFloor(int floorY = 63)
    {
        var world = new Fml17World();
        int sectionIndex = floorY >> 4;
        ushort sectionMask = (ushort)(1 << sectionIndex);

        byte[] sectionIds = new byte[4096];
        int localY = floorY & 15;
        for (int lz = 0; lz < 16; lz++)
            for (int lx = 0; lx < 16; lx++)
                sectionIds[(localY << 8) | (lz << 4) | lx] = 1; // minecraft:stone

        using var idSlice = new MemoryStream();
        WriteInt32BE(idSlice, 0);
        idSlice.Write(sectionIds);

        using var payloadMs = new MemoryStream();
        WriteInt32LE(payloadMs, 1);
        byte[] mgrName = Encoding.UTF8.GetBytes("endlessids:blockid");
        WriteInt32LE(payloadMs, mgrName.Length);
        payloadMs.Write(mgrName);
        byte[] sliceBytes = idSlice.ToArray();
        WriteInt32LE(payloadMs, sliceBytes.Length);
        payloadMs.Write(sliceBytes);

        byte[] uncompressed = payloadMs.ToArray();
        byte[] compressed = CompressZlib(uncompressed);

        using var s21 = new MemoryStream();
        WriteInt32BE(s21, 0);
        WriteInt32BE(s21, 0);
        s21.WriteByte(1);
        WriteUInt16BE(s21, sectionMask);
        WriteInt32BE(s21, uncompressed.Length);
        WriteInt32BE(s21, compressed.Length);
        s21.Write(compressed);
        Assert.True(world.ApplyChunkData(s21.ToArray()));
        return world;
    }

    private static void SendS23(Fml17World world, int x, int y, int z, int blockId, ushort meta = 0)
    {
        using var s23 = new MemoryStream();
        WriteInt64BE(s23, Fml17World.EncodeBlockPos(x, y, z));
        WriteInt32BE(s23, 2);
        WriteVarString(s23, "endlessids:blockid");
        WriteInt32BE(s23, blockId);
        WriteVarString(s23, "endlessids:metadata");
        WriteUInt16BE(s23, meta);
        Assert.True(world.ApplyBlockChange(s23.ToArray()));
    }

    private static Fml17Inventory CreateInventoryWithHotbarSlot(int slot, int itemId, int count, short damage)
    {
        var inv = new Fml17Inventory(Fml17InventoryMode.gtnh);
        using var ms = new MemoryStream();
        ms.WriteByte(0); // window 0
        WriteInt16BE(ms, 45); // 45 slots
        for (int i = 0; i < 45; i++)
        {
            if (i == slot)
            {
                WriteInt32BE(ms, itemId);
                ms.WriteByte((byte)count);
                WriteInt16BE(ms, damage);
                WriteInt16BE(ms, -1); // no NBT
                WriteVarInt(ms, count); // ModularUI trailing count
            }
            else
            {
                WriteInt32BE(ms, -1); // empty
            }
        }
        Assert.True(inv.Apply(ms.ToArray(), full: true));
        return inv;
    }

    [Fact]
    public void BuildLegacyPlacementPacketMatchesGtnhAndStandardWireFormats()
    {
        // GTNH non-null stack without NBT: 10 (pos+face) + 4(id) + 1(count) + 2(dmg) + 2(null nbt) + 1(varint count) + 3(cursor) = 23 bytes
        var logStack = new Fml17ItemStack(954, 2, 3, null);
        byte[] gtnhPacket = Fml17BlockActions.BuildLegacyPlacementPacket(
            10, 63, -5, Fml17BlockActions.FaceUp, logStack, Fml17InventoryMode.gtnh);

        Assert.Equal(23, gtnhPacket.Length);
        Assert.Equal(10, BinaryPrimitives.ReadInt32BigEndian(gtnhPacket.AsSpan(0, 4)));
        Assert.Equal(63, gtnhPacket[4]);
        Assert.Equal(-5, BinaryPrimitives.ReadInt32BigEndian(gtnhPacket.AsSpan(5, 4)));
        Assert.Equal(Fml17BlockActions.FaceUp, gtnhPacket[9]);
        // Round-trip ItemStack segment through Fml17StackReader in gtnh mode.
        var reader = new Fml17StackReader(gtnhPacket.AsSpan(10, 10), Fml17InventoryMode.gtnh);
        Fml17ItemStack? parsed = reader.ReadStack();
        Assert.NotNull(parsed);
        Assert.Equal(954, parsed!.Id);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(3, parsed.Damage);
        Assert.True(reader.AtEnd);
        Assert.Equal((byte)8, gtnhPacket[20]);
        Assert.Equal((byte)16, gtnhPacket[21]);
        Assert.Equal((byte)8, gtnhPacket[22]);

        // GTNH stack with NBT or null must emit int32(-1) only (no trailing ModularUI VarInt): 10 + 4 + 3 = 17 bytes.
        var nbtStack = new Fml17ItemStack(7695, 1, 34, new Dictionary<string, object> { ["GT.ToolStats"] = 1 });
        byte[] gtnhNullPacket = Fml17BlockActions.BuildLegacyPlacementPacket(
            10, 63, -5, Fml17BlockActions.FaceUp, nbtStack, Fml17InventoryMode.gtnh);
        Assert.Equal(17, gtnhNullPacket.Length);
        Assert.Equal(-1, BinaryPrimitives.ReadInt32BigEndian(gtnhNullPacket.AsSpan(10, 4)));

        // Standard 1.7.10 null stack emits int16(-1): 10 + 2 + 3 = 15 bytes.
        byte[] stdNullPacket = Fml17BlockActions.BuildLegacyPlacementPacket(
            10, 63, -5, Fml17BlockActions.FaceUp, null, Fml17InventoryMode.standard);
        Assert.Equal(15, stdNullPacket.Length);
        Assert.Equal((short)-1, BinaryPrimitives.ReadInt16BigEndian(stdNullPacket.AsSpan(10, 2)));
    }

    [Fact]
    public void BuildLegacyDiggingAndSwingArmPacketsMatch1710WireFormat()
    {
        byte[] digStart = Fml17BlockActions.BuildLegacyDiggingPacket(0, -12, 64, 34, Fml17BlockActions.FaceNorth);
        Assert.Equal(11, digStart.Length);
        Assert.Equal(0, digStart[0]);
        Assert.Equal(-12, BinaryPrimitives.ReadInt32BigEndian(digStart.AsSpan(1, 4)));
        Assert.Equal(64, digStart[5]);
        Assert.Equal(34, BinaryPrimitives.ReadInt32BigEndian(digStart.AsSpan(6, 4)));
        Assert.Equal(Fml17BlockActions.FaceNorth, digStart[10]);

        byte[] swing = Fml17BlockActions.BuildLegacySwingArmPacket(42);
        Assert.Equal(5, swing.Length);
        Assert.Equal(42, BinaryPrimitives.ReadInt32BigEndian(swing.AsSpan(0, 4)));
        Assert.Equal(1, swing[4]);
    }

    [Fact]
    public void ValidatePlaceEnforcesReachOverlapSupportAndHotbarGuardrails()
    {
        var reg = MakeRegistry((1, "minecraft:stone"), (4, "minecraft:cobblestone"));
        var world = CreateWorldWithFloor(floorY: 63);
        var inv = CreateInventoryWithHotbarSlot(38, 954, 2, 3);
        var actions = new Fml17BlockActions();
        var pos = new Fml17Inventory.Position(0, new Location(2.5, 64.0 + Fml17Movement.EyeHeight, 2.5), 0f, 0f, true);

        // Valid placement on empty block (4, 64, 2) supported by stone below (4, 63, 2).
        Assert.True(actions.ValidatePlace(world, reg, inv, pos, 4, 64, 2, 38, out int sx, out int sy, out int sz, out byte face, out var held, out _));
        Assert.Equal((4, 63, 2), (sx, sy, sz));
        Assert.Equal(Fml17BlockActions.FaceUp, face);
        Assert.NotNull(held);

        // Refuses empty hotbar slot.
        Assert.False(actions.ValidatePlace(world, reg, inv, pos, 4, 64, 2, 36, out _, out _, out _, out _, out _, out string errEmpty));
        Assert.Contains("empty", errEmpty, StringComparison.Ordinal);

        // Refuses placement overlapping own feet/head.
        Assert.False(actions.ValidatePlace(world, reg, inv, pos, 2, 64, 2, 38, out _, out _, out _, out _, out _, out string errSelf));
        Assert.Equal("target_overlaps_player", errSelf);

        // Refuses placement beyond 4.5 blocks reach.
        Assert.False(actions.ValidatePlace(world, reg, inv, pos, 10, 64, 2, 38, out _, out _, out _, out _, out _, out string errReach));
        Assert.StartsWith("out_of_reach", errReach, StringComparison.Ordinal);

        // Refuses floating block with no adjacent support.
        Assert.False(actions.ValidatePlace(world, reg, inv, pos, 4, 66, 2, 38, out _, out _, out _, out _, out _, out string errSupport));
        Assert.Equal("no_adjacent_support_block", errSupport);
    }

    [Fact]
    public void ValidateBreakProtectsUnderfootBedrockAndMachinesAndConfirmsViaS23()
    {
        var reg = MakeRegistry(
            (1, "minecraft:stone"),
            (7, "minecraft:bedrock"),
            (54, "minecraft:chest"),
            (954, "BiomesOPlenty:logs4"),
            (5000, "gregtech:gt.blockmachines"));
        var world = CreateWorldWithFloor(floorY: 63);
        var actions = new Fml17BlockActions();
        world.BlockChanged += actions.OnBlockChanged;

        SetBlockInWorld(world, 4, 64, 2, 954, 3);  // Mahogany log (allowed)
        SetBlockInWorld(world, 3, 64, 2, 5000, 0); // GT machine (protected unless force)
        SetBlockInWorld(world, 2, 64, 4, 54, 0);   // Chest (protected unless force)
        SetBlockInWorld(world, 4, 63, 2, 7, 0);    // Bedrock (never allowed)

        var pos = new Fml17Inventory.Position(0, new Location(2.5, 64.0 + Fml17Movement.EyeHeight, 2.5), 0f, 0f, true);

        // Refuses block directly under feet.
        Assert.False(actions.ValidateBreak(world, reg, pos, 2, 63, 2, 1000, force: false, out _, out _, out string errFeet));
        Assert.Equal("refused_block_under_feet", errFeet);

        // Refuses GT machine and chest by default.
        Assert.False(actions.ValidateBreak(world, reg, pos, 3, 64, 2, 1000, force: false, out _, out _, out string errGt));
        Assert.StartsWith("protected_block", errGt, StringComparison.Ordinal);
        Assert.False(actions.ValidateBreak(world, reg, pos, 2, 64, 4, 1000, force: false, out _, out _, out string errChest));
        Assert.StartsWith("protected_block", errChest, StringComparison.Ordinal);

        // Allows GT machine only when force=true, but still never allows bedrock.
        Assert.True(actions.ValidateBreak(world, reg, pos, 3, 64, 2, 1000, force: true, out _, out _, out _));
        Assert.False(actions.ValidateBreak(world, reg, pos, 4, 63, 2, 1000, force: true, out _, out _, out string errBedrock));
        Assert.StartsWith("unbreakable_or_fluid", errBedrock, StringComparison.Ordinal);

        // Normal break of log: ticks swing arm and emits C07 finish, then confirms when S23 sets air.
        Assert.True(actions.ValidateBreak(world, reg, pos, 4, 64, 2, 300, force: false, out byte face, out _, out _));
        actions.BeginDig(4, 64, 2, face, 300); // 6 ticks
        Assert.Equal(Fml17BlockActionState.Digging, actions.Snapshot().State);

        bool sawSwing = false;
        bool sawFinish = false;
        for (int t = 0; t < 6; t++)
        {
            var pkts = actions.Tick(playerEntityId: 99);
            foreach (var (type, payload) in pkts)
            {
                if (type == PacketTypesOut.Animation) sawSwing = true;
                if (type == PacketTypesOut.PlayerDigging && payload[0] == 2) sawFinish = true;
            }
        }
        Assert.True(sawSwing);
        Assert.True(sawFinish);
        Assert.Equal(Fml17BlockActionState.PendingConfirm, actions.Snapshot().State);

        // S23 sets (4, 64, 2) to air -> state transitions to Confirmed.
        SendS23(world, 4, 64, 2, 0, 0);
        Assert.Equal(Fml17BlockActionState.Confirmed, actions.Snapshot().State);

        // Place confirmation via S23 works too.
        actions.RecordPlaceSent(4, 64, 2, Fml17BlockActions.FaceUp, previousBlockId: 0);
        Assert.Equal(Fml17BlockActionState.PendingConfirm, actions.Snapshot().State);
        SendS23(world, 4, 64, 2, 954, 3);
        Assert.Equal(Fml17BlockActionState.Confirmed, actions.Snapshot().State);
    }

    private static void SetBlockInWorld(Fml17World world, int x, int y, int z, int id, ushort meta) =>
        SendS23(world, x, y, z, id, meta);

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
}
