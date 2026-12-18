using System;

namespace Vostok.Vehicles.Animation;

internal enum VehicleClimbUpdate : byte { Ignored, Started, Continued, Completed, Cancelled }

internal struct VehicleClimbFollower
{
    internal const float MaximumLead = .6f, CatchUpGain = 1.15f, MaximumCatchUpRate = 1.25f, MinimumRate = 0.85f, SkipBehind = 1.25f;

    internal uint Revision { get; private set; }
    internal bool Active { get; private set; }
    internal bool Completing { get; private set; }
    internal int Identity { get; private set; }
    internal float Authoritative { get; private set; }
    internal bool Paused { get; private set; }
    internal double ReceivedAt { get; private set; }
    private VehicleClimbClock clock;

    internal readonly float Elapsed => clock.Elapsed;

    internal static bool IsNewer(uint incoming, uint previous) => unchecked((int)(incoming - previous)) > 0;

    internal VehicleClimbUpdate Receive(uint revision, byte phase, float elapsed, bool paused, int identity, double now, bool known)
    {
        if (phase > 2 || !float.IsFinite(elapsed) || elapsed < 0 || !double.IsFinite(now)) return VehicleClimbUpdate.Ignored;
        if (known && !IsNewer(revision, Revision)) return VehicleClimbUpdate.Ignored;
        Revision = revision;
        if (phase != 0)
        {
            bool wasActive = Active;
            Active = false;
            Paused = false;
            if (!wasActive) return VehicleClimbUpdate.Ignored;
            Completing = phase == 1;
            Authoritative = elapsed;
            ReceivedAt = now;
            return phase == 1 ? VehicleClimbUpdate.Completed : VehicleClimbUpdate.Cancelled;
        }
        bool continuing = Active && Identity == identity;
        if (!continuing)
        {
            clock = default;
            clock.Synchronize(elapsed);
            Identity = identity;
        }
        else if (Elapsed - elapsed > MaximumLead) clock.Synchronize(elapsed + MaximumLead);
        Active = true;
        Completing = false;
        Authoritative = elapsed;
        Paused = paused;
        ReceivedAt = now;
        return continuing ? VehicleClimbUpdate.Continued : VehicleClimbUpdate.Started;
    }

    internal void Advance(float dt, float duration, double now)
    {
        if (!(Active || Completing) || !float.IsFinite(dt) || dt <= 0 || !float.IsFinite(duration) || duration <= 0) return;
        float limit = MathF.Min(duration, Completing ? Authoritative : Paused ? MathF.Max(Elapsed, Authoritative) : Authoritative + MaximumLead);
        float expected = Completing || Paused ? Authoritative : Authoritative + (float)Math.Max(0, now - ReceivedAt);
        expected = MathF.Min(expected, limit);
        float behind = expected - Elapsed;
        if (!Completing && behind > SkipBehind) { clock.Synchronize(expected - SkipBehind * .5f); behind = SkipBehind * .5f; }
        // Smooth bidirectional phase-locked rate so 10 Hz MP packets never rubberband or stall.
        float rate = Math.Clamp(1f + behind * CatchUpGain, Completing ? 1f : MinimumRate, MaximumCatchUpRate);
        if (limit <= Elapsed) return;
        clock.Advance(MathF.Min(dt * rate, limit - Elapsed), duration, true);
    }

    internal void Release()
    {
        Active = Completing = false;
        Paused = false;
    }

    internal static int IdentityOf(ushort vehicle, byte seat, bool onDeck, bool reverse, float startX, float startY) =>
        HashCode.Combine(vehicle, seat, onDeck, reverse, startX, startY);
}
