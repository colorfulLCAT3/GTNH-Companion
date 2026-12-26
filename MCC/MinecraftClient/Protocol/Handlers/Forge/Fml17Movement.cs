using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using MinecraftClient.Mapping;
using MinecraftClient.Mapping.BlockPalettes;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal enum Fml17MoveStatus
{
    Idle,
    Moving,
    Completed,
    Stopped,
    Rubberbanded,
    Failed
}

internal readonly record struct Fml17MoveStep(
    double X,
    double FeetY,
    double Z,
    float Yaw,
    float Pitch,
    bool OnGround,
    bool LookChanged);

internal readonly record struct Fml17PathPlan(
    bool Success,
    string Reason,
    Location StartFeet,
    Location GoalFeet,
    Location[] Waypoints,
    Fml17MoveStep[] Steps,
    double ProjectMs = 0,
    double AStarMs = 0);

internal readonly record struct Fml17MovementSnapshot(
    Fml17MoveStatus Status,
    bool HasPosition,
    double X,
    double FeetY,
    double Z,
    float Yaw,
    float Pitch,
    bool OnGround,
    int RemainingSteps,
    int TotalSteps,
    int RubberbandCount,
    Location? GoalFeet,
    string LastReason,
    int HopsCompleted = 0,
    int TotalStepsSent = 0,
    double TotalDistanceWalked = 0,
    double LastProjectMs = 0,
    double LastAStarMs = 0,
    double TotalPlanMs = 0,
    double RemainingGoalDistance = 0);

/// <summary>
/// 1.7.10 movement controller that reuses MCC's Movement.CalculatePath and Move2Steps
/// by projecting loaded Fml17World chunks into a temporary MCC World view.
/// Supports both single-hop short walks (up to 32 blocks) and multi-hop long-range navigation (up to 512 blocks).
/// </summary>
internal sealed class Fml17Movement
{
    internal const double EyeHeight = 1.62f;
    internal const int MaxMoveDistanceBlocks = 32;
    internal const int MaxLongRangeDistanceBlocks = 512;
    internal const int HopDistanceBlocks = 20;
    internal const int MaxHopsPerNavigation = 64;
    internal const int MaxConsecutiveRubberbands = 4;
    internal const int StepsPerBlock = 5;
    internal const int MaxStepQueueLength = 2048;
    internal static readonly TimeSpan DefaultPathTimeout = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> PassableBlockNames = new(StringComparer.Ordinal)
    {
        "minecraft:air",
        "minecraft:tallgrass",
        "minecraft:deadbush",
        "minecraft:yellow_flower",
        "minecraft:red_flower",
        "minecraft:brown_mushroom",
        "minecraft:red_mushroom",
        "minecraft:double_plant",
        "minecraft:torch",
        "minecraft:redstone_torch",
        "minecraft:unlit_redstone_torch",
        "minecraft:snow_layer",
        "minecraft:wheat",
        "minecraft:carrots",
        "minecraft:potatoes",
        "minecraft:reeds",
        "minecraft:sapling",
        "minecraft:lever",
        "minecraft:stone_button",
        "minecraft:wooden_button",
        "minecraft:standing_sign",
        "minecraft:wall_sign",
        "minecraft:rail",
        "minecraft:golden_rail",
        "minecraft:detector_rail",
        "minecraft:activator_rail",
        "minecraft:redstone_wire",
        "minecraft:carpet",
        "minecraft:wooden_pressure_plate",
        "minecraft:stone_pressure_plate",
        "minecraft:light_weighted_pressure_plate",
        "minecraft:heavy_weighted_pressure_plate",
        "minecraft:tripwire",
        "minecraft:tripwire_hook",
        "minecraft:pumpkin_stem",
        "minecraft:melon_stem",
        "minecraft:nether_wart",
        "minecraft:flower_pot",
        "minecraft:unpowered_repeater",
        "minecraft:powered_repeater",
        "minecraft:unpowered_comparator",
        "minecraft:powered_comparator",
        "minecraft:standing_banner",
        "minecraft:wall_banner",
        "TConstruct:decoration.stonetorch",
        "Thaumcraft:blockAiry",
        "Thaumcraft:blockCandle",
        "Railcraft:track",
        "GalacticraftCore:tile.glowstoneTorch",
        "CarpentersBlocks:blockCarpentersTorch",
        "TwilightForest:tile.TFPlant",
        "TwilightForest:tile.TFFirefly",
        "TwilightForest:tile.TFCicada",
        "TwilightForest:tile.TFMoonworm",
        "TwilightForest:tile.TFSapling",
        "BiomesOPlenty:foliage",
        "BiomesOPlenty:plants",
        "BiomesOPlenty:flowers",
        "BiomesOPlenty:flowers2",
        "BiomesOPlenty:coral1",
        "BiomesOPlenty:coral2",
        "BiomesOPlenty:mushrooms",
        "BiomesOPlenty:moss",
        "BiomesOPlenty:ivy",
        "BiomesOPlenty:willow"
    };

    private static readonly string[] HarmfulNameFragments =
    [
        "lava", "fire", "acid", "quicksand", "poison", "thorn", "cactus",
        "spike", "web", "portal", "bramble", "nettle", "briar"
    ];

    private static readonly string[] SolidOverrideFragments =
    [
        "ore", "plank", "wood", "log", "brick", "glass", "wall", "fence",
        "stair", "slab", "chest", "machine", "cable", "pipe", "frame",
        "pillar", "anvil", "bed", "furnace", "table", "hopper", "piston",
        "dispenser", "dropper", "crate", "barrel", "drawer", "tank",
        "casing", "hull", "leaves", "leaf", "sand", "gravel", "clay",
        "dirt", "cobble", "obsidian", "bedrock", "ice", "wool", "sponge",
        "bookshelf", "hay", "melon_block", "pumpkin", "mushroom_block",
        "lamp", "lantern", "glowstone"
    ];

    private static readonly string[] NoCollisionLocalFragments =
    [
        "torch", "flower", "sapling", "tallgrass", "shortgrass", "longgrass",
        "fern", "crop", "mushroom", "glowshroom", "ivy", "moss", "rail",
        "track", "sign", "button", "lever", "pressure_plate", "pressureplate",
        "carpet", "candle", "firefly", "cicada", "moonworm", "foliage",
        "weeds", "reed", "sprout", "banner", "garden"
    ];

    private static readonly HashSet<string> LiquidBlockNames = new(StringComparer.Ordinal)
    {
        "minecraft:water",
        "minecraft:flowing_water"
    };

    private static readonly HashSet<string> HarmfulBlockNames = new(StringComparer.Ordinal)
    {
        "minecraft:lava",
        "minecraft:flowing_lava",
        "minecraft:fire",
        "minecraft:cactus",
        "minecraft:web",
        "minecraft:portal",
        "minecraft:end_portal"
    };

    private static readonly HashSet<string> ClimbableBlockNames = new(StringComparer.Ordinal)
    {
        "minecraft:ladder",
        "minecraft:vine"
    };

    private readonly record struct PaletteBlocks(Block Air, Block Solid, Block Water, Block Harmful, Block Climbable);
    private static readonly ConcurrentDictionary<BlockPalette, PaletteBlocks> PaletteBlockCache = new();

    private readonly object sync = new();
    private readonly Queue<Fml17MoveStep> pendingSteps = new();
    private Fml17Inventory.Position? currentPosition;
    private Location? currentGoalFeet;
    private Location? longRangeGoalBlock;
    private Fml17MoveStatus status = Fml17MoveStatus.Idle;
    private int totalSteps;
    private int rubberbandCount;
    private int consecutiveRubberbands;
    private int replanCooldownTicks;
    private int doorOpenCooldownTicks;
    private int doorOpenRetries;
    private (int X, int Y, int Z)? lastDoorAttempt;
    private int hopsCompleted;
    private int totalStepsSent;
    private double totalDistanceWalked;
    private double lastProjectMs;
    private double lastAStarMs;
    private double totalPlanMs;
    private int idleTicksSincePositionRefresh;
    private string lastReason = "ready";

    internal Fml17Inventory.Position? CurrentPosition
    {
        get { lock (sync) return currentPosition; }
    }

    internal Fml17MovementSnapshot Snapshot()
    {
        lock (sync)
        {
            if (currentPosition is not { } pos)
            {
                return new Fml17MovementSnapshot(
                    status,
                    HasPosition: false,
                    0, 0, 0, 0, 0, false,
                    pendingSteps.Count,
                    totalSteps,
                    rubberbandCount,
                    longRangeGoalBlock ?? currentGoalFeet,
                    lastReason,
                    hopsCompleted,
                    totalStepsSent,
                    totalDistanceWalked,
                    lastProjectMs,
                    lastAStarMs,
                    totalPlanMs,
                    0);
            }

            double feetY = pos.Location.Y - EyeHeight;
            Location? target = longRangeGoalBlock ?? currentGoalFeet;
            double remDist = target is { } g
                ? new Location(pos.Location.X, feetY, pos.Location.Z).Distance(
                    new Location(Math.Floor(g.X) + 0.5, Math.Floor(g.Y), Math.Floor(g.Z) + 0.5))
                : 0;

            return new Fml17MovementSnapshot(
                status,
                HasPosition: true,
                pos.Location.X,
                feetY,
                pos.Location.Z,
                pos.Yaw,
                pos.Pitch,
                pos.OnGround,
                pendingSteps.Count,
                totalSteps,
                rubberbandCount,
                target,
                lastReason,
                hopsCompleted,
                totalStepsSent,
                totalDistanceWalked,
                lastProjectMs,
                lastAStarMs,
                totalPlanMs,
                remDist);
        }
    }

    internal void Reset()
    {
        lock (sync)
        {
            pendingSteps.Clear();
            currentPosition = null;
            currentGoalFeet = null;
            longRangeGoalBlock = null;
            status = Fml17MoveStatus.Idle;
            totalSteps = 0;
            rubberbandCount = 0;
            consecutiveRubberbands = 0;
            replanCooldownTicks = 0;
            doorOpenCooldownTicks = 0;
            doorOpenRetries = 0;
            lastDoorAttempt = null;
            hopsCompleted = 0;
            totalStepsSent = 0;
            totalDistanceWalked = 0;
            lastProjectMs = 0;
            lastAStarMs = 0;
            totalPlanMs = 0;
            idleTicksSincePositionRefresh = 0;
            lastReason = "reset";
        }
    }

    /// <summary>
    /// Handle authoritative S08 PlayerPositionAndLook from server.
    /// Aborts current step queue immediately so we never fight a server rollback.
    /// In multi-hop navigation, allows up to MaxConsecutiveRubberbands automatic replans after a short settle delay.
    /// </summary>
    internal bool OnServerPosition(Fml17Inventory.Position position)
    {
        lock (sync)
        {
            bool wasMoving = pendingSteps.Count > 0 || status == Fml17MoveStatus.Moving;
            currentPosition = position;
            idleTicksSincePositionRefresh = 0;
            if (wasMoving)
            {
                pendingSteps.Clear();
                rubberbandCount++;
                consecutiveRubberbands++;
                if (longRangeGoalBlock != null && consecutiveRubberbands <= MaxConsecutiveRubberbands)
                {
                    // Pause briefly, then replan from the server's authoritative position.
                    replanCooldownTicks = 6;
                    status = Fml17MoveStatus.Moving;
                    lastReason = $"rubberband_replan_{consecutiveRubberbands}";
                }
                else
                {
                    longRangeGoalBlock = null;
                    status = Fml17MoveStatus.Rubberbanded;
                    lastReason = "server_position_correction";
                }
                return true;
            }
            return false;
        }
    }

    internal void UpdateRotation(float yaw, float pitch)
    {
        lock (sync)
        {
            if (currentPosition is { } pos)
                currentPosition = pos with { Yaw = yaw, Pitch = pitch };
        }
    }

    internal void Stop(string reason = "stopped")
    {
        lock (sync)
        {
            bool hadPending = pendingSteps.Count > 0 || status == Fml17MoveStatus.Moving || longRangeGoalBlock != null;
            pendingSteps.Clear();
            currentGoalFeet = null;
            longRangeGoalBlock = null;
            replanCooldownTicks = 0;
            status = hadPending ? Fml17MoveStatus.Stopped : Fml17MoveStatus.Idle;
            lastReason = reason;
        }
    }

    internal bool TryStartPlan(Fml17PathPlan plan, out string reason)
    {
        if (!plan.Success)
        {
            reason = plan.Reason;
            return false;
        }

        lock (sync)
        {
            if (currentPosition == null)
            {
                reason = "no_position";
                return false;
            }

            pendingSteps.Clear();
            foreach (var step in plan.Steps)
                pendingSteps.Enqueue(step);

            longRangeGoalBlock = null;
            currentGoalFeet = plan.GoalFeet;
            totalSteps = plan.Steps.Length;
            consecutiveRubberbands = 0;
            replanCooldownTicks = 0;
            doorOpenCooldownTicks = 0;
            doorOpenRetries = 0;
            lastDoorAttempt = null;
            hopsCompleted = 0;
            totalStepsSent = 0;
            totalDistanceWalked = 0;
            lastProjectMs = plan.ProjectMs;
            lastAStarMs = plan.AStarMs;
            totalPlanMs = plan.ProjectMs + plan.AStarMs;

            if (pendingSteps.Count == 0)
            {
                status = Fml17MoveStatus.Completed;
                lastReason = "already_at_goal";
            }
            else
            {
                status = Fml17MoveStatus.Moving;
                lastReason = "moving";
            }
            reason = lastReason;
            return true;
        }
    }

    internal bool TryStartLongRange(
        Fml17World world,
        Fml17Registry? registry,
        Location finalGoalBlock,
        out Fml17PathPlan firstHop,
        out string reason)
    {
        Fml17Inventory.Position? pos;
        lock (sync)
            pos = currentPosition;

        if (pos == null)
        {
            firstHop = FailedPlan("no_position", default, finalGoalBlock);
            reason = "no_position";
            return false;
        }

        Location startFeet = new(pos.Location.X, pos.Location.Y - EyeHeight, pos.Location.Z);
        Location finalGoalFeet = new(Math.Floor(finalGoalBlock.X) + 0.5, Math.Floor(finalGoalBlock.Y), Math.Floor(finalGoalBlock.Z) + 0.5);
        double totalDist = startFeet.Distance(finalGoalFeet);
        if (totalDist > MaxLongRangeDistanceBlocks)
        {
            reason = $"distance_exceeds_limit({totalDist:F1}>{MaxLongRangeDistanceBlocks})";
            firstHop = FailedPlan(reason, startFeet, finalGoalFeet);
            return false;
        }

        firstHop = PlanNextHop(world, registry, startFeet, finalGoalBlock, pos.Yaw, pos.Pitch);
        if (!firstHop.Success)
        {
            reason = firstHop.Reason;
            return false;
        }

        lock (sync)
        {
            pendingSteps.Clear();
            foreach (var step in firstHop.Steps)
                pendingSteps.Enqueue(step);

            longRangeGoalBlock = finalGoalBlock;
            currentGoalFeet = firstHop.GoalFeet;
            totalSteps = firstHop.Steps.Length;
            consecutiveRubberbands = 0;
            replanCooldownTicks = 0;
            doorOpenCooldownTicks = 0;
            doorOpenRetries = 0;
            lastDoorAttempt = null;
            hopsCompleted = 0;
            totalStepsSent = 0;
            totalDistanceWalked = 0;
            lastProjectMs = firstHop.ProjectMs;
            lastAStarMs = firstHop.AStarMs;
            totalPlanMs = firstHop.ProjectMs + firstHop.AStarMs;

            if (pendingSteps.Count == 0)
            {
                longRangeGoalBlock = null;
                status = Fml17MoveStatus.Completed;
                lastReason = "already_at_goal";
            }
            else
            {
                status = Fml17MoveStatus.Moving;
                lastReason = "navigating";
            }
            reason = lastReason;
            return true;
        }
    }

    /// <summary>
    /// Plan and start a walk to stand adjacent to a solid block (e.g. a chest or machine),
    /// stopping at the closest standable tile within approachRadius blocks (supports walking through wooden doors).
    /// </summary>
    internal bool TryStartApproachBlock(
        Fml17World world,
        Fml17Registry? registry,
        Location targetBlock,
        int approachRadius,
        out Fml17PathPlan plan,
        out string reason)
    {
        Fml17Inventory.Position? pos;
        lock (sync)
            pos = currentPosition;

        if (pos == null)
        {
            plan = FailedPlan("no_position", default, targetBlock);
            reason = "no_position";
            return false;
        }

        Location startFeet = new(pos.Location.X, pos.Location.Y - EyeHeight, pos.Location.Z);
        Location targetCenter = new(Math.Floor(targetBlock.X) + 0.5, Math.Floor(targetBlock.Y), Math.Floor(targetBlock.Z) + 0.5);
        int tx = (int)Math.Floor(targetBlock.X);
        int ty = (int)Math.Floor(targetBlock.Y);
        int tz = (int)Math.Floor(targetBlock.Z);

        // Pick best standable tile near the target block (prefer horizontal neighbors within approachRadius).
        Location? standTile = FindBestStandableNear(world, registry, tx, ty, tz, Math.Clamp(approachRadius, 1, 4), targetCenter);
        if (standTile == null)
        {
            plan = FailedPlan("no_standable_spot_near_target", startFeet, targetCenter);
            reason = plan.Reason;
            return false;
        }

        double dist = startFeet.Distance(new Location(standTile.Value.X + 0.5, standTile.Value.Y, standTile.Value.Z + 0.5));
        if (dist <= MaxMoveDistanceBlocks)
        {
            plan = PlanPath(world, registry, startFeet, standTile.Value, pos.Yaw, pos.Pitch);
            if (!plan.Success)
                plan = PlanPathInternal(world, registry, startFeet, targetBlock, pos.Yaw, pos.Pitch, maxOffset: Math.Clamp(approachRadius, 1, 3), DefaultPathTimeout);
            if (!plan.Success)
            {
                reason = plan.Reason;
                return false;
            }
            return TryStartPlan(plan, out reason);
        }

        return TryStartLongRange(world, registry, standTile.Value, out plan, out reason);
    }

    internal static bool IsInteractiveWoodenDoor(string? blockName)
    {
        if (string.IsNullOrEmpty(blockName))
            return false;
        if (blockName.Equals("minecraft:wooden_door", StringComparison.Ordinal))
            return true;
        string lower = blockName.ToLowerInvariant();
        if (!lower.Contains("door", StringComparison.Ordinal))
            return false;
        if (lower.Contains("iron", StringComparison.Ordinal) ||
            lower.Contains("steel", StringComparison.Ordinal) ||
            lower.Contains("trapdoor", StringComparison.Ordinal) ||
            lower.Contains("trap_door", StringComparison.Ordinal))
            return false;
        return true;
    }

    /// <summary>
    /// Check 1.7.10 door open state: bit 3 (8) marks upper half; bit 2 (4) of lower half marks open.
    /// </summary>
    internal static bool IsDoorOpen(Fml17World world, int x, int y, int z, Fml17BlockState state)
    {
        ushort lowerMeta = state.Metadata;
        if ((lowerMeta & 8) != 0 && y > 0 && world.TryGetBlock(x, y - 1, z, out var lowerState))
            lowerMeta = lowerState.Metadata;
        return (lowerMeta & 4) != 0;
    }

    internal static (int X, int Y, int Z)? FindClosedWoodenDoorAhead(
        Fml17World world,
        Fml17Registry? registry,
        Location currentFeet,
        IEnumerable<Fml17MoveStep> upcomingSteps)
    {
        if (registry == null)
            return null;

        // Check current feet/head plus the next few micro-steps (including +/-0.35 player hitbox margin)
        // so we right-click a closed wooden door ~0.8 blocks before our bounding box touches it.
        var checkedCoords = new HashSet<(int X, int Y, int Z)>();

        (int X, int Y, int Z)? ProbePoint(double px, double py, double pz)
        {
            int by = (int)Math.Floor(py);
            ReadOnlySpan<double> offsets = [0.0, 0.35, -0.35];
            foreach (double ox in offsets)
            {
                int bx = (int)Math.Floor(px + ox);
                foreach (double oz in offsets)
                {
                    int bz = (int)Math.Floor(pz + oz);
                    for (int dy = 0; dy <= 1; dy++)
                    {
                        int wy = by + dy;
                        if (wy is < 0 or > 255)
                            continue;
                        if (!checkedCoords.Add((bx, wy, bz)))
                            continue;
                        if (!world.TryGetBlock(bx, wy, bz, out var st) || st.BlockId <= 0)
                            continue;
                        if (!registry.Blocks.TryGetName(st.BlockId, out string? name) || !IsInteractiveWoodenDoor(name))
                            continue;
                        if (!IsDoorOpen(world, bx, wy, bz, st))
                        {
                            int clickY = ((st.Metadata & 8) != 0 && wy > 0) ? wy - 1 : wy;
                            return (bx, clickY, bz);
                        }
                    }
                }
            }
            return null;
        }

        if (ProbePoint(currentFeet.X, currentFeet.Y, currentFeet.Z) is { } curDoor)
            return curDoor;

        int lookahead = 0;
        foreach (var step in upcomingSteps)
        {
            if (ProbePoint(step.X, step.FeetY, step.Z) is { } stepDoor)
                return stepDoor;
            if (++lookahead >= 6)
                break;
        }
        return null;
    }

    /// <summary>
    /// Advance movement by one 20 TPS tick. Automatically plans subsequent hops for multi-hop navigation
    /// and can right-click closed wooden doors directly in the path before stepping through.
    /// </summary>
    internal (PacketTypesOut PacketType, byte[] Payload, Fml17Inventory.Position UpdatedPosition)? NextTickPacket(
        DataTypes dataTypes,
        bool sendIdleHeartbeat,
        Fml17World? world = null,
        Fml17Registry? registry = null,
        Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode inventoryMode = Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode.gtnh)
    {
        Location? needNextHopGoal = null;
        Fml17Inventory.Position? snapshotPos = null;

        lock (sync)
        {
            if (currentPosition is not { } pos)
                return null;

            if (doorOpenCooldownTicks > 0)
                doorOpenCooldownTicks--;

            if (pendingSteps.Count > 0)
            {
                if (world != null && registry != null)
                {
                    Location curFeet = new(pos.Location.X, pos.Location.Y - EyeHeight, pos.Location.Z);
                    if (FindClosedWoodenDoorAhead(world, registry, curFeet, pendingSteps) is { } doorPos)
                    {
                        if (doorOpenCooldownTicks > 0)
                        {
                            // Wait for server S23 door state update while keeping heartbeat alive.
                            return sendIdleHeartbeat
                                ? (PacketTypesOut.PlayerMovement, new byte[] { pos.OnGround ? (byte)1 : (byte)0 }, pos)
                                : null;
                        }

                        if (lastDoorAttempt == doorPos)
                            doorOpenRetries++;
                        else
                        {
                            lastDoorAttempt = doorPos;
                            doorOpenRetries = 1;
                        }

                        if (doorOpenRetries > 4)
                        {
                            pendingSteps.Clear();
                            longRangeGoalBlock = null;
                            status = Fml17MoveStatus.Failed;
                            lastReason = $"door_blocked({doorPos.X},{doorPos.Y},{doorPos.Z})";
                            return null;
                        }

                        doorOpenCooldownTicks = 8;
                        byte face = Fml17BlockActions.ChooseFacingFace(pos, doorPos.X, doorPos.Y, doorPos.Z);
                        byte[] interactPayload = Fml17BlockActions.BuildLegacyPlacementPacket(
                            doorPos.X, doorPos.Y, doorPos.Z, face, heldStack: null, inventoryMode);
                        return (PacketTypesOut.PlayerBlockPlacement, interactPayload, pos);
                    }
                    else
                    {
                        lastDoorAttempt = null;
                        doorOpenRetries = 0;
                    }
                }

                Fml17MoveStep step = pendingSteps.Dequeue();
                double prevFeetY = pos.Location.Y - EyeHeight;
                double dx = step.X - pos.Location.X;
                double dy = step.FeetY - prevFeetY;
                double dz = step.Z - pos.Location.Z;
                totalDistanceWalked += Math.Sqrt(dx * dx + dy * dy + dz * dz);
                totalStepsSent++;
                consecutiveRubberbands = 0;

                var updated = new Fml17Inventory.Position(
                    pos.Dimension,
                    new Location(step.X, step.FeetY + EyeHeight, step.Z),
                    step.LookChanged ? step.Yaw : pos.Yaw,
                    step.LookChanged ? step.Pitch : pos.Pitch,
                    step.OnGround);

                currentPosition = updated;
                idleTicksSincePositionRefresh = 0;

                if (pendingSteps.Count == 0)
                {
                    if (longRangeGoalBlock is { } finalGoal)
                    {
                        hopsCompleted++;
                        Location finalCenter = new(Math.Floor(finalGoal.X) + 0.5, Math.Floor(finalGoal.Y), Math.Floor(finalGoal.Z) + 0.5);
                        double distToFinal = new Location(step.X, step.FeetY, step.Z).Distance(finalCenter);
                        if (distToFinal <= 1.8)
                        {
                            longRangeGoalBlock = null;
                            status = Fml17MoveStatus.Completed;
                            lastReason = "arrived_final_goal";
                        }
                        else if (hopsCompleted >= MaxHopsPerNavigation)
                        {
                            longRangeGoalBlock = null;
                            status = Fml17MoveStatus.Failed;
                            lastReason = "max_hops_reached";
                        }
                        else
                        {
                            replanCooldownTicks = 1; // Plan next hop on the very next tick.
                        }
                    }
                    else
                    {
                        status = Fml17MoveStatus.Completed;
                        lastReason = "arrived";
                    }
                }

                if (step.LookChanged)
                {
                    return (
                        PacketTypesOut.PlayerPositionAndRotation,
                        BuildC06Payload(dataTypes, step.X, step.FeetY, step.Z, updated.Yaw, updated.Pitch, step.OnGround),
                        updated);
                }

                return (
                    PacketTypesOut.PlayerPosition,
                    BuildC04Payload(dataTypes, step.X, step.FeetY, step.Z, step.OnGround),
                    updated);
            }

            if (longRangeGoalBlock is { } pendingGoal && status == Fml17MoveStatus.Moving)
            {
                if (replanCooldownTicks > 0)
                {
                    replanCooldownTicks--;
                }
                else
                {
                    needNextHopGoal = pendingGoal;
                    snapshotPos = pos;
                }
            }
        }

        // Plan next hop outside lock so S08 updates are never blocked.
        if (needNextHopGoal is { } goal && snapshotPos is { } p && world != null)
        {
            Location startFeet = new(p.Location.X, p.Location.Y - EyeHeight, p.Location.Z);
            Fml17PathPlan hop = PlanNextHop(world, registry, startFeet, goal, p.Yaw, p.Pitch);
            lock (sync)
            {
                if (longRangeGoalBlock == goal && status == Fml17MoveStatus.Moving)
                {
                    lastProjectMs = hop.ProjectMs;
                    lastAStarMs = hop.AStarMs;
                    totalPlanMs += hop.ProjectMs + hop.AStarMs;
                    if (hop.Success && hop.Steps.Length > 0)
                    {
                        foreach (var s in hop.Steps)
                            pendingSteps.Enqueue(s);
                        currentGoalFeet = hop.GoalFeet;
                        totalSteps += hop.Steps.Length;
                        lastReason = $"hop_{hopsCompleted + 1}";
                    }
                    else if (hop.Success && hop.Steps.Length == 0)
                    {
                        longRangeGoalBlock = null;
                        status = Fml17MoveStatus.Completed;
                        lastReason = "arrived_final_goal";
                    }
                    else
                    {
                        longRangeGoalBlock = null;
                        status = Fml17MoveStatus.Failed;
                        lastReason = $"hop_failed:{hop.Reason}";
                    }
                }
            }
        }

        lock (sync)
        {
            if (currentPosition is not { } pos || !sendIdleHeartbeat)
                return null;

            idleTicksSincePositionRefresh++;
            if (idleTicksSincePositionRefresh >= 20)
            {
                idleTicksSincePositionRefresh = 0;
                double feetY = pos.Location.Y - EyeHeight;
                return (
                    PacketTypesOut.PlayerPosition,
                    BuildC04Payload(dataTypes, pos.Location.X, feetY, pos.Location.Z, pos.OnGround),
                    pos);
            }

            return (
                PacketTypesOut.PlayerMovement,
                new byte[] { pos.OnGround ? (byte)1 : (byte)0 },
                pos);
        }
    }

    internal static Fml17PathPlan PlanNextHop(
        Fml17World sourceWorld,
        Fml17Registry? registry,
        Location startFeet,
        Location finalGoalBlock,
        float currentYaw,
        float currentPitch,
        TimeSpan? timeout = null)
    {
        Location finalGoalFeet = new(
            Math.Floor(finalGoalBlock.X) + 0.5,
            Math.Floor(finalGoalBlock.Y),
            Math.Floor(finalGoalBlock.Z) + 0.5);

        double distToFinal = startFeet.Distance(finalGoalFeet);
        if (distToFinal <= 1.2)
            return new Fml17PathPlan(true, "already_at_goal", startFeet, finalGoalFeet, Array.Empty<Location>(), Array.Empty<Fml17MoveStep>());

        // Close enough to target directly if its chunk is loaded.
        int gx = (int)Math.Floor(finalGoalFeet.X);
        int gy = (int)Math.Floor(finalGoalFeet.Y);
        int gz = (int)Math.Floor(finalGoalFeet.Z);
        if (distToFinal <= 26.0 && sourceWorld.IsChunkLoaded(gx >> 4, gz >> 4))
        {
            var direct = PlanPathInternal(sourceWorld, registry, startFeet, finalGoalBlock, currentYaw, currentPitch, maxOffset: 0, timeout ?? DefaultPathTimeout);
            if (direct.Success)
                return direct;

            // Fallback: allow stopping within 2 blocks if exact goal block is occupied (e.g. bed/door/torch/machine).
            var near = PlanPathInternal(sourceWorld, registry, startFeet, finalGoalBlock, currentYaw, currentPitch, maxOffset: 2, timeout ?? DefaultPathTimeout);
            if (near.Success)
                return near;
        }

        // Compute intermediate direction anchor HopDistanceBlocks toward final goal.
        double dx = finalGoalFeet.X - startFeet.X;
        double dy = finalGoalFeet.Y - startFeet.Y;
        double dz = finalGoalFeet.Z - startFeet.Z;
        double horiz = Math.Sqrt(dx * dx + dz * dz);
        double stepDist = Math.Min(HopDistanceBlocks, Math.Max(horiz, 1.0));
        double ux = horiz > 1e-3 ? dx / horiz : 0;
        double uz = horiz > 1e-3 ? dz / horiz : 0;

        int anchorX = (int)Math.Floor(startFeet.X + ux * stepDist);
        int anchorZ = (int)Math.Floor(startFeet.Z + uz * stepDist);
        int desiredY = (int)Math.Round(startFeet.Y + dy * Math.Min(1.0, stepDist / Math.Max(horiz, 1.0)));

        // Snap anchor to a real standable surface in loaded chunks near (anchorX, desiredY, anchorZ).
        Location? snapped = FindBestStandableNear(sourceWorld, registry, anchorX, desiredY, anchorZ, searchRadius: 5, finalGoalFeet);
        Location hopTarget = snapped ?? new Location(anchorX, Math.Clamp(desiredY, 2, 250), anchorZ);

        // Try tight offset first, then relax to allow routing around cliffs/trees/water.
        Fml17PathPlan plan1 = PlanPathInternal(sourceWorld, registry, startFeet, hopTarget, currentYaw, currentPitch, maxOffset: 4, timeout ?? TimeSpan.FromMilliseconds(1500));
        if (plan1.Success && plan1.Steps.Length > 0 && MakesProgress(startFeet, plan1.GoalFeet, finalGoalFeet))
            return plan1;

        Fml17PathPlan plan2 = PlanPathInternal(sourceWorld, registry, startFeet, hopTarget, currentYaw, currentPitch, maxOffset: 10, timeout ?? TimeSpan.FromMilliseconds(2000));
        if (plan2.Success && plan2.Steps.Length > 0 && MakesProgress(startFeet, plan2.GoalFeet, finalGoalFeet))
            return plan2;

        // Try shorter hop (10 blocks) in case a cliff or thick forest needs finer stepping.
        int shortX = (int)Math.Floor(startFeet.X + ux * Math.Min(10.0, Math.Max(horiz, 1.0)));
        int shortZ = (int)Math.Floor(startFeet.Z + uz * Math.Min(10.0, Math.Max(horiz, 1.0)));
        Location? shortSnap = FindBestStandableNear(sourceWorld, registry, shortX, (int)Math.Floor(startFeet.Y), shortZ, searchRadius: 5, finalGoalFeet);
        Fml17PathPlan shortPlan = default;
        if (shortSnap is { } ss)
        {
            shortPlan = PlanPathInternal(sourceWorld, registry, startFeet, ss, currentYaw, currentPitch, maxOffset: 5, timeout ?? TimeSpan.FromMilliseconds(1500));
            if (shortPlan.Success && shortPlan.Steps.Length > 0)
                return shortPlan;
        }

        return FailedPlan(
            $"no_safe_hop_path(p1={plan1.Reason}/s={plan1.Steps.Length},p2={plan2.Reason}/s={plan2.Steps.Length},p3={shortPlan.Reason}/s={shortPlan.Steps?.Length ?? 0},hop=({hopTarget.X},{hopTarget.Y},{hopTarget.Z}))",
            startFeet,
            hopTarget);
    }

    private static bool MakesProgress(Location startFeet, Location hopEndFeet, Location finalGoalFeet)
    {
        double before = startFeet.Distance(finalGoalFeet);
        double after = hopEndFeet.Distance(finalGoalFeet);
        return after < before - 0.5 || startFeet.Distance(hopEndFeet) >= 2.0;
    }

    private static Location? FindBestStandableNear(
        Fml17World world,
        Fml17Registry? registry,
        int centerX,
        int desiredY,
        int centerZ,
        int searchRadius,
        Location finalGoalFeet)
    {
        Location? best = null;
        double bestScore = double.MaxValue;

        for (int dx = -searchRadius; dx <= searchRadius; dx++)
        {
            int x = centerX + dx;
            for (int dz = -searchRadius; dz <= searchRadius; dz++)
            {
                int z = centerZ + dz;
                if (!world.IsChunkLoaded(x >> 4, z >> 4))
                    continue;

                int minY = Math.Clamp(desiredY - 24, 2, 250);
                int maxY = Math.Clamp(desiredY + 24, 2, 250);
                for (int y = maxY; y >= minY; y--)
                {
                    if (!world.TryGetBlock(x, y - 1, z, out var under))
                        continue;
                    Material underMat = ClassifyBlock(under, registry);
                    if (underMat != Material.Stone)
                        continue;

                    if (!world.TryGetBlock(x, y, z, out var feet) || !world.TryGetBlock(x, y + 1, z, out var head))
                        continue;
                    if (!IsPassable(feet, registry) || !IsPassable(head, registry))
                        continue;

                    double distFinal = new Location(x + 0.5, y, z + 0.5).Distance(finalGoalFeet);
                    double score = distFinal + Math.Abs(y - desiredY) * 0.15;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = new Location(x, y, z);
                    }
                }
            }
        }
        return best;
    }

    internal static byte[] BuildC04Payload(DataTypes dataTypes, double x, double feetY, double z, bool onGround) =>
        dataTypes.ConcatBytes(
            dataTypes.GetDouble(x),
            dataTypes.GetDouble(feetY),
            dataTypes.GetDouble(feetY + EyeHeight),
            dataTypes.GetDouble(z),
            new byte[] { onGround ? (byte)1 : (byte)0 });

    internal static byte[] BuildC06Payload(
        DataTypes dataTypes,
        double x,
        double feetY,
        double z,
        float yaw,
        float pitch,
        bool onGround) =>
        dataTypes.ConcatBytes(
            dataTypes.GetDouble(x),
            dataTypes.GetDouble(feetY),
            dataTypes.GetDouble(feetY + EyeHeight),
            dataTypes.GetDouble(z),
            dataTypes.GetFloat(yaw),
            dataTypes.GetFloat(pitch),
            new byte[] { onGround ? (byte)1 : (byte)0 });

    internal static (float Yaw, float Pitch) ComputeLookAngles(
        double fromX,
        double fromEyeY,
        double fromZ,
        double targetX,
        double targetY,
        double targetZ)
    {
        double dx = targetX - fromX;
        double dy = targetY - fromEyeY;
        double dz = targetZ - fromZ;
        double horiz = Math.Sqrt(dx * dx + dz * dz);
        float yaw = (float)(-Math.Atan2(dx, dz) * (180.0 / Math.PI));
        if (yaw < 0)
            yaw += 360.0f;
        float pitch = horiz < 1e-6 && Math.Abs(dy) < 1e-6
            ? 0.0f
            : (float)(-Math.Atan2(dy, horiz) * (180.0 / Math.PI));
        pitch = Math.Clamp(pitch, -90.0f, 90.0f);
        return (yaw, pitch);
    }

    internal static Material ClassifyBlock(Fml17BlockState block, Fml17Registry? registry)
    {
        if (block.BlockId <= 0)
            return Material.Air;

        if (registry == null || !registry.Blocks.TryGetName(block.BlockId, out string? name) || string.IsNullOrEmpty(name))
            return Material.Stone; // Conservative default: unknown mod blocks are solid.

        if (HarmfulBlockNames.Contains(name))
            return Material.Lava;
        if (LiquidBlockNames.Contains(name))
            return Material.Water;
        if (ClimbableBlockNames.Contains(name))
            return Material.Ladder;

        string lower = name.ToLowerInvariant();
        int colon = lower.IndexOf(':');
        string local = colon >= 0 && colon + 1 < lower.Length ? lower[(colon + 1)..] : lower;

        // Harmful blocks always take priority over passable heuristics (e.g. fire/lava/thorns/web/portal).
        if (!PassableBlockNames.Contains(name))
        {
            foreach (string frag in HarmfulNameFragments)
            {
                if (local.Contains(frag, StringComparison.Ordinal))
                    return Material.Lava;
            }
        }

        // Thin snow layers (meta 0..2) have no blocking collision; deeper snow acts solid.
        if (name.Equals("minecraft:snow_layer", StringComparison.Ordinal))
            return (block.Metadata & 7) <= 2 ? Material.Air : Material.Stone;

        // Open fence gates (bit 4 set) are passable.
        if (local.Contains("fence_gate", StringComparison.Ordinal) || local.Contains("fencegate", StringComparison.Ordinal))
            return (block.Metadata & 4) != 0 ? Material.Air : Material.Stone;

        if (PassableBlockNames.Contains(name) || IsInteractiveWoodenDoor(name))
            return Material.Air;

        // Safe generic non-colliding mod blocks (torches, plants, rails, signs, candles, crops, etc.).
        if (local.Equals("grass", StringComparison.Ordinal) ||
            local.Equals("mycelium", StringComparison.Ordinal) ||
            local.Equals("podzol", StringComparison.Ordinal))
            return Material.Stone;

        foreach (string solidFrag in SolidOverrideFragments)
        {
            if (local.Contains(solidFrag, StringComparison.Ordinal))
                return Material.Stone;
        }

        foreach (string passFrag in NoCollisionLocalFragments)
        {
            if (local.Contains(passFrag, StringComparison.Ordinal))
                return Material.Air;
        }

        return Material.Stone;
    }

    internal static bool IsPassable(Fml17BlockState block, Fml17Registry? registry) =>
        ClassifyBlock(block, registry) == Material.Air;

    /// <summary>
    /// Fast bulk-section projection of loaded chunks around [start..goal] from Fml17World into a temporary MCC World
    /// shifted into strictly positive chunk coordinates (offset >= +32) to avoid MCC Location.Equals negative truncation bugs.
    /// Unloaded chunks in the bounding box are filled with solid Stone so A* never steps into unloaded terrain.
    /// </summary>
    internal static World BuildProjectedWorld(
        Fml17World sourceWorld,
        Fml17Registry? registry,
        Location startFeet,
        Location goalFeet,
        out int shiftX,
        out int shiftZ,
        int paddingChunks = 1)
    {
        var blocks = ResolvePaletteBlocks(Block.Palette);
        var projected = new World();
        var sectionScratch = new Fml17BlockState[4096];

        // Pre-classify (blockId, metadata) pairs seen in this projection to support meta-aware passability
        // (e.g. open fence gates, thin vs deep snow layers) without repeated registry lookups.
        var materialCache = new Dictionary<long, Material>(128) { [0] = Material.Air };

        int minCx = Math.Min((int)Math.Floor(startFeet.X) >> 4, (int)Math.Floor(goalFeet.X) >> 4) - paddingChunks;
        int maxCx = Math.Max((int)Math.Floor(startFeet.X) >> 4, (int)Math.Floor(goalFeet.X) >> 4) + paddingChunks;
        int minCz = Math.Min((int)Math.Floor(startFeet.Z) >> 4, (int)Math.Floor(goalFeet.Z) >> 4) - paddingChunks;
        int maxCz = Math.Max((int)Math.Floor(startFeet.Z) >> 4, (int)Math.Floor(goalFeet.Z) >> 4) + paddingChunks;

        int shiftChunkX = minCx - 2;
        int shiftChunkZ = minCz - 2;
        shiftX = shiftChunkX << 4;
        shiftZ = shiftChunkZ << 4;

        int minY = Math.Clamp(Math.Min((int)Math.Floor(startFeet.Y), (int)Math.Floor(goalFeet.Y)) - 12, 0, 255);
        int maxY = Math.Clamp(Math.Max((int)Math.Floor(startFeet.Y), (int)Math.Floor(goalFeet.Y)) + 12, 0, 255);
        int minSection = minY >> 4;
        int maxSection = maxY >> 4;

        for (int cx = minCx; cx <= maxCx; cx++)
        {
            for (int cz = minCz; cz <= maxCz; cz++)
            {
                bool chunkLoaded = sourceWorld.IsChunkLoaded(cx, cz);
                var column = new ChunkColumn(16) { FullyLoaded = true };

                for (int sy = minSection; sy <= maxSection; sy++)
                {
                    if (!chunkLoaded)
                    {
                        var solidSection = new Chunk();
                        for (int ly = 0; ly < 16; ly++)
                            for (int lz = 0; lz < 16; lz++)
                                for (int lx = 0; lx < 16; lx++)
                                    solidSection.SetWithoutCheck(lx, ly, lz, blocks.Solid);
                        column[sy] = solidSection;
                        continue;
                    }

                    if (!sourceWorld.TryCopySection(cx, cz, sy, sectionScratch, out bool hasNonAir) || !hasNonAir)
                        continue;

                    Chunk? section = null;
                    for (int idx = 0; idx < 4096; idx++)
                    {
                        int id = sectionScratch[idx].BlockId;
                        if (id <= 0)
                            continue;

                        long cacheKey = ((long)id << 16) | sectionScratch[idx].Metadata;
                        if (!materialCache.TryGetValue(cacheKey, out Material mat))
                        {
                            mat = ClassifyBlock(sectionScratch[idx], registry);
                            materialCache[cacheKey] = mat;
                        }
                        if (mat == Material.Air)
                            continue;

                        section ??= new Chunk();
                        Block projectedBlock = mat switch
                        {
                            Material.Water => blocks.Water,
                            Material.Lava => blocks.Harmful,
                            Material.Ladder => blocks.Climbable,
                            _ => blocks.Solid
                        };
                        int lx = idx & 15;
                        int lz = (idx >> 4) & 15;
                        int ly = (idx >> 8) & 15;
                        section.SetWithoutCheck(lx, ly, lz, projectedBlock);
                    }

                    if (section != null)
                        column[sy] = section;
                }

                projected[cx - shiftChunkX, cz - shiftChunkZ] = column;
            }
        }

        return projected;
    }

    internal static Fml17PathPlan PlanPath(
        Fml17World sourceWorld,
        Fml17Registry? registry,
        Location startFeet,
        Location goalBlock,
        float currentYaw,
        float currentPitch,
        TimeSpan? timeout = null) =>
        PlanPathInternal(sourceWorld, registry, startFeet, goalBlock, currentYaw, currentPitch, maxOffset: 0, timeout ?? DefaultPathTimeout);

    private static Fml17PathPlan PlanPathInternal(
        Fml17World sourceWorld,
        Fml17Registry? registry,
        Location startFeet,
        Location goalBlock,
        float currentYaw,
        float currentPitch,
        int maxOffset,
        TimeSpan timeout)
    {
        Location goalFeet = new(
            Math.Floor(goalBlock.X) + 0.5,
            Math.Floor(goalBlock.Y),
            Math.Floor(goalBlock.Z) + 0.5);

        if (goalFeet.Y is < 1 or >= 254)
            return FailedPlan("goal_y_out_of_bounds", startFeet, goalFeet);

        double dist = startFeet.Distance(goalFeet);
        if (dist > MaxMoveDistanceBlocks)
            return FailedPlan($"distance_exceeds_limit({dist:F1}>{MaxMoveDistanceBlocks})", startFeet, goalFeet);

        int sx = (int)Math.Floor(startFeet.X);
        int sy = (int)Math.Floor(startFeet.Y);
        int sz = (int)Math.Floor(startFeet.Z);
        int gx = (int)Math.Floor(goalFeet.X);
        int gy = (int)Math.Floor(goalFeet.Y);
        int gz = (int)Math.Floor(goalFeet.Z);

        if (!sourceWorld.TryGetBlock(sx, Math.Clamp(sy, 0, 255), sz, out _))
            return FailedPlan("start_chunk_unloaded", startFeet, goalFeet);

        if (maxOffset == 0)
        {
            if (!sourceWorld.TryGetBlock(gx, gy, gz, out var goalFeetBlock) ||
                !sourceWorld.TryGetBlock(gx, gy + 1, gz, out var goalHeadBlock) ||
                !sourceWorld.TryGetBlock(gx, gy - 1, gz, out var goalUnderBlock))
                return FailedPlan("goal_chunk_unloaded", startFeet, goalFeet);

            if (!IsPassable(goalFeetBlock, registry) || !IsPassable(goalHeadBlock, registry))
                return FailedPlan("goal_blocked", startFeet, goalFeet);

            Material underMat = ClassifyBlock(goalUnderBlock, registry);
            if (underMat == Material.Lava)
                return FailedPlan("goal_unsafe", startFeet, goalFeet);
        }

        if (dist < 0.05)
            return new Fml17PathPlan(true, "already_at_goal", startFeet, goalFeet, Array.Empty<Location>(), Array.Empty<Fml17MoveStep>());

        var sw = Stopwatch.StartNew();
        World projected = BuildProjectedWorld(sourceWorld, registry, startFeet, goalFeet, out int shiftX, out int shiftZ);
        double projectMs = sw.Elapsed.TotalMilliseconds;

        Location localStart = new(startFeet.X - shiftX, startFeet.Y, startFeet.Z - shiftZ);
        Location localGoal = new(goalFeet.X - shiftX, goalFeet.Y, goalFeet.Z - shiftZ);

        sw.Restart();
        Queue<Location>? rawPath = Movement.CalculatePath(
            projected,
            localStart,
            localGoal,
            allowUnsafe: false,
            maxOffset: maxOffset,
            minOffset: 0,
            timeout: timeout);
        double aStarMs = sw.Elapsed.TotalMilliseconds;

        if (rawPath == null || rawPath.Count == 0)
            return new Fml17PathPlan(false, "no_safe_path", startFeet, goalFeet, Array.Empty<Location>(), Array.Empty<Fml17MoveStep>(), projectMs, aStarMs);

        Location[] localWaypoints = rawPath.ToArray();
        Fml17MoveStep[] localSteps = ExpandWaypointsToSteps(projected, localStart, localWaypoints, currentYaw, currentPitch);
        if (localSteps.Length > MaxStepQueueLength)
            return new Fml17PathPlan(false, $"too_many_steps({localSteps.Length}>{MaxStepQueueLength})", startFeet, goalFeet, Array.Empty<Location>(), Array.Empty<Fml17MoveStep>(), projectMs, aStarMs);

        Location[] worldWaypoints = new Location[localWaypoints.Length];
        for (int i = 0; i < localWaypoints.Length; i++)
            worldWaypoints[i] = new Location(localWaypoints[i].X + shiftX, localWaypoints[i].Y, localWaypoints[i].Z + shiftZ);

        Fml17MoveStep[] worldSteps = new Fml17MoveStep[localSteps.Length];
        for (int i = 0; i < localSteps.Length; i++)
            worldSteps[i] = localSteps[i] with { X = localSteps[i].X + shiftX, Z = localSteps[i].Z + shiftZ };

        Location actualGoal = worldWaypoints[^1];
        return new Fml17PathPlan(true, "ok", startFeet, actualGoal, worldWaypoints, worldSteps, projectMs, aStarMs);
    }

    internal static Fml17MoveStep[] ExpandWaypointsToSteps(
        World projectedWorld,
        Location startFeet,
        IReadOnlyList<Location> waypoints,
        float initialYaw,
        float initialPitch)
    {
        var steps = new List<Fml17MoveStep>();
        Location cursor = startFeet;
        float lastYaw = initialYaw;
        float lastPitch = initialPitch;

        foreach (Location next in waypoints)
        {
            if (cursor.Distance(next) < 1e-4)
                continue;

            double dy = next.Y - cursor.Y;
            double horizDist = Math.Sqrt((next.X - cursor.X) * (next.X - cursor.X) + (next.Z - cursor.Z) * (next.Z - cursor.Z));

            if (dy > 0.05 && horizDist > 0.05)
            {
                // Step-up: rise vertically first so we clear the ledge before moving horizontally.
                Location apex = new(cursor.X, next.Y, cursor.Z);
                AppendSegment(projectedWorld, steps, cursor, apex, falling: false, ref lastYaw, ref lastPitch);
                AppendSegment(projectedWorld, steps, apex, next, falling: false, ref lastYaw, ref lastPitch);
            }
            else if (dy < -0.05 && horizDist > 0.05)
            {
                // Step-down: move horizontally over the drop first, then descend smoothly.
                Location edge = new(next.X, cursor.Y, next.Z);
                AppendSegment(projectedWorld, steps, cursor, edge, falling: false, ref lastYaw, ref lastPitch);
                AppendFallingSegment(projectedWorld, steps, edge, next, ref lastYaw, ref lastPitch);
            }
            else if (dy < -0.05)
            {
                AppendFallingSegment(projectedWorld, steps, cursor, next, ref lastYaw, ref lastPitch);
            }
            else
            {
                AppendSegment(projectedWorld, steps, cursor, next, falling: false, ref lastYaw, ref lastPitch);
            }

            cursor = next;
        }

        return steps.ToArray();
    }

    private static void AppendSegment(
        World projectedWorld,
        List<Fml17MoveStep> output,
        Location from,
        Location to,
        bool falling,
        ref float lastYaw,
        ref float lastPitch)
    {
        double motionY = 0;
        Queue<Location> microSteps = Movement.Move2Steps(from, to, ref motionY, falling, StepsPerBlock);
        bool hasHoriz = Math.Abs(to.X - from.X) > 1e-4 || Math.Abs(to.Z - from.Z) > 1e-4;
        float targetYaw = lastYaw;
        float targetPitch = 0.0f;
        if (hasHoriz)
            (targetYaw, _) = ComputeLookAngles(from.X, from.Y + EyeHeight, from.Z, to.X, to.Y + EyeHeight, to.Z);

        while (microSteps.Count > 0)
        {
            Location point = microSteps.Dequeue();
            bool onGround = Movement.IsOnGround(projectedWorld, point);
            bool lookChanged = hasHoriz && (Math.Abs(targetYaw - lastYaw) > 0.5f || Math.Abs(targetPitch - lastPitch) > 0.5f);
            if (lookChanged)
            {
                lastYaw = targetYaw;
                lastPitch = targetPitch;
            }
            output.Add(new Fml17MoveStep(point.X, point.Y, point.Z, lastYaw, lastPitch, onGround, lookChanged));
        }
    }

    private static void AppendFallingSegment(
        World projectedWorld,
        List<Fml17MoveStep> output,
        Location from,
        Location to,
        ref float lastYaw,
        ref float lastPitch)
    {
        double motionY = 0;
        Location cursor = from;
        int guard = 0;
        while (cursor.Y > to.Y + 1e-4 && guard++ < 64)
        {
            Queue<Location> tick = Movement.Move2Steps(cursor, to, ref motionY, falling: true, StepsPerBlock);
            cursor = tick.Dequeue();
            bool onGround = cursor.Y <= to.Y + 1e-4 && Movement.IsOnGround(projectedWorld, cursor);
            output.Add(new Fml17MoveStep(cursor.X, cursor.Y, cursor.Z, lastYaw, lastPitch, onGround, LookChanged: false));
        }
    }

    private static Fml17PathPlan FailedPlan(string reason, Location startFeet, Location goalFeet) =>
        new(false, reason, startFeet, goalFeet, Array.Empty<Location>(), Array.Empty<Fml17MoveStep>());

    private static PaletteBlocks ResolvePaletteBlocks(BlockPalette palette)
    {
        return PaletteBlockCache.GetOrAdd(palette, static p =>
        {
            Block solid = FindBlock(p, static m => m == Material.Stone, static m => m.IsSolid() && !m.CanHarmPlayers());
            Block water = FindBlock(p, static m => m == Material.Water, static m => m.IsLiquid() && !m.CanHarmPlayers());
            Block harmful = FindBlock(p, static m => m == Material.Lava, static m => m.CanHarmPlayers());
            Block climbable = FindBlock(p, static m => m == Material.Ladder, static m => m.CanBeClimbedOn());
            return new PaletteBlocks(Block.Air, solid, water, harmful, climbable);
        });
    }

    private static Block FindBlock(BlockPalette palette, Func<Material, bool> preferred, Func<Material, bool> fallback)
    {
        int maxId = palette.IdHasMetadata ? 4095 : 32767;
        int fallbackId = -1;
        for (int id = 1; id <= maxId; id++)
        {
            Material mat = palette.FromId(id);
            if (preferred(mat))
                return MakeBlock(palette, id);
            if (fallbackId < 0 && fallback(mat))
                fallbackId = id;
        }
        return fallbackId >= 0 ? MakeBlock(palette, fallbackId) : Block.Air;
    }

    private static Block MakeBlock(BlockPalette palette, int id) =>
        palette.IdHasMetadata ? new Block((short)id, 0) : new Block((ushort)id);
}
