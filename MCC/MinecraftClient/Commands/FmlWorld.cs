using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlWorld : Command
{
    public override string CmdName => "fmlworld";
    public override string CmdUsage => "fmlworld [at <x> <y> <z> | near [radius] | find <query> [radius]]";
    public override string CmdDesc => Translations.cmd_fmlworld_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));
        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => Summary(
                r.Source,
                CmdResult.currentHandler?.ForgeWorld,
                CmdResult.currentHandler?.ForgeRegistry,
                CmdResult.currentHandler?.ForgeItemCatalog?.Catalog))
            .Then(l => l.Literal("at")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => At(
                                r.Source,
                                CmdResult.currentHandler?.ForgeWorld,
                                CmdResult.currentHandler?.ForgeRegistry,
                                CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z")))))))
            .Then(l => l.Literal("near")
                .Executes(r => Near(
                    r.Source,
                    CmdResult.currentHandler?.ForgeWorld,
                    CmdResult.currentHandler?.ForgeRegistry,
                    CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                    radius: 2))
                .Then(l => l.Argument("radius", Arguments.Integer(1, 4))
                    .Executes(r => Near(
                        r.Source,
                        CmdResult.currentHandler?.ForgeWorld,
                        CmdResult.currentHandler?.ForgeRegistry,
                        CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                        Arguments.GetInteger(r, "radius")))))
            .Then(l => l.Literal("find")
                .Then(l => l.Argument("query", Arguments.Word())
                    .Executes(r => Find(
                        r.Source,
                        CmdResult.currentHandler?.ForgeWorld,
                        CmdResult.currentHandler?.ForgeRegistry,
                        Arguments.GetString(r, "query"),
                        radius: 24))
                    .Then(l => l.Argument("radius", Arguments.Integer(1, 32))
                        .Executes(r => Find(
                            r.Source,
                            CmdResult.currentHandler?.ForgeWorld,
                            CmdResult.currentHandler?.ForgeRegistry,
                            Arguments.GetString(r, "query"),
                            Arguments.GetInteger(r, "radius")))))));
    }

    internal static int Summary(CmdResult result, Fml17World? world, Fml17Registry? registry, Fml17ItemCatalog? catalog)
    {
        if (world == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlworld_disabled);

        var sb = new StringBuilder().AppendFormat(
            Translations.cmd_fmlworld_summary,
            world.LoadedChunkCount,
            world.ChunkDataPacketCount,
            world.BulkChunkPacketCount,
            world.BlockChangePacketCount,
            world.MultiBlockChangePacketCount,
            world.InvalidPacketCount);

        string[] managers = world.SeenManagers;
        if (managers.Length > 0)
            sb.AppendLine().AppendFormat(Translations.cmd_fmlworld_managers, string.Join(", ", managers));

        if (world.LastPosition is { } pos)
        {
            int fx = (int)Math.Floor(pos.Location.X);
            int fy = (int)Math.Floor(pos.Location.Y - 1.62f);
            int fz = (int)Math.Floor(pos.Location.Z);
            AppendLayer(sb, "under", world, registry, catalog, fx, fy - 1, fz);
            AppendLayer(sb, "feet", world, registry, catalog, fx, fy, fz);
        }

        return result.SetAndReturn(sb.ToString());
    }

    internal static int At(
        CmdResult result,
        Fml17World? world,
        Fml17Registry? registry,
        Fml17ItemCatalog? catalog,
        int x,
        int y,
        int z)
    {
        if (world == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlworld_disabled);
        if (!world.TryGetBlock(x, y, z, out Fml17BlockState block))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlworld_unloaded, x, y, z));

        return result.SetAndReturn(FormatBlockAt(x, y, z, block, registry, catalog));
    }

    internal static int Near(
        CmdResult result,
        Fml17World? world,
        Fml17Registry? registry,
        Fml17ItemCatalog? catalog,
        int radius)
    {
        if (world == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlworld_disabled);
        if (world.LastPosition is not { } pos)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlworld_no_position);

        int fx = (int)Math.Floor(pos.Location.X);
        int fy = (int)Math.Floor(pos.Location.Y - 1.62f);
        int fz = (int)Math.Floor(pos.Location.Z);

        var sb = new StringBuilder().AppendFormat(Translations.cmd_fmlworld_feet_header, pos.Dimension, radius);
        AppendLayer(sb, "under", world, registry, catalog, fx, fy - 1, fz);
        AppendLayer(sb, "feet", world, registry, catalog, fx, fy, fz);
        AppendLayer(sb, "head", world, registry, catalog, fx, fy + 1, fz);

        var counts = new Dictionary<Fml17BlockState, int>();
        for (int dy = -radius; dy <= radius; dy++)
        {
            for (int dz = -radius; dz <= radius; dz++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (!world.TryGetBlock(fx + dx, fy + dy, fz + dz, out var state) || state.BlockId == 0)
                        continue;
                    counts[state] = counts.GetValueOrDefault(state) + 1;
                }
            }
        }

        if (counts.Count == 0)
        {
            sb.AppendLine().Append(Translations.cmd_fmlworld_near_empty);
        }
        else
        {
            foreach (var pair in counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key.BlockId).Take(12))
            {
                sb.AppendLine().AppendFormat(
                    Translations.cmd_fmlworld_near_entry,
                    pair.Value,
                    FormatBlockInline(pair.Key, registry, catalog));
            }
        }

        return result.SetAndReturn(sb.ToString());
    }

    private static void AppendLayer(
        StringBuilder sb,
        string label,
        Fml17World world,
        Fml17Registry? registry,
        Fml17ItemCatalog? catalog,
        int x,
        int y,
        int z)
    {
        string text = world.TryGetBlock(x, y, z, out var block)
            ? FormatBlockInline(block, registry, catalog)
            : "unloaded";
        sb.AppendLine().AppendFormat(Translations.cmd_fmlworld_layer, label, text);
    }

    internal static int Find(CmdResult result, Fml17World? world, Fml17Registry? registry, string query, int radius)
    {
        if (world == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlworld_disabled);
        if (world.LastPosition is not { } pos)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlworld_no_position);

        double feetY = pos.Location.Y - Fml17Movement.EyeHeight;
        var matches = world.FindNearestBlocks(registry, pos.Location.X, feetY, pos.Location.Z, query, radius, maxResults: 12);
        if (matches.Length == 0)
            return result.SetAndReturn(string.Format(Translations.cmd_fmlworld_find_none, query, radius));

        var sb = new StringBuilder().AppendFormat(Translations.cmd_fmlworld_find_header, query, radius, matches.Length);
        foreach (var m in matches)
        {
            string extra = Fml17Movement.IsInteractiveWoodenDoor(m.BlockName)
                ? (Fml17Movement.IsDoorOpen(world, m.X, m.Y, m.Z, m.State) ? " [open]" : " [closed]")
                : string.Empty;
            sb.AppendLine();
            sb.AppendFormat("  {0,5:F1}m  ({1}, {2}, {3})  {4} (id={5}, meta={6}){7}",
                m.Distance, m.X, m.Y, m.Z, m.BlockName, m.State.BlockId, m.State.Metadata, extra);
        }
        return result.SetAndReturn(sb.ToString());
    }

    private static string FormatBlockAt(
        int x,
        int y,
        int z,
        Fml17BlockState block,
        Fml17Registry? registry,
        Fml17ItemCatalog? catalog)
    {
        string regName = ResolveBlockRegistryName(block.BlockId, registry);
        string? displayName = TryResolveDisplayName(block, registry, catalog);
        return displayName != null
            ? string.Format(Translations.cmd_fmlworld_block_named, x, y, z, displayName, regName, block.BlockId, block.Metadata)
            : string.Format(Translations.cmd_fmlworld_block, x, y, z, regName, block.BlockId, block.Metadata);
    }

    private static string FormatBlockInline(Fml17BlockState block, Fml17Registry? registry, Fml17ItemCatalog? catalog)
    {
        string regName = ResolveBlockRegistryName(block.BlockId, registry);
        string? displayName = TryResolveDisplayName(block, registry, catalog);
        return displayName != null
            ? $"{displayName} [{regName}] (id={block.BlockId}, meta={block.Metadata})"
            : $"{regName} (id={block.BlockId}, meta={block.Metadata})";
    }

    private static string ResolveBlockRegistryName(int blockId, Fml17Registry? registry)
    {
        if (registry != null && registry.Blocks.TryGetName(blockId, out string? name))
            return JsonEncodedText.Encode(name).ToString();
        return "?";
    }

    private static string? TryResolveDisplayName(Fml17BlockState block, Fml17Registry? registry, Fml17ItemCatalog? catalog)
    {
        if (catalog == null || registry == null || block.Metadata > short.MaxValue)
            return null;
        if (!registry.Blocks.TryGetName(block.BlockId, out string? name))
            return null;
        var resolved = catalog.Resolve(name, (short)block.Metadata, hasNbt: false);
        return resolved.Status == Fml17ItemResolutionStatus.Exact ? resolved.DisplayName : null;
    }
}
