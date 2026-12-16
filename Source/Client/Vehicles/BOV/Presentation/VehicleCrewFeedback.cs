using System;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleCrewFeedback
{
    private struct Signal
    {
        internal Item Owner;
        internal Vector2 Direction;
        internal double Time;
        internal float Strength;
        internal uint Revision;
    }
    private static readonly Signal[] Signals = new Signal[128];
    private static uint revision;
    private static int cursor;

    internal static void Record(Item owner, Vector2 position, VehicleCosmeticEventKind kind, byte intensity)
    {
        if (owner is not { Removed: false } || !owner.HasTag(Plugin.VehicleTagId) ||
            kind is VehicleCosmeticEventKind.Shot or VehicleCosmeticEventKind.Crush or VehicleCosmeticEventKind.ModuleFire)
            return;

        Vector2 delta = position - owner.WorldPosition;
        Vector2 local = Physics.VehicleAccessGeometry.Local(owner, position);
        Vector4 bounds = Core.VehicleGeometry.For(owner).ViewBounds;
        if (local.X < bounds.X - 40 || local.X > bounds.Z + 40 ||
            -local.Y < bounds.Y - 40 || -local.Y > bounds.W + 40) return;
        float factor = kind switch
        {
            VehicleCosmeticEventKind.Penetration => 1.25f,
            VehicleCosmeticEventKind.AmmunitionDetonation => 2f,
            VehicleCosmeticEventKind.Explosion or VehicleCosmeticEventKind.ShellBurst => 1.5f,
            VehicleCosmeticEventKind.Destruction => 2f,
            VehicleCosmeticEventKind.Ram => .6f,
            _ => .85f
        };
        Vector2 direction = delta.LengthSquared() > 1 ? Vector2.Normalize(-delta) : Vector2.UnitY;
        int slot = -1;
        for (int i = 0; i < Signals.Length; i++)
            if (ReferenceEquals(Signals[i].Owner, owner)) { slot = i; break; }
        if (slot < 0) slot = cursor++ & (Signals.Length - 1);
        ref Signal signal = ref Signals[slot];
        float remaining = signal.Owner == owner ? signal.Strength *
            MathF.Exp(-(float)Math.Max(0, Timing.TotalTime - signal.Time) * 6) : 0;
        signal = new Signal { Owner = owner, Direction = direction, Time = Timing.TotalTime,
            Strength = MathF.Min(2, remaining + MathF.Max(.015f, intensity / 255f) * factor), Revision = ++revision };
    }
    internal static void Push(Item owner, Vector2 direction, float strength)
    {
        if (owner is not { Removed: false } || direction.LengthSquared() < 1e-6f || !float.IsFinite(strength)) return;
        direction.Normalize();
        int slot = -1;
        for (int i = 0; i < Signals.Length; i++)
            if (ReferenceEquals(Signals[i].Owner, owner)) { slot = i; break; }
        if (slot < 0) slot = cursor++ & (Signals.Length - 1);
        ref Signal signal = ref Signals[slot];
        float remaining = signal.Owner == owner ? signal.Strength * MathF.Exp(-(float)Math.Max(0, Timing.TotalTime - signal.Time) * 6) : 0;
        signal = new Signal { Owner = owner, Direction = direction, Time = Timing.TotalTime, Strength = MathF.Min(2, remaining + strength), Revision = ++revision };
    }
    internal static bool Read(Item owner, out Vector2 impulse, out uint sequence, out float flash)
    {
        impulse = Vector2.Zero; sequence = 0; flash = 0;
        for (int i = 0; i < Signals.Length; i++)
        {
            ref Signal signal = ref Signals[i];
            if (!ReferenceEquals(signal.Owner, owner)) continue;
            float age = (float)Math.Max(0, Timing.TotalTime - signal.Time);
            if (age > 1.5f) return false;
            sequence = signal.Revision; impulse = signal.Direction * signal.Strength;
            flash = signal.Strength * MathF.Exp(-age * 8);
            return true;
        }
        return false;
    }
    internal static void Reset() { Array.Clear(Signals); revision = 0; cursor = 0; }
}
