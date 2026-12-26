using System.Buffers.Binary;
using System.Text;
using MinecraftClient.CommandHandler;
using MinecraftClient.Commands;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Tests;

public sealed class Fml17EntitiesTests
{
    private static void WriteInt16BE(Stream s, short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(b, v); s.Write(b); }
    private static void WriteUInt16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void WriteInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
    private static void WriteSingleBE(Stream s, float v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteSingleBigEndian(b, v); s.Write(b); }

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

    private static void WriteVarString(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(s, bytes.Length);
        s.Write(bytes);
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
    public void TracksPlayersMobsDroppedItemsMovementsMetadataAndDestroy()
    {
        var tracker = new Fml17Entities();
        tracker.LastPosition = new Fml17Inventory.Position(0, new Location(0, 64.0 + 1.62f, 0), 0, 0, true);

        // S0C SpawnPlayer (eid=101, name="Alex", pos=(3, 64, 4), 1 property, extended DW string + health)
        using (var s0c = new MemoryStream())
        {
            WriteVarInt(s0c, 101);
            WriteVarString(s0c, "00000000-0000-0000-0000-000000000001");
            WriteVarString(s0c, "Alex");
            WriteVarInt(s0c, 1);
            WriteVarString(s0c, "textures");
            WriteVarString(s0c, "val");
            WriteVarString(s0c, "sig");
            WriteInt32BE(s0c, 3 * 32);
            WriteInt32BE(s0c, 64 * 32);
            WriteInt32BE(s0c, 4 * 32);
            s0c.WriteByte(0); // yaw
            s0c.WriteByte(0); // pitch
            WriteInt16BE(s0c, 0); // currentItem
            // EndlessIDs DataWatcher: watchId=6 float 20.0f, watchId=300 (extended!) nullable string "hi", terminator 0x7F
            s0c.WriteByte(3); // type=3, shortId=false
            s0c.WriteByte(6);
            WriteSingleBE(s0c, 20.0f);
            s0c.WriteByte(0x80 | 4); // type=4, extendedId=true
            WriteUInt16BE(s0c, 300);
            s0c.WriteByte(1); // present=true
            WriteVarString(s0c, "hi");
            s0c.WriteByte(0x7F);
            Assert.True(tracker.ApplySpawnPlayer(s0c.ToArray()));
        }

        // S0F SpawnMob with EndlessIDs 16-bit mobType (400 -> mob#400) and health 15.5
        using (var s0f = new MemoryStream())
        {
            WriteVarInt(s0f, 202);
            WriteInt16BE(s0f, 400); // > 255 extended EndlessIDs mob type
            WriteInt32BE(s0f, 6 * 32);
            WriteInt32BE(s0f, 64 * 32);
            WriteInt32BE(s0f, 0);
            s0f.WriteByte(0);
            s0f.WriteByte(0);
            s0f.WriteByte(0);
            WriteInt16BE(s0f, 0);
            WriteInt16BE(s0f, 0);
            WriteInt16BE(s0f, 0);
            s0f.WriteByte(3);
            s0f.WriteByte(6);
            WriteSingleBE(s0f, 15.5f);
            s0f.WriteByte(0x7F);
            Assert.True(tracker.ApplySpawnMob(s0f.ToArray()));
        }

        // S0E SpawnObject dropped item (eid=303, type=2, pos=(2, 64, 0), data=1 + velocity)
        using (var s0e = new MemoryStream())
        {
            WriteVarInt(s0e, 303);
            s0e.WriteByte(2); // EntityItem
            WriteInt32BE(s0e, 2 * 32);
            WriteInt32BE(s0e, 64 * 32);
            WriteInt32BE(s0e, 0);
            s0e.WriteByte(0);
            s0e.WriteByte(0);
            WriteInt32BE(s0e, 1); // data > 0 -> velocity present
            WriteInt16BE(s0e, 0);
            WriteInt16BE(s0e, 0);
            WriteInt16BE(s0e, 0);
            Assert.True(tracker.ApplySpawnObject(s0e.ToArray()));
        }

        // S1C EntityMetadata attaching GTNH ItemStack (id=954, count=2, dmg=3, no NBT, trailing count=2) to eid=303
        using (var s1c = new MemoryStream())
        {
            WriteInt32BE(s1c, 303);
            s1c.WriteByte(5); // type=5 (ItemStack)
            s1c.WriteByte(10); // EntityItem stack watchId=10
            s1c.Write(Convert.FromHexString("000003BA020003FFFF02"));
            s1c.WriteByte(0x7F);
            Assert.True(tracker.ApplyEntityMetadata(s1c.ToArray()));
        }

        // S15 relative move on player 101 (+1 block on X) and S18 teleport on mob 202
        using (var s15 = new MemoryStream())
        {
            WriteInt32BE(s15, 101);
            s15.WriteByte(32);
            s15.WriteByte(0);
            s15.WriteByte(0);
            Assert.True(tracker.ApplyEntityRelMove(s15.ToArray(), hasLook: false));
        }
        using (var s18 = new MemoryStream())
        {
            WriteInt32BE(s18, 202);
            WriteInt32BE(s18, 10 * 32);
            WriteInt32BE(s18, 64 * 32);
            WriteInt32BE(s18, 0);
            s18.WriteByte(0);
            s18.WriteByte(0);
            Assert.True(tracker.ApplyEntityTeleport(s18.ToArray()));
        }

        Assert.Equal(3, tracker.Count);
        Assert.True(tracker.TryGetEntity(101, out var player));
        Assert.Equal(4.0, player!.X);
        Assert.True(tracker.TryGetEntity(202, out var mob));
        Assert.Equal(10.0, mob!.X);
        Assert.Equal("mob#400", mob.Name);

        Assert.True(Fml17Registry.TryParse(RegistryPacket(("\u0002BiomesOPlenty:logs4", 954)), out var registry));
        var catalog = Fml17ItemCatalog.LoadFromJson("""
        {
          "schema_version": 1,
          "format": "gtnh-companion-item-catalog",
          "entries": [
            { "name": "BiomesOPlenty:logs4", "damage": 3, "plain": "桃花心木原木" }
          ]
        }
        """).Catalog!;

        var result = new CmdResult();
        Assert.Equal(1, FmlEntities.Query(result, tracker, registry, catalog, filter: null, maxRadius: 32));
        Assert.Contains("3 tracked (players=1, mobs=1, items=1, objects=0, invalid=0)", result.result);
        Assert.Contains("桃花心木原木 [BiomesOPlenty:logs4] x2", result.result);
        Assert.Contains("Alex", result.result);
        Assert.Contains("mob#400 (hp=15.5)", result.result);

        // S13 DestroyEntities removes eid 202
        using (var s13 = new MemoryStream())
        {
            s13.WriteByte(1);
            WriteInt32BE(s13, 202);
            Assert.True(tracker.ApplyDestroyEntities(s13.ToArray()));
        }
        Assert.Equal(2, tracker.Count);
        Assert.False(tracker.TryGetEntity(202, out _));

        // Rejects malformed packets without corrupting existing state
        Assert.False(tracker.ApplySpawnMob([1, 2]));
        Assert.False(tracker.ApplyEntityMetadata([0, 0, 0, 1, 99, 0, 0x7F]));
        Assert.Equal(2, tracker.InvalidPacketCount);
        Assert.Equal(2, tracker.Count);

        tracker.Reset();
        Assert.Equal(0, tracker.Count);
    }
}
