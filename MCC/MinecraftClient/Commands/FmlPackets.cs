using System.Text;
using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlPackets : Command
{
    public override string CmdName => "fmlpackets";
    public override string CmdUsage => "fmlpackets [unknown | clear]";
    public override string CmdDesc => Translations.cmd_fmlpackets_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));

        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => ShowUnknown(r.Source, CmdResult.currentHandler))
            .Then(l => l.Literal("unknown").Executes(r => ShowUnknown(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("clear").Executes(r => Clear(r.Source, CmdResult.currentHandler))));
    }

    internal static int ShowUnknown(CmdResult result, McClient? client)
    {
        if (client?.ForgePacketRecorder == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlpackets_disabled);

        var (channels, dropped) = client.ForgePacketRecorder.Snapshot();
        if (channels.Length == 0)
            return result.SetAndReturn(Translations.cmd_fmlpackets_empty);

        var sb = new StringBuilder();
        sb.AppendFormat(Translations.cmd_fmlpackets_header, channels.Length, dropped);
        foreach (var ch in channels)
        {
            int sampleLen = ch.Samples.Length > 0 ? ch.Samples[^1].TotalBytes : 0;
            sb.AppendLine().AppendFormat(
                "  {0} [{1}] hits={2}, samples={3}, lastBytes={4}",
                ch.Channel, ch.Kind, ch.HitCount, ch.Samples.Length, sampleLen);
        }
        return result.SetAndReturn(sb.ToString());
    }

    internal static int Clear(CmdResult result, McClient? client)
    {
        if (client?.ForgePacketRecorder == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlpackets_disabled);

        client.ForgePacketRecorder.Reset();
        return result.SetAndReturn(Translations.cmd_fmlpackets_cleared);
    }
}
