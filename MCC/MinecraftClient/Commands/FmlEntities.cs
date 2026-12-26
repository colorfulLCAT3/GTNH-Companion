using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlEntities : Command
{
    public override string CmdName => "fmlentities";
    public override string CmdUsage => "fmlentities [players | items | mobs | near [radius]]";
    public override string CmdDesc => Translations.cmd_fmlentities_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));
        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => Query(
                r.Source,
                CmdResult.currentHandler?.ForgeEntities,
                CmdResult.currentHandler?.ForgeRegistry,
                CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                filter: null,
                maxRadius: 32))
            .Then(l => l.Literal("players").Executes(r => Query(
                r.Source,
                CmdResult.currentHandler?.ForgeEntities,
                CmdResult.currentHandler?.ForgeRegistry,
                CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                filter: Fml17EntityKind.Player,
                maxRadius: 128)))
            .Then(l => l.Literal("items").Executes(r => Query(
                r.Source,
                CmdResult.currentHandler?.ForgeEntities,
                CmdResult.currentHandler?.ForgeRegistry,
                CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                filter: Fml17EntityKind.Item,
                maxRadius: 64)))
            .Then(l => l.Literal("mobs").Executes(r => Query(
                r.Source,
                CmdResult.currentHandler?.ForgeEntities,
                CmdResult.currentHandler?.ForgeRegistry,
                CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                filter: Fml17EntityKind.Mob,
                maxRadius: 48)))
            .Then(l => l.Literal("near")
                .Executes(r => Query(
                    r.Source,
                    CmdResult.currentHandler?.ForgeEntities,
                    CmdResult.currentHandler?.ForgeRegistry,
                    CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                    filter: null,
                    maxRadius: 16))
                .Then(l => l.Argument("radius", Arguments.Integer(1, 128))
                    .Executes(r => Query(
                        r.Source,
                        CmdResult.currentHandler?.ForgeEntities,
                        CmdResult.currentHandler?.ForgeRegistry,
                        CmdResult.currentHandler?.ForgeItemCatalog?.Catalog,
                        filter: null,
                        maxRadius: Arguments.GetInteger(r, "radius"))))));
    }

    internal static int Query(
        CmdResult result,
        Fml17Entities? tracker,
        Fml17Registry? registry,
        Fml17ItemCatalog? catalog,
        Fml17EntityKind? filter,
        int maxRadius)
    {
        if (tracker == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlentities_disabled);

        var all = tracker.Snapshot();
        int players = all.Count(e => e.Kind == Fml17EntityKind.Player);
        int mobs = all.Count(e => e.Kind == Fml17EntityKind.Mob);
        int items = all.Count(e => e.Kind == Fml17EntityKind.Item);
        int objects = all.Count(e => e.Kind == Fml17EntityKind.Object);

        var sb = new StringBuilder().AppendFormat(
            Translations.cmd_fmlentities_summary,
            all.Length,
            players,
            mobs,
            items,
            objects,
            tracker.InvalidPacketCount);

        var pos = tracker.LastPosition;
        double px = pos?.Location.X ?? 0;
        double py = pos != null ? pos.Location.Y - 1.62f : 0;
        double pz = pos?.Location.Z ?? 0;

        var filtered = all
            .Where(e => filter == null || e.Kind == filter.Value)
            .Select(e =>
            {
                double dist = pos != null
                    ? Math.Sqrt((e.X - px) * (e.X - px) + (e.Y - py) * (e.Y - py) + (e.Z - pz) * (e.Z - pz))
                    : double.NaN;
                return (Entity: e, Dist: dist);
            })
            .Where(pair => pos == null || pair.Dist <= maxRadius)
            .OrderBy(pair => double.IsNaN(pair.Dist) ? pair.Entity.EntityId : pair.Dist)
            .Take(15)
            .ToArray();

        if (filtered.Length == 0)
        {
            sb.AppendLine().Append(Translations.cmd_fmlentities_none);
            return result.SetAndReturn(sb.ToString());
        }

        foreach (var (entity, dist) in filtered)
        {
            string distText = double.IsNaN(dist) ? "?m" : $"{dist:F1}m";
            sb.AppendLine().AppendFormat(
                Translations.cmd_fmlentities_entry,
                entity.Kind.ToString().ToLowerInvariant(),
                distText,
                FormatEntityDetail(entity, registry, catalog),
                entity.EntityId);
        }

        return result.SetAndReturn(sb.ToString());
    }

    private static string FormatEntityDetail(Fml17Entity entity, Fml17Registry? registry, Fml17ItemCatalog? catalog)
    {
        switch (entity.Kind)
        {
            case Fml17EntityKind.Player:
                return string.IsNullOrEmpty(entity.Name) ? "player" : entity.Name;

            case Fml17EntityKind.Mob:
            {
                string label = string.IsNullOrEmpty(entity.Name) ? Fml17Entities.GetMobLabel(entity.TypeId) : entity.Name;
                return entity.Health.HasValue ? $"{label} (hp={entity.Health.Value:F1})" : label;
            }

            case Fml17EntityKind.Item:
            {
                if (entity.DroppedItem is not { } stack)
                    return "item (pending metadata)";
                if (catalog != null)
                {
                    var resolved = Fml17ItemCatalog.ResolveStack(stack, registry, catalog);
                    string reg = resolved.RegistryName != null ? JsonEncodedText.Encode(resolved.RegistryName).ToString() : "?";
                    string name = Fml17ItemCatalog.FormatStatusLabel(resolved);
                    return $"{name} [{reg}] x{stack.Count} (dmg={stack.Damage})";
                }
                string rawName = registry != null && registry.Items.TryGetName(stack.Id, out string? n)
                    ? JsonEncodedText.Encode(n).ToString()
                    : "?";
                return $"{rawName} x{stack.Count} (id={stack.Id}, dmg={stack.Damage})";
            }

            default:
                return $"obj#{entity.TypeId}";
        }
    }
}
