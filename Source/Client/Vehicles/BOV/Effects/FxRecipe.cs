using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal readonly struct FxRecipe
{
    internal readonly FxShader Shader;
    internal readonly FxLayer Layer;
    internal readonly float Life, Radius, Growth, GrowthDecay, Drag, Gravity, Buoyancy, Turbulence, Stretch, Spin;
    internal readonly float Emissive, Opacity, Light;
    internal readonly float Variance;
    internal readonly Vector3 Low, High;
    internal readonly byte Priority;

    internal FxRecipe(FxShader shader, FxLayer layer, float life, float radius, float growth, float growthDecay, float drag,
        float gravity, float buoyancy, float turbulence, float stretch, float spin, float emissive, float opacity, float light,
        Vector3 low, Vector3 high, byte priority, float variance = .3f)
    {
        Shader = shader; Layer = layer; Life = life; Radius = radius; Growth = growth; GrowthDecay = growthDecay; Drag = drag;
        Gravity = gravity; Buoyancy = buoyancy; Turbulence = turbulence; Stretch = stretch; Spin = spin;
        Emissive = emissive; Opacity = opacity; Light = light; Low = low; High = high; Priority = priority; Variance = variance;
    }

    internal float RadiusAt(float baseRadius, float age) =>
        baseRadius + (GrowthDecay > 0 ? Growth * (1 - MathF.Exp(-GrowthDecay * age)) / GrowthDecay : Growth * age);
}
