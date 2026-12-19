using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Intro;

internal static class IntroPoseTrace
{
    private struct Observations
    {
        private ushort item, frame;
        private uint epoch;
        private double start, last;
        private Vec2 previous;

        internal bool Sample(ushort entityId, uint sceneEpoch, ushort frameId, double now,
            IntroState state, float elapsed, Vec2 p, Vec2 velocity, out bool jump)
        {
            bool first = item != entityId || epoch != sceneEpoch || now < last;
            double dt = first ? 0 : now - last;
            float limit = MathF.Max(2, 1 + velocity.Length() * (float)dt);
            jump = !first && (frame != frameId || Vec2.DistanceSquared(p, previous) > limit * limit);
            if (first) start = now;
            item = entityId; epoch = sceneEpoch; frame = frameId; previous = p; last = now;
            return jump || now - start <= 3 || state >= IntroState.Opening && elapsed <= 3;
        }
    }

    private const float Units = 100f;
    private static uint tick;
    private static Observations authority;
#if CLIENT
    private static Observations presentation;
#endif
    internal static bool Enabled { get; private set; }

    internal static void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        tick = 0;
        authority = default;
#if CLIENT
        presentation = default;
#endif
    }

    // Called at the same World.Step boundary on both sides, only when enabled.
    internal static void Tick() => tick++;

    internal static void AuthoritySample(Item item, IntroState state, uint epoch,
        float elapsed, Vec2 srvPosition, Vec2 velocity)
    {
        if (!Enabled) return;
        ushort frame = item.body?.Submarine?.ID ?? 0;
        if (!authority.Sample(item.ID, epoch, frame, Timing.TotalTime, state,
            elapsed, srvPosition, velocity, out bool jump)) return;
        ModLog.Message(FormattableString.Invariant(
            $"[vostok_intro_trace] role=authority tick={tick} entityId={item.ID} epoch={epoch} owner=intro-authority poseAge=0.000 srvPos=({srvPosition.X:F3},{srvPosition.Y:F3}) physPos=({item.WorldPosition.X / Units:F3},{item.WorldPosition.Y / Units:F3}) drawPos=n/a camPos=n/a frame={frame} phase={state} jump={jump} units=m"));
    }

#if CLIENT
    internal static void RenderSample(Item item, in IntroSnapshot snapshot, Camera cam,
        Vector2 draw, double poseAge, bool ownsCamera)
    {
        if (!Enabled) return;
        ushort frame = item.body.Submarine?.ID ?? 0;
        Vec2 p = new(draw.X / Units, draw.Y / Units);
        if (!IntroPoseGate.IsPosition(p)) return;
        // The default velocity leaves a two-metre discontinuity threshold; any
        // change to the frame is reported even if the world position is continuous.
        if (!presentation.Sample(item.ID, snapshot.Epoch, frame, Timing.TotalTime, snapshot.State,
            snapshot.ElapsedSec, p, default, out bool jump)) return;
        string owner = IntroDirectorServer.Authority ? "local-body" :
            Vehicles.VehicleMotionChannel.HasAuthority(item) ? "replica-body" : "native-body";
        ModLog.Message(FormattableString.Invariant(
            $"[vostok_intro_trace] role=client tick={tick} entityId={item.ID} epoch={snapshot.Epoch} owner={owner} poseAge={poseAge:F3} srvPos=({snapshot.X:F3},{snapshot.Y:F3}) physPos=({item.WorldPosition.X / Units:F3},{item.WorldPosition.Y / Units:F3}) drawPos=({p.X:F3},{p.Y:F3}) camPos=({cam.Position.X / Units:F3},{cam.Position.Y / Units:F3}) frame={frame} phase={snapshot.State} cameraOwned={ownsCamera} jump={jump} units=m {Vehicles.VehicleMotionChannel.Diagnostics(item.ID)}"));
    }
#endif
}
