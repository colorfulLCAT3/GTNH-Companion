using System.Buffers.Binary;
using System.IO.Compression;
using MinecraftClient.CommandHandler;
using Mode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;
using MinecraftClient.Commands;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Tests;

public sealed class Fml17InventoryTests
{
    private static byte[] Hex(string value) => Convert.FromHexString(value.Replace(" ", ""));

    private static byte[] WithTags(byte[] tags)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionMode.Compress, leaveOpen: true))
            gzip.Write(tags);
        byte[] length = new byte[stream.Length >= short.MaxValue ? 6 : 2];
        BinaryPrimitives.WriteInt16BigEndian(length, (short)Math.Min(stream.Length, short.MaxValue));
        if (length.Length == 6)
            BinaryPrimitives.WriteInt32BigEndian(length.AsSpan(2), (int)stream.Length);
        return [.. Hex("00000C08 01 006A"), .. length, .. stream.ToArray()];
    }

    [Fact]
    public void LegacySpawnAcknowledgementIncludesFeetAndStance()
    {
        double stance = 64.0 + 1.62f;
        var position = new Fml17Inventory.Position(0, new Location(2.5, stance, -3.5), 90, -10, false);
        byte[] payload = position.Acknowledge(new DataTypes(5));
        Assert.Equal(41, payload.Length);
        Assert.Equal(2.5, BinaryPrimitives.ReadDoubleBigEndian(payload));
        Assert.Equal(64, BinaryPrimitives.ReadDoubleBigEndian(payload.AsSpan(8)));
        Assert.Equal(stance, BinaryPrimitives.ReadDoubleBigEndian(payload.AsSpan(16)));
        Assert.Equal(-3.5, BinaryPrimitives.ReadDoubleBigEndian(payload.AsSpan(24)));
        Assert.Equal(90, BinaryPrimitives.ReadSingleBigEndian(payload.AsSpan(32)));
        Assert.Equal(-10, BinaryPrimitives.ReadSingleBigEndian(payload.AsSpan(36)));
        Assert.Equal(0, payload[40]);
    }

    [Fact]
    public void AdjacentEmptyExtendedAndUnknownSlotsDoNotLoseAlignment()
    {
        var bag = new Fml17Inventory(Mode.endlessids);
        Assert.True(bag.Apply(Hex("00 0003 FFFFFFFF 00000C08 02 006A FFFF 00010001 40 7FFF FFFF"), true));
        var slots = bag.Current!.Slots;
        Assert.Null(slots[0]);
        Assert.Equal(new Fml17ItemStack(3080, 2, 106, null), slots[1]);
        Assert.Equal(new Fml17ItemStack(65537, 64, 32767, null), slots[2]);
        Assert.True(Fml17Registry.TryParse([1, 4, 2, 97, 58, 98, 0x88, 0x18], out var registry));
        var result = new CmdResult();
        Assert.Equal(1, FmlBag.Query(result, bag, registry));
        Assert.Contains("a:b", result.result);
        Assert.Contains("65537", result.result);
        Assert.Contains("?", result.result);
    }

    [Fact]
    public void GtnhWindowWithOneStarterItemAndLargeStackUpdate()
    {
        // Reconstruct the 193-byte window layout observed on GTNH 2.9.3.
        byte[] data = [0, 0, 46, .. Enumerable.Repeat((byte)255, 36 * 4),
            .. Hex("0000188E 01 0000 FFFF 01"), .. Enumerable.Repeat((byte)255, 9 * 4)];
        var bag = new Fml17Inventory(Mode.gtnh);
        Assert.False(new Fml17Inventory(Mode.endlessids).Apply(data, true));
        Assert.True(bag.Apply(data, true));
        Assert.Equal(46, bag.Current!.Slots.Length);
        Assert.Equal(new Fml17ItemStack(6286, 1, 0, null), bag.Current.Slots[36]);
        Assert.True(bag.Apply(Hex("00 0025 00000004 00 0000 FFFF 8002"), false));
        Assert.Equal(256, bag.Current.Slots[37]!.Count);
        Assert.True(bag.Apply(Hex("00 0025 FFFFFFFF"), false));
        Assert.Null(bag.Current.Slots[37]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("80")]
    [InlineData("FFFFFFFF08")]
    [InlineData("808080808000")]
    public void GtnhRejectsMissingOrOverflowingCount(string count)
    {
        var bag = new Fml17Inventory(Mode.gtnh);
        Assert.False(bag.Apply(Hex("00 0001 00000004 01 0000 FFFF " + count), true));
    }

    [Fact]
    public void GtnhExtendedGzipLengthKeepsFollowingCountAndSlotAligned()
    {
        byte[] blob = new byte[40000];
        new Random(17).NextBytes(blob);
        byte[] stack = WithTags([.. Hex("0A0000 07 0001 62 00009C40"), .. blob, 0]);
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16BigEndian(stack.AsSpan(7)));
        var bag = new Fml17Inventory(Mode.gtnh);
        Assert.True(bag.Apply([0, 0, 2, .. stack, 1, .. Hex("00000001 02 0000 FFFF 02")], true));
        var slots = bag.Current!.Slots;
        Assert.Equal(blob, Assert.IsType<byte[]>(slots[0]!.Tags!["b"]));
        Assert.Equal(106, slots[0]!.Damage);
        Assert.Equal(2, slots[1]!.Count);
        Assert.False(bag.Apply(Hex("00 0000 00000C08 01 006A 7FFF FFFFFFFF 01"), false));
        Assert.Null(bag.Current);
    }

    [Fact]
    public void DecompressionLimitIsSharedBetweenSlots()
    {
        byte[] stack = WithTags([.. Hex("0A0000 07 0001 62 00100000"), .. new byte[1048576], 0]);
        var bag = new Fml17Inventory(Mode.gtnh);
        Assert.True(bag.Apply([0, 0, 1, .. stack, 1], true));
        Assert.False(bag.Apply([0, 0, 2, .. stack, 1, .. stack, 1], true));
        Assert.Null(bag.Current);
    }

    [Fact]
    public void StandardUsesShortIdsOnlyWhenSelected()
    {
        var data = Hex("00 0002 FFFF 0109 03 0000 FFFF");
        var bag = new Fml17Inventory(Mode.standard);
        Assert.True(bag.Apply(data, true));
        Assert.Equal(265, bag.Current!.Slots[1]!.Id);
        Assert.False(new Fml17Inventory(Mode.endlessids).Apply(data, true));
    }

    [Fact]
    public void CompressedCompoundUsesJavaStringsAndEndsBeforeNextSlot()
    {
        // Named compound, a nested display name with U+0000 and a surrogate pair, and a list of ints.
        var nbt = Hex("0A 0000 0A 0007 646973706C6179 08 0004 4E616D65 000B E99381 C080 EDA0BD EDB880 00 " +
                      "09 0001 61 03 00000002 00000007 FFFFFFFF 00");
        byte[] data = [0, 0, 2, .. WithTags(nbt), .. Hex("00000001 01 0000 FFFF")];
        var bag = new Fml17Inventory(Mode.endlessids);
        Assert.True(bag.Apply(data, true));
        var slots = bag.Current!.Slots;
        var tags = slots[0]!.Tags!;
        var display = Assert.IsType<Dictionary<string, object>>(tags["display"]);
        Assert.Equal("铁\0😀", display["Name"]);
        Assert.Equal(new object[] { 7, -1 }, Assert.IsType<object[]>(tags["a"]));
        Assert.Equal(1, slots[1]!.Id);
        var result = new CmdResult();
        FmlBag.Query(result, bag, null);
        Assert.DoesNotContain("铁", result.result);
        for (int i = 0; i < data.Length; i++)
        {
            Assert.False(bag.Apply(data.AsSpan(0, i), true));
            Assert.Null(bag.Current);
        }
    }

    [Fact]
    public void DeltasRequireSnapshotAndCannotMutatePreviouslyPublishedState()
    {
        var bag = new Fml17Inventory(Mode.endlessids);
        var empty = Hex("00 0001 FFFFFFFF");
        var update = Hex("00 0000 00000109 03 0000 FFFF");
        Assert.True(bag.Apply(update, false));
        Assert.Null(bag.Current);
        Assert.True(bag.Apply(empty, true));
        var first = bag.Current!;
        Assert.True(bag.Apply(update, false));
        Assert.Null(first.Slots[0]);
        var second = bag.Current!;
        Assert.Equal(3, second.Slots[0]!.Count);
        Assert.Equal(2, second.Revision);
        Assert.True(bag.Apply(Hex("FF FFFF FFFFFFFF"), false));
        Assert.True(bag.Apply(Hex("01 0001 FFFFFFFF"), true));
        Assert.Same(second, bag.Current);
        Assert.True(bag.Apply(Hex("00 0000 FFFFFFFF"), false));
        Assert.Null(bag.Current!.Slots[0]);
        Assert.False(bag.Apply(Hex("00 0001 FFFFFFFF"), false));
        Assert.Null(bag.Current);
        Assert.True(bag.Apply(empty, true));
        bag.Reset();
        Assert.Null(bag.Current);
    }

    [Theory]
    [InlineData("00 0001 FFFFFFFE")]
    [InlineData("00 0001 FFFFFFFF 00")]
    [InlineData("00 0001 00000001 01 0000 FFFE")]
    [InlineData("00 0001 00000001 01 0000 0000")]
    [InlineData("00 FFFF")]
    [InlineData("00 0101")]
    public void RejectsInvalidWindows(string hex)
    {
        var bag = new Fml17Inventory(Mode.endlessids);
        Assert.False(bag.Apply(Hex(hex), true));
        Assert.Null(bag.Current);
    }

    [Theory]
    [InlineData("0A0000 07 0001 61 7FFFFFFF 00")]
    [InlineData("0A0000 09 0001 61 01 7FFFFFFF 00")]
    [InlineData("0A0000 0B 0001 61 FFFFFFFF 00")]
    [InlineData("0A0000 00 01")]
    [InlineData("030000 00")]
    public void RejectsInvalidNbt(string hex)
    {
        var bag = new Fml17Inventory(Mode.endlessids);
        Assert.False(bag.Apply([0, 0, 1, .. WithTags(Hex(hex))], true));
    }

    [Fact]
    public void InvalidGzipOrExcessiveDepthNeverPublishesAPartialSnapshot()
    {
        var bag = new Fml17Inventory(Mode.endlessids);
        var stack = WithTags(Hex("0A000000"));
        stack[^8] ^= 1; // corrupt CRC
        Assert.False(bag.Apply([0, 0, 1, .. stack], true));
        BinaryPrimitives.WriteUInt32LittleEndian(stack.AsSpan()[^4..], uint.MaxValue);
        Assert.False(bag.Apply([0, 0, 1, .. stack], true));
        byte[] deep = [.. Enumerable.Repeat(Hex("0A0000"), 67).SelectMany(a => a), .. new byte[67]];
        Assert.False(bag.Apply([0, 0, 1, .. WithTags(deep)], true));
        Assert.Null(bag.Current);
    }

    [Fact]
    public void LegacyDropPacketAndHotbarDropValidation()
    {
        byte[] dropAll = Fml17Inventory.BuildLegacyDropHeldPacket(dropAll: true);
        byte[] dropOne = Fml17Inventory.BuildLegacyDropHeldPacket(dropAll: false);
        Assert.Equal([3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], dropAll);
        Assert.Equal([4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], dropOne);

        byte[] data = [0, 0, 46, .. Enumerable.Repeat((byte)255, 39 * 4),
            .. Hex("0000188E 01 0022 FFFF 01"), .. Enumerable.Repeat((byte)255, 6 * 4)];
        var bag = new Fml17Inventory(Mode.gtnh);
        Assert.True(bag.Apply(data, true));

        int sentSlot = -1;
        bool sentAll = false;
        var ok = new CmdResult();
        Assert.Equal(1, FmlBag.Drop(ok, bag, 39, (s, all) => { sentSlot = s; sentAll = all; return true; }));
        Assert.Equal(39, sentSlot);
        Assert.True(sentAll);

        Assert.Equal(0, FmlBag.Drop(new CmdResult(), bag, 38, (_, _) => true)); // empty slot
        Assert.Equal(0, FmlBag.Drop(new CmdResult(), bag, 10, (_, _) => true)); // non-hotbar slot
        Assert.Equal(0, FmlBag.Drop(new CmdResult(), null, 39, (_, _) => true)); // disabled
    }
}
