using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Input;
#if SERVER
using Barotrauma.Networking;
#endif
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Damage;
using FarseerPhysics;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleModuleFailures
{
    private readonly VehicleFleetStore store;

    private const float PropellantFireHealth = .30f;

    internal VehicleModuleFailures(VehicleFleetStore store) { this.store = store; }

    internal bool UpdateModuleFailures(int index, Item vehicle, VostokVehicleWeaponComponent weapon,
        VostokVehicleFuelComponent fuel, float deltaTime)
    {
        VehicleModuleState modules = store.Modules[index];
        if (modules == null) { return false; }
        VehicleModulePerformance performance = modules.ResolvePerformance();
        if (!VehicleFleetStore.IsAuthoritative) { return false; }
        VehicleLoadingSpec loading = store.Hot[index].Spec.Geometry.Loading;
        VostokVehicleComponent tracked = store.Refs[index].Tracked;
        if (vehicle.Condition > 0f) tracked.Tactical.DestructionReported = false;
        else if (!tracked.Tactical.DestructionReported && Destroyed(index, vehicle, tracked, weapon, fuel, loading)) return false;
        if (tracked.Rotor != null)
        {
            bool rotorFire = RotorcraftWreckSystem.Step(vehicle, tracked, modules, fuel, deltaTime);
            if (performance.AmmunitionDetonation && tracked.Tactical.HasAutomaticRounds) BurnBelts(vehicle, tracked, weapon);
            return rotorFire;
        }
        bool propellantFire = loading.Stowage != VehicleAmmunitionStowage.Isolated && modules.Health(VehicleModuleId.AmmunitionRack) < PropellantFireHealth &&
            (weapon?.HasAmmunition == true || tracked.Tactical.HasAutomaticRounds);
        bool burning = (performance.Fire && fuel is not { HasFuel: false } || propellantFire) && !tracked.FireSuppressed;
        if (burning && propellantFire) modules.ApplyDamage(VehicleModuleId.AmmunitionRack, deltaTime * .035f);
        performance = modules.ResolvePerformance();
        if (burning && vehicle.MaxCondition > 0f)
        {
            vehicle.Condition = MathF.Max(0f, vehicle.Condition - vehicle.MaxCondition * 0.0025f * deltaTime);
        }
        if (!performance.AmmunitionDetonation) return burning;
        switch (loading.Stowage)
        {
            case VehicleAmmunitionStowage.Isolated when weapon?.ReadyCount > 0:
                VentIsolatedStowage(vehicle, tracked, weapon);
                break;
            case VehicleAmmunitionStowage.Belts when tracked.Tactical.HasAutomaticRounds || weapon?.HasAmmunition == true:
                BurnBelts(vehicle, tracked, weapon);
                break;
            case VehicleAmmunitionStowage.Exposed when weapon?.HasAmmunition == true:
                Detonate(index, vehicle, tracked, weapon);
                break;
        }
        return burning;
    }

    private bool Destroyed(int index, Item vehicle, VostokVehicleComponent tracked, VostokVehicleWeaponComponent weapon,
        VostokVehicleFuelComponent fuel, VehicleLoadingSpec loading)
    {
        VehicleTacticalState state = tracked.Tactical;
        state.DestructionReported = true;
        if (state.CookoffAge >= 0) return false;
        int rounds = weapon == null ? 0 : ExplosiveRounds(vehicle, weapon);
        bool goesUp = rounds > 0 && loading.Stowage == VehicleAmmunitionStowage.Exposed &&
            store.Modules[index]?.Health(VehicleModuleId.AmmunitionRack) < PropellantFireHealth;
        if (goesUp)
        {
            Detonate(index, vehicle, tracked, weapon);
            return true;
        }
        bool burning = !tracked.FireSuppressed && !vehicle.InWater && fuel?.HasFuel == true && store.Modules[index].ResolvePerformance().Fire;
        tracked.IgnitionOn = false;
        if (burning && tracked.Rotor == null) tracked.WreckFireSeconds = MathF.Max(tracked.WreckFireSeconds, 60);
        state.Revision++;
        Vector2 centre = VehicleAccessGeometry.World(vehicle, tracked.Spec.Geometry.WreckCenter);
        if (tracked.Spec.Wheeled != null && !vehicle.InWater && VehicleFleetStore.IsAuthoritative)
        {
            Weather.SnowRuntime.Field?.DisperseSnow(Weather.WeatherMap.Local(centre), 4.5f);
            if (!tracked.FireSuppressed && fuel?.HasFuel == true) tracked.WreckFireSeconds = 60;
        }
        AnnounceDestruction(vehicle, centre, fuel?.Fraction ?? 0f, EnergeticShare(vehicle, tracked, rounds));
        return false;
    }

    internal static float EnergeticShare(Item vehicle, VostokVehicleComponent tracked, int rounds)
    {
        if (tracked.Rotor is { } rotor) return StoresShare(rotor);
        return VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition) && definition.StowedRounds > 0
            ? Math.Clamp(rounds / (float)definition.StowedRounds, 0f, 1f) : 0f;
    }

    private static float StoresShare(Rotorcraft.RotorcraftRuntime rotor)
    {
        float remaining = 0f, capacity = 0f;
        Rotorcraft.StoresSpec spec = rotor.Spec.Stores;
        for (int i = 0; i < spec.Stations.Length; i++)
        {
            ref readonly Rotorcraft.StoreStation station = ref spec.Stations[i];
            if (!station.Loaded || !VehicleProjectileCatalog.TryGetForPrefab(station.Type.Ammunition, out VehicleProjectileSpec round)) continue;
            remaining += rotor.Stores.Rounds[i] * round.ExplosiveMassKg;
            capacity += station.Type.Rounds * round.ExplosiveMassKg;
        }
        return capacity > 0f ? Math.Clamp(remaining / capacity, 0f, 1f) : 0f;
    }

    internal static void AnnounceDestruction(Item vehicle, Vector2 world, float fuel, float propellant)
    {
        bool known = VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition);
        propellant = Math.Clamp(float.IsFinite(propellant) ? propellant : 0f, 0f, 1f);
        VehicleImpactChannel.Emit(vehicle.ID, world, VehicleCosmeticEventKind.Destruction,
            new DestructionState(1f, Math.Clamp(fuel, 0f, 1f), propellant, false, 0).PackedLoad,
            VehicleDestructionSignature.Encode(known ? definition.MassKg : vehicle.body?.Mass ?? 0f, propellant, false));
    }

    private void Detonate(int index, Item vehicle, VostokVehicleComponent tracked, VostokVehicleWeaponComponent weapon)
    {
        tracked.IgnitionOn = false; tracked.WreckFireSeconds = 60;
        tracked.Tactical.CookoffAge = 0; tracked.Tactical.CookoffStage = 0;
        tracked.Tactical.CookoffRounds = ExplosiveRounds(vehicle, weapon);
        weapon.Slot1Rounds = weapon.Slot2Rounds = weapon.Slot3Rounds = 0;
        weapon.Mode = 0;
        float before = vehicle.Condition;
        vehicle.Condition = 0f;
        ref float observed = ref store.Hot[index].LastCondition;
        observed = ConditionDamageAccounting.ExcludeHandledLoss(observed, before, vehicle.Condition);
        VehicleImpactChannel.Emit(vehicle.ID, vehicle.WorldPosition, VehicleCosmeticEventKind.AmmunitionDetonation, 0, byte.MaxValue);
    }

    private static void VentIsolatedStowage(Item vehicle, VostokVehicleComponent tracked, VostokVehicleWeaponComponent weapon)
    {
        int lost = weapon.LoseReadyRounds();
        for (int seat = 0; seat < tracked.Spec.Geometry.SeatCount; seat++) tracked.Tactical.Concuss(seat, .35f);
        tracked.Tactical.Revision++;
        VehicleImpactChannel.Emit(vehicle.ID, StowageVent(vehicle, tracked), VehicleCosmeticEventKind.BlowOut, 0,
            (byte)Math.Clamp(120 + lost * 8, 120, 255));
    }

    private static void BurnBelts(Item vehicle, VostokVehicleComponent tracked, VostokVehicleWeaponComponent weapon)
    {
        tracked.Tactical.EmptyAutomaticBelts();
        if (weapon != null) weapon.Slot1Rounds = weapon.Slot2Rounds = weapon.Slot3Rounds = 0;
        tracked.WreckFireSeconds = 45;
        tracked.Modules.ApplyDamage(VehicleModuleId.Electrical, .4f);
        CrewWounds.ApplyAll(vehicle, .25f, vehicle.WorldPosition, in tracked.Rules, null);
        tracked.Tactical.Revision++;
        VehicleImpactChannel.Emit(vehicle.ID, StowageVent(vehicle, tracked), VehicleCosmeticEventKind.ModuleFire, 0, 200);
    }

    private static Vector2 StowageVent(Item vehicle, VostokVehicleComponent tracked)
    {
        ReadOnlySpan<VehicleHitZone> zones = tracked.ActiveDamageZones;
        for (int i = 0; i < zones.Length; i++)
            if (zones[i].Module == VehicleModuleId.AmmunitionRack)
                return VehicleAccessGeometry.World(vehicle, -new Vector2(zones[i].Bounds.Center.X, zones[i].Bounds.Top));
        return vehicle.WorldPosition;
    }

    private static uint BurstSeed(Item vehicle)
    {
        uint h = (uint)vehicle.ID * 2654435761u ^ (uint)(Timing.TotalTime * 1000.0) * 40503u;
        h ^= h >> 15; h *= 2246822519u; h ^= h >> 13;
        return h == 0 ? 1u : h;
    }

    private static int ExplosiveRounds(Item vehicle, VostokVehicleWeaponComponent weapon)
    {
        if (!VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition)) return weapon.TotalCount;
        int rounds = 0;
        for (byte mode = 1; mode <= VostokVehicleWeaponComponent.Slots; mode++)
            if (VehicleProjectileCatalog.TryGetForPrefab(definition.Prefab(mode), out VehicleProjectileSpec spec) && spec.ExplosiveMassKg > 0)
                rounds += weapon.Count(mode);
        return rounds;
    }

    internal void ObserveStructuralDamage(int index, ref HotVehicleStepState hot, Item vehicle)
    {
        if (!VehicleFleetStore.IsAuthoritative || vehicle.MaxCondition <= 0f || !float.IsFinite(vehicle.Condition)) { return; }

        if (vehicle.Condition < hot.LastCondition - 0.001f)
        {
            float damageDelta = Math.Clamp((hot.LastCondition - vehicle.Condition) / vehicle.MaxCondition, 0f, 0.35f);
            store.Modules[index]?.ApplyDamage(VehicleModuleId.HullSide, damageDelta);
        }
    }

}
