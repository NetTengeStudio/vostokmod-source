using System;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Vostok.Vehicles.Core;
using Vostok.Weather.Snow;

namespace Vostok.Vehicles.Physics;

/// <summary>One rocker/spring Jacobian. Travel increases away from the chassis.</summary>
internal struct WheelSpring
{
    internal float Length, Rest, MaxTravel, BumpLength, BumpRate, Rate, CompressionDamper, ReboundDamper;
    internal float Support, FreeVelocity, Maximum, Width, TravelX;
    internal int ColumnStart, ColumnCount;
    internal float Radius { get; set; }

    // Solve F = [k(q - u dt) - c u] / s with
    // u = (v_free + invMass F dt) / s and s = dot(up,normal).
    // Dividing the stroke AND the force by s enforces virtual work on slopes.
    internal readonly float Load(float height, float velocity, float inverseMass, float dt)
    {
        if (!(Support > .2f) || !(Rate > 0) || !(dt > 0)) return 0f;
        float length = Length - height / Support;
        if (length > MaxTravel || length > Rest) return 0f;
        float elastic = Rate * (Rest - length);
        float rate = Rate;
        if (length < BumpLength)
        {
            rate += BumpRate;
            elastic += BumpRate * (BumpLength - length);
        }
        // The sign of velocity after the elastic impulse selects the branch,
        // not noise in the pre-step velocity of a parked truck.
        float damper = velocity * Support + inverseMass * dt * elastic < 0 ? CompressionDamper : ReboundDamper;
        float impedance = damper + dt * rate;
        float numerator = elastic * Support - impedance * velocity;
        float denominator = Support * Support + impedance * dt * inverseMass;
        return Math.Clamp(numerator / denominator, 0f, Maximum);
    }
}

internal struct WheelSupport
{
    internal float Load, SnowLoad, Height, Sinkage, HalfLength, Rolling, Plowing, Traction;
    internal float Density, Cohesion, Compaction;
    internal readonly float RoadLoad => MathF.Max(0, Load - SnowLoad);
}

internal static class WheelSupportSolver
{
    // Relative tangent velocity of row i changes when ANY tyre on the same
    // dynamic support pushes that support. r is measured from its own COM,
    // in the support's Farseer frame (not the truck or submarine frame).
    // For opposite forces the support contribution to v_chassis - v_support
    // is positive: t_i·t_j/m_s + (r_i×t_i)(r_j×t_j)/I_s.
    internal static void BuildSupportRows(Span<WheelContact> contacts, ReadOnlySpan<Body> supports,
        ReadOnlySpan<Vector2> surfacePoints, Vector2 worldGravity, float dt)
    {
        int count = contacts.Length;
        if (count > WheelDriveline.Axles || supports.Length < count || surfacePoints.Length < count)
            throw new ArgumentException("Expected up to three matched axle/support/point rows.");
        Span<float> row = stackalloc float[WheelDriveline.Axles];
        for (int i = 0; i < count; ++i)
        {
            ref WheelContact c = ref contacts[i];
            c.SupportTangentRow = default;
            c.SupportNormalDelta = c.SurfaceInverseMass = 0;
            c.SurfaceFreeDelta = default;
            Body deck = supports[i];
            if (!(c.Load > 0) || deck is not { Enabled: true, BodyType: BodyType.Dynamic, Mass: > 0 }) continue;

            float invM = 1f / deck.Mass;
            float inertia = BodyInertia.Centroidal(deck.Inertia, deck.Mass, deck.LocalCenter);
            float invI = !deck.FixedRotation && inertia > 0 ? 1f / inertia : 0f;
            Vector2 origin = deck.WorldCenter;
            float armI = WheeledDrive.Cross(surfacePoints[i] - origin, c.Tangent);
            float angular = armI * invI;
            row.Clear();
            for (int j = 0; j < count; ++j)
            {
                ref readonly WheelContact other = ref contacts[j];
                if (!(other.Load > 0) || !ReferenceEquals(deck, supports[j])) continue;
                Vector2 armJ = surfacePoints[j] - origin;
                row[j] = Vector2.Dot(c.Tangent, other.Tangent) * invM + angular * WheeledDrive.Cross(armJ, other.Tangent);
                // The normal solve is already finished. This includes j == i:
                // orthogonal directions at one point can still couple via pitch.
                float normal = Vector2.Dot(c.Tangent, other.Normal) * invM + angular * WheeledDrive.Cross(armJ, other.Normal);
                c.SupportNormalDelta += normal * (other.Load * dt);
            }
            c.SupportTangentRow = new Vector3(row[0], row[1], row[2]);
            c.SurfaceInverseMass = row[i]; // local Jacobian denominator only
            c.SurfaceFreeDelta = Gravity(deck, worldGravity) * dt;
        }
    }

    internal static Vector2 Gravity(Body body, Vector2 worldGravity) =>
        body is { BodyType: BodyType.Dynamic, IgnoreGravity: false } ? worldGravity * body.GravityScale : Vector2.Zero;

    // One front axle, symmetric rear beam. Fractions satisfy both sum F=mg
    // and sum moments=0 while the centre of mass lies within the wheelbase.
    internal static float AxleShare(ReadOnlySpan<float> axles, float center, int axle)
    {
        if (axles.Length < 2 || (uint)axle >= (uint)axles.Length) return 0;
        float rear = 0;
        for (int i = 1; i < axles.Length; i++) rear += axles[i];
        rear /= axles.Length - 1;
        if (!(rear > axles[0])) return 0;
        float front = Math.Clamp((rear - center) / (rear - axles[0]), 0, 1);
        return axle == 0 ? front : (1 - front) / (axles.Length - 1);
    }

    internal static void SetRates(ref WheelSpring spring, float emptyShareKg, float loadedShareKg, float frequencyHz,
        float health, float compressionRatio, float reboundRatio, float bumpMultiplier, float gravity, float loadFactor)
    {
        // Cargo changes inertia, sag and transferred load. It cannot change
        // the steel spring's rate, as it did when k came from current mass.
        float omega = MathF.Tau * frequencyHz;
        spring.Rate = emptyShareKg * omega * omega * health;
        float critical = 2 * MathF.Sqrt(MathF.Max(0f, spring.Rate * loadedShareKg));
        spring.CompressionDamper = critical * compressionRatio;
        spring.ReboundDamper = critical * reboundRatio;
        spring.BumpRate = spring.Rate * bumpMultiplier;
        spring.Maximum = MathF.Max(emptyShareKg, loadedShareKg) * gravity * loadFactor;
    }

    // response[i,j] is n_i M^-1 n_j^T including both contact arms. Solving
    // the three rows together is essential: otherwise each damper responds
    // to the entire gravity impulse as if the other two axles didn't exist.
    internal static void Solve(ReadOnlySpan<WheelSpring> springs, ReadOnlySpan<float> response,
        ReadOnlySpan<TyreColumn> columns, Span<WheelSupport> result, float dt)
    {
        int count = springs.Length;
        result.Clear();
        Span<float> ceilings = stackalloc float[count], capacities = stackalloc float[count];
        for (int i = 0; i < count; ++i)
        {
            ref readonly WheelSpring spring = ref springs[i];
            ReadOnlySpan<TyreColumn> strips = columns.Slice(spring.ColumnStart, spring.ColumnCount);
            ceilings[i] = SnowTyreMaterial.Envelope(strips);
            capacities[i] = SnowTyreMaterial.Reaction(strips, spring.Width, 0);
        }
        for (int pass = 0; pass < 8; ++pass)
        {
            float change = 0;
            for (int k = 0; k < count; ++k)
            {
                int i = (pass & 1) == 0 ? k : count - k - 1;
                ref readonly WheelSpring spring = ref springs[i];
                if (!(spring.Support > .2f)) continue;
                float free = spring.FreeVelocity;
                for (int j = 0; j < count; ++j)
                    if (j != i) free += response[i * count + j] * result[j].Load * dt;
                ref WheelSupport contact = ref result[i];
                float previous = contact.Load;
                contact = Balance(in spring, columns.Slice(spring.ColumnStart, spring.ColumnCount),
                    ceilings[i], capacities[i], free, response[i * count + i], dt);
                change = MathF.Max(change, MathF.Abs(previous - contact.Load));
            }
            if (change < .1f) break; // less than 0.1 N per axle
        }
        for (int i = 0; i < count; ++i)
        {
            ref readonly WheelSpring spring = ref springs[i];
            if (result[i].SnowLoad > 0)
                Integrate(columns.Slice(spring.ColumnStart, spring.ColumnCount), spring.Width, spring.Radius, spring.TravelX * dt, ref result[i]);
        }
    }

    private static WheelSupport Balance(in WheelSpring spring, ReadOnlySpan<TyreColumn> columns, float ceiling,
        float capacity, float free, float inverseMass, float dt)
    {
        float hard = spring.Load(0, free, inverseMass, dt);
        if (!(ceiling > 0 && capacity > 0)) return new WheelSupport { Load = hard };
        if (hard >= capacity)
            return new WheelSupport { Load = hard, SnowLoad = capacity, Sinkage = ceiling };
        if (!(spring.Load(ceiling, free, inverseMass, dt) > 0)) return default;

        // The spring demand rises with h, while the column reaction falls.
        // This brackets the common root; there is no prescribed snow pad.
        float low = 0, high = ceiling;
        for (int iteration = 0; iteration < 20; ++iteration)
        {
            float h = (low + high) * .5f;
            float demand = spring.Load(h, free, inverseMass, dt);
            float support = SnowTyreMaterial.Reaction(columns, spring.Width, h);
            if (demand > support) high = h;
            else low = h;
            if (high - low < 1e-7f) break;
        }
        float height = (low + high) * .5f;
        // A newly touching damper has a unilateral droop stop: it cannot
        // transmit more than the material supports at that stop.
        float load = MathF.Min(spring.Load(high, free, inverseMass, dt), SnowTyreMaterial.Reaction(columns, spring.Width, height));
        return new WheelSupport { Height = height, Sinkage = ceiling - height, Load = load, SnowLoad = load };
    }

    private static void Integrate(ReadOnlySpan<TyreColumn> columns, float width, float radius, float travel, ref WheelSupport result)
    {
        float area = 0, weight = 0, leading = 0, faceDensity = 0, faceCohesion = 0;
        if (radius <= 0)
            radius = MathF.Max(-columns[0].Offset + .5f * columns[0].Length, columns[^1].Offset + .5f * columns[^1].Length);
        float work = 0;
        foreach (ref readonly TyreColumn c in columns)
        {
            float pressure = c.Pressure(result.Height);
            if (!(pressure > 0)) continue;
            float strip = c.Length * width, load = pressure * strip;
            area += strip;
            weight += load;
            result.Density += c.Density * load;
            result.Cohesion += c.Cohesion * load;
            result.Compaction += SnowMaterial.CompactionMetric(c.Density) * load;
            // Coulomb strength is a CAP. Actual traction is the constrained
            // tyre impulse, not a second multiplication by yesterday's slip.
            result.Traction += c.Cohesion * strip + c.Friction * load;
            float stroke = SnowTyreMaterial.PermanentStroke(c.Depth, c.Stroke(result.Height));
            float previousX = c.Offset + travel;
            float swept = previousX * previousX - c.Offset * c.Offset;
            if (swept > 0 && stroke > 0)
            {
                float remaining = radius * radius - previousX * previousX;
                float shortening = remaining > 0 ? MathF.Min(stroke, swept /
                    ((MathF.Sqrt(remaining) + MathF.Sqrt(remaining + swept)) * (1 - SnowTyreMaterial.YieldStrain))) : stroke;
                float flow = MathF.Max(0, stroke - c.Depth * (1 - c.Density / SnowMaterial.MaxDensity));
                if (shortening > flow)
                {
                    float baseHeight = result.Height + flow * (1 - SnowTyreMaterial.YieldStrain);
                    float range = (shortening - flow) * (1 - SnowTyreMaterial.YieldStrain);
                    work += .5f * strip * (shortening - flow) * (c.Pressure(baseHeight + .21132487f * range) +
                        c.Pressure(baseHeight + .78867513f * range));
                }
            }
            if (c.Offset * travel >= 0 && c.Depth - result.Height > leading)
            {
                leading = c.Depth - result.Height;
                faceDensity = c.Density;
                faceCohesion = c.Cohesion;
            }
        }
        if (!(weight > 0)) return;
        result.Density /= weight;
        result.Cohesion /= weight;
        result.Compaction /= weight;
        result.Traction *= result.SnowLoad / weight;
        result.HalfLength = area / (2 * width);
        result.Plowing = SnowMaterial.BulldozingResistance(width, leading, faceDensity, faceCohesion);
        result.Rolling = MathF.Abs(travel) > 1e-6f ? work / MathF.Abs(travel) : 0;
    }

    // The rear rocker is a real degree of freedom with stops. Its generalized
    // load is the difference of the two axial reactions, not a height filter.
    internal static void AdvanceRocker(float middleForce, float rearForce, float beamMass, float damping,
        float limit, float dt, ref float offset, ref float speed)
    {
        if (!(limit > 0 && beamMass > 0)) { offset = speed = 0; return; }
        speed = (speed + (rearForce - middleForce) * dt / beamMass) / (1 + damping * dt / beamMass);
        float position = offset + speed * dt;
        offset = Math.Clamp(position, -limit, limit);
        if (position != offset) speed = 0;
    }
}
