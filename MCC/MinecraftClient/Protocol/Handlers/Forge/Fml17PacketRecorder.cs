using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal sealed record Fml17PacketSample(
    string TsUtc,
    int TotalBytes,
    bool Truncated,
    int? Discriminator,
    string HexPreview,
    string Base64,
    string? Note);

internal sealed record Fml17UnknownChannelRecord(
    string Channel,
    string Kind,
    long HitCount,
    string FirstSeenUtc,
    string LastSeenUtc,
    ImmutableArray<Fml17PacketSample> Samples);

/// <summary>
/// Bounded blackbox recorder for unrecognized 1.7.10 FML S3F plugin channels and packet decode failures.
/// Never stores auth/chat packets, caps memory strictly, and allocates nothing once a channel's sample slots are full.
/// </summary>
internal sealed class Fml17PacketRecorder
{
    internal const int MaxChannels = 64;
    internal const int MaxSamplesPerChannel = 5;
    internal const int MaxSampleBytes = 4096;
    internal const int MaxHexPreviewBytes = 128;

    private static readonly HashSet<string> IgnoredChannels = new(StringComparer.Ordinal)
    {
        "FML|HS",
        "FML",
        "FML|MP",
        "FORGE",
        "REGISTER",
        "UNREGISTER",
        "MC|Brand",
        Fml17Quests.ChannelName
    };

    private sealed class ChannelBucket(string channel, string kind, string nowUtc)
    {
        public string Channel { get; } = channel;
        public string Kind { get; } = kind;
        public long HitCount;
        public string FirstSeenUtc { get; } = nowUtc;
        public string LastSeenUtc = nowUtc;
        public readonly List<Fml17PacketSample> Samples = new(MaxSamplesPerChannel);
    }

    private readonly object sync = new();
    private readonly Dictionary<string, ChannelBucket> buckets = new(StringComparer.Ordinal);
    private long droppedChannelCount;

    internal int ChannelCount
    {
        get
        {
            lock (sync)
                return buckets.Count;
        }
    }

    internal void Reset()
    {
        lock (sync)
        {
            buckets.Clear();
            droppedChannelCount = 0;
        }
    }

    internal void RecordUnknownPluginChannel(string channel, ReadOnlySpan<byte> payload)
    {
        if (string.IsNullOrWhiteSpace(channel) || IgnoredChannels.Contains(channel))
            return;
        string cleanChannel = Fml17ItemCatalog.SanitizeDisplayText(channel);
        if (string.IsNullOrEmpty(cleanChannel))
            return;
        RecordInternal(cleanChannel, "plugin_channel", payload, note: null);
    }

    internal void RecordDecodeError(string subsystem, ReadOnlySpan<byte> payload, string? note = null)
    {
        if (string.IsNullOrWhiteSpace(subsystem))
            return;
        string key = $"error:{subsystem.Trim()}";
        RecordInternal(key, "decode_error", payload, note);
    }

    private void RecordInternal(string key, string kind, ReadOnlySpan<byte> payload, string? note)
    {
        string now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        lock (sync)
        {
            if (!buckets.TryGetValue(key, out ChannelBucket? bucket))
            {
                if (buckets.Count >= MaxChannels)
                {
                    droppedChannelCount++;
                    return;
                }
                bucket = new ChannelBucket(key, kind, now);
                buckets[key] = bucket;
            }

            bucket.HitCount++;
            bucket.LastSeenUtc = now;

            // Keep first sample + distinct discriminator/length samples up to MaxSamplesPerChannel.
            int payloadLen = payload.Length;
            if (bucket.Samples.Count >= MaxSamplesPerChannel)
            {
                int? disc = payloadLen > 0 ? payload[0] : null;
                bool alreadyHaveDisc = bucket.Samples.Any(s => s.Discriminator == disc && s.TotalBytes == payloadLen);
                if (alreadyHaveDisc)
                    return;
                bucket.Samples.RemoveAt(0);
            }

            int captureLen = Math.Min(payload.Length, MaxSampleBytes);
            byte[] captured = payload[..captureLen].ToArray();
            int previewLen = Math.Min(captureLen, MaxHexPreviewBytes);
            string hexPreview = Convert.ToHexString(captured.AsSpan(0, previewLen)).ToLowerInvariant();
            string b64 = Convert.ToBase64String(captured);

            bucket.Samples.Add(new Fml17PacketSample(
                now,
                payload.Length,
                payload.Length > MaxSampleBytes,
                payload.Length > 0 ? payload[0] : null,
                hexPreview,
                b64,
                note == null ? null : Fml17ItemCatalog.SanitizeDisplayText(note)));
        }
    }

    internal (ImmutableArray<Fml17UnknownChannelRecord> Channels, long DroppedChannels) Snapshot(string? channelFilter = null)
    {
        lock (sync)
        {
            IEnumerable<ChannelBucket> query = buckets.Values;
            if (!string.IsNullOrWhiteSpace(channelFilter))
            {
                string f = channelFilter.Trim();
                query = query.Where(b => b.Channel.Contains(f, StringComparison.OrdinalIgnoreCase));
            }

            var list = query
                .OrderByDescending(b => b.HitCount)
                .ThenBy(b => b.Channel, StringComparer.Ordinal)
                .Select(b => new Fml17UnknownChannelRecord(
                    b.Channel,
                    b.Kind,
                    b.HitCount,
                    b.FirstSeenUtc,
                    b.LastSeenUtc,
                    b.Samples.ToImmutableArray()))
                .ToImmutableArray();

            return (list, droppedChannelCount);
        }
    }
}
