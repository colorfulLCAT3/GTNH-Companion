using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using MinecraftClient.Mapping;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal readonly record struct Fml17BlockState(int BlockId, ushort Metadata);

internal readonly record struct Fml17BlockMatch(
    int X,
    int Y,
    int Z,
    Fml17BlockState State,
    string BlockName,
    double Distance);

/// <summary>
/// Read-only 1.7.10 world chunk cache for GTNH (ChunkAPI 0.8.4 + EndlessIDs 1.7.4).
/// Isolated from MCC's vanilla TerrainAndMovements so mod block IDs above 4095 are preserved accurately.
/// </summary>
internal sealed class Fml17World
{
    internal const int MaxCachedChunks = 4096;
    internal const int MaxSingleChunkUncompressedBytes = 2 * 1024 * 1024;
    internal const int MaxBulkUncompressedBytes = 16 * 1024 * 1024;
    internal const int MaxBulkChunks = 256;
    internal const int MaxManagersPerPacket = 64;
    internal const int MaxManagerIdLength = 256;
    internal const int MaxMultiBlockChanges = 65536;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private sealed class Section
    {
        public readonly ushort[] LowIds = new ushort[4096];
        public byte[]? HighIdByte;
        public readonly byte[] LowMeta = new byte[4096];
        public byte[]? HighMetaByte;

        public Fml17BlockState Get(int index)
        {
            int id = LowIds[index];
            if (HighIdByte != null)
                id |= HighIdByte[index] << 16;
            ushort meta = LowMeta[index];
            if (HighMetaByte != null)
                meta |= (ushort)(HighMetaByte[index] << 8);
            return new(id, meta);
        }

        public void Set(int index, int blockId, ushort metadata)
        {
            LowIds[index] = (ushort)(blockId & 0xFFFF);
            int highId = (blockId >> 16) & 0xFF;
            if (highId != 0)
            {
                HighIdByte ??= new byte[4096];
                HighIdByte[index] = (byte)highId;
            }
            else if (HighIdByte != null)
            {
                HighIdByte[index] = 0;
            }

            LowMeta[index] = (byte)(metadata & 0xFF);
            int highMeta = (metadata >> 8) & 0xFF;
            if (highMeta != 0)
            {
                HighMetaByte ??= new byte[4096];
                HighMetaByte[index] = (byte)highMeta;
            }
            else if (HighMetaByte != null)
            {
                HighMetaByte[index] = 0;
            }
        }

        public void SetBlockId(int index, int blockId)
        {
            LowIds[index] = (ushort)(blockId & 0xFFFF);
            int highId = (blockId >> 16) & 0xFF;
            if (highId != 0)
            {
                HighIdByte ??= new byte[4096];
                HighIdByte[index] = (byte)highId;
            }
            else if (HighIdByte != null)
            {
                HighIdByte[index] = 0;
            }
        }

        public void SetMetadata(int index, ushort metadata)
        {
            LowMeta[index] = (byte)(metadata & 0xFF);
            int highMeta = (metadata >> 8) & 0xFF;
            if (highMeta != 0)
            {
                HighMetaByte ??= new byte[4096];
                HighMetaByte[index] = (byte)highMeta;
            }
            else if (HighMetaByte != null)
            {
                HighMetaByte[index] = 0;
            }
        }
    }

    private sealed class ChunkColumn
    {
        public readonly object SyncRoot = new();
        public readonly Section?[] Sections = new Section?[16];
    }

    private readonly ConcurrentDictionary<(int X, int Z), ChunkColumn> chunks = new();
    private readonly ConcurrentDictionary<string, byte> seenManagers = new(StringComparer.Ordinal);
    private int chunkDataPackets;
    private int bulkChunkPackets;
    private int blockChangePackets;
    private int multiBlockChangePackets;
    private int invalidPackets;

    internal volatile Fml17Inventory.Position? LastPosition;
    internal event Action<int, int, int, Fml17BlockState>? BlockChanged;

    internal int LoadedChunkCount => chunks.Count;
    internal int ChunkDataPacketCount => Volatile.Read(ref chunkDataPackets);
    internal int BulkChunkPacketCount => Volatile.Read(ref bulkChunkPackets);
    internal int BlockChangePacketCount => Volatile.Read(ref blockChangePackets);
    internal int MultiBlockChangePacketCount => Volatile.Read(ref multiBlockChangePackets);
    internal int InvalidPacketCount => Volatile.Read(ref invalidPackets);
    internal string[] SeenManagers => seenManagers.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    internal void Reset()
    {
        chunks.Clear();
        LastPosition = null;
    }

    internal bool TryGetBlock(int x, int y, int z, out Fml17BlockState block)
    {
        block = default;
        if (y is < 0 or >= 256)
            return false;

        int chunkX = x >> 4;
        int chunkZ = z >> 4;
        if (!chunks.TryGetValue((chunkX, chunkZ), out ChunkColumn? column))
            return false;

        int sectionIndex = y >> 4;
        int localIndex = ((y & 15) << 8) | ((z & 15) << 4) | (x & 15);
        lock (column.SyncRoot)
        {
            Section? section = column.Sections[sectionIndex];
            block = section == null ? new Fml17BlockState(0, 0) : section.Get(localIndex);
            return true;
        }
    }

    internal bool IsChunkLoaded(int chunkX, int chunkZ) => chunks.ContainsKey((chunkX, chunkZ));

    /// <summary>
    /// Fast bulk copy of one 16x16x16 section (4096 blocks) under a single column lock.
    /// Returns false if the chunk is not loaded. Sets hasNonAir=false when the section is all air.
    /// </summary>
    internal bool TryCopySection(int chunkX, int chunkZ, int sectionIndex, Span<Fml17BlockState> destination, out bool hasNonAir)
    {
        hasNonAir = false;
        if (sectionIndex is < 0 or >= 16 || destination.Length < 4096)
            return false;
        if (!chunks.TryGetValue((chunkX, chunkZ), out ChunkColumn? column))
            return false;

        lock (column.SyncRoot)
        {
            Section? section = column.Sections[sectionIndex];
            if (section == null)
                return true;

            for (int i = 0; i < 4096; i++)
            {
                Fml17BlockState state = section.Get(i);
                destination[i] = state;
                if (state.BlockId != 0)
                    hasNonAir = true;
            }
            return true;
        }
    }

    /// <summary>
    /// Search loaded chunks within radius blocks of (centerX, centerY, centerZ) for blocks whose registry name
    /// contains query (case-insensitive). Returns closest matches first.
    /// </summary>
    internal Fml17BlockMatch[] FindNearestBlocks(
        Fml17Registry? registry,
        double centerX,
        double centerY,
        double centerZ,
        string query,
        int radius = 16,
        int maxResults = 16)
    {
        if (registry == null || string.IsNullOrWhiteSpace(query))
            return Array.Empty<Fml17BlockMatch>();

        int clampedRadius = Math.Clamp(radius, 1, 32);
        int minX = (int)Math.Floor(centerX) - clampedRadius;
        int maxX = (int)Math.Floor(centerX) + clampedRadius;
        int minY = Math.Clamp((int)Math.Floor(centerY) - clampedRadius, 0, 255);
        int maxY = Math.Clamp((int)Math.Floor(centerY) + clampedRadius, 0, 255);
        int minZ = (int)Math.Floor(centerZ) - clampedRadius;
        int maxZ = (int)Math.Floor(centerZ) + clampedRadius;

        int minCx = minX >> 4;
        int maxCx = maxX >> 4;
        int minCz = minZ >> 4;
        int maxCz = maxZ >> 4;
        int minSy = minY >> 4;
        int maxSy = maxY >> 4;
        double maxDistSq = clampedRadius * (double)clampedRadius;

        var scratch = new Fml17BlockState[4096];
        var matchCache = new Dictionary<int, string?>();
        var results = new List<Fml17BlockMatch>();

        for (int cx = minCx; cx <= maxCx; cx++)
        {
            int baseX = cx << 4;
            for (int cz = minCz; cz <= maxCz; cz++)
            {
                int baseZ = cz << 4;
                if (!IsChunkLoaded(cx, cz))
                    continue;

                for (int sy = minSy; sy <= maxSy; sy++)
                {
                    if (!TryCopySection(cx, cz, sy, scratch, out bool hasNonAir) || !hasNonAir)
                        continue;

                    int baseY = sy << 4;
                    for (int idx = 0; idx < 4096; idx++)
                    {
                        int id = scratch[idx].BlockId;
                        if (id <= 0)
                            continue;

                        if (!matchCache.TryGetValue(id, out string? matchedName))
                        {
                            matchedName = registry.Blocks.TryGetName(id, out string? name) &&
                                          name != null &&
                                          name.Contains(query, StringComparison.OrdinalIgnoreCase)
                                ? name
                                : null;
                            matchCache[id] = matchedName;
                        }
                        if (matchedName == null)
                            continue;

                        int wx = baseX + (idx & 15);
                        int wz = baseZ + ((idx >> 4) & 15);
                        int wy = baseY + ((idx >> 8) & 15);
                        if (wx < minX || wx > maxX || wy < minY || wy > maxY || wz < minZ || wz > maxZ)
                            continue;

                        double dx = (wx + 0.5) - centerX;
                        double dy = (wy + 0.5) - centerY;
                        double dz = (wz + 0.5) - centerZ;
                        double distSq = dx * dx + dy * dy + dz * dz;
                        if (distSq <= maxDistSq)
                            results.Add(new Fml17BlockMatch(wx, wy, wz, scratch[idx], matchedName, Math.Sqrt(distSq)));
                    }
                }
            }
        }

        results.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        if (results.Count > maxResults)
            results.RemoveRange(maxResults, results.Count - maxResults);
        return results.ToArray();
    }

    internal static (int X, int Y, int Z) DecodeBlockPos(long packed)
    {
        int x = (int)(packed >> 38);
        int y = (int)((packed << 26) >> 52);
        int z = (int)((packed << 38) >> 38);
        return (x, y, z);
    }

    internal static long EncodeBlockPos(int x, int y, int z) =>
        (((long)x & 0x3FFFFFFL) << 38) | (((long)y & 0xFFFL) << 26) | ((long)z & 0x3FFFFFFL);

    /// <summary>Decode ChunkAPI S21PacketChunkData (0x21).</summary>
    internal bool ApplyChunkData(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new BigEndianReader(payload);
            int chunkX = reader.ReadInt32();
            int chunkZ = reader.ReadInt32();
            bool forceUpdate = reader.ReadByte() != 0;
            ushort subChunkMask = reader.ReadUInt16();
            int uncompressedLen = reader.ReadInt32();
            int compressedLen = reader.ReadInt32();

            if (uncompressedLen < 0 || uncompressedLen > MaxSingleChunkUncompressedBytes ||
                compressedLen < 0 || compressedLen > reader.Remaining)
                throw new InvalidDataException("Invalid S21 chunk sizes.");

            ReadOnlySpan<byte> compressed = reader.Take(compressedLen);
            if (!reader.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S21.");

            if (forceUpdate && subChunkMask == 0)
            {
                chunks.TryRemove((chunkX, chunkZ), out _);
                Interlocked.Increment(ref chunkDataPackets);
                return true;
            }

            if (uncompressedLen == 0)
                throw new InvalidDataException("Empty uncompressed chunk payload.");

            byte[] decompressed = DecompressZlib(compressed, uncompressedLen);
            ApplyChunkApiPayload(chunkX, chunkZ, subChunkMask, forceUpdate, decompressed);
            Interlocked.Increment(ref chunkDataPackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode ChunkAPI S26PacketMapChunkBulk (0x26).</summary>
    internal bool ApplyMapChunkBulk(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new BigEndianReader(payload);
            short chunkCount = reader.ReadInt16();
            if (chunkCount < 0 || chunkCount > MaxBulkChunks)
                throw new InvalidDataException("Invalid bulk chunk count.");

            int[] uncompressedSizes = new int[chunkCount];
            long totalUncompressed = 0;
            for (int i = 0; i < chunkCount; i++)
            {
                int size = reader.ReadInt32();
                if (size < 0 || size > MaxSingleChunkUncompressedBytes)
                    throw new InvalidDataException("Invalid bulk chunk slice size.");
                uncompressedSizes[i] = size;
                totalUncompressed += size;
                if (totalUncompressed > MaxBulkUncompressedBytes)
                    throw new InvalidDataException("Bulk chunk uncompressed total exceeds limit.");
            }

            int compressedLen = reader.ReadInt32();
            _ = reader.ReadByte(); // skylight flag
            if (compressedLen < 0 || compressedLen > reader.Remaining)
                throw new InvalidDataException("Invalid bulk compressed length.");

            ReadOnlySpan<byte> compressed = reader.Take(compressedLen);

            var metas = new (int X, int Z, ushort Mask)[chunkCount];
            for (int i = 0; i < chunkCount; i++)
            {
                int cx = reader.ReadInt32();
                int cz = reader.ReadInt32();
                ushort mask = reader.ReadUInt16();
                metas[i] = (cx, cz, mask);
            }

            if (!reader.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S26.");

            if (chunkCount == 0)
            {
                Interlocked.Increment(ref bulkChunkPackets);
                return true;
            }

            byte[] decompressed = DecompressZlib(compressed, (int)totalUncompressed);
            int offset = 0;
            for (int i = 0; i < chunkCount; i++)
            {
                int sliceLen = uncompressedSizes[i];
                var (cx, cz, mask) = metas[i];
                if (mask == 0)
                {
                    chunks.TryRemove((cx, cz), out _);
                }
                else
                {
                    ApplyChunkApiPayload(cx, cz, mask, forceUpdate: true, decompressed.AsSpan(offset, sliceLen));
                }
                offset += sliceLen;
            }

            Interlocked.Increment(ref bulkChunkPackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode ChunkAPI S23PacketBlockChange (0x23).</summary>
    internal bool ApplyBlockChange(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new BigEndianReader(payload);
            long packedPos = reader.ReadInt64();
            var (x, y, z) = DecodeBlockPos(packedPos);
            var (blockId, metadata, hasBlockId, hasMetadata) = ReadBlockPacketManagers(ref reader);
            if (!reader.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S23.");

            ApplySingleBlock(x, y, z, blockId, metadata, hasBlockId, hasMetadata);
            Interlocked.Increment(ref blockChangePackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    /// <summary>Decode ChunkAPI S22PacketMultiBlockChange (0x22).</summary>
    internal bool ApplyMultiBlockChange(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new BigEndianReader(payload);
            int chunkX = reader.ReadInt32();
            int chunkZ = reader.ReadInt32();
            int count = reader.ReadVarInt();
            if (count < 0 || count > MaxMultiBlockChanges)
                throw new InvalidDataException("Invalid multi-block change count.");

            // ChunkAPI writes int32(0) when subPackets == null; accept 0 with either 0 or 3 trailing zero bytes.
            if (count == 0)
            {
                if (reader.Remaining == 3 && reader.Take(3).SequenceEqual([(byte)0, (byte)0, (byte)0]))
                {
                    Interlocked.Increment(ref multiBlockChangePackets);
                    return true;
                }
                if (reader.AtEnd)
                {
                    Interlocked.Increment(ref multiBlockChangePackets);
                    return true;
                }
                throw new InvalidDataException("Unexpected trailing bytes in empty S22.");
            }

            var updates = new List<(int lx, int y, int lz, int blockId, ushort meta, bool hasId, bool hasMeta)>(count);
            for (int i = 0; i < count; i++)
            {
                ushort packed = reader.ReadUInt16();
                int lx = (packed >> 12) & 0xF;
                int lz = (packed >> 8) & 0xF;
                int y = packed & 0xFF;
                var (blockId, metadata, hasId, hasMeta) = ReadBlockPacketManagers(ref reader);
                updates.Add((lx, y, lz, blockId, metadata, hasId, hasMeta));
            }

            if (!reader.AtEnd)
                throw new InvalidDataException("Unexpected trailing bytes in S22.");

            int baseX = chunkX << 4;
            int baseZ = chunkZ << 4;
            foreach (var u in updates)
                ApplySingleBlock(baseX + u.lx, u.y, baseZ + u.lz, u.blockId, u.meta, u.hasId, u.hasMeta);

            Interlocked.Increment(ref multiBlockChangePackets);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Interlocked.Increment(ref invalidPackets);
            return false;
        }
    }

    private void ApplySingleBlock(int x, int y, int z, int blockId, ushort metadata, bool hasBlockId, bool hasMetadata)
    {
        if (y is < 0 or >= 256)
            return;

        int chunkX = x >> 4;
        int chunkZ = z >> 4;
        if (!chunks.TryGetValue((chunkX, chunkZ), out ChunkColumn? column))
            return;

        int sectionIndex = y >> 4;
        int localIndex = ((y & 15) << 8) | ((z & 15) << 4) | (x & 15);
        Fml17BlockState updated;
        lock (column.SyncRoot)
        {
            Section? section = column.Sections[sectionIndex];
            if (section == null)
            {
                if (!hasBlockId || blockId == 0)
                {
                    updated = new Fml17BlockState(0, 0);
                }
                else
                {
                    section = new Section();
                    column.Sections[sectionIndex] = section;
                    if (hasMetadata)
                        section.Set(localIndex, blockId, metadata);
                    else
                        section.SetBlockId(localIndex, blockId);
                    updated = section.Get(localIndex);
                }
            }
            else
            {
                if (hasBlockId && hasMetadata)
                    section.Set(localIndex, blockId, metadata);
                else if (hasBlockId)
                    section.SetBlockId(localIndex, blockId);
                else if (hasMetadata)
                    section.SetMetadata(localIndex, metadata);
                updated = section.Get(localIndex);
            }
        }
        BlockChanged?.Invoke(x, y, z, updated);
    }

    private void ApplyChunkApiPayload(int chunkX, int chunkZ, ushort subChunkMask, bool forceUpdate, ReadOnlySpan<byte> data)
    {
        // ChunkAPI DataRegistryImpl uses LITTLE-ENDIAN ByteBuffer for chunk packet managers.
        var reader = new LittleEndianReader(data);
        int managerCount = reader.ReadInt32();
        if (managerCount < 0 || managerCount > MaxManagersPerPacket)
            throw new InvalidDataException("Invalid ChunkAPI manager count.");

        ReadOnlySpan<byte> endlessBlockIds = default;
        bool hasEndlessBlockIds = false;
        ReadOnlySpan<byte> endlessMeta = default;
        bool hasEndlessMeta = false;
        ReadOnlySpan<byte> vanillaBlockIds = default;
        bool hasVanillaBlockIds = false;
        ReadOnlySpan<byte> vanillaMeta = default;
        bool hasVanillaMeta = false;

        for (int i = 0; i < managerCount; i++)
        {
            int idLen = reader.ReadInt32();
            if (idLen <= 0 || idLen > MaxManagerIdLength || idLen > reader.Remaining)
                throw new InvalidDataException("Invalid ChunkAPI manager id length.");
            string managerId = StrictUtf8.GetString(reader.Take(idLen));
            int sliceLen = reader.ReadInt32();
            if (sliceLen < 0 || sliceLen > reader.Remaining)
                throw new InvalidDataException("Invalid ChunkAPI manager slice length.");
            ReadOnlySpan<byte> slice = reader.Take(sliceLen);

            seenManagers.TryAdd(managerId, 0);

            switch (managerId)
            {
                case "endlessids:blockid":
                    endlessBlockIds = slice;
                    hasEndlessBlockIds = true;
                    break;
                case "endlessids:metadata":
                    endlessMeta = slice;
                    hasEndlessMeta = true;
                    break;
                case "minecraft:blockid":
                    vanillaBlockIds = slice;
                    hasVanillaBlockIds = true;
                    break;
                case "minecraft:metadata":
                    vanillaMeta = slice;
                    hasVanillaMeta = true;
                    break;
            }
        }

        // Decode into newly allocated sections before publishing to the chunk column.
        var decodedSections = new Section?[16];
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) != 0)
                decodedSections[s] = new Section();
        }

        if (hasEndlessBlockIds)
            DecodeEndlessBlockIds(endlessBlockIds, subChunkMask, decodedSections);
        else if (hasVanillaBlockIds)
            DecodeVanillaBlockIds(vanillaBlockIds, subChunkMask, decodedSections);

        if (hasEndlessMeta)
            DecodeEndlessMetadata(endlessMeta, subChunkMask, decodedSections);
        else if (hasVanillaMeta)
            DecodeVanillaMetadata(vanillaMeta, subChunkMask, decodedSections);

        ChunkColumn column = GetOrCreateColumn(chunkX, chunkZ);
        lock (column.SyncRoot)
        {
            for (int s = 0; s < 16; s++)
            {
                if ((subChunkMask & (1 << s)) != 0)
                    column.Sections[s] = decodedSections[s];
                else if (forceUpdate)
                    column.Sections[s] = null;
            }
        }
    }

    private ChunkColumn GetOrCreateColumn(int chunkX, int chunkZ)
    {
        if (chunks.TryGetValue((chunkX, chunkZ), out ChunkColumn? existing))
            return existing;
        if (chunks.Count >= MaxCachedChunks)
            throw new InvalidDataException("Cached chunk limit reached.");
        return chunks.GetOrAdd((chunkX, chunkZ), _ => new ChunkColumn());
    }

    private static void DecodeEndlessBlockIds(ReadOnlySpan<byte> slice, ushort subChunkMask, Section?[] sections)
    {
        // Java ByteBuffer.slice() in ChunkAPI DataRegistryImpl.createSlice resets byte order to BIG_ENDIAN.
        var r = new BigEndianReader(slice);
        int blockMasks = r.ReadInt32();
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) == 0)
                continue;
            Section section = sections[s]!;
            int mask = (blockMasks >>> (s * 2)) & 3;

            ReadOnlySpan<byte> b1 = r.Take(4096);
            ReadOnlySpan<byte> b2Low = mask >= 1 ? r.Take(2048) : default;
            ReadOnlySpan<byte> b2High = mask >= 2 ? r.Take(2048) : default;
            ReadOnlySpan<byte> b3 = mask == 3 ? r.Take(4096) : default;

            for (int i = 0; i < 4096; i++)
            {
                int id = b1[i];
                if (mask >= 1)
                    id |= ReadNibble(b2Low, i) << 8;
                if (mask >= 2)
                    id |= ReadNibble(b2High, i) << 12;
                if (mask == 3)
                    id |= b3[i] << 16;
                section.SetBlockId(i, id);
            }
        }
    }

    private static void DecodeEndlessMetadata(ReadOnlySpan<byte> slice, ushort subChunkMask, Section?[] sections)
    {
        // Java ByteBuffer.slice() in ChunkAPI DataRegistryImpl.createSlice resets byte order to BIG_ENDIAN.
        var r = new BigEndianReader(slice);
        int metaMasks = r.ReadInt32();
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) == 0)
                continue;
            Section section = sections[s]!;
            int mask = (metaMasks >>> (s * 2)) & 3;

            ReadOnlySpan<byte> m1Low = r.Take(2048);
            ReadOnlySpan<byte> m1High = mask != 1 ? r.Take(2048) : default;
            ReadOnlySpan<byte> m2 = (mask != 1 && mask != 2) ? r.Take(4096) : default;

            for (int i = 0; i < 4096; i++)
            {
                int meta = ReadNibble(m1Low, i);
                if (mask != 1)
                    meta |= ReadNibble(m1High, i) << 4;
                if (mask != 1 && mask != 2)
                    meta |= m2[i] << 8;
                section.SetMetadata(i, (ushort)meta);
            }
        }
    }

    private static void DecodeVanillaBlockIds(ReadOnlySpan<byte> slice, ushort subChunkMask, Section?[] sections)
    {
        var r = new BigEndianReader(slice);
        int addMask = r.ReadUInt16();
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) == 0)
                continue;
            Section section = sections[s]!;
            ReadOnlySpan<byte> lsb = r.Take(4096);
            bool hasMsb = (addMask & (1 << s)) != 0;
            ReadOnlySpan<byte> msb = hasMsb ? r.Take(2048) : default;
            for (int i = 0; i < 4096; i++)
            {
                int id = lsb[i] | (hasMsb ? ReadNibble(msb, i) << 8 : 0);
                section.SetBlockId(i, id);
            }
        }
    }

    private static void DecodeVanillaMetadata(ReadOnlySpan<byte> slice, ushort subChunkMask, Section?[] sections)
    {
        var r = new BigEndianReader(slice);
        for (int s = 0; s < 16; s++)
        {
            if ((subChunkMask & (1 << s)) == 0)
                continue;
            Section section = sections[s]!;
            ReadOnlySpan<byte> nibbles = r.Take(2048);
            for (int i = 0; i < 4096; i++)
                section.SetMetadata(i, ReadNibble(nibbles, i));
        }
    }

    private (int BlockId, ushort Metadata, bool HasBlockId, bool HasMetadata) ReadBlockPacketManagers(ref BigEndianReader reader)
    {
        int managerCount = reader.ReadInt32();
        if (managerCount < 0 || managerCount > MaxManagersPerPacket)
            throw new InvalidDataException("Invalid block packet manager count.");

        int blockId = 0;
        ushort metadata = 0;
        bool hasBlockId = false;
        bool hasMetadata = false;

        for (int i = 0; i < managerCount; i++)
        {
            string id = reader.ReadVarString(1024);
            seenManagers.TryAdd(id, 0);
            switch (id)
            {
                case "endlessids:blockid":
                    blockId = reader.ReadInt32();
                    hasBlockId = true;
                    break;
                case "endlessids:metadata":
                    metadata = reader.ReadUInt16();
                    hasMetadata = true;
                    break;
                case "minecraft:blockid":
                    blockId = reader.ReadUInt16() & 0xFFF;
                    hasBlockId = true;
                    break;
                case "minecraft:metadata":
                    metadata = (ushort)(reader.ReadByte() & 0xF);
                    hasMetadata = true;
                    break;
                case "gregtech:clientmeta":
                    // ClientMetaManager.writeBlockPacketToBuffer is a verified no-op in GT 5.09.54.279.
                    break;
                default:
                    throw new InvalidDataException($"Unknown BlockPacketDataManager: {id}");
            }
        }

        return (blockId, metadata, hasBlockId, hasMetadata);
    }

    private static byte ReadNibble(ReadOnlySpan<byte> bytes, int index)
    {
        byte b = bytes[index >> 1];
        return (index & 1) == 0 ? (byte)(b & 0x0F) : (byte)((b >> 4) & 0x0F);
    }

    private static byte[] DecompressZlib(ReadOnlySpan<byte> compressed, int expectedSize)
    {
        byte[] output = new byte[expectedSize];
        using var source = new MemoryStream(compressed.ToArray(), writable: false);
        using var zlib = new ZLibStream(source, CompressionMode.Decompress);
        zlib.ReadExactly(output);
        if (zlib.ReadByte() != -1)
            throw new InvalidDataException("Zlib stream exceeded expected decompressed length.");
        return output;
    }

    private ref struct BigEndianReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;
        public int Remaining => remaining.Length;
        public bool AtEnd => remaining.IsEmpty;

        public ReadOnlySpan<byte> Take(int length)
        {
            if ((uint)length > (uint)remaining.Length)
                throw new InvalidDataException("Unexpected end of packet.");
            var result = remaining[..length];
            remaining = remaining[length..];
            return result;
        }

        public byte ReadByte() => Take(1)[0];
        public short ReadInt16() => BinaryPrimitives.ReadInt16BigEndian(Take(2));
        public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        public int ReadInt32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        public long ReadInt64() => BinaryPrimitives.ReadInt64BigEndian(Take(8));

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

    private ref struct LittleEndianReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;
        public int Remaining => remaining.Length;

        public ReadOnlySpan<byte> Take(int length)
        {
            if ((uint)length > (uint)remaining.Length)
                throw new InvalidDataException("Unexpected end of ChunkAPI slice.");
            var result = remaining[..length];
            remaining = remaining[length..];
            return result;
        }

        public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    }
}
