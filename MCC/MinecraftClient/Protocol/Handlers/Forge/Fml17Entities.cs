using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Fml17InventoryMode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal enum Fml17EntityKind
{
    Player,
    Mob,
    Item,
    Object
}

internal sealed record Fml17Entity(
    int EntityId,
    Fml17EntityKind Kind,
    int TypeId,
    string? Name,
    double X,
    double Y,
    double Z,
    float? Health,
    Fml17ItemStack? DroppedItem);

/// <summary>
/// Read-only 1.7.10 entity tracker for GTNH (EndlessIDs 1.7.4 extended mob IDs and DataWatcher).
/// Isolated from MCC's native EntityHandling (which targets 1.8+ wire formats).
/// </summary>
internal sealed class Fml17Entities
{
    internal const int MaxTrackedEntities = 4096;
    internal const int EntityItemObjectType = 2;
    internal const int MaxDataWatcherEntries = 256;
    internal const int MaxPlayerProperties = 64;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly Dictionary<int, string> VanillaMobNames = new()
    {
        [50] = "Creeper",
        [51] = "Skeleton",
        [52] = "Spider",
        [53] = "Giant",
        [54] = "Zombie",
        [55] = "Slime",
        [56] = "Ghast",
        [57] = "PigZombie",
        [58] = "Enderman",
        [59] = "CaveSpider",
        [60] = "Silverfish",
        [61] = "Blaze",
        [62] = "LavaSlime",
        [63] = "EnderDragon",
        [64] = "WitherBoss",
        [65] = "Bat",
        [66] = "Witch",
        [90] = "Pig",
        [91] = "Sheep",
        [92] = "Cow",
        [93] = "Chicken",
        [94] = "Squid",
        [95] = "Wolf",
        [96] = "MushroomCow",
        [97] = "SnowMan",
        [98] = "Ozelot",
        [99] = "VillagerGolem",
        [100] = "EntityHorse",
        [120] = "Villager"
    };

    private readonly ConcurrentDictionary<int, Fml17Entity> entities = new();
    private int spawnPlayerPackets;
    private int spawnMobPackets;
    private int spawnObjectPackets;
    private int destroyPackets;
    private int movePackets;
    private int metadataPackets;
    private int invalidPackets;

    internal volatile Fml17Inventory.Position? LastPosition;

    internal int Count => entities.Count;
    internal int SpawnPlayerPacketCount => Volatile.Read(ref spawnPlayerPackets);
    internal int SpawnMobPacketCount => Volatile.Read(ref spawnMobPackets);
    internal int SpawnObjectPacketCount => Volatile.Read(ref spawnObjectPackets);
    internal int DestroyPacketCount => Volatile.Read(ref destroyPackets);
    internal int MovePacketCount => Volatile.Read(ref movePackets);
    internal int MetadataPacketCount => Volatile.Read(ref metadataPackets);
    internal int InvalidPacketCount => Volatile.Read(ref invalidPackets);

    internal static string GetMobLabel(int typeId) =>
        VanillaMobNames.TryGetValue(typeId, out string? name) ? name : $"mob#{typeId}";

    internal void Reset()
    {
        entities.Clear();
        LastPosition = null;
    }

    internal Fml17Entity[] Snapshot() => entities.Values.ToArray();

    internal bool TryGetEntity(int entityId, out Fml17Entity? entity) =>
        entities.TryGetValue(entityId, out entity);

    /// <summary>Decode 1.7.10 S0CPacketSpawnPlayer (0x0C).</summary>
    internal bool ApplySpawnPlayer(ReadOnlySpan<byte> payload)
    {
        try
        {
            var r = new PacketReader(payload);
            int entityId = r.ReadVarInt();
            _ = r.ReadVarString(36); // uuid string
            string name = Fml17ItemCatalog.SanitizeDisplayText(r.ReadVarString(16));
            int propCount = r.ReadVarInt();
            if (propCount < 0 || propCount > MaxPlayerProperties)
                throw new InvalidDataException("Too many player properties.");
            for (int i = 0; i < propCount; i++)
            {
                _ = r.ReadVarString(32767); // name
                _ = r.ReadVarString(32767); // value
                _ = r.ReadVarString(32767); // signature
            }
            double x = r.ReadInt32() / 32.0;
            double y = r.ReadInt32() / 32.0;
            double z = r.ReadInt32() / 32.0;
            _ = r.ReadByte(); // yaw
            _ = r.ReadByte(); // pitch
            _ = r.ReadInt16(); // currentItem

            var meta = ParseEndlessDataWatcher(ref r);
            if (!r.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S0C.");

            Upsert(new Fml17Entity(entityId, Fml17EntityKind.Player, 0, name, x, y, z, meta.Health, null));
            Interlocked.Increment(ref spawnPlayerPackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S0EPacketSpawnObject (0x0E).</summary>
    internal bool ApplySpawnObject(ReadOnlySpan<byte> payload)
    {
        try
        {
            var r = new PacketReader(payload);
            int entityId = r.ReadVarInt();
            int type = r.ReadSByte() & 0xFF;
            double x = r.ReadInt32() / 32.0;
            double y = r.ReadInt32() / 32.0;
            double z = r.ReadInt32() / 32.0;
            _ = r.ReadByte(); // pitch
            _ = r.ReadByte(); // yaw
            int data = r.ReadInt32();
            if (data > 0)
            {
                _ = r.ReadInt16(); // vx
                _ = r.ReadInt16(); // vy
                _ = r.ReadInt16(); // vz
            }
            if (!r.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S0E.");

            var kind = type == EntityItemObjectType ? Fml17EntityKind.Item : Fml17EntityKind.Object;
            Upsert(new Fml17Entity(entityId, kind, type, null, x, y, z, null, null));
            Interlocked.Increment(ref spawnObjectPackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S0FPacketSpawnMob (0x0F) with EndlessIDs 16-bit mob type.</summary>
    internal bool ApplySpawnMob(ReadOnlySpan<byte> payload)
    {
        try
        {
            var r = new PacketReader(payload);
            int entityId = r.ReadVarInt();
            // EndlessIDs S0FPacketSpawnMobMixin replaces vanilla 1-byte type with (readShort() & 32767).
            int mobType = r.ReadInt16() & 32767;
            double x = r.ReadInt32() / 32.0;
            double y = r.ReadInt32() / 32.0;
            double z = r.ReadInt32() / 32.0;
            _ = r.ReadByte(); // yaw
            _ = r.ReadByte(); // pitch
            _ = r.ReadByte(); // headPitch
            _ = r.ReadInt16(); // vx
            _ = r.ReadInt16(); // vy
            _ = r.ReadInt16(); // vz

            var meta = ParseEndlessDataWatcher(ref r);
            if (!r.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S0F.");

            Upsert(new Fml17Entity(entityId, Fml17EntityKind.Mob, mobType, GetMobLabel(mobType), x, y, z, meta.Health, null));
            Interlocked.Increment(ref spawnMobPackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S13PacketDestroyEntities (0x13).</summary>
    internal bool ApplyDestroyEntities(ReadOnlySpan<byte> payload)
    {
        try
        {
            var r = new PacketReader(payload);
            int count = r.ReadSByte();
            if (count < 0)
                throw new InvalidDataException("Negative destroy count.");
            for (int i = 0; i < count; i++)
            {
                int id = r.ReadInt32();
                entities.TryRemove(id, out _);
            }
            if (!r.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S13.");

            Interlocked.Increment(ref destroyPackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S15PacketEntityRelMove (0x15) and S17PacketEntityLookMove (0x17).</summary>
    internal bool ApplyEntityRelMove(ReadOnlySpan<byte> payload, bool hasLook)
    {
        try
        {
            var r = new PacketReader(payload);
            int entityId = r.ReadInt32();
            double dx = r.ReadSByte() / 32.0;
            double dy = r.ReadSByte() / 32.0;
            double dz = r.ReadSByte() / 32.0;
            if (hasLook)
            {
                _ = r.ReadByte(); // yaw
                _ = r.ReadByte(); // pitch
            }
            if (!r.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S15/S17.");

            if (entities.TryGetValue(entityId, out var existing))
                entities[entityId] = existing with { X = existing.X + dx, Y = existing.Y + dy, Z = existing.Z + dz };

            Interlocked.Increment(ref movePackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S18PacketEntityTeleport (0x18).</summary>
    internal bool ApplyEntityTeleport(ReadOnlySpan<byte> payload)
    {
        try
        {
            var r = new PacketReader(payload);
            int entityId = r.ReadInt32();
            double x = r.ReadInt32() / 32.0;
            double y = r.ReadInt32() / 32.0;
            double z = r.ReadInt32() / 32.0;
            _ = r.ReadByte(); // yaw
            _ = r.ReadByte(); // pitch
            if (!r.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S18.");

            if (entities.TryGetValue(entityId, out var existing))
                entities[entityId] = existing with { X = x, Y = y, Z = z };

            Interlocked.Increment(ref movePackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode 1.7.10 S1CPacketEntityMetadata (0x1C) with EndlessIDs DataWatcher format.</summary>
    internal bool ApplyEntityMetadata(ReadOnlySpan<byte> payload)
    {
        try
        {
            var r = new PacketReader(payload);
            int entityId = r.ReadInt32();
            var meta = ParseEndlessDataWatcher(ref r);
            if (!r.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S1C.");

            if (entities.TryGetValue(entityId, out var existing))
            {
                var updated = existing;
                if (meta.Health.HasValue)
                    updated = updated with { Health = meta.Health };
                if (existing.Kind == Fml17EntityKind.Item && meta.HasItemStack)
                    updated = updated with { DroppedItem = meta.ItemStack };
                entities[entityId] = updated;
            }

            Interlocked.Increment(ref metadataPackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    private void Upsert(Fml17Entity entity)
    {
        if (!entities.ContainsKey(entity.EntityId) && entities.Count >= MaxTrackedEntities)
            return;
        entities[entity.EntityId] = entity;
    }

    private readonly record struct ParsedWatcher(float? Health, bool HasItemStack, Fml17ItemStack? ItemStack);

    // EndlessIDs DataWatcherMixin: header byte = (id > 255 ? 0x80 : 0) | (type & 0x7F); 0x7F terminates.
    private static ParsedWatcher ParseEndlessDataWatcher(ref PacketReader r)
    {
        float? health = null;
        bool hasItem = false;
        Fml17ItemStack? itemStack = null;

        int entries = 0;
        while (true)
        {
            byte header = r.ReadByte();
            if (header == 0x7F)
                break;
            if (++entries > MaxDataWatcherEntries)
                throw new InvalidDataException("Too many DataWatcher entries.");

            bool extendedId = (header & 0x80) != 0;
            int valueType = header & 0x7F;
            int watchId = extendedId ? r.ReadUInt16() : r.ReadByte();

            switch (valueType)
            {
                case 0:
                    _ = r.ReadByte();
                    break;
                case 1:
                    _ = r.ReadInt16();
                    break;
                case 2:
                    _ = r.ReadInt32();
                    break;
                case 3:
                    float f = r.ReadSingle();
                    if (watchId == 6)
                        health = f;
                    break;
                case 4:
                    // EndlessIDs DataWatcherMixin writes a boolean presence flag before the string.
                    if (r.ReadByte() != 0)
                        _ = r.ReadVarString(32767);
                    break;
                case 5:
                    var stackReader = new Fml17StackReader(r.RemainingSpan, Fml17InventoryMode.gtnh);
                    Fml17ItemStack? stack = stackReader.ReadStack();
                    int consumed = r.RemainingSpan.Length - stackReader.Remaining.Length;
                    r.Skip(consumed);
                    if (watchId == 10)
                    {
                        hasItem = true;
                        itemStack = stack;
                    }
                    break;
                case 6:
                    // EndlessIDs DataWatcherMixin writes a boolean presence flag before ChunkCoordinates.
                    if (r.ReadByte() != 0)
                    {
                        _ = r.ReadInt32();
                        _ = r.ReadInt32();
                        _ = r.ReadInt32();
                    }
                    break;
                default:
                    throw new InvalidDataException($"Unknown DataWatcher value type {valueType}.");
            }
        }

        return new(health, hasItem, itemStack);
    }

    private ref struct PacketReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;
        public bool AtEnd => remaining.IsEmpty;
        public ReadOnlySpan<byte> RemainingSpan => remaining;

        public void Skip(int length) => _ = Take(length);

        private ReadOnlySpan<byte> Take(int length)
        {
            if ((uint)length > (uint)remaining.Length)
                throw new InvalidDataException("Unexpected end of entity packet.");
            var result = remaining[..length];
            remaining = remaining[length..];
            return result;
        }

        public byte ReadByte() => Take(1)[0];
        public sbyte ReadSByte() => (sbyte)Take(1)[0];
        public short ReadInt16() => BinaryPrimitives.ReadInt16BigEndian(Take(2));
        public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        public int ReadInt32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        public float ReadSingle() => BinaryPrimitives.ReadSingleBigEndian(Take(4));

        public int ReadVarInt()
        {
            int value = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                byte b = ReadByte();
                if (shift == 28 && b > 7)
                    throw new InvalidDataException("VarInt overflow.");
                value |= (b & 0x7F) << shift;
                if (b < 0x80)
                    return value;
            }
            throw new InvalidDataException("VarInt too long.");
        }

        public string ReadVarString(int maxChars)
        {
            int byteLen = ReadVarInt();
            if (byteLen < 0 || byteLen > maxChars * 4 || byteLen > remaining.Length)
                throw new InvalidDataException("Invalid VarString length.");
            try
            {
                string s = StrictUtf8.GetString(Take(byteLen));
                if (s.Length > maxChars)
                    throw new InvalidDataException("VarString too long.");
                return s;
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("Invalid UTF-8 in VarString.", ex);
            }
        }
    }
}
