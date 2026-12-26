using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlBlock : Command
{
    public override string CmdName => "fmlblock";
    public override string CmdUsage => "fmlblock [status | use <x> <y> <z> | place <x> <y> <z> [slot 36-44] | break <x> <y> <z> [ms] [slot 36-44] | break-force <x> <y> <z> [ms] [slot 36-44] | stop]";
    public override string CmdDesc => Translations.cmd_fmlblock_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));

        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => Status(r.Source, CmdResult.currentHandler))
            .Then(l => l.Literal("status").Executes(r => Status(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("stop").Executes(r => Stop(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("use")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => Use(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z")))))))
            .Then(l => l.Literal("place")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => Place(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z"),
                                slot: 36))
                            .Then(l => l.Argument("slot", Arguments.Integer(36, 44))
                                .Executes(r => Place(
                                    r.Source,
                                    CmdResult.currentHandler,
                                    Arguments.GetInteger(r, "x"),
                                    Arguments.GetInteger(r, "y"),
                                    Arguments.GetInteger(r, "z"),
                                    Arguments.GetInteger(r, "slot"))))))))
            .Then(l => l.Literal("break")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => Break(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z"),
                                durationMs: Fml17BlockActions.DefaultDigDurationMs,
                                slot: null,
                                force: false))
                            .Then(l => l.Argument("ms", Arguments.Integer(Fml17BlockActions.MinDigDurationMs, Fml17BlockActions.MaxDigDurationMs))
                                .Executes(r => Break(
                                    r.Source,
                                    CmdResult.currentHandler,
                                    Arguments.GetInteger(r, "x"),
                                    Arguments.GetInteger(r, "y"),
                                    Arguments.GetInteger(r, "z"),
                                    Arguments.GetInteger(r, "ms"),
                                    slot: null,
                                    force: false))
                                .Then(l => l.Argument("slot", Arguments.Integer(36, 44))
                                    .Executes(r => Break(
                                        r.Source,
                                        CmdResult.currentHandler,
                                        Arguments.GetInteger(r, "x"),
                                        Arguments.GetInteger(r, "y"),
                                        Arguments.GetInteger(r, "z"),
                                        Arguments.GetInteger(r, "ms"),
                                        Arguments.GetInteger(r, "slot"),
                                        force: false))))))))
            .Then(l => l.Literal("break-force")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => Break(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z"),
                                durationMs: Fml17BlockActions.DefaultDigDurationMs,
                                slot: null,
                                force: true))
                            .Then(l => l.Argument("ms", Arguments.Integer(Fml17BlockActions.MinDigDurationMs, Fml17BlockActions.MaxDigDurationMs))
                                .Executes(r => Break(
                                    r.Source,
                                    CmdResult.currentHandler,
                                    Arguments.GetInteger(r, "x"),
                                    Arguments.GetInteger(r, "y"),
                                    Arguments.GetInteger(r, "z"),
                                    Arguments.GetInteger(r, "ms"),
                                    slot: null,
                                    force: true))
                                .Then(l => l.Argument("slot", Arguments.Integer(36, 44))
                                    .Executes(r => Break(
                                        r.Source,
                                        CmdResult.currentHandler,
                                        Arguments.GetInteger(r, "x"),
                                        Arguments.GetInteger(r, "y"),
                                        Arguments.GetInteger(r, "z"),
                                        Arguments.GetInteger(r, "ms"),
                                        Arguments.GetInteger(r, "slot"),
                                        force: true)))))))));
    }

    internal static int Status(CmdResult result, McClient? client)
    {
        if (client?.ForgeBlockActions == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_not_ready);

        Fml17BlockActionSnapshot snap = client.ForgeBlockActions.Snapshot();
        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlblock_status,
            client.ForgeActionsEnabled ? "enabled" : "disabled",
            snap.Kind,
            snap.State,
            snap.X,
            snap.Y,
            snap.Z,
            snap.TicksRemaining,
            snap.Detail));
    }

    internal static int Use(CmdResult result, McClient? client, int x, int y, int z)
    {
        if (client == null || !client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_actions_disabled);

        if (!client.TryInteractForgeBlock(x, y, z, out byte face, out string error))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlblock_use_fail, error));

        return result.SetAndReturn(string.Format(Translations.cmd_fmlblock_use_sent, x, y, z, face));
    }

    internal static int Place(CmdResult result, McClient? client, int x, int y, int z, int slot)
    {
        if (client == null || !client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_actions_disabled);

        if (!client.TryPlaceForgeBlock(x, y, z, slot, out int sx, out int sy, out int sz, out byte face, out string error))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlblock_place_fail, error));

        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlblock_place_sent,
            x, y, z, sx, sy, sz, face, slot));
    }

    internal static int Break(CmdResult result, McClient? client, int x, int y, int z, int durationMs, int? slot, bool force)
    {
        if (client == null || !client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_actions_disabled);

        if (!client.TryStartBreakForgeBlock(x, y, z, durationMs, slot, force, out byte face, out string error))
            return result.SetAndReturn(CmdResult.Status.Fail, string.Format(Translations.cmd_fmlblock_break_fail, error));

        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlblock_break_started,
            x, y, z, face, durationMs));
    }

    internal static int Stop(CmdResult result, McClient? client)
    {
        if (client == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlblock_not_ready);

        if (client.TryCancelBreakForgeBlock(out int x, out int y, out int z))
            return result.SetAndReturn(string.Format(Translations.cmd_fmlblock_break_stopped, x, y, z));

        return result.SetAndReturn(Translations.cmd_fmlblock_break_none);
    }
}
