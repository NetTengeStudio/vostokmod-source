using System;
using Barotrauma;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class RotorcraftSectionSystem
{
    private const byte SeparationIntensity = 200;

    internal static void Observe(Item vehicle, VostokVehicleComponent tracked, RotorcraftRuntime rotor, VehicleModuleState modules,
        ref ColdVehicleBindingState cold)
    {
        AirframeSection[] sections = rotor.Spec.Sections;
        if (sections.Length == 0) return;
        uint lost = AirframeSections.Lost(sections, modules);
        uint fresh = rotor.SectionsObserved ? lost & ~rotor.LostSections : 0u;
        rotor.LostSections = lost;
        rotor.SectionsObserved = true;
        if (cold.RotorHull != null) cold.RotorHull.Disabled = lost == 0 ? 0u : Prisms(vehicle, sections, lost);
        if (fresh == 0 || !VehicleFleetStore.IsAuthoritative) return;
        for (int i = 0; i < sections.Length; i++)
            if ((fresh >> i & 1) != 0) Separate(vehicle, rotor, sections[i]);
    }

    private static uint Prisms(Item vehicle, AirframeSection[] sections, uint lost)
    {
        if (!VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition))
            throw new InvalidOperationException("Rotorcraft without a body definition: " + vehicle.Prefab.Identifier);
        uint mask = 0;
        for (int i = 0; i < sections.Length; i++)
            if ((lost >> i & 1) != 0) mask |= definition.BandMask(sections[i].Band);
        return mask;
    }

    private static void Separate(Item vehicle, RotorcraftRuntime rotor, AirframeSection section)
    {
        if (Entity.Spawner == null || !ItemPrefab.Prefabs.TryGet(section.Prefab, out ItemPrefab prefab))
            throw new InvalidOperationException("Airframe section has no wreck prefab: " + section.Prefab);
        Attitude attitude = rotor.State.Attitude;
        float screenTilt = attitude.ScreenTilt;
        Vector3 offset = rotor.WorldOffset(section.Centre);
        Vector2 world = ConvertUnits.ToDisplayUnits(vehicle.body.FarseerBody.WorldCenter + new Vector2(offset.X, offset.Y) +
            (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        VehicleImpactChannel.Emit(vehicle.ID, world, VehicleCosmeticEventKind.AddOn, 0, SeparationIntensity);
        rotor.Revision++;
        float scale = vehicle.Scale;
        var initial = new SectionSeparation(attitude, rotor.State.AngularVelocity, vehicle.body.FarseerBody.Position,
            vehicle.body.FarseerBody.LinearVelocity, section.Centre - rotor.Mass.Center, rotor.WorldScale);
        Entity.Spawner.AddItemToSpawnQueue(prefab, vehicle.Position, vehicle.Submarine, onSpawned: debris =>
        {
            if (debris?.body?.FarseerBody is not { } body || debris.GetComponent<VostokVehicleSectionWreckComponent>() is not { } wreck) return;
            debris.Scale = scale;
            debris.SetTransform(initial.Anchor, screenTilt, findNewHull: false, setPrevTransform: true);
            wreck.InitializeMotion(in initial);
            wreck.ConfigureCollision();
            body.LinearVelocity = initial.Velocity;
            body.AngularVelocity = initial.AngularVelocity.Z;
        });
    }
}
