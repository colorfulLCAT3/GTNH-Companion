using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Threading;
using Fml17InventoryMode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal sealed record Fml17ContainerSnapshot(
    bool IsOpen,
    byte WindowId,
    byte InventoryType,
    string Title,
    int ContainerSlotCount,
    int Revision,
    int SlotRevision,
    int PropertyRevision,
    ImmutableArray<Fml17ItemStack?> Slots,
    Fml17ItemStack? CursorItem,
    ImmutableDictionary<short, short> Properties,
    short LastActionId,
    short LastConfirmedActionId,
    byte LastConfirmedWindowId,
    bool LastTransactionAccepted,
    int TransactionCount,
    int InvalidPacketCount);

/// <summary>
/// 1.7.10 external container tracker and packet builder (S2D/S2E/S30/S2F/S32 and C0E/C0D/C0F) for GTNH 2.9.3.
/// Works alongside Fml17Inventory (window 0) without enabling MCC's 1.8+ native InventoryHandling.
/// </summary>
internal sealed class Fml17Container(Fml17InventoryMode mode)
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly object sync = new();
    private bool isOpen;
    private byte windowId;
    private byte inventoryType;
    private string title = string.Empty;
    private int containerSlotCount;
    private int revision;
    private int slotRevision;
    private int propertyRevision;
    private ImmutableArray<Fml17ItemStack?> slots = ImmutableArray<Fml17ItemStack?>.Empty;
    private Fml17ItemStack? cursorItem;
    private readonly Dictionary<short, short> properties = new();
    private short nextActionId = 1;
    private short lastActionId;
    private short lastConfirmedActionId;
    private byte lastConfirmedWindowId;
    private bool lastTransactionAccepted = true;
    private int transactionCount;
    private int invalidPackets;

    internal Fml17ContainerSnapshot Snapshot()
    {
        lock (sync)
        {
            return new Fml17ContainerSnapshot(
                isOpen,
                windowId,
                inventoryType,
                title,
                containerSlotCount,
                revision,
                slotRevision,
                propertyRevision,
                slots,
                cursorItem,
                properties.ToImmutableDictionary(),
                lastActionId,
                lastConfirmedActionId,
                lastConfirmedWindowId,
                lastTransactionAccepted,
                transactionCount,
                Volatile.Read(ref invalidPackets));
        }
    }

    internal void Reset()
    {
        lock (sync)
        {
            isOpen = false;
            windowId = 0;
            inventoryType = 0;
            title = string.Empty;
            containerSlotCount = 0;
            revision = 0;
            slotRevision = 0;
            propertyRevision = 0;
            slots = ImmutableArray<Fml17ItemStack?>.Empty;
            cursorItem = null;
            properties.Clear();
            nextActionId = 1;
            lastActionId = 0;
            lastConfirmedActionId = 0;
            lastConfirmedWindowId = 0;
            lastTransactionAccepted = true;
            transactionCount = 0;
        }
    }

    /// <summary>Decode 1.7.10 S2DPacketOpenWindow (0x2D).</summary>
    internal bool ApplyOpenWindow(ReadOnlySpan<byte> payload)
    {
        try
        {
            int pos = 0;
            byte winId = ReadByte(payload, ref pos);
            byte invType = ReadByte(payload, ref pos);
            string rawTitle = ReadVarString(payload, ref pos, maxChars: 128);
            byte slotCount = ReadByte(payload, ref pos);
            _ = ReadByte(payload, ref pos); // useProvidedTitle bool
            if (invType == 11)
            {
                if (pos + 4 > payload.Length)
                    throw new InvalidDataException("Truncated horse entityId in S2D.");
                pos += 4;
            }
            if (pos != payload.Length)
                throw new InvalidDataException("Unexpected trailing bytes in S2D.");

            lock (sync)
            {
                isOpen = winId != 0;
                windowId = winId;
                inventoryType = invType;
                title = Fml17ItemCatalog.SanitizeDisplayText(rawTitle);
                containerSlotCount = slotCount;
                slots = ImmutableArray<Fml17ItemStack?>.Empty;
                cursorItem = null;
                properties.Clear();
                revision++;
                slotRevision++;
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S2EPacketCloseWindow (0x2E).</summary>
    internal bool ApplyCloseWindow(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 1)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }

        byte closedId = payload[0];
        lock (sync)
        {
            if (isOpen && (closedId == windowId || closedId == 0))
            {
                isOpen = false;
                windowId = 0;
                title = string.Empty;
                containerSlotCount = 0;
                slots = ImmutableArray<Fml17ItemStack?>.Empty;
                cursorItem = null;
                properties.Clear();
                revision++;
                slotRevision++;
            }
        }
        return true;
    }

    /// <summary>Decode 1.7.10 S30PacketWindowItems (0x30) for non-zero windowId.</summary>
    internal bool ApplyWindowItems(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload[0] == 0)
            return true;

        try
        {
            var reader = new Fml17StackReader(payload, mode);
            byte winId = reader.ReadByte();
            int count = reader.ReadShort();
            if (count is < 1 or > 512)
                throw new InvalidDataException("Invalid container slot count.");

            var builder = ImmutableArray.CreateBuilder<Fml17ItemStack?>(count);
            for (int i = 0; i < count; i++)
                builder.Add(reader.ReadStack());

            if (!reader.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in container S30.");

            var parsed = builder.MoveToImmutable();
            lock (sync)
            {
                // Adopt ANY non-zero windowId so modded GUIs (FML, ModularUI 1/2, GT machines, Coke Oven, Iron Chests)
                // that open without vanilla S2D OpenWindow are tracked automatically.
                bool switchedWindow = !isOpen || winId != windowId;
                isOpen = true;
                windowId = winId;
                if (switchedWindow)
                {
                    properties.Clear();
                    cursorItem = null;
                    if (string.IsNullOrEmpty(title) || containerSlotCount <= 0)
                        title = $"Container #{winId}";
                    containerSlotCount = count > 36 ? count - 36 : count;
                }
                else if (containerSlotCount <= 0)
                {
                    containerSlotCount = count > 36 ? count - 36 : count;
                }
                slots = parsed;
                revision++;
                slotRevision++;
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S2FPacketSetSlot (0x2F) for non-zero windowId or cursor (-1).</summary>
    internal bool ApplySetSlot(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload[0] == 0)
            return true;

        try
        {
            var reader = new Fml17StackReader(payload, mode);
            byte winId = reader.ReadByte();
            short slotIdx = reader.ReadShort();
            Fml17ItemStack? stack = reader.ReadStack();
            if (!reader.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in container S2F.");

            lock (sync)
            {
                if (winId == 0xFF && slotIdx == -1)
                {
                    cursorItem = stack;
                    revision++;
                    slotRevision++;
                    return true;
                }

                if (!isOpen || winId != windowId)
                    return true;

                if (slotIdx < 0 || slotIdx >= slots.Length)
                    return true;

                slots = slots.SetItem(slotIdx, stack);
                revision++;
                slotRevision++;
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S32PacketConfirmTransaction (0x32).</summary>
    internal bool ApplyConfirmTransaction(
        ReadOnlySpan<byte> payload,
        out byte winId,
        out short actionNumber,
        out bool accepted)
    {
        winId = 0;
        actionNumber = 0;
        accepted = false;
        if (payload.Length != 4)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }

        winId = payload[0];
        actionNumber = BinaryPrimitives.ReadInt16BigEndian(payload.Slice(1, 2));
        accepted = payload[3] != 0;

        lock (sync)
        {
            lastActionId = actionNumber;
            lastConfirmedActionId = actionNumber;
            lastConfirmedWindowId = winId;
            lastTransactionAccepted = accepted;
            transactionCount++;
        }
        return true;
    }

    internal short AllocateActionNumber()
    {
        lock (sync)
        {
            short id = nextActionId;
            nextActionId = nextActionId == short.MaxValue ? (short)1 : (short)(nextActionId + 1);
            lastActionId = id;
            return id;
        }
    }

    /// <summary>Record 1.7.10 S31PacketWindowProperty (0x31) such as furnace burn/cook progress.</summary>
    internal void ApplyWindowProperty(byte winId, short propertyId, short value)
    {
        if (winId == 0)
            return;
        lock (sync)
        {
            if (isOpen && winId == windowId)
            {
                properties[propertyId] = value;
                propertyRevision++;
                revision++;
            }
        }
    }

    /// <summary>1.7.10 C0BPacketEntityAction (0x0B): int32 entityId, byte action (3=leave bed), int32 auxData.</summary>
    internal static byte[] BuildLegacyEntityActionPacket(int entityId, byte actionId, int auxData = 0)
    {
        byte[] packet = new byte[9];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), entityId);
        packet[4] = actionId;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(5, 4), auxData);
        return packet;
    }

    internal void MarkLocalClosed()
    {
        lock (sync)
        {
            isOpen = false;
            windowId = 0;
            title = string.Empty;
            containerSlotCount = 0;
            slots = ImmutableArray<Fml17ItemStack?>.Empty;
            cursorItem = null;
            properties.Clear();
            revision++;
            slotRevision++;
        }
    }

    /// <summary>
    /// Map player window-0 slot (9..35 main inventory, 36..44 hotbar) to open container slot index.
    /// In 1.7.10 containers, player inventory starts right after containerSlotCount.
    /// </summary>
    internal static bool TryMapPlayerSlotToContainerSlot(Fml17ContainerSnapshot snap, int playerWindowSlot, out short containerSlot)
    {
        containerSlot = -1;
        if (!snap.IsOpen || snap.ContainerSlotCount <= 0 || playerWindowSlot is < 9 or > 44)
            return false;

        int mapped = snap.ContainerSlotCount + (playerWindowSlot - 9);
        if (mapped < 0 || mapped >= snap.Slots.Length)
            return false;

        containerSlot = (short)mapped;
        return true;
    }

    /// <summary>1.7.10 C0EPacketClickWindow (0x0E) with GTNH ItemStack encoding.</summary>
    internal static byte[] BuildClickWindowPacket(
        byte windowId,
        short slotId,
        byte button,
        short actionNumber,
        byte mode,
        Fml17ItemStack? clickedItem,
        Fml17InventoryMode inventoryMode)
    {
        var buf = new List<byte>(24);
        buf.Add(windowId);
        WriteInt16BE(buf, slotId);
        buf.Add(button);
        WriteInt16BE(buf, actionNumber);
        buf.Add(mode);
        Fml17BlockActions.WriteLegacyItemStack(buf, clickedItem, inventoryMode);
        return buf.ToArray();
    }

    /// <summary>1.7.10 C0DPacketCloseWindow (0x0D).</summary>
    internal static byte[] BuildCloseWindowPacket(byte windowId) => [windowId];

    /// <summary>1.7.10 C0FPacketConfirmTransaction (0x0F).</summary>
    internal static byte[] BuildConfirmTransactionPacket(byte windowId, short actionNumber, bool accepted)
    {
        byte[] packet = new byte[4];
        packet[0] = windowId;
        BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(1, 2), actionNumber);
        packet[3] = accepted ? (byte)1 : (byte)0;
        return packet;
    }

    private static void WriteInt16BE(List<byte> buf, short value)
    {
        Span<byte> tmp = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(tmp, value);
        buf.Add(tmp[0]);
        buf.Add(tmp[1]);
    }

    private static byte ReadByte(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos >= data.Length)
            throw new InvalidDataException("Unexpected end of packet.");
        return data[pos++];
    }

    private static int ReadVarInt(ReadOnlySpan<byte> data, ref int pos)
    {
        int result = 0;
        int shift = 0;
        while (true)
        {
            if (shift >= 35)
                throw new InvalidDataException("VarInt too long.");
            byte b = ReadByte(data, ref pos);
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
        }
    }

    private static string ReadVarString(ReadOnlySpan<byte> data, ref int pos, int maxChars)
    {
        int byteLen = ReadVarInt(data, ref pos);
        if (byteLen < 0 || byteLen > maxChars * 4 || pos + byteLen > data.Length)
            throw new InvalidDataException("Invalid VarString length.");
        string text = StrictUtf8.GetString(data.Slice(pos, byteLen));
        pos += byteLen;
        return text;
    }
}
