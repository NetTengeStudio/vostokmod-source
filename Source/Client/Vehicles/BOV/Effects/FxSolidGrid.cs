using System;
using System.Collections.Generic;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal sealed class FxSolidGrid : IFxCollider
{
    internal const float Cell = 32f;
    private const int Side = 256, Words = Side * Side / 64, TestsPerFrame = 12000;
    private static readonly Vector2[] Samples = { new(.5f, .5f), new(.17f, .17f), new(.83f, .17f), new(.17f, .83f), new(.83f, .83f) };
    private const double RefreshSeconds = 4.0;
    private static readonly Category Walls = Barotrauma.Physics.CollisionWall | Barotrauma.Physics.CollisionLevel;

    private ulong[] live = new ulong[Words], building = new ulong[Words];
    private int liveX, liveY, buildX, buildY;
    private bool hasLive, building_;
    private double builtAt;
    private readonly List<(Fixture Fixture, Vector2 Offset)> fixtures = new();
    private int fixtureIndex, cellIndex;

    public bool Ready => hasLive;
    public float CellSize => Cell;

    internal void Update(Vector2 centre)
    {
        if (GameMain.World == null) { hasLive = false; return; }
        int cx = (int)MathF.Floor(centre.X / Cell) - Side / 2, cy = (int)MathF.Floor(centre.Y / Cell) - Side / 2;
        if (!building_)
        {
            bool outside = !hasLive || Math.Abs(cx - liveX) > Side / 4 || Math.Abs(cy - liveY) > Side / 4;
            if (outside || Timing.TotalTime - builtAt > RefreshSeconds) Begin(cx, cy);
            else return;
        }
        Advance();
    }

    private void Begin(int x, int y)
    {
        building_ = true; buildX = x; buildY = y; fixtureIndex = 0; cellIndex = 0;
        Array.Clear(building);
        fixtures.Clear();
        var box = new FarseerPhysics.Collision.AABB(ConvertUnits.ToSimUnits(new Vector2(x * Cell, y * Cell)), ConvertUnits.ToSimUnits(new Vector2((x + Side) * Cell, (y + Side) * Cell)));
        for (int frame = -1; frame < Submarine.Loaded.Count; frame++)
        {
            Vector2 offset = frame < 0 ? Vector2.Zero : Submarine.Loaded[frame].SimPosition;
            FarseerPhysics.Collision.AABB local = new(box.LowerBound - offset, box.UpperBound - offset);
            GameMain.World.QueryAABB(fixture =>
            {
                if (Accept(fixture)) fixtures.Add((fixture, offset));
                return true;
            }, ref local);
        }
    }

    private static bool Accept(Fixture fixture)
    {
        if (fixture == null || fixture.IsSensor || !fixture.Body.Enabled || (fixture.CollisionCategories & Walls) == Category.None) return false;
        return fixture.Body.UserData switch
        {
            Structure structure => !structure.IsPlatform && structure.HasBody,
            Item item => item.HasTag(Plugin.VehicleTagId) && item.Condition > 0f,
            Hull or Submarine or Character or Limb => false,
            _ => (fixture.CollisionCategories & Barotrauma.Physics.CollisionLevel) != 0
        };
    }

    private void Advance()
    {
        int budget = TestsPerFrame;
        while (budget > 0 && fixtureIndex < fixtures.Count)
        {
            (Fixture fixture, Vector2 offset) = fixtures[fixtureIndex];
            fixture.GetAABB(out FarseerPhysics.Collision.AABB aabb, 0);
            Vector2 low = ConvertUnits.ToDisplayUnits(aabb.LowerBound + offset), high = ConvertUnits.ToDisplayUnits(aabb.UpperBound + offset);
            int x0 = Math.Max(0, (int)MathF.Floor(low.X / Cell) - buildX), x1 = Math.Min(Side - 1, (int)MathF.Floor(high.X / Cell) - buildX);
            int y0 = Math.Max(0, (int)MathF.Floor(low.Y / Cell) - buildY), y1 = Math.Min(Side - 1, (int)MathF.Floor(high.Y / Cell) - buildY);
            int width = x1 - x0 + 1, total = width > 0 && y1 >= y0 ? width * (y1 - y0 + 1) : 0;
            while (cellIndex < total && budget > 0)
            {
                int x = x0 + cellIndex % width, y = y0 + cellIndex / width;
                int bit = y * Side + x;
                if ((building[bit >> 6] >> (bit & 63) & 1UL) == 0)
                    for (int s = 0; s < Samples.Length; s++)
                    {
                        budget--;
                        Vector2 sample = ConvertUnits.ToSimUnits(new Vector2((buildX + x + Samples[s].X) * Cell, (buildY + y + Samples[s].Y) * Cell)) - offset;
                        if (fixture.TestPoint(ref sample)) { building[bit >> 6] |= 1UL << (bit & 63); break; }
                    }
                else budget--;
                cellIndex++;
            }
            if (cellIndex >= total) { fixtureIndex++; cellIndex = 0; }
        }
        if (fixtureIndex >= fixtures.Count)
        {
            (live, building) = (building, live);
            liveX = buildX; liveY = buildY; hasLive = true; building_ = false; builtAt = Timing.TotalTime;
            fixtures.Clear();
        }
    }

    private bool Cell_(int x, int y)
    {
        x -= liveX; y -= liveY;
        if ((uint)x >= Side || (uint)y >= Side) return false;
        int bit = y * Side + x;
        return (live[bit >> 6] >> (bit & 63) & 1UL) != 0;
    }

    public bool Solid(Vector2 point) => hasLive && Cell_((int)MathF.Floor(point.X / Cell), (int)MathF.Floor(point.Y / Cell));

    public Vector2 Normal(Vector2 point)
    {
        int x = (int)MathF.Floor(point.X / Cell), y = (int)MathF.Floor(point.Y / Cell);
        float gx = 0, gy = 0;
        for (int d = 1; d <= 2; d++)
        {
            gx += (Cell_(x - d, y) ? 1f : 0f) - (Cell_(x + d, y) ? 1f : 0f);
            gy += (Cell_(x, y - d) ? 1f : 0f) - (Cell_(x, y + d) ? 1f : 0f);
        }
        Vector2 n = new(gx, gy);
        return n.LengthSquared() > .01f ? Vector2.Normalize(n) : Vector2.UnitY;
    }

    internal void Reset() { hasLive = false; building_ = false; fixtures.Clear(); Array.Clear(live); }
}
