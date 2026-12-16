using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal enum ActiveProtectionOutcome : byte { None, Destroyed, Damaged }

internal static class VehicleActiveProtection
{
    private const float ChargeTnt = .25f, ChargeCasing = 1.6f;
    internal const byte DestroyedIntensity = 255, DamagedIntensity = 128;

    internal static bool Engageable(in VehicleProjectileSpec spec, bool motor) =>
        spec.Type != VehicleAmmunitionType.Apfsds && (spec.Type == VehicleAmmunitionType.Heat || motor);

    internal static ActiveProtectionOutcome TryIntercept(Item round, Vector2 position, Vector2 velocity, Item launcher, float roundAge)
    {
        if (GameMain.NetworkMember?.IsClient == true || round == null) return ActiveProtectionOutcome.None;
        ref readonly ActiveProtectionSpec spec = ref ActiveProtectionSpec.Arena;
        float range = VehicleWorldScale.Range;
        Vector2 realVelocity = velocity / VehicleWorldScale.Speed;
        Vector2 roundWorld = ConvertUnits.ToDisplayUnits(position);
        double now = roundAge;
        foreach (int candidate in VehicleCombatWorld.ProtectionCandidates(position, spec.DetectionMetres))
        {
            ref readonly Combat.TargetSignature signature = ref VehicleCombatWorld.Targets[candidate];
            if (signature.Kind is not (Combat.SignatureKind.GroundVehicle or Combat.SignatureKind.Rotorcraft)) continue;
            Item vehicle = Entity.FindEntityByID(signature.Entity) as Item;
            if (vehicle is not { Removed: false, Condition: > 0f, body: not null } || vehicle == launcher ||
                vehicle.GetComponent<VostokVehicleComponent>() is not { } tracked) continue;
            VehicleTacticalState s = tracked.Tactical;
            VehicleGeometry geometry = tracked.Spec.Geometry;
            if (geometry.Tactical.ActiveProtection == VehicleActiveProtectionKind.None || s.ProtectionCharges <= 0 ||
                !tracked.IgnitionOn && tracked.Modules.Health(VehicleModuleId.Electrical) <= .2f) continue;
            Matrix hull = Matrix.CreateRotationZ(vehicle.body.Rotation);
            Vector2 centre = vehicle.WorldPosition + Vector2.Transform(new Vector2(0f, geometry.HullHeight * .5f * vehicle.Scale), hull);
            Vector2 offset = (roundWorld - centre) / 100f / range;
            if (offset.LengthSquared() > spec.DetectionMetres * spec.DetectionMetres)
            { Forget(s, round); continue; }
            float radius = (geometry.RearExtent - geometry.FrontExtent) * .5f * vehicle.Scale / 100f / range;
            Vector2 rear = Vector2.Transform(new Vector2(MathF.Cos(tracked.Steering.Heading) < 0 ? -1f : 1f, 0f), hull);
            int track = s.ProtectionTracks.Index(round);
            float observed = track < 0 ? 0 : s.ProtectionTracks.At(track).Observe(now, VehicleCombatWorld.ObservationFrame);
            if (track >= 0 && s.ProtectionTracks.At(track).Engaged) continue;
            ActiveProtectionVerdict verdict = VehicleActiveProtectionMath.Assess(in spec, offset, realVelocity, radius, rear,
                observed, out ActiveProtectionSector sector);
            if (verdict == ActiveProtectionVerdict.Ignore) { Forget(s, round); continue; }
            if (track < 0) { s.ProtectionTracks.GetOrAdd(round).Observe(now, VehicleCombatWorld.ObservationFrame); continue; }
            if (verdict != ActiveProtectionVerdict.Fire) continue;
            int bay = (int)sector;
            if (s.SectorCharges[bay] <= 0 || s.SectorRearm[bay] > 0f) continue;
            s.SectorCharges[bay]--; s.SectorRearm[bay] = spec.RearmSeconds;
            s.ProtectionCharges = s.SectorCharges[0] + s.SectorCharges[1];
            s.ProtectionTracks.At(track).Engaged = true; s.Revision++;
            Vector2 meet = centre + VehicleActiveProtectionMath.InterceptPoint(offset, realVelocity, in spec) * 100f * range;
            bool destroyed = Unit((uint)round.ID * 2654435761u ^ (uint)vehicle.ID * 40503u) < VehicleActiveProtectionMath.KillProbability(in spec, realVelocity.Length());
            Vector2 launcherWorld = geometry.Gun.WorldMountPivot(vehicle);
            VehicleImpactChannel.Emit(vehicle.ID, meet, VehicleCosmeticEventKind.Intercept, VehicleImpactChannel.PackAngle(meet - launcherWorld),
                destroyed ? DestroyedIntensity : DamagedIntensity);
            VehicleBlastField.Burst(meet, ChargeTnt, ChargeCasing, false, null, VehicleBlastField.SeedOf(meet, 77));
            return destroyed ? ActiveProtectionOutcome.Destroyed : ActiveProtectionOutcome.Damaged;
        }
        return ActiveProtectionOutcome.None;
    }

    private static void Forget(VehicleTacticalState state, Item round)
    {
        int index = state.ProtectionTracks.Index(round);
        if (index >= 0) state.ProtectionTracks.RemoveAt(index);
    }

    private static float Unit(uint h)
    {
        h ^= h >> 15; h *= 2246822519u; h ^= h >> 13; h *= 3266489917u; h ^= h >> 16;
        return (h & 0xffffff) / 16777216f;
    }
}
