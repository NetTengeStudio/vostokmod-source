using System;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Vehicles.Animation;

namespace Vostok.Intro;

// Keep the normal walking solver, floor contacts and snow. The director supplies
// intent on remote machines (including the locally controlled passenger), then
// biases the standing pull joints during a planted two-step turn.
internal static class IntroPerformance
{
    internal static float Duration(ushort id) => 1.08f + (id % 5)*.064f;

    internal static void Attach(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController),"UpdateStanding"),
            prefix: ModuleHost.Bind(typeof(IntroPerformance),nameof(BeforeStanding)),
            postfix: ModuleHost.Bind(typeof(IntroPerformance),nameof(AfterStanding)));
    }

    private readonly record struct Pose(IntroStride Actor, float Time);

    private static void BeforeStanding(HumanoidAnimController __instance, out Pose __state)
    {
        __state = default;
        IntroStride[] actors;
        float time;
#if CLIENT
        if (!IntroDirectorServer.Authority)
        {
            if (IntroDirectorClient.ActiveState is not (IntroState.Disembark or IntroState.Handoff)) return;
            actors = IntroDirectorClient.Strides;
            time = IntroDirectorClient.LocalElapsed;
        }
        else
#endif
        {
            if (IntroDirectorServer.State is not (IntroState.Disembark or IntroState.Handoff)) return;
            actors = IntroDirectorServer.Strides;
            time = IntroDirectorServer.ElapsedSec;
        }
        if (actors == null || __instance.Character is not { IsDead:false, Removed:false } ch ||
            __instance.InWater || ch.IsRagdolled || HumanoidPoseDriver.IsDriven(ch)) return;
        foreach (var actor in actors)
        {
            if (actor.Id == 0 || actor.Id != ch.ID) continue;
            __state = new Pose(actor,time);
#if CLIENT
            if (!IntroDirectorServer.Authority)
            {
                __instance.TargetMovement = new Vector2(actor.Speed,0);
                __instance.Crouching = actor.Duck;
            }
#endif
            int facing = actor.Turning && time-actor.TurnStart < .42f*Duration(ch.ID) ? -actor.Facing : actor.Facing;
            __instance.TargetDir = facing > 0 ? Direction.Right : Direction.Left;
            return;
        }
    }

    private static float Pulse(float u) => u <= 0 || u >= 1 ? 0 : MathF.Sin(MathF.PI*u)*MathF.Sin(MathF.PI*u);

    private static void AfterStanding(HumanoidAnimController __instance, Pose __state)
    {
        var a = __state.Actor;
        if (a.Id == 0 || !__instance.OnGround || Math.Abs(a.Speed) > .12f) return;
        float u = a.Turning ? (__state.Time-a.TurnStart)/Duration(a.Id) : 2;
        float first = Pulse((u-.12f)/.46f), second = Pulse((u-.49f)/.45f);
        float sink = Pulse((u-.03f)/.9f);
        float breathe = MathF.Sin(__state.Time*(1.55f+.06f*(a.Id%7))+a.Id);
        float glance = Pulse(u/.45f) - .65f*Pulse((u-.45f)/.55f);
        float shift = a.Facing * (.077f*(second-first) + .018f*breathe);
        Offset(LimbType.Torso,shift,-.125f*sink+.013f*breathe);
        Offset(LimbType.Head,shift + a.Facing*(.088f*glance+.028f*breathe),-.15f*sink+.023f*breathe);
        if (u < 0 || u >= 1) return;
        var lead = a.Facing > 0 ? LimbType.RightFoot : LimbType.LeftFoot;
        Step(lead,first,a.Facing);
        Step(lead == LimbType.LeftFoot ? LimbType.RightFoot : LimbType.LeftFoot,second,-a.Facing);
        for (int i = 0; i < 2; i++)
        {
            var type = i == 0 ? LimbType.LeftHand : LimbType.RightHand;
            if (__instance.GetLimb(type) is not { Disabled:false, IsSevered:false } hand) continue;
            float side = type == LimbType.LeftHand ? 1 : -1;
            var target = __instance.GetColliderBottom() + new Vector2(.20f*side*glance+.075f*a.Facing,.77f+.21f*sink);
            __instance.MoveLimb(hand,target,4f*sink);
        }

        void Offset(LimbType type, float x, float y)
        {
            if (__instance.GetLimb(type) is { Disabled:false, IsSevered:false } limb)
                limb.PullJointWorldAnchorB += new Vector2(x,y);
        }
        void Step(LimbType type, float lift, int sign)
        {
            if (lift <= 0 || __instance.GetLimb(type) is not { Disabled:false, IsSevered:false } foot) return;
            var target = __instance.GetColliderBottom() + new Vector2(sign*.19f,.17f);
            __instance.MoveLimb(foot,target,1.8f*lift*__instance.CurrentGroundedParams.FootMoveStrength);
        }
    }
}
