using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Tests;

public sealed class Fml17MovementTests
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

    private static Fml17World CreateFlatWorld(int floorY = 63, int floorBlockId = 1, int chunkMin = -1, int chunkMax = 1)
    {
        var world = new Fml17World();
        int sectionIndex = floorY >> 4;
        ushort sectionMask = (ushort)(1 << sectionIndex);

        byte[] sectionIds = new byte[4096];
        int localY = floorY & 15;
        for (int lz = 0; lz < 16; lz++)
            for (int lx = 0; lx < 16; lx++)
                sectionIds[(localY << 8) | (lz << 4) | lx] = (byte)floorBlockId;

        using var idSlice = new MemoryStream();
        WriteInt32BE(idSlice, 0); // blockMasks int32 BE = 0 (8-bit IDs for all sections)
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

        for (int cx = chunkMin; cx <= chunkMax; cx++)
        {
            for (int cz = chunkMin; cz <= chunkMax; cz++)
            {
                using var s21 = new MemoryStream();
                WriteInt32BE(s21, cx);
                WriteInt32BE(s21, cz);
                s21.WriteByte(1); // forceUpdate
                WriteUInt16BE(s21, sectionMask);
                WriteInt32BE(s21, uncompressed.Length);
                WriteInt32BE(s21, compressed.Length);
                s21.Write(compressed);
                Assert.True(world.ApplyChunkData(s21.ToArray()));
            }
        }
        return world;
    }

    private static void SetBlock(Fml17World world, int x, int y, int z, int blockId, ushort meta = 0)
    {
        using var s23 = new MemoryStream();
        WriteInt64BE(s23, Fml17World.EncodeBlockPos(x, y, z));
        WriteInt32BE(s23, 2); // 2 managers: blockid + metadata
        WriteVarString(s23, "endlessids:blockid");
        WriteInt32BE(s23, blockId);
        WriteVarString(s23, "endlessids:metadata");
        WriteUInt16BE(s23, meta);
        Assert.True(world.ApplyBlockChange(s23.ToArray()));
    }

    [Fact]
    public void ClassifyBlockMapsVanillaAndUnknownModBlocksConservatively()
    {
        var reg = MakeRegistry(
            (1, "minecraft:stone"),
            (9, "minecraft:water"),
            (11, "minecraft:lava"),
            (31, "minecraft:tallgrass"),
            (50, "minecraft:torch"),
            (65, "minecraft:ladder"),
            (5000, "gregtech:gt.blockmachines"),
            (5001, "BiomesOPlenty:foliage"),
            (5002, "mod:liquid_acid"));

        Assert.Equal(Material.Air, Fml17Movement.ClassifyBlock(new Fml17BlockState(0, 0), reg));
        Assert.Equal(Material.Air, Fml17Movement.ClassifyBlock(new Fml17BlockState(31, 0), reg));
        Assert.Equal(Material.Air, Fml17Movement.ClassifyBlock(new Fml17BlockState(50, 0), reg));
        Assert.Equal(Material.Air, Fml17Movement.ClassifyBlock(new Fml17BlockState(5001, 0), reg));
        Assert.Equal(Material.Water, Fml17Movement.ClassifyBlock(new Fml17BlockState(9, 0), reg));
        Assert.Equal(Material.Lava, Fml17Movement.ClassifyBlock(new Fml17BlockState(11, 0), reg));
        Assert.Equal(Material.Lava, Fml17Movement.ClassifyBlock(new Fml17BlockState(5002, 0), reg));
        Assert.Equal(Material.Ladder, Fml17Movement.ClassifyBlock(new Fml17BlockState(65, 0), reg));
        Assert.Equal(Material.Stone, Fml17Movement.ClassifyBlock(new Fml17BlockState(5000, 0), reg));
        Assert.Equal(Material.Stone, Fml17Movement.ClassifyBlock(new Fml17BlockState(99999, 0), reg));
    }

    [Fact]
    public void PlanPathReusesMccAStarAndRoutesAroundHighIdModWallAndLava()
    {
        var reg = MakeRegistry(
            (1, "minecraft:stone"),
            (11, "minecraft:lava"),
            (5000, "gregtech:gt.blockmachines"));
        var world = CreateFlatWorld(floorY: 63, floorBlockId: 1);

        // Place a 2-high GT machine wall at x=2, z=-1..1 and lava at x=2, z=2.
        for (int z = -1; z <= 1; z++)
        {
            SetBlock(world, 2, 64, z, 5000);
            SetBlock(world, 2, 65, z, 5000);
        }
        SetBlock(world, 2, 63, 2, 11);

        var startFeet = new Location(0.5, 64.0, 0.5);
        var goalBlock = new Location(4, 64, 0);
        Fml17PathPlan plan = Fml17Movement.PlanPath(world, reg, startFeet, goalBlock, 0f, 0f);

        Assert.True(plan.Success, plan.Reason);
        Assert.NotEmpty(plan.Waypoints);
        Assert.NotEmpty(plan.Steps);

        // Every step must stay out of the machine wall (x=2, z=-1..1) and off the lava at (2, 63, 2).
        foreach (var step in plan.Steps)
        {
            int bx = (int)Math.Floor(step.X);
            int bz = (int)Math.Floor(step.Z);
            Assert.False(bx == 2 && bz is >= -1 and <= 1, $"Step entered machine wall at ({step.X}, {step.FeetY}, {step.Z})");
            Assert.False(bx == 2 && bz == 2, $"Step walked over lava at ({step.X}, {step.FeetY}, {step.Z})");
        }

        // End position reaches goal center.
        Fml17MoveStep last = plan.Steps[^1];
        Assert.InRange(Math.Abs(last.X - 4.5), 0, 0.05);
        Assert.InRange(Math.Abs(last.FeetY - 64.0), 0, 0.05);
        Assert.InRange(Math.Abs(last.Z - 0.5), 0, 0.05);

        // Step stride is safely bounded for 1.7.10 walking cadence.
        Location prev = startFeet;
        foreach (var step in plan.Steps)
        {
            Location cur = new(step.X, step.FeetY, step.Z);
            Assert.True(prev.Distance(cur) <= 0.35, $"Step too large: {prev} -> {cur}");
            prev = cur;
        }
    }

    [Fact]
    public void PlanPathClimbsOneBlockStepAndRespectsSafetyLimits()
    {
        var reg = MakeRegistry((1, "minecraft:stone"));
        var world = CreateFlatWorld(floorY: 63, floorBlockId: 1);

        // Build a 1-block raised platform at x=2..3, z=0.
        SetBlock(world, 2, 64, 0, 1);
        SetBlock(world, 3, 64, 0, 1);

        Fml17PathPlan climb = Fml17Movement.PlanPath(world, reg, new Location(0.5, 64.0, 0.5), new Location(3, 65, 0), 0f, 0f);
        Assert.True(climb.Success, climb.Reason);
        Assert.Equal(65.0, climb.Steps[^1].FeetY, precision: 3);

        // Reject target beyond 32-block distance cap.
        Fml17PathPlan tooFar = Fml17Movement.PlanPath(world, reg, new Location(0.5, 64.0, 0.5), new Location(40, 64, 0), 0f, 0f);
        Assert.False(tooFar.Success);
        Assert.StartsWith("distance_exceeds_limit", tooFar.Reason, StringComparison.Ordinal);

        // Reject unloaded chunk goal.
        Fml17PathPlan unloaded = Fml17Movement.PlanPath(world, reg, new Location(0.5, 64.0, 0.5), new Location(33, 64, 0), 0f, 0f);
        Assert.False(unloaded.Success);
    }

    [Fact]
    public void MovementControllerAbortsOnServerRubberbandAndEmitsValid17Packets()
    {
        var reg = MakeRegistry((1, "minecraft:stone"));
        var world = CreateFlatWorld(floorY: 63, floorBlockId: 1);
        var mover = new Fml17Movement();
        var dataTypes = new DataTypes(5);

        // Initial S08 carries stance Y = feetY + 1.62f.
        var initialPos = new Fml17Inventory.Position(0, new Location(0.5, 64.0 + Fml17Movement.EyeHeight, 0.5), 0f, 0f, true);
        Assert.False(mover.OnServerPosition(initialPos));

        Fml17PathPlan plan = Fml17Movement.PlanPath(world, reg, new Location(0.5, 64.0, 0.5), new Location(3, 64, 0), 0f, 0f);
        Assert.True(plan.Success);
        Assert.True(mover.TryStartPlan(plan, out _));
        Assert.Equal(Fml17MoveStatus.Moving, mover.Snapshot().Status);

        // Advance one tick -> should emit C06 or C04 with feetY and stance = feetY + 1.62f.
        var tick1 = mover.NextTickPacket(dataTypes, sendIdleHeartbeat: true);
        Assert.NotNull(tick1);
        Assert.True(tick1.Value.PacketType is PacketTypesOut.PlayerPosition or PacketTypesOut.PlayerPositionAndRotation);
        double wireFeetY = BinaryPrimitives.ReadDoubleBigEndian(tick1.Value.Payload.AsSpan(8, 8));
        double wireStance = BinaryPrimitives.ReadDoubleBigEndian(tick1.Value.Payload.AsSpan(16, 8));
        Assert.Equal(Fml17Movement.EyeHeight, wireStance - wireFeetY, precision: 5);

        // Server sends S08 rubberband -> must abort active movement immediately.
        var rollbackPos = new Fml17Inventory.Position(0, new Location(0.5, 64.0 + Fml17Movement.EyeHeight, 0.5), 10f, 0f, true);
        Assert.True(mover.OnServerPosition(rollbackPos));
        var snap = mover.Snapshot();
        Assert.Equal(Fml17MoveStatus.Rubberbanded, snap.Status);
        Assert.Equal(0, snap.RemainingSteps);
        Assert.Equal(1, snap.RubberbandCount);

        // Idle heartbeat cadence: 19 C03 packets followed by 1 C04 position refresh.
        for (int i = 0; i < 19; i++)
        {
            var idle = mover.NextTickPacket(dataTypes, sendIdleHeartbeat: true);
            Assert.NotNull(idle);
            Assert.Equal(PacketTypesOut.PlayerMovement, idle.Value.PacketType);
            Assert.Single(idle.Value.Payload);
        }
        var refresh = mover.NextTickPacket(dataTypes, sendIdleHeartbeat: true);
        Assert.NotNull(refresh);
        Assert.Equal(PacketTypesOut.PlayerPosition, refresh.Value.PacketType);
        Assert.Equal(33, refresh.Value.Payload.Length);
    }

    [Fact]
    public void LongRangeMultiHopNavigationTraversesMultipleChunksToGoal()
    {
        var reg = MakeRegistry((1, "minecraft:stone"));
        // 5x5 chunks = x in [-32..47], z in [-32..47]
        var world = CreateFlatWorld(floorY: 63, floorBlockId: 1, chunkMin: -2, chunkMax: 2);
        var mover = new Fml17Movement();
        var dataTypes = new DataTypes(5);

        mover.OnServerPosition(new Fml17Inventory.Position(0, new Location(-20.5, 64.0 + Fml17Movement.EyeHeight, -10.5), 0f, 0f, true));
        Assert.True(mover.TryStartLongRange(world, reg, new Location(30, 64, 20), out var firstHop, out string reason), reason);
        Assert.True(firstHop.Success);

        int guard = 0;
        while (mover.Snapshot().Status == Fml17MoveStatus.Moving && guard++ < 2000)
            mover.NextTickPacket(dataTypes, sendIdleHeartbeat: true, world, reg);

        var finalSnap = mover.Snapshot();
        Assert.True(
            finalSnap.Status == Fml17MoveStatus.Completed,
            $"Expected Completed, got {finalSnap.Status}, reason={finalSnap.LastReason}, pos=({finalSnap.X:F1},{finalSnap.FeetY:F1},{finalSnap.Z:F1}), hops={finalSnap.HopsCompleted}, rem={finalSnap.RemainingGoalDistance:F1}");
        Assert.True(finalSnap.HopsCompleted >= 2, $"Expected multiple hops, got {finalSnap.HopsCompleted}");
        Assert.True(finalSnap.RemainingGoalDistance <= 1.8, $"Ended too far from goal: {finalSnap.RemainingGoalDistance}");
        Assert.True(finalSnap.TotalDistanceWalked >= 50.0);
    }

    [Fact]
    public void PathingWalksThroughNonCollidingModBlocksWhileBlockingSolidAndHarmfulOnes()
    {
        var reg = MakeRegistry(
            (1, "minecraft:stone"),
            (2, "minecraft:grass"),
            (50, "TConstruct:decoration.stonetorch"),
            (51, "harvestcraft:pamcarrotCrop"),
            (52, "Botania:flower"),
            (53, "minecraft:fence_gate"),
            (54, "minecraft:snow_layer"),
            (55, "minecraft:fire"),
            (56, "BiomesOPlenty:thornBramble"),
            (57, "gregtech:gt.blockores2"));

        // Non-colliding mod & vanilla blocks are passable
        Assert.True(Fml17Movement.IsPassable(new Fml17BlockState(50, 0), reg));
        Assert.True(Fml17Movement.IsPassable(new Fml17BlockState(51, 0), reg));
        Assert.True(Fml17Movement.IsPassable(new Fml17BlockState(52, 0), reg));
        Assert.True(Fml17Movement.IsPassable(new Fml17BlockState(53, 4), reg)); // open fence gate
        Assert.False(Fml17Movement.IsPassable(new Fml17BlockState(53, 0), reg)); // closed fence gate
        Assert.True(Fml17Movement.IsPassable(new Fml17BlockState(54, 0), reg)); // thin snow
        Assert.False(Fml17Movement.IsPassable(new Fml17BlockState(54, 5), reg)); // deep snow

        // Solid grass block, GT ore, and harmful non-colliding blocks (fire/thorns) must NOT be passable
        Assert.False(Fml17Movement.IsPassable(new Fml17BlockState(2, 0), reg));
        Assert.False(Fml17Movement.IsPassable(new Fml17BlockState(55, 0), reg));
        Assert.False(Fml17Movement.IsPassable(new Fml17BlockState(56, 0), reg));
        Assert.False(Fml17Movement.IsPassable(new Fml17BlockState(57, 8855), reg));

        // Verify A* actually walks straight through a tunnel with a TConstruct stone torch in the middle
        var world = CreateFlatWorld(floorY: 63, floorBlockId: 1);
        SetBlock(world, 2, 64, 0, blockId: 50, meta: 0);
        var plan = Fml17Movement.PlanPath(world, reg, new Location(0.5, 64, 0.5), new Location(4, 64, 0), 0f, 0f);
        Assert.True(plan.Success, plan.Reason);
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
