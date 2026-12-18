using System;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;

namespace Vostok.Vehicles.Animation;

// Steering column and rim measured on the intact C-4310 mesh, in model metres.
// Contact points slide around the rim on large inputs so the wrists never wind up.
internal static class C4310SteeringWheel
{
    internal static readonly Vector3 Centre = new(-3.046095f, 1.53165f, .6078f);
    internal static readonly Vector3 Axis = Vector3.Normalize(new(.64f, .768375f, 0));
    private static readonly Vector3 Up = new(-Axis.Y, Axis.X, 0);
    internal static float Rotation(float lockFraction) => Math.Clamp(lockFraction, -1f, 1f) * (1.75f * MathF.Tau);
    internal static Vector2 Grip(float angle, float yaw)
    {
        var (sin, cos) = MathF.SinCos(angle);
        Vector3 p = Centre + (Up * sin + Vector3.UnitZ * cos) * .208f;
        float heading = MathF.Cos(yaw);
        return new(p.X * MathF.Abs(heading) + MathF.Sin(yaw) * p.Z * (heading < 0 ? -1 : 1), p.Y);
    }
}

internal enum C4310Phase : byte
{
    Outside, Approaching, Opening, Climbing, Entering, Closing, Seated, Leaving, Descending
}

internal readonly struct C4310Transit
{
    private const float U = C4310CabMotion.Units;
    private const float RearWalkMps = 1.28f;
    private readonly C4310CabMotion front;
    private readonly Vector2 start, seat;
    private readonly float height, scale, depth;
    internal readonly int Index;
    internal readonly float Duration, ExitDuration, Approach;
    internal readonly Vector2 Profile;
    internal bool Active => Duration > 0f;
    internal static float Stance(int index) => index < 2 ? C4310CabMotion.StanceX * U : 673f;
    internal static float Step(int index) => index < 2 ? C4310CabMotion.LaunchX * U : 570f;

    internal static float DoorOffset(int index, float yaw)
    {
        var door = C4310Leaf.At(C4310Leaf.Side(index, MathF.Cos(yaw) < 0));
        return U * ((MathF.Abs(MathF.Cos(yaw)) - 1) * door.Centre.X + MathF.Sin(yaw) * MathF.Abs(door.Shape.Pivot.Z));
    }

    internal C4310Transit(int index, Vector2 localStart, Vector2 localSeat, float localHeight, float metresPerUnit,
        float seatDepth, Vector2 profile, float yaw)
    {
        Index = index;
        localStart.X -= DoorOffset(index, yaw);
        start = localStart / U;
        seat = localSeat / U;
        depth = seatDepth / U;
        height = localHeight / U;
        scale = U * metresPerUnit;
        Profile = profile;
        if (index < 2)
        {
            front = new(localStart, localSeat, localHeight, metresPerUnit);
            Approach = front.Approach;
            Duration = front.Duration;
            ExitDuration = front.ExitDuration;
        }
        else
        {
            Approach = .20f + MathF.Abs(start.X - Stance(index) / U) * scale / RearWalkMps;
            Duration = Approach + C4310CabMotion.Finish;
            ExitDuration = C4310CabMotion.ExitFinish + Approach;
        }
    }

    internal float TotalDuration(bool exiting) => exiting ? ExitDuration : Duration;

    /// <summary>
    /// Entry returns s in [-Approach .. Finish]; Exit returns forward exit seconds e in [0 .. ExitFinish + Approach].
    /// </summary>
    internal float Seconds(float t, bool exiting) =>
        exiting
            ? Math.Clamp(t, 0f, 1f) * ExitDuration
            : Math.Clamp(t, 0f, 1f) * Duration - Approach;

    internal static C4310Phase Phase(float seconds, bool exiting)
    {
        if (exiting)
        {
            if (seconds < C4310CabMotion.ExitOpen) return C4310Phase.Opening;
            if (seconds < C4310CabMotion.ExitCross) return C4310Phase.Leaving;
            if (seconds < 2.38f) return C4310Phase.Descending;
            if (seconds < C4310CabMotion.ExitLatch) return C4310Phase.Closing;
            return C4310Phase.Outside;
        }
        if (seconds < 0f) return C4310Phase.Approaching;
        if (seconds < C4310CabMotion.Stop) return C4310Phase.Opening;
        if (seconds < C4310CabMotion.Cross) return C4310Phase.Climbing;
        if (seconds < C4310CabMotion.Shut) return C4310Phase.Entering;
        if (seconds < C4310CabMotion.Latch) return C4310Phase.Closing;
        return C4310Phase.Seated;
    }

    internal static float Opening(float seconds, bool exiting = false) =>
        exiting ? C4310CabMotion.OpeningExit(seconds) : C4310CabMotion.OpeningEnter(seconds);

    internal static float GroundWeight(float seconds, bool exiting) =>
        exiting ? C4310CabMotion.GroundWeightExit(seconds) : C4310CabMotion.GroundWeightEnter(seconds);

    internal bool Moving(float from, float to, bool exiting) =>
        Opening(Seconds(from, exiting), exiting) != Opening(Seconds(to, exiting), exiting);

    private C4310CabMotion.Sample RearEnter(float s, in Matrix relative, float opening, bool held, bool mirrored)
    {
        float floor = start.Y - height;
        float stance = Stance(Index) / U;
        float walkDist = MathF.Abs(start.X - stance);
        float walkAmp = Math.Clamp(walkDist / 0.45f, 0f, 1f);
        float walkU = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, -Approach, -.06f));
        float swing = walkAmp * MathF.Sin(walkU * MathF.Tau) * (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, -0.18f, 0.04f)));
        float ground = C4310CabMotion.GroundWeightEnter(s);

        Span<(float T, Vector2 P)> rootTrack = stackalloc (float, Vector2)[]
        {
            (0.00f, new Vector2(stance, floor + height)),
            (1.10f, new Vector2(2.96f, floor + height * .92f)),
            (1.85f, new Vector2(2.84f, .29f + height * .90f)),
            (2.50f, new Vector2(2.72f, .92f + height * .69f)),
            (3.35f, seat),
            (C4310CabMotion.Finish, seat)
        };
        Vector2 walkRoot = new(MathHelper.Lerp(start.X, stance, walkU), floor + height + .016f * swing * swing);
        float enterU = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, -0.06f, 0.12f));
        Vector2 root = Vector2.Lerp(walkRoot, ProceduralCurves.EvalVec2(rootTrack, s), enterU);
        root = Vector2.Lerp(root, Vector2.Transform(root * U, relative) / U, ground);

        float sitU = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 2.45f, 3.35f));
        Vector2 hip = root + Vector2.UnitY * MathHelper.Lerp(-height * .246f, .29f, sitU);

        Vector2 a = new(MathHelper.Lerp(start.X, stance, walkU) - .11f + swing * .12f, floor + MathF.Max(0f, swing) * .085f);
        Vector2 b = new(a.X + .22f - swing * .24f, floor + MathF.Max(0f, -swing) * .085f);
        a = Vector2.Transform(ProceduralCurves.FootStepArc(a, new Vector2(2.83f, floor), ProceduralCurves.Window(s, 0.60f, 1.05f), .085f, -1f, .022f) * U, relative) / U;
        b = Vector2.Transform(ProceduralCurves.FootStepArc(b, new Vector2(3.03f, floor), ProceduralCurves.Window(s, 0.90f, 1.35f), .088f, -1f, .022f) * U, relative) / U;
        a = ProceduralCurves.FootStepArc(a, new Vector2(2.78f, .29f), ProceduralCurves.Window(s, 1.25f, 1.78f), .115f, -1f, .035f);
        b = ProceduralCurves.FootStepArc(b, new Vector2(2.69f, .92f), ProceduralCurves.Window(s, 1.80f, 2.35f), .105f, -1f, .032f);
        a = ProceduralCurves.FootStepArc(a, new Vector2(2.79f, .92f), ProceduralCurves.Window(s, 2.25f, 2.75f), .075f, -1f, .022f);
        a = ProceduralCurves.FootStepArc(a, seat + new Vector2(-.34f, -.26f), ProceduralCurves.Window(s, 2.75f, 3.40f), .068f, -1f, .018f);
        b = ProceduralCurves.FootStepArc(b, seat + new Vector2(-.21f, -.26f), ProceduralCurves.Window(s, 2.85f, 3.48f), .055f, -1f, .015f);

        var leaf = C4310Leaf.At(mirrored ? 3 : 2);
        var grip = leaf.Position(opening <= 0f ? 0f : 0.16f * MathF.Tanh(opening / 0.16f));
        Vector2 handle = new(grip.X, grip.Y);

        Vector2 hand = hip + new Vector2(-.14f + .06f * swing, -.075f);
        if (!held) hand = ProceduralCurves.HandReachArc(hand, handle, ProceduralCurves.Window(s, -.18f, .44f), .020f, .01f);
        hand = ProceduralCurves.HandReachArc(hand, new Vector2(2.62f, 1.24f), ProceduralCurves.Window(s, 0.85f, 1.50f), .020f, -.01f);
        hand = ProceduralCurves.HandReachArc(hand, hip + new Vector2(-.24f, .08f), ProceduralCurves.Window(s, 2.38f, 3.20f), .018f, 0f);

        Vector2 brace = ProceduralCurves.HandReachArc(hip + new Vector2(-.10f - .06f * swing, -.085f), new Vector2(3.04f, 1.16f), ProceduralCurves.Window(s, 0.55f, 1.18f), .018f, .01f);
        brace = ProceduralCurves.HandReachArc(brace, new Vector2(2.84f, 1.26f), ProceduralCurves.Window(s, 1.58f, 2.18f), .018f, 0f);
        brace = ProceduralCurves.HandReachArc(brace, hip + new Vector2(-.18f, .06f), ProceduralCurves.Window(s, 2.78f, 3.50f), .018f, 0f);

        Span<(float T, float V)> leanTrack = stackalloc (float, float)[]
        {
            (0.00f, 0.00f), (1.15f, 0.24f), (2.25f, 0.22f), (3.30f, -0.10f), (C4310CabMotion.Finish, -0.10f)
        };
        float lean = ProceduralCurves.EvalScalar(leanTrack, s);
        hand = C4310CabMotion.SoftReach(hip, lean, hand);
        brace = C4310CabMotion.SoftReach(hip, lean, brace);

        float plant = 1f - ProceduralCurves.Pin(s, 1.25f, 1.78f, 0.14f) - ProceduralCurves.Pin(s, 2.25f, 2.75f, 0.14f);
        float rest = 1f - ProceduralCurves.Pin(s, 1.80f, 2.35f, 0.14f) - ProceduralCurves.Pin(s, 2.85f, 3.48f, 0.14f);

        Span<(float T, float V)> gazeTrack = stackalloc (float, float)[]
        {
            (-0.20f, 0.00f), (0.30f, -0.16f), (1.40f, 0.24f), (2.50f, 0.12f), (3.40f, -0.06f), (C4310CabMotion.Finish, -0.06f)
        };

        return new C4310CabMotion.Sample
        {
            Root = root, Hip = hip, Hand = hand, Support = brace, Boot = a, Trail = b,
            Direction = s < -.12f && start.X < stance ? 1f : -1f,
            Normal = Vector2.UnitY, TrailNormal = Vector2.UnitY,
            Plant = Math.Clamp(plant, 0f, 1f), Rest = Math.Clamp(rest, 0f, 1f),
            Grip = (held ? 0f : ProceduralCurves.Pin(s, 0.34f, 0.82f, 0.14f)) * 0.75f,
            Brace = ProceduralCurves.Pin(s, 1.15f, 2.55f, 0.16f) * 0.75f,
            Lean = lean,
            Gaze = ProceduralCurves.EvalScalar(gazeTrack, s)
        };
    }

    private C4310CabMotion.Sample RearExit(float e, in Matrix relative, float opening, bool held, bool mirrored)
    {
        float floor = start.Y - height;
        float stance = Stance(Index) / U;
        float walkDist = MathF.Abs(start.X - stance);
        float walkAmp = Math.Clamp(walkDist / 0.45f, 0f, 1f);
        float walkSpan = MathF.Max(0.28f, Approach - 0.20f);
        float walkU = Approach <= 0.20f ? 1f : ProceduralCurves.MinimumJerk(Math.Clamp((e - C4310CabMotion.ExitFinish) / walkSpan, 0f, 1f));
        float walkFade = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, C4310CabMotion.ExitFinish - 0.12f, C4310CabMotion.ExitFinish + 0.14f));
        float swing = walkAmp * MathF.Sin(walkU * MathF.Tau) * walkFade;
        float ground = C4310CabMotion.GroundWeightExit(e);

        Span<(float T, Vector2 P)> exitRootTrack = stackalloc (float, Vector2)[]
        {
            (0.00f, seat),
            (1.10f, new Vector2(2.76f, .92f + height * .72f)),
            (1.68f, new Vector2(2.86f, .29f + height * .86f)),
            (2.26f, new Vector2(2.94f, floor + height * .92f)),
            (2.95f, new Vector2(stance, floor + height)),
            (C4310CabMotion.ExitFinish, new Vector2(stance, floor + height))
        };
        Vector2 root = ProceduralCurves.EvalVec2(exitRootTrack, e);
        Vector2 walkRoot = new(MathHelper.Lerp(stance, start.X, walkU), floor + height + .016f * swing * swing);
        root = Vector2.Lerp(root, walkRoot, walkFade);
        root = Vector2.Lerp(root, Vector2.Transform(root * U, relative) / U, ground);

        float riseU = ProceduralCurves.MinimumJerk(ProceduralCurves.Window(e, 0.55f, 1.35f));
        Vector2 hip = root + Vector2.UnitY * MathHelper.Lerp(.29f, -height * .246f, riseU);

        Vector2 a = seat + new Vector2(-.34f, -.26f);
        Vector2 b = seat + new Vector2(-.21f, -.26f);
        a = ProceduralCurves.FootStepArc(a, new Vector2(2.78f, .92f), ProceduralCurves.Window(e, 0.44f, 1.02f), .045f, 1f, .016f);
        a = ProceduralCurves.FootStepArc(a, new Vector2(2.80f, .29f), ProceduralCurves.Window(e, 1.04f, 1.54f), .048f, 1f, .016f);
        a = ProceduralCurves.FootStepArc(a, Vector2.Transform(new Vector2(2.88f, floor) * U, relative) / U, ProceduralCurves.Window(e, 1.56f, 2.08f), .030f, 1f, .016f);
        a = ProceduralCurves.FootStepArc(a, Vector2.Transform(new Vector2(stance - .11f, floor) * U, relative) / U, ProceduralCurves.Window(e, 2.48f, 3.08f), .062f, 1f, .018f);

        b = ProceduralCurves.FootStepArc(b, new Vector2(2.69f, .92f), ProceduralCurves.Window(e, 0.56f, 1.14f), .042f, 1f, .016f);
        b = ProceduralCurves.FootStepArc(b, Vector2.Transform(new Vector2(3.06f, floor) * U, relative) / U, ProceduralCurves.Window(e, 1.66f, 2.26f), .028f, 1f, .016f);
        b = ProceduralCurves.FootStepArc(b, Vector2.Transform(new Vector2(stance + .11f, floor) * U, relative) / U, ProceduralCurves.Window(e, 2.70f, 3.30f), .062f, 1f, .018f);

        if (walkFade > 0f)
        {
            Vector2 wa = Vector2.Transform(new Vector2(MathHelper.Lerp(stance, start.X, walkU) - .11f + swing * .12f, floor + MathF.Max(0f, swing) * .085f) * U, relative) / U;
            Vector2 wb = Vector2.Transform(new Vector2(MathHelper.Lerp(stance, start.X, walkU) + .11f - swing * .12f, floor + MathF.Max(0f, -swing) * .085f) * U, relative) / U;
            a = Vector2.Lerp(a, wa, walkFade);
            b = Vector2.Lerp(b, wb, walkFade);
        }

        var leaf = C4310Leaf.At(mirrored ? 3 : 2);
        var grip = leaf.Position(opening <= 0f ? 0f : 0.16f * MathF.Tanh(opening / 0.16f));
        Vector2 handle = new(grip.X, grip.Y);

        Vector2 hand = hip + new Vector2(-.22f, .08f);
        if (!held) hand = ProceduralCurves.HandReachArc(hand, Vector2.Lerp(new Vector2(2.68f, 1.22f), handle, 0.45f), ProceduralCurves.Window(e, 0.00f, 0.65f), .014f, 0f);
        hand = ProceduralCurves.HandReachArc(hand, new Vector2(2.66f, 1.24f), ProceduralCurves.Window(e, 0.85f, 1.42f), .018f, 0f);
        if (!held)
        {
            hand = ProceduralCurves.HandReachArc(hand, handle, ProceduralCurves.Window(e, 2.15f, 2.68f), .018f, 0f);
            hand = ProceduralCurves.HandReachArc(hand, hip + new Vector2(.08f + .06f * swing, -.08f), ProceduralCurves.Window(e, 3.18f, C4310CabMotion.ExitFinish), .018f, 0f);
        }
        else
        {
            hand = ProceduralCurves.HandReachArc(hand, hip + new Vector2(.08f + .06f * swing, -.08f), ProceduralCurves.Window(e, 2.05f, 2.75f), .018f, 0f);
        }

        Vector2 brace = ProceduralCurves.HandReachArc(hip + new Vector2(-.18f, .06f), new Vector2(2.86f, 1.26f), ProceduralCurves.Window(e, 0.58f, 1.18f), .018f, 0f);
        brace = ProceduralCurves.HandReachArc(brace, new Vector2(3.04f, 1.16f), ProceduralCurves.Window(e, 1.32f, 1.88f), .018f, 0f);
        brace = ProceduralCurves.HandReachArc(brace, hip + new Vector2(.05f - .06f * swing, -.085f), ProceduralCurves.Window(e, 2.08f, 2.80f), .018f, 0f);

        Span<(float T, float V)> exitLeanTrack = stackalloc (float, float)[]
        {
            (0.00f, -0.06f), (1.15f, 0.22f), (2.25f, 0.14f), (3.15f, 0.00f), (C4310CabMotion.ExitFinish, 0.00f)
        };
        float lean = ProceduralCurves.EvalScalar(exitLeanTrack, e);
        hand = C4310CabMotion.SoftReach(hip, lean, hand);
        brace = C4310CabMotion.SoftReach(hip, lean, brace);

        float plant = 1f - ProceduralCurves.Pin(e, 1.02f, 1.48f, 0.14f) - ProceduralCurves.Pin(e, 1.54f, 2.04f, 0.14f) - ProceduralCurves.Pin(e, 2.48f, 3.08f, 0.14f);
        float rest = 1f - ProceduralCurves.Pin(e, 1.66f, 2.24f, 0.14f) - ProceduralCurves.Pin(e, 2.70f, 3.30f, 0.14f);
        float away = start.X > stance ? 1f : -1f;
        // Face outward while stepping down, turn toward the rear door while shutting it, then face walk direction.
        float exitDir = e > 3.16f ? away : (!held && e > 2.22f ? -1f : 1f);

        Span<(float T, float V)> exitGazeTrack = stackalloc (float, float)[]
        {
            (0.00f, 0.00f), (1.50f, 0.30f), (2.40f, 0.06f), (3.25f, 0.00f), (C4310CabMotion.ExitFinish, 0.00f)
        };

        return new C4310CabMotion.Sample
        {
            Root = root, Hip = hip, Hand = hand, Support = brace, Boot = a, Trail = b,
            Direction = exitDir,
            Normal = Vector2.UnitY, TrailNormal = Vector2.UnitY,
            Plant = Math.Clamp(plant, 0f, 1f), Rest = Math.Clamp(rest, 0f, 1f),
            Grip = (held ? 0f : ProceduralCurves.Pin(e, 0.28f, 0.82f, 0.14f) + ProceduralCurves.Pin(e, 2.46f, 3.12f, 0.14f)) * 0.75f,
            Brace = ProceduralCurves.Pin(e, 1.15f, 2.00f, 0.16f) * 0.75f,
            Lean = lean,
            Gaze = ProceduralCurves.EvalScalar(exitGazeTrack, e)
        };
    }

    internal C4310CabMotion.Sample Evaluate(float s, bool exiting, in Matrix relative, float yaw, float opening, bool held, float steering = 0)
    {
        var p = Index < 2
            ? front.Evaluate(s, exiting, in relative, MathF.Cos(yaw) < 0 ? MathF.PI : 0, opening, held)
            : exiting
                ? RearExit(s, in relative, opening, held, MathF.Cos(yaw) < 0)
                : RearEnter(s, in relative, opening, held, MathF.Cos(yaw) < 0);

        float first = start.Y - height;
        float floorShift;
        float ground = GroundWeight(s, exiting);

        if (!exiting)
        {
            float walk = Math.Clamp((s + Approach) / MathF.Max(.01f, Approach - .20f), 0f, 1f);
            float atDoor = MathHelper.Lerp(first, Profile.X / U, walk);
            float floor = MathHelper.Lerp(atDoor, Profile.Y / U, ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 0.55f, 1.32f)));
            floorShift = floor - first;
            p.Root.Y += floorShift * ground;
            p.Hip.Y += floorShift * ground;
            p.Boot.Y += floorShift * (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 1.18f, 1.72f)));
            p.Trail.Y += floorShift * (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 1.75f, 2.32f)));
            p.Hand.Y += floorShift * (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, -.08f, .34f)));
            p.Support.Y += floorShift * (1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 0.55f, 1.05f)));
        }
        else
        {
            float walkOut = Math.Clamp((s - C4310CabMotion.ExitFinish) / MathF.Max(.01f, Approach - .20f), 0f, 1f);
            float atDoor = MathHelper.Lerp(Profile.Y / U, Profile.X / U, ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 2.20f, 3.05f)));
            float floor = MathHelper.Lerp(atDoor, first, walkOut);
            floorShift = floor - first;
            p.Root.Y += floorShift * ground;
            p.Hip.Y += floorShift * ground;
            p.Boot.Y += floorShift * ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 1.52f, 2.02f));
            p.Trail.Y += floorShift * ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 1.78f, 2.30f));
            p.Hand.Y += floorShift * ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 2.10f, 2.95f));
            p.Support.Y += floorShift * ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 2.00f, 2.65f));
        }

        float projection = MathF.Abs(MathF.Cos(yaw));
        float seatedX = seat.X * (projection - 1f) + MathF.Sin(yaw) * depth * (MathF.Cos(yaw) < 0 ? -1f : 1f);
        float planeBlend = exiting
            ? 1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 0.70f, 1.65f))
            : ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 1.80f, 2.75f));
        float offset = MathHelper.Lerp(DoorOffset(Index, yaw) / U, seatedX, planeBlend);

        p.Root.X += offset; p.Hip.X += offset; p.Boot.X += offset; p.Trail.X += offset;
        p.Hand.X += offset; p.Support.X += offset;

        float settled = exiting
            ? 1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 0f, .55f))
            : ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 2.50f, 3.55f));
        float rightSettled = exiting
            ? 1f - ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 0f, .28f))
            : ProceduralCurves.MinimumJerk(ProceduralCurves.Window(s, 3.44f, C4310CabMotion.Finish));

        if (Index == 1)
        {
            p.Hand = Vector2.Lerp(p.Hand, p.Hip + new Vector2(-.31f, .095f), settled);
            p.Support = Vector2.Lerp(p.Support, p.Hip + new Vector2(-.17f, .06f), rightSettled);
            p.Lean -= .08f * settled;
            p.Gaze += .09f * settled;
        }
        if (Index == 0)
        {
            float sweep = .82f * MathF.Sin(C4310SteeringWheel.Rotation(steering));
            p.Hand = Vector2.Lerp(p.Hand, C4310SteeringWheel.Grip(.69f - sweep, yaw), settled);
            p.Support = Vector2.Lerp(p.Support, C4310SteeringWheel.Grip(MathF.PI - .08f - sweep, yaw), rightSettled);
        }
        return p;
    }

    internal void Pose(HumanoidSkeleton rig, float s, bool exiting, in Matrix relative, float yaw, float opening,
        float direction, float rotation, Vector2 origin, float headRadius, ref HumanoidPose pose, bool held = false, float steering = 0)
    {
        var p = Evaluate(s, exiting, in relative, yaw, opening, held, steering);
        C4310CabMotion.Compose(rig, in p, scale, direction, rotation, origin, ref pose);
        pose.BehindVehicle = exiting ? s <= C4310CabMotion.ExitCross : s >= C4310CabMotion.Cross;
        pose.ColliderIndex = C4310CabMotion.Collider(s, exiting);
        pose.VisibleBones = pose.CollidingBones = HumanoidBones.All;
        bool limitHead = exiting ? s <= C4310CabMotion.ExitCross + 0.35f : s >= 1.65f;
        if (limitHead)
        {
            pose.LimitHead = true;
            pose.CeilingNormal = new(-MathF.Sin(rotation), MathF.Cos(rotation));
            pose.CeilingOffset = Vector2.Dot(origin, pose.CeilingNormal) + (Index < 2 ? 2.028f : 2.55f) * scale - headRadius;
        }
    }
}
