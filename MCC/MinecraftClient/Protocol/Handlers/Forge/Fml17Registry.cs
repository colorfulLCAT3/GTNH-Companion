using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace MinecraftClient.Protocol.Handlers.Forge;

/// <summary>One connection's FML ModIdData. Block and item IDs occupy separate namespaces.</summary>
internal sealed class Fml17Registry
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal sealed class Index
    {
        private readonly Dictionary<int, string> names = new();
        private readonly Dictionary<string, int> ids = new(StringComparer.Ordinal);

        internal int Count => names.Count;
        internal IEnumerable<KeyValuePair<int, string>> Entries => names;
        internal bool TryGetName(int id, [NotNullWhen(true)] out string? name) => names.TryGetValue(id, out name);
        internal bool TryGetId(string name, out int id) => ids.TryGetValue(name, out id);

        internal bool TryAdd(int id, string name)
        {
            if (names.ContainsKey(id) || !ids.TryAdd(name, id))
                return false;
            names.Add(id, name);
            return true;
        }
    }

    internal Index Blocks { get; } = new();
    internal Index Items { get; } = new();
    private Fml17Registry() { }

    // FML ByteBufUtils limits string lengths to two VarInt bytes and registry counts/IDs to three.
    private static bool TryReadVarInt(ref ReadOnlySpan<byte> data, int limit, out int value)
    {
        value = 0;
        for (int i = 0; i < limit && !data.IsEmpty; i++)
        {
            byte b = data[0];
            data = data[1..];
            value |= (b & 0x7f) << (7 * i);
            if (b < 0x80)
                return true;
        }
        return false;
    }

    private static bool TryReadString(ref ReadOnlySpan<byte> data, out string value)
    {
        value = string.Empty;
        if (!TryReadVarInt(ref data, 2, out int length) || length == 0 || length > data.Length)
            return false;
        try
        {
            value = Utf8.GetString(data[..length]);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        data = data[length..];
        return true;
    }

    private static bool TrySkipSubstitutions(ref ReadOnlySpan<byte> data)
    {
        if (!TryReadVarInt(ref data, 3, out int count))
            return false;
        for (int i = 0; i < count; i++)
            if (!TryReadString(ref data, out _))
                return false;
        return true;
    }

    // Payload starts after the discriminator. Never expose a partial map on failure.
    internal static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out Fml17Registry? registry)
    {
        registry = null;
        if (!TryReadVarInt(ref data, 3, out int count) || count > data.Length / 4)
            return false;

        var next = new Fml17Registry();
        for (int i = 0; i < count; i++)
        {
            if (!TryReadString(ref data, out string key) || key.Length < 2 ||
                !TryReadVarInt(ref data, 3, out int id))
                return false;

            Index? index = key[0] switch
            {
                '\u0001' => next.Blocks,
                '\u0002' => next.Items,
                _ => null
            };
            if (index == null || !index.TryAdd(id, key[1..]))
                return false;
        }

        // Older FML encoders omit both substitution lists. Their names are not extra ID mappings.
        if (!data.IsEmpty && (!TrySkipSubstitutions(ref data) || !TrySkipSubstitutions(ref data) || !data.IsEmpty))
            return false;
        registry = next;
        return true;
    }
}
