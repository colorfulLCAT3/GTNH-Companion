using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers;
using MinecraftClient.Protocol.Handlers.Forge;
using Fml17InventoryMode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Tests;

public sealed class Fml17ContainerTests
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

    private static Fml17World CreateFlatWorld(int floorY = 63)
    {
        var world = new Fml17World();
        int sectionIndex = floorY >> 4;
        ushort sectionMask = (ushort)(1 << sectionIndex);

        byte[] sectionIds = new byte[4096];
        int localY = floorY & 15;
        for (int lz = 0; lz < 16; lz++)
            for (int lx = 0; lx < 16; lx++)
                sectionIds[(localY << 8) | (lz << 4) | lx] = 1;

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

    private static void SetBlock(Fml17World world, int x, int y, int z, int blockId, ushort meta = 0)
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

    [Fact]
    public void Decodes1710OpenWindowWindowItemsSetSlotTransactionAndClose()
    {
        var container = new Fml17Container(Fml17InventoryMode.gtnh);

        // S2D OpenWindow: windowId=2, type=0 (chest), title="container.chest", slots=27, useProvided=false
        using (var s2d = new MemoryStream())
        {
            s2d.WriteByte(2);
            s2d.WriteByte(0);
            WriteVarString(s2d, "container.chest");
            s2d.WriteByte(27);
            s2d.WriteByte(0);
            Assert.True(container.ApplyOpenWindow(s2d.ToArray()));
        }

        var openSnap = container.Snapshot();
        Assert.True(openSnap.IsOpen);
        Assert.Equal((byte)2, openSnap.WindowId);
        Assert.Equal(27, openSnap.ContainerSlotCount);
        Assert.Equal("container.chest", openSnap.Title);

        // S30 WindowItems: 27 chest + 36 player = 63 slots. Put logs4:3 x2 in player hotbar slot 38 -> index 27 + (38 - 9) = 56.
        using (var s30 = new MemoryStream())
        {
            s30.WriteByte(2);
            WriteInt16BE(s30, 63);
            for (int i = 0; i < 63; i++)
            {
                if (i == 56)
                {
                    WriteInt32BE(s30, 954);
                    s30.WriteByte(2);
                    WriteInt16BE(s30, 3);
                    WriteInt16BE(s30, -1);
                    WriteVarInt(s30, 2);
                }
                else
                {
                    WriteInt32BE(s30, -1);
                }
            }
            Assert.True(container.ApplyWindowItems(s30.ToArray()));
        }

        var loadedSnap = container.Snapshot();
        Assert.Equal(63, loadedSnap.Slots.Length);
        Assert.True(Fml17Container.TryMapPlayerSlotToContainerSlot(loadedSnap, 38, out short mappedSlot));
        Assert.Equal((short)56, mappedSlot);
        Assert.NotNull(loadedSnap.Slots[56]);
        Assert.Equal(954, loadedSnap.Slots[56]!.Id);

        // S2F SetSlot moves stack into chest slot 0.
        using (var s2f = new MemoryStream())
        {
            s2f.WriteByte(2);
            WriteInt16BE(s2f, 0);
            WriteInt32BE(s2f, 954);
            s2f.WriteByte(2);
            WriteInt16BE(s2f, 3);
            WriteInt16BE(s2f, -1);
            WriteVarInt(s2f, 2);
            Assert.True(container.ApplySetSlot(s2f.ToArray()));
        }
        Assert.Equal(954, container.Snapshot().Slots[0]!.Id);

        // S32 ConfirmTransaction (accepted=false) parses cleanly and C0F matches 4-byte wire format.
        byte[] s32 = [2, 0, 7, 0];
        Assert.True(container.ApplyConfirmTransaction(s32, out byte txWin, out short txId, out bool accepted));
        Assert.Equal((byte)2, txWin);
        Assert.Equal((short)7, txId);
        Assert.False(accepted);

        byte[] c0f = Fml17Container.BuildConfirmTransactionPacket(txWin, txId, accepted: true);
        Assert.Equal(new byte[] { 2, 0, 7, 1 }, c0f);

        // C0E ClickWindow wire format round-trip with GTNH ItemStack.
        byte[] c0e = Fml17Container.BuildClickWindowPacket(2, 56, 0, 1, 1, loadedSnap.Slots[56], Fml17InventoryMode.gtnh);
        Assert.Equal((byte)2, c0e[0]);
        Assert.Equal((short)56, BinaryPrimitives.ReadInt16BigEndian(c0e.AsSpan(1, 2)));
        Assert.Equal((byte)0, c0e[3]);
        Assert.Equal((short)1, BinaryPrimitives.ReadInt16BigEndian(c0e.AsSpan(4, 2)));
        Assert.Equal((byte)1, c0e[6]);
        var stackReader = new Fml17StackReader(c0e.AsSpan(7), Fml17InventoryMode.gtnh);
        var decodedClicked = stackReader.ReadStack();
        Assert.NotNull(decodedClicked);
        Assert.Equal(954, decodedClicked!.Id);
        Assert.True(stackReader.AtEnd);

        // S2E CloseWindow resets state.
        Assert.True(container.ApplyCloseWindow([2]));
        Assert.False(container.Snapshot().IsOpen);
    }

    [Fact]
    public void MovementRoutesThroughClosedWoodenDoorAutoOpensItAndFindsNearestChest()
    {
        var reg = MakeRegistry(
            (1, "minecraft:stone"),
            (54, "minecraft:chest"),
            (64, "minecraft:wooden_door"),
            (71, "minecraft:iron_door"));
        var world = CreateFlatWorld(floorY: 63);

        // Build a wall across x=2 with a closed wooden door at (2, 64..65, 2) and chest inside at (5, 64, 2).
        for (int z = 0; z <= 5; z++)
        {
            SetBlock(world, 2, 64, z, 1);
            SetBlock(world, 2, 65, z, 1);
        }
        SetBlock(world, 2, 64, 2, 64, meta: 0); // closed lower wooden door (bit 2 == 0)
        SetBlock(world, 2, 65, 2, 64, meta: 8); // upper half
        SetBlock(world, 5, 64, 2, 54, meta: 4); // chest inside room

        // Iron door must remain solid, wooden door is interactive.
        Assert.True(Fml17Movement.IsInteractiveWoodenDoor("minecraft:wooden_door"));
        Assert.False(Fml17Movement.IsInteractiveWoodenDoor("minecraft:iron_door"));
        Assert.False(Fml17Movement.IsInteractiveWoodenDoor("minecraft:trapdoor"));

        // FindNearestBlocks finds the chest inside the house.
        var chests = world.FindNearestBlocks(reg, 0.5, 64.0, 2.5, "chest", radius: 16);
        Assert.Single(chests);
        Assert.Equal((5, 64, 2), (chests[0].X, chests[0].Y, chests[0].Z));

        // Approach chest from outside (0.5, 64, 2.5): A* plans path through the doorway!
        var mover = new Fml17Movement();
        var dataTypes = new DataTypes(5);
        mover.OnServerPosition(new Fml17Inventory.Position(0, new Location(0.5, 64.0 + Fml17Movement.EyeHeight, 2.5), 0f, 0f, true));
        Assert.True(mover.TryStartApproachBlock(world, reg, new Location(5, 64, 2), approachRadius: 2, out var plan, out string reason), reason);
        Assert.True(plan.Success);

        // Tick until mover encounters the closed door and emits C08 interact packet.
        bool emittedDoorInteract = false;
        for (int tick = 0; tick < 80; tick++)
        {
            var pkt = mover.NextTickPacket(dataTypes, sendIdleHeartbeat: true, world, reg, Fml17InventoryMode.gtnh);
            Assert.NotNull(pkt);
            if (pkt.Value.PacketType == PacketTypesOut.PlayerBlockPlacement)
            {
                emittedDoorInteract = true;
                int clickedX = BinaryPrimitives.ReadInt32BigEndian(pkt.Value.Payload.AsSpan(0, 4));
                int clickedY = pkt.Value.Payload[4];
                int clickedZ = BinaryPrimitives.ReadInt32BigEndian(pkt.Value.Payload.AsSpan(5, 4));
                Assert.Equal((2, 64, 2), (clickedX, clickedY, clickedZ));
                // Simulate server S23 opening the door (set bit 2 -> meta=4).
                SetBlock(world, 2, 64, 2, 64, meta: 4);
                break;
            }
        }
        Assert.True(emittedDoorInteract, "Expected movement controller to send C08 to open closed wooden door.");

        // Continue walking through the now-open door until reaching the chest.
        for (int tick = 0; tick < 120 && mover.Snapshot().Status == Fml17MoveStatus.Moving; tick++)
            mover.NextTickPacket(dataTypes, sendIdleHeartbeat: true, world, reg, Fml17InventoryMode.gtnh);

        var endSnap = mover.Snapshot();
        Assert.Equal(Fml17MoveStatus.Completed, endSnap.Status);
        Assert.True(endSnap.X >= 3.0, $"Expected mover to pass through doorway x=2, ended at x={endSnap.X}");
    }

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

    [Fact]
    public void AdoptsModdedS30WindowWithoutS2DTracksS31PropertiesAndBuildsLegacyLeaveBed()
    {
        var container = new Fml17Container(Fml17InventoryMode.gtnh);

        // Simulate a ModularUI / FML machine GUI opening via S30 directly (windowId=4, 3 machine slots + 36 player = 39).
        using (var s30 = new MemoryStream())
        {
            s30.WriteByte(4);
            WriteInt16BE(s30, 39);
            for (int i = 0; i < 39; i++)
            {
                if (i == 0)
                {
                    WriteInt32BE(s30, 15); // iron ore in input slot 0
                    s30.WriteByte(8);
                    WriteInt16BE(s30, 0);
                    WriteInt16BE(s30, -1);
                    WriteVarInt(s30, 8);
                }
                else
                {
                    WriteInt32BE(s30, -1);
                }
            }
            Assert.True(container.ApplyWindowItems(s30.ToArray()));
        }

        var beforeProp = container.Snapshot();
        container.ApplyWindowProperty(4, propertyId: 0, value: 1600); // burnTime
        container.ApplyWindowProperty(4, propertyId: 2, value: 120);  // cookProgress

        var snap = container.Snapshot();
        Assert.True(snap.IsOpen);
        Assert.Equal((byte)4, snap.WindowId);
        Assert.Equal(3, snap.ContainerSlotCount);
        Assert.Equal(39, snap.Slots.Length);
        Assert.Equal(15, snap.Slots[0]!.Id);
        Assert.Equal((short)1600, snap.Properties[0]);
        Assert.Equal((short)120, snap.Properties[2]);
        // S31 furnace/machine progress updates must not advance SlotRevision.
        Assert.Equal(beforeProp.SlotRevision, snap.SlotRevision);
        Assert.Equal(beforeProp.PropertyRevision + 2, snap.PropertyRevision);
        Assert.True(snap.Revision > beforeProp.Revision);

        // S32 transaction confirmation records confirmed action id separately from AllocateActionNumber.
        short allocated = container.AllocateActionNumber();
        Assert.Equal((short)0, container.Snapshot().LastConfirmedActionId);
        Assert.True(container.ApplyConfirmTransaction([4, 0, (byte)allocated, 1], out byte w, out short act, out bool acc));
        Assert.Equal((byte)4, w);
        Assert.Equal(allocated, act);
        Assert.True(acc);
        Assert.Equal(allocated, container.Snapshot().LastConfirmedActionId);

        // Verify 1.7.10 C0BPacketEntityAction leave-bed packet (9 bytes: int32 entityId, byte 3, int32 0).
        byte[] leaveBed = Fml17Container.BuildLegacyEntityActionPacket(entityId: 42, actionId: 3, auxData: 0);
        Assert.Equal(9, leaveBed.Length);
        Assert.Equal(42, BinaryPrimitives.ReadInt32BigEndian(leaveBed.AsSpan(0, 4)));
        Assert.Equal((byte)3, leaveBed[4]);
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(leaveBed.AsSpan(5, 4)));
    }

    private static void WriteVarString(Stream s, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        WriteVarInt(s, utf8.Length);
        s.Write(utf8);
    }
}
