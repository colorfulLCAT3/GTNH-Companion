using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MinecraftClient.Mapping;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal sealed record Fml17ParsedChat(
    string Kind,
    string? Sender,
    string Message,
    string CleanText);

internal sealed record Fml17BridgeEvent(
    long Seq,
    string TsUtc,
    string Type,
    Dictionary<string, object?> Data);

internal interface IFml17BridgeHost
{
    string Username { get; }
    string ServerHost { get; }
    int ServerPort { get; }
    bool IsConnected { get; }
    bool ActionsEnabled { get; }
    float Health { get; }
    int Food { get; }
    int DayTick { get; }
    string[] OnlinePlayers { get; }
    Fml17Registry? Registry { get; }
    Fml17Inventory? Inventory { get; }
    Fml17Container? Container { get; }
    Fml17World? World { get; }
    Fml17Entities? Entities { get; }
    Fml17Movement? Movement { get; }
    Fml17BlockActions? BlockActions { get; }
    Fml17Smeltery? Smeltery { get; }
    Fml17Quests? Quests { get; }
    Fml17Veins? Veins { get; }
    Fml17PacketRecorder? PacketRecorder { get; }
    Fml17CatalogLoadResult? ItemCatalog { get; }

    bool DropHotbarSlot(int windowSlot, bool dropAll);
    bool TryInteractBlock(int targetX, int targetY, int targetZ, out byte face, out string error, int? windowSlot = null);
    bool TrySelectSmelteryFluid(int x, int y, int z, int fluidId, bool shiftPressed, out string error);
    bool TryUseHeldItem(int windowSlot, int holdMs, out string error);
    bool TryRespawn();
    bool TryAttackEntity(int entityId, out string error);
    bool TryPlaceBlock(int targetX, int targetY, int targetZ, int windowSlot, out int supportX, out int supportY, out int supportZ, out byte face, out string error);
    bool TryStartBreakBlock(int targetX, int targetY, int targetZ, int durationMs, int? windowSlot, bool force, out byte face, out string error);
    bool TryCancelBreakBlock(out int x, out int y, out int z);
    bool TryShiftClickContainerFromPlayer(int playerWindowSlot, out short mappedContainerSlot, out short actionId, out string error);
    bool TryShiftClickContainerSlot(short slotId, out short actionId, out string error);
    bool TryClickContainerSlot(short slotId, byte button, byte mode, out short actionId, out string error);
    bool TryCloseContainer(out byte windowId);
    bool TryLeaveBed(out string error);
    bool TryAcceptQuestInvite(int partyId, out string error);
    bool TryRequestQuestSync(out string error);
    void SendChat(string text);
}

internal sealed class McClientFml17BridgeHost(McClient client) : IFml17BridgeHost
{
    public string Username => client.GetUsername();
    public string ServerHost => client.GetServerHost();
    public int ServerPort => client.GetServerPort();
    public bool IsConnected => !client.DisconnectCompletion.IsCompleted;
    public bool ActionsEnabled => client.ForgeActionsEnabled;
    public float Health => client.GetHealth();
    public int Food => client.GetSaturation();
    public int DayTick => client.FmlDayTick;
    public string[] OnlinePlayers => client.GetOnlinePlayers();
    public Fml17Registry? Registry => client.ForgeRegistry;
    public Fml17Inventory? Inventory => client.ForgeInventory;
    public Fml17Container? Container => client.ForgeContainer;
    public Fml17World? World => client.ForgeWorld;
    public Fml17Entities? Entities => client.ForgeEntities;
    public Fml17Movement? Movement => client.ForgeMovement;
    public Fml17BlockActions? BlockActions => client.ForgeBlockActions;
    public Fml17Smeltery? Smeltery => client.ForgeSmeltery;
    public Fml17Quests? Quests => client.ForgeQuests;
    public Fml17Veins? Veins => client.ForgeVeins;
    public Fml17PacketRecorder? PacketRecorder => client.ForgePacketRecorder;
    public Fml17CatalogLoadResult? ItemCatalog => client.ForgeItemCatalog;

    public bool DropHotbarSlot(int windowSlot, bool dropAll) => client.DropForgeHotbarSlot(windowSlot, dropAll);
    public bool TryInteractBlock(int targetX, int targetY, int targetZ, out byte face, out string error, int? windowSlot = null) =>
        client.TryInteractForgeBlock(targetX, targetY, targetZ, out face, out error, windowSlot);
    public bool TrySelectSmelteryFluid(int x, int y, int z, int fluidId, bool shiftPressed, out string error) =>
        client.TrySelectForgeSmelteryFluid(x, y, z, fluidId, shiftPressed, out error);
    public bool TryUseHeldItem(int windowSlot, int holdMs, out string error) =>
        client.TryUseForgeHeldItem(windowSlot, holdMs, out error);
    public bool TryRespawn() => client.SendRespawnPacket();
    public bool TryAttackEntity(int entityId, out string error) => client.TryAttackForgeEntity(entityId, out error);
    public bool TryPlaceBlock(int targetX, int targetY, int targetZ, int windowSlot, out int supportX, out int supportY, out int supportZ, out byte face, out string error) =>
        client.TryPlaceForgeBlock(targetX, targetY, targetZ, windowSlot, out supportX, out supportY, out supportZ, out face, out error);
    public bool TryStartBreakBlock(int targetX, int targetY, int targetZ, int durationMs, int? windowSlot, bool force, out byte face, out string error) =>
        client.TryStartBreakForgeBlock(targetX, targetY, targetZ, durationMs, windowSlot, force, out face, out error);
    public bool TryCancelBreakBlock(out int x, out int y, out int z) =>
        client.TryCancelBreakForgeBlock(out x, out y, out z);
    public bool TryShiftClickContainerFromPlayer(int playerWindowSlot, out short mappedContainerSlot, out short actionId, out string error) =>
        client.TryShiftClickForgeContainerFromPlayer(playerWindowSlot, out mappedContainerSlot, out actionId, out error);
    public bool TryShiftClickContainerSlot(short slotId, out short actionId, out string error) =>
        client.TryShiftClickForgeContainerSlot(slotId, out actionId, out error);
    public bool TryClickContainerSlot(short slotId, byte button, byte mode, out short actionId, out string error) =>
        client.TryClickForgeContainerSlot(slotId, button, mode, out actionId, out error);
    public bool TryCloseContainer(out byte windowId) => client.TryCloseForgeContainer(out windowId);
    public bool TryLeaveBed(out string error) => client.TryLeaveForgeBed(out error);
    public bool TryAcceptQuestInvite(int partyId, out string error) => client.TryAcceptForgeQuestInvite(partyId, out error);
    public bool TryRequestQuestSync(out string error) => client.TryRequestForgeQuestSync(out error);
    public void SendChat(string text) => client.SendText(text);
}

/// <summary>
/// Opt-in loopback-only (127.0.0.1) HTTP+JSON control bridge for GTNH 1.7.10 FML subsystems.
/// Exposes structured state snapshots, event ring buffer, and guarded action endpoints for an external companion brain.
/// </summary>
internal sealed class Fml17Bridge : IDisposable
{
    internal const int MaxHeaderBytes = 8192;
    internal const int MaxBodyBytes = 65536;
    internal const int MaxEventHistory = 512;
    internal const int MaxChatChars = 100;
    internal const int MinChatIntervalMs = 750;
    internal const int ClientIoTimeoutMs = 5000;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private readonly IFml17BridgeHost host;
    private readonly byte[] authTokenBytes;
    private readonly string authToken;
    private readonly string? tokenFilePath;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cts = new();
    private readonly Task acceptLoopTask;
    private readonly object eventLock = new();
    private readonly Queue<Fml17BridgeEvent> events = new();
    private readonly object chatRateLock = new();

    private long nextEventSeq;
    private long lastChatSentTicks;
    private bool disposed;

    // Transition tracking for PollStateTransitions (20 TPS, zero allocations when unchanged).
    private float lastRecordedHealth = float.NaN;
    private Fml17MoveStatus lastMoveStatus = Fml17MoveStatus.Idle;
    private int lastMoveRubberbands;
    private string lastMoveReason = string.Empty;
    private bool lastContainerOpen;
    private int lastContainerRevision;
    private Fml17BlockActionState lastBlockState = Fml17BlockActionState.Idle;
    private string lastBlockDetail = string.Empty;
    private int lastQuestRevision;
    private int lastQuestCompletedCount;
    private int lastQuestInviteCount;
    private bool hasVeins;

    internal int BoundPort { get; }
    internal string? TokenFilePath => tokenFilePath;
    internal long LatestEventSeq => Volatile.Read(ref nextEventSeq);

    internal Fml17Bridge(
        IFml17BridgeHost host,
        int port,
        string? tokenFilePath = null,
        string? explicitToken = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (port < 0 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        this.host = host;
        authToken = string.IsNullOrWhiteSpace(explicitToken)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
            : explicitToken.Trim();
        authTokenBytes = Utf8NoBom.GetBytes(authToken);
        this.tokenFilePath = string.IsNullOrWhiteSpace(tokenFilePath) ? null : Path.GetFullPath(tokenFilePath);

        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        if (this.tokenFilePath != null)
            WriteTokenFile(this.tokenFilePath, BoundPort, authToken, host.Username);

        acceptLoopTask = Task.Run(() => AcceptLoopAsync(cts.Token));
    }

    internal void RecordChat(string parsedText, string rawContent, bool isJson)
    {
        if (isJson && Fml17TeamInvite.Parse(rawContent) is { } invite)
        {
            string? command = host.ActionsEnabled && host.Veins != null
                ? invite.Claim(tokenFilePath, host.ServerHost, host.ServerPort, host.Username) : null;
            if (command != null) host.SendChat(command);
            PushEvent("gtnh_team_invite", new Dictionary<string, object?>
            {
                ["sender"] = invite.Sender, ["team"] = invite.Team, ["accept_queued"] = command != null
            });
            return;
        }
        Fml17ParsedChat parsed = ParseChatEvent(parsedText, rawContent, isJson);
        if (string.IsNullOrEmpty(parsed.CleanText) && string.IsNullOrEmpty(parsed.Message))
            return;

        string? rawSample = isJson && !string.IsNullOrEmpty(rawContent)
            ? (rawContent.Length <= 2048 ? rawContent : rawContent[..2048])
            : null;

        PushEvent("chat", new Dictionary<string, object?>
        {
            ["kind"] = parsed.Kind,
            ["sender"] = parsed.Sender,
            ["message"] = parsed.Message,
            ["text"] = parsed.CleanText,
            ["is_self"] = parsed.Sender != null && parsed.Sender.Equals(host.Username, StringComparison.OrdinalIgnoreCase),
            ["raw_json"] = rawSample
        });
    }

    internal void RecordHealth(float health, int food)
    {
        float prev = lastRecordedHealth;
        lastRecordedHealth = health;
        bool hasPrev = !float.IsNaN(prev);
        float delta = hasPrev ? health - prev : 0f;
        if (hasPrev && Math.Abs(delta) < 0.01f && health > 0f)
            return;

        PushEvent("health", new Dictionary<string, object?>
        {
            ["health"] = Math.Round(health, 2),
            ["previous_health"] = hasPrev ? Math.Round(prev, 2) : null,
            ["delta"] = Math.Round(delta, 2),
            ["food"] = food,
            ["is_damage"] = hasPrev && delta < -0.01f,
            ["is_dead"] = health <= 0f
        });
    }

    internal void RecordDisconnect(string reason = "disconnected")
    {
        PushEvent("disconnect", new Dictionary<string, object?>
        {
            ["reason"] = reason
        });
    }

    /// <summary>Called on MCC's 20 TPS tick to emit structured state-change events without allocating on idle ticks.</summary>
    internal void PollStateTransitions()
    {
        int veinCount = host.Veins?.Count ?? 0;
        if (veinCount > 0 && !hasVeins)
            PushEvent("vp_markers", new Dictionary<string, object?> { ["count"] = veinCount });
        hasVeins = veinCount > 0;
        if (host.Movement is { } move)
        {
            var snap = move.Snapshot();
            if (snap.Status != lastMoveStatus ||
                snap.RubberbandCount != lastMoveRubberbands ||
                !string.Equals(snap.LastReason, lastMoveReason, StringComparison.Ordinal))
            {
                bool emit = snap.Status != lastMoveStatus || snap.RubberbandCount != lastMoveRubberbands;
                lastMoveStatus = snap.Status;
                lastMoveRubberbands = snap.RubberbandCount;
                lastMoveReason = snap.LastReason;
                if (emit)
                {
                    PushEvent("movement", new Dictionary<string, object?>
                    {
                        ["status"] = snap.Status.ToString(),
                        ["reason"] = snap.LastReason,
                        ["x"] = Math.Round(snap.X, 3),
                        ["feet_y"] = Math.Round(snap.FeetY, 3),
                        ["z"] = Math.Round(snap.Z, 3),
                        ["rubberbands"] = snap.RubberbandCount,
                        ["remaining_goal_distance"] = Math.Round(snap.RemainingGoalDistance, 2)
                    });
                }
            }
        }

        if (host.Container is { } container)
        {
            var csnap = container.Snapshot();
            if (csnap.IsOpen != lastContainerOpen || csnap.Revision != lastContainerRevision)
            {
                lastContainerOpen = csnap.IsOpen;
                lastContainerRevision = csnap.Revision;
                PushEvent("container", new Dictionary<string, object?>
                {
                    ["is_open"] = csnap.IsOpen,
                    ["window_id"] = csnap.WindowId,
                    ["title"] = csnap.Title,
                    ["revision"] = csnap.Revision,
                    ["container_slots"] = csnap.ContainerSlotCount,
                    ["total_slots"] = csnap.Slots.Length
                });
            }
        }

        if (host.BlockActions is { } blockActions)
        {
            var bsnap = blockActions.Snapshot();
            if (bsnap.State != lastBlockState || !string.Equals(bsnap.Detail, lastBlockDetail, StringComparison.Ordinal))
            {
                bool emit = bsnap.State != lastBlockState && bsnap.State != Fml17BlockActionState.Idle;
                lastBlockState = bsnap.State;
                lastBlockDetail = bsnap.Detail;
                if (emit)
                {
                    PushEvent("block_action", new Dictionary<string, object?>
                    {
                        ["kind"] = bsnap.Kind.ToString(),
                        ["state"] = bsnap.State.ToString(),
                        ["x"] = bsnap.X,
                        ["y"] = bsnap.Y,
                        ["z"] = bsnap.Z,
                        ["detail"] = bsnap.Detail
                    });
                }
            }
        }

        if (host.Quests is { } quests)
        {
            var qsnap = quests.Snapshot();
            if (qsnap.Revision != lastQuestRevision)
            {
                bool emit = qsnap.CompletedCount != lastQuestCompletedCount || qsnap.PendingInvites.Length != lastQuestInviteCount;
                lastQuestRevision = qsnap.Revision;
                lastQuestCompletedCount = qsnap.CompletedCount;
                lastQuestInviteCount = qsnap.PendingInvites.Length;
                if (emit)
                {
                    PushEvent("quests", new Dictionary<string, object?>
                    {
                        ["synced"] = qsnap.Synced,
                        ["completed_count"] = qsnap.CompletedCount,
                        ["claimed_count"] = qsnap.ClaimedCount,
                        ["pending_invites"] = qsnap.PendingInvites.Length,
                        ["party_id"] = qsnap.CurrentParty?.PartyId,
                        ["party_name"] = qsnap.CurrentParty?.Name
                    });
                }
            }
        }
    }

    internal static Fml17ParsedChat ParseChatEvent(string parsedText, string rawContent, bool isJson)
    {
        string cleanParsed = StripMinecraftFormatting(parsedText);

        if (isJson && !string.IsNullOrWhiteSpace(rawContent))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(rawContent);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("translate", out JsonElement trEl) &&
                    trEl.ValueKind == JsonValueKind.String &&
                    root.TryGetProperty("with", out JsonElement withEl) &&
                    withEl.ValueKind == JsonValueKind.Array)
                {
                    string key = trEl.GetString() ?? string.Empty;
                    int withLen = withEl.GetArrayLength();
                    if (withLen >= 2 &&
                        (key.Equals("serverutilities.chat.format", StringComparison.Ordinal) ||
                         key.Equals("chat.type.text", StringComparison.Ordinal) ||
                         key.Equals("chat.type.announcement", StringComparison.Ordinal) ||
                         key.Equals("commands.message.display.incoming", StringComparison.Ordinal)))
                    {
                        string rawSender = StripMinecraftFormatting(ExtractChatComponentText(withEl[0]));
                        string sender = CleanSenderName(rawSender);
                        string msg = StripMinecraftFormatting(ExtractChatComponentText(withEl[1]));
                        if (!string.IsNullOrEmpty(sender) && !string.IsNullOrEmpty(msg))
                        {
                            string formatted = $"<{sender}> {msg}";
                            return new Fml17ParsedChat("player", sender, msg, formatted);
                        }
                    }
                    else if (withLen == 1 && key.Equals("serverutilities.chat.format", StringComparison.Ordinal))
                    {
                        string rendered = StripMinecraftFormatting(ExtractChatComponentText(withEl[0]));
                        if (TryParseAngleBracketChat(rendered, out string? singleSender, out string singleMsg))
                            return new Fml17ParsedChat("player", singleSender, singleMsg, rendered);
                        if (!string.IsNullOrEmpty(rendered))
                            cleanParsed = rendered;
                    }
                }

                string extracted = StripMinecraftFormatting(ExtractChatComponentText(root));
                if (!string.IsNullOrEmpty(extracted) &&
                    (string.IsNullOrEmpty(cleanParsed) || cleanParsed.Contains("serverutilities.chat.format", StringComparison.Ordinal)))
                {
                    cleanParsed = extracted;
                }
            }
            catch (JsonException)
            {
                // Fall back to parsedText below.
            }
        }

        if (TryParseAngleBracketChat(cleanParsed, out string? fallbackSender, out string fallbackMsg))
            return new Fml17ParsedChat("player", fallbackSender, fallbackMsg, cleanParsed);

        return new Fml17ParsedChat("system", null, cleanParsed, cleanParsed);
    }

    private static string ExtractChatComponentText(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                return el.GetString() ?? string.Empty;
            case JsonValueKind.Array:
            {
                var sb = new StringBuilder();
                foreach (JsonElement item in el.EnumerateArray())
                    sb.Append(ExtractChatComponentText(item));
                return sb.ToString();
            }
            case JsonValueKind.Object:
            {
                var sb = new StringBuilder();
                if (el.TryGetProperty("text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String)
                    sb.Append(textEl.GetString());
                if (el.TryGetProperty("extra", out JsonElement extraEl))
                    sb.Append(ExtractChatComponentText(extraEl));
                if (sb.Length == 0 && el.TryGetProperty("with", out JsonElement withEl))
                    sb.Append(ExtractChatComponentText(withEl));
                return sb.ToString();
            }
            default:
                return string.Empty;
        }
    }

    private static string CleanSenderName(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith('<') && trimmed.EndsWith('>') && trimmed.Length >= 3)
            trimmed = trimmed[1..^1].Trim();
        int colonIdx = trimmed.LastIndexOf(':');
        if (colonIdx == trimmed.Length - 1 && trimmed.Length > 1)
            trimmed = trimmed[..^1].Trim();
        // Strip leading [Rank] tags if present before a username.
        while (trimmed.StartsWith('['))
        {
            int endBracket = trimmed.IndexOf(']');
            if (endBracket <= 0 || endBracket + 1 >= trimmed.Length)
                break;
            trimmed = trimmed[(endBracket + 1)..].Trim();
        }
        return trimmed;
    }

    private static bool TryParseAngleBracketChat(string text, out string? sender, out string message)
    {
        sender = null;
        message = string.Empty;
        if (!text.StartsWith('<'))
            return false;
        int close = text.IndexOf('>');
        if (close <= 1 || close > 40 || close + 1 >= text.Length)
            return false;
        string candidate = CleanSenderName(text[1..close]);
        if (string.IsNullOrEmpty(candidate) || candidate.Contains(' '))
            return false;
        sender = candidate;
        message = text[(close + 1)..].Trim();
        return message.Length > 0;
    }

    internal static string StripMinecraftFormatting(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (ch == '\u00A7')
            {
                if (i + 1 < raw.Length)
                    i++;
                continue;
            }
            if (ch == '\r' || ch == '\n' || ch == '\t')
            {
                sb.Append(' ');
                continue;
            }
            if (char.IsControl(ch))
                continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private void PushEvent(string type, Dictionary<string, object?> data)
    {
        lock (eventLock)
        {
            long seq = ++nextEventSeq;
            events.Enqueue(new Fml17BridgeEvent(
                seq,
                DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                type,
                data));
            while (events.Count > MaxEventHistory)
                events.Dequeue();
        }
    }

    private static void WriteTokenFile(string path, int port, string token, string player)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var payload = new Dictionary<string, object?>
        {
            ["host"] = "127.0.0.1",
            ["port"] = port,
            ["token"] = token,
            ["pid"] = Environment.ProcessId,
            ["player"] = player,
            ["started_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        File.WriteAllText(path, json, Utf8NoBom);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                    break;
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken ct)
    {
        using (tcpClient)
        {
            try
            {
                tcpClient.ReceiveTimeout = ClientIoTimeoutMs;
                tcpClient.SendTimeout = ClientIoTimeoutMs;
                using NetworkStream stream = tcpClient.GetStream();

                HttpRequestData? req = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                if (req == null)
                {
                    await WriteJsonResponseAsync(stream, 400, new { ok = false, error = "bad_request" }, ct).ConfigureAwait(false);
                    return;
                }

                if (!IsAuthorized(req.AuthorizationHeader))
                {
                    await WriteJsonResponseAsync(stream, 401, new { ok = false, error = "unauthorized" }, ct).ConfigureAwait(false);
                    return;
                }

                (int status, object body) = RouteRequest(req);
                await WriteJsonResponseAsync(stream, status, body, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
            catch (IOException)
            {
                // Client disconnected early.
            }
            catch (Exception ex)
            {
                try
                {
                    using NetworkStream stream = tcpClient.GetStream();
                    await WriteJsonResponseAsync(stream, 500, new { ok = false, error = "internal_error", detail = ex.Message }, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore secondary socket error.
                }
            }
        }
    }

    private bool IsAuthorized(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return false;
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        string candidate = header[prefix.Length..].Trim();
        byte[] candidateBytes = Utf8NoBom.GetBytes(candidate);
        if (candidateBytes.Length != authTokenBytes.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(candidateBytes, authTokenBytes);
    }

    private sealed record HttpRequestData(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        string? AuthorizationHeader,
        string Body);

    private static async Task<HttpRequestData?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxHeaderBytes];
        int totalRead = 0;
        int headerEnd = -1;

        while (totalRead < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(totalRead, MaxHeaderBytes - totalRead), ct).ConfigureAwait(false);
            if (n <= 0)
                return null;
            totalRead += n;
            headerEnd = FindHeaderEnd(buffer.AsSpan(0, totalRead));
            if (headerEnd >= 0)
                break;
        }

        if (headerEnd < 0)
            return null;

        string headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
            return null;

        string[] requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
            return null;

        string method = requestLine[0].ToUpperInvariant();
        string rawTarget = requestLine[1];
        string path = rawTarget;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            string queryStr = rawTarget[(qIdx + 1)..];
            foreach (string pair in queryStr.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq >= 0)
                {
                    string k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                    string v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                    query[k] = v;
                }
                else
                {
                    query[Uri.UnescapeDataString(pair.Replace('+', ' '))] = string.Empty;
                }
            }
        }

        int contentLength = 0;
        string? authHeader = null;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
                continue;
            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength) ||
                    contentLength < 0 ||
                    contentLength > MaxBodyBytes)
                {
                    return null;
                }
            }
            else if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                authHeader = value;
            }
        }

        string body = string.Empty;
        if (contentLength > 0)
        {
            byte[] bodyBytes = new byte[contentLength];
            int alreadyInBuf = totalRead - (headerEnd + 4);
            int copied = Math.Min(Math.Max(alreadyInBuf, 0), contentLength);
            if (copied > 0)
                Buffer.BlockCopy(buffer, headerEnd + 4, bodyBytes, 0, copied);

            while (copied < contentLength)
            {
                int n = await stream.ReadAsync(bodyBytes.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
                if (n <= 0)
                    return null;
                copied += n;
            }
            body = Utf8NoBom.GetString(bodyBytes);
        }

        return new HttpRequestData(method, path, query, authHeader, body);
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteJsonResponseAsync(NetworkStream stream, int statusCode, object payload, CancellationToken ct)
    {
        string reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            429 => "Too Many Requests",
            _ => "Internal Server Error"
        };

        byte[] bodyBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        string header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            $"Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);

        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private (int Status, object Body) RouteRequest(HttpRequestData req)
    {
        if (req.Method == "GET")
        {
            return req.Path switch
            {
                "/v1/state" => (200, BuildStatePayload()),
                "/v1/bag" => (200, BuildBagPayload()),
                "/v1/container" => (200, BuildContainerPayload()),
                "/v1/entities" => (200, BuildEntitiesPayload(req.Query)),
                "/v1/world/find" => HandleWorldFind(req.Query),
                "/v1/world/at" => HandleWorldAt(req.Query),
                "/v1/world/box" => HandleWorldBox(req.Query),
                "/v1/world/tile" => HandleWorldTile(req.Query),
                "/v1/quests" => (200, BuildQuestsPayload()),
                "/v1/veins" => (200, BuildVeinsPayload(req.Query)),
                "/v1/packets/unknown" => (200, BuildUnknownPacketsPayload(req.Query)),
                "/v1/events" => (200, BuildEventsPayload(req.Query)),
                _ => (404, new { ok = false, error = "not_found" })
            };
        }

        if (req.Method == "POST")
        {
            if (!host.ActionsEnabled)
                return (403, new { ok = false, error = "actions_disabled" });

            return req.Path switch
            {
                "/v1/move/go" => HandleMoveGo(req.Body),
                "/v1/move/to" => HandleMoveTo(req.Body),
                "/v1/move/approach" => HandleMoveApproach(req.Body),
                "/v1/move/stop" => HandleMoveStop(),
                "/v1/block/use" => HandleBlockUse(req.Body),
                "/v1/smeltery/select_fluid" => HandleSmelterySelectFluid(req.Body),
                "/v1/block/place" => HandleBlockPlace(req.Body),
                "/v1/block/break" => HandleBlockBreak(req.Body),
                "/v1/block/stop" => HandleBlockStop(),
                "/v1/chest/open" => HandleChestOpen(req.Body),
                "/v1/chest/put" => HandleChestPut(req.Body),
                "/v1/chest/take" => HandleChestTake(req.Body),
                "/v1/chest/close" => HandleChestClose(),
                "/v1/container/click" => HandleContainerClick(req.Body),
                "/v1/player/leave-bed" => HandleLeaveBed(),
                "/v1/player/use-item" => HandleUseItem(req.Body),
                "/v1/player/respawn" => HandleRespawn(),
                "/v1/player/attack" => HandleAttack(req.Body),
                "/v1/bag/drop" => HandleBagDrop(req.Body),
                "/v1/quests/accept-invite" => HandleQuestAcceptInvite(req.Body),
                "/v1/quests/sync" => HandleQuestSync(),
                "/v1/packets/clear" => HandleClearPackets(),
                "/v1/chat/send" => HandleChatSend(req.Body),
                _ => (404, new { ok = false, error = "not_found" })
            };
        }

        return (405, new { ok = false, error = "method_not_allowed" });
    }

    private Fml17Inventory.Position? GetBestPosition() =>
        host.Movement?.CurrentPosition ?? host.World?.LastPosition ?? host.Inventory?.LastPosition ?? host.Entities?.LastPosition;

    private object BuildStatePayload()
    {
        var pos = GetBestPosition();
        var moveSnap = host.Movement?.Snapshot();
        var blockSnap = host.BlockActions?.Snapshot();
        var contSnap = host.Container?.Snapshot();
        var reg = host.Registry;
        var cat = host.ItemCatalog;

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["player"] = host.Username,
            ["connected"] = host.IsConnected,
            ["actions_enabled"] = host.ActionsEnabled,
            ["health"] = Math.Round(host.Health, 2),
            ["food"] = host.Food,
            ["day_tick"] = host.DayTick,
            ["online_players"] = host.OnlinePlayers,
            ["latest_event_seq"] = LatestEventSeq,
            ["position"] = pos == null ? null : new Dictionary<string, object?>
            {
                ["dimension"] = pos.Dimension,
                ["x"] = Math.Round(pos.Location.X, 3),
                ["feet_y"] = Math.Round(pos.Location.Y - Fml17Movement.EyeHeight, 3),
                ["eye_y"] = Math.Round(pos.Location.Y, 3),
                ["z"] = Math.Round(pos.Location.Z, 3),
                ["yaw"] = Math.Round(pos.Yaw, 2),
                ["pitch"] = Math.Round(pos.Pitch, 2),
                ["on_ground"] = pos.OnGround
            },
            ["registry"] = reg == null ? null : new Dictionary<string, object?>
            {
                ["blocks"] = reg.Blocks.Count,
                ["items"] = reg.Items.Count
            },
            ["catalog"] = cat == null ? null : new Dictionary<string, object?>
            {
                ["status"] = cat.Status.ToString(),
                ["entries"] = cat.Catalog?.EntryCount ?? 0,
                ["language"] = cat.Catalog?.Metadata.Language
            },
            ["world"] = host.World == null ? null : new Dictionary<string, object?>
            {
                ["chunks"] = host.World.LoadedChunkCount,
                ["invalid_packets"] = host.World.InvalidPacketCount
            },
            ["entities"] = host.Entities == null ? null : new Dictionary<string, object?>
            {
                ["count"] = host.Entities.Count,
                ["invalid_packets"] = host.Entities.InvalidPacketCount
            },
            ["movement"] = moveSnap == null ? null : new Dictionary<string, object?>
            {
                ["status"] = moveSnap.Value.Status.ToString(),
                ["remaining_steps"] = moveSnap.Value.RemainingSteps,
                ["total_steps"] = moveSnap.Value.TotalSteps,
                ["rubberbands"] = moveSnap.Value.RubberbandCount,
                ["hops_completed"] = moveSnap.Value.HopsCompleted,
                ["distance_walked"] = Math.Round(moveSnap.Value.TotalDistanceWalked, 2),
                ["remaining_goal_distance"] = Math.Round(moveSnap.Value.RemainingGoalDistance, 2),
                ["reason"] = moveSnap.Value.LastReason
            },
            ["block_action"] = blockSnap == null ? null : new Dictionary<string, object?>
            {
                ["kind"] = blockSnap.Value.Kind.ToString(),
                ["state"] = blockSnap.Value.State.ToString(),
                ["x"] = blockSnap.Value.X,
                ["y"] = blockSnap.Value.Y,
                ["z"] = blockSnap.Value.Z,
                ["detail"] = blockSnap.Value.Detail
            },
            ["container"] = contSnap == null ? null : new Dictionary<string, object?>
            {
                ["is_open"] = contSnap.IsOpen,
                ["window_id"] = contSnap.WindowId,
                ["title"] = contSnap.Title,
                ["container_slots"] = contSnap.ContainerSlotCount,
                ["revision"] = contSnap.Revision
            },
            ["quests"] = host.Quests?.Snapshot() is { } qSnap ? new Dictionary<string, object?>
            {
                ["synced"] = qSnap.Synced,
                ["completed_count"] = qSnap.CompletedCount,
                ["claimed_count"] = qSnap.ClaimedCount,
                ["in_progress_count"] = qSnap.InProgressCount,
                ["party_name"] = qSnap.CurrentParty?.Name,
                ["pending_invites"] = qSnap.PendingInvites.Length
            } : null,
            ["unknown_packet_channels"] = host.PacketRecorder?.ChannelCount ?? 0
        };
    }

    private Dictionary<string, object?> SerializeItemSlot(int slot, Fml17ItemStack item)
    {
        var registry = host.Registry;
        var catalog = host.ItemCatalog?.Catalog;
        var res = Fml17ItemCatalog.ResolveStack(item, registry, catalog);
        var payload = new Dictionary<string, object?>
        {
            ["slot"] = slot,
            ["id"] = item.Id,
            ["registry_name"] = res.RegistryName,
            ["damage"] = item.Damage,
            ["count"] = item.Count,
            ["has_nbt"] = item.Tags != null,
            ["nbt_key_count"] = item.Tags?.Count ?? 0,
            ["display_name"] = res.DisplayName,
            ["label"] = catalog != null ? Fml17ItemCatalog.FormatStatusLabel(res) : (res.RegistryName ?? $"id:{item.Id}"),
            ["resolution_status"] = res.Status.ToString()
        };
        if (ExtractSafeToolNbt(item.Tags) is { } toolNbt)
            payload["tool_nbt"] = toolNbt;
        return payload;
    }

    /// <summary>
    /// Whitelist-only read-only extraction of structured numeric/material tool metadata (TiC InfiTool, GT.ToolStats, vanilla ench).
    /// Never exposes untrusted free-text custom names, lore, or book pages.
    /// </summary>
    internal static Dictionary<string, object?>? ExtractSafeToolNbt(IReadOnlyDictionary<string, object>? tags)
    {
        if (tags == null || tags.Count == 0)
            return null;

        var result = new Dictionary<string, object?>();

        if (tags.TryGetValue("InfiTool", out object? infiObj) && infiObj is IReadOnlyDictionary<string, object> infi)
        {
            var tic = new Dictionary<string, object?>();
            CopyLong(infi, "HarvestLevel", tic, "harvest_level");
            CopyLong(infi, "Damage", tic, "damage");
            CopyLong(infi, "TotalDurability", tic, "total_durability");
            CopyLong(infi, "MiningSpeed", tic, "mining_speed");
            CopyLong(infi, "Head", tic, "head");
            CopyLong(infi, "Modifiers", tic, "modifiers");
            CopyLong(infi, "Lapis", tic, "lapis");
            CopyLong(infi, "ToolEXP", tic, "tool_xp");
            CopyLong(infi, "ToolLevel", tic, "tool_level");
            CopyLong(infi, "HarvestLevelXP", tic, "harvest_level_xp");
            if (TryGetLong(infi, "Broken", out long broken))
                tic["broken"] = broken != 0;
            if (TryGetLong(infi, "Silk Touch", out long silk))
                tic["silk_touch"] = silk != 0;
            if (tic.Count > 0)
                result["tinkers"] = tic;
        }

        if (tags.TryGetValue("GT.ToolStats", out object? gtObj) && gtObj is IReadOnlyDictionary<string, object> gtStats)
        {
            var gt = new Dictionary<string, object?>();
            CopySafeToken(gtStats, "PrimaryMaterial", gt, "primary_material");
            CopySafeToken(gtStats, "SecondaryMaterial", gt, "secondary_material");
            CopyLong(gtStats, "Damage", gt, "damage");
            CopyLong(gtStats, "MaxDamage", gt, "max_damage");
            CopyLong(gtStats, "Mode", gt, "mode");
            if (TryGetLong(gtStats, "Electric", out long electric))
                gt["electric"] = electric != 0;
            if (TryGetLong(tags, "GT.ItemCharge", out long charge))
                gt["charge"] = charge;
            if (gt.Count > 0)
                result["gt_tool"] = gt;
        }

        if (tags.TryGetValue("ench", out object? enchObj) && enchObj is object[] enchArr && enchArr.Length > 0)
        {
            var enchList = new List<Dictionary<string, long>>();
            foreach (object elem in enchArr)
            {
                if (elem is IReadOnlyDictionary<string, object> eDict &&
                    TryGetLong(eDict, "id", out long id) &&
                    TryGetLong(eDict, "lvl", out long lvl))
                {
                    enchList.Add(new Dictionary<string, long> { ["id"] = id, ["lvl"] = lvl });
                }
                if (enchList.Count >= 16)
                    break;
            }
            if (enchList.Count > 0)
                result["enchantments"] = enchList;
        }

        return result.Count > 0 ? result : null;
    }

    private static bool TryGetLong(IReadOnlyDictionary<string, object> dict, string key, out long value)
    {
        value = 0;
        if (!dict.TryGetValue(key, out object? raw) || raw == null)
            return false;
        switch (raw)
        {
            case sbyte sb: value = sb; return true;
            case byte b: value = b; return true;
            case short s: value = s; return true;
            case int i: value = i; return true;
            case long l: value = l; return true;
            default: return false;
        }
    }

    private static void CopyLong(IReadOnlyDictionary<string, object> src, string srcKey, Dictionary<string, object?> dst, string dstKey)
    {
        if (TryGetLong(src, srcKey, out long val))
            dst[dstKey] = val;
    }

    private static void CopySafeToken(IReadOnlyDictionary<string, object> src, string srcKey, Dictionary<string, object?> dst, string dstKey)
    {
        if (!src.TryGetValue(srcKey, out object? raw) || raw is not string text)
            return;
        string trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64)
            return;
        foreach (char c in trimmed)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-' || c == ' '))
                return;
        }
        dst[dstKey] = trimmed;
    }

    private object BuildBagPayload()
    {
        var inv = host.Inventory;
        var snap = inv?.Current;
        if (snap == null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["ready"] = false,
                ["revision"] = 0,
                ["total_slots"] = 0,
                ["items"] = Array.Empty<object>()
            };
        }

        var items = new List<Dictionary<string, object?>>();
        for (int i = 0; i < snap.Slots.Length; i++)
        {
            if (snap.Slots[i] is { } stack)
                items.Add(SerializeItemSlot(i, stack));
        }

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["ready"] = true,
            ["revision"] = snap.Revision,
            ["total_slots"] = snap.Slots.Length,
            ["items"] = items
        };
    }

    private object BuildContainerPayload()
    {
        var cont = host.Container;
        if (cont == null)
            return new Dictionary<string, object?> { ["ok"] = true, ["is_open"] = false, ["items"] = Array.Empty<object>() };

        var snap = cont.Snapshot();
        var items = new List<Dictionary<string, object?>>();
        var playerSlots = new List<Dictionary<string, object?>>();
        if (snap.IsOpen)
        {
            int limit = Math.Min(snap.ContainerSlotCount > 0 ? snap.ContainerSlotCount : snap.Slots.Length, snap.Slots.Length);
            for (int i = 0; i < limit; i++)
            {
                if (snap.Slots[i] is { } stack)
                    items.Add(SerializeItemSlot(i, stack));
            }
            for (int i = limit; i < snap.Slots.Length; i++)
            {
                if (snap.Slots[i] is { } stack)
                {
                    var entry = SerializeItemSlot(i, stack);
                    entry["player_slot"] = 9 + (i - limit);
                    playerSlots.Add(entry);
                }
            }
        }

        var props = new Dictionary<string, short>(snap.Properties.Count);
        foreach (var kv in snap.Properties)
            props[kv.Key.ToString(CultureInfo.InvariantCulture)] = kv.Value;

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["is_open"] = snap.IsOpen,
            ["window_id"] = snap.WindowId,
            ["inventory_type"] = snap.InventoryType,
            ["title"] = snap.Title,
            ["container_slots"] = snap.ContainerSlotCount,
            ["total_slots"] = snap.Slots.Length,
            ["revision"] = snap.Revision,
            ["slot_revision"] = snap.SlotRevision,
            ["property_revision"] = snap.PropertyRevision,
            ["last_action_id"] = snap.LastActionId,
            ["last_confirmed_action_id"] = snap.LastConfirmedActionId,
            ["last_confirmed_window_id"] = snap.LastConfirmedWindowId,
            ["last_transaction_accepted"] = snap.LastTransactionAccepted,
            ["transaction_count"] = snap.TransactionCount,
            ["invalid_packets"] = snap.InvalidPacketCount,
            ["properties"] = props,
            ["cursor_item"] = snap.CursorItem != null ? SerializeItemSlot(-1, snap.CursorItem) : null,
            ["items"] = items,
            ["player_slots"] = playerSlots
        };
    }

    private object BuildEntitiesPayload(Dictionary<string, string> query)
    {
        double radius = ParseDoubleQuery(query, "radius", 32.0, 1.0, 128.0);
        string kindFilter = query.TryGetValue("kind", out var k) ? k.Trim().ToLowerInvariant() : "all";
        var entities = host.Entities?.Snapshot() ?? Array.Empty<Fml17Entity>();
        var pos = GetBestPosition();

        var list = new List<Dictionary<string, object?>>();
        foreach (var e in entities)
        {
            string kindStr = e.Kind.ToString().ToLowerInvariant();
            if (kindFilter != "all" && kindFilter != kindStr)
                continue;

            double? dist = null;
            if (pos != null)
            {
                double dx = e.X - pos.Location.X;
                double dy = e.Y - (pos.Location.Y - Fml17Movement.EyeHeight);
                double dz = e.Z - pos.Location.Z;
                dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (dist.Value > radius)
                    continue;
            }

            string label = e.Kind switch
            {
                Fml17EntityKind.Player => e.Name ?? $"player#{e.EntityId}",
                Fml17EntityKind.Mob => Fml17Entities.GetMobLabel(e.TypeId),
                Fml17EntityKind.Item when e.DroppedItem is { } drop =>
                    host.ItemCatalog?.Catalog is { } cat
                        ? Fml17ItemCatalog.FormatStatusLabel(Fml17ItemCatalog.ResolveStack(drop, host.Registry, cat))
                        : (host.Registry != null && host.Registry.Items.TryGetName(drop.Id, out var rn) ? rn : $"item#{drop.Id}"),
                _ => e.Name ?? $"object#{e.TypeId}"
            };

            list.Add(new Dictionary<string, object?>
            {
                ["entity_id"] = e.EntityId,
                ["kind"] = kindStr,
                ["type_id"] = e.TypeId,
                ["name"] = label,
                ["x"] = Math.Round(e.X, 2),
                ["y"] = Math.Round(e.Y, 2),
                ["z"] = Math.Round(e.Z, 2),
                ["distance"] = dist.HasValue ? Math.Round(dist.Value, 2) : null,
                ["health"] = e.Health.HasValue ? Math.Round(e.Health.Value, 1) : null
            });
        }

        list.Sort((a, b) =>
        {
            double da = a["distance"] is double xa ? xa : double.MaxValue;
            double db = b["distance"] is double xb ? xb : double.MaxValue;
            return da.CompareTo(db);
        });

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["count"] = list.Count,
            ["entities"] = list
        };
    }

    private (int, object) HandleWorldFind(Dictionary<string, string> query)
    {
        if (host.World == null)
            return (200, new { ok = false, error = "world_disabled" });
        var pos = GetBestPosition();
        if (pos == null)
            return (200, new { ok = false, error = "no_position" });
        if (!query.TryGetValue("query", out var q) || string.IsNullOrWhiteSpace(q))
            return (400, new { ok = false, error = "missing_query" });

        int radius = ParseIntQuery(query, "radius", 16, 1, 32);
        int limit = ParseIntQuery(query, "limit", 16, 1, 64);
        double feetY = pos.Location.Y - Fml17Movement.EyeHeight;
        var matches = host.World.FindNearestBlocks(host.Registry, pos.Location.X, feetY, pos.Location.Z, q.Trim(), radius, limit);

        var items = new List<Dictionary<string, object?>>(matches.Length);
        foreach (var m in matches)
        {
            bool isDoor = Fml17Movement.IsInteractiveWoodenDoor(m.BlockName);
            bool? doorOpen = isDoor ? Fml17Movement.IsDoorOpen(host.World, m.X, m.Y, m.Z, m.State) : null;
            items.Add(new Dictionary<string, object?>
            {
                ["x"] = m.X,
                ["y"] = m.Y,
                ["z"] = m.Z,
                ["block_id"] = m.State.BlockId,
                ["metadata"] = m.State.Metadata,
                ["name"] = m.BlockName,
                ["distance"] = Math.Round(m.Distance, 2),
                ["is_wooden_door"] = isDoor,
                ["is_door_open"] = doorOpen
            });
        }

        return (200, new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["count"] = items.Count,
            ["blocks"] = items
        });
    }

    private (int, object) HandleWorldAt(Dictionary<string, string> query)
    {
        if (host.World == null)
            return (200, new { ok = false, error = "world_disabled" });
        if (!TryParseIntParam(query, "x", out int x) ||
            !TryParseIntParam(query, "y", out int y) ||
            !TryParseIntParam(query, "z", out int z))
        {
            return (400, new { ok = false, error = "missing_coordinates" });
        }

        bool loaded = host.World.TryGetBlock(x, y, z, out var state);
        if (!loaded)
            return (200, new { ok = true, loaded = false, x, y, z });

        string? name = host.Registry != null && host.Registry.Blocks.TryGetName(state.BlockId, out var bn) ? bn : null;
        bool isDoor = Fml17Movement.IsInteractiveWoodenDoor(name);
        bool? doorOpen = isDoor ? Fml17Movement.IsDoorOpen(host.World, x, y, z, state) : null;
        return (200, new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["loaded"] = true,
            ["x"] = x,
            ["y"] = y,
            ["z"] = z,
            ["block_id"] = state.BlockId,
            ["metadata"] = state.Metadata,
            ["name"] = name,
            ["passable"] = Fml17Movement.IsPassable(state, host.Registry),
            ["is_wooden_door"] = isDoor,
            ["is_door_open"] = doorOpen
        });
    }

    private (int, object) HandleWorldBox(Dictionary<string, string> query)
    {
        if (host.World == null)
            return (200, new { ok = false, error = "world_disabled" });
        if (!TryParseIntParam(query, "x0", out int x0) ||
            !TryParseIntParam(query, "y0", out int y0) ||
            !TryParseIntParam(query, "z0", out int z0) ||
            !TryParseIntParam(query, "x1", out int x1) ||
            !TryParseIntParam(query, "y1", out int y1) ||
            !TryParseIntParam(query, "z1", out int z1))
        {
            return (400, new { ok = false, error = "missing_box_coordinates" });
        }

        if (x0 > x1) (x0, x1) = (x1, x0);
        if (y0 > y1) (y0, y1) = (y1, y0);
        if (z0 > z1) (z0, z1) = (z1, z0);
        y0 = Math.Clamp(y0, 0, 255);
        y1 = Math.Clamp(y1, 0, 255);

        long volume = (long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1);
        if (volume <= 0 || volume > 16384)
            return (400, new { ok = false, error = "box_volume_out_of_range", max_volume = 16384 });

        bool includeAir = query.TryGetValue("include_air", out var ia) && ia.Equals("true", StringComparison.OrdinalIgnoreCase);
        var nameCache = new Dictionary<int, string?>();
        var blocks = new List<Dictionary<string, object?>>();
        int unloadedCount = 0;

        for (int y = y0; y <= y1; y++)
        {
            for (int z = z0; z <= z1; z++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    if (!host.World.TryGetBlock(x, y, z, out var state))
                    {
                        unloadedCount++;
                        continue;
                    }
                    if (!includeAir && state.BlockId == 0)
                        continue;

                    if (!nameCache.TryGetValue(state.BlockId, out string? name))
                    {
                        name = host.Registry != null && host.Registry.Blocks.TryGetName(state.BlockId, out var bn) ? bn : null;
                        nameCache[state.BlockId] = name;
                    }

                    blocks.Add(new Dictionary<string, object?>
                    {
                        ["x"] = x,
                        ["y"] = y,
                        ["z"] = z,
                        ["block_id"] = state.BlockId,
                        ["metadata"] = state.Metadata,
                        ["name"] = name,
                        ["passable"] = Fml17Movement.IsPassable(state, host.Registry)
                    });
                }
            }
        }

        return (200, new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["box"] = new Dictionary<string, int> { ["x0"] = x0, ["y0"] = y0, ["z0"] = z0, ["x1"] = x1, ["y1"] = y1, ["z1"] = z1 },
            ["volume"] = volume,
            ["unloaded_blocks"] = unloadedCount,
            ["count"] = blocks.Count,
            ["blocks"] = blocks
        });
    }

    private object BuildVeinsPayload(Dictionary<string, string> query)
    {
        if (host.Veins == null) return new { ok = false, error = "vp_disabled" };
        int offset = ParseIntQuery(query, "offset", 0, 0, 65536);
        int limit = ParseIntQuery(query, "limit", 256, 0, 1024);
        var page = host.Veins.Snapshot(offset, limit);
        return new
        {
            ok = true, offset, total = page.Total, revision = page.Revision,
            packets_received = page.Received, team_batches = page.Catchups, live_batches = page.Live,
            world_seen = page.WorldSeen, invalid = page.Invalid, dropped = page.Dropped,
            unknown_type = page.LastUnknown,
            veins = page.Items.Select(v => new
            {
                dimension = v.Key.Dimension, chunk_x = v.Key.ChunkX, chunk_z = v.Key.ChunkZ,
                x = v.X, z = v.Z, name = v.Name, depleted = v.Depleted, source = v.Source, origin = v.Origin
            })
        };
    }

    private object BuildQuestsPayload()
    {
        if (host.Quests == null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["enabled"] = false,
                ["synced"] = false,
                ["completed_quest_ids"] = Array.Empty<string>(),
                ["claimed_quest_ids"] = Array.Empty<string>(),
                ["in_progress_quest_ids"] = Array.Empty<string>(),
                ["pending_invites"] = Array.Empty<object>()
            };
        }

        var snap = host.Quests.Snapshot();
        var completedIds = new List<string>();
        var claimedIds = new List<string>();
        var inProgressIds = new List<string>();
        foreach (var entry in snap.ProgressByQuestId.Values.OrderBy(e => e.QuestId, StringComparer.Ordinal))
        {
            if (entry.Completed)
            {
                completedIds.Add(entry.QuestId);
                if (entry.Claimed)
                    claimedIds.Add(entry.QuestId);
            }
            else if (entry.CompletedTaskCount > 0)
            {
                inProgressIds.Add(entry.QuestId);
            }
        }

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["enabled"] = true,
            ["synced"] = snap.Synced,
            ["definition_hash"] = snap.DefinitionHash,
            ["revision"] = snap.Revision,
            ["packets_received"] = snap.PacketsReceived,
            ["invalid_packets"] = snap.InvalidPacketCount,
            ["completed_count"] = completedIds.Count,
            ["claimed_count"] = claimedIds.Count,
            ["in_progress_count"] = inProgressIds.Count,
            ["party"] = snap.CurrentParty == null ? null : new Dictionary<string, object?>
            {
                ["party_id"] = snap.CurrentParty.PartyId,
                ["name"] = snap.CurrentParty.Name,
                ["members"] = snap.CurrentParty.Members.Select(m => new Dictionary<string, object?>
                {
                    ["uuid"] = m.Uuid,
                    ["name"] = m.Name,
                    ["status"] = m.Status
                }).ToArray()
            },
            ["pending_invites"] = snap.PendingInvites.Select(inv => new Dictionary<string, object?>
            {
                ["party_id"] = inv.PartyId,
                ["party_name"] = inv.PartyName,
                ["expiry_ms"] = inv.ExpiryMs
            }).ToArray(),
            ["completed_quest_ids"] = completedIds,
            ["claimed_quest_ids"] = claimedIds,
            ["in_progress_quest_ids"] = inProgressIds
        };
    }

    private (int, object) HandleQuestAcceptInvite(string body)
    {
        if (host.Quests == null)
            return (200, new { ok = false, error = "quests_disabled" });
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            int partyId;
            if (TryReadInt(doc.RootElement, "party_id", out int parsedId))
            {
                partyId = parsedId;
            }
            else
            {
                var snap = host.Quests.Snapshot();
                if (snap.PendingInvites.Length == 0)
                    return (200, new { ok = false, error = "no_pending_invites" });
                partyId = snap.PendingInvites[0].PartyId;
            }

            if (!host.TryAcceptQuestInvite(partyId, out string error))
                return (200, new { ok = false, error });

            return (200, new { ok = true, party_id = partyId });
        }
    }

    private (int, object) HandleQuestSync()
    {
        if (!host.TryRequestQuestSync(out string error))
            return (200, new { ok = false, error });
        return (200, new { ok = true });
    }

    private object BuildUnknownPacketsPayload(Dictionary<string, string> query)
    {
        if (host.PacketRecorder == null)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["enabled"] = false,
                ["dropped_channels"] = 0,
                ["channels"] = Array.Empty<object>()
            };
        }

        query.TryGetValue("channel", out string? filter);
        var (channels, dropped) = host.PacketRecorder.Snapshot(filter);
        var list = channels.Select(c => new Dictionary<string, object?>
        {
            ["channel"] = c.Channel,
            ["kind"] = c.Kind,
            ["hits"] = c.HitCount,
            ["first_seen_utc"] = c.FirstSeenUtc,
            ["last_seen_utc"] = c.LastSeenUtc,
            ["samples"] = c.Samples.Select(s => new Dictionary<string, object?>
            {
                ["ts_utc"] = s.TsUtc,
                ["total_bytes"] = s.TotalBytes,
                ["truncated"] = s.Truncated,
                ["discriminator"] = s.Discriminator,
                ["hex_preview"] = s.HexPreview,
                ["base64"] = s.Base64,
                ["note"] = s.Note
            }).ToArray()
        }).ToArray();

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["enabled"] = true,
            ["count"] = list.Length,
            ["dropped_channels"] = dropped,
            ["channels"] = list
        };
    }

    private (int, object) HandleClearPackets()
    {
        host.PacketRecorder?.Reset();
        return (200, new { ok = true });
    }

    private object BuildEventsPayload(Dictionary<string, string> query)
    {
        long since = ParseLongQuery(query, "since", 0, 0, long.MaxValue);
        int limit = ParseIntQuery(query, "limit", 100, 1, MaxEventHistory);

        List<Dictionary<string, object?>> list = new();
        long latest;
        lock (eventLock)
        {
            latest = nextEventSeq;
            foreach (var ev in events)
            {
                if (ev.Seq <= since)
                    continue;
                list.Add(new Dictionary<string, object?>
                {
                    ["seq"] = ev.Seq,
                    ["ts_utc"] = ev.TsUtc,
                    ["type"] = ev.Type,
                    ["data"] = ev.Data
                });
                if (list.Count >= limit)
                    break;
            }
        }

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["latest_seq"] = latest,
            ["events"] = list
        };
    }

    private (int, object) HandleMoveGo(string body)
    {
        if (host.World == null || host.Movement == null)
            return (200, new { ok = false, error = "world_disabled" });
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "x", out int x) ||
                !TryReadInt(doc.RootElement, "y", out int y) ||
                !TryReadInt(doc.RootElement, "z", out int z))
            {
                return (400, new { ok = false, error = "missing_coordinates" });
            }

            if (!host.Movement.TryStartLongRange(host.World, host.Registry, new Location(x, y, z), out var hop, out string reason))
                return (200, new { ok = false, error = reason });

            return (200, new
            {
                ok = true,
                goal = new { x, y, z },
                hop_goal = new { x = hop.GoalFeet.X, y = hop.GoalFeet.Y, z = hop.GoalFeet.Z },
                steps = hop.Steps.Length
            });
        }
    }

    private (int, object) HandleMoveTo(string body)
    {
        if (host.World == null || host.Movement == null)
            return (200, new { ok = false, error = "world_disabled" });
        var pos = GetBestPosition();
        if (pos == null)
            return (200, new { ok = false, error = "no_position" });
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "x", out int x) ||
                !TryReadInt(doc.RootElement, "y", out int y) ||
                !TryReadInt(doc.RootElement, "z", out int z))
            {
                return (400, new { ok = false, error = "missing_coordinates" });
            }

            Location startFeet = new(pos.Location.X, pos.Location.Y - Fml17Movement.EyeHeight, pos.Location.Z);
            var plan = Fml17Movement.PlanPath(host.World, host.Registry, startFeet, new Location(x, y, z), pos.Yaw, pos.Pitch);
            if (!plan.Success)
                return (200, new { ok = false, error = plan.Reason });
            if (!host.Movement.TryStartPlan(plan, out string reason))
                return (200, new { ok = false, error = reason });

            return (200, new
            {
                ok = true,
                goal = new { x = plan.GoalFeet.X, y = plan.GoalFeet.Y, z = plan.GoalFeet.Z },
                steps = plan.Steps.Length
            });
        }
    }

    private (int, object) HandleMoveApproach(string body)
    {
        if (host.World == null || host.Movement == null)
            return (200, new { ok = false, error = "world_disabled" });
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "x", out int x) ||
                !TryReadInt(doc.RootElement, "y", out int y) ||
                !TryReadInt(doc.RootElement, "z", out int z))
            {
                return (400, new { ok = false, error = "missing_coordinates" });
            }

            int radius = TryReadInt(doc.RootElement, "radius", out int r) ? Math.Clamp(r, 1, 4) : 2;
            if (!host.Movement.TryStartApproachBlock(host.World, host.Registry, new Location(x, y, z), radius, out var plan, out string reason))
                return (200, new { ok = false, error = reason });

            return (200, new
            {
                ok = true,
                target = new { x, y, z },
                goal = new { x = plan.GoalFeet.X, y = plan.GoalFeet.Y, z = plan.GoalFeet.Z },
                steps = plan.Steps.Length
            });
        }
    }

    private (int, object) HandleMoveStop()
    {
        if (host.Movement == null)
            return (200, new { ok = false, error = "world_disabled" });
        host.Movement.Stop("bridge_stop");
        return (200, new { ok = true });
    }

    private (int, object) HandleBlockUse(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "x", out int x) ||
                !TryReadInt(doc.RootElement, "y", out int y) ||
                !TryReadInt(doc.RootElement, "z", out int z))
            {
                return (400, new { ok = false, error = "missing_coordinates" });
            }

            int? slot = TryReadInt(doc.RootElement, "slot", out int s) ? s : null;
            if (!host.TryInteractBlock(x, y, z, out byte face, out string error, slot))
                return (200, new { ok = false, error });

            return (200, new { ok = true, x, y, z, face, slot });
        }
    }

    private (int, object) HandleWorldTile(Dictionary<string, string> query)
    {
        if (host.Smeltery == null)
            return (200, new { ok = false, error = "smeltery_tracker_unavailable" });

        if (!query.TryGetValue("x", out var xs) || !int.TryParse(xs, out int x) ||
            !query.TryGetValue("y", out var ys) || !int.TryParse(ys, out int y) ||
            !query.TryGetValue("z", out var zs) || !int.TryParse(zs, out int z))
        {
            var all = host.Smeltery.AllTiles().Select(t => new
            {
                x = t.X, y = t.Y, z = t.Z, id = t.Id, action = t.Action,
                liquids = t.Liquids.Select(l => new { fluid_name = l.FluidName, amount = l.Amount }).ToArray(),
                updated_at_utc = t.UpdatedAtUtc.ToString("O")
            }).ToArray();
            return (200, new { ok = true, count = all.Length, tiles = all });
        }

        if (!host.Smeltery.TryGetTile(x, y, z, out var snap) || snap == null)
            return (200, new { ok = true, found = false, x, y, z, liquids = Array.Empty<object>() });

        return (200, new
        {
            ok = true,
            found = true,
            x = snap.X,
            y = snap.Y,
            z = snap.Z,
            id = snap.Id,
            action = snap.Action,
            liquids = snap.Liquids.Select(l => new { fluid_name = l.FluidName, amount = l.Amount }).ToArray(),
            updated_at_utc = snap.UpdatedAtUtc.ToString("O")
        });
    }

    private (int, object) HandleSmelterySelectFluid(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "x", out int x) ||
                !TryReadInt(doc.RootElement, "y", out int y) ||
                !TryReadInt(doc.RootElement, "z", out int z) ||
                !TryReadInt(doc.RootElement, "fluid_id", out int fluidId))
            {
                return (400, new { ok = false, error = "missing_parameters" });
            }
            bool shift = doc.RootElement.TryGetProperty("shift", out var shEl) && shEl.ValueKind == JsonValueKind.True;
            if (!host.TrySelectSmelteryFluid(x, y, z, fluidId, shift, out string error))
                return (200, new { ok = false, error });
            return (200, new { ok = true, x, y, z, fluid_id = fluidId, shift });
        }
    }

    private (int, object) HandleBlockPlace(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "x", out int x) ||
                !TryReadInt(doc.RootElement, "y", out int y) ||
                !TryReadInt(doc.RootElement, "z", out int z) ||
                !TryReadInt(doc.RootElement, "slot", out int slot))
            {
                return (400, new { ok = false, error = "missing_parameters" });
            }

            if (!host.TryPlaceBlock(x, y, z, slot, out int sx, out int sy, out int sz, out byte face, out string error))
                return (200, new { ok = false, error });

            return (200, new { ok = true, x, y, z, slot, support = new { x = sx, y = sy, z = sz }, face });
        }
    }

    private (int, object) HandleBlockBreak(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "x", out int x) ||
                !TryReadInt(doc.RootElement, "y", out int y) ||
                !TryReadInt(doc.RootElement, "z", out int z))
            {
                return (400, new { ok = false, error = "missing_coordinates" });
            }

            int durationMs = TryReadInt(doc.RootElement, "duration_ms", out int d) ? d : Fml17BlockActions.DefaultDigDurationMs;
            int? slot = TryReadInt(doc.RootElement, "slot", out int s) ? s : null;
            bool force = doc.RootElement.TryGetProperty("force", out var fEl) && fEl.ValueKind == JsonValueKind.True;

            if (!host.TryStartBreakBlock(x, y, z, durationMs, slot, force, out byte face, out string error))
                return (200, new { ok = false, error });

            return (200, new { ok = true, x, y, z, duration_ms = durationMs, face });
        }
    }

    private (int, object) HandleBlockStop()
    {
        bool cancelled = host.TryCancelBreakBlock(out int x, out int y, out int z);
        return (200, new { ok = true, cancelled, x, y, z });
    }

    private (int, object) HandleChestOpen(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            int x, y, z;
            if (TryReadInt(doc.RootElement, "x", out x) &&
                TryReadInt(doc.RootElement, "y", out y) &&
                TryReadInt(doc.RootElement, "z", out z))
            {
                if (!host.TryInteractBlock(x, y, z, out byte face, out string error))
                    return (200, new { ok = false, error });
                return (200, new { ok = true, x, y, z, face });
            }

            if (host.World == null)
                return (200, new { ok = false, error = "world_disabled" });
            var pos = GetBestPosition();
            if (pos == null)
                return (200, new { ok = false, error = "no_position" });

            int radius = TryReadInt(doc.RootElement, "radius", out int r) ? Math.Clamp(r, 1, 5) : 4;
            double feetY = pos.Location.Y - Fml17Movement.EyeHeight;
            var matches = host.World.FindNearestBlocks(host.Registry, pos.Location.X, feetY, pos.Location.Z, "chest", radius, maxResults: 4);
            if (matches.Length == 0)
                return (200, new { ok = false, error = "no_chest_nearby" });

            var chest = matches[0];
            if (!host.TryInteractBlock(chest.X, chest.Y, chest.Z, out byte nearFace, out string nearErr))
                return (200, new { ok = false, error = nearErr });

            return (200, new { ok = true, x = chest.X, y = chest.Y, z = chest.Z, name = chest.BlockName, face = nearFace });
        }
    }

    private (int, object) HandleChestPut(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "player_slot", out int playerSlot))
                return (400, new { ok = false, error = "missing_player_slot" });
            if (!host.TryShiftClickContainerFromPlayer(playerSlot, out short mapped, out short actionId, out string error))
                return (200, new { ok = false, error });
            return (200, new { ok = true, player_slot = playerSlot, container_slot = mapped, action_id = actionId });
        }
    }

    private (int, object) HandleChestTake(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "container_slot", out int containerSlot) || containerSlot < 0 || containerSlot > 255)
                return (400, new { ok = false, error = "invalid_container_slot" });
            if (!host.TryShiftClickContainerSlot((short)containerSlot, out short actionId, out string error))
                return (200, new { ok = false, error });
            return (200, new { ok = true, container_slot = containerSlot, action_id = actionId });
        }
    }

    private (int, object) HandleChestClose()
    {
        bool closed = host.TryCloseContainer(out byte winId);
        return (200, new { ok = true, closed, window_id = winId });
    }

    private (int, object) HandleContainerClick(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "slot", out int slot) || slot < 0 || slot > 511)
                return (400, new { ok = false, error = "invalid_slot" });
            int button = TryReadInt(doc.RootElement, "button", out int b) ? b : 0;
            int mode = TryReadInt(doc.RootElement, "mode", out int m) ? m : 0;
            if (button is < 0 or > 1 || mode is < 0 or > 1)
                return (400, new { ok = false, error = "invalid_button_or_mode" });

            if (!host.TryClickContainerSlot((short)slot, (byte)button, (byte)mode, out short actionId, out string error))
                return (200, new { ok = false, error });

            return (200, new { ok = true, slot, button, mode, action_id = actionId });
        }
    }

    private (int, object) HandleLeaveBed()
    {
        if (!host.TryLeaveBed(out string error))
            return (200, new { ok = false, error });
        return (200, new { ok = true });
    }

    private (int, object) HandleUseItem(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "slot", out int slot))
                return (400, new { ok = false, error = "invalid_slot" });
            int holdMs = TryReadInt(doc.RootElement, "hold_ms", out int hm) ? hm : 1700;
            if (!host.TryUseHeldItem(slot, holdMs, out string error))
                return (200, new { ok = false, error });
            return (200, new { ok = true, slot, hold_ms = holdMs });
        }
    }

    private (int, object) HandleRespawn()
    {
        bool ok = host.TryRespawn();
        return (200, new { ok });
    }

    private (int, object) HandleAttack(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "entity_id", out int entityId))
                return (400, new { ok = false, error = "missing_entity_id" });
            if (!host.TryAttackEntity(entityId, out string error))
                return (200, new { ok = false, error });
            return (200, new { ok = true, entity_id = entityId });
        }
    }

    private (int, object) HandleBagDrop(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!TryReadInt(doc.RootElement, "slot", out int slot) || slot < 36 || slot > 44)
                return (400, new { ok = false, error = "hotbar_slot_required" });
            bool all = !doc.RootElement.TryGetProperty("all", out var allEl) || allEl.ValueKind != JsonValueKind.False;
            bool sent = host.DropHotbarSlot(slot, all);
            return (200, new { ok = sent, slot, all, error = sent ? null : "drop_failed" });
        }
    }

    private (int, object) HandleChatSend(string body)
    {
        if (!TryParseJsonObject(body, out var doc))
            return (400, new { ok = false, error = "invalid_json" });
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
                return (400, new { ok = false, error = "missing_text" });

            string sanitized = StripMinecraftFormatting(textEl.GetString());
            if (string.IsNullOrWhiteSpace(sanitized))
                return (400, new { ok = false, error = "empty_text" });
            if (sanitized.StartsWith('/'))
                return (403, new { ok = false, error = "slash_commands_blocked" });
            if (sanitized.Length > MaxChatChars)
                return (400, new { ok = false, error = "text_too_long", max_chars = MaxChatChars });

            lock (chatRateLock)
            {
                long nowTicks = Environment.TickCount64;
                if (lastChatSentTicks > 0 && nowTicks - lastChatSentTicks < MinChatIntervalMs)
                    return (429, new { ok = false, error = "rate_limited" });
                lastChatSentTicks = nowTicks;
            }

            host.SendChat(sanitized);
            return (200, new { ok = true, text = sanitized });
        }
    }

    private static bool TryParseJsonObject(string body, out JsonDocument doc)
    {
        doc = null!;
        if (string.IsNullOrWhiteSpace(body))
        {
            doc = JsonDocument.Parse("{}");
            return true;
        }
        try
        {
            doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                doc = null!;
                return false;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadInt(JsonElement obj, string name, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var el))
            return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
            return true;
        return false;
    }

    private static bool TryParseIntParam(Dictionary<string, string> query, string name, out int value)
    {
        value = 0;
        return query.TryGetValue(name, out var raw) &&
               int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static int ParseIntQuery(Dictionary<string, string> query, string name, int defaultVal, int min, int max) =>
        TryParseIntParam(query, name, out int v) ? Math.Clamp(v, min, max) : defaultVal;

    private static long ParseLongQuery(Dictionary<string, string> query, string name, long defaultVal, long min, long max) =>
        query.TryGetValue(name, out var raw) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v)
            ? Math.Clamp(v, min, max)
            : defaultVal;

    private static double ParseDoubleQuery(Dictionary<string, string> query, string name, double defaultVal, double min, double max) =>
        query.TryGetValue(name, out var raw) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && !double.IsNaN(v) && !double.IsInfinity(v)
            ? Math.Clamp(v, min, max)
            : defaultVal;

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        try { cts.Cancel(); } catch { }
        try { listener.Stop(); } catch { }
        try { acceptLoopTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        cts.Dispose();

        if (tokenFilePath != null)
        {
            try
            {
                if (File.Exists(tokenFilePath))
                    File.Delete(tokenFilePath);
            }
            catch
            {
                // Ignore cleanup error on shutdown.
            }
        }
    }
}
