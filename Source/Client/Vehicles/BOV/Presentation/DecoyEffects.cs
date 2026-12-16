using System;
using Barotrauma.Lights;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class DecoyEffects
{
    private const float BurnRate = 24f, LightRange = 1100f, FreshEject = .3f;
    private const int Lights = 2;
    private static readonly Color FlareLight = new(255, 214, 160);
    private static System.Collections.Generic.HashSet<uint> seen = new(), current = new();
    private static readonly LightSource[] Sources = new LightSource[Lights];
    private static float clock, chaffClock;

    internal static void Update(float dt)
    {
        if (!(dt > 0f) || VehicleFx.Particles == null) return;
        ReadOnlySpan<Decoy> all = VehicleCombatWorld.Decoys.All;
        current.Clear();
        clock += dt * BurnRate;
        bool tick = clock >= 1f;
        if (tick) clock -= MathF.Floor(clock);
        chaffClock += dt * 4f;
        bool chaffTick = chaffClock >= 1f;
        if (chaffTick) chaffClock -= MathF.Floor(chaffClock);
        Span<int> brightest = stackalloc int[Lights];
        Span<float> level = stackalloc float[Lights];
        brightest.Fill(-1);
        level.Clear();
        for (int i = 0; i < all.Length; i++)
        {
            ref readonly Decoy d = ref all[i];
            if (!d.Active) continue;
            current.Add(d.Id);
            Vector2 at = ConvertUnits.ToDisplayUnits(d.Position), velocity = ConvertUnits.ToDisplayUnits(d.Velocity);
            if (!float.IsFinite(at.X) || !float.IsFinite(at.Y) || !VehicleFx.Visible(at)) { continue; }
            DecoySpec spec = DecoyField.Spec(d.Kind);
            if (!seen.Contains(d.Id))
            {
                if (d.Age < FreshEject) FxSpectacle.DecoyEject(VehicleFx.Emitter, at, velocity, d.Kind == DecoyKind.Flare);
            }
            if (d.Kind == DecoyKind.Chaff)
            {
                if (chaffTick)
                {
                    float section = spec.CrossSection(d.Age);
                    FxSpectacle.ChaffCloud(VehicleFx.Emitter, at, velocity, section / spec.PeakCrossSection,
                        MathF.Sqrt(section / MathF.PI) * Core.VehicleWorldScale.Range * 100f);
                }
                continue;
            }
            float brightness = spec.PeakIntensity > 0f ? spec.Intensity(d.Age) / spec.PeakIntensity : 0f;
            if (tick) FxSpectacle.FlareBurn(VehicleFx.Emitter, at, velocity, brightness);
            for (int k = 0; k < Lights; k++)
            {
                if (brightness <= level[k]) continue;
                for (int m = Lights - 1; m > k; m--) { level[m] = level[m - 1]; brightest[m] = brightest[m - 1]; }
                level[k] = brightness; brightest[k] = i;
                break;
            }
        }
        (seen, current) = (current, seen);
        for (int k = 0; k < Lights; k++)
        {
            if (brightest[k] < 0 || level[k] <= .02f)
            {
                if (Sources[k] != null) Sources[k].Enabled = false;
                continue;
            }
            Vector2 at = ConvertUnits.ToDisplayUnits(all[brightest[k]].Position);
            float flicker = .9f + .1f * VehicleFx.Random();
            Color color = FlareLight * MathF.Min(1f, level[k] * flicker * VehicleClientSettings.FlashStrength);
            Sources[k] ??= new LightSource(at, LightRange, color, null) { CastShadows = false };
            Sources[k].Position = at;
            Sources[k].Range = LightRange * (.6f + .4f * level[k]);
            Sources[k].Color = color;
            Sources[k].Enabled = true;
        }
    }

    internal static void Reset()
    {
        seen.Clear(); current.Clear();
        for (int k = 0; k < Lights; k++) { Sources[k]?.Remove(); Sources[k] = null; }
        clock = chaffClock = 0f;
    }
}
