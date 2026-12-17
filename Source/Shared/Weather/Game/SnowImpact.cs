using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

internal static class SnowImpact
{
    internal static bool Apply(Ragdoll __instance, Fixture f1, Fixture f2, Vector2 worldNormal, Vector2 impactPos, ref Vector2 velocity)
    {
        if (!WeatherService.Active || !SnowRuntime.Ready || __instance is not AnimController anim ||
            anim.Character is not { IsHumanoid: true } c || SnowContacts.ExemptCharacter(c, anim)) return true;
        if (!SnowContacts.OwnsSupportBody(f1?.Body) && !SnowContacts.OwnsSupportBody(f2?.Body)) return true;
        float speed = Vector2.Dot(velocity, -worldNormal);
        if (!(speed > 0) || worldNormal.Y < .35f) return true;
        Vector2 world = ConvertUnits.ToDisplayUnits(impactPos) + (c.Submarine?.Position ?? Vector2.Zero);
        SnowField field = SnowRuntime.Field;
        bool predicted = !WeatherService.Authority;
        int i = field.ContactColumn(WeatherMap.Local(world), .18f, predicted);
        if (i < 0) return true;
        float mass = SnowContacts.LoadedMass(c);
        if (!(mass > 0 && float.IsFinite(mass))) return true;
        var snow = field.Strata(i, predicted);
        float area = c.IsKnockedDownOrRagdolled || c.IsDead ? .24f : .052f;
        float scale = ConvertUnits.ToDisplayUnits(1f) / WeatherService.UnitsPerMetre;
        float v = speed * scale;
        float pressure = SnowLocomotion.Load(mass, worldNormal.Y, v, 1) / area;
        var indentation = new SnowIndentation(in snow, field.VisualTread(i), MathF.Sqrt(.25f * area),
            pressure, 0, SnowLocomotion.ArrestTime);
        float energy = .5f * area * indentation.Plastic * (pressure + SnowMaterial.YieldPressure(snow.LaneDensity, snow.Bond));
        float residual = MathF.Sqrt(MathF.Max(0, v * v - 2 * energy / mass));
        velocity += worldNormal * ((v - residual) / scale);
        return true;
    }
}
