using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Combat;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCombatWorld
{
    internal static readonly SignatureField Targets = new();
    internal static readonly DecoyField Decoys = new();
    private static SmokeCloud[] clouds = new SmokeCloud[64];
    private static int cloudCount;
    internal static uint ObservationFrame { get; private set; }
    private static float protectionPadding;
    private struct Observation
    {
        internal Item Vehicle;
        internal VostokVehicleComponent Tracked;
    }
    private static Observation[] observations=new Observation[64];
    private static int observationCount;
    internal static ReadOnlySpan<int> ProtectionCandidates(Vector2 position, float realRadius) =>
        Targets.Query(position, realRadius * VehicleWorldScale.Range + protectionPadding);

    internal static ReadOnlySpan<SmokeCloud> Smoke => clouds.AsSpan(0, cloudCount);

    internal const float RotorcraftCrossSection = 8f, GroundCrossSection = 25f, RunningContrast = .9f, ColdContrast = .45f;
    internal static Combat.Weather Weather => Combat.Weather.Clear;

    internal static void Rebuild(float dt, VehicleProjectileFlight flights)
    {
        Targets.Clear(); protectionPadding = 0; ObservationFrame++;
        RebuildSmoke();
        int slots = Plugin.VehicleSlotCount;
        if(slots>observations.Length) Array.Resize(ref observations,Math.Max(slots,observations.Length*2));
        int previousCount=observationCount;
        observationCount=0;
        for (int i = 0; i < slots; i++)
        {
            if (Plugin.VehicleAt(i) is not { Removed: false, body: { Enabled: true } body } vehicle) continue;
            VostokVehicleComponent tracked = vehicle.GetComponent<VostokVehicleComponent>();
            if(tracked!=null)
            {
                tracked.Sensors.BeamHolders=tracked.Sensors.DesignatorHolders=0;
                observations[observationCount++]=new Observation{Vehicle=vehicle,Tracked=tracked};
            }
            bool rotorcraft = tracked?.Rotor != null;
            if (tracked != null && tracked.Spec.Geometry.Tactical.ActiveProtection != VehicleActiveProtectionKind.None)
                protectionPadding = MathF.Max(protectionPadding, tracked.Spec.Geometry.HullHeight * .5f * vehicle.Scale / 100f);
            bool running = vehicle.Condition > 0f && (rotorcraft ? tracked.Rotor.State.Power.AnyRunning : tracked?.Ignition.State == VehicleIgnitionState.Running &&
                tracked.Modules.Condition(VehicleModuleId.Engine) < VehicleModuleCondition.Disabled);
            var signature = new TargetSignature
            {
                Handle = vehicle.ID, Generation = Plugin.VehicleGeneration(vehicle.ID), Entity = vehicle.ID, Kind = rotorcraft ? SignatureKind.Rotorcraft : SignatureKind.GroundVehicle,
                Side = (byte)(tracked?.VehicleTeam ?? CharacterTeamType.None),
                Position = ConvertUnits.ToSimUnits(vehicle.WorldPosition), Velocity = body.LinearVelocity + (vehicle.Submarine?.Velocity ?? Vector2.Zero),
                SizeMetres = (tracked?.Spec.Geometry.LengthMetres ?? 6f), Contrast = tracked is { Burning: true }
                    ? MathF.Max(ColdContrast, VehicleThermalSensor.Radiance(tracked.EngineTemperatureC, ambientC: tracked.ThermalSpec.Ambient))
                    : running ? RunningContrast : ColdContrast,
                CrossSection = rotorcraft ? RotorcraftCrossSection : GroundCrossSection
            };
            Targets.Add(in signature);
        }
        if(previousCount>observationCount) Array.Clear(observations,observationCount,previousCount-observationCount);
        flights?.Publish(Targets);
        for(int i=0;i<observationCount;i++)
        {
            ref readonly Observation observation=ref observations[i];
            Designate(observation.Vehicle, observation.Tracked);
            observation.Tracked.Sensors.DesignatorHolders = observation.Tracked.LaserDesignator?.Emitting == true ? 1 : 0;
            VehicleSensorSystem.Publish(observation.Vehicle,observation.Tracked,Targets);
        }
        Decoys.Step(dt, Input.VehicleDecoyChannel.Wind);
    }

    private static void RebuildSmoke()
    {
        cloudCount = 0;
        double now = Timing.TotalTime;
        ReadOnlySpan<SmokeVolume> volumes = VehicleSmokeSystem.Volumes;
        if (volumes.Length > clouds.Length) Array.Resize(ref clouds, Math.Max(volumes.Length, clouds.Length * 2));
        for (int i = 0; i < volumes.Length; i++)
        {
            ref readonly SmokeVolume cloud = ref volumes[i];
            double age = now - cloud.Created;
            if (!cloud.Active || age < 0 || age > cloud.Duration) continue;
            float radius = cloud.Radius * Math.Clamp((float)age / 2f, 0f, 1f);
            clouds[cloudCount++] = new SmokeCloud(ConvertUnits.ToSimUnits(VehicleSmokeSystem.Center(in cloud, now)), ConvertUnits.ToSimUnits(radius));
        }
    }

    internal static uint Acquire(in VehicleSightLine sight, float coneRadians, float range, ushort exclude)
    {
        if (!sight.Valid) return 0;
        return TargetAcquisition.Select(Targets, sight.Origin, sight.Direction, coneRadians, range, exclude);
    }

    internal static float Range(in VehicleSightLine sight, float coneRadians, float range, ushort exclude)
    {
        uint target = Acquire(in sight, coneRadians, range, exclude);
        int index = target != 0 ? Targets.Find(target) : -1;
        return index >= 0 ? Vector2.Distance(Targets[index].Position, sight.Origin) : float.NaN;
    }

    private static uint Designate(Item launcher, VostokVehicleComponent tracked)
    {
        if (GameMain.NetworkMember is { IsServer: false } || launcher is not {Removed:false} || tracked==null ||
            tracked.Sensors.Spec.Sight is not { DesignatorRange: > 0 }) return 0;
        return (tracked.LaserDesignator??=new VehicleLaserDesignator(launcher)).Publish(tracked,Targets);
    }

    internal static void Reset()
    {
        Targets.Clear();
        Decoys.Clear();
        cloudCount = 0; protectionPadding = 0;
        Array.Clear(observations,0,observationCount);observationCount=0;
    }
}
