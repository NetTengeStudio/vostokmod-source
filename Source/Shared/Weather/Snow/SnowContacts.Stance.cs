using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Weather.Snow;

internal static partial class SnowContacts
{
    private static Action<HumanoidAnimController, Limb, Vector2, float, float, float> footIK;

    internal static void InstallStance(Harmony harmony)
    {
        var standing = AccessTools.Method(typeof(HumanoidAnimController), "UpdateStanding", Type.EmptyTypes);
        if (standing == null) { ModLog.Warning("snow stance unavailable"); return; }
        harmony.Patch(standing, transpiler: new HarmonyMethod(typeof(SnowContacts), nameof(AdaptStanding)));
    }

    private static IEnumerable<CodeInstruction> AdaptStanding(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var move = AccessTools.Method(typeof(Ragdoll), nameof(Ragdoll.MoveLimb), [typeof(Limb), typeof(Vector2), typeof(float), typeof(bool)]);
        var bend = AccessTools.Method(typeof(HumanoidAnimController), "FootIK", [typeof(Limb), typeof(Vector2), typeof(float), typeof(float), typeof(float)]);
        var bottom = AccessTools.Method(typeof(Ragdoll), nameof(Ragdoll.GetColliderBottom), Type.EmptyTypes);
        if (move == null || bend == null || bottom == null ||
            code.FindAll(c => c.Calls(move)).Count != 2 || code.FindAll(c => c.Calls(bend)).Count != 3 ||
            code.FindAll(c => c.Calls(bottom)).Count != 1)
        {
            ModLog.Warning("snow stance skipped for unknown standing animation");
            return code;
        }
        footIK = bend.CreateDelegate<Action<HumanoidAnimController, Limb, Vector2, float, float, float>>();
        foreach (var instruction in code)
        {
            string target = instruction.Calls(move) ? nameof(MoveBoot) :
                instruction.Calls(bend) ? nameof(BendBoot) : instruction.Calls(bottom) ? nameof(StanceOrigin) : null;
            if (target == null) continue;
            instruction.opcode = System.Reflection.Emit.OpCodes.Call;
            instruction.operand = AccessTools.Method(typeof(SnowContacts), target);
        }
        return code;
    }

    private static bool Standing(HumanoidAnimController anim) =>
        WeatherService.Active && SnowRuntime.Ready && WeatherService.Config.SnowSupport &&
        anim.OnGround && anim.Stairs == null && !anim.SimplePhysicsEnabled &&
        anim.Character is { Removed: false } c && !ExemptCharacter(c, anim) && !Prone(c, anim);

    private readonly record struct SupportPatch(float Base, float Height, float Slope, float Tread, float Width, SnowStrata Material)
    {
        internal bool Valid => Width > 0;
    }

    internal static void PublishStances(SnowField field)
    {
        if (!WeatherService.Config.SnowSupport) return;
        IReadOnlyList<Character> people = Character.CharacterList;
        for (int i = 0; i < people.Count; i++)
        {
            Character c = people[i];
            ref var st = ref CollectionsMarshal.GetValueRefOrNullRef(characters, c);
            if (Unsafe.IsNullRef(ref st)) continue;
            st.HasOrigin = false;
            SolvePatch(field, ref st.Left);
            SolvePatch(field, ref st.Right);
        }
    }

    private static void SolvePatch(SnowField field, ref FootTrack foot)
    {
        foot.Patch = default;
        if (!foot.Valid || !foot.OnGround || foot.Chain < 0 || foot.HBack <= SnowContactModel.DustingDepth) return;
        bool predicted = !WeatherService.Authority;
        int id = field.ContactColumn(foot.Sole, .22f, predicted);
        if (id < 0 || field.Topology.Nodes[id].ChainId != foot.Chain) return;
        ref readonly var n = ref field.Topology.Nodes[id];
        ref readonly var chain = ref field.Topology.Chains[foot.Chain];
        float length = foot.Toe.X - foot.Heel.X;
        if (!(length > 0)) return;
        int lo = id, hi = id;
        while (lo > chain.NodeStart && field.Topology.Nodes[lo - 1].X >= foot.Heel.X && field.Supported(lo - 1)) lo--;
        while (hi + 1 < chain.NodeStart + chain.NodeCount && field.Topology.Nodes[hi + 1].X <= foot.Toe.X && field.Supported(hi + 1)) hi++;
        float w = 0, x = 0, y = 0, xx = 0, xy = 0;
        float bed = n.GroundAt(foot.Sole.X);
        for (int j = lo; j <= hi; j++)
        {
            ref readonly var sample = ref field.Topology.Nodes[j];
            float dx = sample.X - foot.Sole.X;
            float dy = sample.GroundY - bed + field.BearingDepth(j);
            float weight = sample.ArcWidth * MathF.Max(0, 1 - 4 * dx * dx / (length * length));
            w += weight;
            x += weight * dx;
            y += weight * dy;
            xx += weight * dx * dx;
            xy += weight * dx * dy;
        }
        if (!(w > 0)) return;
        float det = w * xx - x * x;
        float slope = det > 1e-10f ? (w * xy - x * y) / det : n.Slope;
        slope = Math.Clamp(slope, -.70f, .70f);
        float centre = MathF.Max(0, (y - slope * x) / w);
        float height = bed + MathF.Max(0, centre - .5f * length * MathF.Abs(slope));
        float width = Math.Clamp(.44f * length, .08f, .145f);
        var snow = field.Strata(id, predicted);
        foot.Patch = new SupportPatch(bed, height, slope, field.VisualTread(id), width, snow);
        foot.BearingY = bed + field.BearingDepth(id);
        foot.HBack = field.VisualBack(id) * n.InvNormalY;
        foot.HTread = field.VisualTread(id) * n.InvNormalY;
        foot.HFront = field.FrontDepth(id);
        foot.Sinkage = Math.Clamp(bed + foot.HBack - foot.Sole.Y, 0, foot.HBack);
        foot.Footing = new SnowFooting(foot.HBack, snow.Packing, snow.Powder * n.InvNormalY, foot.Sinkage);
        if (foot.NormalForce > 0 && foot.Area > 0)
            foot.ShearForce = -MathF.Sign(foot.LastVelocity.X) * snow.Shear(foot.NormalForce / foot.Area,
                MathF.Abs(foot.Support.SlipDisplacement)) * foot.Area;
    }

    private static Vector2 StanceOrigin(HumanoidAnimController anim)
    {
        Vector2 bottom = anim.GetColliderBottom();
        if (!Standing(anim)) return bottom;
        ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(characters, anim.Character);
        if (Unsafe.IsNullRef(ref state)) return bottom;
        state.Left.Solved = state.Right.Solved = state.HasOrigin = false;
        Vector2 offset = (anim.Character.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame;
        float upm = WeatherService.UnitsPerMetre;
        Vector2 centre = (ConvertUnits.ToDisplayUnits(bottom) + offset) / upm;
        float normal = 0, level = 0;
        for (int k = 0; k < 2; k++)
        {
            ref readonly var foot = ref (k == 0 ? ref state.Left : ref state.Right);
            ref readonly var surface = ref foot.Patch;
            if (!surface.Valid || MathF.Abs(centre.X - foot.Sole.X) > .85f || MathF.Abs(centre.Y - foot.Sole.Y) > .5f) continue;
            state.HasOrigin = true;
            if (!(foot.NormalForce > 0)) continue;
            float support = surface.Height + (centre.X - foot.Sole.X) * surface.Slope;
            level += (support - centre.Y) * foot.NormalForce;
            normal += foot.NormalForce;
        }
        float targetLift = normal > 0 ? Math.Clamp(level / normal, -.055f, .055f) : 0f;
        state.SmoothLift += (targetLift - state.SmoothLift) * 0.18f;
        bottom.Y += ConvertUnits.ToSimUnits(upm * state.SmoothLift);
        state.Origin = bottom;
        return bottom;
    }

    private static void MoveBoot(HumanoidAnimController anim, Limb limb, Vector2 target, float strength, bool fromCenter)
    {
        if (Standing(anim) && !limb.Disabled && !limb.IsSevered)
        {
            ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(characters, anim.Character);
            if (!Unsafe.IsNullRef(ref state) && state.HasOrigin)
            {
                ref var foot = ref (limb.type == LimbType.LeftFoot ? ref state.Left : ref state.Right);
                if (foot.Patch.Valid)
                    target = Plant(anim, limb, ref foot, state.Origin, target, fromCenter);
            }
        }
        anim.MoveLimb(limb, target, strength, fromCenter);
    }

    private static Vector2 Plant(HumanoidAnimController anim, Limb limb, ref FootTrack foot,
        Vector2 origin, Vector2 target, bool fromCenter)
    {
        float scale = ConvertUnits.ToSimUnits(WeatherService.UnitsPerMetre);
        Vector2 offset = ConvertUnits.ToSimUnits((anim.Character.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame);
        Vector2 sole = new Vector2(foot.Sole.X, foot.Sole.Y) * scale - offset;
        if (Vector2.DistanceSquared(sole, limb.SimPosition) > .09f * scale * scale) return target;
        ref readonly var surface = ref foot.Patch;
        Vector2 anchor = fromCenter ? limb.SimPosition : limb.PullJointWorldAnchorA;
        float lift = MathF.Max(0, (target.Y - origin.Y) / scale);
        float plant = 1 - SmoothStep(0, surface.Width, lift);
        float support = anchor.Y + (surface.Height - foot.Sole.Y) * scale;
        float bed = anchor.Y + (surface.Base - foot.Sole.Y) * scale;
        float recovery = MathF.Max(0, (support - anchor.Y) / scale);
        float wing = MathF.Max(plant, SmoothStep(.01f, surface.Width, recovery)) * 0.65f;
        target.Y = MathF.Max(bed, target.Y + (support + lift * scale - target.Y) * wing);
        if (foot.Locked)
        {
            float reach = MathF.Abs((origin.X + offset.X) / scale - foot.AnchorX);
            float length = MathF.Max(.14f, foot.Toe.X - foot.Heel.X);
            bool walking = anim.Collider != null && MathF.Abs(anim.Collider.LinearVelocity.X) > .20f;
            float hold = plant * (1 - SmoothStep(length * .45f, length * (walking ? 1.05f : 1.35f), reach)) * (walking ? .42f : .65f);
            float grip = surface.Material.Shear(foot.NormalForce / MathF.Max(.001f, foot.Area), length) * foot.Area;
            float slide = Math.Clamp(MathF.Abs(foot.ShearForce) / MathF.Max(.001f, grip), 0, 1);
            float goal = anchor.X + (foot.AnchorX - foot.Sole.X) * scale;
            float delta = Math.Clamp((goal - target.X) * hold * (1 - slide), -.14f * scale, .14f * scale);
            target.X += delta;
            if (hold <= .02f) foot.Locked = false;
        }
        foot.Target = target;
        foot.Tilt = MathF.Atan(surface.Slope) * plant;
        foot.Solved = true;
        return target;
    }

    private static void BendBoot(HumanoidAnimController anim, Limb limb, Vector2 target, float leg, float foot, float angle)
    {
        if (!limb.Disabled && Standing(anim))
        {
            ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(characters, anim.Character);
            if (!Unsafe.IsNullRef(ref state))
            {
                ref var contact = ref (limb.type == LimbType.LeftFoot ? ref state.Left : ref state.Right);
                if (contact.Solved)
                {
                    target = contact.Target;
                    angle -= contact.Tilt * anim.Dir;
                    contact.Solved = false;
                }
            }
        }
        footIK(anim, limb, target, leg, foot, angle);
    }
}
