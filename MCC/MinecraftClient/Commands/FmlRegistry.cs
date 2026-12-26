using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlRegistry : Command
{
    public override string CmdName => "fmlregistry";
    public override string CmdUsage => "fmlregistry [block|item <id|name> | find <text>]";
    public override string CmdDesc => Translations.cmd_fmlregistry_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));
        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => Query(r.Source, CmdResult.currentHandler?.ForgeRegistry))
            .Then(l => l.Literal("block").Then(l => l.Argument("key", Arguments.GreedyString())
                .Executes(r => Query(r.Source, CmdResult.currentHandler?.ForgeRegistry, "block", Arguments.GetString(r, "key")))))
            .Then(l => l.Literal("item").Then(l => l.Argument("key", Arguments.GreedyString())
                .Executes(r => Query(r.Source, CmdResult.currentHandler?.ForgeRegistry, "item", Arguments.GetString(r, "key")))))
            .Then(l => l.Literal("find").Then(l => l.Argument("text", Arguments.GreedyString())
                .Executes(r => Query(r.Source, CmdResult.currentHandler?.ForgeRegistry, "find", Arguments.GetString(r, "text"))))));
    }

    internal static int Query(CmdResult result, Fml17Registry? registry, string? kind = null, string key = "")
    {
        if (registry == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.forge_registry_unavailable);
        if (kind == null)
            return result.SetAndReturn(string.Format(Translations.forge_registry_summary,
                registry.Blocks.Count + registry.Items.Count, registry.Blocks.Count, registry.Items.Count));

        if (kind == "find")
        {
            const int limit = 8;
            var matches = registry.Blocks.Entries.Select(pair => ("block", pair.Key, pair.Value))
                .Concat(registry.Items.Entries.Select(pair => ("item", pair.Key, pair.Value)))
                .Where(entry => entry.Value.Contains(key, StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => entry.Value, StringComparer.Ordinal).ToArray();
            string rows = string.Join(Environment.NewLine, matches.Take(limit)
                .Select(entry => Format(entry.Item1, entry.Key, entry.Value)));
            return result.SetAndReturn(string.Format(Translations.cmd_fmlregistry_found,
                matches.Length, Math.Min(matches.Length, limit)) + (matches.Length == 0 ? "" : Environment.NewLine + rows));
        }

        var index = kind == "block" ? registry.Blocks : registry.Items;
        if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
        {
            if (index.TryGetName(id, out string? name))
                return result.SetAndReturn(Format(kind, id, name));
        }
        else if (index.TryGetId(key, out id))
            return result.SetAndReturn(Format(kind, id, key));
        return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlregistry_missing);
    }

    // Registry names come from the network. Escape terminal control and formatting characters.
    private static string Format(string kind, int id, string name) =>
        $"{kind} {id}  {JsonEncodedText.Encode(name)}";
}
