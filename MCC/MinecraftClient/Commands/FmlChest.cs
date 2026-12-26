using System;
using System.Text;
using System.Text.Json;
using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlChest : Command
{
    public override string CmdName => "fmlchest";
    public override string CmdUsage => "fmlchest [status | list | goto [radius] | open <x> <y> <z> | open-near [radius] | put <slot 9-44> | take <containerSlot> | close]";
    public override string CmdDesc => Translations.cmd_fmlchest_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));

        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => Status(r.Source, CmdResult.currentHandler))
            .Then(l => l.Literal("status").Executes(r => Status(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("list").Executes(r => ListItems(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("close").Executes(r => Close(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("goto")
                .Executes(r => GotoNearestChest(r.Source, CmdResult.currentHandler, radius: 24))
                .Then(l => l.Argument("radius", Arguments.Integer(2, 32))
                    .Executes(r => GotoNearestChest(r.Source, CmdResult.currentHandler, Arguments.GetInteger(r, "radius")))))
            .Then(l => l.Literal("open")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => Open(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z")))))))
            .Then(l => l.Literal("open-near")
                .Executes(r => OpenNear(r.Source, CmdResult.currentHandler, radius: 4))
                .Then(l => l.Argument("radius", Arguments.Integer(1, 5))
                    .Executes(r => OpenNear(r.Source, CmdResult.currentHandler, Arguments.GetInteger(r, "radius")))))
            .Then(l => l.Literal("put")
                .Then(l => l.Argument("slot", Arguments.Integer(9, 44))
                    .Executes(r => PutFromPlayerSlot(r.Source, CmdResult.currentHandler, Arguments.GetInteger(r, "slot")))))
            .Then(l => l.Literal("take")
                .Then(l => l.Argument("slot", Arguments.Integer(0, 255))
                    .Executes(r => TakeFromContainerSlot(r.Source, CmdResult.currentHandler, Arguments.GetInteger(r, "slot"))))));
    }

    internal static int Status(CmdResult result, McClient? client)
    {
        if (client?.ForgeContainer == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlchest_disabled);

        Fml17ContainerSnapshot snap = client.ForgeContainer.Snapshot();
        if (!snap.IsOpen)
            return result.SetAndReturn(string.Format(Translations.cmd_fmlchest_closed, snap.InvalidPacketCount));

        int nonEmpty = 0;
        int limit = Math.Min(snap.ContainerSlotCount > 0 ? snap.ContainerSlotCount : snap.Slots.Length, snap.Slots.Length);
        for (int i = 0; i < limit; i++)
        {
            if (snap.Slots[i] != null)
                nonEmpty++;
        }

        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlchest_open_status,
            snap.WindowId,
            snap.InventoryType,
            snap.Title,
            nonEmpty,
            snap.ContainerSlotCount,
            snap.Slots.Length,
            snap.Revision,
            $"{(snap.LastTransactionAccepted ? "ok" : "resynced")}#{snap.TransactionCount}(act={snap.LastActionId})",
            snap.InvalidPacketCount));
    }

    internal static int ListItems(CmdResult result, McClient? client)
    {
        if (client?.ForgeContainer == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlchest_disabled);

        Fml17ContainerSnapshot snap = client.ForgeContainer.Snapshot();
        if (!snap.IsOpen)
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlchest_closed, snap.InvalidPacketCount));

        var registry = client.ForgeRegistry;
        var catalog = client.ForgeItemCatalog?.Catalog;
        int limit = Math.Min(snap.ContainerSlotCount > 0 ? snap.ContainerSlotCount : snap.Slots.Length, snap.Slots.Length);

        var sb = new StringBuilder();
        sb.AppendFormat(Translations.cmd_fmlchest_list_header, snap.WindowId, snap.Title, limit);
        int shown = 0;
        for (int i = 0; i < limit; i++)
        {
            if (snap.Slots[i] is not { } item)
                continue;
            shown++;
            sb.AppendLine();
            sb.AppendFormat("  Slot {0}: {1}", i, FormatItem(item, registry, catalog));
        }

        if (shown == 0)
            sb.AppendLine().Append(Translations.cmd_fmlchest_empty);

        return result.SetAndReturn(sb.ToString());
    }

    internal static int GotoNearestChest(CmdResult result, McClient? client, int radius)
    {
        if (client?.ForgeWorld == null || client.ForgeMovement == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_world_disabled);
        if (!client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_actions_disabled);

        var pos = client.ForgeMovement.CurrentPosition ?? client.ForgeWorld.LastPosition;
        if (pos == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_no_position);

        double feetY = pos.Location.Y - Fml17Movement.EyeHeight;
        var matches = client.ForgeWorld.FindNearestBlocks(
            client.ForgeRegistry, pos.Location.X, feetY, pos.Location.Z, "chest", radius, maxResults: 8);
        if (matches.Length == 0)
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlchest_none_nearby, radius));

        var chest = matches[0];
        if (!client.ForgeMovement.TryStartApproachBlock(
            client.ForgeWorld, client.ForgeRegistry, new Location(chest.X, chest.Y, chest.Z), approachRadius: 2, out var plan, out string reason))
        {
            return result.SetAndReturn(
                CmdResult.Status.Fail,
                string.Format(Translations.cmd_fmlmove_plan_fail, reason, chest.X, chest.Y, chest.Z));
        }

        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlchest_goto_started,
            chest.BlockName,
            chest.X, chest.Y, chest.Z,
            chest.Distance,
            plan.GoalFeet.X, plan.GoalFeet.Y, plan.GoalFeet.Z,
            plan.Steps.Length));
    }

    internal static int Open(CmdResult result, McClient? client, int x, int y, int z)
    {
        if (client == null || !client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_actions_disabled);

        if (!client.TryInteractForgeBlock(x, y, z, out byte face, out string error))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlchest_open_fail, error));

        return result.SetAndReturn(string.Format(Translations.cmd_fmlchest_open_sent, x, y, z, face));
    }

    internal static int OpenNear(CmdResult result, McClient? client, int radius)
    {
        if (client?.ForgeWorld == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_world_disabled);
        if (!client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_actions_disabled);

        var pos = client.ForgeMovement?.CurrentPosition ?? client.ForgeWorld.LastPosition;
        if (pos == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_no_position);

        var matches = client.ForgeWorld.FindNearestBlocks(
            client.ForgeRegistry, pos.Location.X, pos.Location.Y, pos.Location.Z, "chest", radius, maxResults: 4);
        if (matches.Length == 0)
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlchest_none_nearby, radius));

        var chest = matches[0];
        return Open(result, client, chest.X, chest.Y, chest.Z);
    }

    internal static int PutFromPlayerSlot(CmdResult result, McClient? client, int playerSlot)
    {
        if (client == null || !client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_actions_disabled);

        if (!client.TryShiftClickForgeContainerFromPlayer(playerSlot, out short mappedSlot, out short actionId, out string error))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlchest_click_fail, error));

        return result.SetAndReturn(string.Format(Translations.cmd_fmlchest_put_sent, playerSlot, mappedSlot, actionId));
    }

    internal static int TakeFromContainerSlot(CmdResult result, McClient? client, int containerSlot)
    {
        if (client == null || !client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_actions_disabled);

        if (!client.TryShiftClickForgeContainerSlot((short)containerSlot, out short actionId, out string error))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlchest_click_fail, error));

        return result.SetAndReturn(string.Format(Translations.cmd_fmlchest_take_sent, containerSlot, actionId));
    }

    internal static int Close(CmdResult result, McClient? client)
    {
        if (client == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlchest_disabled);

        if (!client.TryCloseForgeContainer(out byte winId))
            return result.SetAndReturn(Translations.cmd_fmlchest_already_closed);

        return result.SetAndReturn(string.Format(Translations.cmd_fmlchest_close_sent, winId));
    }

    private static string FormatItem(Fml17ItemStack item, Fml17Registry? registry, Fml17ItemCatalog? catalog)
    {
        string nbtText = item.Tags == null ? "-" : item.Tags.Count.ToString();
        if (catalog != null)
        {
            var res = Fml17ItemCatalog.ResolveStack(item, registry, catalog);
            string regLabel = res.RegistryName != null ? JsonEncodedText.Encode(res.RegistryName).ToString() : "?";
            string displayLabel = Fml17ItemCatalog.FormatStatusLabel(res);
            return $"{displayLabel} [{regLabel}] (id={item.Id}, count={item.Count}, damage={item.Damage}, NBT keys={nbtText})";
        }
        string? regName = registry != null && registry.Items.TryGetName(item.Id, out var r) ? r : null;
        return $"{JsonEncodedText.Encode(regName ?? "unknown")} (id={item.Id}, count={item.Count}, damage={item.Damage}, NBT keys={nbtText})";
    }
}
