using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace MinecraftClient.Protocol.Handlers.Forge;

/// <summary>VisualProspecting 1.5.42. Passive per-connection index, never requests or uploads data.</summary>
internal sealed class Fml17Veins
{
    internal const string Channel = "visualprospecting";
    private const int Capacity = 65536;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly object sync = new();
    private readonly Dictionary<Key, Vein> index = new();
    private List<Vein>? sharing;
    private string? worldId;
    private int received, invalid, catchups, live, revision, dropped;
    private int? lastUnknown;
    internal int Count { get { lock (sync) return index.Count; } }

    internal readonly record struct Key(int Dimension, int ChunkX, int ChunkZ);
    internal sealed record Vein(Key Key, bool Depleted, byte Source, string Name, string Origin)
    {
        internal int X => Key.ChunkX * 16 + 8;
        internal int Z => Key.ChunkZ * 16 + 8;
        internal int Trust => Source switch { 2 => 1, 3 => 2, 1 or 4 => 3, _ => 0 };
    }

    internal sealed record Page(int Received, int Invalid, int Catchups, int Live, bool WorldSeen,
        int Revision, int Total, int Dropped, int? LastUnknown, Vein[] Items);

    internal Page Snapshot(int offset = 0, int limit = 256)
    {
        lock (sync)
            return new(received, invalid, catchups, live, worldId != null, revision, index.Count, dropped,
                lastUnknown, index.Values.Skip(offset).Take(limit).ToArray());
    }

    internal void Reset()
    {
        lock (sync)
        {
            index.Clear();
            sharing = null;
            worldId = null;
            received = invalid = catchups = live = dropped = 0;
            lastUnknown = null;
            revision++;
        }
    }

    internal bool Apply(ReadOnlySpan<byte> payload)
    {
        lock (sync)
        {
            received++;
            try
            {
                var reader = new Reader(payload);
                byte type = reader.Byte();
                switch (type)
                {
                    case 2: // WorldIdNotification can arrive after a catch-up on initial login.
                        string id = reader.Text();
                        reader.End();
                        if (worldId != null && id != worldId)
                        {
                            Reset();
                            received = 1;
                        }
                        worldId = id;
                        return true;
                    case 6: // VeinDepletionMessage
                        var key = reader.Position();
                        bool depleted = reader.Flag();
                        reader.End();
                        if (index.TryGetValue(key, out var old) && old.Depleted != depleted)
                        {
                            index[key] = old with { Depleted = depleted };
                            revision++;
                        }
                        return true;
                    case 8: // RequestTeamUploadMessage. Deliberately do not send a snapshot.
                        reader.End();
                        return true;
                    case 1: // ProspectingNotification (self or a teammate)
                    case 4: // ProspectionSharing (e.g. Prospector's Log)
                    case 7: // TeamCatchupNotification
                        bool first = false, last = false;
                        if (type == 4)
                        {
                            first = reader.Flag();
                            last = reader.Flag();
                            reader.Flag(); // routeToTeam
                        }
                        var batch = reader.Batch(type == 7 ? "team" : type == 4 ? "shared" : "live");
                        reader.End();
                        if (type == 4)
                        {
                            if (first) sharing = new();
                            if (sharing == null || sharing.Count + batch.Count > Capacity)
                                throw new InvalidDataException();
                            sharing.AddRange(batch);
                            if (!last) return true;
                            batch = sharing;
                            sharing = null;
                        }
                        if (type == 7) catchups++;
                        if (type == 1) live++;
                        foreach (var vein in batch)
                            Merge(vein);
                        return true;
                    default:
                        lastUnknown = type;
                        return false;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                if (!payload.IsEmpty && payload[0] == 4) sharing = null;
                invalid++;
                return false;
            }
        }
    }

    private void Merge(Vein vein)
    {
        if (vein.Name == "ore.mix.none") return;
        if (index.TryGetValue(vein.Key, out var old))
        {
            if (vein.Trust < old.Trust) return;
            // Only an explicit depletion toggle can unmark an exhausted vein.
            vein = vein with { Depleted = old.Depleted || vein.Depleted };
            if (old == vein) return;
        }
        else if (index.Count >= Capacity)
        {
            dropped++;
            return;
        }
        index[vein.Key] = vein;
        revision++;
    }

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> rest = bytes;
        private ReadOnlySpan<byte> Take(int n)
        {
            if ((uint)n > (uint)rest.Length) throw new InvalidDataException();
            var data = rest[..n];
            rest = rest[n..];
            return data;
        }
        internal void End() { if (!rest.IsEmpty) throw new InvalidDataException(); }
        internal byte Byte() => Take(1)[0];
        internal bool Flag() => Byte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException() };
        private int Int() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        internal Key Position()
        {
            var k = new Key(Int(), Int(), Int());
            if (k.ChunkX is < -1875000 or > 1875000 || k.ChunkZ is < -1875000 or > 1875000)
                throw new InvalidDataException();
            return k;
        }
        internal string Text()
        {
            // Forge ByteBufUtils.writeUTF8String uses a VarInt of at most two bytes.
            int n = Byte();
            if (n >= 128) n = (n & 127) | (Byte() << 7);
            if (n is < 1 or > 512) throw new InvalidDataException();
            string text = Utf8.GetString(Take(n));
            if (text.Any(char.IsControl)) throw new InvalidDataException();
            return text;
        }

        internal List<Vein> Batch(string origin)
        {
            int count = Int();
            if (count is < 0 or > 8192 || count > rest.Length / 16)
                throw new InvalidDataException();
            var list = new List<Vein>(count);
            for (int i = 0; i < count; i++)
                list.Add(new(Position(), Flag(), Byte(), Text(), origin));
            int fluids = Int();
            if (fluids is < 0 or > 4096) throw new InvalidDataException();
            for (int i = 0; i < fluids; i++)
            {
                Position();
                Text();
                Take(8 * 8 * sizeof(int)); // VP 1.5.42 underground fluid grid
            }
            return list;
        }
    }
}
