using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers.Forge;
using Mode = MinecraftClient.Settings.MainConfigHelper.MainConfig.AdvancedConfig.Fml17InventoryMode;

namespace MinecraftClient.Tests;

public sealed class Fml17BridgeTests
{
    private sealed class FakeBridgeHost : IFml17BridgeHost
    {
        public string Username { get; set; } = "MyCompanion";
        public string ServerHost => "example.invalid";
        public int ServerPort => 25565;
        public bool IsConnected { get; set; } = true;
        public bool ActionsEnabled { get; set; }
        public float Health { get; set; } = 20f;
        public int Food { get; set; } = 20;
        public int DayTick => 13888;
        public string[] OnlinePlayers => ["Alex"];
        public Fml17Registry? Registry { get; set; }
        public Fml17Inventory? Inventory { get; set; }
        public Fml17Container? Container { get; set; }
        public Fml17World? World { get; set; }
        public Fml17Entities? Entities { get; set; }
        public Fml17Movement? Movement { get; set; }
        public Fml17BlockActions? BlockActions { get; set; }
        public Fml17Smeltery? Smeltery { get; set; }
        public Fml17Quests? Quests { get; set; }
        public Fml17Veins? Veins { get; } = new();
        public Fml17PacketRecorder? PacketRecorder { get; set; }
        public Fml17CatalogLoadResult? ItemCatalog { get; set; }

        public List<string> SentChats { get; } = new();
        public List<(int Slot, bool DropAll)> Drops { get; } = new();
        public List<int> PutSlots { get; } = new();
        public List<short> TakeSlots { get; } = new();
        public List<(short Slot, byte Button, byte Mode)> Clicks { get; } = new();
        public bool LeaveBedCalled { get; private set; }
        public bool ClosedCalled { get; private set; }

        public bool DropHotbarSlot(int windowSlot, bool dropAll)
        {
            Drops.Add((windowSlot, dropAll));
            return true;
        }

        public bool TryInteractBlock(int targetX, int targetY, int targetZ, out byte face, out string error, int? windowSlot = null)
        {
            face = Fml17BlockActions.FaceUp;
            error = string.Empty;
            return true;
        }

        public bool TrySelectSmelteryFluid(int x, int y, int z, int fluidId, bool shiftPressed, out string error)
        {
            error = string.Empty;
            return true;
        }

        public bool TryUseHeldItem(int windowSlot, int holdMs, out string error)
        {
            error = string.Empty;
            return true;
        }

        public bool TryRespawn() => true;

        public bool TryAttackEntity(int entityId, out string error)
        {
            error = string.Empty;
            return true;
        }

        public bool TryPlaceBlock(int targetX, int targetY, int targetZ, int windowSlot, out int supportX, out int supportY, out int supportZ, out byte face, out string error)
        {
            supportX = targetX;
            supportY = targetY - 1;
            supportZ = targetZ;
            face = Fml17BlockActions.FaceUp;
            error = string.Empty;
            return true;
        }

        public bool TryStartBreakBlock(int targetX, int targetY, int targetZ, int durationMs, int? windowSlot, bool force, out byte face, out string error)
        {
            face = Fml17BlockActions.FaceUp;
            error = string.Empty;
            return true;
        }

        public bool TryCancelBreakBlock(out int x, out int y, out int z)
        {
            x = y = z = 0;
            return false;
        }

        public bool TryShiftClickContainerFromPlayer(int playerWindowSlot, out short mappedContainerSlot, out short actionId, out string error)
        {
            PutSlots.Add(playerWindowSlot);
            mappedContainerSlot = (short)(27 + Math.Max(0, playerWindowSlot - 9));
            actionId = 1;
            error = string.Empty;
            return true;
        }

        public bool TryShiftClickContainerSlot(short slotId, out short actionId, out string error)
        {
            TakeSlots.Add(slotId);
            actionId = 2;
            error = string.Empty;
            return true;
        }

        public bool TryClickContainerSlot(short slotId, byte button, byte mode, out short actionId, out string error)
        {
            Clicks.Add((slotId, button, mode));
            actionId = 3;
            error = string.Empty;
            return true;
        }

        public bool TryLeaveBed(out string error)
        {
            LeaveBedCalled = true;
            error = string.Empty;
            return true;
        }

        public bool TryCloseContainer(out byte windowId)
        {
            ClosedCalled = true;
            windowId = 1;
            return true;
        }

        public bool TryAcceptQuestInvite(int partyId, out string error)
        {
            error = string.Empty;
            return true;
        }

        public bool TryRequestQuestSync(out string error)
        {
            error = string.Empty;
            return true;
        }

        public void SendChat(string text) => SentChats.Add(text);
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

    private static byte[] BuildWindowItemsPacket(byte windowId, params (int Slot, int Id, byte Count, short Damage)[] items)
    {
        int totalSlots = 46;
        using var ms = new MemoryStream();
        ms.WriteByte(windowId);
        ms.WriteByte((byte)(totalSlots >> 8));
        ms.WriteByte((byte)(totalSlots & 0xFF));
        var map = items.ToDictionary(x => x.Slot);
        for (int i = 0; i < totalSlots; i++)
        {
            if (map.TryGetValue(i, out var item))
            {
                // EndlessIDs 32-bit BE id, 1-byte count, 16-bit BE damage, 16-bit -1 null NBT, ModularUI VarInt count
                ms.WriteByte((byte)(item.Id >> 24));
                ms.WriteByte((byte)(item.Id >> 16));
                ms.WriteByte((byte)(item.Id >> 8));
                ms.WriteByte((byte)(item.Id & 0xFF));
                ms.WriteByte(item.Count);
                ms.WriteByte((byte)(item.Damage >> 8));
                ms.WriteByte((byte)(item.Damage & 0xFF));
                ms.WriteByte(0xFF);
                ms.WriteByte(0xFF);
                ms.WriteByte(item.Count);
            }
            else
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(0xFF);
                ms.WriteByte(0xFF);
                ms.WriteByte(0xFF);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void ParsesServerUtilitiesAndVanillaChatEventsCleanly()
    {
        string suJson = """{"translate":"serverutilities.chat.format","with":[{"text":"§b[玩家] §fSampleOwner"},{"text":"§a测试消息乙"}]}""";
        var su = Fml17Bridge.ParseChatEvent("serverutilities.chat.format", suJson, isJson: true);
        Assert.Equal("player", su.Kind);
        Assert.Equal("SampleOwner", su.Sender);
        Assert.Equal("测试消息乙", su.Message);
        Assert.Equal("<SampleOwner> 测试消息乙", su.CleanText);

        // Real GTNH 2.9.3 ServerUtilities 1-element "with" payload containing nested "extra" arrays.
        string suSingleJson = """{"translate":"serverutilities.chat.format","with":[{"extra":[{"extra":["<","SampleOwner",">"," "],"text":""},{"extra":["测试消息甲"],"text":""}],"text":""}]}""";
        var suSingle = Fml17Bridge.ParseChatEvent("serverutilities.chat.format", suSingleJson, isJson: true);
        Assert.Equal("player", suSingle.Kind);
        Assert.Equal("SampleOwner", suSingle.Sender);
        Assert.Equal("测试消息甲", suSingle.Message);
        Assert.Equal("<SampleOwner> 测试消息甲", suSingle.CleanText);

        string vanillaJson = """{"translate":"chat.type.text","with":[{"text":"Alice"},"hello world"]}""";
        var vanilla = Fml17Bridge.ParseChatEvent("<Alice> hello world", vanillaJson, isJson: true);
        Assert.Equal("player", vanilla.Kind);
        Assert.Equal("Alice", vanilla.Sender);
        Assert.Equal("hello world", vanilla.Message);

        var plain = Fml17Bridge.ParseChatEvent("<Bob> ping", "<Bob> ping", isJson: false);
        Assert.Equal("player", plain.Kind);
        Assert.Equal("Bob", plain.Sender);
        Assert.Equal("ping", plain.Message);

        var sys = Fml17Bridge.ParseChatEvent("§eMyCompanion joined the game", "", isJson: false);
        Assert.Equal("system", sys.Kind);
        Assert.Null(sys.Sender);
        Assert.Equal("MyCompanion joined the game", sys.CleanText);
    }

    [Fact]
    public void TeamAcceptRequiresDirectNotificationAndExactLocalGrantOnce()
    {
        var host = new FakeBridgeHost();
        string dir = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(dir, "bridge.json");
        string grant = Path.ChangeExtension(path, ".invite.json");
        try
        {
            using var bridge = new Fml17Bridge(host, 0, path);
            File.WriteAllText(grant, JsonSerializer.Serialize(new
            {
                Host = host.ServerHost, Port = 25565, Player = host.Username, Inviter = "Alex", Team = "Alex's Team"
            }));
            string notification = JsonSerializer.Serialize(new
            {
                translate = Fml17TeamInvite.Translation,
                with = new object[] { new { text = "Alex", color = "gold" }, new { text = "Alex's Team" },
                                      new { text = "/unexpected" }, new { text = "deny" } }
            });
            bridge.RecordChat("", notification, true);
            Assert.Empty(host.SentChats);
            host.ActionsEnabled = true;
            bridge.RecordChat("", notification.Replace("Alex", "Eve"), true);
            bridge.RecordChat("", notification.Replace("s Team", "s Other"), true);
            bridge.RecordChat("", JsonSerializer.Serialize(new { translate = "serverutilities.chat.format", with = new[] { notification } }), true);
            var invite = Fml17TeamInvite.Parse(notification)!;
            Assert.Null(invite.Claim(path, "other.invalid", 25565, host.Username));
            Assert.Null(invite.Claim(path, host.ServerHost, 25565, "Other"));
            Assert.Empty(host.SentChats);
            bridge.RecordChat("", notification, true);
            bridge.RecordChat("", notification, true);
            Assert.Equal("/gtnhteam accept \"Alex's Team\"", Assert.Single(host.SentChats));
            Assert.False(File.Exists(grant));
            Assert.True(File.Exists(grant + ".used"));
        }
        finally
        {
            File.Delete(grant);
            File.Delete(grant + ".used");
            File.Delete(path);
            Directory.Delete(dir);
        }
    }

    [Fact]
    public async Task EnforcesBearerAuthAndWritesDeletesTokenFile()
    {
        var host = new FakeBridgeHost();
        string tokenPath = Path.Combine(Path.GetTempPath(), $"fml17-bridge-test-{Guid.NewGuid():N}.json");

        string token;
        int port;
        using (var bridge = new Fml17Bridge(host, port: 0, tokenFilePath: tokenPath))
        {
            port = bridge.BoundPort;
            Assert.True(port > 0);
            Assert.True(File.Exists(tokenPath));

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(tokenPath));
            Assert.Equal("127.0.0.1", doc.RootElement.GetProperty("host").GetString());
            Assert.Equal(port, doc.RootElement.GetProperty("port").GetInt32());
            token = doc.RootElement.GetProperty("token").GetString()!;
            Assert.True(token.Length >= 32);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var noAuth = await http.GetAsync("/v1/state");
            Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);

            using var badReq = new HttpRequestMessage(HttpMethod.Get, "/v1/state");
            badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
            var badResp = await http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);

            using var okReq = new HttpRequestMessage(HttpMethod.Get, "/v1/state");
            okReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var okResp = await http.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            using var stateDoc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync());
            Assert.True(stateDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("MyCompanion", stateDoc.RootElement.GetProperty("player").GetString());
            Assert.Equal(13888, stateDoc.RootElement.GetProperty("day_tick").GetInt32());
            Assert.Equal("Alex", stateDoc.RootElement.GetProperty("online_players")[0].GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/veins")).StatusCode);
            Assert.True(host.Veins!.Apply(Fml17VeinsTests.Batch()));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var vp = JsonDocument.Parse(await http.GetStringAsync("/v1/veins?limit=1"));
            Assert.Equal(1, vp.RootElement.GetProperty("team_batches").GetInt32());
            Assert.Equal(-24, vp.RootElement.GetProperty("veins")[0].GetProperty("x").GetInt32());
        }

        Assert.False(File.Exists(tokenPath));
    }

    [Fact]
    public async Task ServesChineseBagEventsAndGatesWriteEndpoints()
    {
        string catalogJson = """
        {
          "schema_version": 1,
          "format": "gtnh-companion-item-catalog",
          "modpack": { "name": "GTNH", "version": "2.9.3", "language": "zh_CN" },
          "source": { "kind": "nei-itempanel-csv", "filename": "sample.csv", "sha256": "abc" },
          "entries": [
            { "name": "BiomesOPlenty:logs4", "damage": 3, "plain": "桃花心木原木" }
          ]
        }
        """;
        var catalog = Fml17ItemCatalog.LoadFromJson(catalogJson, "test.json");
        Assert.Equal(Fml17CatalogLoadStatus.Loaded, catalog.Status);

        Assert.True(Fml17Registry.TryParse(RegistryPacket(("\u0002BiomesOPlenty:logs4", 954)), out var reg));
        var inv = new Fml17Inventory(Mode.gtnh);
        Assert.True(inv.Apply(BuildWindowItemsPacket(0, (38, 954, 2, 3)), full: true));
        inv.LastPosition = new Fml17Inventory.Position(0, new Location(10.5, 65.62, -4.5), 0, 0, true);

        var host = new FakeBridgeHost
        {
            ActionsEnabled = false,
            Registry = reg,
            Inventory = inv,
            PacketRecorder = new Fml17PacketRecorder(),
            ItemCatalog = catalog
        };
        host.PacketRecorder.RecordUnknownPluginChannel("FML|HS", [1, 2, 3]); // ignored
        host.PacketRecorder.RecordUnknownPluginChannel("visualprospecting", [0x01, 0xAA, 0xBB, 0xCC]);
        host.PacketRecorder.RecordDecodeError("chunk", [0xDE, 0xAD], "bad_header");

        using var bridge = new Fml17Bridge(host, port: 0, explicitToken: "test-secret-token");
        bridge.RecordChat("serverutilities.chat.format", """{"translate":"serverutilities.chat.format","with":[{"text":"SampleOwner"},{"text":"把木头带过来"}]}""", true);
        bridge.RecordHealth(20f, 20);
        bridge.RecordHealth(16f, 20);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{bridge.BoundPort}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-secret-token");

        // Bag returns UTF-8 Chinese display name directly.
        string bagJson = await http.GetStringAsync("/v1/bag");
        Assert.Contains("桃花心木原木", bagJson);
        using (var bagDoc = JsonDocument.Parse(bagJson))
        {
            var items = bagDoc.RootElement.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal(38, items[0].GetProperty("slot").GetInt32());
            Assert.Equal("桃花心木原木", items[0].GetProperty("display_name").GetString());
        }

        // Events support monotonic since cursor and decode health damage.
        using (var evDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/events?since=0")))
        {
            var evs = evDoc.RootElement.GetProperty("events");
            Assert.Equal(3, evs.GetArrayLength());
            Assert.Equal("chat", evs[0].GetProperty("type").GetString());
            Assert.Equal("SampleOwner", evs[0].GetProperty("data").GetProperty("sender").GetString());
            Assert.Equal("把木头带过来", evs[0].GetProperty("data").GetProperty("message").GetString());
            Assert.True(evs[2].GetProperty("data").GetProperty("is_damage").GetBoolean());
        }

        using (var evSinceDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/events?since=2")))
        {
            var evs = evSinceDoc.RootElement.GetProperty("events");
            Assert.Equal(1, evs.GetArrayLength());
            Assert.Equal(3, evs[0].GetProperty("seq").GetInt64());
        }

        // Write endpoint blocked when ActionsEnabled is false.
        var blocked = await http.PostAsync("/v1/chat/send", new StringContent("""{"text":"你好"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);

        // Enable actions and verify slash command blocking, chat sending, rate limiting, and chest endpoints.
        host.ActionsEnabled = true;

        var slashBlocked = await http.PostAsync("/v1/chat/send", new StringContent("""{"text":"/op me"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, slashBlocked.StatusCode);
        Assert.Empty(host.SentChats);

        var chatOk = await http.PostAsync("/v1/chat/send", new StringContent("""{"text":"收到，马上来"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, chatOk.StatusCode);
        Assert.Single(host.SentChats);
        Assert.Equal("收到，马上来", host.SentChats[0]);

        var rateLimited = await http.PostAsync("/v1/chat/send", new StringContent("""{"text":"第二句太快"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.TooManyRequests, rateLimited.StatusCode);

        var putResp = await http.PostAsync("/v1/chest/put", new StringContent("""{"player_slot":38}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
        Assert.Contains(38, host.PutSlots);

        var takeResp = await http.PostAsync("/v1/chest/take", new StringContent("""{"container_slot":0}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, takeResp.StatusCode);
        Assert.Contains((short)0, host.TakeSlots);

        var closeResp = await http.PostAsync("/v1/chest/close", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, closeResp.StatusCode);
        Assert.True(host.ClosedCalled);

        var clickResp = await http.PostAsync("/v1/container/click", new StringContent("""{"slot":1,"button":1,"mode":0}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, clickResp.StatusCode);
        Assert.Contains(((short)1, (byte)1, (byte)0), host.Clicks);

        var bedResp = await http.PostAsync("/v1/player/leave-bed", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, bedResp.StatusCode);
        Assert.True(host.LeaveBedCalled);

        // Unknown packet blackbox returns captured channel + decode error, skipping ignored FML|HS.
        using (var pktDoc = JsonDocument.Parse(await http.GetStringAsync("/v1/packets/unknown")))
        {
            var chans = pktDoc.RootElement.GetProperty("channels");
            Assert.Equal(2, chans.GetArrayLength());
            Assert.Equal("visualprospecting", chans[1].GetProperty("channel").GetString());
            Assert.Equal("01aabbcc", chans[1].GetProperty("samples")[0].GetProperty("hex_preview").GetString());
        }

        var clearResp = await http.PostAsync("/v1/packets/clear", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
        Assert.Equal(0, host.PacketRecorder!.ChannelCount);
    }

    [Fact]
    public void ExtractSafeToolNbtExtractsWhitelistedFieldsAndIgnoresDisplayText()
    {
        var tags = new Dictionary<string, object>
        {
            ["display"] = new Dictionary<string, object> { ["Name"] = "Fake Diamond Pickaxe", ["Lore"] = new object[] { "ignore me" } },
            ["InfiTool"] = new Dictionary<string, object>
            {
                ["HarvestLevel"] = 3,
                ["Damage"] = 120,
                ["TotalDurability"] = 500,
                ["MiningSpeed"] = 650,
                ["Broken"] = (sbyte)0,
                ["Silk Touch"] = (sbyte)1,
                ["Lapis"] = 450
            },
            ["GT.ToolStats"] = new Dictionary<string, object>
            {
                ["PrimaryMaterial"] = "Steel",
                ["Damage"] = 100L,
                ["MaxDamage"] = 25600L,
                ["Electric"] = (sbyte)1,
                ["Mode"] = (sbyte)0
            },
            ["GT.ItemCharge"] = 50000L,
            ["ench"] = new object[]
            {
                new Dictionary<string, object> { ["id"] = (short)35, ["lvl"] = (short)2 }
            }
        };

        var safe = Fml17Bridge.ExtractSafeToolNbt(tags);
        Assert.NotNull(safe);
        Assert.False(safe!.ContainsKey("display"));

        var tic = Assert.IsType<Dictionary<string, object?>>(safe["tinkers"]);
        Assert.Equal(3L, tic["harvest_level"]);
        Assert.Equal(120L, tic["damage"]);
        Assert.Equal(500L, tic["total_durability"]);
        Assert.Equal(false, tic["broken"]);
        Assert.Equal(true, tic["silk_touch"]);

        var gt = Assert.IsType<Dictionary<string, object?>>(safe["gt_tool"]);
        Assert.Equal("Steel", gt["primary_material"]);
        Assert.Equal(50000L, gt["charge"]);
        Assert.Equal(true, gt["electric"]);

        var ench = Assert.IsType<List<Dictionary<string, long>>>(safe["enchantments"]);
        Assert.Single(ench);
        Assert.Equal(35L, ench[0]["id"]);
        Assert.Equal(2L, ench[0]["lvl"]);
    }

    [Fact]
    public async Task WorldBoxEndpointReturnsNonAirBlocksWithExtendedMetadata()
    {
        Assert.True(Fml17Registry.TryParse(RegistryPacket(("\u0001minecraft:stone", 1), ("\u0001gregtech:gt.blockores2", 500)), out var reg));
        var world = new Fml17World();
        Assert.True(world.ApplyChunkData(BuildSingleBlockChunkPacket(0, 0, localX: 2, y: 41, localZ: 0, blockId: 500, meta: 8855)));

        var host = new FakeBridgeHost
        {
            ActionsEnabled = false,
            Registry = reg,
            World = world
        };

        using var bridge = new Fml17Bridge(host, port: 0, explicitToken: "box-token");
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{bridge.BoundPort}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "box-token");

        using var doc = JsonDocument.Parse(await http.GetStringAsync("/v1/world/box?x0=0&y0=40&z0=-1&x1=4&y1=42&z1=1"));
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var blocks = doc.RootElement.GetProperty("blocks");
        Assert.Equal(1, blocks.GetArrayLength());
        Assert.Equal("gregtech:gt.blockores2", blocks[0].GetProperty("name").GetString());
        Assert.Equal(8855, blocks[0].GetProperty("metadata").GetInt32());
    }

    private static byte[] BuildSingleBlockChunkPacket(int chunkX, int chunkZ, int localX, int y, int localZ, int blockId, ushort meta)
    {
        int sectionIndex = y >> 4;
        ushort mask = (ushort)(1 << sectionIndex);
        int idx = ((y & 15) << 8) | ((localZ & 15) << 4) | (localX & 15);

        byte[] b1 = new byte[4096];
        byte[] b2Low = new byte[2048];
        b1[idx] = (byte)(blockId & 0xFF);
        int highNibble = (blockId >> 8) & 0x0F;
        b2Low[idx >> 1] = (idx & 1) == 0 ? (byte)highNibble : (byte)(highNibble << 4);

        using var idSlice = new MemoryStream();
        WriteInt32BE(idSlice, 1 << (sectionIndex * 2)); // mask=1 (12-bit block id)
        idSlice.Write(b1);
        idSlice.Write(b2Low);

        byte[] m1Low = new byte[2048];
        byte[] m1High = new byte[2048];
        byte[] m2 = new byte[4096];
        int lo4 = meta & 0x0F;
        int hi4 = (meta >> 4) & 0x0F;
        m1Low[idx >> 1] = (idx & 1) == 0 ? (byte)lo4 : (byte)(lo4 << 4);
        m1High[idx >> 1] = (idx & 1) == 0 ? (byte)hi4 : (byte)(hi4 << 4);
        m2[idx] = (byte)((meta >> 8) & 0xFF);

        using var metaSlice = new MemoryStream();
        WriteInt32BE(metaSlice, 0); // mask=0 -> 16-bit metadata
        metaSlice.Write(m1Low);
        metaSlice.Write(m1High);
        metaSlice.Write(m2);

        using var payloadMs = new MemoryStream();
        WriteInt32LE(payloadMs, 2);
        byte[] idName = Encoding.UTF8.GetBytes("endlessids:blockid");
        WriteInt32LE(payloadMs, idName.Length);
        payloadMs.Write(idName);
        byte[] idBytes = idSlice.ToArray();
        WriteInt32LE(payloadMs, idBytes.Length);
        payloadMs.Write(idBytes);

        byte[] metaName = Encoding.UTF8.GetBytes("endlessids:metadata");
        WriteInt32LE(payloadMs, metaName.Length);
        payloadMs.Write(metaName);
        byte[] metaBytes = metaSlice.ToArray();
        WriteInt32LE(payloadMs, metaBytes.Length);
        payloadMs.Write(metaBytes);

        byte[] uncompressed = payloadMs.ToArray();
        using var compMs = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compMs, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(uncompressed);
        byte[] compressed = compMs.ToArray();

        using var s21 = new MemoryStream();
        WriteInt32BE(s21, chunkX);
        WriteInt32BE(s21, chunkZ);
        s21.WriteByte(1);
        WriteUInt16BE(s21, mask);
        WriteInt32BE(s21, uncompressed.Length);
        WriteInt32BE(s21, compressed.Length);
        s21.Write(compressed);
        return s21.ToArray();
    }

    private static void WriteInt32LE(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt32BE(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt16BE(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }
}
