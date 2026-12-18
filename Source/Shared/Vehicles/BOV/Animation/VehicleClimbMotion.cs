using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal readonly struct VehicleClimbMotion
{
    internal const float HatchLoweringStart = .48f, HatchSeconds = 3f, DeckSeconds = 2.75f, EmergeSeconds = 2.25f;
    private const float FootholdRise = .45f;
    private const float LeftTransfer = .43f, RightTransfer = .44f, LeftRelease = .71f, RightRelease = .73f, FootTransfer = .49f;
    internal readonly Vector2 Start, Grip, Step, Landing, Hatch, Foothold;
    internal readonly float Height, Side;
    internal readonly bool OnDeck, Door;
    internal readonly VehicleDoorMotion DoorMotion;
    private readonly float entryDepth;
    private readonly float[] deck;
    private readonly ClimbSupport support;

    internal VehicleClimbMotion(Vector2 start, Vector2 grip, Vector2 step, Vector2 landing, Vector2 hatch,
        float height, float entryDepth, bool onDeck, float[] deck)
    {
        Start = start; Grip = grip; Step = step; Landing = landing; Hatch = hatch;
        Height = height; Side = start.X < landing.X ? -1 : 1; OnDeck = onDeck; Door = false; DoorMotion = default;
        Foothold = new Vector2(step.X, MathF.Min(step.Y, start.Y - height * (1 - FootholdRise)));
        this.entryDepth = entryDepth; this.deck = deck; support = new ClimbSupport();
    }

    internal VehicleClimbMotion(in VehicleDoorMotion door)
    {
        DoorMotion = door; Door = true; OnDeck = true;
        Start = door.Start; Grip = door.GripHigh(door.Rungs); Step = door.Rung(1); Landing = door.OnSill; Hatch = door.Sill; Foothold = door.Rung(1);
        Height = door.Height; Side = -door.Travel; entryDepth = 0; deck = null; support = door.ContactAuthored ? null : new ClimbSupport();
    }

    internal static float Phase(float t, float begin, float end) => ProceduralCurves.PowerPull(ProceduralCurves.Window(t, begin, end));

    internal static Vector2 Swing(Vector2 from, Vector2 to, float t, float lift)
    {
        float dir = to.X >= from.X ? 1f : -1f;
        return ProceduralCurves.FootStepArc(from, to, t, lift, dir, MathF.Min(MathF.Abs(to.X - from.X) * 0.12f, lift * 0.35f));
    }

    private static Vector2 Reach(Vector2 from, Vector2 to, float t, Vector2 bulge)
    {
        t = Math.Clamp(t, 0f, 1f);
        float progress = ProceduralCurves.CrispReach(t);
        float arch = MathF.Pow(MathF.Sin(MathF.PI * t), 1.15f);
        return Vector2.Lerp(from, to, progress) + bulge * arch;
    }

    private Vector2 ReleaseHand(Vector2 grip, Vector2 rest, float phase, float direction)
    {
        float arch = 16 * phase * phase * (1 - phase) * (1 - phase);
        return Vector2.Lerp(grip, rest, phase) + new Vector2(direction * Height * .24f * arch, 0);
    }

    private float DeckAt(float x)
    {
        float distance = Hatch.X - Start.X;
        float sample = MathF.Abs(distance) < .001f ? 0 : Math.Clamp((x - Start.X) / distance * (deck.Length - 1), 0, deck.Length - 1);
        int index = Math.Min(deck.Length - 2, (int)sample);
        return MathHelper.Lerp(deck[index], deck[index + 1], sample - index);
    }

    private Vector2 WalkingFoot(float progress, float offset)
    {
        float distance = Hatch.X - Start.X;
        float steps = MathF.Max(1, MathF.Ceiling(MathF.Abs(distance) / (Height * .85f)));
        float cycle = progress * steps + offset, index = MathF.Floor(cycle), phase = cycle - index;
        float x = Start.X + (index - offset) * distance / steps;
        Vector2 planted = new(x, DeckAt(x));
        float nextX = x + distance / steps;
        return Swing(planted, new Vector2(nextX, DeckAt(nextX)), Math.Clamp((phase - .58f) / .42f, 0, 1), Height * .16f);
    }

    private float WalkingContact(float progress, float offset)
    {
        float steps = MathF.Max(1, MathF.Ceiling(MathF.Abs(Hatch.X - Start.X) / (Height * .85f)));
        float cycle = progress * steps + offset;
        float phase = cycle - MathF.Floor(cycle);
        return phase < .58f ? 1 - Phase(phase, .35f, .58f) : Phase(phase, .96f, 1);
    }

    private static readonly AnimationCurve HullTiming = AnimationCurve.Monotone(
        (0f, 0f), (.12f, .11f), (.28f, .33f), (.48f, .55f), (.66f, .82f), (.84f, .97f), (1f, 1f));
    private static readonly AnimationCurve HullLean = AnimationCurve.Monotone(
        (0f, 0f), (.10f, .05f), (.30f, .24f), (.50f, .74f), (.66f, .62f), (.86f, .10f), (1f, 0f));
    private static readonly AnimationCurve HullCrouch = AnimationCurve.Monotone(
        (0f, 0f), (.08f, .05f), (.18f, .01f), (.40f, .05f), (.56f, .30f), (.70f, .22f), (.88f, .05f), (1f, 0f));
    private static readonly AnimationCurve DeckApproach = AnimationCurve.Monotone(
        (0f, 0f), (.06f, .05f), (.28f, .86f), (.34f, 1f), (1f, 1f));

    private Vector2 RestHand(Vector2 root, float forward, float swing, bool lead) =>
        root + new Vector2(forward * (lead ? Height * .05f + swing : -Height * .03f - swing), -Height * (lead ? .36f : .38f));

    internal void Evaluate(float t, out Vector2 root, Span<Vector2> points, bool exiting = false, Matrix? exteriorToVehicle = null)
    {
        t = Math.Clamp(t, 0, 1);
        Vector2 leftHand, rightHand, leadFoot, trailFoot;
        float lean, crouch;
        if (Door)
        {
            if (exiting) DoorMotion.EvaluateExit(t, out root, points, out _, exteriorToVehicle);
            else DoorMotion.Evaluate(t, out root, points, out _, exteriorToVehicle);
            return;
        }
        if (exiting) t = 1f - t;
        if (OnDeck)
        {
            float approach = DeckApproach.Evaluate(t), kneel = Phase(t, .30f, HatchLoweringStart + .02f);
            float lower = Phase(t, HatchLoweringStart, 1);
            float x = MathHelper.Lerp(Start.X, Hatch.X, approach);
            Vector2 standing = new(x, MathHelper.Lerp(Start.Y, DeckAt(Hatch.X) + Height, approach));
            standing.Y -= Height * .42f * kneel;
            float travel = MathF.Sign(Hatch.X - Start.X + .001f);
            float gait = approach * MathF.Max(1, MathF.Abs(Hatch.X - Start.X) / (Height * 1.4f)) * MathF.Tau;
            float walking = 1 - kneel;
            standing.Y += MathF.Abs(MathF.Sin(gait)) * Height * .015f * walking * (1 - approach * approach * approach);
            root = Vector2.Lerp(standing, Hatch - new Vector2(0, entryDepth), lower);
            float sway = MathF.Sin(gait) * .018f * walking;
            lean = -travel * (.08f * MathF.Sin(approach * MathF.PI) + .65f * kneel * (1 - lower)) + sway;
            crouch = Height * .12f * kneel * (1 - lower);
            float armSwing = MathF.Sin(gait) * Height * .07f * walking;
            Vector2 leftRim = Hatch + new Vector2(-Height * .12f, Height * .05f);
            Vector2 rightRim = Hatch + new Vector2(Height * .12f, Height * .05f);
            leftHand = Swing(RestHand(standing, travel, armSwing, true), leftRim, (t - .26f) / .17f, Height * .14f);
            rightHand = Swing(RestHand(standing, travel, -armSwing, false), rightRim, (t - .31f) / .17f, Height * .14f);
            leftHand = ReleaseHand(leftHand, RestHand(root, travel, 0, true), Phase(t, .84f, .96f), travel);
            rightHand = ReleaseHand(rightHand, RestHand(root, travel, 0, false), Phase(t, .89f, 1), travel);
            Vector2 leftPlant = new(Hatch.X - Height * .14f, DeckAt(Hatch.X - Height * .14f));
            Vector2 rightPlant = new(Hatch.X + Height * .14f, DeckAt(Hatch.X + Height * .14f));
            leadFoot = Vector2.Lerp(WalkingFoot(approach, 0), leftPlant, kneel);
            trailFoot = Vector2.Lerp(WalkingFoot(approach, .5f), rightPlant, kneel);
            leadFoot = Swing(leadFoot, root + new Vector2(-Height * .12f, -Height * .35f), (t - .43f) / .25f, Height * .12f);
            trailFoot = Swing(trailFoot, root + new Vector2(Height * .12f, -Height * .35f), (t - .53f) / .27f, Height * .16f);
        }
        else
        {
            float forward = -Side;
            Vector2 loaded = new(MathHelper.Lerp(Foothold.X, Grip.X, .35f), MathF.Max(Start.Y, Foothold.Y + Height * .72f));
            Vector2 high = new(Landing.X + Side * Height * .14f, Landing.Y - Height * .18f);
            Span<Vector2> path = stackalloc Vector2[5];
            path[0] = Start; path[1] = new Vector2(MathHelper.Lerp(Start.X, loaded.X, .35f), Start.Y - Height * .025f); path[2] = loaded; path[3] = high; path[4] = Landing;
            root = MotionPath.Evaluate(path, HullTiming.Evaluate(t));
            lean = Side * HullLean.Evaluate(t);
            crouch = Height * HullCrouch.Evaluate(t);
            Vector2 leftGrip = Grip + new Vector2(-Height * .12f, 0), rightGrip = Grip + new Vector2(Height * .12f, 0);
            Vector2 leftPalm = Landing + new Vector2(Side * Height * .08f, -Height + Height * .05f);
            Vector2 rightPalm = Landing + new Vector2(Side * Height * .16f, -Height + Height * .05f);
            leftHand = Reach(RestHand(Start, forward, 0, true), leftGrip, (t - .07f) / .20f, new Vector2(forward * Height * .28f, Height * .12f));
            rightHand = Reach(RestHand(Start, forward, 0, false), rightGrip, (t - .12f) / .18f, new Vector2(forward * Height * .28f, Height * .12f));
            leftHand = Reach(leftHand, leftPalm, (t - LeftTransfer) / .19f, new Vector2(forward * Height * .5f, 0));
            rightHand = Reach(rightHand, rightPalm, (t - RightTransfer) / .22f, new Vector2(forward * Height * .5f, 0));
            leftHand = Swing(leftHand, RestHand(root, forward, 0, true), (t - LeftRelease) / .18f, Height * .05f);
            rightHand = Swing(rightHand, RestHand(root, forward, 0, false), (t - RightRelease) / .18f, Height * .05f);
            Vector2 leadStart = Start + new Vector2(-Side * Height * .14f, -Height);
            Vector2 trailStart = Start + new Vector2(Side * Height * .14f, -Height);
            Vector2 leadPlant = Landing + new Vector2(Side * Height * .10f, -Height);
            Vector2 trailPlant = Landing + new Vector2(Side * Height * .16f, -Height);
            leadFoot = Swing(leadStart, Foothold, (t - .16f) / .20f, Height * .22f);
            leadFoot = Swing(leadFoot, leadPlant, (t - FootTransfer) / .23f, Height * .35f);
            trailFoot = Swing(trailStart, trailPlant, (t - .38f) / .42f, Height * .45f);
        }
        points[0] = leftHand; points[1] = rightHand; points[2] = leadFoot; points[3] = trailFoot;
        points[4] = root;
        points[6] = root - new Vector2(0, Height * .30f + crouch);
        if (!OnDeck) points[6].X += Side * crouch * .6f;
        else points[6].X -= MathF.Sign(Hatch.X - Start.X + .001f) * Height * .5f * Phase(t, .30f, .50f) * (1 - Phase(t, .72f, .95f));
        points[5] = points[6] + new Vector2(-MathF.Sin(lean), MathF.Cos(lean)) * Height * .62f;
    }

    internal void Contacts(float t, out float leftHand, out float rightHand, out float leadFoot, out float trailFoot, bool exiting = false)
    {
        if (Door && exiting) DoorMotion.ExitContacts(t, out leftHand, out rightHand, out leadFoot, out trailFoot);
        else if (Door) DoorMotion.Contacts(t, out leftHand, out rightHand, out leadFoot, out trailFoot);
        else if (exiting) { Contacts(1f - t, out leftHand, out rightHand, out leadFoot, out trailFoot); return; }
        else if (OnDeck)
        {
            leftHand = Phase(t, .37f, .44f) * (1 - Phase(t, .81f, .88f));
            rightHand = Phase(t, .42f, .49f) * (1 - Phase(t, .86f, .92f));
            float walk = 1 - Phase(t, .27f, .34f);
            float approach = DeckApproach.Evaluate(t);
            leadFoot = WalkingContact(approach, 0) * walk;
            trailFoot = WalkingContact(approach, .5f) * walk;
        }
        else
        {
            leftHand = Phase(t, .20f, .31f) * (1 - Phase(t, LeftTransfer - .06f, LeftTransfer)) + Phase(t, .60f, .64f) * (1 - Phase(t, LeftRelease - .1f, LeftRelease));
            rightHand = Phase(t, .24f, .31f) * (1 - Phase(t, RightTransfer - .07f, RightTransfer)) + Phase(t, .64f, .68f) * (1 - Phase(t, RightRelease - .1f, RightRelease));
            leadFoot = 1 - Phase(t, .14f, .18f) + Phase(t, .32f, .36f) * (1 - Phase(t, FootTransfer - .06f, FootTransfer)) + Phase(t, .70f, .78f);
            trailFoot = 1 - Phase(t, .14f, .18f) + Phase(t, .78f, .84f);
        }
    }

    internal void Pose(HumanoidSkeleton skeleton, float t, float scale, float direction, float rotation, Vector2 origin, ref HumanoidPose pose, bool exiting = false, Matrix? exteriorToVehicle = null, Matrix? cabinTransform = null)
    {
        Vector2 support = Door && DoorMotion.ContactAuthored ? Vector2.Zero : this.support.Offset(in this, skeleton, t, scale, direction, exiting);
        Compose(skeleton, t, scale, direction, rotation, origin, support, ref pose, exiting, exteriorToVehicle, cabinTransform);
    }

    internal void Compose(HumanoidSkeleton skeleton, float t, float scale, float direction, float rotation, Vector2 origin,
        Vector2 support, ref HumanoidPose pose, bool exiting = false, Matrix? exteriorToVehicle = null, Matrix? cabinTransform = null)
    {
        Span<Vector2> points = stackalloc Vector2[7];
        Evaluate(t, out Vector2 root, points, exiting, exteriorToVehicle);
        root += support; points[5] += support; points[6] += support;
        Matrix transform = cabinTransform ?? (Matrix.CreateScale(direction * scale, scale, 1) * Matrix.CreateRotationZ(rotation) * Matrix.CreateTranslation(origin.X, origin.Y, 0));
        Vector2 head = Vector2.Transform(points[5], transform), waist = Vector2.Transform(points[6], transform);
        float grounded = Door ? DoorMotion.GroundWeight(t, exiting, 16) : 0;
        if (grounded > 0)
        {
            Vector2 upright = new(direction * MathF.Sin(rotation), MathF.Cos(rotation));
            Vector2 localWaist = root - Vector2.Lerp(Vector2.UnitY, upright, grounded) * Height * .30f;
            waist = Vector2.Transform(localWaist, transform);
            head = Vector2.Lerp(head, waist + Vector2.UnitY * (Height * .62f * scale), grounded);
        }
        Vector2 spine = head - waist;
        float lean = Math.Clamp(MathHelper.WrapAngle(MathF.Atan2(spine.Y, spine.X) - MathF.PI * .5f - rotation), -.9f, .9f);
        pose = default;
        pose.Direction = (Door ? DoorMotion.Facing(t, exiting) : MathF.Sign((OnDeck ? Hatch.X : Landing.X) - Start.X + .001f)) * direction;
        pose.TorsoAngle = rotation + lean;
        pose.WaistAngle = rotation - lean * 1.2f;
        pose.HeadAngle = rotation + lean * .55f;
        pose.LeftArmAngle = pose.RightArmAngle = pose.LeftThighAngle = pose.RightThighAngle = rotation;
        Vector2 waistAnchor = skeleton.Has(HumanoidBone.Waist) ? skeleton.AnchorOnParent(HumanoidBone.Waist) : new Vector2(0, -.5f);
        pose.Torso = waist - HumanoidPoseSolver.Rotate(waistAnchor, pose.TorsoAngle);
        Contacts(t, out float leftGrip, out float rightGrip, out float leadPlant, out float trailPlant, exiting);
        pose.LeftHand = HumanoidEffector.At(Vector2.Transform(points[0], transform), contact: leftGrip);
        pose.RightHand = HumanoidEffector.At(Vector2.Transform(points[1], transform), contact: rightGrip);
        pose.LeftFoot = HumanoidEffector.At(Vector2.Transform(points[2], transform), rotation * (1f - (Door ? DoorMotion.GroundWeight(t, exiting, 4) : 0)), contact: leadPlant);
        pose.RightFoot = HumanoidEffector.At(Vector2.Transform(points[3], transform), rotation * (1f - (Door ? DoorMotion.GroundWeight(t, exiting, 8) : 0)), contact: trailPlant);
        if (Door && DoorMotion.ContactAuthored)
        {
            pose.LeftFoot.SurfaceNormal = Vector2.Normalize(Vector2.TransformNormal(DoorMotion.FootNormal(t, exiting, true, exteriorToVehicle), transform));
            pose.RightFoot.SurfaceNormal = Vector2.Normalize(Vector2.TransformNormal(DoorMotion.FootNormal(t, exiting, false, exteriorToVehicle), transform));
            pose.LeftFoot.Angle = MathF.Atan2(-pose.LeftFoot.SurfaceNormal.X, pose.LeftFoot.SurfaceNormal.Y);
            pose.RightFoot.Angle = MathF.Atan2(-pose.RightFoot.SurfaceNormal.X, pose.RightFoot.SurfaceNormal.Y);
        }
        pose.Collider = Vector2.Transform(root, transform);
        pose.ColliderAngle = rotation * (1f - grounded);
        pose.ColliderMode = HumanoidColliderMode.Disabled;
        pose.AuthoredTrajectory = true;
        if (Door && DoorMotion.ContactAuthored) { pose.ContactTolerance = .22f; pose.ExtendedHipFlexion = true; pose.FreeLimbAngularSpeed = 16; }
        pose.VisibleBones = HumanoidBones.All;
        if (Door) DoorMotion.AuthorPose(skeleton, t, exiting, in transform, direction, rotation, exteriorToVehicle, ref pose);
        if (Door) DoorMotion.HeadClearance(root.X, scale, rotation, in transform, ref pose);
    }
}

internal sealed class ClimbSupport
{
    internal const int Samples = 61;
    private const float SmoothingSamples = 1.1f, EndFade = .06f;
    internal static bool BakeInBackground = true;
    private sealed class Result
    {
        internal readonly Vector2[] Offsets = new Vector2[Samples];
        internal int Key;
    }
    private Result published;
    private HumanoidSkeleton requestedSkeleton;
    private int requestedVersion = int.MinValue, requestedKey;
    private float requestedScale, requestedDirection;
    private bool requestedExiting;

    internal Vector2 Offset(in VehicleClimbMotion motion, HumanoidSkeleton target, float t, float scale, float direction, bool exiting)
    {
        if (target == null || !float.IsFinite(t) || !float.IsFinite(scale) || scale <= 0) return Vector2.Zero;
        direction = MathF.Sign(direction) < 0 ? -1 : 1;
        if (!ReferenceEquals(requestedSkeleton, target) || requestedVersion != target.Version || requestedScale != scale || requestedDirection != direction || requestedExiting != exiting)
        {
            requestedSkeleton = target; requestedVersion = target.Version; requestedScale = scale; requestedDirection = direction; requestedExiting = exiting;
            int key = ++requestedKey;
            var snapshot = new HumanoidSkeleton();
            snapshot.CopyFrom(target);
            VehicleClimbMotion copy = motion;
            if (BakeInBackground) System.Threading.Tasks.Task.Run(() => Publish(Bake(in copy, snapshot, scale, direction, key, exiting)));
            else Publish(Bake(in copy, snapshot, scale, direction, key, exiting));
        }
        Result result = System.Threading.Volatile.Read(ref published);
        if (result == null || result.Key != requestedKey) return Vector2.Zero;
        float sample = Math.Clamp(t, 0, 1) * (Samples - 1);
        int index = Math.Min(Samples - 2, (int)sample);
        Vector2[] offsets = result.Offsets;
        Vector2 p0 = offsets[Math.Max(0, index - 1)], p1 = offsets[index], p2 = offsets[index + 1], p3 = offsets[Math.Min(Samples - 1, index + 2)];
        return Vector2.CatmullRom(p0, p1, p2, p3, sample - index);
    }

    private void Publish(Result result)
    {
        Result current = System.Threading.Volatile.Read(ref published);
        while (current == null || result.Key > current.Key)
        {
            Result exchanged = System.Threading.Interlocked.CompareExchange(ref published, result, current);
            if (ReferenceEquals(exchanged, current)) return;
            current = exchanged;
        }
    }

    private static Result Bake(in VehicleClimbMotion motion, HumanoidSkeleton skeleton, float scale, float direction, int key, bool exiting)
    {
        var result = new Result { Key = key };
        Vector2[] offsets = result.Offsets;
        Span<BoneTransform> bones = stackalloc BoneTransform[(int)HumanoidBone.Count];
        Span<Vector2> raw = stackalloc Vector2[Samples];
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < Samples; i++)
            {
                HumanoidPose pose = default;
                motion.Compose(skeleton, i / (float)(Samples - 1), scale, direction, 0, Vector2.Zero, offsets[i], ref pose, exiting);
                HumanoidPoseSolver.Solve(skeleton, in pose, bones);
                Vector2 world = bones[(int)HumanoidBone.Torso].Position - pose.Torso;
                raw[i] = offsets[i] + new Vector2(world.X / (direction * scale), world.Y / scale);
            }
            Smooth(raw, offsets);
        }
        return result;
    }

    private static void Smooth(ReadOnlySpan<Vector2> source, Span<Vector2> destination)
    {
        int radius = (int)MathF.Ceiling(SmoothingSamples * 3);
        for (int i = 0; i < Samples; i++)
        {
            Vector2 sum = Vector2.Zero;
            float weight = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int j = Math.Clamp(i + k, 0, Samples - 1);
                float w = MathF.Exp(-.5f * k * k / (SmoothingSamples * SmoothingSamples));
                sum += source[j] * w;
                weight += w;
            }
            float t = i / (float)(Samples - 1);
            float fade = Core.VehicleAnimationMath.Ease(MathF.Min(t, 1 - t) / EndFade);
            destination[i] = sum / weight * fade;
        }
    }
}
