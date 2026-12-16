using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles.Effects;

internal sealed class FxBatchBuilder
{
    private readonly int[] counts = new int[(int)FxEffect.Count], starts = new int[(int)FxEffect.Count];

    internal FxBatchBuilder(int maximumParticles) => Vertices = new VertexPositionColorTexture[maximumParticles * 4];

    internal VertexPositionColorTexture[] Vertices { get; }
    internal int Count(FxEffect effect) => counts[(int)effect];
    internal int Start(FxEffect effect) => starts[(int)effect];

    internal int Build(ReadOnlySpan<FxParticle> particles, Matrix camera, int width, int height)
    {
        Array.Clear(counts);
        for (int i = 0; i < particles.Length; i++) counts[(int)particles[i].Effect]++;
        for (int i = 0, offset = 0; i < counts.Length; i++) { starts[i] = offset; offset += counts[i]; counts[i] = 0; }
        float scale = MathF.Sqrt(camera.M11 * camera.M11 + camera.M12 * camera.M12);
        int written = 0;
        for (int i = 0; i < particles.Length; i++)
        {
            ref readonly FxParticle particle = ref particles[i];
            ref readonly FxRecipe recipe = ref FxCatalog.Get(particle.Effect);
            float radius = recipe.RadiusAt(particle.Radius, particle.Age);
            Vector2 extrapolated = particle.Position + particle.Velocity * particle.PendingTime;
            Vector2 center = new(extrapolated.X, -extrapolated.Y);
            Vector2 screen = Vector2.Transform(center, camera);
            float extent = radius * scale * (2 + recipe.Stretch);
            if (screen.X < -extent || screen.Y < -extent || screen.X > width + extent || screen.Y > height + extent) continue;
            int slot = starts[(int)particle.Effect] + counts[(int)particle.Effect]++;
            Quad(slot, in particle, in recipe, center, radius, particle.Age / particle.Life);
            written++;
        }
        if (written == particles.Length) return written;
        int compact = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            if (counts[i] > 0 && starts[i] != compact) Array.Copy(Vertices, starts[i] * 4, Vertices, compact * 4, counts[i] * 4);
            starts[i] = compact;
            compact += counts[i];
        }
        return compact;
    }

    internal static float Envelope(FxShader shader, float t) => shader switch
    {
        FxShader.Flash => 1 - t * t,
        FxShader.Flame => MathHelper.SmoothStep(0, 1, MathF.Min(1, t * 10)) * MathF.Pow(1 - t, 1.4f),
        FxShader.Smoke => MathHelper.SmoothStep(0, 1, MathF.Min(1, t * 14)) * MathF.Pow(1 - t, 1.25f),
        FxShader.Spark => 1 - t,
        FxShader.Debris => 1 - MathHelper.SmoothStep(0, 1, Math.Clamp((t - .8f) * 5, 0, 1)),
        FxShader.Shock => MathF.Pow(1 - t, 1.6f),
        _ => MathF.Sin(MathF.PI * t)
    };

    private void Quad(int slot, in FxParticle particle, in FxRecipe recipe, Vector2 center, float radius, float t)
    {
        float fade = Envelope(recipe.Shader, t);
        Vector2 size = new(radius * 2);
        float angle = -(particle.Angle + particle.AngularVelocity * particle.PendingTime);
        if (recipe.Shader == FxShader.Spark)
        {
            Vector2 velocity = new(particle.Velocity.X, -particle.Velocity.Y);
            float speed = velocity.Length();
            size = new Vector2(MathF.Max(radius * 4, speed * recipe.Stretch), radius * 2);
            if (speed > .01f) angle = MathF.Atan2(velocity.Y, velocity.X);
        }
        else if (recipe.Stretch > 0) size.X *= 1 + recipe.Stretch * (1 - t);
        float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
        Vector2 axisX = new(cos * size.X * .5f, sin * size.X * .5f), axisY = new(-sin * size.Y * .5f, cos * size.Y * .5f);
        float intensity = Math.Clamp(particle.Intensity, 0, 4) * .25f;
        int v = slot * 4;
        Vertices[v] = Corner(center - axisX - axisY, 0, 0, fade, in particle, t, radius, intensity);
        Vertices[v + 1] = Corner(center + axisX - axisY, 1, 0, fade, in particle, t, radius, intensity);
        Vertices[v + 2] = Corner(center + axisX + axisY, 1, 1, fade, in particle, t, radius, intensity);
        Vertices[v + 3] = Corner(center - axisX + axisY, 0, 1, fade, in particle, t, radius, intensity);
    }

    private static VertexPositionColorTexture Corner(Vector2 position, float u, float v, float fade, in FxParticle particle, float t,
        float radius, float intensity)
    {
        float coverage = 1;
        if (particle.GroundNormal != Vector2.Zero)
            coverage = Math.Clamp(Vector2.Dot(new Vector2(position.X, -position.Y) - particle.Ground, particle.GroundNormal) /
                MathF.Max(1, radius) * .5f + .5f, 0, 1);
        return new VertexPositionColorTexture(new Vector3(position, intensity), new Color(fade, particle.Seed, t, coverage), new Vector2(u, v));
    }
}
