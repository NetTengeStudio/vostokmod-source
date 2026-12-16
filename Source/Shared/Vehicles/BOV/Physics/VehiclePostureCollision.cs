using Barotrauma;
using System.Collections.Generic;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Combat;
using FarseerPhysics;
using System;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehiclePostureCollision
{
    internal static void Install(Harmony harmony)
    {
        harmony.Patch(
        AccessTools.PropertySetter(typeof(Ragdoll), nameof(Ragdoll.ColliderIndex)),
        prefix: new HarmonyMethod(typeof(VehiclePostureCollision), nameof(Before)),
        postfix: new HarmonyMethod(typeof(VehiclePostureCollision), nameof(After)));
        harmony.Patch(AccessTools.Method(typeof(Ragdoll), "UpdateCollisionCategories"),
            postfix: new HarmonyMethod(typeof(VehiclePostureCollision), nameof(Ensure)));
    }
    private static void Before(Ragdoll __instance, out PhysicsBody __state) => __state = __instance.Collider;
    private static void After(Ragdoll __instance, PhysicsBody __state)
    {
        PhysicsBody current = __instance.Collider;
        if (__state == null || current == null || current == __state || __instance.Character is not { Removed: false, AnimController: { } controller } character ||
            !ReferenceEquals(controller, __instance)) return;
        bool driven = HumanoidPoseDriver.IsDriven(character);
        if (!driven && !NearVehicle(character.WorldPosition)) return;
        current.CollisionCategories = __state.CollisionCategories;
        current.CollidesWith = __state.CollidesWith;
        if (!driven) ApplyMasks(__instance);
    }

    private static void Ensure(Ragdoll __instance)
    {
        if (__instance.Character is not { Removed: false, AnimController: { } controller } character ||
            !ReferenceEquals(controller, __instance) || HumanoidPoseDriver.IsDriven(character) || !NearVehicle(character.WorldPosition)) return;
        ApplyMasks(__instance);
    }

    private static bool NearVehicle(Vector2 world)
    {
        const float range = 900f, rangeSquared = range * range;
        int vehicles = Plugin.VehicleSlotCount;
        if (vehicles <= 8 || VehicleCombatWorld.ObservationFrame == 0)
        {
            for (int i = 0; i < vehicles; i++)
                if (Plugin.VehicleAt(i) is { Removed: false } item && Vector2.DistanceSquared(item.WorldPosition, world) < rangeSquared) return true;
            return false;
        }

        SignatureField targets = VehicleCombatWorld.Targets;
        ReadOnlySpan<int> nearby = targets.Query(ConvertUnits.ToSimUnits(world), ConvertUnits.ToSimUnits(range + 100f));
        for (int i = 0; i < nearby.Length; i++)
        {
            ref readonly TargetSignature target = ref targets[nearby[i]];
            if (target.Kind is not (SignatureKind.Rotorcraft or SignatureKind.GroundVehicle)) continue;
            if (Entity.FindEntityByID(target.Entity) is Item { Removed: false } item &&
                Vector2.DistanceSquared(item.WorldPosition, world) < rangeSquared) return true;
        }
        return false;
    }

    private static void ApplyMasks(Ragdoll __instance)
    {
        if (__instance.collider is { } colliders)
            foreach (PhysicsBody body in colliders)
            {
                body.CollisionCategories |= Barotrauma.Physics.CollisionCharacter;
                body.CollidesWith |= Barotrauma.Physics.CollisionWall;
                body.FarseerBody.IsBullet = true;
            }
        if (__instance.Limbs is { } limbs)
            foreach (Limb limb in limbs)
            {
                if (limb is not { Removed: false, IsSevered: false, body: { PhysEnabled: true } limbBody }) continue;
                limbBody.CollisionCategories |= Barotrauma.Physics.CollisionCharacter;
                limbBody.CollidesWith |= Barotrauma.Physics.CollisionWall;
                limbBody.FarseerBody.IsBullet = true;
            }
    }
}
