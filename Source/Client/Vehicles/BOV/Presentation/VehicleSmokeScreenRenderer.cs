using System;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleSmokeScreenRenderer
{
    private const int TextureSize = 128, Variants = 4;
    private static Texture2D[] puffs;

    internal static void Initialize(GraphicsDevice graphics)
    {
        if (puffs != null) return;
        puffs = new Texture2D[Variants];
        for (int v = 0; v < Variants; v++)
        {
            var density = new float[TextureSize * TextureSize];
            uint seed = 0x9e3779b9u * (uint)(v + 1);
            for (int y = 0; y < TextureSize; y++)
                for (int x = 0; x < TextureSize; x++)
                {
                    float u = (x + .5f) / TextureSize * 2 - 1, w = (y + .5f) / TextureSize * 2 - 1;
                    float radius = MathF.Sqrt(u * u + w * w);
                    float bend = 1 + .38f * (Fractal(u * 1.7f + 5, w * 1.7f + 3, seed) - .5f);
                    float body = Math.Clamp((.96f - radius * bend) / .5f, 0, 1);
                    density[y * TextureSize + x] = body * (.55f + .75f * Fractal(u * 2.6f + 11, w * 2.6f + 7, seed ^ 0x5bd1e995u));
                }
            var pixels = new Color[TextureSize * TextureSize];
            for (int y = 0; y < TextureSize; y++)
                for (int x = 0; x < TextureSize; x++)
                {
                    float d = density[y * TextureSize + x];
                    float ahead = Sample(density, x - 3, y - 3), behind = Sample(density, x + 3, y + 3);
                    float lit = Math.Clamp(.5f + (behind - ahead) * 1.6f, 0, 1);
                    float shade = .56f + .5f * lit;
                    float alpha = Math.Clamp(d * 1.35f, 0, 1);
                    alpha *= alpha * (3 - 2 * alpha);
                    float r = Math.Clamp(shade * .92f, 0, 1), g = Math.Clamp(shade * .93f, 0, 1), b = Math.Clamp(shade * .97f, 0, 1);
                    pixels[y * TextureSize + x] = new Color(r * alpha, g * alpha, b * alpha, alpha);
                }
            puffs[v] = new Texture2D(graphics, TextureSize, TextureSize);
            puffs[v].SetData(pixels);
        }
    }

    internal static void Dispose()
    {
        if (puffs != null) foreach (Texture2D texture in puffs) texture?.Dispose();
        puffs = null;
    }

    internal static void Draw(SpriteBatch batch, in SmokeVolume cloud, double now, int quality)
    {
        if (puffs == null) return;
        float age = (float)(now - cloud.Created);
        if (!cloud.Active || age < 0 || age > cloud.Duration) return;
        Vector2 centre = VehicleSmokeSystem.Center(in cloud, now);
        float radius = cloud.Radius;
        float burst = 1 - MathF.Exp(-age * 2.1f);
        float creep = 1 + .22f * Math.Min(age, 30f) / 30f;
        uint seed = cloud.Id * 2654435761u;
        int count = quality == 0 ? 11 : quality == 1 ? 18 : 28;
        for (int p = 0; p < count; p++)
        {
            uint s = Hash(seed + (uint)p * 7919u);
            float a0 = Unit(s) * MathF.Tau, r0 = MathF.Sqrt(Unit(Hash(s + 1)));
            float lift = Unit(Hash(s + 2)), sizeRoll = Unit(Hash(s + 3)), dieRoll = Unit(Hash(s + 4));
            float angle = a0 + age * (.3f - .2f * r0) * ((p & 1) == 0 ? 1 : .8f);
            float spread = radius * burst * creep;
            Vector2 offset = new(MathF.Cos(angle) * r0 * spread * .62f, MathF.Sin(angle) * r0 * spread * .34f + radius * .1f * lift * burst);
            offset.X += MathF.Sin(age * .53f + a0 * 3f) * radius * .035f;
            offset.Y += MathF.Sin(age * .71f + a0 * 2f) * radius * .03f + age * (1.5f + 3f * lift);
            float size = radius * (.28f + .24f * sizeRoll) * (.5f + .5f * burst) * (1 + .2f * Math.Min(1f, age / 20f));
            float dies = cloud.Duration - 10f + dieRoll * 9f;
            float fade = Math.Clamp((dies - age) / 2.6f, 0, 1) * Math.Clamp(age * 4f - .15f * r0, 0, 1);
            float alpha = (.7f - .26f * r0) * fade;
            if (alpha <= .01f) continue;
            Texture2D texture = puffs[(p + (int)(cloud.Id % Variants)) % Variants];
            SpriteEffects flip = (s & 2) != 0 ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
            float scale = size * 2f / TextureSize;
            batch.Draw(texture, new Vector2(centre.X + offset.X, -(centre.Y + offset.Y)), null, Color.White * alpha, 0, new Vector2(TextureSize * .5f), scale, flip,
                .5f - r0 * .002f);
        }
    }

    private static float Sample(float[] density, int x, int y) =>
        density[Math.Clamp(y, 0, TextureSize - 1) * TextureSize + Math.Clamp(x, 0, TextureSize - 1)];

    private static uint Hash(uint value)
    {
        value ^= value >> 16; value *= 0x7feb352du; value ^= value >> 15; value *= 0x846ca68bu; value ^= value >> 16;
        return value;
    }

    private static float Unit(uint hash) => (hash & 0xffffff) * (1f / 16777216f);

    private static float Lattice(int x, int y, uint seed) => Unit(Hash((uint)x * 73856093u ^ (uint)y * 19349663u ^ seed));

    private static float Noise(float x, float y, uint seed)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
        float fx = x - ix, fy = y - iy;
        fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
        float a = Lattice(ix, iy, seed), b = Lattice(ix + 1, iy, seed), c = Lattice(ix, iy + 1, seed), d = Lattice(ix + 1, iy + 1, seed);
        return MathHelper.Lerp(MathHelper.Lerp(a, b, fx), MathHelper.Lerp(c, d, fx), fy);
    }

    private static float Fractal(float x, float y, uint seed)
    {
        float sum = 0, amplitude = .5f, total = 0;
        for (int octave = 0; octave < 4; octave++)
        {
            sum += Noise(x, y, seed + (uint)octave * 101u) * amplitude;
            total += amplitude;
            x *= 2.03f; y *= 2.03f; amplitude *= .5f;
        }
        return sum / total;
    }
}
