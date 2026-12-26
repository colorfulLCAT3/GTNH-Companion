using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Tests;

public sealed class Fml17QuestsTests
{
    private static byte[] BuildRawNbtCompound(Action<Stream> writeEntries)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(10); // TAG_Compound
        ms.WriteByte(0);
        ms.WriteByte(0);
        writeEntries(ms);
        ms.WriteByte(0); // TAG_End
        return ms.ToArray();
    }

    private static void WriteUtf(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)bytes.Length);
        s.Write(len);
        s.Write(bytes);
    }

    private static void WriteTagString(Stream s, string name, string value)
    {
        s.WriteByte(8);
        WriteUtf(s, name);
        WriteUtf(s, value);
    }

    private static void WriteTagByte(Stream s, string name, byte value)
    {
        s.WriteByte(1);
        WriteUtf(s, name);
        s.WriteByte(value);
    }

    private static void WriteTagInt(Stream s, string name, int value)
    {
        s.WriteByte(3);
        WriteUtf(s, name);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteTagLong(Stream s, string name, long value)
    {
        s.WriteByte(4);
        WriteUtf(s, name);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteTagCompound(Stream s, string name, Action<Stream> writeEntries)
    {
        s.WriteByte(10);
        WriteUtf(s, name);
        writeEntries(s);
        s.WriteByte(0);
    }

    private static void WriteTagCompoundList(Stream s, string name, params Action<Stream>[] items)
    {
        s.WriteByte(9);
        WriteUtf(s, name);
        s.WriteByte(10); // TAG_Compound child type
        Span<byte> countBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(countBuf, items.Length);
        s.Write(countBuf);
        foreach (var item in items)
        {
            item(s);
            s.WriteByte(0);
        }
    }

    private static byte[] GzipBytes(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static List<byte[]> WrapBqFragments(byte[] innerNbtRaw, int chunkSize = 20480)
    {
        byte[] innerGzip = GzipBytes(innerNbtRaw);
        var result = new List<byte[]>();
        int offset = 0;
        while (offset < innerGzip.Length)
        {
            int len = Math.Min(chunkSize, innerGzip.Length - offset);
            byte[] slice = new byte[len];
            Buffer.BlockCopy(innerGzip, offset, slice, 0, len);
            bool end = offset + len >= innerGzip.Length;

            byte[] fragRaw = BuildRawNbtCompound(s =>
            {
                WriteTagInt(s, "size", innerGzip.Length);
                WriteTagInt(s, "index", offset);
                WriteTagByte(s, "end", end ? (byte)1 : (byte)0);
                s.WriteByte(7); // TAG_Byte_Array
                WriteUtf(s, "data");
                Span<byte> lbuf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(lbuf, slice.Length);
                s.Write(lbuf);
                s.Write(slice);
            });
            byte[] fragGzip = GzipBytes(fragRaw);
            byte[] wire = new byte[1 + 2 + fragGzip.Length];
            wire[0] = Fml17Quests.PacketDiscriminator;
            BinaryPrimitives.WriteInt16BigEndian(wire.AsSpan(1, 2), (short)fragGzip.Length);
            Buffer.BlockCopy(fragGzip, 0, wire, 3, fragGzip.Length);
            result.Add(wire);
            offset += len;
        }
        return result;
    }

    [Fact]
    public void MainSyncEchoesDefinitionHashInSingleFragmentReply()
    {
        var quests = new Fml17Quests();
        byte[] mainSync = BuildRawNbtCompound(s =>
        {
            WriteTagString(s, "ID", "betterquesting:main_sync");
            WriteTagByte(s, "reset", 1);
            WriteTagByte(s, "respond", 1);
            WriteTagString(s, "definitionHash", "deadbeef123456");
        });

        var fragments = WrapBqFragments(mainSync);
        Assert.Single(fragments);
        Assert.True(quests.HandlePluginMessage(fragments[0], out var replies));
        Assert.Single(replies);

        // Decode outbound reply via another Fml17Quests instance to verify wire compatibility.
        Assert.Equal(Fml17Quests.PacketDiscriminator, replies[0][0]);
        short outerLen = BinaryPrimitives.ReadInt16BigEndian(replies[0].AsSpan(1, 2));
        var frag = Fml17Quests.ReadGzipNbt(replies[0].AsSpan(3, outerLen));
        Assert.Equal((sbyte)1, frag["end"]);
        var inner = Fml17Quests.ReadGzipNbt((byte[])frag["data"]);
        Assert.Equal("betterquesting:main_sync", inner["ID"]);
        Assert.Equal("deadbeef123456", inner["definitionHash"]);
    }

    [Fact]
    public void ReassemblesMultiFragmentQuestProgressPartyAndInvites()
    {
        var quests = new Fml17Quests();
        Guid botGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        quests.SetSelfIdentity("MyCompanion", botGuid);

        // 1. Multi-fragment quest_sync with 1 completed+claimed quest and 1 in-progress quest.
        byte[] questSync = BuildRawNbtCompound(s =>
        {
            WriteTagString(s, "ID", "betterquesting:quest_sync");
            WriteTagByte(s, "merge", 1);
            WriteTagByte(s, "resetCompletion", 0);
            WriteTagCompoundList(s, "data",
                q0 =>
                {
                    WriteTagLong(q0, "questIDHigh", 0);
                    WriteTagLong(q0, "questIDLow", 1);
                    WriteTagCompound(q0, "progress", p =>
                    {
                        WriteTagCompoundList(p, "completed", c =>
                        {
                            WriteTagString(c, "uuid", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
                            WriteTagByte(c, "claimed", 1);
                            WriteTagLong(c, "timestamp", 1735000000000L);
                        });
                    });
                },
                q1 =>
                {
                    WriteTagLong(q1, "questIDHigh", 0);
                    WriteTagLong(q1, "questIDLow", 2);
                    WriteTagCompound(q1, "progress", p =>
                    {
                        WriteTagCompoundList(p, "tasks", t =>
                        {
                            t.WriteByte(9); // TAG_List of TAG_String
                            WriteUtf(t, "completeUsers");
                            t.WriteByte(8);
                            Span<byte> cBuf = stackalloc byte[4];
                            BinaryPrimitives.WriteInt32BigEndian(cBuf, 1);
                            t.Write(cBuf);
                            WriteUtf(t, "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
                        });
                    });
                });
        });

        // Force tiny 32-byte chunks to verify multi-fragment reassembly.
        var frags = WrapBqFragments(questSync, chunkSize: 32);
        Assert.True(frags.Count > 2);
        foreach (byte[] f in frags)
            Assert.True(quests.HandlePluginMessage(f, out _));

        // 2. Party sync + Name sync + Invite sync.
        byte[] nameSync = BuildRawNbtCompound(s =>
        {
            WriteTagString(s, "ID", "betterquesting:name_sync");
            WriteTagCompoundList(s, "data",
                n =>
                {
                    WriteTagString(n, "uuid", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
                    WriteTagString(n, "name", "SampleOwner");
                });
        });
        foreach (byte[] f in WrapBqFragments(nameSync))
            Assert.True(quests.HandlePluginMessage(f, out _));

        byte[] partySync = BuildRawNbtCompound(s =>
        {
            WriteTagString(s, "ID", "betterquesting:party_sync");
            WriteTagByte(s, "merge", 0);
            WriteTagCompoundList(s, "data",
                p =>
                {
                    WriteTagInt(p, "partyID", 7);
                    WriteTagCompound(p, "config", cfg =>
                    {
                        WriteTagCompound(cfg, "properties", props =>
                        {
                            WriteTagCompound(props, "betterquesting", bq => WriteTagString(bq, "name", "星门小队"));
                        });
                        WriteTagCompoundList(cfg, "members",
                            m1 =>
                            {
                                WriteTagString(m1, "uuid", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
                                WriteTagString(m1, "status", "OWNER");
                            },
                            m2 =>
                            {
                                WriteTagString(m2, "uuid", botGuid.ToString("D"));
                                WriteTagString(m2, "status", "MEMBER");
                            });
                    });
                });
        });
        foreach (byte[] f in WrapBqFragments(partySync))
            Assert.True(quests.HandlePluginMessage(f, out _));

        byte[] inviteSync = BuildRawNbtCompound(s =>
        {
            WriteTagString(s, "ID", "betterquesting:invite_sync");
            WriteTagInt(s, "action", 0);
            WriteTagCompoundList(s, "data",
                u =>
                {
                    WriteTagString(u, "uuid", botGuid.ToString("D"));
                    WriteTagCompoundList(u, "invites", inv =>
                    {
                        WriteTagInt(inv, "partyID", 7);
                        WriteTagLong(inv, "expiry", 1735999999000L);
                    });
                });
        });
        foreach (byte[] f in WrapBqFragments(inviteSync))
            Assert.True(quests.HandlePluginMessage(f, out _));

        var snap = quests.Snapshot();
        Assert.True(snap.Synced);
        Assert.Equal(0, snap.InvalidPacketCount);
        Assert.Equal(1, snap.CompletedCount);
        Assert.Equal(1, snap.ClaimedCount);
        Assert.Equal(1, snap.InProgressCount);
        Assert.True(snap.ProgressByQuestId["00000000-0000-0000-0000-000000000001"].Completed);
        Assert.False(snap.ProgressByQuestId["00000000-0000-0000-0000-000000000002"].Completed);
        Assert.NotNull(snap.CurrentParty);
        Assert.Equal(7, snap.CurrentParty!.PartyId);
        Assert.Equal("星门小队", snap.CurrentParty.Name);
        Assert.Contains(snap.CurrentParty.Members, m => m.Name == "SampleOwner" && m.Status == "OWNER");
        Assert.Single(snap.PendingInvites);
        Assert.Equal("星门小队", snap.PendingInvites[0].PartyName);

        // Verify accept-invite packet encodes action=4, partyID=7.
        byte[] acceptWire = Fml17Quests.BuildAcceptPartyInvitePacket(7);
        short len = BinaryPrimitives.ReadInt16BigEndian(acceptWire.AsSpan(1, 2));
        var outerTag = Fml17Quests.ReadGzipNbt(acceptWire.AsSpan(3, len));
        var innerTag = Fml17Quests.ReadGzipNbt((byte[])outerTag["data"]);
        Assert.Equal("betterquesting:party_action", innerTag["ID"]);
        Assert.Equal(4, innerTag["action"]);
        Assert.Equal(7, innerTag["partyID"]);
    }
}
