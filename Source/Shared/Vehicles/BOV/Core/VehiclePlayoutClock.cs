using System;

namespace Vostok.Vehicles.Core;

internal struct VehiclePlayoutClock
{
    internal const float MinimumDelay = .06f, MaximumDelay = 1.2f;
    internal const double AuthorityHold = 5;
    private const double RiseGain = .3;
    private const double RateGain = 2, MaximumRate = 1.5;
    private const double SnapError = 1.5;

    internal double Offset, ReceivedAt, LastSent, Shown, ShownAt;
    internal float Spacing, Jitter, Delay;
    internal bool Started, Showing;

    internal void Observe(double now, double sent)
    {
        double offset = now - sent;
        if (!Started)
        {
            this = new VehiclePlayoutClock { Offset = offset, ReceivedAt = now, LastSent = sent, Spacing = .05f, Delay = .08f, Started = true };
            return;
        }
        float interval = (float)(sent - LastSent);
        if (interval > 0)
        {
            float jitter = (float)Math.Abs((now - ReceivedAt) - interval);
            Jitter += (Math.Clamp(jitter, 0, .5f) - Jitter) * .1f;
            Spacing += (Math.Clamp(interval, .016f, 2f) - Spacing) * .25f;
            Delay = Math.Clamp(Spacing * 1.3f + Jitter * 2f + .02f, MinimumDelay, MaximumDelay);
            LastSent = sent;
        }
        Offset = offset < Offset ? offset : Offset + (offset - Offset) * RiseGain;
        ReceivedAt = now;
    }

    internal double Advance(double now, bool immediate)
    {
        double target = now - Offset - (immediate ? 0 : Delay);
        if (!Showing || Math.Abs(target - Shown) > SnapError)
        {
            Shown = target; ShownAt = now; Showing = true;
            return Shown;
        }
        double elapsed = Math.Max(0, now - ShownAt);
        double rate = Math.Clamp(1 + (target - Shown) * RateGain, 0, MaximumRate);
        Shown = Math.Min(Shown + elapsed * rate, Math.Max(Shown, target + elapsed));
        ShownAt = now;
        return Shown;
    }

    internal readonly float Reckon => Math.Clamp(Spacing * 2 + Jitter * 2, .12f, 1f);

    internal readonly bool HasAuthority(double now) => Started && now - ReceivedAt <= AuthorityHold;

    internal readonly bool Silent(double now) => !Started || now - ReceivedAt > Math.Max(.75, Spacing * 4 + Jitter * 4);

    internal readonly bool Break(float gap) => gap > MathF.Max(2, Spacing * 6);
}
