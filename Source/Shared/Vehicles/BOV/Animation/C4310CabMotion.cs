using System;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Animation;

internal readonly struct C4310CabMotion
{
    internal const float Units = 200f, StanceX = -2.035f, LaunchX = -2.86f, StepX = -3.17f;

    // Direct, calm, weighty real-time entry timeline (~3.90s at the door).
    internal const float Pull = 0.30f, Stop = 1.15f, Cross = 2.15f, Shut = 2.72f, Latch = 3.48f, Finish = 3.90f;

    // Dedicated physical exit timeline (~3.70s at the door + walk clear, never reversed video).
    internal const float ExitPush = 0.24f, ExitOpen = 0.98f, ExitCross = 1.48f, ExitShut = 2.38f, ExitLatch = 3.16f, ExitFinish = 3.70f;

    internal static readonly Vector3 Pivot = new(-3.4123945f, 1.31055f, 1.1297f);
    internal static readonly Vector3 Handle = new(-2.368f, 1.222f, 1.14859f);
    internal static readonly Vector3 Palm = new(-2.55f, 1.20f, .97562f);
    internal static readonly Vector3 BackPost = new(-2.30f, 1.18f, 1.1067f);
    internal static readonly Vector3 CabBrace = new(-2.78f, 0.96f, 1.05f);
    internal static readonly Vector3 InnerPull = new(-3.14f, 1.14f, 1.04f);
    internal static readonly Vector3 TopPost = new(-3.418f, 1.110f, 1.1168f);
    internal static readonly Vector3 LowPost = new(-3.418f, .965f, 1.1139f);
    internal static readonly Vector3 Sill = new(-3.06f, .601365f, 1.035f);
    internal static readonly Vector3 FrontRest = new(-3.27f, .7875f, .66f), RearRest = new(-3.15f, .7608f, .54f);
    internal static Vector3 Step(bool mirrored) => new(StepX, mirrored ? .306225f : .31039f, 1.058f);
    private static readonly MeshArticulation.PartShape Leaf = new(6, 0, Pivot, new(-3.4123945f, .579875f, 1.014f), new(-2.323794f, 2.0413f, 1.1297f));

    private const float WalkMps = 1.28f;
    private readonly Vector2 start, seat;
    private readonly float height, scale, walk;
    private readonly int strides;
    internal readonly float Duration, ExitDuration, Approach;

    internal C4310CabMotion(Vector2 localStart, Vector2 localSeat, float standingHeight, float metresPerUnit)
    {
        start = localStart / Units;
        seat = localSeat / Units;
        height = standingHeight / Units;
        scale = Units * metresPerUnit;
        float distance = MathF.Abs(start.X - StanceX);
        strides = Math.Max(1, (int)MathF.Ceiling(distance / (height * .56f)));
        // Do not insert a full extra stride for a centimetre of stance correction.
        float metres = distance * scale;
        walk = distance < .001f ? 0f : MathF.Max(MathF.Min(metres * 2f, strides * .48f), metres / WalkMps);
        Approach = walk + .20f;
        Duration = Approach + Finish;
        ExitDuration = ExitFinish + Approach;
    }

    internal static int Collider(float s, bool exiting = false) =>
        exiting ? (s <= ExitCross + 0.30f ? 1 : 0) : (s >= 1.55f ? 1 : 0);

    internal static bool Stable(in VehicleDoorFrame anchor, in VehicleDoorFrame current, Vector2 velocity, float angular) =>
        anchor.Valid && current.Valid && anchor.Direction == current.Direction &&
        velocity.LengthSquared() <= .04f && MathF.Abs(angular) <= .12f &&
        Vector2.DistanceSquared(anchor.Origin, current.Origin) <= 12f * 12f && MathF.Abs(MathHelper.WrapAngle(current.Rotation - anchor.Rotation)) <= .035f;

    internal static float Opening(float s) => OpeningEnter(s);

    internal static float OpeningEnter(float s)
    {
        if (s <= Pull || s >= Latch) return 0f;
        if (s < Stop) return ProceduralCurves.DoorSwing(ProceduralCurves.Window(s, Pull, Stop));
        if (s <= Shut) return 1f;
        return ProceduralCurves.DoorSlam(ProceduralCurves.Window(s, Shut, Latch));
    }

    internal static float OpeningExit(float e)
    {
        if (e <= ExitPush || e >= ExitLatch) return 0f;
        if (e < ExitOpen) return ProceduralCurves.DoorSwing(ProceduralCurves.Window(e, ExitPush, ExitOpen));
        if (e <= ExitShut) return 1f;
        return ProceduralCurves.DoorSlam(ProceduralCurves.Window(e, ExitShut, ExitLatch));
    }

    internal static Vector3 OnLeaf(Vector3 p, float opening) =>
        Vector3.Transform(p, MeshArticulation.Hatch(in Leaf, opening, HatchHinge.Leaf));

    internal static float GroundWeight(float s) => GroundWeightEnter(s);

    internal static float GroundWeightEnter(float s) =>
        1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 1.25f, 1.95f));

    internal static float GroundWeightExit(float e) =>
        ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, 1.55f, 2.25f));

    /// <summary>
    /// Soft anatomical reach limiter: keeps hand targets within real human arm length from
    /// the shoulder using a C1 smooth saturation curve so swinging doors never hyperextend or flip elbows.
    /// </summary>
    internal static Vector2 SoftReach(Vector2 hip, float lean, Vector2 target, float softLimit = 0.56f, float hardLimit = 0.68f)
    {
        Vector2 shoulder = hip + new Vector2(-MathF.Sin(lean), MathF.Cos(lean)) * 0.40f;
        Vector2 delta = target - shoulder;
        float dist = delta.Length();
        if (dist <= softLimit || dist <= 1e-5f) return target;
        float excess = dist - softLimit;
        float headroom = MathF.Max(0.02f, hardLimit - softLimit);
        float clamped = softLimit + headroom * (1f - MathF.Exp(-excess / headroom));
        return shoulder + delta * (clamped / dist);
    }

    private static float SoftDoorFollow(float opening, float cap = 0.22f) =>
        opening <= 0f ? 0f : cap * MathF.Tanh(opening / cap);

    /// <summary>
    /// Continuous alternating walk cycle with smooth cosine stance weight and zero boundary discontinuities.
    /// </summary>
    private Vector2 WalkFoot(float cycle, bool first, float spread, float fromX, float toX, float floorY, out float plant)
    {
        float clampedCycle = Math.Clamp(cycle, 0f, strides + .5f);
        float stepDist = (toX - fromX) / strides;
        float offset = first ? 0f : 0.5f;
        float shifted = clampedCycle - offset;
        int n = Math.Clamp((int)MathF.Floor(shifted), -1, strides - 1);
        float phase = Math.Clamp(shifted - n, 0f, 1f);

        float baseIndex = Math.Clamp(n, 0, strides);
        float nextIndex = Math.Clamp(n + 1, 0, strides);
        float stepU = n < 0 ? 0f : ProceduralCurves.Window(phase, 0.00f, 0.72f);

        Vector2 from = new(fromX + spread + baseIndex * stepDist, floorY);
        Vector2 to = new(fromX + spread + nextIndex * stepDist, floorY);
        float dir = stepDist >= 0f ? 1f : -1f;
        float lift = n < 0 || baseIndex == nextIndex ? 0f : MathF.Min(0.085f, MathF.Abs(stepDist) * 0.20f);
        float swingMask = n < 0 || baseIndex == nextIndex ? 0f : MathF.Sin(MathF.PI * stepU);
        plant = 1f - 0.80f * swingMask * swingMask;
        return ProceduralCurves.FootStepArc(from, to, stepU, lift, dir, 0.016f);
    }

    private static Vector2 Ground(Vector2 point, in Matrix relative) => Vector2.Transform(point * Units, relative) / Units;

    internal struct Sample
    {
        internal Vector2 Hip, Root, Hand, Support, Boot, Trail, Normal, TrailNormal;
        internal float Grip, Brace, Plant, Rest, Lean, Pelvis, Gaze, Direction, Tip, Push;
    }

    internal Sample Evaluate(float s, bool exiting, in Matrix relative, float yaw, float opening, bool held = false) =>
        exiting
            ? EvaluateExit(s, in relative, yaw, opening, held)
            : EvaluateEnter(s, in relative, yaw, opening, held);

    private Sample EvaluateEnter(float s, in Matrix relative, float yaw, float opening, bool held)
    {
        float heading = MathF.Cos(yaw), c = MathF.Abs(heading), z = MathF.Sin(yaw);
        Vector2 Project(Vector3 p) => new(p.X * c + p.Z * z, p.Y);
        Vector2 seated = new(seat.X * c, seat.Y);
        Vector2 seatHip = seated + new Vector2(.134f, .294f);
        float floor = start.Y - height, spread = .11f * height;
        float standHipY = floor + height * .772f;

        float strideRaw = walk <= 0f ? 1f : ProceduralCurves.Window(s, -Approach, -.20f);
        float stride = ProceduralCurves.MinimumJerk(strideRaw);
        float cycle = stride * (strides + .5f);
        float gait = MathF.Sin(cycle * MathF.Tau) * (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, -0.18f, 0.05f)));
        float toDoor = start.X < StanceX ? 1f : -1f;
        const float direction = -1f; // Back-step to the handle without flipping the physical rig.

        float grounded = GroundWeightEnter(s);
        float stretch = Math.Clamp((1.13f - height) * 12.2f, .12f, .965f);
        float doorOpenU = held ? 0f : ProceduralCurves.Pin(s, 0.15f, 0.85f, 0.16f);
        float tip = stretch * doorOpenU * 0.45f;

        // 1. Single continuous monotone cubic Hermite spline for Hip (zero conflicting Lerps or spikes!).
        Vector2 walkHip = new(
            MathHelper.Lerp(start.X, StanceX, stride) + (0.28f * z) * doorOpenU,
            standHipY + height * 0.014f * gait * gait + tip * 0.040f);

        Span<(float T, Vector2 P)> hipTrack = stackalloc (float, Vector2)[]
        {
            (0.00f, new Vector2(StanceX, standHipY)),
            (0.55f, new Vector2(-2.12f, standHipY + 0.010f)),         // slight reach weight-shift while opening door
            (1.15f, new Vector2(-2.74f, floor + height * .715f)),     // step smoothly in toward cab sill, slight load bend
            (1.65f, new Vector2(-2.92f, MathF.Max(floor + height * .76f, 0.90f))), // stepping up onto metal step
            (2.20f, new Vector2(-2.86f, 1.13f)),                      // clearing cab sill smoothly
            (2.85f, seatHip + new Vector2(-0.025f, -0.018f)),         // soft cushion settle into seat
            (3.40f, seatHip + new Vector2(-0.020f, 0.000f)),          // slight lean while shutting door
            (Finish, seatHip)                                         // exact seated resting hip
        };
        float enterU = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, -0.05f, 0.12f));
        Vector2 hip = Vector2.Lerp(walkHip, ProceduralCurves.EvalVec2(hipTrack, s), enterU);
        // Load the supporting leg, then compress the cushion after the pelvis clears the sill.
        hip.Y -= .038f * ProceduralCurves.Impulse(s, 1.02f, 1.48f)
            + .032f * ProceduralCurves.Impulse(s, 2.62f, 3.13f);
        hip = Vector2.Lerp(hip, Ground(hip, in relative), grounded);

        // 2. Smooth monotone splines for Torso Lean, Pelvis Tilt, and Gaze (calm human posture, zero bobblehead).
        Span<(float T, float V)> leanTrack = stackalloc (float, float)[]
        {
            (-0.20f, 0.00f),
            (0.35f,  held ? 0.02f : 0.08f),   // gentle reach toward handle
            (1.15f,  0.22f),                  // lean forward stepping up
            (1.75f,  0.26f),                  // duck naturally under roof lintel
            (2.35f,  0.10f),                  // straighten as torso enters cab
            (2.95f,  held ? -0.08f : 0.04f),  // slight turn/reach to pull door shut
            (3.55f, -0.08f),                  // settle back against seat bolster
            (Finish, -0.08f)
        };
        Span<(float T, float V)> pelvisTrack = stackalloc (float, float)[]
        {
            (0.00f,  0.00f),
            (1.15f, -0.08f),
            (1.85f, -0.18f),
            (2.40f, -0.08f),
            (3.10f,  0.08f),
            (Finish, 0.08f)
        };
        Span<(float T, float V)> gazeTrack = stackalloc (float, float)[]
        {
            (-0.25f,  0.00f),
            (0.25f,   held ? 0.00f : -0.18f), // glance at door handle
            (1.10f,   0.26f),                 // look down at cab step
            (1.85f,   0.18f),                 // sight cab sill / interior
            (2.65f,   held ? -0.06f : -0.16f),// glance toward door while pulling shut
            (3.45f,  -0.06f),                 // look forward through windshield
            (Finish, -0.06f)
        };
        float lean = ProceduralCurves.EvalScalar(leanTrack, s);
        float pelvis = ProceduralCurves.EvalScalar(pelvisTrack, s);
        float gaze = ProceduralCurves.EvalScalar(gazeTrack, s);

        float rootSeatU = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 2.15f, 2.95f));
        Vector2 root = Vector2.Lerp(hip + new Vector2(0f, height * .228f), seated, rootSeatU);

        // 3. Feet: continuous walk -> step in -> climb onto Step & Sill -> tuck into Footwell.
        Vector2 a = WalkFoot(cycle, toDoor > 0f, -spread + .07f * stretch, start.X, StanceX, floor, out float plant);
        Vector2 b = WalkFoot(cycle, toDoor < 0f, spread - .09f * stretch, start.X, StanceX, floor, out float rest);

        float stepA1 = ProceduralCurves.Window(s, 0.42f, 1.04f);
        float stepB1 = ProceduralCurves.Window(s, 0.72f, 1.38f);
        a = Ground(ProceduralCurves.FootStepArc(a, new Vector2(-2.60f, floor), stepA1, 0.070f, -1f, 0.018f), in relative);
        b = Ground(ProceduralCurves.FootStepArc(b, new Vector2(LaunchX, floor), stepB1, 0.075f, -1f, 0.020f), in relative);

        bool mirrored = heading < 0f;
        Vector2 foothold = Project(Step(mirrored));
        Vector2 sill = Project(Sill);

        float climbA = ProceduralCurves.Window(s, 1.18f, 1.72f);
        float climbB = ProceduralCurves.Window(s, 1.75f, 2.32f);
        float insideA = ProceduralCurves.Window(s, 2.18f, 2.78f);
        float insideB = ProceduralCurves.Window(s, 2.52f, 3.12f);

        a = ProceduralCurves.FootStepArc(a, foothold, climbA, 0.115f, -1f, 0.035f);
        a = ProceduralCurves.FootStepArc(a, Project(FrontRest), insideA, 0.095f, -1f, 0.028f);

        b = ProceduralCurves.FootStepArc(b, sill, climbB, 0.090f, -1f, 0.030f);
        b = ProceduralCurves.FootStepArc(b, Project(RearRest), insideB, 0.055f, -1f, 0.018f);

        // Smooth C2 contact pins (wide 0.14s ramps -> zero IK torso-pull snaps!).
        plant *= (1f - ProceduralCurves.Pin(s, 0.58f, 0.96f, 0.14f)) * (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 1.08f, 1.26f)));
        plant += ProceduralCurves.Pin(s, 1.72f, 2.14f, 0.14f);
        plant += ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 2.78f, 3.00f));

        rest *= (1f - ProceduralCurves.Pin(s, 0.88f, 1.28f, 0.14f)) * (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 1.66f, 1.84f)));
        rest += ProceduralCurves.Pin(s, 2.32f, 2.50f, 0.14f);
        rest += ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 3.12f, 3.34f));

        Vector2 normal = Vector2.Normalize(Vector2.TransformNormal(Vector2.UnitY, relative));
        Vector2 stepNormal = Vector2.Normalize(new Vector2(mirrored ? .1028f : .091f, 1f));
        Vector2 footwell = Vector2.Normalize(new(.2215f, 1f));
        Vector2 firstNormal = Vector2.Lerp(Vector2.Lerp(normal, stepNormal, ProceduralCurves.MinimumJerk(climbA)), footwell, ProceduralCurves.MinimumJerk(insideA));
        Vector2 secondNormal = Vector2.Lerp(Vector2.Lerp(normal, new(.10051f, .99451f), ProceduralCurves.MinimumJerk(climbB)), footwell, ProceduralCurves.MinimumJerk(insideB));

        // 4. Anatomically reachable Hands (zero overhead flips, zero rear T-pose, zero door hyperextension):
        //    Left hand opens Handle -> front A-pillar TopPost -> steering wheel.
        //    Right hand braces lower doorway bolster (CabBrace, elbow bent down beside torso) -> pulls InnerPull shut -> steering wheel.
        Vector2 latch = Project(OnLeaf(Handle, SoftDoorFollow(opening, 0.16f)));
        Vector2 innerPull = Project(InnerPull);
        Vector2 cabBrace = Project(CabBrace);
        float swing = gait * .085f;
        float armDir = MathHelper.Lerp(toDoor, -1f, ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, -.28f, .06f)));
        Vector2 left = hip + new Vector2(armDir * (.09f + swing), -.085f);
        Vector2 right = hip + new Vector2(armDir * (.05f - swing), -.095f);

        if (!held)
            left = ProceduralCurves.HandReachArc(left, latch, ProceduralCurves.Window(s, -.12f, .36f), lift: 0.020f, bulgeX: -0.02f);
        left = ProceduralCurves.HandReachArc(left, hip + new Vector2(-0.24f, 0.10f), ProceduralCurves.Window(s, 0.72f, 1.16f), lift: 0.010f, bulgeX: 0f);
        left = ProceduralCurves.HandReachArc(left, Project(TopPost), ProceduralCurves.Window(s, 1.10f, 1.66f), lift: 0.018f, bulgeX: -0.01f);
        left = ProceduralCurves.HandReachArc(left, seated + new Vector2(-.287f, .433f), ProceduralCurves.Window(s, 2.22f, 2.95f), lift: 0.015f, bulgeX: 0.01f);

        right = ProceduralCurves.HandReachArc(right, cabBrace, ProceduralCurves.Window(s, 0.65f, 1.24f), lift: 0.014f, bulgeX: 0f);
        if (!held)
        {
            right = ProceduralCurves.HandReachArc(right, innerPull, ProceduralCurves.Window(s, 2.04f, 2.74f), lift: 0.015f, bulgeX: -0.01f);
            right = ProceduralCurves.HandReachArc(right, seated + new Vector2(-.241f, .538f), ProceduralCurves.Window(s, 3.38f, Finish), lift: 0.015f, bulgeX: 0f);
        }
        else
        {
            right = ProceduralCurves.HandReachArc(right, seated + new Vector2(-.241f, .538f), ProceduralCurves.Window(s, 2.12f, 2.88f), lift: 0.015f, bulgeX: 0f);
        }

        // Preserve exact seated hand coordinates at s >= 3.45 while softly capping mid-climb reach.
        float seatPinU = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 3.30f, Finish));
        left = Vector2.Lerp(SoftReach(hip, lean, left), left, seatPinU);
        right = Vector2.Lerp(SoftReach(hip, lean, right), right, seatPinU);

        // Gentle contact weights (max 0.75 on hands so IK never yanks torso awkwardly!)
        float grip = ((held ? 0f : ProceduralCurves.Pin(s, 0.34f, 0.78f, 0.12f)) + ProceduralCurves.Pin(s, 1.56f, 2.20f, 0.14f)) * 0.75f;
        float brace = (ProceduralCurves.Pin(s, 1.05f, 1.98f, 0.14f) + (held ? 0f : ProceduralCurves.Pin(s, 2.70f, 3.42f, 0.12f))) * 0.75f;

        return new Sample
        {
            Hip = hip, Root = root, Hand = left, Support = right, Boot = a, Trail = b,
            Normal = firstNormal, TrailNormal = secondNormal,
            Grip = Math.Clamp(grip, 0f, 1f), Brace = Math.Clamp(brace, 0f, 1f),
            Plant = Math.Clamp(plant, 0f, 1f), Rest = Math.Clamp(rest, 0f, 1f),
            Lean = lean, Pelvis = pelvis, Gaze = gaze, Direction = direction,
            Tip = tip, Push = 0.55f * ProceduralCurves.Impulse(s, 1.45f, 1.98f)
        };
    }

    private Sample EvaluateExit(float e, in Matrix relative, float yaw, float opening, bool held)
    {
        float heading = MathF.Cos(yaw), c = MathF.Abs(heading), z = MathF.Sin(yaw);
        Vector2 Project(Vector3 p) => new(p.X * c + p.Z * z, p.Y);
        Vector2 seated = new(seat.X * c, seat.Y);
        Vector2 seatHip = seated + new Vector2(.134f, .294f);
        float floor = start.Y - height, spread = .11f * height;
        float standHipY = floor + height * .772f;
        float awayDir = start.X > StanceX ? 1f : -1f;

        float walkRaw = walk <= 0f ? 1f : Math.Clamp((e - ExitFinish) / walk, 0f, 1f);
        float walkU = ProceduralCurves.MinimumJerk(walkRaw);
        float cycle = walkU * (strides + .5f);
        float walkFade = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, ExitFinish - 0.12f, ExitFinish + 0.12f));
        float gait = MathF.Sin(cycle * MathF.Tau) * walkFade;
        const float direction = -1f;
        float grounded = GroundWeightExit(e);

        // 1. Single continuous monotone cubic Hermite spline for Exit Hip (seat -> sill -> snow cushion -> clean standing!).
        Span<(float T, Vector2 P)> exitHipTrack = stackalloc (float, Vector2)[]
        {
            (0.00f, seatHip),
            (0.55f, seatHip + new Vector2(-0.08f, -0.01f)),
            (1.18f, new Vector2(-2.86f, 1.10f)),                     // pivot cleanly out through doorway
            (1.75f, new Vector2(-2.84f, MathF.Max(standHipY + 0.04f, 0.88f))), // tall poised step-down onto cab step
            (2.24f, new Vector2(-2.72f, standHipY - 0.045f)),        // gentle knee-bend landing in snow
            (2.82f, new Vector2(StanceX, standHipY)),                // rise smoothly back to upright stance
            (ExitFinish, new Vector2(StanceX, standHipY))
        };
        Vector2 exitHip = ProceduralCurves.EvalVec2(exitHipTrack, e);
        Vector2 walkHip = new(
            MathHelper.Lerp(StanceX, start.X, walkU),
            standHipY + height * 0.014f * gait * gait);
        Vector2 hip = Vector2.Lerp(exitHip, walkHip, walkFade);
        hip = Vector2.Lerp(hip, Ground(hip, in relative), grounded);

        // 2. Smooth monotone splines for Exit Lean, Pelvis, Gaze -> ending at exact 0.0 upright for seamless ragdoll release!
        Span<(float T, float V)> exitLeanTrack = stackalloc (float, float)[]
        {
            (0.00f, -0.08f),
            (0.55f,  held ? 0.06f : 0.10f),  // push door open
            (1.25f,  0.24f),                 // duck under cab roof
            (2.15f,  0.20f),                 // absorb landing
            (2.85f,  0.06f),                 // shut door
            (3.45f,  0.00f),                 // upright standing for clean Release()
            (ExitFinish, 0.00f)
        };
        Span<(float T, float V)> exitPelvisTrack = stackalloc (float, float)[]
        {
            (0.00f,  0.08f),
            (1.20f, -0.12f),
            (2.15f, -0.14f),
            (2.90f,  0.00f),
            (ExitFinish, 0.00f)
        };
        Span<(float T, float V)> exitGazeTrack = stackalloc (float, float)[]
        {
            (0.00f, -0.06f),
            (0.50f, -0.14f),                 // look at door
            (1.45f,  0.34f),                 // look down at step & snow
            (2.35f,  0.10f),                 // recover horizon
            (3.30f,  0.00f),                 // neutral level gaze
            (ExitFinish, 0.00f)
        };
        hip.Y -= .035f * ProceduralCurves.Impulse(e, 1.99f, 2.52f);
        float lean = ProceduralCurves.EvalScalar(exitLeanTrack, e);
        float pelvis = ProceduralCurves.EvalScalar(exitPelvisTrack, e);
        float gaze = ProceduralCurves.EvalScalar(exitGazeTrack, e);

        float rootRiseU = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, 0.65f, 1.45f));
        Vector2 root = Vector2.Lerp(seated, hip + new Vector2(0f, height * .228f), rootRiseU);

        // 3. Feet exit sequence: Footwell -> Step/Sill -> Snow -> Stance -> Walk.
        bool mirrored = heading < 0f;
        Vector2 foothold = Project(Step(mirrored));
        Vector2 sill = Project(Sill);

        Vector2 a = Project(FrontRest);
        Vector2 b = Project(RearRest);

        float aToStep = ProceduralCurves.Window(e, 0.85f, 1.38f);
        float bToSill = ProceduralCurves.Window(e, 0.55f, 1.05f);
        float aToSnow = ProceduralCurves.Window(e, 1.48f, 2.00f);
        float bToSnow = ProceduralCurves.Window(e, 1.56f, 2.14f);
        float aToStance = ProceduralCurves.Window(e, 2.35f, 2.90f);
        float bToStance = ProceduralCurves.Window(e, 2.65f, 3.22f);

        a = ProceduralCurves.FootStepArc(a, foothold, aToStep, 0.060f, 1f, 0.022f);
        a = ProceduralCurves.FootStepArc(a, Ground(new Vector2(LaunchX, floor), in relative), aToSnow, 0.036f, 1f, 0.018f);
        a = ProceduralCurves.FootStepArc(a, Ground(new Vector2(StanceX - spread, floor), in relative), aToStance, 0.065f, 1f, 0.020f);

        b = ProceduralCurves.FootStepArc(b, sill, bToSill, 0.045f, 1f, 0.018f);
        b = ProceduralCurves.FootStepArc(b, Ground(new Vector2(-2.54f, floor), in relative), bToSnow, 0.028f, 1f, 0.016f);
        b = ProceduralCurves.FootStepArc(b, Ground(new Vector2(StanceX + spread, floor), in relative), bToStance, 0.065f, 1f, 0.020f);

        Vector2 walkA = Ground(WalkFoot(cycle, awayDir > 0f, -spread, StanceX, start.X, floor, out float walkPlant), in relative);
        Vector2 walkB = Ground(WalkFoot(cycle, awayDir < 0f, spread, StanceX, start.X, floor, out float walkRest), in relative);
        if (walkFade > 0f)
        {
            a = Vector2.Lerp(a, walkA, walkFade);
            b = Vector2.Lerp(b, walkB, walkFade);
        }

        float plant = (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, 0.76f, 0.94f)))
                      + ProceduralCurves.Pin(e, 1.38f, 1.50f, 0.14f)
                      + ProceduralCurves.Pin(e, 2.02f, 2.32f, 0.14f)
                      + ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, 2.90f, 3.12f)) * (1f - walkFade)
                      + walkPlant * walkFade;
        float rest = (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, 0.46f, 0.64f)))
                     + ProceduralCurves.Pin(e, 1.05f, 1.74f, 0.14f)
                     + ProceduralCurves.Pin(e, 2.30f, 2.62f, 0.14f)
                     + ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, 3.22f, 3.44f)) * (1f - walkFade)
                     + walkRest * walkFade;

        Vector2 normal = Vector2.Normalize(Vector2.TransformNormal(Vector2.UnitY, relative));
        Vector2 stepNormal = Vector2.Normalize(new Vector2(mirrored ? .1028f : .091f, 1f));
        Vector2 footwell = Vector2.Normalize(new(.2215f, 1f));
        Vector2 firstNormal = Vector2.Lerp(Vector2.Lerp(footwell, stepNormal, ProceduralCurves.MinimumJerk(aToStep)), normal, ProceduralCurves.MinimumJerk(aToSnow));
        Vector2 secondNormal = Vector2.Lerp(Vector2.Lerp(footwell, new(.10051f, .99451f), ProceduralCurves.MinimumJerk(bToSill)), normal, ProceduralCurves.MinimumJerk(bToSnow));

        // 4. Anatomically reachable Exit Hands (door follow clamped to reachable swing arc, zero rear T-pose!):
        Vector2 innerPull = Project(InnerPull);
        Vector2 cabBrace = Project(CabBrace);
        Vector2 latch = Project(OnLeaf(Handle, SoftDoorFollow(opening, 0.16f)));
        float swing = gait * .085f;
        Vector2 walkLeftRest = hip + new Vector2(awayDir * (.07f + swing), -.085f);
        Vector2 walkRightRest = hip + new Vector2(awayDir * (.04f - swing), -.095f);

        Vector2 left = seated + new Vector2(-.287f, .433f);
        Vector2 right = seated + new Vector2(-.241f, .538f);

        left = ProceduralCurves.HandReachArc(left, Project(TopPost), ProceduralCurves.Window(e, 0.36f, 0.96f), lift: 0.018f, bulgeX: -0.01f);
        if (!held)
        {
            left = ProceduralCurves.HandReachArc(left, latch, ProceduralCurves.Window(e, 1.98f, 2.58f), lift: 0.020f, bulgeX: 0.01f);
            left = ProceduralCurves.HandReachArc(left, walkLeftRest, ProceduralCurves.Window(e, 3.12f, ExitFinish), lift: 0.015f, bulgeX: 0f);
        }
        else
        {
            left = ProceduralCurves.HandReachArc(left, walkLeftRest, ProceduralCurves.Window(e, 1.98f, 2.70f), lift: 0.015f, bulgeX: 0f);
        }

        if (!held)
            right = ProceduralCurves.HandReachArc(right, innerPull, ProceduralCurves.Window(e, 0.00f, 0.48f), lift: 0.012f, bulgeX: 0f);
        right = ProceduralCurves.HandReachArc(right, cabBrace, ProceduralCurves.Window(e, 0.85f, 1.48f), lift: 0.014f, bulgeX: 0f);
        right = ProceduralCurves.HandReachArc(right, walkRightRest, ProceduralCurves.Window(e, 1.90f, 2.58f), lift: 0.015f, bulgeX: 0f);

        float exitStartPinU = 1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, 0.00f, 0.30f));
        left = Vector2.Lerp(SoftReach(hip, lean, left), left, exitStartPinU);
        right = Vector2.Lerp(SoftReach(hip, lean, right), right, exitStartPinU);

        float grip = (ProceduralCurves.Pin(e, 0.90f, 1.92f, 0.14f) + (held ? 0f : ProceduralCurves.Pin(e, 2.42f, 3.12f, 0.12f))) * 0.75f;
        float brace = ((held ? 0f : ProceduralCurves.Pin(e, 0.28f, 0.88f, 0.12f)) + ProceduralCurves.Pin(e, 1.40f, 1.96f, 0.14f)) * 0.75f;

        return new Sample
        {
            Hip = hip, Root = root, Hand = left, Support = right, Boot = a, Trail = b,
            Normal = firstNormal, TrailNormal = secondNormal,
            Grip = Math.Clamp(grip, 0f, 1f), Brace = Math.Clamp(brace, 0f, 1f),
            Plant = Math.Clamp(plant, 0f, 1f), Rest = Math.Clamp(rest, 0f, 1f),
            Lean = lean, Pelvis = pelvis, Gaze = gaze, Direction = direction,
            Tip = 0f, Push = 0.25f * ProceduralCurves.Impulse(e, 1.85f, 2.45f)
        };
    }

    private static HumanoidEffector Boot(Vector2 target, Vector2 normal, float weight) =>
        new() { Active = true, Target = target, SurfaceNormal = normal, Angle = MathF.Atan2(-normal.X, normal.Y), Contact = weight };

    internal static void Compose(HumanoidSkeleton rig, in Sample sample, float ratio, float direction, float rotation, Vector2 origin, ref HumanoidPose pose)
    {
        Matrix m = Matrix.CreateScale(ratio * direction, ratio, 1) * Matrix.CreateRotationZ(rotation);
        Vector2 Point(Vector2 p) => origin + Vector2.TransformNormal(p, m);
        Vector2 Normal(Vector2 n) => Vector2.Normalize(Vector2.TransformNormal(n, m));
        float facing = sample.Direction * direction;
        pose = default;
        pose.Direction = facing;
        pose.Collider = Point(sample.Root);
        pose.ColliderAngle = rotation;
        pose.ColliderMode = HumanoidColliderMode.Disabled;
        pose.TorsoAngle = rotation - facing * sample.Lean;
        pose.WaistAngle = rotation - facing * sample.Pelvis;
        pose.HeadAngle = rotation - facing * sample.Gaze;
        pose.Torso = Point(sample.Hip) + HumanoidPoseSolver.Rotate(rig.AnchorOnChild(HumanoidBone.Waist), pose.WaistAngle)
            - HumanoidPoseSolver.Rotate(rig.AnchorOnParent(HumanoidBone.Waist), pose.TorsoAngle);
        pose.LeftHand = HumanoidEffector.At(Point(sample.Hand), contact: sample.Grip);
        pose.RightHand = HumanoidEffector.At(Point(sample.Support), contact: sample.Brace);
        pose.LeftFoot = Boot(Point(sample.Boot), Normal(sample.Normal), sample.Plant);
        pose.RightFoot = Boot(Point(sample.Trail), Normal(sample.TrailNormal), sample.Rest);
        pose.LeftFoot.Angle -= facing * sample.Tip;
        pose.RightFoot.Angle -= facing * (sample.Tip + sample.Push);
        pose.LeftArmAngle = pose.RightArmAngle = pose.LeftThighAngle = pose.RightThighAngle = rotation;
        pose.AuthoredTrajectory = pose.ExtendedHipFlexion = true;
        pose.FreeLimbAngularSpeed = 7.5f;
    }
}
