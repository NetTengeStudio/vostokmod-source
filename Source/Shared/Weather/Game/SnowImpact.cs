using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather;

internal static class SnowImpact
{
    internal static bool Apply(Ragdoll __instance, Fixture f1, Fixture f2, Vector2 worldNormal, Vector2 impactPos, ref Vector2 velocity)
    {
        if (!WeatherService.Active || !SnowRuntime.Ready || SnowRuntime.Field == null) return true;
        if (__instance == null || __instance.InWater || (__instance as AnimController)?.IsClimbing == true) return true;

        bool hitSnowSupport = SnowContacts.OwnsSupportBody(f1?.Body) || SnowContacts.OwnsSupportBody(f2?.Body);
        float minNormalY = hitSnowSupport ? 0.30f : 0.60f;
        if (MathF.Abs(worldNormal.Y) < minNormalY) return true;

        float speed = Vector2.Dot(velocity, -worldNormal);
        if (speed <= 0f) return true;

        // Cushion stun/impact impulses on our ChainShape bearing collider (SupportMarker):
        // normal jumps, runs, and 1.6m snowdrift descents never stun or knock down characters.
        if (hitSnowSupport && speed <= 8.5f)
            return false;

        Vector2 offset = __instance.Character?.Submarine?.Position ?? Vector2.Zero;
        Vector2 world = ConvertUnits.ToDisplayUnits(impactPos) + offset;
        Vec2 point = WeatherMap.Local(world);
        SnowField snow = SnowRuntime.Field;
        int id = snow.FindCover(point, 0.75f, includePrediction: false);
        if (id < 0) return !hitSnowSupport;

        float depth = snow.Depth(id);
        if (depth < SnowContactModel.DustingDepth) return !hitSnowSupport;

        ref readonly SnowTopologyNode nd = ref snow.Topology.Nodes[id];
        var tmp = new SnowNode { Volume = snow.NodeVolume(id), Mass = snow.NodeMass(id) };
        float eqStroke = SnowMaterial.EquilibriumSinkage(in tmp, nd.ArcWidth, 32000f, 0.16f, snow.Crust[id]);
        float stroke = MathF.Max(eqStroke, SnowBearingProfile.SoftSink(depth) * (1f - snow.ActiveCompaction[id] * 0.5f));
        if (stroke <= 0.01f) return true;

        float residual = MathF.Sqrt(MathF.Max(0f, speed * speed - 2f * SnowMaterial.Gravity * stroke * 2.4f));
        velocity += worldNormal * (speed - residual);
        return true;
    }
}
