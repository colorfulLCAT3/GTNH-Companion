using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal sealed record Fml17QuestProgressEntry(
    string QuestId,
    bool Completed,
    bool Claimed,
    long CompletedTimestampMs,
    ImmutableArray<string> CompletedByUuids,
    int CompletedTaskCount);

internal sealed record Fml17QuestPartyMember(
    string Uuid,
    string? Name,
    string Status);

internal sealed record Fml17QuestParty(
    int PartyId,
    string Name,
    ImmutableArray<Fml17QuestPartyMember> Members);

internal sealed record Fml17QuestInvite(
    int PartyId,
    string? PartyName,
    long ExpiryMs);

internal sealed record Fml17QuestsSnapshot(
    bool Synced,
    string? DefinitionHash,
    int Revision,
    int PacketsReceived,
    int InvalidPacketCount,
    int CompletedCount,
    int ClaimedCount,
    int InProgressCount,
    Fml17QuestParty? CurrentParty,
    ImmutableArray<Fml17QuestInvite> PendingInvites,
    ImmutableDictionary<string, Fml17QuestProgressEntry> ProgressByQuestId);

/// <summary>
/// BetterQuesting 3.8.96 (GTNH 2.9.3) live progress, party, and invite synchronizer over BQ_NET_CHAN (S3F/C17).
/// Echoes definitionHash on betterquesting:main_sync so the server skips static quest DB transfers and pushes progress only.
/// </summary>
internal sealed class Fml17Quests
{
    internal const string ChannelName = "BQ_NET_CHAN";
    internal const byte PacketDiscriminator = 0;
    internal const int MaxAssembledCompressedBytes = 32 * 1024 * 1024;
    internal const int MaxUncompressedNbtBytes = 64 * 1024 * 1024;
    internal const int MaxNbtTags = 2_000_000;

    private readonly object sync = new();
    private byte[]? assemblyBuffer;
    private int assemblyExpectedSize;

    private bool synced;
    private string? definitionHash;
    private int revision;
    private int packetsReceived;
    private int invalidPackets;

    private readonly Dictionary<string, Fml17QuestProgressEntry> progressByQuest = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Fml17QuestParty> parties = new();
    private readonly Dictionary<int, long> inviteExpiries = new();
    private readonly Dictionary<string, string> uuidToName = new(StringComparer.OrdinalIgnoreCase);
    private string? selfUuid;
    private string? selfUsername;

    internal void SetSelfIdentity(string? username, Guid uuid)
    {
        lock (sync)
        {
            selfUsername = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
            selfUuid = uuid == Guid.Empty ? null : uuid.ToString("D").ToLowerInvariant();
            if (selfUuid != null && selfUsername != null)
                uuidToName[selfUuid] = selfUsername;
        }
    }

    internal void Reset()
    {
        lock (sync)
        {
            assemblyBuffer = null;
            assemblyExpectedSize = 0;
            synced = false;
            definitionHash = null;
            revision = 0;
            progressByQuest.Clear();
            parties.Clear();
            inviteExpiries.Clear();
        }
    }

    internal Fml17QuestsSnapshot Snapshot()
    {
        lock (sync)
        {
            int completed = 0;
            int claimed = 0;
            int inProgress = 0;
            foreach (var p in progressByQuest.Values)
            {
                if (p.Completed)
                {
                    completed++;
                    if (p.Claimed)
                        claimed++;
                }
                else if (p.CompletedTaskCount > 0)
                {
                    inProgress++;
                }
            }

            Fml17QuestParty? currentParty = FindCurrentPartyLocked();
            var invites = inviteExpiries
                .OrderBy(kv => kv.Key)
                .Select(kv => new Fml17QuestInvite(
                    kv.Key,
                    parties.TryGetValue(kv.Key, out var party) ? party.Name : null,
                    kv.Value))
                .ToImmutableArray();

            return new Fml17QuestsSnapshot(
                synced,
                definitionHash,
                revision,
                Volatile.Read(ref packetsReceived),
                Volatile.Read(ref invalidPackets),
                completed,
                claimed,
                inProgress,
                currentParty,
                invites,
                progressByQuest.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));
        }
    }

    private Fml17QuestParty? FindCurrentPartyLocked()
    {
        if (parties.Count == 0)
            return null;

        foreach (var party in parties.Values)
        {
            foreach (var member in party.Members)
            {
                if (selfUuid != null && member.Uuid.Equals(selfUuid, StringComparison.OrdinalIgnoreCase))
                    return EnrichPartyNamesLocked(party);
                if (selfUsername != null &&
                    uuidToName.TryGetValue(member.Uuid, out var name) &&
                    name.Equals(selfUsername, StringComparison.OrdinalIgnoreCase))
                {
                    return EnrichPartyNamesLocked(party);
                }
            }
        }
        return null;
    }

    private Fml17QuestParty EnrichPartyNamesLocked(Fml17QuestParty party)
    {
        var enriched = party.Members
            .Select(m => m with { Name = uuidToName.TryGetValue(m.Uuid, out var n) ? n : m.Name })
            .ToImmutableArray();
        return party with { Members = enriched };
    }

    /// <summary>
    /// Handle one inbound S3F payload on channel BQ_NET_CHAN.
    /// Outputs any C17 reply payloads to send back on BQ_NET_CHAN (such as main_sync echo).
    /// </summary>
    internal bool HandlePluginMessage(ReadOnlySpan<byte> payload, out List<byte[]> replies)
    {
        replies = new List<byte[]>();
        try
        {
            if (payload.Length < 3 || payload[0] != PacketDiscriminator)
            {
                Interlocked.Increment(ref invalidPackets);
                return false;
            }

            Dictionary<string, object>? fragmentTag = ReadPacketBufferNbt(payload[1..]);
            if (fragmentTag == null)
            {
                Interlocked.Increment(ref invalidPackets);
                return false;
            }

            byte[]? assembledCompressed = AssembleFragment(fragmentTag);
            if (assembledCompressed == null)
                return true; // Waiting for more fragments.

            Dictionary<string, object> innerPacket = ReadGzipNbt(assembledCompressed);
            Interlocked.Increment(ref packetsReceived);

            if (!innerPacket.TryGetValue("ID", out object? idObj) || idObj is not string packetId || string.IsNullOrEmpty(packetId))
                return true;

            HandleAssembledPacket(packetId, innerPacket, replies);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            lock (sync)
            {
                assemblyBuffer = null;
                assemblyExpectedSize = 0;
            }
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    private byte[]? AssembleFragment(Dictionary<string, object> fragmentTag)
    {
        int size = GetInt(fragmentTag, "size", -1);
        int index = GetInt(fragmentTag, "index", -1);
        bool end = GetBool(fragmentTag, "end");
        if (!fragmentTag.TryGetValue("data", out object? dataObj) || dataObj is not byte[] chunk)
            throw new InvalidDataException("Missing fragment data.");
        if (size <= 0 || size > MaxAssembledCompressedBytes || index < 0 || index + chunk.Length > size)
            throw new InvalidDataException("Invalid BQ fragment bounds.");

        lock (sync)
        {
            if (assemblyBuffer == null)
            {
                assemblyBuffer = new byte[size];
                assemblyExpectedSize = size;
            }
            else if (assemblyExpectedSize != size)
            {
                assemblyBuffer = null;
                assemblyExpectedSize = 0;
                throw new InvalidDataException("BQ fragment size mismatch.");
            }

            Buffer.BlockCopy(chunk, 0, assemblyBuffer, index, chunk.Length);
            if (!end)
                return null;

            byte[] finished = assemblyBuffer;
            assemblyBuffer = null;
            assemblyExpectedSize = 0;
            return finished;
        }
    }

    private void HandleAssembledPacket(string packetId, Dictionary<string, object> payload, List<byte[]> replies)
    {
        switch (packetId)
        {
            case "betterquesting:main_sync":
            {
                bool reset = GetBool(payload, "reset");
                bool respond = GetBool(payload, "respond");
                string? hash = GetString(payload, "definitionHash");
                lock (sync)
                {
                    if (reset)
                    {
                        progressByQuest.Clear();
                        parties.Clear();
                        inviteExpiries.Clear();
                        synced = false;
                    }
                    if (!string.IsNullOrEmpty(hash))
                        definitionHash = hash;
                    revision++;
                }

                if (respond)
                {
                    replies.Add(BuildMainSyncReply(hash));
                }
                break;
            }
            case "betterquesting:quest_sync":
                ApplyQuestSync(payload);
                break;
            case "betterquesting:party_sync":
                ApplyPartySync(payload);
                break;
            case "betterquesting:invite_sync":
                ApplyInviteSync(payload);
                break;
            case "betterquesting:name_sync":
                ApplyNameSync(payload);
                break;
            case "betterquesting:party_action":
                ApplyPartyActionNotification(payload);
                break;
        }
    }

    private void ApplyQuestSync(Dictionary<string, object> payload)
    {
        bool merge = GetBool(payload, "merge");
        bool resetCompletion = GetBool(payload, "resetCompletion");
        object[]? dataList = GetList(payload, "data");

        lock (sync)
        {
            if (!merge && !resetCompletion && dataList != null && dataList.Length > 0)
            {
                // Full non-merge config+progress sync resets previous progress.
                bool hasAnyProgress = dataList.Any(x => x is Dictionary<string, object> d && d.ContainsKey("progress"));
                if (hasAnyProgress)
                    progressByQuest.Clear();
            }

            if (dataList != null)
            {
                foreach (object item in dataList)
                {
                    if (item is not Dictionary<string, object> entry)
                        continue;
                    if (!TryReadQuestUuid(entry, out string questUuid))
                        continue;
                    if (!entry.TryGetValue("progress", out object? progObj) || progObj is not Dictionary<string, object> progTag)
                        continue;

                    ParseQuestProgressLocked(questUuid, progTag, merge && !resetCompletion);
                }
            }

            synced = true;
            revision++;
        }
    }

    private void ParseQuestProgressLocked(string questUuid, Dictionary<string, object> progTag, bool mergeExisting)
    {
        var completedBy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool claimed = false;
        long latestTs = 0;

        if (mergeExisting && progressByQuest.TryGetValue(questUuid, out var existing))
        {
            foreach (string u in existing.CompletedByUuids)
                completedBy.Add(u);
            claimed = existing.Claimed;
            latestTs = existing.CompletedTimestampMs;
        }

        object[]? completedList = GetList(progTag, "completed");
        if (completedList != null)
        {
            foreach (object cItem in completedList)
            {
                if (cItem is not Dictionary<string, object> cTag)
                    continue;
                string? uid = GetString(cTag, "uuid");
                if (!string.IsNullOrEmpty(uid))
                    completedBy.Add(uid.ToLowerInvariant());
                if (GetBool(cTag, "claimed"))
                    claimed = true;
                long ts = GetLong(cTag, "timestamp", 0);
                if (ts > latestTs)
                    latestTs = ts;
            }
        }

        int completedTaskCount = 0;
        object[]? taskList = GetList(progTag, "tasks");
        if (taskList != null)
        {
            foreach (object tItem in taskList)
            {
                if (tItem is not Dictionary<string, object> tTag)
                    continue;
                object[]? completeUsers = GetList(tTag, "completeUsers");
                if (completeUsers != null && completeUsers.Length > 0)
                {
                    completedTaskCount++;
                    continue;
                }
                object[]? userProgress = GetList(tTag, "userProgress");
                if (userProgress != null && userProgress.Length > 0)
                    completedTaskCount++;
            }
        }

        bool isCompleted = completedBy.Count > 0;
        if (!isCompleted && completedTaskCount == 0 && !mergeExisting)
        {
            progressByQuest.Remove(questUuid);
            return;
        }

        progressByQuest[questUuid] = new Fml17QuestProgressEntry(
            questUuid,
            isCompleted,
            claimed,
            latestTs,
            completedBy.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
            completedTaskCount);
    }

    private void ApplyPartySync(Dictionary<string, object> payload)
    {
        bool merge = GetBool(payload, "merge");
        object[]? list = GetList(payload, "data");
        lock (sync)
        {
            if (!merge)
                parties.Clear();

            if (list != null)
            {
                foreach (object item in list)
                {
                    if (item is not Dictionary<string, object> entry)
                        continue;
                    int partyId = GetInt(entry, "partyID", -1);
                    if (partyId < 0)
                        continue;
                    var config = entry.TryGetValue("config", out object? cfgObj) ? cfgObj as Dictionary<string, object> : null;
                    string name = ExtractPartyName(config) ?? $"Party #{partyId}";
                    var members = new List<Fml17QuestPartyMember>();
                    if (config != null && GetList(config, "members") is { } memberList)
                    {
                        foreach (object mObj in memberList)
                        {
                            if (mObj is not Dictionary<string, object> mTag)
                                continue;
                            string? uid = GetString(mTag, "uuid")?.ToLowerInvariant();
                            string status = GetString(mTag, "status") ?? "MEMBER";
                            if (string.IsNullOrEmpty(uid))
                                continue;
                            uuidToName.TryGetValue(uid, out string? mName);
                            members.Add(new Fml17QuestPartyMember(uid, mName, status));
                        }
                    }

                    parties[partyId] = new Fml17QuestParty(partyId, Fml17ItemCatalog.SanitizeDisplayText(name), members.ToImmutableArray());
                }
            }
            revision++;
        }
    }

    private static string? ExtractPartyName(Dictionary<string, object>? config)
    {
        if (config == null)
            return null;
        if (config.TryGetValue("properties", out object? propsObj) && propsObj is Dictionary<string, object> props)
        {
            if (props.TryGetValue("betterquesting", out object? bqObj) && bqObj is Dictionary<string, object> bq)
                return GetString(bq, "name");
        }
        return GetString(config, "name");
    }

    private void ApplyInviteSync(Dictionary<string, object> payload)
    {
        int action = GetInt(payload, "action", -1);
        lock (sync)
        {
            if (action == 0)
            {
                inviteExpiries.Clear();
                if (GetList(payload, "data") is { } dataList)
                {
                    foreach (object userObj in dataList)
                    {
                        if (userObj is not Dictionary<string, object> userTag)
                            continue;
                        if (GetList(userTag, "invites") is not { } invList)
                            continue;
                        foreach (object invObj in invList)
                        {
                            if (invObj is not Dictionary<string, object> invTag)
                                continue;
                            int partyId = GetInt(invTag, "partyID", -1);
                            long expiry = GetLong(invTag, "expiry", 0);
                            if (partyId >= 0)
                                inviteExpiries[partyId] = expiry;
                        }
                    }
                }
                revision++;
            }
            else if (action == 1)
            {
                if (payload.TryGetValue("IDs", out object? idsObj) && idsObj is int[] ids)
                {
                    foreach (int id in ids)
                        inviteExpiries.Remove(id);
                    revision++;
                }
            }
        }
    }

    private void ApplyPartyActionNotification(Dictionary<string, object> payload)
    {
        int action = GetInt(payload, "action", -1);
        int partyId = GetInt(payload, "partyID", -1);
        if (action == 1 && partyId >= 0)
        {
            lock (sync)
            {
                parties.Remove(partyId);
                inviteExpiries.Remove(partyId);
                revision++;
            }
        }
    }

    private void ApplyNameSync(Dictionary<string, object> payload)
    {
        object[]? list = GetList(payload, "data");
        if (list == null)
            return;
        lock (sync)
        {
            foreach (object item in list)
            {
                if (item is not Dictionary<string, object> entry)
                    continue;
                string? uid = GetString(entry, "uuid")?.ToLowerInvariant();
                string? name = GetString(entry, "name");
                if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(name))
                    uuidToName[uid] = Fml17ItemCatalog.SanitizeDisplayText(name);
            }
            revision++;
        }
    }

    internal static byte[] BuildMainSyncReply(string? definitionHash)
    {
        var inner = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["ID"] = "betterquesting:main_sync"
        };
        if (!string.IsNullOrEmpty(definitionHash))
            inner["definitionHash"] = definitionHash;
        return EncodeSingleFragmentPacket(inner);
    }

    internal static byte[] BuildAcceptPartyInvitePacket(int partyId)
    {
        var inner = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["ID"] = "betterquesting:party_action",
            ["action"] = 4,
            ["partyID"] = partyId
        };
        return EncodeSingleFragmentPacket(inner);
    }

    internal static byte[] BuildRequestProgressSyncPacket()
    {
        var inner = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["ID"] = "betterquesting:quest_sync",
            ["getConfig"] = (sbyte)0,
            ["getProgress"] = (sbyte)1
        };
        return EncodeSingleFragmentPacket(inner);
    }

    internal static byte[] EncodeSingleFragmentPacket(Dictionary<string, object> innerCompound)
    {
        byte[] innerGzip = WriteGzipNbt(innerCompound);
        var fragment = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["size"] = innerGzip.Length,
            ["index"] = 0,
            ["end"] = (sbyte)1,
            ["data"] = innerGzip
        };
        byte[] outerGzip = WriteGzipNbt(fragment);
        if (outerGzip.Length > short.MaxValue)
            throw new InvalidOperationException("Outbound BQ fragment exceeds 1.7.10 PacketBuffer short limit.");

        byte[] result = new byte[1 + 2 + outerGzip.Length];
        result[0] = PacketDiscriminator;
        BinaryPrimitives.WriteInt16BigEndian(result.AsSpan(1, 2), (short)outerGzip.Length);
        Buffer.BlockCopy(outerGzip, 0, result, 3, outerGzip.Length);
        return result;
    }

    internal static string FormatUuidPair(long high, long low)
    {
        Span<byte> raw = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(raw[..8], high);
        BinaryPrimitives.WriteInt64BigEndian(raw[8..], low);
        return $"{Convert.ToHexString(raw[0..4]).ToLowerInvariant()}-" +
               $"{Convert.ToHexString(raw[4..6]).ToLowerInvariant()}-" +
               $"{Convert.ToHexString(raw[6..8]).ToLowerInvariant()}-" +
               $"{Convert.ToHexString(raw[8..10]).ToLowerInvariant()}-" +
               $"{Convert.ToHexString(raw[10..16]).ToLowerInvariant()}";
    }

    private static bool TryReadQuestUuid(Dictionary<string, object> tag, out string uuid)
    {
        uuid = string.Empty;
        if (tag.TryGetValue("questIDHigh", out object? hiObj) && tag.TryGetValue("questIDLow", out object? loObj))
        {
            long hi = ToInt64(hiObj);
            long lo = ToInt64(loObj);
            uuid = FormatUuidPair(hi, lo);
            return true;
        }
        return false;
    }

    private static Dictionary<string, object>? ReadPacketBufferNbt(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2)
            throw new InvalidDataException("Truncated PacketBuffer NBT length.");
        int len = BinaryPrimitives.ReadInt16BigEndian(data[..2]);
        int offset = 2;
        if (len == -1)
            return null;
        if (len == short.MaxValue)
        {
            if (data.Length < 6)
                throw new InvalidDataException("Truncated Hodgepodge extended NBT length.");
            len = BinaryPrimitives.ReadInt32BigEndian(data.Slice(2, 4));
            offset = 6;
        }
        if (len <= 0 || offset + len > data.Length)
            throw new InvalidDataException("Invalid PacketBuffer NBT length.");
        return ReadGzipNbt(data.Slice(offset, len));
    }

    internal static Dictionary<string, object> ReadGzipNbt(ReadOnlySpan<byte> compressed)
    {
        if (compressed.Length < 10)
            throw new InvalidDataException("Truncated GZIP stream.");

        using var input = new MemoryStream(compressed.ToArray(), writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] chunk = new byte[16384];
        int total = 0;
        int read;
        while ((read = gzip.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > MaxUncompressedNbtBytes)
                throw new InvalidDataException("Decompressed BQ NBT exceeds safety limit.");
            output.Write(chunk, 0, read);
        }

        var reader = new NbtReader(output.GetBuffer().AsSpan(0, (int)output.Length), MaxNbtTags);
        if (reader.ReadByte() != 10)
            throw new InvalidDataException("BQ NBT root is not TAG_Compound.");
        _ = reader.ReadUtf(); // root name
        return reader.ReadCompound(0);
    }

    internal static byte[] WriteGzipNbt(Dictionary<string, object> compound)
    {
        using var raw = new MemoryStream();
        raw.WriteByte(10); // TAG_Compound
        WriteUtf(raw, string.Empty);
        WriteCompoundBody(raw, compound);

        using var gzOut = new MemoryStream();
        using (var gzip = new GZipStream(gzOut, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(raw.GetBuffer(), 0, (int)raw.Length);
        }
        return gzOut.ToArray();
    }

    private static void WriteCompoundBody(Stream s, Dictionary<string, object> compound)
    {
        foreach (var (key, value) in compound)
        {
            switch (value)
            {
                case sbyte b:
                    s.WriteByte(1);
                    WriteUtf(s, key);
                    s.WriteByte((byte)b);
                    break;
                case bool flag:
                    s.WriteByte(1);
                    WriteUtf(s, key);
                    s.WriteByte(flag ? (byte)1 : (byte)0);
                    break;
                case short sh:
                    s.WriteByte(2);
                    WriteUtf(s, key);
                    WriteInt16Be(s, sh);
                    break;
                case int i:
                    s.WriteByte(3);
                    WriteUtf(s, key);
                    WriteInt32Be(s, i);
                    break;
                case long l:
                    s.WriteByte(4);
                    WriteUtf(s, key);
                    WriteInt64Be(s, l);
                    break;
                case byte[] bytes:
                    s.WriteByte(7);
                    WriteUtf(s, key);
                    WriteInt32Be(s, bytes.Length);
                    s.Write(bytes, 0, bytes.Length);
                    break;
                case string str:
                    s.WriteByte(8);
                    WriteUtf(s, key);
                    WriteUtf(s, str);
                    break;
                case Dictionary<string, object> sub:
                    s.WriteByte(10);
                    WriteUtf(s, key);
                    WriteCompoundBody(s, sub);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported outbound NBT type: {value?.GetType().Name}");
            }
        }
        s.WriteByte(0); // TAG_End
    }

    private static void WriteUtf(Stream s, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > ushort.MaxValue)
            throw new InvalidDataException("NBT string exceeds 65535 bytes.");
        WriteInt16Be(s, (short)bytes.Length);
        s.Write(bytes, 0, bytes.Length);
    }

    private static void WriteInt16Be(Stream s, short value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt32Be(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt64Be(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        s.Write(buf);
    }

    private ref struct NbtReader(ReadOnlySpan<byte> span, int maxTags)
    {
        private ReadOnlySpan<byte> remaining = span;
        private int tagsLeft = maxTags;

        private ReadOnlySpan<byte> Take(int length)
        {
            if ((uint)length > (uint)remaining.Length)
                throw new InvalidDataException("Unexpected end of NBT stream.");
            var slice = remaining[..length];
            remaining = remaining[length..];
            return slice;
        }

        internal byte ReadByte() => Take(1)[0];
        private short ReadShort() => BinaryPrimitives.ReadInt16BigEndian(Take(2));
        private int ReadInt() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        private long ReadLong() => BinaryPrimitives.ReadInt64BigEndian(Take(8));

        internal string ReadUtf()
        {
            ushort len = BinaryPrimitives.ReadUInt16BigEndian(Take(2));
            return Encoding.UTF8.GetString(Take(len));
        }

        internal Dictionary<string, object> ReadCompound(int depth)
        {
            if (depth > 64)
                throw new InvalidDataException("NBT nesting too deep.");
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            for (byte type = ReadByte(); type != 0; type = ReadByte())
            {
                string key = ReadUtf();
                dict[key] = ReadTag(type, depth + 1);
            }
            return dict;
        }

        private object ReadTag(byte type, int depth)
        {
            if (--tagsLeft < 0)
                throw new InvalidDataException("NBT tag limit exceeded.");
            switch (type)
            {
                case 1: return (sbyte)ReadByte();
                case 2: return ReadShort();
                case 3: return ReadInt();
                case 4: return ReadLong();
                case 5: return BinaryPrimitives.ReadSingleBigEndian(Take(4));
                case 6: return BinaryPrimitives.ReadDoubleBigEndian(Take(8));
                case 7:
                    int bLen = ReadInt();
                    if (bLen < 0)
                        throw new InvalidDataException();
                    return Take(bLen).ToArray();
                case 8: return ReadUtf();
                case 9:
                    byte child = ReadByte();
                    int count = ReadInt();
                    if (count < 0 || (uint)count > (uint)tagsLeft || child > 12 || (child == 0 && count != 0))
                        throw new InvalidDataException();
                    var list = new object[count];
                    for (int i = 0; i < count; i++)
                        list[i] = ReadTag(child, depth + 1);
                    return list;
                case 10: return ReadCompound(depth);
                case 11:
                    int iLen = ReadInt();
                    if (iLen < 0)
                        throw new InvalidDataException();
                    var ints = new int[iLen];
                    for (int i = 0; i < iLen; i++)
                        ints[i] = ReadInt();
                    return ints;
                case 12:
                    int lLen = ReadInt();
                    if (lLen < 0)
                        throw new InvalidDataException();
                    var longs = new long[lLen];
                    for (int i = 0; i < lLen; i++)
                        longs[i] = ReadLong();
                    return longs;
                default:
                    throw new InvalidDataException($"Unknown NBT tag type {type}.");
            }
        }
    }

    private static int GetInt(Dictionary<string, object> tag, string key, int fallback)
    {
        if (!tag.TryGetValue(key, out object? v))
            return fallback;
        return v switch
        {
            int i => i,
            short s => s,
            sbyte b => b,
            long l => (int)l,
            _ => fallback
        };
    }

    private static long GetLong(Dictionary<string, object> tag, string key, long fallback)
    {
        if (!tag.TryGetValue(key, out object? v))
            return fallback;
        return ToInt64(v);
    }

    private static long ToInt64(object? v) => v switch
    {
        long l => l,
        int i => i,
        short s => s,
        sbyte b => b,
        _ => 0
    };

    private static bool GetBool(Dictionary<string, object> tag, string key)
    {
        if (!tag.TryGetValue(key, out object? v))
            return false;
        return v switch
        {
            sbyte b => b != 0,
            bool f => f,
            int i => i != 0,
            _ => false
        };
    }

    private static string? GetString(Dictionary<string, object> tag, string key) =>
        tag.TryGetValue(key, out object? v) ? v as string : null;

    private static object[]? GetList(Dictionary<string, object> tag, string key) =>
        tag.TryGetValue(key, out object? v) ? v as object[] : null;
}
