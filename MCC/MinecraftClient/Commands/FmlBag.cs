using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlBag : Command
{
    public override string CmdName => "fmlbag";
    public override string CmdUsage => "fmlbag [where | drop <36-44>]";
    public override string CmdDesc => Translations.cmd_fmlbag_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));
        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => Query(
                r.Source,
                CmdResult.currentHandler?.ForgeInventory,
                CmdResult.currentHandler?.ForgeRegistry,
                CmdResult.currentHandler?.ForgeItemCatalog))
            .Then(l => l.Literal("where").Executes(r => Where(r.Source)))
            .Then(l => l.Literal("drop").Then(l => l.Argument("slot", Arguments.Integer(36, 44))
                .Executes(r => Drop(
                    r.Source,
                    CmdResult.currentHandler?.ForgeInventory,
                    Arguments.GetInteger(r, "slot"),
                    (slot, dropAll) => CmdResult.currentHandler?.DropForgeHotbarSlot(slot, dropAll) ?? false)))));
    }

    private static int Where(CmdResult result)
    {
        if (CmdResult.currentHandler?.ForgeInventory?.LastPosition is not { } position)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlbag_no_position);
        var loc = position.Location;
        return result.SetAndReturn(string.Format(Translations.cmd_fmlbag_position, position.Dimension, loc.X, loc.Y, loc.Z));
    }

    internal static int Drop(CmdResult result, Fml17Inventory? inventory, int slot, Func<int, bool, bool> sendDrop)
    {
        if (inventory == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlbag_disabled);
        if (inventory.Current is not { } snapshot)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlbag_waiting);
        if (slot is < 36 or > 44 || slot >= snapshot.Slots.Length)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlbag_drop_hotbar_only);
        if (snapshot.Slots[slot] is not { } item)
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlbag_drop_empty, slot));
        if (!sendDrop(slot, true))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlbag_drop_failed, slot));
        return result.SetAndReturn(string.Format(Translations.cmd_fmlbag_drop_sent, slot, item.Count));
    }

    internal static int Query(CmdResult result, Fml17Inventory? inventory, Fml17Registry? registry) =>
        Query(result, inventory, registry, null);

    internal static int Query(
        CmdResult result,
        Fml17Inventory? inventory,
        Fml17Registry? registry,
        Fml17CatalogLoadResult? catalogResult)
    {
        if (inventory == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlbag_disabled);
        if (inventory.Current is not { } snapshot)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlbag_waiting);

        var slots = snapshot.Slots;
        var text = new StringBuilder().AppendFormat(Translations.cmd_fmlbag_summary,
            snapshot.Revision, slots.Count(s => s != null), slots.Length);

        if (catalogResult is not null &&
            catalogResult.Status != Fml17CatalogLoadStatus.NotConfigured &&
            catalogResult.Status != Fml17CatalogLoadStatus.Loaded)
        {
            text.AppendLine().Append(Fml17ItemCatalog.FormatLoadSummary(catalogResult));
        }

        var catalog = catalogResult?.Catalog;
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i] is not { } item)
                continue;

            string nbtKeys = item.Tags?.Count.ToString() ?? "-";
            if (catalog != null)
            {
                var resolved = Fml17ItemCatalog.ResolveStack(item, registry, catalog);
                string regLabel = resolved.RegistryName != null
                    ? JsonEncodedText.Encode(resolved.RegistryName).ToString()
                    : "?";
                string displayLabel = Fml17ItemCatalog.FormatStatusLabel(resolved);
                text.AppendLine().AppendFormat(Translations.cmd_fmlbag_slot_named, i, displayLabel, regLabel,
                    item.Id, item.Count, item.Damage, nbtKeys);
            }
            else
            {
                string label = registry != null && registry.Items.TryGetName(item.Id, out string? name)
                    ? JsonEncodedText.Encode(name).ToString() : "?";
                text.AppendLine().AppendFormat(Translations.cmd_fmlbag_slot, i, label,
                    item.Id, item.Count, item.Damage, nbtKeys);
            }
        }
        return result.SetAndReturn(text.ToString());
    }
}
