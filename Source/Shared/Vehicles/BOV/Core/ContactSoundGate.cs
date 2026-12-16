using System;

namespace Vostok.Vehicles.Core;

internal struct ContactSoundGate
{
    internal const float SettleSeconds = .35f, Escalation = 1.6f, MemorySeconds = 2.5f, Floor = .5f;

    private double heard, touched;
    private float level;
    private bool primed;

    internal bool Admit(double now, float strength)
    {
        if (!(strength > 0f) || !float.IsFinite(strength)) return false;
        float gap = (float)Math.Max(0, now - touched);
        touched = Math.Max(touched, now);
        if (!primed) return Accept(now, strength, 0f);
        float remembered = level * MathF.Exp(-(float)Math.Max(0, now - heard) / MemorySeconds);
        bool continuous = gap < SettleSeconds;
        bool harder = strength >= (continuous ? level : remembered) * Escalation;
        bool fresh = !continuous && strength >= remembered * Floor;
        return (harder || fresh) && Accept(now, strength, remembered);
    }

    internal void Touch(double now) => touched = Math.Max(touched, now);

    private bool Accept(double now, float strength, float remembered)
    {
        primed = true; heard = now; level = MathF.Max(strength, remembered);
        return true;
    }

    internal void Reset() => this = default;
}
