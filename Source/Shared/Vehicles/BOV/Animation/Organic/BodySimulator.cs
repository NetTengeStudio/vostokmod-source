using System;
using System.Collections.Generic;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal sealed class BodyScript
{
    internal const float Rate = 120f;
    internal readonly BodyFrame[] Frames;
    internal readonly float Duration, ClearSeconds, InteriorSeconds, ApproachSeconds;

    internal BodyScript(BodyFrame[] frames, float clear, float interior, float approach)
    {
        Frames = frames; Duration = (frames.Length - 1) / Rate; ClearSeconds = clear; InteriorSeconds = interior; ApproachSeconds = approach;
    }

    internal BodyFrame Sample(float seconds, out int index, out float u)
    {
        float position = Math.Clamp(seconds, 0, Duration) * Rate;
        index = Math.Min((int)position, Frames.Length - 2);
        u = position - index;
        BodyFrame a = Frames[index], b = Frames[index + 1];
        BodyFrame r = a;
        r.Hip = Vector2.Lerp(a.Hip, b.Hip, u);
        r.LeftHand = Vector2.Lerp(a.LeftHand, b.LeftHand, u); r.RightHand = Vector2.Lerp(a.RightHand, b.RightHand, u);
        r.LeftFoot = Vector2.Lerp(a.LeftFoot, b.LeftFoot, u); r.RightFoot = Vector2.Lerp(a.RightFoot, b.RightFoot, u);
        r.LeftNormal = Vector2.Lerp(a.LeftNormal, b.LeftNormal, u); r.RightNormal = Vector2.Lerp(a.RightNormal, b.RightNormal, u);
        r.Lean = MathHelper.Lerp(a.Lean, b.Lean, u); r.Pelvis = MathHelper.Lerp(a.Pelvis, b.Pelvis, u); r.Gaze = MathHelper.Lerp(a.Gaze, b.Gaze, u);
        r.LeftHandContact = MathHelper.Lerp(a.LeftHandContact, b.LeftHandContact, u); r.RightHandContact = MathHelper.Lerp(a.RightHandContact, b.RightHandContact, u);
        r.LeftFootContact = MathHelper.Lerp(a.LeftFootContact, b.LeftFootContact, u); r.RightFootContact = MathHelper.Lerp(a.RightFootContact, b.RightFootContact, u);
        r.BodyGround = MathHelper.Lerp(a.BodyGround, b.BodyGround, u); r.LeftHandGround = MathHelper.Lerp(a.LeftHandGround, b.LeftHandGround, u);
        r.RightHandGround = MathHelper.Lerp(a.RightHandGround, b.RightHandGround, u); r.LeftFootGround = MathHelper.Lerp(a.LeftFootGround, b.LeftFootGround, u);
        r.RightFootGround = MathHelper.Lerp(a.RightFootGround, b.RightFootGround, u);
        r.Seated = MathHelper.Lerp(a.Seated, b.Seated, u); r.Suspended = MathHelper.Lerp(a.Suspended, b.Suspended, u); r.Load = MathHelper.Lerp(a.Load, b.Load, u);
        if (u >= .5f) { r.Action = b.Action; r.Facing = b.Facing; }
        return r;
    }
}

internal struct BodySetup
{
    internal Vector2 Hip, SeatHip;
    internal BodyAnchor LeftFoot, RightFoot;
    internal float Facing;
    internal bool Seated;
    internal Func<float, float> Ceiling;
}

internal sealed class BodySimulator
{
    private const float Tick = 1f / 240f, HorizontalOmega = 8.5f, HorizontalDamping = .86f, VerticalOmega = 11f, VerticalDamping = .68f;
    private const float LeanOmega = 9f, LeanDamping = .62f, GazeOmega = 13f, GazeDamping = .8f, HandOmega = 13f, HandDamping = .55f;
    private const float GateTimeout = .8f, HipFilterOmega = 14f, MaximumSeconds = 40f;

    private struct Limb
    {
        internal Vector2 Pos, Vel, From, Free;
        internal BodyAnchor Anchor, To;
        internal bool Moving, Held, FromHeld, ToHeld, Pending, Dangling;
        internal bool DangleTo;
        internal BodyMove Command;
        internal Vector2 DangleOffset;
        internal float Launch, PendingAt, Duration, Lift, Contact, Progress, Ground, GroundFrom, GroundTo;
        internal bool Foot, Hand;
    }

    private sealed class Run
    {
        internal BodyBeat Beat;
        internal float Start, Launch;
        internal bool Launched;
        internal bool Done;
    }

    private readonly BodyProportions body;
    private readonly BodyBeat[] beats;
    private readonly Limb[] limbs = new Limb[4];
    private Vector2 hip, hipVelocity, hipAcceleration;
    private float lean, leanVelocity, gaze, gazeVelocity, pelvis, facing, hang, load = .5f, bodyGround;
    private readonly bool seatKnown;
    private bool seatLatched;
    private float seatedBlend;
    private readonly Vector2 seatHip;
    private readonly Func<float, float> ceiling;
    private float time;

    private BodySimulator(in BodyProportions body, in BodySetup setup, BodyBeat[] beats)
    {
        this.body = body; this.beats = beats;
        hip = setup.Hip; facing = setup.Facing; seatKnown = setup.Seated; seatLatched = setup.Seated; seatedBlend = setup.Seated ? 1 : 0; seatHip = setup.SeatHip; ceiling = setup.Ceiling;
        Plant(ref limbs[(int)BodyLimb.LeftFoot], setup.LeftFoot, true);
        Plant(ref limbs[(int)BodyLimb.RightFoot], setup.RightFoot, true);
        for (int i = 0; i < 2; i++) { limbs[i].Hand = true; limbs[i].Pos = RestHand(i == 0, 0); }
        lean = 0; gaze = 0;
    }

    internal static BodyScript Bake(in BodyProportions body, in BodySetup setup, BodyBeat[] beats) =>
        new BodySimulator(in body, in setup, beats).Run_();

    private static void Plant(ref Limb limb, BodyAnchor anchor, bool foot)
    {
        limb.Foot = foot; limb.Anchor = anchor; limb.Pos = anchor.Point; limb.Held = true; limb.Contact = 1; limb.Ground = anchor.Ground ? 1 : 0;
    }

    private BodyScript Run_()
    {
        var frames = new List<BodyFrame>(1024);
        var runs = new List<Run>();
        Run current = null;
        int started = 0;
        float clear = 0, interior = 0, approach = 0;
        int tick = 0;
        float tail = 0;
        while (time < MaximumSeconds)
        {
            while (started < beats.Length && (current == null || current.Launched && Progress(current) >= beats[started].Overlap && (beats[started].Overlap < 1 || current.Done)))
            {
                current = new Run { Beat = beats[started++], Start = time };
                runs.Add(current);
            }
            if (!current.Launched && GatePasses(current)) Launch(current);
            foreach (Run run in runs)
            {
                if (run.Done || !run.Launched || !Finished(run)) continue;
                run.Done = true;
                if (run.Beat.ClearsDoor && clear == 0) clear = time;
                if (run.Beat.EndsInterior && interior == 0) interior = time;
                if (run.Beat.EndsApproach && approach == 0) approach = time;
            }
            if (started == beats.Length && current.Done)
            {
                tail += Tick;
                if (tail > .12f) break;
            }
            Integrate(current);
            if ((tick++ & 1) == 0) frames.Add(Record(current.Beat));
            time += Tick;
        }
        frames.Add(Record(current.Beat));
        if (clear == 0) clear = time * .5f;
        if (interior == 0) interior = time * .3f;
        BodyFrame[] baked = frames.ToArray();
        SmoothHip(baked);
        return new BodyScript(baked, clear, interior, approach);
    }

    private static void SmoothHip(BodyFrame[] frames)
    {
        if (frames.Length < 3) return;
        const float omega = HipFilterOmega;
        const float dt = 1f / BodyScript.Rate;
        Vector2 p = frames[0].Hip, v = default;
        for (int i = 0; i < frames.Length; i++) { v += (omega * omega * (frames[i].Hip - p) - 2 * omega * v) * dt; p += v * dt; frames[i].Hip = p; }
        p = frames[^1].Hip; v = default;
        for (int i = frames.Length - 1; i >= 0; i--) { v += (omega * omega * (frames[i].Hip - p) - 2 * omega * v) * dt; p += v * dt; frames[i].Hip = p; }
    }

    private float Progress(Run run)
    {
        BodyBeat beat = run.Beat;
        float elapsed = time - run.Launch;
        float progress = 1;
        foreach (BodyMove move in beat.Moves)
        {
            ref Limb limb = ref limbs[(int)move.Limb];
            if (move.Release) { progress = MathF.Min(progress, elapsed >= move.Delay ? 1 : 0); continue; }
            progress = MathF.Min(progress, limb.Moving && limb.Launch >= run.Launch ? Math.Clamp((time - limb.Launch) / limb.Duration, 0, 1)
                : elapsed >= move.Delay ? 1 : 0);
        }
        if (beat.Hold > 0) progress = MathF.Min(progress, Math.Clamp(elapsed / beat.Hold, 0, 1));
        return progress;
    }

    private bool Finished(Run run)
    {
        foreach (BodyMove move in run.Beat.Moves)
        {
            if (move.Release) { if (time - run.Launch < move.Delay) return false; continue; }
            ref Limb limb = ref limbs[(int)move.Limb];
            if (limb.Moving || limb.Pending) return false;
        }
        if (time - run.Launch < run.Beat.Hold) return false;
        if (run.Beat.Settle)
        {
            HipTarget(run.Beat, true, out Vector2 target);
            if (Vector2.Distance(hip, target) > body.Height * .03f || hipVelocity.Length() > body.Height * .12f) return false;
        }
        return true;
    }

    private bool GatePasses(Run run)
    {
        BodyBeat beat = run.Beat;
        if (time - run.Start > GateTimeout * 1.5f) return true;
        if (beat.Facing != 0 && beat.Facing != facing && MathF.Abs(lean) > .1f) return false;
        if (!beat.Stance.HasValue) return true;
        ref Limb stance = ref limbs[(int)beat.Stance.Value];
        float dx = 0;
        foreach (BodyMove move in beat.Moves) if (!move.Release && limbs[(int)move.Limb].Foot) dx = move.To.Point.X - stance.Pos.X;
        float direction = dx == 0 ? 0 : MathF.Sign(dx);
        float gap = (stance.Pos.X - hip.X) * direction;
        float allowed = body.Height * .1f;
        return direction == 0 ? MathF.Abs(hip.X - stance.Pos.X) <= allowed : gap <= allowed;
    }

    private void Launch(Run run)
    {
        run.Launched = true; run.Launch = time;
        BodyBeat beat = run.Beat;
        if (beat.Facing != 0) facing = beat.Facing;
        foreach (BodyMove move in beat.Moves)
        {
            ref Limb limb = ref limbs[(int)move.Limb];
            limb.Pending = true; limb.PendingAt = time + move.Delay; limb.Command = move;
        }
    }

    private void StartMove(ref Limb limb, in BodyMove move)
    {
        limb.Pending = false; limb.Moving = true; limb.Launch = time; limb.Progress = 0; limb.Dangling = false;
        limb.DangleTo = move.Dangle; limb.DangleOffset = move.To.Point; limb.Lift = move.Lift;
        limb.GroundFrom = limb.Ground; limb.GroundTo = move.To.Ground ? 1 : 0; limb.To = move.To;
        limb.From = limb.Pos; limb.FromHeld = limb.Held && limb.Contact > .5f;
        limb.ToHeld = !limb.DangleTo;
        if (limb.DangleTo) limb.To = BodyAnchor.At(hip + limb.DangleOffset, Vector2.UnitY);
        float distance = body.Metres(Vector2.Distance(limb.From, move.To.Point));
        if (limb.Foot)
        {
            float rise = MathF.Max(0, move.To.Point.Y - limb.From.Y) / body.Height;
            limb.Duration = (.2f + .3f * MathF.Sqrt(distance)) * (1 + 1.2f * rise);
            limb.Lift = MathF.Max(move.Lift, .04f) * body.Height;
        }
        else
        {
            limb.Duration = .16f + .09f * MathF.Log2(1 + distance / .06f);
            limb.Lift = move.Lift * body.Height;
        }
        limb.Held = false;
    }

    private void Integrate(Run run)
    {
        BodyBeat beat = run.Beat;
        if (beat.Support == BodySupport.Seat) seatLatched = true;
        HipTarget(beat, run.Launched, out Vector2 target);
        float duck = Duck(ref target);
        Vector2 previous = hipVelocity;
        Spring(ref hip.X, ref hipVelocity.X, target.X, HorizontalOmega * beat.Stiffness, HorizontalDamping);
        Spring(ref hip.Y, ref hipVelocity.Y, target.Y, VerticalOmega * beat.Stiffness, beat.Stiffness < 1 ? 1 : VerticalDamping);
        hipAcceleration += ((hipVelocity - previous) / Tick - hipAcceleration) * MathF.Min(1, Tick * 12);
        float side = facing;
        float g = body.GravityUnits;
        float speed = 1.4f / MathF.Max(1e-3f, body.MetresPerUnit);
        float leanTarget = MathF.Max(beat.Lean, duck) + .8f * MathF.Atan(hipAcceleration.X * side / g) + .06f * hipVelocity.X * side / speed;
        leanTarget = Math.Clamp(leanTarget, -.5f, 1.2f);
        Spring(ref lean, ref leanVelocity, leanTarget, LeanOmega, LeanDamping);
        hang += (beat.Hang - hang) * MathF.Min(1, Tick * 8);
        float pitch = beat.LookAt.HasValue ? Look(beat.LookAt.Value) : 0;
        float gazeTarget = float.IsNaN(beat.Gaze) ? lean * .45f + pitch : beat.Gaze + pitch;
        Spring(ref gaze, ref gazeVelocity, gazeTarget, GazeOmega, GazeDamping);
        pelvis += (.5f * lean - pelvis) * MathF.Min(1, Tick * 10);
        float loadTarget = beat.Load;
        load += (loadTarget - load) * MathF.Min(1, Tick * 10);
        for (int i = 0; i < 4; i++) UpdateLimb(ref limbs[i], i, beat);
        float support = limbs[2].Contact + limbs[3].Contact;
        if (support > .01f) bodyGround += ((limbs[2].Ground * limbs[2].Contact + limbs[3].Ground * limbs[3].Contact) / support - bodyGround) * MathF.Min(1, Tick * 12);
    }

    private float Duck(ref Vector2 target)
    {
        if (ceiling == null) return 0;
        float room = ceiling(target.X + hipVelocity.X * .25f) - body.Height * .1f;
        float deficit = target.Y + body.HeadTop - room;
        if (deficit <= 0) return 0;
        float cosine = Math.Clamp(1 - .45f * deficit / body.HeadTop, .6f, 1);
        float stoop = MathF.Acos(cosine);
        float remaining = deficit - body.HeadTop * (1 - cosine);
        if (remaining > 0) target.Y -= remaining;
        return stoop;
    }

    private float Look(Vector2 point)
    {
        Vector2 eye = hip + new Vector2(0, body.ShoulderRise + body.Height * .12f);
        Vector2 d = point - eye;
        return Math.Clamp(MathF.Atan2(-d.Y, MathF.Max(MathF.Abs(d.X), body.Height * .15f)) * .6f, -.3f, .75f);
    }

    private void UpdateLimb(ref Limb limb, int index, BodyBeat beat)
    {
        if (limb.Hand && (limb.Moving || limb.Held || limb.Dangling || limb.Pending)) limb.Free = limb.Pos;
        if (limb.Pending && time >= limb.PendingAt)
        {
            if (limb.Command.Release) { limb.Pending = false; limb.Held = false; limb.Moving = false; limb.Vel = Vector2.Zero; }
            else StartMove(ref limb, in limb.Command);
        }
        if (limb.Moving)
        {
            float tau = (time - limb.Launch) / limb.Duration;
            limb.Progress = tau;
            if (tau >= 1)
            {
                limb.Moving = false; limb.Held = true; limb.Anchor = limb.To; limb.Pos = limb.To.Point; limb.Dangling = limb.DangleTo; limb.Contact = limb.Dangling ? 0 : 1; limb.Ground = limb.GroundTo; if (limb.Dangling) limb.Pos = hip + limb.DangleOffset;
                return;
            }
            if (limb.DangleTo) limb.To.Point = hip + limb.DangleOffset;
            float s = limb.Foot ? Jerk(tau) : Jerk(MathF.Pow(tau, .8f));
            float arc = MathF.Pow(MathF.Sin(MathF.PI * tau), 1.3f);
            limb.Pos = Vector2.Lerp(limb.From, limb.To.Point, s) + new Vector2(0, limb.Lift * arc);
            limb.Ground = MathHelper.Lerp(limb.GroundFrom, limb.GroundTo, VehicleAnimationMath.Ease(tau));
            float release = limb.FromHeld ? 1 - VehicleAnimationMath.Ease(tau / .22f) : 0;
            float acquire = limb.ToHeld ? VehicleAnimationMath.Ease((tau - .78f) / .22f) : 0;
            limb.Contact = MathF.Max(release, acquire);
            return;
        }
        if (limb.Dangling) { limb.Contact = 0; limb.Pos = hip + limb.DangleOffset; return; }
        if (limb.Held) { limb.Contact = 1; limb.Pos = limb.Anchor.Point; return; }
        if (limb.Hand)
        {

            if (limb.Contact > 0f)
            {
                limb.Contact = MathF.Max(0, limb.Contact - Tick / .18f);

                Vector2 away = limb.Anchor.Point - Shoulder();
                float length = away.Length(), reach = body.ArmReach;
                limb.Free = limb.Pos = length > reach ? Shoulder() + away / length * reach : limb.Anchor.Point; limb.Vel = Vector2.Zero;
            }
            else
            {
                Vector2 target = RestHand(index == 0, beat.SwingGain);
                Spring(ref limb.Free.X, ref limb.Vel.X, target.X, HandOmega, HandDamping);
                Spring(ref limb.Free.Y, ref limb.Vel.Y, target.Y, HandOmega, HandDamping);
                limb.Pos = limb.Free;
            }
            limb.Ground = bodyGround;
        }
    }

    private Vector2 Shoulder() => hip + new Vector2(facing * MathF.Sin(lean), MathF.Cos(lean)) * body.ShoulderRise;

    private Vector2 RestHand(bool left, float gain)
    {
        ref Limb opposite = ref limbs[(int)(left ? BodyLimb.RightFoot : BodyLimb.LeftFoot)];
        float swing = Math.Clamp(.45f * (opposite.Pos.X - hip.X) * gain, -body.Height * .22f, body.Height * .22f);
        return Shoulder() + new Vector2(swing + facing * body.Height * .1f, -body.ArmReach * .85f);
    }

    private void HipTarget(BodyBeat beat, bool launched, out Vector2 target)
    {
        if (beat.Support == BodySupport.Seat) { target = seatHip; return; }
        ref Limb left = ref limbs[(int)BodyLimb.LeftFoot];
        ref Limb right = ref limbs[(int)BodyLimb.RightFoot];
        float wl = left.Contact * beat.Load, wr = right.Contact * (1 - beat.Load);
        Vector2 baseFoot;
        if (beat.Stance.HasValue) baseFoot = limbs[(int)beat.Stance.Value].Pos;
        else if (wl + wr < 1e-3f) baseFoot = (left.Pos + right.Pos) * .5f;
        else baseFoot = (left.Pos * wl + right.Pos * wr) / (wl + wr);
        if (beat.Stance.HasValue)
            foreach (BodyMove move in beat.Moves)
            {
                ref Limb limb = ref limbs[(int)move.Limb];
                if (!limb.Foot || move.Release || !limb.Moving) continue;
                float k = VehicleAnimationMath.Ease(MathF.Min(1, limb.Progress * 1.15f));
                baseFoot = Vector2.Lerp(baseFoot, move.To.Point, k);
            }
        Vector2 aim = baseFoot;
        aim.X += facing * beat.Lead * body.Height;
        target = new Vector2(aim.X, baseFoot.Y + body.HipStand * (1 - beat.Crouch));
        for (int i = 2; i < 4; i++)
        {
            ref Limb foot = ref limbs[i];
            if (foot.Contact <= 0) continue;
            float dx = target.X - foot.Pos.X, reach = body.HipStand * 1.02f;
            float limit = foot.Pos.Y + MathF.Sqrt(MathF.Max(0, reach * reach - dx * dx));
            target.Y = MathHelper.Lerp(target.Y, MathF.Min(target.Y, limit), VehicleAnimationMath.Ease(foot.Contact));
        }
        for (int i = 0; i < 2; i++)
        {
            ref Limb grip = ref limbs[i];

            if (!grip.Held || grip.Contact < .6f) continue;
            Vector2 shoulder = target + new Vector2(facing * MathF.Sin(beat.Lean), MathF.Cos(beat.Lean)) * body.ShoulderRise;
            Vector2 away = shoulder - grip.Pos;
            float distance = away.Length(), longest = body.ArmReach * 1.03f, shortest = body.ArmReach * .6f;
            if (distance > longest) target -= away / distance * (distance - longest);
            else if (distance < shortest)
            {
                Vector2 direction = distance > 1e-3f ? away / distance : new Vector2(-facing, 0);
                target += direction * (shortest - distance);
            }
        }
        if (beat.Hang > 0)
        {
            ref Limb a = ref limbs[(int)BodyLimb.LeftHand];
            ref Limb b = ref limbs[(int)BodyLimb.RightHand];
            float ha = a.Held ? 1 : !a.Moving && a.Contact > .01f ? a.Contact : 0, hb = b.Held ? 1 : !b.Moving && b.Contact > .01f ? b.Contact : 0;
            if (ha + hb > 0)
            {
                Vector2 grip = (a.Anchor.Point * ha + b.Anchor.Point * hb) / (ha + hb);
                Vector2 hung = new(grip.X - facing * body.Height * .06f, grip.Y - (body.ArmReach + body.ShoulderRise) * .97f * (1 - beat.Flex));
                target = Vector2.Lerp(target, hung, hang);
            }
        }
    }

    private BodyFrame Record(BodyBeat beat)
    {
        ref Limb lh = ref limbs[0]; ref Limb rh = ref limbs[1]; ref Limb lf = ref limbs[2]; ref Limb rf = ref limbs[3];
        return new BodyFrame
        {
            Hip = hip, LeftHand = lh.Pos, RightHand = rh.Pos, LeftFoot = lf.Pos, RightFoot = rf.Pos,
            LeftNormal = Normal(in lf), RightNormal = Normal(in rf),
            Lean = lean, Pelvis = pelvis, Gaze = gaze, Facing = facing,
            LeftHandContact = lh.Contact, RightHandContact = rh.Contact, LeftFootContact = lf.Contact, RightFootContact = rf.Contact,
            BodyGround = bodyGround, LeftHandGround = lh.Ground, RightHandGround = rh.Ground, LeftFootGround = lf.Ground, RightFootGround = rf.Ground,
            Seated = seatKnown ? SeatedWeight() : 0,
            Suspended = hang, Load = load, Action = beat.Action
        };
    }

    private float SeatedWeight()
    {
        float rise = Math.Clamp(1 - (hip.Y - seatHip.Y) / (body.Height * .16f), 0, 1);
        if (rise <= 0) seatLatched = false;
        seatedBlend += ((seatLatched ? rise : 0) - seatedBlend) * MathF.Min(1, 2 * Tick * 6);
        return seatedBlend;
    }

    private static Vector2 Normal(in Limb limb) => limb.Moving ? Vector2.Normalize(Vector2.Lerp(limb.Anchor.Normal, limb.To.Normal, Math.Clamp(limb.Progress, 0, 1))) : limb.Anchor.Normal;

    private static float Jerk(float t) { t = Math.Clamp(t, 0, 1); return t * t * t * (t * (t * 6 - 15) + 10); }

    private static void Spring(ref float x, ref float v, float target, float omega, float zeta)
    {
        float dt = Tick;
        v += (omega * omega * (target - x) - 2 * zeta * omega * v) * dt;
        x += v * dt;
    }
}
