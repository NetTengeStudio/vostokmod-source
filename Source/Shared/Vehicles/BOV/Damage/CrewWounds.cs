using System;
using Barotrauma;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal static class CrewWounds
{
    private static readonly Identifier LacerationsId = "lacerations".ToIdentifier();

    internal static void ApplyAll(Item vehicle, float amount, Vector2 impactWorld, in DamageRules rules, Character attacker)
    {
        if (GameMain.NetworkMember?.IsClient == true || amount <= 0) return;
        for (int seat = 0; seat < Core.VehicleGeometry.For(vehicle).SeatCount; seat++)
            if (VostokVehicleRiderComponent.Occupant(vehicle, seat) is { IsDead: false, Removed: false } crew) Wound(crew, amount, true, impactWorld, in rules, attacker);
    }

    private static void Wound(Character crew, float amount, bool core, Vector2 impactWorld, in DamageRules rules, Character attacker)
    {
        float vitality = rules.CrewVitality * amount;
        AfflictionPrefab wound = core || !AfflictionPrefab.Prefabs.TryGet(LacerationsId, out AfflictionPrefab lacerations)
            ? AfflictionPrefab.InternalDamage : lacerations;
        crew.AddDamage(impactWorld,
            new[] { wound.Instantiate(vitality * .75f), AfflictionPrefab.Bleeding.Instantiate(vitality * .25f) },
            Math.Clamp(amount * 2f, .2f, 2.5f), true, attacker: attacker);
    }

    internal static void Apply(Item vehicle, in CrewHits hits, Vector2 impactWorld, in DamageRules rules, Character attacker)
    {
        if (!hits.Any || GameMain.NetworkMember?.IsClient == true) return;
        Core.VehicleGeometry geometry = Core.VehicleGeometry.For(vehicle);
        Span<int> seats = stackalloc int[Core.VehicleSeats.Max];
        for (int group = 0; group < CrewHits.Groups; group++)
        {
            float amount = hits.For(group);
            if (amount <= 0) continue;
            int count = VehicleCrewModules.Seats(geometry, CrewHits.Module(group), seats);
            int occupied = 0;
            for (int i = 0; i < count; i++)
                if (VostokVehicleRiderComponent.Occupant(vehicle, seats[i]) is { IsDead: false, Removed: false }) seats[occupied++] = seats[i];
            if (occupied == 0) continue;
            if (VostokVehicleRiderComponent.Occupant(vehicle, seats[Rand.Int(occupied, Rand.RandSync.Unsynced)]) is not { } crew) continue;
            Wound(crew, amount, (hits.CoreMask & (1 << group)) != 0, impactWorld, in rules, attacker);
        }
    }
}
