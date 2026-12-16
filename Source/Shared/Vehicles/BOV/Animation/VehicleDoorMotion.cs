using System;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal readonly struct VehicleDoorMotion
{
    internal const float WalkMetresPerSecond = 1.4f, ClimbSeconds = 2.5f, StepRiseShare = .35f, StepReachShare = .26f, EnterShare = .56f, LadderEnd = .44f;
    internal const float WalkStanceShare = .58f, ExitWalkSwingShare = 1f - WalkStanceShare;
    internal const float StrideShare = .85f;
    private const float ShoulderRise = .12f;
    private const float InteriorAt = .62f, QuinticPeak = 1.875f, SillCrouchShare = .76f, ExitTransferShare = .32f;
    internal readonly Vector2 Start, Sill, Seat, Base, Stance, SillFoot, OnSill, Seated, SeatedFoot, SeatedHand, InsideHigh;
    internal readonly float Height, Ground, Travel, Forward, WalkShare, Duration;
    internal readonly int Rungs;
    internal readonly float GroundWalkSeconds, InteriorSeconds, ClimbDuration;
    internal readonly Vector2 InteriorOffset;
    private readonly float _metresPerUnit;
    private readonly VehicleDoorTraversal traversal;
    internal bool ContactAuthored => traversal != null;
    internal VehicleDoorAction Action(float t, bool exiting) => traversal?.Action(t, exiting) ?? VehicleDoorAction.Seated;
    internal float ExitInteriorSeconds => traversal?.ExitInteriorSeconds ?? MathF.Max(.65f, QuinticPeak * Vector2.Distance(Seated, OnSill) *
        MathF.Max(0f, _metresPerUnit) / WalkMetresPerSecond / ExitTransferShare);
    internal float ExitWalkSeconds => Vector2.Distance(Base, Start) * MathF.Max(0f, _metresPerUnit) / WalkMetresPerSecond;
    internal float ExitDuration => traversal?.ExitDuration ?? ExitWalkSeconds + ClimbDuration + ExitInteriorSeconds;
    internal float ExitDoorClearSeconds => traversal?.ExitClearSeconds ?? ExitInteriorSeconds + ClimbDuration / (Rungs + 1f);

    internal VehicleDoorMotion(Vector2 start, Vector2 sill, Vector2 seat, float ground, float height, float forward, float metresPerUnit,
        VehicleDoorGeometry geometry = null, float side = 1f, float ceiling = 1000f, float groundSlope = 0, bool controls = true, float headExtent = 0)
    {
        Start = start; Sill = sill; Seat = seat; Ground = ground; Height = height; _metresPerUnit = metresPerUnit;
        Forward = forward < 0 ? -1 : 1;
        float rise = sill.Y - ground;
        Base = new Vector2(sill.X - Forward * height * .10f, ground + height);
        Stance = new Vector2(Base.X, ground);
        Travel = MathF.Abs(Base.X - start.X) < height * .02f ? Forward : MathF.Sign(Base.X - start.X);
        Rungs = rise > height * StepRiseShare ? Math.Max(1, (int)MathF.Ceiling(rise / (height * StepReachShare)) - 1) : 1;
        SillFoot = new Vector2(sill.X + Forward * height * .04f, sill.Y);
        OnSill = new Vector2(sill.X + Forward * height * .06f, sill.Y + height * SillCrouchShare);
        Seated = seat + new Vector2(0, height * .33f);
        SeatedFoot = seat + new Vector2(Forward * height * .40f, -height * .30f);
        SeatedHand = seat + new Vector2(Forward * height * .18f, height * .05f);
        InsideHigh = new Vector2(sill.X + Forward * height * .26f, OnSill.Y + height * (ShoulderRise - .20f));
        GroundWalkSeconds = MathF.Abs(Base.X - start.X) * MathF.Max(0, metresPerUnit) / WalkMetresPerSecond;
        InteriorOffset = MathF.Abs(Seated.X - OnSill.X) > Height * StrideShare ? new Vector2(Seated.X - OnSill.X, SeatedFoot.Y - SillFoot.Y) : Vector2.Zero;
        InteriorSeconds = QuinticPeak * InteriorOffset.Length() * MathF.Max(0, metresPerUnit) / WalkMetresPerSecond;
        ClimbDuration = ClimbSeconds * (1 + LadderEnd * (Rungs - 1));
        Duration = GroundWalkSeconds + ClimbDuration + InteriorSeconds;
        WalkShare = GroundWalkSeconds / Duration;
        traversal = geometry == null ? null : new VehicleDoorTraversal(start, sill, seat, ground, height, Forward, metresPerUnit,
            geometry, side, ceiling, groundSlope, controls, headExtent);
        if (traversal == null) return;
        Duration = traversal.Duration;
        GroundWalkSeconds = traversal.EnterApproachSeconds;
        WalkShare = GroundWalkSeconds / Duration;
        InteriorSeconds = traversal.ExitInteriorSeconds;
    }

    internal static Vector2 SeatTarget(Vector2 sill, Vector2 seat, bool seatInView) =>
        seatInView ? seat : new Vector2(sill.X, MathF.Min(seat.Y, sill.Y));

    internal Vector2 Rung(int rung)
    {
        float rise = Sill.Y - Ground;
        return rise > Height * StepRiseShare ? new Vector2(Sill.X - Forward * Height * .02f, Ground + rise * rung / (Rungs + 1)) : Sill;
    }

    internal Vector2 RootOn(int rung) => rung <= 0 ? Base : rung > Rungs ? OnSill : new Vector2(Sill.X - Forward * Height * .04f, Rung(rung).Y + Height * .96f);

    internal Vector2 GripHigh(int rung) =>
        new(Sill.X + Forward * Height * .26f, MathF.Min(RootOn(rung - 1).Y, RootOn(rung).Y) * .5f + MathF.Max(RootOn(rung + 1).Y, RootOn(rung).Y) * .5f + Height * ShoulderRise);

    internal Vector2 GripLow(int rung) => new(Sill.X + Forward * Height * .12f, (RootOn(rung - 1).Y + RootOn(rung).Y) * .5f + Height * ShoulderRise);

    private float ClimbLength => 1 + LadderEnd * (Rungs - 1);
    private float Early(float share) => share / ClimbLength;
    private float Late(float share) => (share + LadderEnd * (Rungs - 1)) / ClimbLength;

    internal void RungWindow(int rung, out float start, out float width)
    {
        width = Early(LadderEnd);
        start = width * (rung - 1);
    }

    internal float PhaseTime(float climb) => (GroundWalkSeconds + climb * ClimbDuration + (climb > Late(InteriorAt) ? InteriorSeconds : 0f)) / Duration;
    internal float EnterTime => traversal == null ? PhaseTime(Late(EnterShare)) : traversal.EnterClearSeconds / traversal.Duration;
    internal float CabinTime => (GroundWalkSeconds + ClimbDuration * Late(InteriorAt)) / Duration;

    private float Climb(float t)
    {
        float elapsed = t * Duration - GroundWalkSeconds;
        float inside = ClimbDuration * Late(InteriorAt);
        return (elapsed - Math.Clamp(elapsed - inside, 0f, InteriorSeconds)) / ClimbDuration;
    }
    private float Interior(float t) => InteriorSeconds > 0f ? Math.Clamp((t * Duration - GroundWalkSeconds - ClimbDuration * Late(InteriorAt)) / InteriorSeconds, 0f, 1f) : 1f;
    private float Walk(float t) => WalkShare <= 0 ? 1 : Math.Clamp(t / WalkShare, 0, 1);
    private static float Phase(float t, float begin, float end) => VehicleClimbMotion.Phase(t, begin, end);
    private static float Transfer(float t, float begin, float end) => Math.Clamp((t - begin) / (end - begin), 0f, 1f);
    private static float Hold(float t, float begin, float end) => 1 - Phase(t, begin, begin + .03f) * (1 - Phase(t, end - .03f, end));
    private static float TransferContact(float progress, float releaseStart, float releaseEnd, float acquireStart, float acquireEnd) =>
        1f - Phase(progress, releaseStart, releaseEnd) * (1f - Phase(progress, acquireStart, acquireEnd));

    internal float Facing(float t) => traversal?.Facing(t, false) ?? (Climb(t) < 0 ? Travel : Forward);
    internal float Facing(float t, bool exiting)
    {
        if (traversal != null) return traversal.Facing(t, exiting);
        if (!exiting) return Facing(t);
        return Phase(t, ExitSillTime * .2f, ExitSillTime) < .5f ? Forward : Travel;
    }

    private int Steps => (int)MathF.Max(1, MathF.Ceiling(MathF.Abs(Base.X - Start.X) / (Height * StrideShare)));

    private Vector2 WalkingFoot(float progress, float offset)
    {
        float distance = Base.X - Start.X;
        int steps = Steps;
        float cycle = progress * steps + offset, index = MathF.Floor(cycle), phase = cycle - index;
        float x = Start.X + (index - offset) * distance / steps;
        float next = x + distance / steps;
        return VehicleClimbMotion.Swing(new Vector2(x, Ground), new Vector2(next, Ground), Math.Clamp((phase - WalkStanceShare) / ExitWalkSwingShare, 0, 1), Height * .16f);
    }

    private static float WalkingContact(float progress, float offset, int steps)
    {
        float cycle = progress * steps + offset;
        float phase = cycle - MathF.Floor(cycle);
        return progress >= 1 ? 1 : phase < WalkStanceShare ? 1 - Phase(phase, .35f, WalkStanceShare) : Phase(phase, .96f, 1);
    }

    private int InteriorSteps => Math.Max(1, (int)MathF.Ceiling(InteriorOffset.Length() / (Height * StepReachShare * 2f)));

    private Vector2 InteriorFoot(Vector2 start, float progress, float offset)
    {
        int steps = InteriorSteps;
        float cycle = progress * steps + offset, index = MathF.Floor(cycle), phase = cycle - index;
        Vector2 a = start + InteriorOffset * MathF.Min(1f, index / steps);
        Vector2 b = start + InteriorOffset * MathF.Min(1f, (index + 1f) / steps);
        return VehicleClimbMotion.Swing(a, b, Math.Clamp((phase - WalkStanceShare) / ExitWalkSwingShare, 0f, 1f), Height * .12f);
    }

    private Vector2 RestHand(Vector2 root, float facing, float swing, bool lead) =>
        root + new Vector2(facing * (lead ? Height * .05f + swing : -Height * .03f - swing), -Height * (lead ? .36f : .38f));

    internal void Evaluate(float t, out Vector2 root, Span<Vector2> points, out float lean, Matrix? exteriorToVehicle = null)
    {
        if (traversal != null) { Matrix frame = exteriorToVehicle ?? Matrix.Identity; traversal.Evaluate(t, false, out root, points, out lean, in frame); return; }
        t = Math.Clamp(t, 0, 1);
        float walk = Walk(t), u = Math.Clamp(Climb(t), 0, 1);
        float gait = walk * Steps * MathF.Tau, walking = 1 - Phase(walk, .85f, 1);
        root = Vector2.Lerp(Start, Base, walk) + new Vector2(0, MathF.Abs(MathF.Sin(gait)) * Height * .015f * walking);
        for (int rung = 1; rung <= Rungs; rung++)
        {
            RungWindow(rung, out float s, out float w);
            root = Vector2.Lerp(root, RootOn(rung), Phase(u, s + .55f * w, s + w));
        }
        root = Vector2.Lerp(root, OnSill, Phase(u, Late(.46f), Late(.62f)));
        root = Vector2.Lerp(root, Seated - InteriorOffset, Phase(u, Late(.64f), Late(.92f)));
        lean = -Forward * (.12f * Phase(u, Early(.10f), Early(.26f)) * (1 - Phase(u, Late(.36f), Late(.46f))) + .30f * Phase(u, Late(.40f), Late(.52f)) * (1 - Phase(u, Late(.62f), Late(.80f))));
        lean += MathF.Sin(gait) * .018f * walking;

        float swing = MathF.Sin(gait) * Height * .07f * walking;
        Vector2 leftHand = RestHand(root, Facing(t), swing, true), rightHand = RestHand(root, Facing(t), -swing, false);
        Vector2 leadFoot = WalkingFoot(walk, 0), trailFoot = WalkingFoot(walk, .5f);
        trailFoot = VehicleClimbMotion.Swing(trailFoot, Stance, Phase(u, Early(0), Early(.08f)), Height * .10f);
        for (int rung = 1; rung <= Rungs; rung++)
        {
            RungWindow(rung, out float s, out float w);
            Vector2 step = Rung(rung);
            leftHand = VehicleClimbMotion.Swing(leftHand, GripHigh(rung), Phase(u, s, s + .36f * w), Height * .10f);
            rightHand = VehicleClimbMotion.Swing(rightHand, GripLow(rung), Phase(u, s + .11f * w, s + .45f * w), Height * .06f);
            leadFoot = VehicleClimbMotion.Swing(leadFoot, step, Phase(u, s + .18f * w, s + .5f * w), Height * .12f);
            trailFoot = VehicleClimbMotion.Swing(trailFoot, step + new Vector2(-Forward * Height * .08f, 0), Phase(u, s + .55f * w, s + .95f * w), Height * .12f);
        }
        rightHand = VehicleClimbMotion.Swing(rightHand, InsideHigh, Phase(u, Late(.40f), Late(.50f)), Height * .05f);
        leftHand = VehicleClimbMotion.Swing(leftHand, SeatedHand - InteriorOffset, Phase(u, Late(.68f), Late(.90f)), Height * .04f);
        rightHand = VehicleClimbMotion.Swing(rightHand, SeatedHand - InteriorOffset + new Vector2(-Forward * Height * .04f, 0), Phase(u, Late(.70f), Late(.94f)), Height * .04f);

        leadFoot = VehicleClimbMotion.Swing(leadFoot, SillFoot, Phase(u, Late(.44f), Late(.60f)), Height * .14f);
        leadFoot = VehicleClimbMotion.Swing(leadFoot, SeatedFoot - InteriorOffset, Phase(u, Late(.64f), Late(.82f)), Height * .06f);
        trailFoot = VehicleClimbMotion.Swing(trailFoot, SillFoot + new Vector2(Forward * Height * .10f, 0), Phase(u, Late(.48f), Late(.66f)), Height * .16f);
        trailFoot = VehicleClimbMotion.Swing(trailFoot, SeatedFoot - InteriorOffset + new Vector2(-Forward * Height * .06f, 0), Phase(u, Late(.66f), Late(.86f)), Height * .06f);

        float inside = VehicleAnimationMath.Ease(Interior(t));
        Vector2 advance = InteriorOffset * inside;
        if (inside > 0f && inside < 1f)
        {
            leadFoot = InteriorFoot(leadFoot, inside, 0f);
            trailFoot = InteriorFoot(trailFoot, inside, .5f);
        }
        else { leadFoot += advance; trailFoot += advance; }
        root += advance; leftHand += advance; rightHand += advance;
        if (InteriorSeconds > 0f)
        {
            float walkingInside = Phase(inside, 0f, .2f) * (1f - Phase(inside, .8f, 1f));
            root.Y += Height * (1f - SillCrouchShare) * walkingInside;
            lean *= 1f - walkingInside;
            float armSwing = MathF.Sin(inside * InteriorSteps * MathF.Tau) * Height * .07f;
            leftHand = Vector2.Lerp(leftHand, RestHand(root, Forward, armSwing, true), walkingInside);
            rightHand = Vector2.Lerp(rightHand, RestHand(root, Forward, -armSwing, false), walkingInside);
        }

        points[0] = leftHand; points[1] = rightHand; points[2] = leadFoot; points[3] = trailFoot;
        points[4] = root;
        points[6] = root - new Vector2(0, Height * .30f);
        points[5] = points[6] + new Vector2(-MathF.Sin(lean), MathF.Cos(lean)) * Height * .62f;
    }

    private Vector2 ExitWalkFoot(Vector2 from, Vector2 to, float progress, float offset)
    {
        if (progress <= 0f) return from;
        if (progress >= 1f) return to;
        int steps = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(from, to) / (Height * StrideShare)));
        float cycle = progress * steps + offset, index = MathF.Floor(cycle), phase = cycle - index;
        float strideCount = MathF.Max(1f, steps - offset);
        Vector2 a = Vector2.Lerp(from, to, Math.Clamp((index - offset) / strideCount, 0f, 1f));
        Vector2 b = Vector2.Lerp(from, to, Math.Clamp((index + 1f - offset) / strideCount, 0f, 1f));
        float lift = MathF.Min(Height * .14f, Vector2.Distance(from, to) / steps * .16f);
        return VehicleClimbMotion.Swing(a, b, Math.Clamp((phase - WalkStanceShare) / ExitWalkSwingShare, 0f, 1f), lift);
    }

    internal float ExitSillTime => ExitDoorClearSeconds / ExitDuration;
    internal float GroundWeight(float t, bool exiting, byte bit) => traversal?.GroundWeight(t, exiting, bit) ?? 0;
    internal void HeadClearance(float rootX, float scale, float rotation, in Matrix transform, ref HumanoidPose pose) =>
        traversal?.HeadClearance(rootX, scale, rotation, in transform, ref pose);
    internal Vector2 FootNormal(float t, bool exiting, bool left, Matrix? exteriorToVehicle)
    {
        Matrix relative = exteriorToVehicle ?? Matrix.Identity;
        return traversal?.FootNormal(t, exiting, left, in relative) ?? Vector2.Zero;
    }
    internal void AuthorPose(HumanoidSkeleton skeleton, float t, bool exiting, in Matrix transform, float direction, float rotation, Matrix? exteriorToVehicle, ref HumanoidPose pose) =>
        traversal?.AuthorPose(skeleton, t, exiting, in transform, direction, rotation, exteriorToVehicle, ref pose);

    internal void EvaluateExit(float t, out Vector2 root, Span<Vector2> points, out float lean, Matrix? exteriorToVehicle = null)
    {
        if (traversal != null) { Matrix frame = exteriorToVehicle ?? Matrix.Identity; traversal.Evaluate(t, true, out root, points, out lean, in frame); return; }
        t = Math.Clamp(t, 0f, 1f);
        float seconds = t * ExitDuration;
        float interior = Math.Clamp(seconds / ExitInteriorSeconds, 0f, 1f);
        float climbTime = Math.Clamp((seconds - ExitInteriorSeconds) / ClimbDuration, 0f, 1f);
        float walkTime = Math.Clamp((seconds - ExitInteriorSeconds - ClimbDuration) / MathF.Max(ExitWalkSeconds, .001f), 0f, 1f);
        float cabinPhase = VehicleAnimationMath.Ease(interior);
        float segments = Rungs + 1f;
        float scaled = climbTime * segments;
        int segment = Math.Min(Rungs, (int)scaled);
        float step = scaled - segment;
        int fromRung = segment == 0 ? 0 : Rungs - segment + 1;
        int toRung = segment == 0 ? Rungs : fromRung - 1;
        Vector2 fromRoot = segment == 0 ? OnSill : RootOn(fromRung);
        Vector2 toRoot = toRung > 0 ? RootOn(toRung) : Base;
        Vector2 cabinRoot = Vector2.Lerp(Seated, OnSill, cabinPhase);
        float groundGait = walkTime * Steps * MathF.Tau;
        float groundBob = MathF.Abs(MathF.Sin(groundGait)) * Height * .015f * (1f - Phase(walkTime, .85f, 1f));
        Vector2 groundRoot = Vector2.Lerp(Base, Start, walkTime) + new Vector2(0f, groundBob);
        root = seconds < ExitInteriorSeconds ? cabinRoot : seconds < ExitInteriorSeconds + ClimbDuration
            ? Vector2.Lerp(fromRoot, toRoot, VehicleAnimationMath.Ease(step)) : groundRoot;

        Vector2 cabinLeft = VehicleClimbMotion.Swing(SeatedHand, InsideHigh, Transfer(interior, .5f, .5f + ExitTransferShare), Height * .05f);
        Vector2 cabinRight = VehicleClimbMotion.Swing(SeatedHand - new Vector2(Forward * Height * .04f, 0f), InsideHigh,
            Transfer(interior, .62f, .62f + ExitTransferShare), Height * .05f);
        Vector2 cabinLead = VehicleClimbMotion.Swing(SeatedFoot, SillFoot, Transfer(interior, .5f, .5f + ExitTransferShare), Height * .08f);
        Vector2 cabinTrail = VehicleClimbMotion.Swing(SeatedFoot - new Vector2(Forward * Height * .12f, 0f),
            SillFoot + new Vector2(Forward * Height * .1f, 0f), Transfer(interior, .62f, .62f + ExitTransferShare), Height * .08f);

        Vector2 leftA = segment == 0 ? InsideHigh : GripHigh(fromRung);
        Vector2 leftB = toRung > 0 ? GripHigh(toRung) : RestHand(toRoot, Travel, 0f, true);
        Vector2 rightA = segment == 0 ? InsideHigh : GripLow(fromRung);
        Vector2 rightB = toRung > 0 ? GripLow(toRung) : RestHand(toRoot, Travel, 0f, false);
        Vector2 footA = segment == 0 ? SillFoot : Rung(fromRung);
        Vector2 footB = toRung > 0 ? Rung(toRung) : Stance;
        Vector2 climbLeft = VehicleClimbMotion.Swing(leftA, leftB, Transfer(step, .42f, .70f), Height * .08f);
        Vector2 climbRight = VehicleClimbMotion.Swing(rightA, rightB, Transfer(step, .08f, .36f), Height * .06f);
        Vector2 climbLead = VehicleClimbMotion.Swing(footA, footB, Transfer(step, .42f, .72f), Height * .10f);
        Vector2 trailA = segment == 0 ? SillFoot + new Vector2(Forward * Height * .1f, 0f) : footA + new Vector2(-Forward * Height * .08f, 0f);
        Vector2 trailB = toRung > 0 ? footB + new Vector2(-Forward * Height * .08f, 0f) : Stance;
        Vector2 climbTrail = VehicleClimbMotion.Swing(trailA, trailB, Transfer(step, .08f, .38f), Height * .08f);

        float outsideFacing = Travel;
        Vector2 walkLeft = RestHand(groundRoot, outsideFacing, MathF.Sin(groundGait) * Height * .06f, true);
        Vector2 walkRight = RestHand(groundRoot, outsideFacing, -MathF.Sin(groundGait) * Height * .06f, false);
        Vector2 groundStart = Stance, groundEnd = new(Start.X, Start.Y - Height);
        Vector2 walkLead = ExitWalkFoot(groundStart, groundEnd, walkTime, 0f), walkTrail = ExitWalkFoot(groundStart, groundEnd, walkTime, .5f);
        bool inCabin = seconds < ExitInteriorSeconds, onLadder = seconds >= ExitInteriorSeconds && seconds < ExitInteriorSeconds + ClimbDuration;
        points[0] = inCabin ? cabinLeft : onLadder ? climbLeft : walkLeft;
        points[1] = inCabin ? cabinRight : onLadder ? climbRight : walkRight;
        points[2] = inCabin ? cabinLead : onLadder ? climbLead : walkLead;
        points[3] = inCabin ? cabinTrail : onLadder ? climbTrail : walkTrail;
        lean = onLadder ? -Travel * .18f * Phase(step, 0f, .25f) * (1f - Phase(step, .65f, 1f)) : 0f;
        if (inCabin) lean = -Forward * .08f * MathF.Sin(interior * MathF.PI);
        else if (!onLadder) lean = Travel * .02f * MathF.Sin(groundGait) * (1f - Phase(walkTime, .85f, 1f));
        points[4] = root;
        points[6] = root - new Vector2(0f, Height * .30f);
        points[5] = points[6] + new Vector2(-MathF.Sin(lean), MathF.Cos(lean)) * Height * .62f;
    }

    internal void Contacts(float t, out float leftHand, out float rightHand, out float leadFoot, out float trailFoot)
    {
        if (traversal != null) { traversal.Contacts(t, false, out leftHand, out rightHand, out leadFoot, out trailFoot); return; }
        float walk = Walk(t), u = Math.Clamp(Climb(t), 0, 1);
        bool climbing = Climb(t) >= 0;
        RungWindow(1, out float first, out float w);
        leftHand = Phase(u, first + .27f * w, first + .36f * w) * (1 - Phase(u, Late(.62f), Late(.66f)));
        rightHand = Phase(u, first + .36f * w, first + .45f * w) * (1 - Phase(u, Late(.38f), Late(.42f))) + Phase(u, Late(.48f), Late(.52f)) * (1 - Phase(u, Late(.62f), Late(.66f)));
        leadFoot = climbing ? Hold(u, Late(.44f), Late(.60f)) * (1 - Phase(u, Late(.62f), Late(.65f))) : WalkingContact(walk, 0, Steps);
        trailFoot = climbing ? Hold(u, Early(0), Early(.08f)) * Hold(u, Late(.48f), Late(.66f)) * (1 - Phase(u, Late(.64f), Late(.67f))) : WalkingContact(walk, .5f, Steps);
        for (int rung = 1; rung <= Rungs; rung++)
        {
            RungWindow(rung, out float s, out _);
            if (rung > 1) { leftHand *= Hold(u, s, s + .36f * w); rightHand *= Hold(u, s + .11f * w, s + .45f * w); }
            if (climbing) { leadFoot *= Hold(u, s + .18f * w, s + .5f * w); trailFoot *= Hold(u, s + .55f * w, s + .95f * w); }
        }
        if (InteriorSeconds > 0f)
        {
            float inside = VehicleAnimationMath.Ease(Interior(t));
            float release = 1f - Phase(inside, 0f, .08f), gait = Phase(inside, 0f, .05f) * (1f - Phase(inside, .95f, 1f));
            leftHand *= release; rightHand *= release;
            leadFoot = MathHelper.Lerp(leadFoot, WalkingContact(inside, 0f, InteriorSteps), gait);
            trailFoot = MathHelper.Lerp(trailFoot, WalkingContact(inside, .5f, InteriorSteps), gait);
        }
    }

    internal void ExitContacts(float t, out float leftHand, out float rightHand, out float leadFoot, out float trailFoot)
    {
        if (traversal != null) { traversal.Contacts(t, true, out leftHand, out rightHand, out leadFoot, out trailFoot); return; }
        float seconds = Math.Clamp(t, 0f, 1f) * ExitDuration;
        if (seconds < ExitInteriorSeconds)
        {
            float cabin = seconds / ExitInteriorSeconds;
            leftHand = Phase(cabin, .82f, .96f);
            rightHand = Phase(cabin, .94f, .99f);
            leadFoot = TransferContact(cabin, .45f, .55f, .82f, .96f);
            trailFoot = TransferContact(cabin, .58f, .68f, .88f, .99f);
            leftHand = Math.Clamp(leftHand, 0f, 1f); rightHand = Math.Clamp(rightHand, 0f, 1f);
            leadFoot = Math.Clamp(leadFoot, 0f, 1f); trailFoot = Math.Clamp(trailFoot, 0f, 1f);
            return;
        }
        if (seconds < ExitInteriorSeconds + ClimbDuration)
        {
            float climb = (seconds - ExitInteriorSeconds) / ClimbDuration;
            float scaled = climb * (Rungs + 1f), step = scaled - MathF.Floor(scaled);
            leftHand = TransferContact(step, .42f, .56f, .78f, .94f);
            rightHand = TransferContact(step, .04f, .18f, .42f, .58f);
            leadFoot = TransferContact(step, .42f, .58f, .78f, .94f);
            trailFoot = TransferContact(step, .04f, .20f, .42f, .58f);
            int rung = Math.Min(Rungs, (int)scaled);
            if (rung == Rungs)
            {
                leftHand *= 1f - Phase(step, .72f, .96f);
                rightHand *= 1f - Phase(step, .72f, .96f);
            }
            leftHand = Math.Clamp(leftHand, 0f, 1f); rightHand = Math.Clamp(rightHand, 0f, 1f);
            leadFoot = Math.Clamp(leadFoot, 0f, 1f); trailFoot = Math.Clamp(trailFoot, 0f, 1f);
            return;
        }
        float walk = Math.Clamp((seconds - ExitInteriorSeconds - ClimbDuration) / MathF.Max(ExitWalkSeconds, .001f), 0f, 1f);
        leftHand = rightHand = 0f;
        leadFoot = WalkingContact(walk, 0, Steps);
        trailFoot = WalkingContact(walk, .5f, Steps);
        leadFoot = Math.Clamp(leadFoot, 0f, 1f); trailFoot = Math.Clamp(trailFoot, 0f, 1f);
    }
}
