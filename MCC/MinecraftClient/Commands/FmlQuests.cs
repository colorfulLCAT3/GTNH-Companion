using System.Linq;
using System.Text;
using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlQuests : Command
{
    public override string CmdName => "fmlquests";
    public override string CmdUsage => "fmlquests [status | party | invites | join [partyId] | sync]";
    public override string CmdDesc => Translations.cmd_fmlquests_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));

        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => Status(r.Source, CmdResult.currentHandler))
            .Then(l => l.Literal("status").Executes(r => Status(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("party").Executes(r => Party(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("invites").Executes(r => Invites(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("sync").Executes(r => RequestSync(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("join")
                .Executes(r => AcceptInvite(r.Source, CmdResult.currentHandler, partyId: null))
                .Then(l => l.Argument("partyId", Arguments.Integer(0, int.MaxValue))
                    .Executes(r => AcceptInvite(r.Source, CmdResult.currentHandler, Arguments.GetInteger(r, "partyId"))))));
    }

    internal static int Status(CmdResult result, McClient? client)
    {
        if (client?.ForgeQuests == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlquests_disabled);

        var snap = client.ForgeQuests.Snapshot();
        string partyText = snap.CurrentParty == null
            ? "none"
            : $"#{snap.CurrentParty.PartyId} \"{snap.CurrentParty.Name}\" ({snap.CurrentParty.Members.Length} members)";

        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlquests_status,
            snap.Synced ? "synced" : "waiting",
            snap.CompletedCount,
            snap.ClaimedCount,
            snap.InProgressCount,
            partyText,
            snap.PendingInvites.Length,
            snap.PacketsReceived,
            snap.InvalidPacketCount));
    }

    internal static int Party(CmdResult result, McClient? client)
    {
        if (client?.ForgeQuests == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlquests_disabled);

        var snap = client.ForgeQuests.Snapshot();
        if (snap.CurrentParty == null)
            return result.SetAndReturn(Translations.cmd_fmlquests_no_party);

        var sb = new StringBuilder();
        sb.AppendFormat(Translations.cmd_fmlquests_party_header, snap.CurrentParty.PartyId, snap.CurrentParty.Name, snap.CurrentParty.Members.Length);
        foreach (var m in snap.CurrentParty.Members)
            sb.AppendLine().AppendFormat("  {0} ({1}) [{2}]", m.Name ?? "?", m.Uuid, m.Status);
        return result.SetAndReturn(sb.ToString());
    }

    internal static int Invites(CmdResult result, McClient? client)
    {
        if (client?.ForgeQuests == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlquests_disabled);

        var snap = client.ForgeQuests.Snapshot();
        if (snap.PendingInvites.Length == 0)
            return result.SetAndReturn(Translations.cmd_fmlquests_no_invites);

        var sb = new StringBuilder();
        sb.AppendFormat(Translations.cmd_fmlquests_invites_header, snap.PendingInvites.Length);
        foreach (var inv in snap.PendingInvites)
            sb.AppendLine().AppendFormat("  Party #{0} ({1})", inv.PartyId, inv.PartyName ?? "unknown");
        return result.SetAndReturn(sb.ToString());
    }

    internal static int AcceptInvite(CmdResult result, McClient? client, int? partyId)
    {
        if (client?.ForgeQuests == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlquests_disabled);

        int targetId;
        if (partyId.HasValue)
        {
            targetId = partyId.Value;
        }
        else
        {
            var snap = client.ForgeQuests.Snapshot();
            if (snap.PendingInvites.Length == 0)
                return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlquests_no_invites);
            targetId = snap.PendingInvites[0].PartyId;
        }

        if (!client.TryAcceptForgeQuestInvite(targetId, out string error))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlquests_join_fail, error));

        return result.SetAndReturn(string.Format(Translations.cmd_fmlquests_join_sent, targetId));
    }

    internal static int RequestSync(CmdResult result, McClient? client)
    {
        if (client?.ForgeQuests == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlquests_disabled);

        if (!client.TryRequestForgeQuestSync(out string error))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlquests_sync_fail, error));

        return result.SetAndReturn(Translations.cmd_fmlquests_sync_sent);
    }
}
