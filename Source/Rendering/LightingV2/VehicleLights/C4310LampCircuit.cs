#if CLIENT
using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Rendering.LightingV2;

// Port numbers are persistent optical identities, not draw slots or network IDs.
internal enum C4310Port { HeadLeft, HeadRight, Beacon, Cab, Panel, TailLeft, TailRight, BrakeLeft, BrakeRight, Reverse, Exhaust, Count }
internal enum C4310Key { Off, Crank, Run }
internal readonly record struct C4310Inputs(C4310Key Key, float ElectricalHealth, bool HasDrive, float EngineLoad,
    bool Brake, bool Reverse, bool FrontSeatOccupied, bool HighBeam, bool BeaconOn);

internal struct C4310LampCircuit
{
    [InlineArray((int)C4310Port.Count)] private struct Filaments { private float first; }
    private Filaments hot;
    private bool sampled;
    private ulong serial;
    internal float Voltage { get; private set; }
    internal readonly float Heat(C4310Port port) => hot[(int)port];

    // Optical model only. Health/load/key are *reads*, never changes to a battery, engine or packet.
    // bus = normalized terminal voltage; hot = relative filament power. A dead bus cannot heal itself.
    internal void Step(ulong frame, float dt, in C4310Inputs s, int presentPorts)
    {
        if (sampled && frame == serial) return;
        sampled = true; serial = frame;
        if (!float.IsFinite(dt) || dt <= 0) return;
        dt = MathF.Min(dt, .10f); // no one-frame catch-up flash after a hitch/cut
        float health = float.IsFinite(s.ElectricalHealth) ? Math.Clamp(s.ElectricalHealth, 0, 1) : 0;
        float load = s.HasDrive && float.IsFinite(s.EngineLoad) ? Math.Clamp(s.EngineLoad, 0, 1) : 0;
        float requested = s.Key switch { C4310Key.Crank => .68f, C4310Key.Run => 1f, _ => 0f };
        float v = requested * health * (1f - .105f * load);
        Voltage = Ease(Voltage, v, v > Voltage ? .14f : .07f, dt);
        float electricPower = Voltage * Voltage * Voltage;
        for (int i = 0; i < (int)C4310Port.Count; ++i)
        {
            var port = (C4310Port)i;
            if ((presentPorts & (1 << i)) == 0) { hot[i] = 0; continue; } // no latent native/unmounted lamp
            bool on = port switch {
                C4310Port.Beacon => s.BeaconOn,
                C4310Port.Cab or C4310Port.Panel => s.FrontSeatOccupied,
                C4310Port.BrakeLeft or C4310Port.BrakeRight => s.HasDrive && s.Brake,
                C4310Port.Reverse => s.HasDrive && s.Reverse,
                _ => true };
            // Low light is one switched optical assembly per side, not a simultaneous high+low pair.
            float goal = on && requested > 0 ? electricPower : 0;
            if (port == C4310Port.Exhaust)
                goal = s.Key == C4310Key.Run && s.HasDrive ? Math.Clamp((load - .55f) / .45f, 0, 1) : 0;
            float tau = port switch {
                C4310Port.Exhaust => goal > hot[i] ? .24f : .48f,
                C4310Port.Cab => goal > hot[i] ? .12f : .20f,
                _ => goal > hot[i] ? .055f : .092f };
            hot[i] = Ease(hot[i], goal, tau, dt);
        }
    }
    private static float Ease(float a, float b, float tau, float dt) => a + (b - a) * (1f - MathF.Exp(-dt / tau));
}

// Model +X rearward, +Y up, +Z near on the reference side, same handedness as VehiclePoseSockets.
// A single interpolated chassis rotation in world XY: never treat pitch as a third-axis roll.
internal readonly record struct C4310DrawPose(Vector2 Centre, float MetresPerModelUnit, float PitchSin, float PitchCos,
    Matrix Yaw)
{
    internal static bool TryMake(Vector2 absoluteDisplay, float displayPerMetre, double originX, double originY,
        float itemScale, float pitch, Matrix drawYaw, out C4310DrawPose pose)
    {
        pose = default;
        if (!float.IsFinite(displayPerMetre) || displayPerMetre <= 0 || !float.IsFinite(itemScale) || itemScale <= 0 ||
            !float.IsFinite(pitch) || !float.IsFinite(drawYaw.M11) || !float.IsFinite(drawYaw.M13) ||
            !float.IsFinite(drawYaw.M31) || !float.IsFinite(drawYaw.M33) || !double.IsFinite(originX + originY)) return false;
        float norm=drawYaw.M11*drawYaw.M11+drawYaw.M13*drawYaw.M13;
        if(!float.IsFinite(norm) || MathF.Abs(norm-1)>.0001f || MathF.Abs(drawYaw.M11-drawYaw.M33)>1e-5f ||
            MathF.Abs(drawYaw.M13+drawYaw.M31)>1e-5f || drawYaw.M22!=1f || drawYaw.M12!=0 || drawYaw.M21!=0 ||
            drawYaw.M23!=0 || drawYaw.M32!=0) return false; // never accept a singular/sheared pose as socket yaw
        var c = new Vector2((float)(absoluteDisplay.X / (double)displayPerMetre - originX),
                            (float)(absoluteDisplay.Y / (double)displayPerMetre - originY));
        if (!Finite(c)) return false;
        (float s, float co) = MathF.SinCos(pitch);
        pose = new(c, itemScale / displayPerMetre, s, co, drawYaw); return true;
    }
    internal Vector2 Point(Vector3 p) => Centre + Direction(p) * MetresPerModelUnit;
    internal Vector2 Direction(Vector3 a)
    {
        float x = a.X * Yaw.M11 + a.Z * Yaw.M31;
        return new(x * PitchCos - a.Y * PitchSin, x * PitchSin + a.Y * PitchCos);
    }
    internal static bool Finite(Vector2 p) => float.IsFinite(p.X) && float.IsFinite(p.Y);
    internal static bool Finite(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
}

internal readonly record struct C4310Optic(Vector3 Axis, float Range, float Radius, float Height, float InnerCos,
    float OuterCos, Vector3 LinearPower);
internal readonly record struct C4310Mount(C4310Port Port, Vector3 Local, C4310Optic Primary, C4310Optic High,
    float BeaconHz, Barotrauma.Identifier NativeOwnerTag, bool Verified);

internal static class C4310Photometry
{
    // Power is already linear. Limit input flux relative to source area so the analytic near-field bound
    // is <= 768 per lamp (16 at most), before L3's finite BRDF. Preserve hue rather than clip channels.
    internal static Vector3 BoundPower(Vector3 rgb, float radius)
    {
        float m = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
        float peak = MathF.Min(32f, 768f * radius * radius);
        return m > peak ? rgb * (peak / m) : rgb;
    }
    internal static double Turns(double seconds, double hz, uint phaseKey)
    {
        if (!(hz > 0) || !double.IsFinite(hz) || !double.IsFinite(seconds)) return 0;
        double period = 1d / hz;
        double t = (seconds % period) / period + ((phaseKey * 2654435761u) >> 8) * (1d / 16777216d);
        return t - Math.Floor(t);
    }
    internal static bool Describe(ushort vehicle, in C4310Mount m, in C4310Inputs signals, in C4310DrawPose pose,
        double seconds, float heat, out LightEmitter lamp)
    {
        lamp = default;
        if (vehicle == 0 || !(heat > 0.00005f) || !float.IsFinite(heat) || heat > 1f || !double.IsFinite(seconds)) return false;
        bool head = m.Port is C4310Port.HeadLeft or C4310Port.HeadRight;
        bool high = head && signals.HighBeam;
        C4310Optic o = high ? m.High : m.Primary;
        Vector2 p = pose.Point(m.Local), axis = Vector2.UnitX;
        float inner = o.InnerCos, outer = o.OuterCos, sectionWeight = 1f;
        if (outer > -1f)
        {
            Vector3 a = o.Axis;
            if (m.Port == C4310Port.Beacon)
                a = Vector3.Transform(a, Matrix.CreateRotationY((float)(Turns(seconds, m.BeaconHz, vehicle) * Math.Tau)));
            Vector2 projection = pose.Direction(a);
            float len = projection.Length();
            // Intersect a physical cone with the 2D receiver section. A lamp pointing INTO camera must
            // not morph into a bright down-facing lamp when its projected forward axis approaches zero.
            if (!float.IsFinite(len) || len <= MathF.Max(.0001f, outer)) return false;
            axis = projection / len;
            float t = Math.Clamp((len - outer) / (inner - outer), 0, 1);
            sectionWeight = t * t * (3 - 2 * t);
            inner = MathF.Min(1, inner / len); outer /= len;
        }
        if (!C4310DrawPose.Finite(p)) return false;
        var kind = m.Port switch {
            C4310Port.HeadLeft or C4310Port.HeadRight => high ? PracticalKind.HighBeam : PracticalKind.LowBeam,
            C4310Port.Beacon => PracticalKind.RoofBeacon, C4310Port.Cab => PracticalKind.CabLamp,
            C4310Port.Panel => PracticalKind.Instruments, C4310Port.BrakeLeft or C4310Port.BrakeRight => PracticalKind.Brake,
            C4310Port.TailLeft or C4310Port.TailRight => PracticalKind.Tail, C4310Port.Reverse => PracticalKind.Reverse,
            _ => PracticalKind.ExhaustGlow };
        lamp = new(((long)vehicle << 8) | (byte)m.Port, kind,
            m.Port is C4310Port.Cab or C4310Port.Panel ? OpticSide.Cabin : OpticSide.Exterior,
            p, axis, o.Height, o.Range, o.Radius, inner, outer, BoundPower(o.LinearPower, o.Radius) * (heat * sectionWeight));
        return lamp.Power.LengthSquared() > 0;
    }
}
#endif
