using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class RotorcraftDynamics
{
    private static readonly RotorWashField Wash = new();
    private const float FuelDensity = .8f, ProbeAbove = LandingGearModel.ProbeAbove, ProbeBelow = LandingGearModel.ProbeBelow, HubProbeRange = 60f, OpenSky = 1000f;
    private const float RotorBrakeShare = .35f, EmptyTankHealth = .02f, DiagnosticSeconds = 2f, OverstressDamage = .5f, ClashFracture = .25f, ClashTipShare = .95f;

    internal static void Step(Item item, VostokVehicleComponent tracked, VehicleModuleState modules, VostokVehicleFuelComponent fuel,
        GroundProbe probe, ProjectedHull hull, ref HotVehicleStepState hot, float dt)
    {
        RotorcraftRuntime runtime = tracked.Rotor;
        if (runtime == null || item.body?.FarseerBody is not { } body || !(dt > 0f) || !float.IsFinite(dt)) return;
        RotorcraftSpec spec = runtime.Spec;
        bool destroyed = item.Condition <= 0f;
        bool previousMaster = runtime.Cinematic.PreviousMaster;
        if (runtime.Cinematic.Tick(dt)) {
            runtime.InputAge = float.PositiveInfinity;
            if (runtime.Report.WeightOnWheels || destroyed) tracked.Ignition.Requested = previousMaster;
            runtime.Revision++;
        }
        if (body.SleepingAllowed) body.SleepingAllowed = false;
        bool parked = Parked(runtime, tracked.Ignition.Requested && !destroyed);
        if (RotorcraftCoupling.Relocated(runtime, body)) { body.Awake = true; runtime.Accelerometer.Reset(); }
        if ((parked || destroyed) && !body.Awake)
        {
            if (destroyed)
            {
                RotorcraftFlightModel.CoastWreck(spec, ref runtime.State, Damage(item, runtime, modules), VehicleFireSupport.Air.AirDensity, dt);
                RotorcraftContacts.SweepRotors(item, tracked, modules, probe, dt);
            }
            return;
        }
        float stressBefore = runtime.State.Power.TransmissionStress;
        RotorcraftCoupling.Begin(runtime, body, tracked.Steering.Heading);
        RotorcraftCoupling.ResolveHullContacts(runtime, body, hull, dt, out bool hullTouching);
        runtime.Accelerometer.Sample(body.LinearVelocity / runtime.WorldScale, runtime.State.Attitude.Up, RotorcraftFlightModel.Gravity, dt);
        runtime.InputAge += dt;
        PayloadMoments payload = PayloadMoments.Sum(runtime.Payload, Crew(item));
        float fuelKg = fuel == null ? spec.Airframe.FuelMassKg : fuel.Fuel * FuelDensity;
        float mass = spec.Airframe.EmptyMassKg + fuelKg + payload.Mass;
        RotorcraftCoupling.ConfigureMass(runtime, body, mass, RotorcraftCoupling.ModelCenterLocal(spec, runtime.State.Attitude, body.Rotation, runtime.WorldScale), payload.Inertia, payload.FirstMoment, payload.Products);

        Vector2 center = body.WorldCenter;
        Vector2 velocity = body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero);
        Span<GearSample> gear = stackalloc GearSample[spec.Gear.Length];
        bool seating = !runtime.Seated && VehicleFleetStore.IsAuthoritative;
        SampleGear(spec, in runtime.State, runtime.Mass.Center, runtime.WorldScale, body, item, probe, center, gear, seating ? spec.HubAboveWheels : ProbeAbove);
        if (seating)
        {
            runtime.Seated = true;
            float lift = LandingGearModel.SeatingLift(spec.Gear, in runtime.State.Gear, runtime.State.Attitude, runtime.Mass.Center, center / runtime.WorldScale, gear);
            if (lift > 0f)
            {
                Vector2 rise = new(0f, lift * runtime.WorldScale);
                body.SetTransform(body.Position + rise, body.Rotation);
                center += rise;
                SampleGear(spec, in runtime.State, runtime.Mass.Center, runtime.WorldScale, body, item, probe, center, gear, ProbeAbove);
            }
        }
        Vector3 hub = runtime.WorldOffset(spec.Rotor.Hub);
        float clearance = Clearance(body, probe, center + new Vector2(hub.X, hub.Y), runtime.WorldScale);

        VehicleMeteoState meteo = VehicleFireSupport.Air;
        runtime.Turbulence.Step(meteo.Wind.X, velocity.Length() / runtime.WorldScale, clearance, dt);
        bool master = tracked.Ignition.Requested && !destroyed;
        float tank = modules.Health(VehicleModuleId.FuelTank);
        bool fuelled = (runtime.Cinematic.Active || fuel is not { HasFuel: false }) && tank > EmptyTankHealth;
        StoresSpec stores = spec.Stores;
        bool holding = runtime.Cinematic.Active && runtime.Cinematic.Holding;
        float rpmRatio = runtime.State.Power.RotorSpeed / MathF.Max(1f, spec.Rotor.NominalSpeed);
        float icing = StepRotorIcing(ref runtime.RotorIcing, meteo.TemperatureC, meteo.Precipitation, rpmRatio,
            !runtime.Report.WeightOnWheels && !destroyed && !holding,
            master && runtime.State.Power.AnyRunning && !destroyed ? MathF.Max(modules.Health(VehicleModuleId.Engine), modules.Health(VehicleModuleId.SecondEngine)) : 0f, dt);
        RotorcraftEnvironment environment = new()
        {
            PayloadFirstMoment = payload.FirstMoment,
            PayloadInertia = payload.Inertia,
            PayloadProducts = payload.Products,
            StoresDragArea = stores.DragArea,
            StoresSideArea = stores.SideArea,
            StoresDragCentre = stores.DragCentre,
            Icing = icing,
            Density = meteo.AirDensity,
            Wind = WeatherBridge.WindAt(item.WorldPosition, item.ID, meteo.Wind) + runtime.Turbulence.Gust,
            GroundClearance = clearance,
            Master = master,
            RotorBrake = !master && runtime.State.Power.RotorSpeed < spec.Rotor.NominalSpeed * RotorBrakeShare,
            First = new EngineCondition { Health = destroyed ? 0f : modules.Health(VehicleModuleId.Engine), Fuel = fuelled && !destroyed },
            Second = new EngineCondition { Health = destroyed ? 0f : modules.Health(VehicleModuleId.SecondEngine), Fuel = fuelled && !destroyed }
        };
        if (runtime.Ejected && modules.Health(VehicleModuleId.UpperRotor) > 0f && modules.Health(VehicleModuleId.LowerRotor) > 0f) runtime.Ejected = false;
        RotorcraftDamage damage = Damage(item, runtime, modules);
        float contactEnergy = RotorcraftLifecycle.SpecificEnergy(body.LinearVelocity / runtime.WorldScale, runtime.State.AngularVelocity,
            in runtime.State.Attitude, runtime.Mass.Inertia, mass);
        float restEnergy = runtime.RestMotion.Sample(body.WorldCenter, runtime.State.Attitude, runtime.Mass.Inertia, mass, runtime.WorldScale, runtime.LastStep > 0 ? runtime.LastStep : dt);
        RotorcraftBodyMass bodyMass = RotorcraftCoupling.Advance(runtime, body, in environment, damage, gear, velocity, dt, destroyed, item.Submarine?.SimPosition ?? Vector2.Zero);
        hot.OriginalMass = bodyMass.Mass;
        hot.OriginalLocalCenter = bodyMass.LocalCenter;
        hot.OriginalInertia = bodyMass.Inertia;
        VehicleBodySystem.EnsureMassProperties(ref hot, body);
        ApplyBladeUnbalance(runtime, body, mass);
        RotorcraftCoupling.Finish(runtime, body, dt);
        for (int i = 0; i < spec.Gear.Length; i++) probe.ApplyReaction(i, runtime.Report.GearForces[i] * runtime.WorldScale);
        PressGear(item, runtime, gear, dt);
        if (VehicleFleetStore.IsAuthoritative && !holding)
        {
            ApplyGearHits(item, runtime, modules);
            if (runtime.Report.GearDamage > 0f) modules.ApplyDamage(VehicleModuleId.LandingGear, runtime.Report.GearDamage);
            runtime.GearHealth = modules.Health(VehicleModuleId.LandingGear);
            ApplyStructuralLimits(item, runtime, modules);
        }
        RotorcraftContacts.SweepRotors(item, tracked, modules, probe, dt);
        Wash.Apply(item, runtime, probe, center + new Vector2(hub.X, hub.Y), meteo.AirDensity, VehicleFleetStore.IsAuthoritative);
        if (VehicleFleetStore.IsAuthoritative && !holding) modules.ApplyDamage(VehicleModuleId.Transmission, MathF.Max(0f, runtime.State.Power.TransmissionStress - stressBefore));
        Vector3 rates = runtime.State.Attitude.ToBody(runtime.State.AngularVelocity);
        tracked.Steering.Remote(runtime.State.Attitude.Heading, -rates.Y, item);
        var life = new RotorcraftLifecycleInput
        {
            Destroyed = destroyed, Critical = Critical(item, runtime, modules), Touching = hullTouching || runtime.Report.GearLoad > 0f,
            ImpactSpeed = velocity.Length() / runtime.WorldScale,
            SpecificEnergy = contactEnergy, RestObserved = true, RestEnergy = restEnergy
        };
        RotorcraftPhase before = runtime.Lifecycle.Phase;
        if (runtime.Lifecycle.Step(in life, dt) != before) runtime.Revision++;
        bool dormant = runtime.Lifecycle.Asleep || !destroyed && parked && runtime.ParkedQuiet.Step(life.SpecificEnergy, dt);
        if (!parked || destroyed) runtime.ParkedQuiet = default;
        if (dormant)
        {
            runtime.State.AngularVelocity = Vector3.Zero;
            body.LinearVelocity = Vector2.Zero; body.AngularVelocity = 0f; body.Awake = false;
        }
        else if (!body.Awake) body.Awake = true;

        RotorcraftPowertrain power = runtime.State.Power;
        tracked.Ignition.Remote(!master ? VehicleIgnitionState.Off : power.Starting || !power.AnyRunning ? VehicleIgnitionState.Starting : VehicleIgnitionState.Running);
        float leak = modules.ResolvePerformance().FuelLeak ? (1f - tank) * VehicleFuelModel.MaximumLeakUnitsPerSecond : 0f;
        if (!holding) fuel?.Burn(power.FuelFlowKgPerSecond / FuelDensity, leak, dt);
        FillTelemetry(ref hot.Telemetry, spec, in runtime.State, in runtime.Report, velocity / runtime.WorldScale, fuel);
        if (!RotorcraftDiagnostics.Streaming) return;
        runtime.DiagnosticClock += dt;
        if (runtime.DiagnosticClock >= DiagnosticSeconds)
        {
            runtime.DiagnosticClock = 0f;
            if (master || runtime.HasPilot || body.LinearVelocity.LengthSquared() > .25f || MathF.Abs(body.AngularVelocity) > .05f)
                Vostok.Core.ModLog.Message((VehicleFleetStore.IsAuthoritative ? "BOV_ROTOR server " : "BOV_ROTOR client ") + VehicleGmCommands.DescribeRotorcraft(item), Color.Orange);
        }
    }

    private static float StepRotorIcing(ref float icing, float tempC, float precipitation, float rpmRatio, bool airborne, float antiIcePower, float dt)
    {
        float accrete = 0f;
        if (tempC < 0f && tempC > -26f && precipitation > .08f)
        {
            float warm = Math.Clamp(-tempC * .25f, 0f, 1f);
            float cold = Math.Clamp((tempC + 26f) * .1f, 0f, 1f);
            float slw = warm * warm * (3f - 2f * warm) * cold * cold * (3f - 2f * cold);
            // Airborne flight catches supercooled droplets at full rate; parked/ground idling accretes rime at 45% rate
            float regime = airborne ? 1f : .45f;
            accrete = slw * Math.Clamp(precipitation, 0f, 1.5f) * .012f * regime;
        }
        float shed = .004f * rpmRatio * rpmRatio + .025f * Math.Clamp(antiIcePower, 0f, 1f);
        if (tempC > .5f) shed += .03f * Math.Clamp(tempC * .2f, 0f, 1f);
        icing = Math.Clamp(icing + (accrete - shed) * dt, 0f, 1f);
        return icing;
    }

    private const float CriticalCondition = .25f;

    internal static bool Critical(Item item, RotorcraftRuntime runtime, VehicleModuleState modules) =>
        item.MaxCondition > 0f && item.Condition < item.MaxCondition * CriticalCondition || runtime.LostSections != 0 ||
        modules.Condition(VehicleModuleId.Transmission) >= VehicleModuleCondition.Disabled ||
        modules.Condition(VehicleModuleId.UpperRotor) >= VehicleModuleCondition.Disabled ||
        modules.Condition(VehicleModuleId.LowerRotor) >= VehicleModuleCondition.Disabled ||
        modules.Condition(VehicleModuleId.Engine) >= VehicleModuleCondition.Disabled && modules.Condition(VehicleModuleId.SecondEngine) >= VehicleModuleCondition.Disabled;

    private static bool Parked(RotorcraftRuntime runtime, bool master) =>
        !master && !runtime.HasPilot && runtime.Report.WeightOnWheels && runtime.State.Power.RotorSpeed < ParkedRotorShare * runtime.Spec.Rotor.NominalSpeed &&
        !runtime.State.Power.AnyRunning;

    private const float ParkedRotorShare = .01f;

    internal static void UpdateRemoteWash(Item item, RotorcraftRuntime runtime, GroundProbe probe)
    {
        if (item.body?.FarseerBody is not { } body) return;
        Vector3 hub = runtime.WorldOffset(runtime.Spec.Rotor.Hub);
        Wash.Apply(item, runtime, probe, body.WorldCenter + new Vector2(hub.X, hub.Y), VehicleFireSupport.Air.AirDensity, false);
    }

    private static void SampleGear(RotorcraftSpec spec, in RotorcraftState state, Vector3 massCenter, float worldScale, Body body, Item item, GroundProbe probe, Vector2 center, Span<GearSample> gear, float above)
    {
        for (int i = 0; i < gear.Length; i++)
        {
            gear[i] = default;
            probe.ReleaseSupport(i);
            ref readonly GearLeg leg = ref spec.Gear[i];
            ref readonly GearLegState legState = ref state.Gear.Legs[i];
            if (!LandingGearModel.ProbeSegment(leg, legState, state.Attitude, massCenter, center / worldScale, above, ProbeBelow, out Vector2 top, out Vector2 bottom, out Vector2 axis)) continue;
            Vector2 frame = item.Submarine?.SimPosition ?? Vector2.Zero;
            DeformableSurface material = WeatherBridge.SurfaceAt(ConvertUnits.ToDisplayUnits(bottom * worldScale + frame), spec.HubAboveWheels * worldScale);
            bottom -= axis * (material.Depth / worldScale);
            if (!probe.Cast(GameMain.World, body, top * worldScale, bottom * worldScale, axis,
                out _, out Fixture fixture, out Vector2 point, out Vector2 normal)) continue;
            VehicleSurfaceDefinition surface = VehicleProjectileCatalog.ResolveSurface(fixture, probe.SurfacePoint, item.InWater);
            probe.RecordSupport(i);
            gear[i] = new GearSample
            {
                Hit = true, Point = point / worldScale, Normal = normal, SurfaceVelocity = (probe.SurfaceVelocity + (item.Submarine?.Velocity ?? Vector2.Zero)) / worldScale,
                Grip = surface.Grip, Rolling = surface.RollingResistance, Surface = (byte)surface.Kind
            };
            Vector2 world = ConvertUnits.ToDisplayUnits(point + (item.Submarine?.SimPosition ?? Vector2.Zero));
            material = WeatherBridge.SurfaceAt(world, ProbeBelow * worldScale + leg.WheelRadius * worldScale);
            if (material.Present)
            {
                GearSurfaceContact.Sample(ref gear[i], in material, world.Y / 100, worldScale);
                gear[i].Surface = (byte)VehicleSurfaceKind.Snow;
            }
        }
    }

    private static void PressGear(Item item, RotorcraftRuntime runtime, ReadOnlySpan<GearSample> samples, float dt)
    {
        float scale = runtime.WorldScale;
        Vector2 frame = item.Submarine?.SimPosition ?? Vector2.Zero;
        Vector2 vel = item.body?.LinearVelocity ?? Vector2.Zero;
        bool movingOrSettling = MathF.Abs(vel.X) > .025f || MathF.Abs(vel.Y) > .04f || runtime.State.Power.RotorSpeed > 1f;
        for (int i = 0; i < samples.Length; i++)
        {
            ref readonly GearSample sample = ref samples[i];
            ref readonly GearLegState state = ref runtime.State.Gear.Legs[i];
            if (!sample.Material.Present || !(state.Load > 0) || !(state.SnowSinkage > 0)) continue;
            if (!movingOrSettling && state.SnowSinkage < .012f) continue;
            ref readonly GearTyre tyre = ref runtime.Spec.Gear[i].Tyre;
            float sink = state.SnowSinkage * scale;
            float half = DeformableSurface.HalfPatch(tyre.Radius * scale, sink);
            Vector2 ground = ConvertUnits.ToDisplayUnits(sample.Point * scale + frame);
            float travel = vel.X * dt;
            float plowWork = MathF.Abs(travel) * sample.Material.RollingForce(tyre.Width * scale, sink);
            var wheelPatch = new Vostok.Weather.Snow.WheelSnowLoad(half, tyre.Width * scale, state.Load * scale, dt, sink,
                0f, 0f, travel, plowWork, new Vostok.Core.Vec2(sample.Normal.X, sample.Normal.Y));
            WeatherBridge.LoadWheel(ground, in wheelPatch, runtime.InputOwner);
        }
    }

    private static void ApplyStructuralLimits(Item item, RotorcraftRuntime runtime, VehicleModuleState modules)
    {
        ref readonly RotorcraftReport report = ref runtime.Report;
        if (report.Overstress > 0f && item.MaxCondition > 0f)
            item.Condition = MathF.Max(0f, item.Condition - item.MaxCondition * report.Overstress * OverstressDamage);
        RotorSpec rotor = runtime.Spec.Rotor;
        if (rotor.Arrangement != RotorArrangement.Coaxial) return;
        float penetration = -report.Coaxial.Clearance;
        if (!(penetration > 0f) || runtime.State.Power.RotorSpeed < rotor.NominalSpeed * RotorcraftImpactMath.ClashRotorShare) return;
        float severity = MathF.Min(1f, penetration / rotor.Chord);
        uint seed = runtime.GearHits++ * 2654435761u;
        for (int index = 0; index < 2; index++)
        {
            byte mask = runtime.Blades(index);
            if (mask == 0) continue;
            int blade = (int)(seed >> (8 * index) & 0xff) % rotor.Blades;
            for (int k = 0; k < rotor.Blades && (mask >> blade & 1) == 0; k++) blade = (blade + 1) % rotor.Blades;
            if (severity >= ClashFracture) runtime.SetBlades(index, (byte)(mask & ~(1 << blade)));
            modules.ApplyDamage(index == 0 ? VehicleModuleId.UpperRotor : VehicleModuleId.LowerRotor, severity / rotor.Blades);
        }
        runtime.BladeClashes++;
        float side = (runtime.BladeClashes & 1) == 0 ? 1f : -1f;
        Vector3 hub = runtime.WorldOffset(rotor.Hub + new Vector3(side * rotor.Radius * ClashTipShare, 0f, 0f));
        Vector2 world = ConvertUnits.ToDisplayUnits(item.body.FarseerBody.WorldCenter + new Vector2(hub.X, hub.Y) + (item.Submarine?.SimPosition ?? Vector2.Zero));
        VehicleImpactChannel.Emit(item.ID, world, VehicleCosmeticEventKind.Ram, 0, (byte)Math.Clamp((int)(severity * 255f), 1, 255));
    }

    private static void ApplyGearHits(Item item, RotorcraftRuntime runtime, VehicleModuleState modules)
    {
        GearLeg[] legs = runtime.Spec.Gear;
        float health = modules.Health(VehicleModuleId.LandingGear), loss = runtime.GearHealth - health;
        if (health >= 1f && LandingGearModel.AllFaults(legs, in runtime.State.Gear) != GearFault.None)
        {
            LandingGearModel.Repair(legs, ref runtime.State.Gear);
            runtime.Revision++;
        }
        if (!(loss > 0f)) { modules.GearHitKnown = false; return; }
        uint sequence = runtime.GearHits++;
        float units = VehicleGeometry.For(item).NominalScale / 100f;
        float side = (sequence & 1) == 0 ? 1f : -1f;
        Vector3 point = modules.GearHitKnown
            ? new Vector3(modules.GearHitLocal.X * units, -modules.GearHitLocal.Y * units, 0f) - runtime.Spec.Airframe.CenterOfMass
            : legs[(int)(sequence % (uint)legs.Length)].Mount;
        if (modules.GearHitKnown) point.Z = side * MathF.Abs(legs[legs.Length - 1].Mount.Z);
        modules.GearHitKnown = false;
        if (LandingGearModel.Hit(legs, ref runtime.State.Gear, point, loss)) runtime.Revision++;
    }

    private static float Clearance(Body body, GroundProbe probe, Vector2 hub, float worldScale)
    {
        if (!probe.Cast(GameMain.World, body, hub, hub - new Vector2(0f, HubProbeRange * worldScale), Vector2.UnitY, out _, out _, out Vector2 point, out _))
            return OpenSky;
        return (hub.Y - point.Y) / worldScale;
    }

    private static void ApplyBladeUnbalance(RotorcraftRuntime runtime, Body body, float mass)
    {
        float speed = runtime.State.Power.RotorSpeed;
        float total = 0f;
        for (int index = 0; index < 2; index++)
        {
            RotorSpec rotor = runtime.Spec.RotorAt(index);
            RotorDiscFrame disc = runtime.Spec.DiscAt(index, in runtime.State);
            float ratio = runtime.Spec.RotationRatio(index);
            Vector3 force = RotorBlades.CentrifugalForce(rotor, in disc, runtime.Blades(index), runtime.PhaseAt(index) + rotor.BladePhase(index), speed * MathF.Abs(ratio));
            if (force.LengthSquared() < 1f) continue;
            Vector3 world = runtime.State.Attitude.ToWorld(force);
            Vector3 hub = runtime.WorldOffset(runtime.Spec.HubAt(index));
            body.ApplyForce(new Vector2(world.X, world.Y) * runtime.WorldScale, body.WorldCenter + new Vector2(hub.X, hub.Y));
            total += force.Length();
        }
        runtime.Report.Vibration.Y += total / MathF.Max(1f, mass * RotorcraftFlightModel.Gravity);
    }

    private static RotorcraftDamage Damage(Item item, RotorcraftRuntime runtime, VehicleModuleState modules) => new()
    {
        UpperBlades = RotorBlades.Share(runtime.UpperBlades, runtime.Spec.Rotor.Blades),
        LowerBlades = RotorBlades.Share(runtime.LowerBlades, runtime.Spec.RotorAt(1).Blades),
        UpperRotor = modules.Health(VehicleModuleId.UpperRotor),
        LowerRotor = modules.Health(VehicleModuleId.LowerRotor),
        Hydraulics = modules.Health(VehicleModuleId.Hydraulics),
        Gearbox = modules.Health(VehicleModuleId.Transmission),
        Tail = modules.Health(VehicleModuleId.HullRear),
        Gear = modules.Health(VehicleModuleId.LandingGear),
        Airframe = item.MaxCondition > 0f ? Math.Clamp(item.Condition / item.MaxCondition, 0f, 1f) : 1f
    };

    private static PayloadMoments Crew(Item item)
    {
        PayloadMoments payload = default;
        VehicleGeometry geometry = VehicleGeometry.For(item);
        float units = geometry.NominalScale / 100f;
        Vector3 reference = geometry.Rotorcraft.Airframe.CenterOfMass;
        for (int seat = 0; seat < geometry.SeatCount; seat++)
            if (VostokVehicleRiderComponent.Occupant(item, seat) is { Removed: false } occupant)
                payload = PayloadMoments.Sum(payload, PayloadMoments.Seated(occupant.Mass, geometry.Seats[seat].Seating, units, reference));
        return payload;
    }

    private static void FillTelemetry(ref VehicleTelemetry telemetry, RotorcraftSpec spec, in RotorcraftState state, in RotorcraftReport report,
        Vector2 velocity, VostokVehicleFuelComponent fuel)
    {
        float gasGenerator = MathF.Max(state.Power.Engine0.GasGenerator, state.Power.Engine1.GasGenerator);
        telemetry.EngineRpm = gasGenerator * 100f;
        telemetry.EngineLoad = Math.Clamp(report.RotorTorqueRatio, 0f, 1.2f);
        telemetry.AverageGroundSpeed = velocity.X;
        telemetry.BeltSpeed = velocity.Length();
        telemetry.Gear = 0;
        telemetry.Clutch = state.Power.RotorSpeed / spec.Rotor.NominalSpeed;
        telemetry.TotalLoad = report.GearLoad;
        telemetry.ContactCount = (byte)(report.WeightOnWheels ? spec.Gear.Length : 0);
        telemetry.Brake = state.Servo.WheelBrake;
        telemetry.FuelPercent = fuel == null ? byte.MaxValue : (byte)Math.Clamp((int)MathF.Round(fuel.Fraction * byte.MaxValue), 0, byte.MaxValue);
    }
}
