using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class FxWalls
{
    private const int Rays = 12, CacheSize = 16;
    private const float Reach = 650f, CellSize = 48f, Lifetime = .35f;
    private const int FansPerFrame = 6;

    private struct Fan
    {
        internal Vector2 Cell;
        internal double Time;
        internal bool Used;
        internal float Open, Near;
        internal Vector2 Exit;
        internal float[] Distance;
        internal Vector2[] Normal;
    }

    private static readonly Fan[] cache = new Fan[CacheSize];
    private static int next, madeThisFrame;
    private static double frame = -1;
    private static float bestFraction;
    private static Vector2 bestNormal;
    private static readonly Category Walls = Barotrauma.Physics.CollisionWall | Barotrauma.Physics.CollisionLevel;
    private static readonly Func<Fixture, Vector2, Vector2, float, float> callback = OnFixture;

    private static float OnFixture(Fixture fixture, Vector2 point, Vector2 normal, float fraction)
    {
        if (fixture == null || fixture.IsSensor || !fixture.Body.Enabled || (fixture.CollisionCategories & Walls) == Category.None ||
            fixture.UserData is Hull || fixture.Body.UserData is Hull or Submarine or Character or Limb or Item) return -1f;
        if (fixture.Body.UserData is Structure { IsPlatform: true }) return -1f;
        if (fraction < bestFraction) { bestFraction = fraction; bestNormal = normal; }
        return fraction;
    }

    internal static Vector2 Shape(FxEffect effect, Vector2 origin, Vector2 velocity)
    {
        float speed = velocity.Length();
        if (speed < 30f || VehicleFx.Quality == 0 || GameMain.World == null) return velocity;
        ref readonly FxRecipe recipe = ref FxCatalog.Get(effect);
        if (recipe.Shader is not (FxShader.Smoke or FxShader.Flame) || recipe.Gravity > 100f) return velocity;
        if (!TryFan(origin, out int index)) return velocity;
        ref Fan fan = ref cache[index];
        Vector2 direction = velocity / speed;
        float travel = MathF.Min(Reach, speed / MathF.Max(.8f, recipe.Drag));

        float closed = fan.Near;
        if (closed > .3f && fan.Exit.LengthSquared() > .01f)
        {
            float turn = Math.Clamp((closed - .3f) * 1.4f, 0f, .85f);
            direction = Vector2.Normalize(direction * (1f - turn) + Vector2.Normalize(fan.Exit) * turn);
        }

        float angle = MathF.Atan2(direction.Y, direction.X);
        float position = (angle < 0 ? angle + MathHelper.TwoPi : angle) / MathHelper.TwoPi * Rays;
        int low = (int)position % Rays, high = (low + 1) % Rays;
        int nearest = fan.Distance[low] <= fan.Distance[high] ? low : high;
        float clear = fan.Distance[nearest];
        if (clear < travel)
        {
            float keep = Math.Clamp(clear * .8f / travel, .12f, 1f);
            Vector2 normal = fan.Normal[nearest];
            return direction * speed * keep + normal * speed * (1f - keep) * .3f;
        }
        return direction * speed;
    }

    private static bool TryFan(Vector2 origin, out int index)
    {
        double now = Timing.TotalTime;
        if (frame != now) { frame = now; madeThisFrame = 0; }
        Vector2 cell = new(MathF.Floor(origin.X / CellSize), MathF.Floor(origin.Y / CellSize));
        for (int i = 0; i < CacheSize; i++)
            if (cache[i].Used && cache[i].Cell == cell && now - cache[i].Time < Lifetime) { index = i; return true; }
        index = -1;
        if (madeThisFrame >= FansPerFrame) return false;
        madeThisFrame++;
        index = next; next = (next + 1) % CacheSize;
        ref Fan fan = ref cache[index];
        fan.Distance ??= new float[Rays]; fan.Normal ??= new Vector2[Rays];
        fan.Cell = cell; fan.Time = now; fan.Used = true;
        Vector2 centre = new(cell.X * CellSize + CellSize * .5f, cell.Y * CellSize + CellSize * .5f);
        int near = 0;
        Vector2 exit = Vector2.Zero;
        for (int k = 0; k < Rays; k++)
        {
            float angle = k * MathHelper.TwoPi / Rays;
            Vector2 dir = new(MathF.Cos(angle), MathF.Sin(angle));
            fan.Distance[k] = Cast(centre, dir, out fan.Normal[k]);
            if (fan.Distance[k] < Reach * .55f) near++;
            else if (fan.Distance[k] > Reach * .85f) exit += dir * (fan.Distance[k] / Reach);
        }
        fan.Near = near / (float)Rays; fan.Exit = exit;
        return true;
    }

    internal static float Probe(Vector2 start, Vector2 direction, float reach, out Vector2 normal)
    {
        bestFraction = 1f; bestNormal = Vector2.Zero;
        normal = -direction;
        if (GameMain.World == null) return reach;
        Vector2 from = ConvertUnits.ToSimUnits(start), to = ConvertUnits.ToSimUnits(start + direction * reach);
        for (int i = -1; i < Submarine.Loaded.Count; i++)
        {
            Vector2 offset = i < 0 ? Vector2.Zero : Submarine.Loaded[i].SimPosition;
            GameMain.World.RayCast(callback, from - offset, to - offset, Walls);
        }
        if (bestFraction < 1f && bestNormal.LengthSquared() > .01f) normal = Vector2.Normalize(bestNormal);
        return bestFraction * reach;
    }

    private static float Cast(Vector2 start, Vector2 direction, out Vector2 normal)
    {
        bestFraction = 1f; bestNormal = Vector2.Zero;
        Vector2 from = ConvertUnits.ToSimUnits(start), to = ConvertUnits.ToSimUnits(start + direction * Reach);
        for (int i = -1; i < Submarine.Loaded.Count; i++)
        {
            Vector2 offset = i < 0 ? Vector2.Zero : Submarine.Loaded[i].SimPosition;
            GameMain.World.RayCast(callback, from - offset, to - offset, Walls);
        }
        normal = bestFraction < 1f && bestNormal.LengthSquared() > .01f ? Vector2.Normalize(bestNormal) : -direction;
        return bestFraction * Reach;
    }
}
