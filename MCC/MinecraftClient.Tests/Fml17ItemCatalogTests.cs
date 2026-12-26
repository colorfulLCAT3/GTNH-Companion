using System.Text;
using MinecraftClient.CommandHandler;
using MinecraftClient.Commands;
using MinecraftClient.Protocol.Handlers.Forge;
using Mode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Tests;

public sealed class Fml17ItemCatalogTests
{
    private static byte[] Hex(string value) => Convert.FromHexString(value.Replace(" ", ""));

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

    private static string SampleCatalogJson() => """
    {
      "schema_version": 1,
      "format": "gtnh-companion-item-catalog",
      "modpack": { "name": "GTNH", "version": "2.9.3", "language": "zh_CN" },
      "source": { "kind": "nei-itempanel-csv", "filename": "sample.csv", "sha256": "abc123" },
      "entries": [
        { "name": "questbook:ItemQuestBook", "damage": 0, "plain": "任务书" },
        { "name": "minecraft:gravel", "damage": 0, "plain": "沙砾" },
        { "name": "BiomesOPlenty:logs4", "damage": 0, "plain": "狱火原木" },
        { "name": "BiomesOPlenty:logs4", "damage": 3, "plain": "桃花心木原木" },
        { "name": "gregtech:gt.metaitem.01", "damage": 11032, "plain": "铁锭" },
        { "name": "gregtech:gt.metaitem.01", "damage": 11305, "plain": "钢锭" },
        { "name": "gregtech:gt.blockmachines", "damage": 101, "plain": "青铜蒸汽高炉" },
        { "name": "gregtech:gt.blockmachines", "damage": 106, "plain": "青铜蒸汽研磨机" },
        { "name": "mod:cell", "damage": 0, "plain": "空单元", "nbt_conflicts": 2 },
        { "name": "mod:crystal", "damage": 0, "nbt": "能量水晶" },
        { "name": "mod:tool", "damage": 12, "nbt_conflicts": 3 },
        { "name": "mod:ambig_plain", "damage": 1, "plain_conflicts": 2 }
      ]
    }
    """;

    [Fact]
    public void ResolvesObservedThreeSlotBackpackAndFormatsFmlBagWithChineseNames()
    {
        var loaded = Fml17ItemCatalog.LoadFromJson(SampleCatalogJson(), "synthetic.json");
        Assert.Equal(Fml17CatalogLoadStatus.Loaded, loaded.Status);
        Assert.NotNull(loaded.Catalog);

        var regBytes = RegistryPacket(
            ("\u0002questbook:ItemQuestBook", 6286),
            ("\u0002minecraft:gravel", 13),
            ("\u0002BiomesOPlenty:logs4", 954));
        Assert.True(Fml17Registry.TryParse(regBytes, out var registry));

        // 46-slot GTNH window: slot 36 questbook x1 (dmg 0), slot 37 gravel x1 (dmg 0), slot 38 logs4 x2 (dmg 3)
        byte[] packet =
        [
            0, 0, 46,
            .. Enumerable.Repeat((byte)255, 36 * 4),
            .. Hex("0000188E 01 0000 FFFF 01"),
            .. Hex("0000000D 01 0000 FFFF 01"),
            .. Hex("000003BA 02 0003 FFFF 02"),
            .. Enumerable.Repeat((byte)255, 7 * 4)
        ];
        var bag = new Fml17Inventory(Mode.gtnh);
        Assert.True(bag.Apply(packet, full: true));

        var slots = bag.Current!.Slots;
        var r36 = Fml17ItemCatalog.ResolveStack(slots[36]!, registry, loaded.Catalog);
        var r37 = Fml17ItemCatalog.ResolveStack(slots[37]!, registry, loaded.Catalog);
        var r38 = Fml17ItemCatalog.ResolveStack(slots[38]!, registry, loaded.Catalog);

        Assert.Equal(Fml17ItemResolutionStatus.Exact, r36.Status);
        Assert.Equal("任务书", r36.DisplayName);
        Assert.Equal(6286, r36.ItemId);
        Assert.Equal(1, r36.Count);

        Assert.Equal(Fml17ItemResolutionStatus.Exact, r37.Status);
        Assert.Equal("沙砾", r37.DisplayName);

        Assert.Equal(Fml17ItemResolutionStatus.Exact, r38.Status);
        Assert.Equal("桃花心木原木", r38.DisplayName);
        Assert.Equal((short)3, r38.Damage);
        Assert.Equal(2, r38.Count);

        var result = new CmdResult();
        Assert.Equal(1, FmlBag.Query(result, bag, registry, loaded));
        Assert.Contains("Slot 36: 任务书 [questbook:ItemQuestBook] (id=6286, count=1, damage=0, NBT keys=-)", result.result);
        Assert.Contains("Slot 37: 沙砾 [minecraft:gravel] (id=13, count=1, damage=0, NBT keys=-)", result.result);
        Assert.Contains("Slot 38: 桃花心木原木 [BiomesOPlenty:logs4] (id=954, count=2, damage=3, NBT keys=-)", result.result);
        // Must preserve raw Chinese rather than \uXXXX escaping
        Assert.DoesNotContain("\\u6843", result.result);
    }

    [Fact]
    public void DistinguishesMetaVariantsUnknownMetaUnknownRegistryAndNeverMatchesWildcard()
    {
        var catalog = Fml17ItemCatalog.LoadFromJson(SampleCatalogJson()).Catalog!;

        Assert.Equal("狱火原木", catalog.Resolve("BiomesOPlenty:logs4", 0).DisplayName);
        Assert.Equal("桃花心木原木", catalog.Resolve("BiomesOPlenty:logs4", 3).DisplayName);
        Assert.Equal("铁锭", catalog.Resolve("gregtech:gt.metaitem.01", 11032).DisplayName);
        Assert.Equal("钢锭", catalog.Resolve("gregtech:gt.metaitem.01", 11305).DisplayName);
        Assert.Equal("青铜蒸汽高炉", catalog.Resolve("gregtech:gt.blockmachines", 101).DisplayName);
        Assert.Equal("青铜蒸汽研磨机", catalog.Resolve("gregtech:gt.blockmachines", 106).DisplayName);

        // Unknown meta vs unknown registry name
        var unknownMeta = catalog.Resolve("BiomesOPlenty:logs4", 99);
        Assert.Equal(Fml17ItemResolutionStatus.UnknownDamage, unknownMeta.Status);
        Assert.Null(unknownMeta.DisplayName);

        // 32767 is never treated as wildcard
        var wildcard = catalog.Resolve("BiomesOPlenty:logs4", 32767);
        Assert.Equal(Fml17ItemResolutionStatus.UnknownDamage, wildcard.Status);
        Assert.Null(wildcard.DisplayName);

        var unknownName = catalog.Resolve("mod:does_not_exist", 0);
        Assert.Equal(Fml17ItemResolutionStatus.UnknownRegistryName, unknownName.Status);

        // Case-sensitive ordinal registry names
        var wrongCase = catalog.Resolve("biomesoplenty:logs4", 3);
        Assert.Equal(Fml17ItemResolutionStatus.UnknownRegistryName, wrongCase.Status);
    }

    [Fact]
    public void SameNumericIdMapsDifferentlyAcrossHandshakesAndSeparatesBlocksFromItems()
    {
        var catalog = Fml17ItemCatalog.LoadFromJson(SampleCatalogJson()).Catalog!;

        Assert.True(Fml17Registry.TryParse(RegistryPacket(
            ("\u0001minecraft:gravel", 954),
            ("\u0002BiomesOPlenty:logs4", 954)), out var handshake1));

        Assert.True(Fml17Registry.TryParse(RegistryPacket(
            ("\u0001BiomesOPlenty:logs4", 954),
            ("\u0002minecraft:gravel", 954)), out var handshake2));

        // Block-only ID must never be resolved as an item
        Assert.True(Fml17Registry.TryParse(RegistryPacket(
            ("\u0001minecraft:gravel", 777)), out var blockOnly));

        var stack1 = new Fml17ItemStack(954, 1, 3, null);
        var stack2 = new Fml17ItemStack(954, 1, 0, null);
        var blockOnlyStack = new Fml17ItemStack(777, 1, 0, null);

        Assert.Equal("桃花心木原木", Fml17ItemCatalog.ResolveStack(stack1, handshake1, catalog).DisplayName);
        Assert.Equal("沙砾", Fml17ItemCatalog.ResolveStack(stack2, handshake2, catalog).DisplayName);
        Assert.Equal(Fml17ItemResolutionStatus.UnknownItemId,
            Fml17ItemCatalog.ResolveStack(blockOnlyStack, blockOnly, catalog).Status);
        Assert.Equal(Fml17ItemResolutionStatus.NoRegistry,
            Fml17ItemCatalog.ResolveStack(stack1, null, catalog).Status);
    }

    [Fact]
    public void HandlesDuplicateEntriesSameKeyConflictAndNbtAmbiguityWithoutLastRowOverwrite()
    {
        string json = """
        {
          "schema_version": 1,
          "format": "gtnh-companion-item-catalog",
          "entries": [
            { "name": "minecraft:gravel", "damage": 0, "plain": "沙砾" },
            { "name": "minecraft:gravel", "damage": 0, "plain": "沙砾" },
            { "name": "mod:conflict", "damage": 1, "plain": "名称甲" },
            { "name": "mod:conflict", "damage": 1, "plain": "名称乙" },
            { "name": "mod:cell", "damage": 0, "plain": "空单元", "nbt_conflicts": 5 },
            { "name": "mod:crystal", "damage": 0, "nbt": "能量水晶" },
            { "name": "mod:tool", "damage": 12, "nbt_conflicts": 3 }
          ]
        }
        """;
        var catalog = Fml17ItemCatalog.LoadFromJson(json).Catalog!;

        // Identical duplicates merge cleanly
        Assert.Equal("沙砾", catalog.Resolve("minecraft:gravel", 0, hasNbt: false).DisplayName);
        Assert.Equal(Fml17ItemResolutionStatus.BaseNameWithNbt,
            catalog.Resolve("minecraft:gravel", 0, hasNbt: true).Status);
        Assert.Equal("沙砾", catalog.Resolve("minecraft:gravel", 0, hasNbt: true).DisplayName);

        // Conflicting plain names become Ambiguous rather than last-row-wins
        var conflict = catalog.Resolve("mod:conflict", 1, hasNbt: false);
        Assert.Equal(Fml17ItemResolutionStatus.Ambiguous, conflict.Status);
        Assert.Null(conflict.DisplayName);
        Assert.Equal(2, conflict.ConflictCount);

        // Cell: exact without NBT, ambiguous NBT with base display name when carrying NBT
        var emptyCell = catalog.Resolve("mod:cell", 0, hasNbt: false);
        Assert.Equal(Fml17ItemResolutionStatus.Exact, emptyCell.Status);
        Assert.Equal("空单元", emptyCell.DisplayName);

        var filledCell = catalog.Resolve("mod:cell", 0, hasNbt: true);
        Assert.Equal(Fml17ItemResolutionStatus.AmbiguousNbt, filledCell.Status);
        Assert.Null(filledCell.DisplayName);
        Assert.Equal("空单元", filledCell.BaseDisplayName);
        Assert.Equal(5, filledCell.ConflictCount);
        Assert.Contains("空单元", Fml17ItemCatalog.FormatStatusLabel(filledCell));
        Assert.Contains("5", Fml17ItemCatalog.FormatStatusLabel(filledCell));

        // Single NBT-only entry
        var crystalWithNbt = catalog.Resolve("mod:crystal", 0, hasNbt: true);
        Assert.Equal(Fml17ItemResolutionStatus.NbtUnverified, crystalWithNbt.Status);
        Assert.Equal("能量水晶", crystalWithNbt.DisplayName);
        Assert.Equal(Fml17ItemResolutionStatus.NbtRequired,
            catalog.Resolve("mod:crystal", 0, hasNbt: false).Status);

        // Ambiguous NBT-only entry
        var tool = catalog.Resolve("mod:tool", 12, hasNbt: true);
        Assert.Equal(Fml17ItemResolutionStatus.AmbiguousNbt, tool.Status);
        Assert.Null(tool.DisplayName);
        Assert.Null(tool.BaseDisplayName);
        Assert.Equal(3, tool.ConflictCount);
    }

    [Fact]
    public void SanitizesControlCharactersAnsiEscapesAndMinecraftFormatCodes()
    {
        string dirty = "\u001B[31m§c§l铁锭\r\nSlot 0: fake\t\u202E\u0000§r";
        string clean = Fml17ItemCatalog.SanitizeDisplayText(dirty);
        Assert.Equal("铁锭 Slot 0: fake", clean);
        Assert.DoesNotContain("\u001B", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("§", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", clean, StringComparison.Ordinal);

        string json = """
        {
          "schema_version": 1,
          "format": "gtnh-companion-item-catalog",
          "entries": [
            { "name": "mod:special", "damage": 0, "plain": "\u001B[32m§a电池, \"高能\" (16V)\n注入" }
          ]
        }
        """;
        var catalog = Fml17ItemCatalog.LoadFromJson(json).Catalog!;
        var resolved = catalog.Resolve("mod:special", 0);
        Assert.Equal("电池, \"高能\" (16V) 注入", resolved.DisplayName);

        // Internal spaces in 1.7.10 registry names are valid (e.g. Natura:Rare Tree),
        // while leading/trailing spaces or control chars in registry names are rejected.
        string spacedJson = """
        {
          "schema_version": 1,
          "format": "gtnh-companion-item-catalog",
          "entries": [
            { "name": "Natura:Rare Tree", "damage": 0, "plain": "枫树原木" }
          ]
        }
        """;
        var spacedCatalog = Fml17ItemCatalog.LoadFromJson(spacedJson).Catalog!;
        Assert.Equal("枫树原木", spacedCatalog.Resolve("Natura:Rare Tree", 0).DisplayName);
        Assert.Equal(Fml17CatalogLoadStatus.InvalidFormat, Fml17ItemCatalog.LoadFromJson(
            """{"schema_version":1,"format":"gtnh-companion-item-catalog","entries":[{"name":" Natura:Bad","damage":0,"plain":"x"}]}""").Status);
    }

    [Fact]
    public void HandlesMissingCorruptUnsupportedVersionWildcardInCatalogAndSpacesInPath()
    {
        Assert.Equal(Fml17CatalogLoadStatus.NotConfigured, Fml17ItemCatalog.Load("").Status);
        Assert.Equal(Fml17CatalogLoadStatus.FileNotFound, Fml17ItemCatalog.Load("nonexistent_catalog_99999.json").Status);
        Assert.Equal(Fml17CatalogLoadStatus.InvalidFormat, Fml17ItemCatalog.LoadFromJson("{bad json").Status);
        Assert.Equal(Fml17CatalogLoadStatus.InvalidFormat, Fml17ItemCatalog.LoadFromJson("""{"schema_version":1}""").Status);
        Assert.Equal(Fml17CatalogLoadStatus.UnsupportedVersion, Fml17ItemCatalog.LoadFromJson(
            """{"schema_version":99,"format":"gtnh-companion-item-catalog","entries":[]}""").Status);
        Assert.Equal(Fml17CatalogLoadStatus.InvalidFormat, Fml17ItemCatalog.LoadFromJson(
            """{"schema_version":1,"format":"gtnh-companion-item-catalog","entries":[{"name":"a:b","damage":32767,"plain":"bad"}]}""").Status);

        string dir = Path.Combine(Path.GetTempPath(), "gtnh catalog test " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string fileWithSpaces = Path.Combine(dir, "item catalog zh_CN.json");
            File.WriteAllText(fileWithSpaces, SampleCatalogJson(), new UTF8Encoding(false));
            var loaded = Fml17ItemCatalog.Load(fileWithSpaces);
            Assert.Equal(Fml17CatalogLoadStatus.Loaded, loaded.Status);
            Assert.Equal("桃花心木原木", loaded.Catalog!.Resolve("BiomesOPlenty:logs4", 3).DisplayName);

            string badUtf8 = Path.Combine(dir, "corrupt.json");
            File.WriteAllBytes(badUtf8, [0xFF, 0xFE, 0x00, 0x01]);
            Assert.Equal(Fml17CatalogLoadStatus.InvalidFormat, Fml17ItemCatalog.Load(badUtf8).Status);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void NoCatalogAndFailedCatalogStillAllowFmlBagWithDiagnosticsAndHideNbtContent()
    {
        Assert.True(Fml17Registry.TryParse(RegistryPacket(("\u0002minecraft:gravel", 13)), out var registry));
        var bag = new Fml17Inventory(Mode.gtnh);
        Assert.True(bag.Apply([0, 0, 1, .. Hex("0000000D 01 0000 FFFF 01")], full: true));

        // Legacy no-catalog overload keeps original format
        var noCatalog = new CmdResult();
        Assert.Equal(1, FmlBag.Query(noCatalog, bag, registry));
        Assert.Contains("Slot 0: minecraft:gravel (id=13, count=1, damage=0, NBT keys=-)", noCatalog.result);
        Assert.DoesNotContain("Item catalog:", noCatalog.result);

        // Failed catalog still lists slots and prints a clear diagnostic line
        var failedCatalog = Fml17ItemCatalog.Load("missing_file_for_test.json");
        var withError = new CmdResult();
        Assert.Equal(1, FmlBag.Query(withError, bag, registry, failedCatalog));
        Assert.Contains("FileNotFound", withError.result);
        Assert.Contains("Slot 0: minecraft:gravel (id=13, count=1, damage=0, NBT keys=-)", withError.result);
    }

    [Fact]
    public void DurabilityFallbackMatchesOnlyAuthoritativelyMarkedSingleMetaItemsAndRejectsWildcard()
    {
        string json = """
        {
          "schema_version": 1,
          "format": "gtnh-companion-item-catalog",
          "entries": [
            { "name": "dreamcraft:WoodenBrickForm", "damage": 0, "plain": "砖模板", "durability": true },
            { "name": "TConstruct:pickaxe", "damage": 0, "plain": "镐", "durability": true },
            { "name": "BiomesOPlenty:logs4", "damage": 0, "plain": "未知木0" }
          ]
        }
        """;
        var catalog = Fml17ItemCatalog.LoadFromJson(json).Catalog!;

        // Authoritative durability item matches worn damage=191 and damage=100+NBT.
        var wornForm = catalog.Resolve("dreamcraft:WoodenBrickForm", 191, hasNbt: false);
        Assert.Equal(Fml17ItemResolutionStatus.DurabilityMatch, wornForm.Status);
        Assert.Equal("砖模板", wornForm.DisplayName);
        Assert.Contains("砖模板", Fml17ItemCatalog.FormatStatusLabel(wornForm), StringComparison.Ordinal);

        var wornPick = catalog.Resolve("TConstruct:pickaxe", 100, hasNbt: true);
        Assert.Equal(Fml17ItemResolutionStatus.DurabilityMatch, wornPick.Status);
        Assert.Equal("镐", wornPick.DisplayName);

        // Recipe wildcard 32767 is NEVER matched even for durability items.
        Assert.Equal(Fml17ItemResolutionStatus.UnknownDamage, catalog.Resolve("dreamcraft:WoodenBrickForm", 32767).Status);

        // Non-durability subtype item MUST still return UnknownDamage for unknown meta.
        Assert.Equal(Fml17ItemResolutionStatus.UnknownDamage, catalog.Resolve("BiomesOPlenty:logs4", 3).Status);
    }

    [Fact]
    public void OfflineLookupCliReusesResolverForExactAmbiguousAndMissingCatalog()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gtnh lookup " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "catalog.json");
            File.WriteAllText(path, SampleCatalogJson(), new UTF8Encoding(false));

            using var sw1 = new StringWriter();
            Assert.Equal(0, Fml17ItemCatalog.RunOfflineLookup(
                [$"--catalog={path}", "--name=BiomesOPlenty:logs4", "--damage=3"], sw1));
            Assert.Contains("桃花心木原木", sw1.ToString());
            Assert.Contains("Exact", sw1.ToString());

            using var sw2 = new StringWriter();
            Assert.Equal(0, Fml17ItemCatalog.RunOfflineLookup(
                [$"--catalog={path}", "--name=mod:cell", "--damage=0", "--nbt"], sw2));
            Assert.Contains("AmbiguousNbt", sw2.ToString());
            Assert.Contains("空单元", sw2.ToString());

            using var sw3 = new StringWriter();
            Assert.Equal(1, Fml17ItemCatalog.RunOfflineLookup(
                [$"--catalog={Path.Combine(dir, "missing.json")}", "--name=minecraft:gravel"], sw3));
            Assert.Contains("FileNotFound", sw3.ToString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
