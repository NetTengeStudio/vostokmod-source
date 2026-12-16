using System;
using Barotrauma;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Vehicles.Physics;

internal sealed class RotorWashField
{
    internal struct Source
    {
        internal ushort Id;
        internal Vector2 Position;
        internal Vec2 LocalOrigin;
        internal float Radius, Height, Wake;
        internal double Updated;
        internal ulong LosRevision;
        internal Vec2 LosOrigin;
        internal byte[] LosGrid;
    }
    private const int LosW = 32, LosH = 16;
    private const float LosCell = 2.0f, LosHalfW = LosW * LosCell * 0.5f, LosBelow = 4.0f;
    private static Source[] sources = new Source[16];
    private static int sourceCount;
    internal static bool HasWake => sourceCount != 0;
    internal static ReadOnlySpan<Source> Active => sources.AsSpan(0, sourceCount);
    private static readonly ushort[] sourceMap = new ushort[1 << 16];
    internal const double SourceLease = .25;
    private const int InitialBodyCapacity = 24;
    private const float DepthMetres = .4f, HeightBand = 3f, GroundRange = 40f;
    private Body[] bodies = new Body[InitialBodyCapacity];
    private readonly Func<Fixture, bool> collect;
    private int count;
    private Body self;

    internal RotorWashField() => collect = Collect;

    internal int Apply(Item vehicle, RotorcraftRuntime runtime, GroundProbe probe, Vector2 hub, float density, bool forces = true)
    {
        if (vehicle.body?.FarseerBody is not { } body || GameMain.World == null)
        {
            Remove(vehicle.ID);
            return 0;
        }
        float induced = runtime.State.Flow.InducedVelocity, radius = runtime.Spec.Rotor.Radius;
        if (!(induced > 0f) || !probe.Cast(GameMain.World, body, hub, hub - new Vector2(0f, GroundRange * runtime.WorldScale),
            Vector2.UnitY, out _, out _, out Vector2 ground, out _))
        {
            Remove(vehicle.ID);
            return 0;
        }
        float wake = RotorDownwash.GroundWake(induced, (hub.Y - ground.Y) / runtime.WorldScale, radius);
        float reach = RotorDownwash.Reach(wake, radius, RotorDownwash.PushSpeed) * runtime.WorldScale;
        if (!(reach > 0f))
        {
            Remove(vehicle.ID);
            return 0;
        }
        float centre = ground.X - RotorDownwash.Impingement((hub.Y - ground.Y) / runtime.WorldScale, induced, body.LinearVelocity.X / runtime.WorldScale) * runtime.WorldScale;
        Vector2 source = new(centre, ground.Y + .05f * runtime.WorldScale);
        if (probe.Cast(GameMain.World, body, hub, source, Vector2.Zero, out _, out _, out _, out _))
        {
            Remove(vehicle.ID);
            return 0;
        }
        Vector2 offset = vehicle.Submarine?.SimPosition ?? Vector2.Zero;
        Publish(vehicle.ID, new Vector2(centre, ground.Y) + offset, radius * runtime.WorldScale,
            MathF.Max(.01f, hub.Y - ground.Y), wake);
        if (!forces) return 0;
        var bounds = new AABB(new Vector2(centre - reach, ground.Y - .5f * runtime.WorldScale) + offset, new Vector2(centre + reach, ground.Y + HeightBand * runtime.WorldScale) + offset);
        self = body;
        count = 0;
        GameMain.World.QueryAABB(collect, ref bounds);
        int pushed = 0;
        for (int i = 0; i < count; i++)
        {
            Body other = bodies[i];
            bodies[i] = null;
            if (other == null || !other.Enabled) continue;
            if (probe.Cast(GameMain.World, body, source, other.WorldCenter - offset, Vector2.Zero,
                out Body obstacle, out _, out _, out _) && obstacle != other) continue;
            float distance = other.WorldCenter.X - offset.X - centre;
            float outwash = RotorDownwash.Outwash(wake, radius, distance / runtime.WorldScale);
            if (other.FixtureList.Count == 0) continue;
            other.FixtureList[0].GetAABB(out AABB box, 0);
            float area = MathF.Max(.05f, box.Height / runtime.WorldScale) * MathF.Min(DepthMetres, MathF.Max(.1f, box.Width / runtime.WorldScale));
            Vector2 force = RotorDownwash.Push(density, outwash, area, other.Mass, distance) * runtime.WorldScale;
            if (force == Vector2.Zero) continue;
            other.ApplyForce(force, other.WorldCenter);
            pushed++;
        }
        self = null;
        return pushed;
    }

    private static void Publish(ushort id, Vector2 position, float radius, float height, float wake)
    {
        int slot = sourceMap[id] - 1;
        if (slot < 0)
        {
            if (sourceCount == sources.Length) Array.Resize(ref sources, sourceCount * 2);
            slot = sourceCount++; sourceMap[id] = checked((ushort)(slot + 1));
        }
        Vec2 localOrigin = WeatherMap.Local(ConvertUnits.ToDisplayUnits(position)) + new Vec2(0, .12f);
        byte[] losGrid = sources[slot].LosGrid;
        ulong losRev = sources[slot].LosRevision;
        Vec2 losOrig = sources[slot].LosOrigin;
        if (losGrid != null && (MathF.Abs(localOrigin.X - losOrig.X) > 0.5f || MathF.Abs(localOrigin.Y - losOrig.Y) > 0.5f))
            losRev = 0;
        sources[slot] = new Source
        {
            Id = id, Position = position, LocalOrigin = localOrigin,
            Radius = radius, Height = height, Wake = wake, Updated = Timing.TotalTime,
            LosRevision = losRev, LosOrigin = losRev != 0 ? losOrig : localOrigin, LosGrid = losGrid
        };
    }

    internal static void Remove(ushort id)
    {
        int index = sourceMap[id] - 1;
        if (index < 0) return;
        sourceMap[id] = 0;
        int last = --sourceCount;
        if (index != last) { sources[index] = sources[last]; sourceMap[sources[index].Id] = checked((ushort)(index + 1)); }
        sources[last] = default;
    }

    internal static void PruneExpired()
    {
        if (sourceCount == 0) return;
        double now = Timing.TotalTime;
        for (int i = 0; i < sourceCount;)
        {
            if (now - sources[i].Updated > SourceLease)
            {
                Remove(sources[i].Id);
                continue;
            }
            i++;
        }
    }

    internal static Vector2 Sample(Vector2 world, ushort excluded) => Sample(Active, world, excluded);

    internal static Vector2 Sample(ReadOnlySpan<Source> sources, Vector2 world, ushort excluded)
    {
        if (sources.IsEmpty) return Vector2.Zero;
        Vector2 point = ConvertUnits.ToSimUnits(world), velocity = Vector2.Zero;
        WeatherGrid grid = WeatherService.Grid;
        WeatherGeometry geometry = grid?.Geometry;
        Vec2 target = default;
        bool hasTarget = false;
        ulong airRev = grid != null ? ((ulong)WeatherMap.Revision << 32) | (uint)grid.AirRevision : 0UL;
        if (airRev == 0UL) airRev = 1UL;
        for (int s = 0; s < sources.Length; s++)
        {
            ref readonly Source source = ref sources[s];
            if (source.Id == excluded) continue;
            Vector2 wind = RotorAirflow.Sample(point - source.Position, source.Radius, source.Height, source.Wake);
            if (wind == Vector2.Zero) continue;
            if (geometry != null)
            {
                if (!hasTarget) { target = WeatherMap.Local(world) + new Vec2(0, .06f); hasTarget = true; }
                Vec2 origin = source.LocalOrigin;
                if (excluded == 0 && s < sourceCount && ReferenceEquals(sources[s].LosGrid, RotorWashField.sources[s].LosGrid))
                {
                    ref Source mutable = ref RotorWashField.sources[s];
                    if (mutable.LosGrid == null) mutable.LosGrid = new byte[LosW * LosH];
                    if (mutable.LosRevision != airRev)
                    {
                        Array.Clear(mutable.LosGrid);
                        mutable.LosOrigin = origin;
                        mutable.LosRevision = airRev;
                    }
                    int gx = (int)MathF.Floor((target.X - (mutable.LosOrigin.X - LosHalfW)) * (1f / LosCell));
                    int gy = (int)MathF.Floor((target.Y - (mutable.LosOrigin.Y - LosBelow)) * (1f / LosCell));
                    if ((uint)gx < LosW && (uint)gy < LosH)
                    {
                        int cell = gy * LosW + gx;
                        byte cached = mutable.LosGrid[cell];
                        if (cached == 0)
                        {
                            Vec2 cellCenter = new Vec2(mutable.LosOrigin.X - LosHalfW + (gx + 0.5f) * LosCell, mutable.LosOrigin.Y - LosBelow + (gy + 0.5f) * LosCell);
                            cached = geometry.SnowSegmentClear(origin, cellCenter) ? (byte)2 : (byte)1;
                            mutable.LosGrid[cell] = cached;
                        }
                        if (cached == 1) continue;
                    }
                    else if (!geometry.SnowSegmentClear(origin, target)) continue;
                }
                else if (!geometry.SnowSegmentClear(origin, target)) continue;
            }
            velocity += wind;
        }
        return velocity;
    }

    internal static void CopyWakeBounds(ReadOnlySpan<Source> sources, System.Collections.Generic.List<WeatherRect> output, Vector2 frameDisplay, float unitsPerMetre)
    {
        if (sources.IsEmpty || !(unitsPerMetre > 0)) return;
        float simToMetre = ConvertUnits.ToDisplayUnits(1) / unitsPerMetre;
        float invUnits = 1f / unitsPerMetre;
        foreach (ref readonly Source source in sources)
        {
            float agl = source.Height * simToMetre;
            if (agl >= 10f) continue;
            // The near-ground sheet scours to its detachment ring. Airflow outside can still advect airborne snow.
            float radius = source.Radius * simToMetre;
            float ring = MathF.Min(1.75f * radius, 1.30f * radius + .16f * agl);
            float reach = MathF.Min(ring, RotorAirflow.InfluenceRadius(source.Radius, source.Wake, RotorDownwash.SnowThreshold) * simToMetre);
            if (!(reach > 0f)) continue;
            Vector2 worldDisplay = ConvertUnits.ToDisplayUnits(source.Position);
            float cx = (worldDisplay.X - frameDisplay.X) * invUnits;
            float gy = (worldDisplay.Y - frameDisplay.Y) * invUnits;
            float height = MathF.Max(source.Height * simToMetre, 4f);
            output.Add(new WeatherRect(cx - reach, gy - .5f, cx + reach, gy + height));
        }
    }

    private bool Collect(Fixture fixture)
    {
        Body body = fixture?.Body;
        if (body == null || body == self || body.BodyType != BodyType.Dynamic || fixture.IsSensor) return true;
        bool candidate = VehicleCollisionPolicy.Owner(body.UserData) switch
        {
            Character character => !character.Removed,
            Limb limb => limb.character is { Removed: false },
            Item item => !item.Removed && item.ParentInventory == null && !ReferenceEquals(item, self.UserData),
            _ => false
        };
        if (!candidate) return true;
        for (int i = 0; i < count; i++) if (bodies[i] == body) return true;
        if (count == bodies.Length) Array.Resize(ref bodies, count * 2);
        bodies[count++] = body;
        return true;
    }
}
