using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MinecraftClient.Protocol.Handlers.Forge;

internal enum Fml17CatalogLoadStatus
{
    NotConfigured,
    Loaded,
    FileNotFound,
    TooLarge,
    UnsupportedVersion,
    InvalidFormat,
    IoError
}

internal enum Fml17ItemResolutionStatus
{
    Exact,
    DurabilityMatch,
    BaseNameWithNbt,
    NbtUnverified,
    Ambiguous,
    AmbiguousNbt,
    NbtRequired,
    UnknownDamage,
    UnknownRegistryName,
    UnknownItemId,
    NoRegistry,
    NoCatalog
}

internal sealed record Fml17CatalogMetadata(
    int SchemaVersion,
    string ModpackName,
    string ModpackVersion,
    string Language,
    string SourceKind,
    string SourceFilename,
    string SourceSha256,
    int EntryCount,
    int DistinctRegistryNames,
    int AmbiguousKeys);

internal sealed record Fml17CatalogLoadResult(
    Fml17CatalogLoadStatus Status,
    string? Path,
    Fml17ItemCatalog? Catalog,
    string? ErrorDetail);

/// <summary>Structured resolution result for one FML 1.7 item stack or registry key.</summary>
internal sealed record Fml17ItemResolution(
    Fml17ItemResolutionStatus Status,
    string? DisplayName,
    string? BaseDisplayName,
    int ConflictCount,
    int? ItemId,
    string? RegistryName,
    short Damage,
    int? Count,
    bool HasNbt,
    int? NbtKeyCount);

/// <summary>
/// Immutable, offline item display-name catalog keyed by exact ordinal (RegistryName, Damage).
/// Never uses exported numeric Item IDs and never treats 32767 as a wildcard.
/// </summary>
internal sealed partial class Fml17ItemCatalog
{
    internal const int SupportedSchemaVersion = 1;
    internal const string SupportedFormat = "gtnh-companion-item-catalog";
    internal const long MaxFileBytes = 64L * 1024 * 1024;
    internal const int MaxEntries = 500_000;
    internal const int MaxRegistryNameLength = 256;
    internal const int MaxDisplayNameLength = 160;
    internal const short WildcardDamage = 32767;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly record struct ItemKey(string Name, short Damage);

    private sealed class ItemKeyComparer : IEqualityComparer<ItemKey>
    {
        public static readonly ItemKeyComparer Ordinal = new();

        public bool Equals(ItemKey x, ItemKey y) =>
            x.Damage == y.Damage && StringComparer.Ordinal.Equals(x.Name, y.Name);

        public int GetHashCode(ItemKey obj) =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(obj.Name), obj.Damage);
    }

    private sealed class MutableEntry
    {
        public HashSet<string> PlainNames { get; } = new(StringComparer.Ordinal);
        public int ExplicitPlainConflicts { get; set; }
        public HashSet<string> NbtNames { get; } = new(StringComparer.Ordinal);
        public int ExplicitNbtConflicts { get; set; }
        public bool IsDurability { get; set; }

        public CatalogEntry Freeze()
        {
            int plainConflicts = Math.Max(ExplicitPlainConflicts, PlainNames.Count > 1 ? PlainNames.Count : 0);
            string? plainName = plainConflicts == 0 && PlainNames.Count == 1 ? GetSingle(PlainNames) : null;

            int nbtConflicts = Math.Max(ExplicitNbtConflicts, NbtNames.Count > 1 ? NbtNames.Count : 0);
            string? nbtName = nbtConflicts == 0 && NbtNames.Count == 1 ? GetSingle(NbtNames) : null;

            return new CatalogEntry(plainName, plainConflicts, nbtName, nbtConflicts, IsDurability);
        }

        private static string GetSingle(HashSet<string> set)
        {
            foreach (string value in set)
                return value;
            throw new InvalidOperationException();
        }
    }

    private readonly record struct CatalogEntry(
        string? PlainName,
        int PlainConflicts,
        string? NbtName,
        int NbtConflicts,
        bool IsDurability);

    private readonly FrozenDictionary<ItemKey, CatalogEntry> entries;
    private readonly FrozenSet<string> knownNames;

    internal Fml17CatalogMetadata Metadata { get; }
    internal int EntryCount => entries.Count;
    internal int DistinctRegistryNameCount => knownNames.Count;

    private Fml17ItemCatalog(
        Fml17CatalogMetadata metadata,
        FrozenDictionary<ItemKey, CatalogEntry> entries,
        FrozenSet<string> knownNames)
    {
        Metadata = metadata;
        this.entries = entries;
        this.knownNames = knownNames;
    }

    internal static Fml17CatalogLoadResult Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new(Fml17CatalogLoadStatus.NotConfigured, null, null, null);

        string trimmed = path.Trim();
        try
        {
            if (!File.Exists(trimmed))
                return new(Fml17CatalogLoadStatus.FileNotFound, trimmed, null, "File does not exist.");

            var info = new FileInfo(trimmed);
            if (info.Length > MaxFileBytes)
                return new(Fml17CatalogLoadStatus.TooLarge, trimmed, null,
                    $"File size {info.Length} exceeds limit of {MaxFileBytes} bytes.");

            byte[] bytes = File.ReadAllBytes(trimmed);
            string json = StrictUtf8.GetString(bytes);
            return LoadFromJson(json, trimmed);
        }
        catch (DecoderFallbackException ex)
        {
            return new(Fml17CatalogLoadStatus.InvalidFormat, trimmed, null, $"Invalid UTF-8: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new(Fml17CatalogLoadStatus.IoError, trimmed, null, ex.Message);
        }
    }

    internal static Fml17CatalogLoadResult LoadFromJson(string json, string? sourcePath = null)
    {
        if (string.IsNullOrEmpty(json))
            return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, "Catalog JSON is empty.");

        if (json[0] == '\uFEFF')
            json = json[1..];

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
        }
        catch (JsonException ex)
        {
            return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, ex.Message);
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, "Root must be a JSON object.");

            if (!TryGetStringProperty(root, "format", out string? format) || !StringComparer.Ordinal.Equals(format, SupportedFormat))
                return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, "Unsupported or missing catalog format.");

            if (!TryGetInt32Property(root, "schema_version", out int schemaVersion))
                return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, "Missing or invalid schema_version.");

            if (schemaVersion != SupportedSchemaVersion)
                return new(Fml17CatalogLoadStatus.UnsupportedVersion, sourcePath, null,
                    $"Expected schema_version {SupportedSchemaVersion}, got {schemaVersion}.");

            if (!root.TryGetProperty("entries", out JsonElement entriesElement) || entriesElement.ValueKind != JsonValueKind.Array)
                return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, "Missing entries array.");

            int declaredCount = entriesElement.GetArrayLength();
            if (declaredCount > MaxEntries)
                return new(Fml17CatalogLoadStatus.TooLarge, sourcePath, null,
                    $"Entry count {declaredCount} exceeds limit of {MaxEntries}.");

            string modpackName = ReadNestedString(root, "modpack", "name");
            string modpackVersion = ReadNestedString(root, "modpack", "version");
            string language = ReadNestedString(root, "modpack", "language");
            string sourceKind = ReadNestedString(root, "source", "kind");
            string sourceFilename = ReadNestedString(root, "source", "filename");
            string sourceSha256 = ReadNestedString(root, "source", "sha256");

            var builder = new Dictionary<ItemKey, MutableEntry>(Math.Min(declaredCount, 16384), ItemKeyComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);

            int index = 0;
            foreach (JsonElement item in entriesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} is not an object.");

                if (!TryGetStringProperty(item, "name", out string? regName) || !IsValidRegistryName(regName))
                    return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has invalid name.");

                if (!TryGetInt32Property(item, "damage", out int rawDamage) ||
                    rawDamage < short.MinValue || rawDamage > short.MaxValue || rawDamage == WildcardDamage)
                    return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has invalid damage.");

                string? plain = null;
                if (item.TryGetProperty("plain", out JsonElement plainEl) && plainEl.ValueKind != JsonValueKind.Null)
                {
                    if (plainEl.ValueKind != JsonValueKind.String)
                        return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has non-string plain.");
                    plain = SanitizeDisplayText(plainEl.GetString());
                    if (plain.Length == 0)
                        return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has empty plain display name.");
                }

                int plainConflicts = 0;
                if (item.TryGetProperty("plain_conflicts", out JsonElement pcEl) && pcEl.ValueKind != JsonValueKind.Null)
                {
                    if (pcEl.ValueKind != JsonValueKind.Number || !pcEl.TryGetInt32(out plainConflicts) || plainConflicts < 0)
                        return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has invalid plain_conflicts.");
                }

                string? nbt = null;
                if (item.TryGetProperty("nbt", out JsonElement nbtEl) && nbtEl.ValueKind != JsonValueKind.Null)
                {
                    if (nbtEl.ValueKind != JsonValueKind.String)
                        return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has non-string nbt.");
                    nbt = SanitizeDisplayText(nbtEl.GetString());
                    if (nbt.Length == 0)
                        return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has empty nbt display name.");
                }

                int nbtConflicts = 0;
                if (item.TryGetProperty("nbt_conflicts", out JsonElement ncEl) && ncEl.ValueKind != JsonValueKind.Null)
                {
                    if (ncEl.ValueKind != JsonValueKind.Number || !ncEl.TryGetInt32(out nbtConflicts) || nbtConflicts < 0)
                        return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has invalid nbt_conflicts.");
                }

                if (plain == null && plainConflicts < 2 && nbt == null && nbtConflicts < 2)
                    return new(Fml17CatalogLoadStatus.InvalidFormat, sourcePath, null, $"Entry #{index} has no display or conflict data.");

                var key = new ItemKey(regName, (short)rawDamage);
                if (!builder.TryGetValue(key, out MutableEntry? mutable))
                {
                    mutable = new MutableEntry();
                    builder.Add(key, mutable);
                }

                if (plain != null)
                    mutable.PlainNames.Add(plain);
                if (plainConflicts > mutable.ExplicitPlainConflicts)
                    mutable.ExplicitPlainConflicts = plainConflicts;
                if (nbt != null)
                    mutable.NbtNames.Add(nbt);
                if (nbtConflicts > mutable.ExplicitNbtConflicts)
                    mutable.ExplicitNbtConflicts = nbtConflicts;
                if (item.TryGetProperty("durability", out JsonElement durEl) && durEl.ValueKind == JsonValueKind.True)
                    mutable.IsDurability = true;

                names.Add(regName);
                index++;
            }

            int ambiguousKeys = 0;
            var frozenBuilder = new Dictionary<ItemKey, CatalogEntry>(builder.Count, ItemKeyComparer.Ordinal);
            foreach (var pair in builder)
            {
                CatalogEntry frozen = pair.Value.Freeze();
                if (frozen.PlainConflicts > 1 || frozen.NbtConflicts > 1)
                    ambiguousKeys++;
                frozenBuilder.Add(pair.Key, frozen);
            }

            var frozenEntries = frozenBuilder.ToFrozenDictionary(ItemKeyComparer.Ordinal);
            var frozenNames = names.ToFrozenSet(StringComparer.Ordinal);
            var metadata = new Fml17CatalogMetadata(
                schemaVersion,
                modpackName,
                modpackVersion,
                language,
                sourceKind,
                sourceFilename,
                sourceSha256,
                frozenEntries.Count,
                frozenNames.Count,
                ambiguousKeys);

            return new(
                Fml17CatalogLoadStatus.Loaded,
                sourcePath,
                new Fml17ItemCatalog(metadata, frozenEntries, frozenNames),
                null);
        }
    }

    internal Fml17ItemResolution Resolve(string registryName, short damage, bool hasNbt = false)
    {
        ArgumentNullException.ThrowIfNull(registryName);

        var key = new ItemKey(registryName, damage);
        if (!entries.TryGetValue(key, out CatalogEntry entry))
        {
            // Only ignore non-zero durability wear when damage > 0, not recipe wildcard 32767,
            // and the damage=0 entry carries authoritative durability=true evidence.
            if (damage > 0 && damage != WildcardDamage &&
                entries.TryGetValue(new ItemKey(registryName, 0), out CatalogEntry baseEntry) &&
                baseEntry.IsDurability)
            {
                if (hasNbt && baseEntry.NbtConflicts > 1)
                    return new(Fml17ItemResolutionStatus.AmbiguousNbt, null, baseEntry.PlainName, baseEntry.NbtConflicts, null, registryName, damage, null, true, null);
                string? durName = hasNbt
                    ? (baseEntry.NbtName ?? baseEntry.PlainName)
                    : (baseEntry.PlainConflicts <= 1 ? (baseEntry.PlainName ?? baseEntry.NbtName) : null);
                if (durName != null)
                    return new(Fml17ItemResolutionStatus.DurabilityMatch, durName, baseEntry.PlainName, 0, null, registryName, damage, null, hasNbt, null);
            }

            var missingStatus = knownNames.Contains(registryName)
                ? Fml17ItemResolutionStatus.UnknownDamage
                : Fml17ItemResolutionStatus.UnknownRegistryName;
            return new(missingStatus, null, null, 0, null, registryName, damage, null, hasNbt, null);
        }

        if (!hasNbt)
        {
            if (entry.PlainConflicts > 1)
                return new(Fml17ItemResolutionStatus.Ambiguous, null, null, entry.PlainConflicts, null, registryName, damage, null, false, null);
            if (entry.PlainName != null)
                return new(Fml17ItemResolutionStatus.Exact, entry.PlainName, entry.PlainName, 0, null, registryName, damage, null, false, null);
            return new(Fml17ItemResolutionStatus.NbtRequired, null, null, entry.NbtConflicts, null, registryName, damage, null, false, null);
        }

        if (entry.NbtConflicts > 1)
            return new(Fml17ItemResolutionStatus.AmbiguousNbt, null, entry.PlainName, entry.NbtConflicts, null, registryName, damage, null, true, null);
        if (entry.NbtName != null)
            return new(Fml17ItemResolutionStatus.NbtUnverified, entry.NbtName, entry.PlainName, 0, null, registryName, damage, null, true, null);
        if (entry.PlainConflicts > 1)
            return new(Fml17ItemResolutionStatus.Ambiguous, null, null, entry.PlainConflicts, null, registryName, damage, null, true, null);
        if (entry.PlainName != null)
            return new(Fml17ItemResolutionStatus.BaseNameWithNbt, entry.PlainName, entry.PlainName, 0, null, registryName, damage, null, true, null);
        return new(Fml17ItemResolutionStatus.AmbiguousNbt, null, null, 0, null, registryName, damage, null, true, null);
    }

    internal static Fml17ItemResolution ResolveStack(
        Fml17ItemStack stack,
        Fml17Registry? registry,
        Fml17ItemCatalog? catalog)
    {
        ArgumentNullException.ThrowIfNull(stack);

        bool hasNbt = stack.Tags != null;
        int? nbtKeys = stack.Tags?.Count;

        if (registry == null)
            return new(Fml17ItemResolutionStatus.NoRegistry, null, null, 0, stack.Id, null, stack.Damage, stack.Count, hasNbt, nbtKeys);

        if (!registry.Items.TryGetName(stack.Id, out string? registryName))
            return new(Fml17ItemResolutionStatus.UnknownItemId, null, null, 0, stack.Id, null, stack.Damage, stack.Count, hasNbt, nbtKeys);

        if (catalog == null)
            return new(Fml17ItemResolutionStatus.NoCatalog, null, null, 0, stack.Id, registryName, stack.Damage, stack.Count, hasNbt, nbtKeys);

        Fml17ItemResolution resolved = catalog.Resolve(registryName, stack.Damage, hasNbt);
        return resolved with { ItemId = stack.Id, Count = stack.Count, NbtKeyCount = nbtKeys };
    }

    internal static string SanitizeDisplayText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        string stripped = AnsiEscapeRegex().Replace(raw, string.Empty);
        stripped = MinecraftFormatRegex().Replace(stripped, string.Empty);

        var sb = new StringBuilder(Math.Min(stripped.Length, MaxDisplayNameLength));
        bool pendingSpace = false;

        foreach (char ch in stripped)
        {
            if (ch == '§')
                continue;
            if (ch is '\r' or '\n' or '\t' or ' ')
            {
                if (sb.Length > 0)
                    pendingSpace = true;
                continue;
            }
            if (char.IsControl(ch) || IsBidiControl(ch))
                continue;

            if (pendingSpace)
            {
                if (sb.Length < MaxDisplayNameLength)
                    sb.Append(' ');
                pendingSpace = false;
            }

            if (sb.Length >= MaxDisplayNameLength)
                break;

            sb.Append(ch);
        }

        return sb.ToString().TrimEnd();
    }

    internal static string FormatStatusLabel(Fml17ItemResolution resolution)
    {
        return resolution.Status switch
        {
            Fml17ItemResolutionStatus.Exact => resolution.DisplayName ?? "?",
            Fml17ItemResolutionStatus.DurabilityMatch => resolution.HasNbt
                ? string.Format(Translations.forge_catalog_label_durability_nbt, resolution.DisplayName ?? "?")
                : string.Format(Translations.forge_catalog_label_durability, resolution.DisplayName ?? "?"),
            Fml17ItemResolutionStatus.BaseNameWithNbt =>
                string.Format(Translations.forge_catalog_label_base_nbt, resolution.DisplayName ?? "?"),
            Fml17ItemResolutionStatus.NbtUnverified =>
                string.Format(Translations.forge_catalog_label_nbt_unverified, resolution.DisplayName ?? "?"),
            Fml17ItemResolutionStatus.Ambiguous =>
                string.Format(Translations.forge_catalog_label_ambiguous, resolution.ConflictCount),
            Fml17ItemResolutionStatus.AmbiguousNbt => resolution.BaseDisplayName != null
                ? string.Format(Translations.forge_catalog_label_ambiguous_nbt_base, resolution.BaseDisplayName, resolution.ConflictCount)
                : string.Format(Translations.forge_catalog_label_ambiguous_nbt, resolution.ConflictCount),
            Fml17ItemResolutionStatus.NbtRequired => Translations.forge_catalog_label_nbt_required,
            Fml17ItemResolutionStatus.UnknownDamage => Translations.forge_catalog_label_unknown_damage,
            Fml17ItemResolutionStatus.UnknownRegistryName => Translations.forge_catalog_label_unknown_registry,
            Fml17ItemResolutionStatus.UnknownItemId => Translations.forge_catalog_label_unknown_id,
            Fml17ItemResolutionStatus.NoRegistry => Translations.forge_catalog_label_no_registry,
            _ => "?"
        };
    }

    internal static string FormatLoadSummary(Fml17CatalogLoadResult loadResult)
    {
        return loadResult.Status switch
        {
            Fml17CatalogLoadStatus.NotConfigured => Translations.forge_catalog_not_configured,
            Fml17CatalogLoadStatus.Loaded when loadResult.Catalog is { } cat =>
                string.Format(Translations.forge_catalog_loaded,
                    cat.EntryCount,
                    cat.DistinctRegistryNameCount,
                    cat.Metadata.ModpackName,
                    cat.Metadata.ModpackVersion,
                    cat.Metadata.Language),
            _ => string.Format(Translations.forge_catalog_load_failed,
                loadResult.Status,
                SanitizeDisplayText(loadResult.Path ?? string.Empty),
                SanitizeDisplayText(loadResult.ErrorDetail ?? string.Empty))
        };
    }

    internal static int RunOfflineLookup(string[] args, TextWriter output)
    {
        string? catalogPath = null;
        string? registryName = null;
        short damage = 0;
        bool hasNbt = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.StartsWith("--catalog=", StringComparison.Ordinal))
                catalogPath = arg["--catalog=".Length..];
            else if (arg == "--catalog" && i + 1 < args.Length)
                catalogPath = args[++i];
            else if (arg.StartsWith("--name=", StringComparison.Ordinal))
                registryName = arg["--name=".Length..];
            else if (arg == "--name" && i + 1 < args.Length)
                registryName = args[++i];
            else if (arg.StartsWith("--damage=", StringComparison.Ordinal))
            {
                if (!short.TryParse(arg["--damage=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out damage))
                {
                    output.WriteLine(Translations.forge_catalog_lookup_usage);
                    return 2;
                }
            }
            else if (arg == "--damage" && i + 1 < args.Length)
            {
                if (!short.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out damage))
                {
                    output.WriteLine(Translations.forge_catalog_lookup_usage);
                    return 2;
                }
            }
            else if (arg == "--nbt")
                hasNbt = true;
            else
            {
                output.WriteLine(Translations.forge_catalog_lookup_usage);
                return 2;
            }
        }

        if (string.IsNullOrEmpty(registryName))
        {
            output.WriteLine(Translations.forge_catalog_lookup_usage);
            return 2;
        }

        var loadResult = Load(catalogPath);
        output.WriteLine(FormatLoadSummary(loadResult));
        if (loadResult.Catalog == null)
            return loadResult.Status == Fml17CatalogLoadStatus.NotConfigured ? 2 : 1;

        var resolution = loadResult.Catalog.Resolve(registryName, damage, hasNbt);
        output.WriteLine(string.Format(
            Translations.forge_catalog_lookup_result,
            resolution.Status,
            FormatStatusLabel(resolution),
            JsonEncodedText.Encode(registryName),
            damage,
            hasNbt ? "true" : "false"));
        return 0;
    }

    private static bool IsValidRegistryName([NotNullWhen(true)] string? name)
    {
        // FML 1.7.10 allows internal ASCII spaces in mod registry names (e.g. "Natura:Rare Tree").
        if (string.IsNullOrEmpty(name) || name.Length > MaxRegistryNameLength || name[0] == ' ' || name[^1] == ' ')
            return false;
        foreach (char ch in name)
        {
            if (ch < 0x20 || ch == 0x7F || (ch >= 0x80 && ch <= 0x9F) || IsBidiControl(ch))
                return false;
        }
        return true;
    }

    private static bool IsBidiControl(char ch) =>
        ch is '\u061C' or '\u200E' or '\u200F'
            or (>= '\u202A' and <= '\u202E')
            or (>= '\u2066' and <= '\u2069');

    private static bool TryGetStringProperty(JsonElement obj, string propertyName, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind != JsonValueKind.String)
            return false;
        value = el.GetString();
        return value != null;
    }

    private static bool TryGetInt32Property(JsonElement obj, string propertyName, out int value)
    {
        value = 0;
        return obj.TryGetProperty(propertyName, out JsonElement el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out value);
    }

    private static string ReadNestedString(JsonElement root, string section, string propertyName)
    {
        if (!root.TryGetProperty(section, out JsonElement sec) || sec.ValueKind != JsonValueKind.Object)
            return string.Empty;
        if (!TryGetStringProperty(sec, propertyName, out string? value))
            return string.Empty;
        return SanitizeDisplayText(value);
    }

    [GeneratedRegex(@"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])")]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"§[0-9a-fk-orA-FK-OR]")]
    private static partial Regex MinecraftFormatRegex();
}
