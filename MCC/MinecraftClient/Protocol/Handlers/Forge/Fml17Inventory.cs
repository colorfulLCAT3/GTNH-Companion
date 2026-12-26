using System;
using System.Collections.Immutable;
using System.IO;
using MinecraftClient.Mapping;
using Fml17InventoryMode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Protocol.Handlers.Forge;

/// <summary>Read-only mirror of window zero. Does not enable MCC's container actions.</summary>
internal sealed class Fml17Inventory(Fml17InventoryMode mode)
{
    internal sealed record Snapshot(int Revision, ImmutableArray<Fml17ItemStack?> Slots);
    internal sealed record Position(int Dimension, Location Location, float Yaw, float Pitch, bool OnGround)
    {
        // 1.7 S08 carries stance. C06 requires feet Y followed by stance.
        internal byte[] Acknowledge(DataTypes types) => types.ConcatBytes(
            types.GetDouble(Location.X), types.GetDouble(Location.Y - 1.62f),
            types.GetDouble(Location.Y), types.GetDouble(Location.Z),
            types.GetFloat(Yaw), types.GetFloat(Pitch), new byte[] { OnGround ? (byte)1 : (byte)0 });
    }
    internal volatile Position? LastPosition;
    private volatile Snapshot? current;
    internal Snapshot? Current => current;

    // 1.7.10 C07PlayerDigging: byte status (3=drop stack, 4=drop single), int x=0, byte y=0, int z=0, byte face=0.
    internal static byte[] BuildLegacyDropHeldPacket(bool dropAll) =>
        [dropAll ? (byte)3 : (byte)4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    internal void Reset()
    {
        current = null;
        LastPosition = null;
    }

    /// <summary>Mirror player inventory slots (9..44) updated inside an open container window back into window 0.</summary>
    internal void SyncFromContainerPlayerSlots(ReadOnlySpan<Fml17ItemStack?> player36Slots)
    {
        if (player36Slots.Length < 36)
            return;
        var previous = current;
        if (previous == null || previous.Slots.Length < 45)
            return;

        var builder = previous.Slots.ToBuilder();
        for (int i = 0; i < 36; i++)
            builder[9 + i] = player36Slots[i];
        current = new((previous.Revision) + 1, builder.MoveToImmutable());
    }

    // A single network reader publishes only complete snapshots. Ignore other containers and cursor (-1).
    internal bool Apply(ReadOnlySpan<byte> payload, bool full)
    {
        if (!payload.IsEmpty && payload[0] != 0)
            return true;
        try
        {
            var reader = new Fml17StackReader(payload, mode);
            reader.ReadByte(); // window
            int indexOrCount = reader.ReadShort();
            var previous = current;
            ImmutableArray<Fml17ItemStack?> slots;
            if (full)
            {
                if (indexOrCount is < 1 or > 256)
                    throw new InvalidDataException();
                var builder = ImmutableArray.CreateBuilder<Fml17ItemStack?>(indexOrCount);
                for (int i = 0; i < indexOrCount; i++)
                    builder.Add(reader.ReadStack());
                slots = builder.MoveToImmutable();
            }
            else
            {
                // An isolated delta cannot tell us whether any other slot is empty.
                if (previous == null)
                    return true;
                if ((uint)indexOrCount >= (uint)previous.Slots.Length)
                    throw new InvalidDataException();
                slots = previous.Slots.SetItem(indexOrCount, reader.ReadStack());
            }
            if (!reader.AtEnd)
                throw new InvalidDataException();
            current = new((previous?.Revision ?? 0) + 1, slots);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            current = null;
            return false;
        }
    }
}
