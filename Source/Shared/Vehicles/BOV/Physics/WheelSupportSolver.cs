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
    internal float Sag, Support, FreeVelocity, Maximum, Width, TravelX;
    internal int ColumnStart, ColumnCount;
    internal float Radius { get; set; }

    // Solve F = [k(q - u dt) - c u] / s with
    // u = (v_free + invMass F dt) / s and s = dot(up,normal).
    // Dividing the stroke AND the force by s enforces virtual work on slopes.
    internal readonly float Load(float height, float velocity, float inverseMass, float dt)
    {
        if (!(Support > .2f) || !(Rate > 0) || !(dt > 0)) return 0f;
        float length = Length - height / Support;
        if (length > MaxTravel) return 0f;
        float compression = Rest - length;
        float elastic = Rate * compression;
        float rate = Rate;
        float droop = MaxTravel - Rest;
        // Continuous spring over the full droop stroke: retain linear main-leaf
        // stiffness across normal rebound and taper smoothly to zero only near
        // the droop stop, keeping the steer axle planted over slope crests.
        if (droop > 0f && Sag > 0f && compression < Sag)
        {
            float span = Sag + droop;
            float u = Math.Clamp((Sag - compression) / span, 0f, 1f);
            float t = 1f - u;
            float knee = Sag / span;
            // C1 continuous at u = 0 (compression = Sag): f(0)=1, f'(0)=-span/Sag,
            // smoothly decaying to f(1)=0 without collapsing prematurely in mid-droop.
            float blend = t * (1f + u * MathF.Max(0f, 1f - knee) * 0.65f);
            float ratio = Sag / (Sag + droop * u * 0.65f);
            elastic = Rate * Sag * MathF.Min(1f, blend * ratio);
            rate = Rate * Math.Clamp(ratio * ratio * (0.45f + 0.55f * t), 0.12f, 1f);
        }
        else if (compression < 0f) return 0f;
        if (length < BumpLength)
        {
            float bumpStroke = BumpLength - length;
            float bumpSpan = MathF.Max(0.04f, BumpLength);
            float prog = 1f + bumpStroke / bumpSpan;
            rate += BumpRate * prog;
            elastic += BumpRate * bumpStroke * (1f + 0.5f * bumpStroke / bumpSpan);
        }
        // The sign of velocity after the elastic impulse selects the branch,
        // not noise in the pre-step velocity of a parked truck.
        float damper = velocity * Support + inverseMass * dt * elastic < 0 ? CompressionDamper : ReboundDamper;
        // Critical damping scales with sqrt(k). A rebound damper cannot
        // carry a nearly unloaded axle at the stiffness of the main pack.
        float impedance = damper * MathF.Sqrt(MathF.Min(1f, rate / Rate)) + dt * rate;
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
        if (!(spring.Load(ceiling, free, inverseMass, dt) > 0))
            return new WheelSupport { Height = ceiling }; // touching without normal impulse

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

    // Average the circular tread slope over the finite strip at the leading
    // edge. Charging the full column when its centre first entered the wheel
    // made work / travel unbounded on a slow start in deep snow.
    internal static float SweptStroke(float radius, float offset, float length, float travel)
    {
        if (travel == 0 || !(radius > 0)) return 0;
        float x = MathF.CopySign(1f, travel) * offset;
        float step = MathF.Abs(travel);
        float span = MathF.Max(step, length);
        float centre = x + .5f * step;
        if (!(centre > 0)) return 0;
        float a = Math.Clamp(centre - .5f * span, 0, radius);
        float b = MathF.Min(radius, centre + .5f * span);
        if (!(b > a)) return 0;
        float chord = MathF.Sqrt(MathF.Max(0, radius * radius - a * a)) +
            MathF.Sqrt(MathF.Max(0, radius * radius - b * b));
        return (b - a) * (b + a) * (step / span) / MathF.Max(chord, 1e-6f);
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
            // Shear acts on the compressed footprint. Reconstruct the
            // bearing density before the field is mutated, including the
            // leading wheel's very first pass through fresh powder.
            float stroke = SnowTyreMaterial.PermanentStroke(c.Depth, c.Stroke(result.Height));
            float packed = c.Density * c.Depth / MathF.Max(1e-6f, c.Depth - stroke);
            float clampedPacked = MathF.Min(SnowMaterial.MaxDensity, packed);
            float friction = SnowMaterial.SurfaceFriction(clampedPacked);
            // Deep off-road lugs interlock with the compressed snow matrix inside the
            // contact patch, mobilizing packed cohesion alongside Coulomb friction.
            float lugCohesion = SnowMaterial.Cohesion(clampedPacked, c.Bond) * 1.18f;
            result.Traction += MathF.Max(c.Cohesion, lugCohesion) * strip * c.Bearing + friction * load;
            float flow = MathF.Max(0, stroke - c.Depth * (1 - c.Density / SnowMaterial.MaxDensity));
            if (stroke > 0)
            {
                float sweep = SweptStroke(radius, c.Offset, c.Length, travel);
                float shortening = MathF.Min(stroke, sweep / (1 - SnowTyreMaterial.YieldStrain));
                if (shortening > flow)
                {
                    float baseHeight = result.Height + flow * (1 - SnowTyreMaterial.YieldStrain);
                    float range = (shortening - flow) * (1 - SnowTyreMaterial.YieldStrain);
                    float crush = .5f * strip * (shortening - flow) * (c.Pressure(baseHeight + .21132487f * range) +
                        c.Pressure(baseHeight + .78867513f * range));
                    // A steep bank will shear sideways before the leading
                    // face can mobilise unlimited horizontal compaction work.
                    // Mohr-Coulomb bound on this strip only, in Joules.
                    float shear = c.Cohesion * strip + load * MathF.Tan(SnowMaterial.InternalFrictionAngle(c.Density));
                    work += MathF.Min(crush, shear * MathF.Abs(travel));
                }
            }
            // Compaction below the axle is already charged in the integral.
            // The bow wave comes from displaced grains and snow above the hub.
            float face = MathF.Max(flow, c.Depth - result.Height - radius);
            if (c.Offset * travel > 0 && face > leading)
            {
                leading = face;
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
