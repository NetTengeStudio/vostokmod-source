using FarseerPhysics;
using System;
using Barotrauma;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleProjectileTrails
{
    private struct Segment { internal Item Owner; internal Vector2 From, To; internal double Time; internal VehicleAmmunitionType Type; }
    private const double ExposureSeconds = .075;
    private const float MaximumStreakDisplay = 1200f;
    private static readonly Segment[] Segments = new Segment[512];
    private static int cursor;
    private static SpriteBatch batch;

    internal static void Record(Vector2 fromSim, Vector2 toSim, VehicleAmmunitionType type, Item owner = null)
    {
        if (!float.IsFinite(fromSim.X) || !float.IsFinite(fromSim.Y) ||
            !float.IsFinite(toSim.X) || !float.IsFinite(toSim.Y)) return;
        Vector2 from = ConvertUnits.ToDisplayUnits(fromSim), to = ConvertUnits.ToDisplayUnits(toSim);
        Vector2 delta = to - from;
        float length = delta.Length();
        if (!float.IsFinite(length) || length < .001f || type == VehicleAmmunitionType.Safe) return;
        if (length > MaximumStreakDisplay) from = to - delta * (MaximumStreakDisplay / length);
        Segments[cursor] = new Segment { Owner = owner, From = from,
            To = to, Time = Timing.TotalTime, Type = type };
        cursor = (cursor + 1) % Segments.Length;
    }

    internal static void Clip(Item owner, Vector2 stopSim)
    {
        Vector2 stop = ConvertUnits.ToDisplayUnits(stopSim);
        for (int i = 0; i < Segments.Length; i++)
        {
            ref Segment segment = ref Segments[i];
            if (segment.Owner != owner) continue;
            Vector2 direction = segment.To - segment.From;
            float lengthSquared = direction.LengthSquared();
            if (lengthSquared < .001f) { segment = default; continue; }
            float fraction = Vector2.Dot(stop - segment.From, direction) / lengthSquared;
            if (fraction <= 0) segment = default;
            else if (fraction < 1) segment.To = segment.From + direction * fraction;
        }
    }

    internal static void Draw(GraphicsDevice graphics, Camera camera)
    {
        if (camera == null || graphics == null) return;
        batch ??= new SpriteBatch(graphics);
        batch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearClamp);
        for (int i = 0; i < Segments.Length; i++)
        {
            ref readonly Segment s = ref Segments[i];
            double age = Timing.TotalTime - s.Time;
            if (s.Type == VehicleAmmunitionType.Safe || age < 0 || age >= ExposureSeconds) continue;
            Vector2 from = camera.WorldToScreen(s.From), to = camera.WorldToScreen(s.To);
            if (MathF.Max(from.X, to.X) < 0 || MathF.Min(from.X, to.X) > GameMain.GraphicsWidth ||
                MathF.Max(from.Y, to.Y) < 0 || MathF.Min(from.Y, to.Y) > GameMain.GraphicsHeight) continue;
            Color color = s.Type == VehicleAmmunitionType.Apfsds ? new Color(255, 218, 135) :
                s.Type == VehicleAmmunitionType.Heat ? new Color(255, 130, 70) : new Color(255, 190, 85);
            byte alpha = (byte)(210 * (1 - age / ExposureSeconds));
            color.A = alpha;
            GUI.DrawLine(batch, from, to, new Color(color.R, color.G, color.B, (int)(alpha * .22f)), width: MathF.Max(6f, camera.Zoom * 9f));
            GUI.DrawLine(batch, from, to, color, width: MathF.Max(2f, camera.Zoom * 3f));
            GUI.DrawLine(batch, from, to, new Color(255, 245, 215, (int)alpha), width: 1f);
            Vector2 direction = to - from;
            float screenLength = direction.Length();
            if (screenLength > .001f)
                GUI.DrawLine(batch, to - direction * (MathF.Min(5f, screenLength) / screenLength), to,
                    new Color(255, 252, 230, (int)alpha), width: MathF.Max(3f, camera.Zoom * 5f));
        }
        batch.End();
        batch.Begin(SpriteSortMode.Deferred, BlendState.Additive, SamplerState.LinearClamp);
        VehicleTacticalVisuals.FlushLight(batch, camera);
        batch.End();
    }

    internal static void Reset() { Array.Clear(Segments); cursor = 0; VehicleShellVoices.Reset(); VehicleMotorPlume.Reset(); }
    internal static void Dispose() { Reset(); batch?.Dispose(); batch = null; }
}
