using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Weather.Snow;

internal static partial class SnowContacts
{
    internal enum BootPhase : byte { Airborne, Touchdown, Planted, LiftOff }

    internal struct BootSupport
    {
        internal BootPhase Phase;
        internal float SlipDisplacement;
        internal int Contacts, Prints;
        private float separation;
        internal readonly string Name => Phase switch
        {
            BootPhase.Touchdown => "Touchdown",
            BootPhase.Planted => "Planted",
            BootPhase.LiftOff => "LiftOff",
            _ => "Airborne"
        };

        internal bool Sample(bool loaded, float clearance, float slip, float dt)
        {
            if (!loaded)
            {
                separation += dt;
                if (clearance > .06f || separation >= .065f)
                {
                    SlipDisplacement = 0;
                    Phase = BootPhase.Airborne;
                }
                else if (Phase != BootPhase.Airborne) Phase = BootPhase.LiftOff;
                return false;
            }
            separation = 0;
            bool plant = Phase == BootPhase.Airborne;
            if (plant) Contacts++;
            Phase = plant ? BootPhase.Touchdown : BootPhase.Planted;
            if (SlipDisplacement * slip < 0) SlipDisplacement = 0;
            SlipDisplacement = Math.Clamp(SlipDisplacement + slip * dt, -.32f, .32f);
            return plant;
        }
    }

    // Physics history is independent of the animation's IK anchor. Losing
    // load for even one native step breaks sweep continuity.
    internal struct BootLoadHistory
    {
        internal SnowField Field;
        internal uint NativeStep;
        internal int Chain;
        internal Vec2 Heel, Toe;
    }

    private struct FootTrack
    {
        internal bool Valid, OnGround, Locked, Solved;
        internal int Chain;
#if CLIENT && VOSTOK_DIAG
        internal int DiagnosticNode;
#endif
        internal float AnchorX, Tilt;
        internal SupportPatch Patch;
        internal Vector2 Target;
        internal BootSupport Support;
        internal BootLoadHistory LoadHistory;
        internal float Area, NormalForce, ShearForce, StanceWeight, Sinkage, GroundY, BearingY, HBack, HTread, HFront;
        internal Vec2 Sole, Heel, Toe, LastVelocity;
        internal SnowFooting Footing;
    }

    internal struct LandingPulse
    {
        private float peak, free, impulseSpeed, remaining;
        private bool touching;

        internal void Approach(float descent)
        {
            if (!touching) peak = MathF.Max(peak, descent);
        }

        internal float Sample(bool supported, float descent, float dt, out bool landed)
        {
            landed = false;
            if (!supported)
            {
                free += dt;
                if (free >= .05f) touching = false;
                Approach(descent);
                remaining = 0;
                return 0;
            }
            if (!touching)
            {
                impulseSpeed = MathF.Max(peak, descent);
                landed = impulseSpeed >= .5f;
                remaining = landed ? SnowLocomotion.ArrestTime : 0;
            }
            touching = true;
            free = peak = 0;
            float fraction = MathF.Min(remaining, dt) / dt;
            remaining = MathF.Max(0, remaining - dt);
            return impulseSpeed * fraction;
        }
    }

    private struct CharacterState
    {
        internal FootTrack Left, Right;
        internal LandingPulse Landing;
        internal float AvgSinkage, Mass, BodyTravel, SmoothLift;
        internal Vector2 Origin;
        internal bool HasOrigin;
    }

    internal struct LimbPatch
    {
        internal int Limb, Node;
        internal Vec2 Sole, Heel, Toe, Velocity;
        internal float Length, Width, Area, NormalSpeed, Slip, Clearance, Immersion, Weight, Impulse;
        internal bool Boot;
    }

    private static readonly uint[] carried = new uint[ushort.MaxValue + 1];
    private static uint inventoryVisit;

    internal static void WarmUp()
    {
        if (boundWorld == null) ClearCharacters();
    }

    private static float Payload(Inventory inventory, uint visit)
    {
        if (inventory == null) return 0;
        float mass = 0;
        for (int slot = 0; slot < inventory.Capacity; ++slot)
        {
            if (inventory.GetItemsAt(slot) is not IReadOnlyList<Item> stack) continue;
            for (int k = 0; k < stack.Count; ++k)
            {
                Item item = stack[k];
                if (item == null || item.Removed || carried[item.ID] == visit) continue;
                carried[item.ID] = visit;
                if (item.body?.Mass is > 0 and var kg && float.IsFinite(kg)) mass += kg;
                var nested = item.OwnInventories;
                for (int j = 0; j < nested.Length; ++j) mass += Payload(nested[j], visit);
            }
        }
        return mass;
    }

    // Farseer sums 2D limb fixtures. Calibrate only the body against HumanDefaultRagdoll,
    // preserving relative limb/scale changes and the existing item load convention.
    internal static float SnowMassKg(float body, float gear) => body * (80f / 10.7582f) + gear;

    internal static float LoadedMass(Character c) => LoadedMass(c, out _);

    private static float LoadedMass(Character c, out float nativeMass)
    {
        if (++inventoryVisit == 0) { Array.Clear(carried); ++inventoryVisit; }
        float body = c.Mass, gear = Payload(c.Inventory, inventoryVisit);
        nativeMass = body + gear;
        return c.IsHuman ? SnowMassKg(body, gear) : nativeMass;
    }

    private static bool Driven(Character c) => WeatherService.Authority
#if CLIENT
        || ReferenceEquals(c, Character.Controlled)
#endif
        ;

    private static bool Prone(Character c, AnimController anim)
    {
        if (c.IsKnockedDownOrRagdolled || c.IsRagdolled || !c.CanMove || c.IsDead) return true;
        var torso = anim.GetLimb(LimbType.Torso);
        return torso?.body?.FarseerBody is { Enabled: true } body && MathF.Abs(MathF.Sin(body.Rotation)) > .85f;
    }

    internal static void ResolveGait(Character __instance, ref Vector2 __result)
    {
        Character c = __instance;
        if (c == null || c.Removed || !c.IsHumanoid || !WeatherService.Active || !SnowRuntime.Ready || !WeatherService.Config.SnowSupport ||
            !Driven(c) || MathF.Abs(__result.X) < .02f) return;
        var anim = c.AnimController;
        if (ExemptCharacter(c, anim) || !anim.OnGround || anim.Stairs != null || Prone(c, anim)) return;
        ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(characters, c);
        if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref state) || !(state.Mass > 0)) return;
        Vec2 local = WeatherMap.Local(WeatherService.FootPoint(c));
        bool crouching = anim is HumanoidAnimController { Crouching: true };
        float load = 0, mobility = 0;
        for (int k = 0; k < 2; k++)
        {
            ref readonly var foot = ref (k == 0 ? ref state.Left : ref state.Right);
            ref readonly var surface = ref foot.Patch;
            if (!surface.Valid || foot.NormalForce <= 0 || (local - foot.Sole).LengthSquared() >= .64f) continue;
            float rate = SnowLocomotion.Mobility(surface.Material, surface.Tread, surface.Width, state.Mass, __result.X,
                crouching, foot.NormalForce, foot.Area, foot.Support.SlipDisplacement, foot.Sinkage);
            mobility += rate * foot.NormalForce;
            load += foot.NormalForce;
        }
        if (load > 0) __result.X *= mobility / load;
    }

    private static Vector2 RelativeFrame(Character c) => (c.Submarine?.Velocity ?? Vector2.Zero) - WeatherMap.FrameVelocity;

    private static float LimbWidth(LimbType type, float length) => type switch
    {
        LimbType.Head => .19f,
        LimbType.Torso => .34f,
        LimbType.Waist => .30f,
        LimbType.LeftThigh or LimbType.RightThigh => .16f,
        LimbType.LeftLeg or LimbType.RightLeg => .12f,
        LimbType.LeftArm or LimbType.RightArm => .11f,
        LimbType.LeftForearm or LimbType.RightForearm or LimbType.LeftHand or LimbType.RightHand => .085f,
        LimbType.LeftFoot or LimbType.RightFoot => Math.Clamp(.44f * length, .08f, .145f),
        _ => 0
    };

    internal static int SelectLimbSupport(SnowField field, Vec2 sole, bool predicted, int limbChain,
        int bodySupportChain, float normalImpulse, float chainImpulse, out float impulse)
    {
        if (limbChain >= 0)
        {
            impulse = chainImpulse;
            return field.ContactColumn(sole, .16f, predicted, limbChain);
        }

        // A body-collider hint cannot replace a different support found under
        // this limb, nor turn its direct hard-bed impulse into a proxy impulse.
        impulse = normalImpulse;
        int local = field.ContactColumn(sole, .16f, predicted);
        if (local >= 0 || normalImpulse > 0f || bodySupportChain < 0) return local;
        return field.ContactColumn(sole, .16f, predicted, bodySupportChain);
    }

    private static bool Probe(SnowField field, Limb limb, Vector2 offset, Vector2 frameVelocity,
        float upm, bool predicted, bool prone, out LimbPatch patch, int bodySupportChain = -1)
    {
        patch = default;
        if (limb == null || limb.Removed || limb.IsSevered || limb.body?.FarseerBody is not { Enabled: true } body) return false;
        bool boot = limb.type is LimbType.LeftFoot or LimbType.RightFoot;
        if (!prone && !boot && limb.type is not (LimbType.LeftLeg or LimbType.RightLeg or LimbType.LeftThigh or LimbType.RightThigh))
            return false;
        if (!ReadBodySole(body, offset, upm, out Vec2 sole, out Vec2 heel, out Vec2 toe, out float span, boot)) return false;
        float width = LimbWidth(limb.type, span);
        if (!(width > 0)) return false;
        bool hasImpulse = contactForces.TryGetValue(body, out NativeImpulse hit);
        int id = SelectLimbSupport(field, sole, predicted, hasImpulse ? hit.Chain : -1,
            boot && !prone ? bodySupportChain : -1, hit.Normal, hit.ChainImpulse, out float normalImpulse);
        Vector2 contact = ConvertUnits.ToSimUnits(new Vector2(sole.X, sole.Y) * upm - offset);
        var units = new SnowUnits(ConvertUnits.ToDisplayUnits(1f), upm);
        Vector2 nativeVelocity = body.GetLinearVelocityFromWorldPoint(contact) + frameVelocity;
        Vec2 v = units.NativeVelocityToMetresPerSecond(new Vec2(nativeVelocity.X, nativeVelocity.Y));
        if (!float.IsFinite(v.X + v.Y)) return false;
        patch = new LimbPatch
        {
            Sole = sole, Heel = heel, Toe = toe, Length = span, Width = width, Boot = boot, Node = id,
            Clearance = float.PositiveInfinity, Velocity = new Vec2(v.X, v.Y), NormalSpeed = v.Y, Slip = v.X
        };
        if (id < 0) return boot;
        ref readonly var node = ref field.Topology.Nodes[id];
        float bottom = (sole.Y - node.GroundAt(sole.X)) * node.NormalY;
        float tread = predicted ? field.VisualTread(id) : field.HTread[id];
        patch.NormalSpeed = node.NormalX * v.X + node.NormalY * v.Y;
        patch.Slip = node.NormalY * v.X - node.NormalX * v.Y;
        patch.Clearance = bottom - tread;
        patch.Immersion = Math.Clamp(tread - bottom, 0, tread);
        patch.Area = width * span * node.InvNormalY * (boot ? .88f : .7853982f);
        patch.Impulse = normalImpulse;
        return true;
    }

    private static void ResistMotion(SnowField field, Character c, Vector2 offset, float upm, float dt, bool predicted)
    {
        AnimController anim = c.AnimController;
        Limb[] limbs = anim.Limbs;
        if (limbs == null || anim.SimplePhysicsEnabled || !(dt > 0)) return;
        bool prone = Prone(c, anim);
        Vector2 frame = RelativeFrame(c);
        float scale = ConvertUnits.ToDisplayUnits(1f) / upm;
        ref var state = ref CollectionsMarshal.GetValueRefOrAddDefault(characters, c, out _);
        if (anim.Collider?.FarseerBody is { Enabled: true } collider)
            state.Landing.Approach(-(collider.LinearVelocity.Y + frame.Y) * scale);
        bool standingWalk = !prone && !c.IsKnockedDownOrRagdolled && c.CanMove && anim.InWater == false;
        for (int k = 0; k < limbs.Length; ++k)
        {
            Limb limb = limbs[k];
            if (standingWalk && limb.type is LimbType.LeftLeg or LimbType.RightLeg or LimbType.LeftThigh or LimbType.RightThigh)
                continue;
            if (!Probe(field, limb, offset, frame, upm, predicted, prone, out var patch) || patch.Node < 0) continue;
            Body body = limb.body.FarseerBody;
            if (body.BodyType != BodyType.Dynamic || !body.Awake || !(body.Mass > 0)) continue;
            if (prone && limb.type is LimbType.Waist or LimbType.Torso)
                state.Landing.Approach(-patch.NormalSpeed);
            float z = patch.Immersion;
            if (standingWalk && patch.Boot && z <= 0.03f) continue;
            ref readonly var n = ref field.Topology.Nodes[patch.Node];
            Vector2 normal = new(n.NormalX, n.NormalY), tangent = new(n.NormalY, -n.NormalX);
            Vector2 velocity = (body.LinearVelocity + frame) * scale;
            float slip = Vector2.Dot(tangent, velocity), lift = Vector2.Dot(normal, velocity);
            var snow = field.Strata(patch.Node, predicted);
            float drag = snow.Plowing(patch.Width, z, slip) * (standingWalk ? 0.35f : 1f);
            if (patch.Boot && !prone && patch.Clearance <= .00005f)
            {
                ref var track = ref (limb.type == LimbType.LeftFoot ? ref state.Left : ref state.Right);
                if (track.LastVelocity.X * slip >= 0) drag += MathF.Abs(track.ShearForce) * (standingWalk ? 0.35f : 1f);
            }
            float jt = SnowLocomotion.Resist(body.Mass, slip, drag, dt);
            float jn = !standingWalk && lift > 0 ? SnowLocomotion.Resist(body.Mass, lift, snow.Extraction(patch.Length, patch.Width, z), dt) : 0;
            if (jt != 0 || jn != 0) body.ApplyLinearImpulse((jt * tangent + jn * normal) / scale);
        }
    }

    private static void StepCharacter(SnowField field, Character c, ref CharacterState st, float dt, float upm, bool localOnly)
    {
        AnimController anim = c.AnimController;
        Limb[] limbs = anim.Limbs;
        if (limbs == null || anim.SimplePhysicsEnabled || anim.Stairs != null) { st = default; return; }
        bool prone = Prone(c, anim), driven = Driven(c) && SnowRuntime.Ready;
        bool crouched = anim is HumanoidAnimController { Crouching: true };
        Vector2 offset = (c.Submarine?.Position ?? Vector2.Zero) - WeatherMap.Frame;
        Vector2 frame = RelativeFrame(c);
        float scale = ConvertUnits.ToDisplayUnits(1f) / upm;
        float speed = (anim.Collider?.LinearVelocity.X + frame.X ?? 0) * scale;
        float down = MathF.Max(0, -(anim.Collider?.LinearVelocity.Y + frame.Y ?? 0) * scale);
        st.Mass = LoadedMass(c, out float nativeMass);
        if (!(st.Mass > 0 && float.IsFinite(st.Mass + speed + down))) { st = default; return; }
        float native = 0;
        int bodySupportChain = -1;
        if (anim.Collider?.FarseerBody is { Enabled: true } collider && contactForces.TryGetValue(collider, out var support))
        {
            bodySupportChain = support.Chain;
            float bodyImpulse = bodySupportChain >= 0 ? support.ChainImpulse : support.Normal;
            native = bodyImpulse * scale / MathF.Max(.1f, collider.Mass);
        }
        Span<LimbPatch> patches = stackalloc LimbPatch[32];
        int count = 0, main = -1;
        float area = 0, impulse = 0;
        bool left = false, right = false;
        for (int k = 0; k < limbs.Length && count < patches.Length; ++k)
        {
            Limb limb = limbs[k];
            if (!Probe(field, limb, offset, frame, upm, localOnly, prone, out var p, bodySupportChain)) continue;
            p.Limb = k;
            if (limb.type == LimbType.LeftFoot) left = true;
            if (limb.type == LimbType.RightFoot) right = true;
            if (WeighPatch(ref p, prone, crouched, anim.OnGround || native > 0, speed))
            {
                area += p.Weight * p.Area;
                impulse += p.Impulse * scale;
                if (p.Weight > 0 && (main < 0 || p.Weight * p.Area > patches[main].Weight * patches[main].Area))
                    main = count;
            }
            patches[count++] = p;
        }
        if (!prone && !crouched && left && right && area > 0)
        {
            float centre = (ConvertUnits.ToDisplayUnits(anim.GetColliderBottom().X) + offset.X) / upm;
            BalanceFeet(patches[..count], centre, area);
        }
        if (!left) st.Left = default;
        if (!right) st.Right = default;
        float hitSpeed = MathF.Max(native, impulse / nativeMass) - SnowMaterial.Gravity * dt;
        float landing = st.Landing.Sample(area > 0, MathF.Max(hitSpeed, down), dt, out bool arrived);
        float immersion = 0;
        for (int k = 0; k < count; ++k)
        {
            ref readonly var p = ref patches[k];
            Limb limb = limbs[p.Limb];
            float normalY = p.Node >= 0 ? field.Topology.Nodes[p.Node].NormalY : 1;
            float pressure = area > 0 ? SnowLocomotion.Load(st.Mass, normalY, landing, 1) * p.Weight / area : 0;
            if (p.Boot && !prone)
            {
                ref var foot = ref (limb.type == LimbType.LeftFoot ? ref st.Left : ref st.Right);
                Boot(field, c, limb, ref foot, in p, pressure, speed, landing, arrived, dt, localOnly, driven);
            }
            else if (pressure > 0)
            {
                float basePressure = st.Mass * SnowMaterial.Gravity * normalY * p.Weight / area;
                float pulse = MathF.Max(0, pressure - basePressure) * SnowLocomotion.ArrestTime;
                if (driven && !localOnly) field.StampProne(p.Sole, p.Length * .5f, basePressure, pulse, p.Slip, dt, false, false);
#if CLIENT
                if (k == main && prone)
                {
                    st.BodyTravel += MathF.Abs(p.Slip) * dt;
                    if (arrived || st.BodyTravel >= .24f)
                    {
                        EmitStep(field, in p, pressure * p.Area, landing, 1, dt, localOnly);
                        st.BodyTravel = 0;
                    }
                }
#endif
            }
            if (p.Weight > 0) immersion = MathF.Max(immersion, p.Immersion);
        }
        if (prone) st.Left = st.Right = default;
        else st.BodyTravel = 0;
        st.AvgSinkage += (immersion - st.AvgSinkage) * (1 - MathF.Exp(-dt * 14));
    }

    internal static void BalanceFeet(Span<LimbPatch> patches, float centre, float area)
    {
        int a = -1, b = -1;
        for (int i = 0; i < patches.Length; i++)
        {
            if (!patches[i].Boot || !(patches[i].Weight > 0)) continue;
            if (a < 0) a = i;
            else b = i;
        }
        if (b < 0) return;
        ref var first = ref patches[a];
        ref var second = ref patches[b];
        float span = second.Sole.X - first.Sole.X;
        float contact = first.Area * first.Weight / area;
        float moment = Math.Clamp((second.Sole.X - centre) * span / (span * span + .000001f), 0, 1);
        float leverage = span * span / (span * span + first.Length * second.Length);
        float firstLoad = contact + (moment - contact) * leverage;
        float impulse = first.Impulse + second.Impulse;
        if (impulse > 0) firstLoad = .5f * (firstLoad + first.Impulse / impulse);
        first.Weight = firstLoad * area / first.Area;
        second.Weight = (1 - firstLoad) * area / second.Area;
    }

    internal static bool WeighPatch(ref LimbPatch p, bool prone, bool crouched, bool supported, float speed)
    {
        p.Weight = 0;
        if (p.Node < 0 || !(prone || p.Impulse > 0 || supported && (p.Boot || crouched))) return false;
        // Smooth contact band (0.8..7.2 cm for standing boots) so calm walking feet reliably load
        // and imprint snow identically on DedicatedServer and Client despite minor IK phase differences.
        float reach = p.Boot && !prone ? .072f : .042f;
        float contact = 1f - SmoothStep(.008f, reach, p.Clearance);
        float load = 1 - SmoothStep(.14f, .62f, p.NormalSpeed);
        if (p.Impulse > 0) load = 1;
        p.Weight = contact * load;
        if (!prone && p.Boot && MathF.Abs(speed) > .3f)
            p.Weight *= 1 - .55f * SmoothStep(.75f, 2.6f, MathF.Abs(p.Slip));
        if (p.Weight < .03f) p.Weight = 0;
        return true;
    }

    internal static float StampBoot(SnowField field, in LimbPatch patch, float pressure, float down,
        float dt, bool predicted, float duration)
    {
        if (patch.Node < 0 || pressure <= 0f || patch.Clearance > .072f) return 0f;
        ProjectBoot(field, in patch, predicted, out var sole, out var heel, out var toe);
        return field.StampFootContinuous(sole, sole, heel, toe,
            pressure / SnowLocomotion.ReferencePressure, down, patch.Slip, dt, predicted, 0, duration);
    }

    private static void ProjectBoot(SnowField field, in LimbPatch patch, bool predicted,
        out Vec2 sole, out Vec2 heel, out Vec2 toe)
    {
        ref readonly var n = ref field.Topology.Nodes[patch.Node];
        // Seat grounded loaded boot plantar plane cleanly onto the snow surface along the local slope
        // so both DedicatedServer and Client engage SnowField.Indent consistently without violating
        // strict airborne contact causality inside SnowField.Indent.
        float treadY = n.GroundAt(patch.Sole.X) + (predicted ? field.VisualTread(patch.Node) : field.HTread[patch.Node]) * n.InvNormalY;
        float halfSpan = 0.5f * MathF.Abs(patch.Toe.X - patch.Heel.X);
        float rawPitch = patch.Toe.X != patch.Heel.X ? (patch.Toe.Y - patch.Heel.Y) / (patch.Toe.X - patch.Heel.X) : n.Slope;
        float deltaPitch = Math.Clamp(rawPitch - n.Slope, -0.04f, 0.04f);
        float pitchDrop = halfSpan * MathF.Abs(deltaPitch);
        float soleY = patch.Clearance <= .072f
            ? MathF.Max(n.GroundAt(patch.Sole.X), MathF.Min(patch.Sole.Y, treadY - 0.003f - pitchDrop))
            : patch.Sole.Y;
        float plantSlope = n.Slope + deltaPitch;
        sole = new(patch.Sole.X, soleY);
        heel = new(patch.Heel.X, soleY + (patch.Heel.X - patch.Sole.X) * plantSlope);
        toe = new(patch.Toe.X, soleY + (patch.Toe.X - patch.Sole.X) * plantSlope);
    }

    internal static float StampTrackedBoot(SnowField field, ref BootLoadHistory history, in LimbPatch patch,
        float pressure, float down, float dt, bool predicted, uint nativeStep)
    {
        if ((uint)patch.Node >= (uint)field.Count || pressure <= 0f || patch.Clearance > .072f || !(dt > 0f))
        {
            history = default;
            return 0f;
        }

        if (ReferenceEquals(history.Field, field) && nativeStep == history.NativeStep) return 0f;
        ref readonly var node = ref field.Topology.Nodes[patch.Node];
        ProjectBoot(field, in patch, predicted, out _, out var heel, out var toe);
        bool continuing = ReferenceEquals(history.Field, field) && history.Chain == node.ChainId &&
            unchecked(nativeStep - history.NativeStep) == 1u;
        Vec2 previousHeel = continuing ? history.Heel : heel, previousToe = continuing ? history.Toe : toe;
        // The material's tangent ignores vertical settlement on the same depression.
        // Changes in heel/toe position still capture turning around a planted heel.
        Vec2 tangent = new(node.NormalY, -node.NormalX);
        float dist = .5f * (MathF.Abs(Vec2.Dot(heel - previousHeel, tangent)) +
            MathF.Abs(Vec2.Dot(toe - previousToe, tangent)));
        history = new BootLoadHistory { Field = field, NativeStep = nativeStep, Chain = node.ChainId, Heel = heel, Toe = toe };
        return field.StampLoadedBootSweep(previousHeel, previousToe, heel, toe, patch.Width,
            pressure, down, patch.Slip, dist, dt, predicted, node.ChainId);
    }

    private static void Boot(SnowField field, Character c, Limb limb, ref FootTrack track, in LimbPatch patch,
        float pressure, float speed, float landing, bool arrived, float dt, bool predicted, bool driven)
    {
        bool loaded = pressure > 0;
        var loadHistory = track.LoadHistory;
        if (!loaded || !driven || predicted || patch.Node < 0) loadHistory = default;
        BootSupport gait = track.Support;
        bool touchdown = gait.Sample(loaded, patch.Clearance, patch.Slip, dt);
        float down = MathF.Max(landing, -patch.NormalSpeed);
        float depth = 0, tread = 0, front = 0, ground = 0, bearing = 0, sink = 0, shear = 0;
        SnowFooting footing = default;
        bool inBand = false;
        int i = patch.Node;
        if (i >= 0)
        {
            ref readonly var n = ref field.Topology.Nodes[i];
            var snow = field.Strata(i, predicted);
            float distance = MathF.Abs(gait.SlipDisplacement);
            shear = -MathF.Sign(patch.Slip) * snow.Shear(pressure, distance) * patch.Area;
            if (loaded && driven && !predicted)
            {
                float drop = StampTrackedBoot(field, ref loadHistory, in patch, pressure, down, dt, false, nativeContactStep);
                if (drop > 0) Intro.IntroDirectorServer.RecordTread(c, drop);
            }
            else if (!loaded && driven && !predicted && track.Valid && patch.Immersion > .01f && c.AnimController.OnGround)
            {
                SnowPayload released = default;
                field.SweepFootCarry(track.Sole, patch.Sole, patch.Velocity, dt, ref released, predicted);
            }
            depth = field.VisualBack(i) * n.InvNormalY;
            tread = field.VisualTread(i) * n.InvNormalY;
            front = field.FrontDepth(i);
            ground = n.GroundAt(patch.Sole.X);
            bearing = ground + field.BearingDepth(i);
            sink = Math.Clamp(ground + depth - patch.Sole.Y, 0, depth);
            inBand = patch.Sole.Y <= ground + depth + .045f;
            footing = new SnowFooting(depth, snow.Packing, snow.Powder * n.InvNormalY, sink);
            if (touchdown && depth >= SnowContactModel.DustingDepth)
            {
                gait.Prints++;
#if CLIENT
                if (arrived || MathF.Abs(speed) > .12f || down > .3f)
                    EmitStep(field, in patch, pressure * patch.Area, down, 0, dt, predicted);
#endif
            }
        }
        track = new FootTrack
        {
            Valid = true, Support = gait, LoadHistory = loadHistory, OnGround = c.AnimController.OnGround, Area = patch.Area, NormalForce = pressure * patch.Area,
            Chain = i >= 0 ? field.Topology.Nodes[i].ChainId : -1,
#if CLIENT && VOSTOK_DIAG
            DiagnosticNode = i,
#endif
            Locked = loaded,
            AnchorX = loaded && track.Locked && i >= 0 && field.Topology.Nodes[i].ChainId == track.Chain &&
                MathF.Abs(track.Sole.X - patch.Sole.X) < .32f ? track.AnchorX : patch.Sole.X,
            ShearForce = shear, StanceWeight = MathF.Min(1, patch.Weight), Sinkage = sink, GroundY = ground, BearingY = bearing,
            HBack = depth, HTread = tread, HFront = front, Sole = patch.Sole, Heel = patch.Heel, Toe = patch.Toe,
            LastVelocity = patch.Velocity, Footing = footing
        };
#if CLIENT
        FootAudioObserver?.Invoke(c, limb, patch.Sole, patch.Weight, depth, footing.Compaction, sink, speed, down, inBand, arrived);
#endif
    }

#if CLIENT
    private static void EmitStep(SnowField field, in LimbPatch p, float force, float down, byte kind, float dt, bool predicted)
    {
        if (!SnowTuning.EnableContactParticles || p.Node < 0) return;
        ref readonly var n = ref field.Topology.Nodes[p.Node];
        float x = kind == 1 ? p.Sole.X : p.Slip < 0 ? p.Heel.X : p.Toe.X;
        int edge = field.ContactColumn(new Vec2(x, p.Sole.Y), .10f, predicted);
        if (edge < 0 || field.Topology.Nodes[edge].ChainId != n.ChainId) { edge = p.Node; x = p.Sole.X; }
        var snow = field.Strata(edge, predicted);
        float impulse = force * dt;
        float strength = (1 - MathF.Exp(-(.032f * impulse + .24f * MathF.Abs(p.Slip) + .30f * down))) *
            (1 - .76f * snow.Packing) * MathF.Min(1, field.VisualBack(edge) / .035f);
        Vec2 point = new(x, field.TopAt(edge, x, true));
        SnowFootVisuals.Emit(new SnowFootVisualEvent(point, new Vec2(n.NormalX, n.NormalY),
            p.Slip, strength, snow.Bond, snow.Packing, impulse, kind));
    }
#endif
}
