using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using MinecraftClient.Mapping;
using Fml17InventoryMode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal enum Fml17BlockActionKind
{
    None,
    Place,
    Break
}

internal enum Fml17BlockActionState
{
    Idle,
    PendingConfirm,
    Digging,
    Confirmed,
    Cancelled,
    TimedOut,
    Failed
}

internal readonly record struct Fml17BlockActionSnapshot(
    Fml17BlockActionKind Kind,
    Fml17BlockActionState State,
    int X,
    int Y,
    int Z,
    byte Face,
    int TicksRemaining,
    string Detail);

/// <summary>
/// Bounded 1.7.10 block placement (C08) and single-block digging (C07 + C0A) controller for GTNH 2.9.3.
/// </summary>
internal sealed class Fml17BlockActions
{
    internal const double MaxReachBlocks = 4.5;
    internal const int DefaultDigDurationMs = 1500;
    internal const int MinDigDurationMs = 50;
    internal const int MaxDigDurationMs = 15000;
    internal const int PlaceConfirmTimeoutTicks = 40;
    internal const int BreakConfirmTimeoutTicks = 40;

    internal const byte FaceDown = 0;  // -Y
    internal const byte FaceUp = 1;    // +Y
    internal const byte FaceNorth = 2; // -Z
    internal const byte FaceSouth = 3; // +Z
    internal const byte FaceWest = 4;  // -X
    internal const byte FaceEast = 5;  // +X

    private static readonly HashSet<string> ReplaceableBlocks = new(StringComparer.Ordinal)
    {
        "minecraft:air",
        "minecraft:tallgrass",
        "minecraft:deadbush",
        "minecraft:snow_layer",
        "minecraft:water",
        "minecraft:flowing_water",
        "minecraft:lava",
        "minecraft:flowing_lava",
        "minecraft:fire",
        "minecraft:vine"
    };

    private static readonly HashSet<string> UnbreakableOrFluidBlocks = new(StringComparer.Ordinal)
    {
        "minecraft:air",
        "minecraft:bedrock",
        "minecraft:water",
        "minecraft:flowing_water",
        "minecraft:lava",
        "minecraft:flowing_lava",
        "minecraft:portal",
        "minecraft:end_portal",
        "minecraft:end_portal_frame",
        "minecraft:command_block"
    };

    private static readonly string[] ProtectedNameFragments =
    [
        "blockmachines",
        "machine",
        "chest",
        "controller",
        "cable",
        "pipe",
        "drawer",
        "barrel",
        "drive",
        "interface",
        "terminal",
        "spawner",
        "beacon"
    ];

    private sealed class ActiveDig
    {
        public required int X;
        public required int Y;
        public required int Z;
        public required byte Face;
        public required int RemainingTicks;
        public required int TicksElapsed;
    }

    private sealed class PendingConfirm
    {
        public required Fml17BlockActionKind Kind;
        public required int X;
        public required int Y;
        public required int Z;
        public required byte Face;
        public required int ExpectedPreviousId;
        public required int TimeoutTicks;
    }

    private readonly object sync = new();
    private ActiveDig? activeDig;
    private PendingConfirm? pendingConfirm;
    private Fml17BlockActionSnapshot lastSnapshot = new(
        Fml17BlockActionKind.None,
        Fml17BlockActionState.Idle,
        0, 0, 0, 0, 0,
        "ready");

    internal Fml17BlockActionSnapshot Snapshot()
    {
        lock (sync)
        {
            if (activeDig is { } dig)
            {
                return new Fml17BlockActionSnapshot(
                    Fml17BlockActionKind.Break,
                    Fml17BlockActionState.Digging,
                    dig.X, dig.Y, dig.Z, dig.Face,
                    dig.RemainingTicks,
                    lastSnapshot.Detail);
            }
            if (pendingConfirm is { } pending)
            {
                return new Fml17BlockActionSnapshot(
                    pending.Kind,
                    Fml17BlockActionState.PendingConfirm,
                    pending.X, pending.Y, pending.Z, pending.Face,
                    pending.TimeoutTicks,
                    lastSnapshot.Detail);
            }
            return lastSnapshot;
        }
    }

    internal void Reset()
    {
        lock (sync)
        {
            activeDig = null;
            pendingConfirm = null;
            lastSnapshot = new Fml17BlockActionSnapshot(
                Fml17BlockActionKind.None,
                Fml17BlockActionState.Idle,
                0, 0, 0, 0, 0,
                "reset");
        }
    }

    internal void OnBlockChanged(int x, int y, int z, Fml17BlockState newState)
    {
        lock (sync)
        {
            if (activeDig is { } dig && dig.X == x && dig.Y == y && dig.Z == z && newState.BlockId == 0)
            {
                activeDig = null;
                pendingConfirm = null;
                lastSnapshot = new Fml17BlockActionSnapshot(
                    Fml17BlockActionKind.Break,
                    Fml17BlockActionState.Confirmed,
                    x, y, z, dig.Face, 0,
                    "broken_early_by_server");
                return;
            }

            if (pendingConfirm is { } pending && pending.X == x && pending.Y == y && pending.Z == z)
            {
                if (pending.Kind == Fml17BlockActionKind.Place && newState.BlockId != 0 && newState.BlockId != pending.ExpectedPreviousId)
                {
                    pendingConfirm = null;
                    lastSnapshot = new Fml17BlockActionSnapshot(
                        Fml17BlockActionKind.Place,
                        Fml17BlockActionState.Confirmed,
                        x, y, z, pending.Face, 0,
                        $"placed_block_id={newState.BlockId}:{newState.Metadata}");
                }
                else if (pending.Kind == Fml17BlockActionKind.Break && newState.BlockId == 0)
                {
                    pendingConfirm = null;
                    lastSnapshot = new Fml17BlockActionSnapshot(
                        Fml17BlockActionKind.Break,
                        Fml17BlockActionState.Confirmed,
                        x, y, z, pending.Face, 0,
                        "broken_confirmed");
                }
            }
        }
    }

    internal bool ValidatePlace(
        Fml17World world,
        Fml17Registry? registry,
        Fml17Inventory? inventory,
        Fml17Inventory.Position position,
        int targetX,
        int targetY,
        int targetZ,
        int windowSlot,
        out int supportX,
        out int supportY,
        out int supportZ,
        out byte face,
        out Fml17ItemStack? heldStack,
        out string error)
    {
        supportX = supportY = supportZ = 0;
        face = FaceUp;
        heldStack = null;

        if (targetY is < 0 or > 255)
        {
            error = "y_out_of_bounds";
            return false;
        }
        if (windowSlot is < 36 or > 44)
        {
            error = "slot_must_be_36_to_44";
            return false;
        }
        if (inventory?.Current is not { } inv || windowSlot >= inv.Slots.Length || inv.Slots[windowSlot] is not { } stack || stack.Count <= 0)
        {
            error = $"hotbar_slot_{windowSlot}_empty";
            return false;
        }
        heldStack = stack;

        double dist = DistanceFromEyes(position, targetX, targetY, targetZ);
        if (dist > MaxReachBlocks)
        {
            error = $"out_of_reach({dist:F2}>{MaxReachBlocks:F1})";
            return false;
        }

        if (OverlapsPlayerBody(position, targetX, targetY, targetZ))
        {
            error = "target_overlaps_player";
            return false;
        }

        if (!world.TryGetBlock(targetX, targetY, targetZ, out Fml17BlockState targetState))
        {
            error = "target_chunk_unloaded";
            return false;
        }

        if (!IsReplaceable(targetState, registry))
        {
            error = $"target_occupied(id={targetState.BlockId})";
            return false;
        }

        if (!TryFindSupportBlock(world, registry, targetX, targetY, targetZ, out supportX, out supportY, out supportZ, out face))
        {
            error = "no_adjacent_support_block";
            return false;
        }

        double supportDist = DistanceFromEyes(position, supportX, supportY, supportZ);
        if (supportDist > MaxReachBlocks + 0.75)
        {
            error = $"support_out_of_reach({supportDist:F2})";
            return false;
        }

        error = string.Empty;
        return true;
    }

    internal void RecordPlaceSent(int targetX, int targetY, int targetZ, byte face, int previousBlockId)
    {
        lock (sync)
        {
            pendingConfirm = new PendingConfirm
            {
                Kind = Fml17BlockActionKind.Place,
                X = targetX,
                Y = targetY,
                Z = targetZ,
                Face = face,
                ExpectedPreviousId = previousBlockId,
                TimeoutTicks = PlaceConfirmTimeoutTicks
            };
            lastSnapshot = new Fml17BlockActionSnapshot(
                Fml17BlockActionKind.Place,
                Fml17BlockActionState.PendingConfirm,
                targetX, targetY, targetZ, face,
                PlaceConfirmTimeoutTicks,
                "sent_c08_waiting_s23");
        }
    }

    internal bool ValidateBreak(
        Fml17World world,
        Fml17Registry? registry,
        Fml17Inventory.Position position,
        int targetX,
        int targetY,
        int targetZ,
        int durationMs,
        bool force,
        out byte face,
        out int previousBlockId,
        out string error)
    {
        face = ChooseFacingFace(position, targetX, targetY, targetZ);
        previousBlockId = 0;

        if (targetY is < 0 or > 255)
        {
            error = "y_out_of_bounds";
            return false;
        }
        if (durationMs < MinDigDurationMs || durationMs > MaxDigDurationMs)
        {
            error = $"duration_ms_out_of_range({MinDigDurationMs}..{MaxDigDurationMs})";
            return false;
        }

        double dist = DistanceFromEyes(position, targetX, targetY, targetZ);
        if (dist > MaxReachBlocks)
        {
            error = $"out_of_reach({dist:F2}>{MaxReachBlocks:F1})";
            return false;
        }

        if (!world.TryGetBlock(targetX, targetY, targetZ, out Fml17BlockState targetState))
        {
            error = "target_chunk_unloaded";
            return false;
        }
        previousBlockId = targetState.BlockId;
        if (targetState.BlockId <= 0)
        {
            error = "target_is_air";
            return false;
        }

        string? blockName = null;
        registry?.Blocks.TryGetName(targetState.BlockId, out blockName);

        if (blockName != null && UnbreakableOrFluidBlocks.Contains(blockName))
        {
            error = $"unbreakable_or_fluid({blockName})";
            return false;
        }

        int fx = (int)Math.Floor(position.Location.X);
        int fy = (int)Math.Floor(position.Location.Y - Fml17Movement.EyeHeight);
        int fz = (int)Math.Floor(position.Location.Z);
        if (!force && targetX == fx && targetY == fy - 1 && targetZ == fz)
        {
            error = "refused_block_under_feet";
            return false;
        }

        if (!force && IsProtectedBlock(blockName))
        {
            error = $"protected_block({blockName})";
            return false;
        }

        error = string.Empty;
        return true;
    }

    internal void BeginDig(int targetX, int targetY, int targetZ, byte face, int durationMs)
    {
        int ticks = Math.Max(1, (int)Math.Ceiling(durationMs / 50.0));
        lock (sync)
        {
            pendingConfirm = null;
            activeDig = new ActiveDig
            {
                X = targetX,
                Y = targetY,
                Z = targetZ,
                Face = face,
                RemainingTicks = ticks,
                TicksElapsed = 0
            };
            lastSnapshot = new Fml17BlockActionSnapshot(
                Fml17BlockActionKind.Break,
                Fml17BlockActionState.Digging,
                targetX, targetY, targetZ, face,
                ticks,
                $"digging_{durationMs}ms");
        }
    }

    internal (int X, int Y, int Z, byte Face)? CancelDig()
    {
        lock (sync)
        {
            if (activeDig is not { } dig)
                return null;
            activeDig = null;
            pendingConfirm = null;
            lastSnapshot = new Fml17BlockActionSnapshot(
                Fml17BlockActionKind.Break,
                Fml17BlockActionState.Cancelled,
                dig.X, dig.Y, dig.Z, dig.Face, 0,
                "cancelled");
            return (dig.X, dig.Y, dig.Z, dig.Face);
        }
    }

    /// <summary>
    /// Advance digging/confirmation state by one 20 TPS tick.
    /// Returns packets to send on this tick (swing arm or finish digging).
    /// </summary>
    internal List<(PacketTypesOut PacketType, byte[] Payload)> Tick(int playerEntityId)
    {
        var packets = new List<(PacketTypesOut, byte[])>(2);
        lock (sync)
        {
            if (activeDig is { } dig)
            {
                dig.TicksElapsed++;
                dig.RemainingTicks--;
                if (dig.RemainingTicks <= 0)
                {
                    packets.Add((PacketTypesOut.PlayerDigging, BuildLegacyDiggingPacket(2, dig.X, dig.Y, dig.Z, dig.Face)));
                    if (playerEntityId != 0)
                        packets.Add((PacketTypesOut.Animation, BuildLegacySwingArmPacket(playerEntityId)));
                    activeDig = null;
                    pendingConfirm = new PendingConfirm
                    {
                        Kind = Fml17BlockActionKind.Break,
                        X = dig.X,
                        Y = dig.Y,
                        Z = dig.Z,
                        Face = dig.Face,
                        ExpectedPreviousId = 0,
                        TimeoutTicks = BreakConfirmTimeoutTicks
                    };
                    lastSnapshot = new Fml17BlockActionSnapshot(
                        Fml17BlockActionKind.Break,
                        Fml17BlockActionState.PendingConfirm,
                        dig.X, dig.Y, dig.Z, dig.Face,
                        BreakConfirmTimeoutTicks,
                        "sent_c07_finish_waiting_s23");
                }
                else if (dig.TicksElapsed % 5 == 0 && playerEntityId != 0)
                {
                    packets.Add((PacketTypesOut.Animation, BuildLegacySwingArmPacket(playerEntityId)));
                }
                return packets;
            }

            if (pendingConfirm is { } pending)
            {
                pending.TimeoutTicks--;
                if (pending.TimeoutTicks <= 0)
                {
                    pendingConfirm = null;
                    lastSnapshot = new Fml17BlockActionSnapshot(
                        pending.Kind,
                        Fml17BlockActionState.TimedOut,
                        pending.X, pending.Y, pending.Z, pending.Face, 0,
                        "s23_confirm_timeout");
                }
            }
        }
        return packets;
    }

    internal static bool TryFindSupportBlock(
        Fml17World world,
        Fml17Registry? registry,
        int targetX,
        int targetY,
        int targetZ,
        out int supportX,
        out int supportY,
        out int supportZ,
        out byte clickFace)
    {
        // Order: click top of block below, then horizontal neighbors, then bottom of block above.
        ReadOnlySpan<(int Dx, int Dy, int Dz, byte Face)> candidates =
        [
            (0, -1, 0, FaceUp),
            (0, 0, -1, FaceSouth),
            (0, 0, 1, FaceNorth),
            (-1, 0, 0, FaceEast),
            (1, 0, 0, FaceWest),
            (0, 1, 0, FaceDown)
        ];

        foreach (var (dx, dy, dz, face) in candidates)
        {
            int sx = targetX + dx;
            int sy = targetY + dy;
            int sz = targetZ + dz;
            if (sy is < 0 or > 255)
                continue;
            if (!world.TryGetBlock(sx, sy, sz, out Fml17BlockState state))
                continue;
            if (!IsReplaceable(state, registry))
            {
                supportX = sx;
                supportY = sy;
                supportZ = sz;
                clickFace = face;
                return true;
            }
        }

        supportX = supportY = supportZ = 0;
        clickFace = FaceUp;
        return false;
    }

    internal static (byte CursorX, byte CursorY, byte CursorZ) FaceHitCursor(byte face) => face switch
    {
        FaceDown => (8, 0, 8),
        FaceUp => (8, 16, 8),
        FaceNorth => (8, 8, 0),
        FaceSouth => (8, 8, 16),
        FaceWest => (0, 8, 8),
        FaceEast => (16, 8, 8),
        _ => (8, 8, 8)
    };

    /// <summary>
    /// Build 1.7.10 C08PacketPlayerBlockPlacement (0x08).
    /// GTNH 2.9.3 (EndlessIDs + ModularUI) writes ItemStack with int32 ID (-1 for null, skipping trailing VarInt),
    /// or for non-null stacks: int32 id, sbyte count, int16 damage, int16(-1) null NBT, VarInt count.
    /// For items carrying NBT, we send null (-1): NetHandlerPlayServer uses its authoritative held slot and
    /// automatically syncs the slot back via S2F SetSlot.
    /// </summary>
    internal static byte[] BuildLegacyPlacementPacket(
        int supportX,
        int supportY,
        int supportZ,
        byte face,
        Fml17ItemStack? heldStack,
        Fml17InventoryMode mode)
    {
        var (cx, cy, cz) = FaceHitCursor(face);
        return BuildLegacyPlacementPacket(supportX, supportY, supportZ, face, heldStack, mode, cx, cy, cz);
    }

    internal static byte[] BuildLegacyPlacementPacket(
        int supportX,
        int supportY,
        int supportZ,
        byte face,
        Fml17ItemStack? heldStack,
        Fml17InventoryMode mode,
        byte cursorX,
        byte cursorY,
        byte cursorZ)
    {
        var buf = new List<byte>(28);
        WriteInt32BigEndian(buf, supportX);
        buf.Add((byte)(supportY & 0xFF));
        WriteInt32BigEndian(buf, supportZ);
        buf.Add(face);

        WriteLegacyItemStack(buf, heldStack, mode);

        buf.Add(cursorX);
        buf.Add(cursorY);
        buf.Add(cursorZ);
        return buf.ToArray();
    }

    internal static void WriteLegacyItemStack(List<byte> buf, Fml17ItemStack? stack, Fml17InventoryMode mode)
    {
        bool int32Id = mode is Fml17InventoryMode.endlessids or Fml17InventoryMode.gtnh;
        bool modularUiCount = mode == Fml17InventoryMode.gtnh;

        // If null or carries NBT tags, emit empty marker (-1) so server uses authoritative slot without NBT drift.
        if (stack == null || stack.Tags != null || stack.Id < 0 || (!int32Id && stack.Id > short.MaxValue))
        {
            if (int32Id)
                WriteInt32BigEndian(buf, -1);
            else
                WriteInt16BigEndian(buf, -1);
            return;
        }

        if (int32Id)
            WriteInt32BigEndian(buf, stack.Id);
        else
            WriteInt16BigEndian(buf, (short)stack.Id);

        buf.Add((byte)(sbyte)Math.Clamp(stack.Count, 1, 127));
        WriteInt16BigEndian(buf, stack.Damage);
        WriteInt16BigEndian(buf, -1); // null NBTTagCompound
        if (modularUiCount)
            WriteVarInt(buf, stack.Count);
    }

    /// <summary>1.7.10 C07PacketPlayerDigging (0x07): byte status, int x, byte y, int z, byte face.</summary>
    internal static byte[] BuildLegacyDiggingPacket(byte status, int x, int y, int z, byte face)
    {
        byte[] packet = new byte[11];
        packet[0] = status;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1, 4), x);
        packet[5] = (byte)(y & 0xFF);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(6, 4), z);
        packet[10] = face;
        return packet;
    }

    /// <summary>1.7.10 C0APacketAnimation (0x0A): int entityId, byte animation (1 = swing arm).</summary>
    internal static byte[] BuildLegacySwingArmPacket(int playerEntityId)
    {
        byte[] packet = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), playerEntityId);
        packet[4] = 1;
        return packet;
    }

    internal static double DistanceFromEyes(Fml17Inventory.Position position, int blockX, int blockY, int blockZ)
    {
        double dx = (blockX + 0.5) - position.Location.X;
        double dy = (blockY + 0.5) - position.Location.Y;
        double dz = (blockZ + 0.5) - position.Location.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    internal static bool OverlapsPlayerBody(Fml17Inventory.Position position, int blockX, int blockY, int blockZ)
    {
        double px = position.Location.X;
        double feetY = position.Location.Y - Fml17Movement.EyeHeight;
        double pz = position.Location.Z;

        // Player AABB: [px-0.3, px+0.3] x [feetY, feetY+1.8] x [pz-0.3, pz+0.3]
        bool overlapX = (px + 0.3) > blockX && (px - 0.3) < (blockX + 1.0);
        bool overlapY = (feetY + 1.8) > blockY && feetY < (blockY + 1.0);
        bool overlapZ = (pz + 0.3) > blockZ && (pz - 0.3) < (blockZ + 1.0);
        return overlapX && overlapY && overlapZ;
    }

    internal static bool IsReplaceable(Fml17BlockState state, Fml17Registry? registry)
    {
        if (state.BlockId <= 0)
            return true;
        if (registry != null && registry.Blocks.TryGetName(state.BlockId, out string? name) && name != null)
            return ReplaceableBlocks.Contains(name);
        return false;
    }

    internal static bool IsProtectedBlock(string? blockName)
    {
        if (string.IsNullOrEmpty(blockName))
            return true; // Unknown block: require explicit force to break.
        string lower = blockName.ToLowerInvariant();
        foreach (string fragment in ProtectedNameFragments)
        {
            if (lower.Contains(fragment, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static byte ChooseFacingFace(Fml17Inventory.Position position, int targetX, int targetY, int targetZ)
    {
        double dx = position.Location.X - (targetX + 0.5);
        double dy = position.Location.Y - (targetY + 0.5);
        double dz = position.Location.Z - (targetZ + 0.5);
        double ax = Math.Abs(dx);
        double ay = Math.Abs(dy);
        double az = Math.Abs(dz);
        if (ay >= ax && ay >= az)
            return dy >= 0 ? FaceUp : FaceDown;
        if (ax >= az)
            return dx >= 0 ? FaceEast : FaceWest;
        return dz >= 0 ? FaceSouth : FaceNorth;
    }

    private static void WriteInt16BigEndian(List<byte> buf, short value)
    {
        Span<byte> tmp = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(tmp, value);
        buf.Add(tmp[0]);
        buf.Add(tmp[1]);
    }

    private static void WriteInt32BigEndian(List<byte> buf, int value)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(tmp, value);
        buf.Add(tmp[0]);
        buf.Add(tmp[1]);
        buf.Add(tmp[2]);
        buf.Add(tmp[3]);
    }

    private static void WriteVarInt(List<byte> buf, int value)
    {
        uint v = unchecked((uint)value);
        while ((v & ~0x7Fu) != 0)
        {
            buf.Add((byte)((v & 0x7Fu) | 0x80u));
            v >>= 7;
        }
        buf.Add((byte)v);
    }
}
