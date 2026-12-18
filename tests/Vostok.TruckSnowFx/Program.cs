using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Vehicles.Effects;
using Vostok.Core;
using Vostok.Vehicles;
using Vostok.Vehicles.Physics;
using Vostok.Weather;
using Vostok.Weather.Snow;

internal static class TruckSnowFxChecks
{
    private static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    private static void Main()
    {
        var grid = new WeatherGrid(new WeatherRect(-8, -5, 8, 8), .125f, 160000);
        grid.PaintConvex([new(-6, -1), new(6, -1), new(6, 0), new(-6, 0)], snowSurfaceId: 1);
        grid.Seal();
        var field = new SnowField(SnowTopology.Build(grid), null);
        field.Initialize(.4f, 160);
        var pool = new SnowParticles();
        int Count(float rim, float ground, float depth, int hz = 60, bool local = true, bool active = true)
        {
            pool.Clear();
            TruckPlumes.Clear();
            WheelSnowFx fx = default;
            float dt = 1f / hz, slip = rim - ground;
            var c = new WheelContact {
                Load = 30000, SnowForce = 30000, SnowSinkage = depth, SlipSpeed = slip, GroundSpeed = ground,
                Travel = ground * dt, PlowWork = 250 * MathF.Abs(ground) * dt, ShearWork = 8200 * MathF.Abs(slip) * dt
            };
            ulong snow = WheeledSnow.Pack(0, 0, depth, 0, .25f);
            ulong tread = WheeledSnow.PackTread(0, 0, WheeledSnow.SlipRatio(rim, ground), 0);
            WheelSnowSample s = WheelSnowSample.Read(0, active, snow, tread, rim, ground, in c, local, dt);
            for (int i = 0; i < hz; ++i)
                fx.Emit(pool, field, 4, new(0, .996f - depth), new(ground, 0), .596f, Vec2.UnitX, Vec2.UnitY, in s, dt);
            return pool.Count;
        }

        double mass = field.TotalMass;
        Check(Count(0, 0, .1f) == 0 && Count(6, 0, .1f, active: false) == 0, "inactive contact");
        Check(Count(6, 0, .002f) == 0 && Count(6, 0, .002f, local: false) == 0, "thin film");
        Check(Count(6, 6, .125f) > 4 * Count(6, 6, .025f), "rut contrast");
        int spin = Count(6, 0, .1f);
        Check(spin > 0 && pool.At(pool.Active[0]).Position.X < 0 && pool.At(pool.Active[0]).Velocity.X < 0, "spin jet");
        Check(Count(0, 6, .1f) > 0 && pool.At(pool.Active[0]).Position.X > 0 && pool.At(pool.Active[0]).Velocity.X > 0, "locked jet");
        Check(Count(0, -6, .1f, local: false) > 0 && pool.At(pool.Active[0]).Position.X < 0, "reverse lock");
        Check(Math.Abs(Count(6, 0, .1f, 30) - spin) <= 1 && Math.Abs(Count(6, 0, .1f, 144) - spin) <= 1, "rate drift");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 120; i++) Count(6, 0, .1f);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(bytes == 0, "emitter allocations");
        Check(field.TotalMass == mass && field.Flights.Count == 0, "world changed");
        Plumes();
        Console.WriteLine($"wheel snow checks passed: spin={spin}, bytes={bytes}");
    }

    private static void Plumes()
    {
        var mesh = new VertexPositionColorTexture[TruckPlumes.Budget * 4];
        Matrix view = Matrix.CreateTranslation(420, 400, 0);
        Vector2 jet = new(75, 38), wind = new(120, 0);
        int Draw(float alpha) => TruckPlumes.Build(mesh, view, 1200, 800, alpha, false);
        Vector2 Mid(int v)
        {
            Vector3 p = .5f * (mesh[v].Position + mesh[v + 1].Position);
            return new(p.X, -p.Y);
        }
        void Tick(float dt)
        {
            TruckPlumes.Feed(7, TruckPlumes.Medium.Exhaust, default, jet, .8f, .4f);
            TruckPlumes.Step(dt, wind, null);
        }
        Vector2 oldest = default;
        foreach (int hz in new[] { 30, 60, 144 })
        {
            TruckPlumes.Clear();
            for (int i = 0; i < hz; ++i) Tick(1f / hz);
            int n = Draw(1);
            Check(n >= 28 && n <= 63, "history density");
            for (int v = 0; v < 4 * n; ++v)
                Check(MathF.Abs(MathF.Abs(mesh[v].TextureCoordinate.X) - 4 * mesh[v].Position.Z) < .00001f, "cross section");
            Vector2 advected = Mid(0);
            if (hz == 30) oldest = advected;
            Check(advected.X > 95 && Vector2.Distance(oldest, advected) < .002f, "wind drift");
            Vector2 head = new(12, 4);
            TruckPlumes.Anchor(7, head);
            Check(Draw(.37f) == n && Vector2.Distance(head, Mid(n * 4 - 2)) < .001f, "draw anchor");
            Check(TruckPlumes.Build(mesh, Matrix.CreateTranslation(5000, 0, 0), 1200, 800, 1, false) == 0, "culling");
            TruckPlumes.Feed(7, TruckPlumes.Medium.Exhaust, new(400, 0), jet, .8f);
            Check(Draw(1) == n, "teleport bridge");
            for (int i = 0; i < hz * 3; ++i) TruckPlumes.Step(1f / hz, wind, null);
            Check(TruckPlumes.Count == 0 && Draw(1) == 0, "stale plume");
        }
        for (int i = 0; i < 200; ++i) { Tick(1f / 60); Draw(1); }
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i) { Tick(1f / 60); Draw(.5f); }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(bytes == 0, "plume allocations");
        TruckPlumes.Clear();
        Console.WriteLine($"flow checks passed: drift={oldest.X:f3}, bytes={bytes}");
    }
}
