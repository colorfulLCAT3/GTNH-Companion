using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MinecraftClient.Protocol.Handlers.Forge;

/// <summary>Local one-use approval for GTNHLib 0.11.60. Never execute a chat component's suggested command.</summary>
internal sealed record Fml17TeamInvite(string Sender, string Team)
{
    internal const string Translation = "gtnhlib.chat.teams.message.received_invite";
    private sealed record Approval(string Host, int Port, string Player, string Inviter, string Team);

    internal static Fml17TeamInvite? Parse(string raw)
    {
        if (raw.Length > 4096 || !raw.Contains(Translation, StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("translate", out var key) || !key.ValueEquals(Translation) ||
                !root.TryGetProperty("with", out var a) || a.ValueKind != JsonValueKind.Array ||
                a.GetArrayLength() != 4) return null;
            string? sender = Plain(a[0]), team = Plain(a[1]);
            return sender != null && team != null ? new(sender, team) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    private static string? Plain(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return element.GetString();
        if (element.ValueKind == JsonValueKind.Object && !element.TryGetProperty("extra", out _) &&
            element.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            return text.GetString();
        return null;
    }

    internal string? Claim(string? tokenPath, string server, int port, string player)
    {
        if (string.IsNullOrEmpty(tokenPath)) return null;
        string path = Path.ChangeExtension(tokenPath, ".invite.json");
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 1024) return null;
            var grant = JsonSerializer.Deserialize<Approval>(File.ReadAllText(path));
            if (grant == null || grant.Host != server || grant.Port != port || grant.Player != player ||
                grant.Inviter != Sender || grant.Team != Team ||
                !Regex.IsMatch(grant.Inviter, @"\A[A-Za-z0-9_]{1,16}\z") ||
                grant.Team != grant.Inviter + "'s Team") return null;
            // Atomic consume before queueing. Fail closed on races, stale receipts and I/O errors.
            File.Move(path, path + ".used", overwrite: false);
            return "/gtnhteam accept \"" + grant.Team + "\"";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
