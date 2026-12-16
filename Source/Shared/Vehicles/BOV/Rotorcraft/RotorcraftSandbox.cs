using System;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Rotorcraft;

internal sealed class RotorcraftSandbox
{
    internal const float Step = 1f / 60f, DefaultGrip = .8f, AirDensity = 1.225f, DisplayToMetres = .005f, HubProbeRange = 60f, OpenSky = 1000f, RotorBrakeShare = .35f;
    internal readonly World World = new(new Vector2(0f, -9.82f));
    internal readonly Body Body;
    internal readonly RotorcraftRuntime Runtime;
    internal readonly ProjectedHull Hull;
    internal readonly GearSample[] Gear;
    internal readonly Vector2 Origin;
    private readonly Func<Fixture, Vector2, Vector2, float, float> rayCallback;
    private readonly float initialHeading;
    private Fixture rayFixture;
    private Vector2 rayPoint, rayNormal, rayUp;
    private float rayFraction;
    private uint sequence;
    internal Vector2 Wind;
    internal Func<Vector2, float, DeformableSurface> Surface;
    internal RotorcraftDamage Damage = RotorcraftDamage.Intact;
    internal bool Master, Gusts;
    internal bool Destroyed { get; set; }
    internal float PayloadMass, Time, GearDamage, ResolvedMechanicalEnergy;
    internal PayloadMoments Personnel { get; set; }

    internal RotorcraftSandbox(RotorcraftSpec spec, Vector2[][] outlines, Vector2[] depths, float worldScale, Vector2 origin, Vector2 start, float heading, uint seed)
    {
        Origin = origin;
        initialHeading = heading;
        Runtime = new RotorcraftRuntime(spec, seed) { WorldScale = worldScale };
        Gear = new GearSample[spec.Gear.Length];
        Body = new Body { BodyType = BodyType.Dynamic, Position = start - origin, SleepingAllowed = false };
        World.Add(Body, false);
        Hull = new ProjectedHull(outlines, depths, Category.Cat1, Category.All, -1, null) { RollingResistance = spec.Airframe.SkinRollingResistance };
        Matrix orientation = Matrix.CreateRotationY(heading);
        Hull.Update(Body, in orientation, DisplayToMetres * worldScale);
        Body.OnCollision += (_, _, contact) =>
        {
            contact.Friction = RotorcraftHullContact.SlidingFriction(spec.Airframe, GripOf(contact.FixtureA.Body == Body ? contact.FixtureB : contact.FixtureA));
            return true;
        };
        rayCallback = OnRay;
    }

    internal void AddGround(ReadOnlySpan<Vector2> worldPolygon, float grip = DefaultGrip)
    {
        if (worldPolygon.Length < 3 || worldPolygon.Length > Settings.MaxPolygonVertices) throw new ArgumentOutOfRangeException(nameof(worldPolygon));
        var vertices = new Vertices(worldPolygon.Length);
        for (int i = 0; i < worldPolygon.Length; i++)
        {
            Vector2 local = worldPolygon[i] - Origin;
            if (!float.IsFinite(local.X) || !float.IsFinite(local.Y)) throw new ArgumentException("Nonfinite ground vertex", nameof(worldPolygon));
            vertices.Add(local);
        }
        if (vertices.GetArea() < 1e-6f) return;
        if (!vertices.IsCounterClockWise()) vertices.Reverse();
        Body ground = new() { BodyType = BodyType.Static };
        World.Add(ground, false);
        Fixture fixture = ground.CreatePolygon(vertices, 0f, Category.Cat1, Category.All);
        fixture.UserData = grip;
    }

    internal void Pilot(in PilotInput input) => Runtime.Accept(1, ++sequence, in input);

    internal float Height(float worldY) => (Body.WorldCenter.Y + Origin.Y) / Runtime.WorldScale - worldY;

    internal void Advance(float dt = Step)
    {
        RotorcraftRuntime runtime = Runtime;
        RotorcraftSpec spec = runtime.Spec;
        Hull.Wrecked = Destroyed;
        bool previousMaster = runtime.Cinematic.PreviousMaster;
        if (runtime.Cinematic.Tick(dt))
        {
            runtime.InputAge = float.PositiveInfinity;
            if (runtime.Report.WeightOnWheels || Destroyed) Master = previousMaster;
        }
        if (RotorcraftCoupling.Relocated(runtime, Body)) runtime.Accelerometer.Reset();
        if (Destroyed && runtime.Lifecycle.Asleep && !Body.Awake)
        {
            RotorcraftFlightModel.CoastWreck(spec, ref runtime.State, Damage, AirDensity, dt);
            World.Step(dt); Time += dt; return;
        }
        Vector2 entry = Body.LinearVelocity;
        RotorcraftCoupling.Begin(runtime, Body, initialHeading);
        RotorcraftCoupling.ResolveHullContacts(runtime, Body, Hull, dt, out bool hullTouching);
        runtime.Accelerometer.Sample(Body.LinearVelocity / runtime.WorldScale, runtime.State.Attitude.Up, RotorcraftFlightModel.Gravity, dt);
        runtime.InputAge += dt;
        PayloadMoments payload = PayloadMoments.Sum(runtime.Payload, Personnel);
        float mass = spec.Airframe.EmptyMassKg + spec.Airframe.FuelMassKg + payload.Mass + PayloadMass;
        RotorcraftCoupling.ConfigureMass(runtime, Body, mass, RotorcraftCoupling.ModelCenterLocal(spec, runtime.State.Attitude, Body.Rotation, runtime.WorldScale),
            payload.Inertia, payload.FirstMoment, payload.Products);
        float contactEnergy = RotorcraftLifecycle.SpecificEnergy(Body.LinearVelocity / runtime.WorldScale, runtime.State.AngularVelocity,
            in runtime.State.Attitude, runtime.Mass.Inertia, mass);
        ResolvedMechanicalEnergy = contactEnergy + RotorcraftFlightModel.Gravity * Body.WorldCenter.Y / runtime.WorldScale;
        float restEnergy = runtime.RestMotion.Sample(Body.WorldCenter, runtime.State.Attitude, runtime.Mass.Inertia, mass, runtime.WorldScale, runtime.LastStep > 0 ? runtime.LastStep : dt);
        Vector2 center = Body.WorldCenter;
        SampleGear(center, runtime.Seated ? LandingGearModel.ProbeAbove : spec.HubAboveWheels);
        if (!runtime.Seated)
        {
            runtime.Seated = true;
            float lift = LandingGearModel.SeatingLift(spec.Gear, in runtime.State.Gear, runtime.State.Attitude, runtime.Mass.Center, center / runtime.WorldScale, Gear);
            if (lift > 0f)
            {
                Vector2 rise = new(0f, lift * runtime.WorldScale);
                Body.SetTransform(Body.Position + rise, Body.Rotation);
                center += rise;
                SampleGear(center, LandingGearModel.ProbeAbove);
            }
        }
        Vector3 hub = runtime.WorldOffset(spec.Rotor.Hub);
        float clearance = Clearance(center + new Vector2(hub.X, hub.Y));
        if (Gusts) runtime.Turbulence.Step(Wind.X, Body.LinearVelocity.Length() / runtime.WorldScale, clearance, dt);
        bool master = Master && !Destroyed;
        RotorcraftEnvironment environment = new()
        {
            Density = AirDensity, Wind = Wind + (Gusts ? runtime.Turbulence.Gust : Vector2.Zero), GroundClearance = clearance, Master = master,
            RotorBrake = !master && runtime.State.Power.RotorSpeed < spec.Rotor.NominalSpeed * RotorBrakeShare,
            First = new EngineCondition { Health = Destroyed ? 0f : 1f, Fuel = !Destroyed }, Second = new EngineCondition { Health = Destroyed ? 0f : 1f, Fuel = !Destroyed },
            PayloadFirstMoment = payload.FirstMoment, PayloadInertia = payload.Inertia, PayloadProducts = payload.Products,
            StoresDragArea = spec.Stores.DragArea, StoresSideArea = spec.Stores.SideArea, StoresDragCentre = spec.Stores.DragCentre
        };
        RotorcraftBodyMass bodyMass = RotorcraftCoupling.Advance(runtime, Body, in environment, Damage, Gear, Body.LinearVelocity, dt, Destroyed, Origin);
        Body.Mass = bodyMass.Mass;
        Body.LocalCenter = bodyMass.LocalCenter;
        Body.Inertia = bodyMass.Inertia;
        RotorcraftCoupling.Finish(runtime, Body, dt);
        runtime.AdvanceRotorPhase(dt);
        var life = new RotorcraftLifecycleInput
        {
            Destroyed = Destroyed, Touching = hullTouching || runtime.Report.GearLoad > 0f, ImpactSpeed = entry.Length() / runtime.WorldScale,
            SpecificEnergy = contactEnergy, RestObserved = true, RestEnergy = restEnergy
        };
        runtime.Lifecycle.Step(in life, dt);
        if (runtime.Lifecycle.Asleep)
        {
            runtime.State.AngularVelocity = Vector3.Zero;
            Body.LinearVelocity = Vector2.Zero; Body.AngularVelocity = 0f; Body.Awake = false;
        }
        Matrix orientation = MeshArticulation.Picture(runtime.State.Attitude.Forward, runtime.State.Attitude.Up, runtime.State.Attitude.Left, runtime.ExpectedTilt);
        Hull.Update(Body, in orientation, DisplayToMetres * runtime.WorldScale);
        GearDamage += runtime.Report.GearDamage;
        World.Step(dt);
        Time += dt;
    }

    internal bool Cast(Vector2 worldFrom, Vector2 worldTo, Vector2 expectedUp, out Vector2 worldPoint, out Vector2 normal, out float grip)
    {
        rayFixture = null; rayFraction = 1f; rayUp = expectedUp; rayPoint = rayNormal = default;
        Vector2 from = worldFrom - Origin, to = worldTo - Origin;
        if ((to - from).LengthSquared() > 1e-10f) World.RayCast(rayCallback, from, to);
        worldPoint = rayPoint + Origin; normal = rayNormal; grip = GripOf(rayFixture);
        return rayFixture != null;
    }

    private float OnRay(Fixture fixture, Vector2 point, Vector2 normal, float fraction)
    {
        if (fixture.Body == Body || fixture.IsSensor || !SupportSurface.Accepts(normal, rayUp)) return -1f;
        if (fraction < rayFraction) { rayFixture = fixture; rayPoint = point; rayNormal = normal; rayFraction = fraction; }
        return fraction;
    }

    private static float GripOf(Fixture fixture) => fixture?.UserData is float grip ? grip : DefaultGrip;

    private void SampleGear(Vector2 center, float above)
    {
        RotorcraftSpec spec = Runtime.Spec;
        float scale = Runtime.WorldScale;
        Vector2 frame = Origin;
        for (int i = 0; i < Gear.Length; i++)
        {
            Gear[i] = default;
            if (!LandingGearModel.ProbeSegment(spec.Gear[i], Runtime.State.Gear.Legs[i], Runtime.State.Attitude, Runtime.Mass.Center, center / scale, above, LandingGearModel.ProbeBelow,
                out Vector2 top, out Vector2 bottom, out Vector2 axis)) continue;
            DeformableSurface material = Surface?.Invoke(bottom * scale + frame, spec.HubAboveWheels * scale) ?? default;
            bottom -= axis * (material.Depth / scale);
            if (!Cast(top * scale + frame, bottom * scale + frame, axis, out Vector2 point, out Vector2 normal, out float grip)) continue;
            Gear[i] = new GearSample { Hit = true, Point = (point - frame) / scale, Normal = normal, Grip = grip };
            if (Surface != null)
            {
                material = Surface(point, LandingGearModel.ProbeBelow * scale + spec.Gear[i].WheelRadius * scale);
                GearSurfaceContact.Sample(ref Gear[i], in material, point.Y, scale);
            }
        }
    }

    private float Clearance(Vector2 hub)
    {
        Vector2 world = hub + Origin;
        if (!Cast(world, world - new Vector2(0f, HubProbeRange * Runtime.WorldScale), Vector2.UnitY, out Vector2 point, out _, out _)) return OpenSky;
        return (world.Y - point.Y) / Runtime.WorldScale;
    }
}

internal static class SupportSurface
{
    internal static bool Accepts(Vector2 normal, Vector2 expectedUp) =>
        expectedUp == Vector2.Zero || !(normal.Y < -.05f && Vector2.Dot(normal, expectedUp) < .05f);
}
