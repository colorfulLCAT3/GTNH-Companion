using System.Text;
using System.Text.Json.Nodes;
using MinecraftClient.CommandHandler;
using MinecraftClient.Commands;
using MinecraftClient.Protocol.Handlers;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Tests;

public sealed class Fml17RegistryTests
{
    private static byte[] Packet(params (string Key, int Id)[] entries)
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
    public void OverlappingIdsAndNamesAreSeparateAndCaseSensitive()
    {
        var bytes = Packet(("\u0001minecraft:stone", 1), ("\u0002minecraft:stone", 1),
            ("\u0002mod:Test", 65536), ("\u0002mod:test", 260));
        Assert.True(Fml17Registry.TryParse(bytes, out var map));
        Assert.Equal(1, map.Blocks.Count);
        Assert.Equal(3, map.Items.Count);
        Assert.True(map.Items.TryGetId("mod:Test", out int id));
        Assert.Equal(65536, id);
        Assert.True(map.Items.TryGetName(260, out var name));
        Assert.Equal("mod:test", name);
        Assert.False(map.Blocks.TryGetId("mod:Test", out _));
    }

    [Fact]
    public void ReadsMultiByteCountAndUtf8LengthsAndBothSubstitutionLists()
    {
        var entries = Enumerable.Range(0, 15661).Select(i => ($"\u0001mod:{i}", i)).ToArray();
        string longName = "mod:" + new string('铁', 55);
        entries[0] = ("\u0001" + longName, 0);
        byte[] bytes = [.. Packet(entries), 1, 3, 97, 58, 98, 1, 3, 97, 58, 99];
        Assert.True(Fml17Registry.TryParse(bytes, out var map));
        Assert.Equal(15661, map.Blocks.Count);
        Assert.True(map.Blocks.TryGetName(0, out var name));
        Assert.Equal(longName, name);
        Assert.Equal(0, map.Items.Count);
    }

    [Fact]
    public void RejectsEveryTruncationExceptAnOmittedOptionalTail()
    {
        var core = Packet(("\u0001a:b", 1), ("\u0002a:b", 20000));
        byte[] bytes = [.. core, 1, 3, 97, 58, 98, 0];
        for (int size = 0; size < bytes.Length; size++)
        {
            if (size == core.Length) continue;
            Assert.False(Fml17Registry.TryParse(bytes.AsSpan(0, size), out var map));
            Assert.Null(map);
        }
        Assert.True(Fml17Registry.TryParse(bytes, out _));
    }

    [Theory]
    [InlineData("80808000")] // Oversize count
    [InlineData("0180800100")] // Oversize name length
    [InlineData("010201FF00")] // Invalid UTF-8
    [InlineData("0102034100")] // Unknown registry type
    [InlineData("010101000000")] // Missing name
    [InlineData("0102014180808000")] // Oversize ID
    [InlineData("00000001")] // Unexpected tail
    public void RejectsMalformedPayload(string hex)
    {
        Assert.False(Fml17Registry.TryParse(Convert.FromHexString(hex), out var map));
        Assert.Null(map);
    }

    [Theory]
    [InlineData("a:b", 2)]
    [InlineData("a:c", 1)]
    public void RejectsConflictingBindings(string name, int id)
    {
        Assert.False(Fml17Registry.TryParse(Packet(("\u0001a:b", 1), ("\u0001" + name, id)), out var map));
        Assert.Null(map);
    }

    [Fact]
    public void ConnectionResetAndInvalidReplacementDoNotReuseOldIds()
    {
        var info = new ForgeInfo(new JsonObject { ["modList"] = new JsonArray() }, FMLVersion.FML);
        Protocol18Forge Create() => new(info, 5, new DataTypes(5), null!, null!);
        var first = Create();
        var packet = Packet(("\u0001a:b", 8));
        Assert.True(first.ReadLegacyRegistry(packet));
        Assert.NotNull(first.Registry);
        Assert.Null(Create().Registry);
        int dimension = 0;
        Assert.True(first.HandlePluginMessage("FML|HS", new Queue<byte>([254]), ref dimension));
        Assert.Null(first.Registry);
        Assert.True(first.ReadLegacyRegistry(packet));
        Assert.False(first.ReadLegacyRegistry([1]));
        Assert.Null(first.Registry);
        Assert.True(first.ReadLegacyRegistry(packet));
        first.ClearRegistry();
        Assert.Null(first.Registry);
    }

    [Fact]
    public void CommandEscapesNetworkSuppliedFormattingAndControlCharacters()
    {
        var bytes = Packet(("\u0002mod:a\n\u001b[31m§c", 10));
        Assert.True(Fml17Registry.TryParse(bytes, out var map));
        var result = new CmdResult();
        Assert.Equal(1, FmlRegistry.Query(result, map, "item", "10"));
        Assert.Equal(@"item 10  mod:a\n\u001B[31m\u00A7c", result.result);
    }

    [Fact]
    public void CommandSupportsBothDirectionsAndBoundsSearchResults()
    {
        var bytes = Packet(Enumerable.Range(0, 12).Select(i => ($"\u0002mod:Part{i}", i)).ToArray());
        Assert.True(Fml17Registry.TryParse(bytes, out var map));
        var result = new CmdResult();
        Assert.Equal(1, FmlRegistry.Query(result, map, "item", "mod:Part1"));
        Assert.Equal("item 1  mod:Part1", result.result);
        Assert.Equal(1, FmlRegistry.Query(result, map, "item", "1"));
        Assert.Equal("item 1  mod:Part1", result.result);
        Assert.Equal(0, FmlRegistry.Query(result, map, "block", "1"));
        Assert.Equal(1, FmlRegistry.Query(result, map, "find", "PART"));
        Assert.Equal(9, result.result!.Split('\n').Length);
        Assert.Equal(0, FmlRegistry.Query(result, null));
    }
}
