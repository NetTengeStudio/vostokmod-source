using System;
using Barotrauma;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleMotorPlume
{
    private const int Tracks = 32;
    private const float SpacingDisplay = 26f, ReferenceCalibre = .1f, VisibleRange = 9000f;
    private const double StaleSeconds = .25;
    private struct Track { internal Item Owner; internal float Carried, Age, Burn; internal double Seen; }
    private static readonly Track[] All = new Track[Tracks];

    internal static void Trail(Item shell, Vector2 fromSim, Vector2 toSim, Vector2 velocitySim, float calibreMetres, float age, float burnSeconds)
    {
        if (shell is not { Removed: false } || !(burnSeconds > 0f) || !float.IsFinite(age) || age < 0f || age >= burnSeconds) return;
        ref Track track = ref Find(shell);
        track.Seen = Timing.TotalTime;
        track.Age = age;
        track.Burn = burnSeconds;
        if (VehicleFx.Particles == null) return;
        Vector2 from = ConvertUnits.ToDisplayUnits(fromSim), to = ConvertUnits.ToDisplayUnits(toSim);
        if (GameMain.GameScreen?.Cam is { } cam && Vector2.DistanceSquared(cam.WorldViewCenter, to) > VisibleRange * VisibleRange) return;
        float size = MathF.Sqrt(MathF.Max(.02f, calibreMetres) / ReferenceCalibre) * MathF.Max(.25f, VehicleMissileMath.MotorGlow(age, burnSeconds));
        FxSpectacle.MotorTrail(VehicleFx.Emitter, from, to, size, SpacingDisplay, ref track.Carried);
    }

    internal static float Glow(Item owner)
    {
        double now = Timing.TotalTime;
        for (int i = 0; i < Tracks; i++)
        {
            ref Track track = ref All[i];
            if (track.Owner is { Removed: true }) { track = default; continue; }
            if (!ReferenceEquals(track.Owner, owner) || !(track.Seen > 0)) continue;
            double since = now - track.Seen;
            if (since > StaleSeconds) return 0f;
            return VehicleMissileMath.MotorGlow(track.Age + (float)since, track.Burn);
        }
        return 0f;
    }

    internal static void End(Item owner)
    {
        for (int i = 0; i < Tracks; i++) if (ReferenceEquals(All[i].Owner, owner)) All[i] = default;
    }

    internal static void Reset() => Array.Clear(All);

    private static ref Track Find(Item owner)
    {
        int oldest = 0;
        for (int i = 0; i < Tracks; i++)
        {
            if (ReferenceEquals(All[i].Owner, owner) && All[i].Seen > 0) return ref All[i];
            if (All[i].Owner is { Removed: true }) All[i] = default;
            if (All[i].Seen < All[oldest].Seen) oldest = i;
        }
        All[oldest] = new Track { Owner = owner };
        return ref All[oldest];
    }
}
