using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Effects;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleMachineGunEffects
{
    private static readonly Color Flash = new(255, 213, 148);

    private const double BurstGapSeconds = .4;
    private struct Burst { internal int Vehicle, Station, Count; internal double Last; }
    private static readonly Burst[] Bursts = new Burst[16];

    private static int Round(Item vehicle, byte station)
    {
        double now = Timing.TotalTime;
        int free = 0;
        for (int i = 0; i < Bursts.Length; i++)
        {
            ref Burst slot = ref Bursts[i];
            if (slot.Vehicle == vehicle.ID && slot.Station == station)
            {
                slot.Count = now - slot.Last > BurstGapSeconds ? 0 : slot.Count + 1;
                slot.Last = now;
                return slot.Count;
            }
            if (now - slot.Last > BurstGapSeconds * 4 || slot.Vehicle == 0) free = i;
        }
        Bursts[free] = new Burst { Vehicle = vehicle.ID, Station = station, Count = 0, Last = now };
        return 0;
    }

    internal static void Reset() => Array.Clear(Bursts);

    internal static void Shot(Item vehicle, Vector2 muzzle, float angle, float bulletMassKg, byte station = 0)
    {
        VehicleBulletClass kind = VehicleBulletClasses.Of(bulletMassKg);
        float scale = VehicleBulletClasses.Scale(kind);
        Vector2 bore = new(MathF.Cos(angle), MathF.Sin(angle));
        Vector2 carried = CannonBlastEffect.PointVelocity(vehicle, muzzle);
        bool submerged = vehicle?.InWater == true;
        int burst = vehicle == null ? 1 : Round(vehicle, station);
        if (!submerged) FxCompositions.MachineGunShot(VehicleFx.Emitter, muzzle, bore, carried, kind, burst);
        else VehicleFx.Native("bovexhauststeam", muzzle + bore * 14, carried + bore * 120 + Vector2.UnitY * 30);
        VehicleVfx.AddFlash(muzzle + bore * 12 * scale, (burst == 0 ? 300 : 210) * scale, Flash, (.03f + .012f * scale) * (burst == 0 ? 1.4f : 1f));
        Kick(vehicle, muzzle, kind, burst, angle);
    }

    private static void Kick(Item vehicle, Vector2 muzzle, VehicleBulletClass kind, int burst, float angle)
    {
        if (Character.Controlled is not { IsDead: false } controlled || VehicleClientSettings.ShakeStrength <= 0) return;
        float shake = kind switch { VehicleBulletClass.Autocannon => 11f, VehicleBulletClass.Heavy => 6f, _ => 2.6f };
        shake *= burst == 0 ? 1.5f : 1f + MathF.Min(burst, 20) * .02f;
        bool inside = VostokVehicleRiderComponent.TryGetSeat(controlled, out Item seated, out _) && seated == vehicle;
        if (inside && vehicle != null)
            VehicleCrewFeedback.Push(vehicle, new Vector2(-MathF.Cos(angle), -MathF.Sin(angle) + .5f), kind switch { VehicleBulletClass.Autocannon => .16f, VehicleBulletClass.Heavy => .075f, _ => .03f } *
                (burst == 0 ? 1.6f : 1f));
        float falloff = inside ? 1f : VehicleBallistics.ExplosionFalloff(Vector2.Distance(controlled.WorldPosition, muzzle), kind == VehicleBulletClass.Autocannon ? 1800f : 900f) * .5f;
        if (falloff <= 0f) return;
        controlled.CameraShake = MathF.Min(50f, MathF.Max(controlled.CameraShake, shake * falloff * VehicleClientSettings.ShakeStrength));
    }

    internal static void Brass(Vector2 port, Vector2 velocity, float bulletMassKg) =>
        FxCompositions.MachineGunBrass(VehicleFx.Emitter, port, velocity, VehicleBulletClasses.Of(bulletMassKg));

    internal static void Impact(Vector2 position, Vector2 normal, MachineGunImpact material, float bulletMassKg)
    {
        VehicleBulletClass kind = VehicleBulletClasses.Of(bulletMassKg);
        if (material == MachineGunImpact.Flesh)
        {
            VehicleFx.Native("blooddrop", position, normal * 65 + Vector2.UnitY * 18);
            if (kind != VehicleBulletClass.Rifle) VehicleFx.Native("bloodsplash", position, normal * 45, MathF.Atan2(normal.Y, normal.X));
        }
        else
        {
            FxCompositions.MachineGunImpact(VehicleFx.Emitter, position, normal, material, kind);
            if (material != MachineGunImpact.Earth && kind != VehicleBulletClass.Rifle)
                VehicleVfx.AddFlash(position + normal * 4, 40 * VehicleBulletClasses.Scale(kind), new Color(255, 200, 130), .03f);
        }
        VehicleBulletAudio.Impact(position, material, kind);
    }
}
