using System;
using Brigadier.NET;
using Brigadier.NET.Builder;
using MinecraftClient.CommandHandler;
using MinecraftClient.Mapping;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Commands;

public sealed class FmlMove : Command
{
    public override string CmdName => "fmlmove";
    public override string CmdUsage => "fmlmove [status | plan <x> <y> <z> | to <x> <y> <z> | go <x> <y> <z> | rel <dx> <dy> <dz> | stop]";
    public override string CmdDesc => Translations.cmd_fmlmove_desc;

    public override void RegisterCommand(CommandDispatcher<CmdResult> dispatcher)
    {
        dispatcher.Register(l => l.Literal("help")
            .Then(l => l.Literal(CmdName).Executes(r => r.Source.SetAndReturn(GetCmdDescTranslated()))));

        dispatcher.Register(l => l.Literal(CmdName)
            .Executes(r => Status(r.Source, CmdResult.currentHandler))
            .Then(l => l.Literal("status").Executes(r => Status(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("stop").Executes(r => Stop(r.Source, CmdResult.currentHandler)))
            .Then(l => l.Literal("plan")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => PlanOrMove(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z"),
                                relative: false,
                                execute: false))))))
            .Then(l => l.Literal("to")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => PlanOrMove(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z"),
                                relative: false,
                                execute: true))))))
            .Then(l => l.Literal("go")
                .Then(l => l.Argument("x", Arguments.Integer())
                    .Then(l => l.Argument("y", Arguments.Integer())
                        .Then(l => l.Argument("z", Arguments.Integer())
                            .Executes(r => GoLongRange(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "x"),
                                Arguments.GetInteger(r, "y"),
                                Arguments.GetInteger(r, "z")))))))
            .Then(l => l.Literal("rel")
                .Then(l => l.Argument("dx", Arguments.Integer())
                    .Then(l => l.Argument("dy", Arguments.Integer())
                        .Then(l => l.Argument("dz", Arguments.Integer())
                            .Executes(r => PlanOrMove(
                                r.Source,
                                CmdResult.currentHandler,
                                Arguments.GetInteger(r, "dx"),
                                Arguments.GetInteger(r, "dy"),
                                Arguments.GetInteger(r, "dz"),
                                relative: true,
                                execute: true)))))));
    }

    internal static int Status(CmdResult result, McClient? client)
    {
        if (client?.ForgeWorld == null || client.ForgeMovement == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_world_disabled);

        Fml17MovementSnapshot snap = client.ForgeMovement.Snapshot();
        if (!snap.HasPosition)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_no_position);

        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlmove_status_perf,
            snap.Status,
            client.ForgeActionsEnabled ? "enabled" : "disabled",
            snap.X,
            snap.FeetY,
            snap.Z,
            snap.RemainingSteps,
            snap.TotalSteps,
            snap.RubberbandCount,
            snap.HopsCompleted,
            snap.TotalDistanceWalked,
            snap.RemainingGoalDistance,
            snap.LastProjectMs,
            snap.LastAStarMs,
            snap.TotalPlanMs,
            client.GetHealth(),
            snap.LastReason));
    }

    internal static int Stop(CmdResult result, McClient? client)
    {
        if (client?.ForgeMovement == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_world_disabled);

        client.ForgeMovement.Stop("user_stop");
        return result.SetAndReturn(Translations.cmd_fmlmove_stopped);
    }

    internal static int GoLongRange(CmdResult result, McClient? client, int x, int y, int z)
    {
        if (client?.ForgeWorld == null || client.ForgeMovement == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_world_disabled);

        if (!client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_actions_disabled);

        if (!client.ForgeMovement.TryStartLongRange(client.ForgeWorld, client.ForgeRegistry, new Location(x, y, z), out var hop, out string reason))
        {
            return result.SetAndReturn(
                CmdResult.Status.Fail,
                string.Format(Translations.cmd_fmlmove_plan_fail, reason, x, y, z));
        }

        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlmove_go_started,
            x, y, z,
            hop.GoalFeet.X,
            hop.GoalFeet.Y,
            hop.GoalFeet.Z,
            hop.Steps.Length,
            hop.ProjectMs,
            hop.AStarMs));
    }

    internal static int PlanOrMove(
        CmdResult result,
        McClient? client,
        int x,
        int y,
        int z,
        bool relative,
        bool execute)
    {
        if (client?.ForgeWorld == null || client.ForgeMovement == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_world_disabled);

        if (execute && !client.ForgeActionsEnabled)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_actions_disabled);

        Fml17Inventory.Position? pos = client.ForgeMovement.CurrentPosition ?? client.ForgeWorld.LastPosition;
        if (pos == null)
            return result.SetAndReturn(CmdResult.Status.Fail, Translations.cmd_fmlmove_no_position);

        Location startFeet = new(pos.Location.X, pos.Location.Y - Fml17Movement.EyeHeight, pos.Location.Z);
        Location goalBlock = relative
            ? new Location(Math.Floor(startFeet.X) + x, Math.Floor(startFeet.Y) + y, Math.Floor(startFeet.Z) + z)
            : new Location(x, y, z);

        Fml17PathPlan plan = Fml17Movement.PlanPath(
            client.ForgeWorld,
            client.ForgeRegistry,
            startFeet,
            goalBlock,
            pos.Yaw,
            pos.Pitch);

        if (!plan.Success)
        {
            return result.SetAndReturn(
                CmdResult.Status.Fail,
                string.Format(Translations.cmd_fmlmove_plan_fail, plan.Reason, goalBlock.X, goalBlock.Y, goalBlock.Z));
        }

        if (!execute)
        {
            return result.SetAndReturn(string.Format(
                Translations.cmd_fmlmove_plan_ok,
                plan.StartFeet.X,
                plan.StartFeet.Y,
                plan.StartFeet.Z,
                plan.GoalFeet.X,
                plan.GoalFeet.Y,
                plan.GoalFeet.Z,
                plan.Waypoints.Length,
                plan.Steps.Length));
        }

        if (!client.ForgeMovement.TryStartPlan(plan, out string startReason))
        {
            return result.SetAndReturn(
                CmdResult.Status.Fail,
                string.Format(Translations.cmd_fmlmove_plan_fail, startReason, goalBlock.X, goalBlock.Y, goalBlock.Z));
        }

        return result.SetAndReturn(string.Format(
            Translations.cmd_fmlmove_started,
            plan.GoalFeet.X,
            plan.GoalFeet.Y,
            plan.GoalFeet.Z,
            plan.Waypoints.Length,
            plan.Steps.Length));
    }
}
