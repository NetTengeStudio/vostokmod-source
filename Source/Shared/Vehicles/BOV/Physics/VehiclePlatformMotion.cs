using System;
using Barotrauma;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehiclePlatformMotion
{
    private struct SupportFrame
    {
        internal Vector2 Velocity;
        internal bool Applied;
        internal bool Restored;
    }
    private static object UnwrapUserData(object data) => data is PhysicsBody pb ? pb.UserData : data;

    internal static bool IsStandingOn(Character character, Item vehicle)
    {
        if (character?.AnimController is not { } anim || vehicle == null) return false;
        Fixture floor = anim.floorFixture;
        return anim.onGround && ReferenceEquals(UnwrapUserData(floor?.Body?.UserData), vehicle);
    }

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Ragdoll), "RefreshFloorY"),
            prefix: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(RefreshMovingFloor)));
        harmony.Patch(AccessTools.Method(typeof(Ragdoll), "GetFloorY"),
            postfix: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(FilterTruckFloor)));
        foreach (string method in new[] { "UpdateStanding", "UpdateStandingSimple" })
        {
            var target = AccessTools.Method(typeof(HumanoidAnimController), method, Type.EmptyTypes)
                ?? throw new MissingMethodException(typeof(HumanoidAnimController).FullName, method);
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(BeforeStanding)),
                postfix: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(AfterStanding)),
                finalizer: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(OnFailure)));
        }
    }

    private static void FilterTruckFloor(Ragdoll __instance, Vector2 simPosition, bool ignoreStairs, ref float __result)
    {
        if (__instance?.Character is not { IsHuman: true, Removed: false } character ||
            VostokVehicleRiderComponent.IsSeated(character)) return;
        Fixture hit = __instance.floorFixture;
        if (UnwrapUserData(hit?.Body?.UserData) is not Item vehicle || !C4310Passage.IsTruck(vehicle)) return;
        if (vehicle.body?.FarseerBody is not { } truckBody) return;

        // Check whether this floor hit is truly the one-way roof/kung/hood top surface.
        Vector2 hitWorld = new(simPosition.X, __result);
        Vector2 hitLocal = truckBody.GetLocalPoint(hitWorld + (character.Submarine?.SimPosition ?? Vector2.Zero) - (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        Vector2 charBottomLocal = truckBody.GetLocalPoint(__instance.GetColliderBottom() + (character.Submarine?.SimPosition ?? Vector2.Zero) - (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        bool dropping = __instance.IgnorePlatforms || character.IsKeyDown(InputType.Down);
        bool validTop = hit.UserData is VehicleFixtureRole.Roof && !dropping &&
            hitLocal.Y >= 0.72f * vehicle.Scale && charBottomLocal.Y >= hitLocal.Y - 0.34f;
        if (validTop) return;

        // Pedestrian is walking beside/underneath the truck in 2.5D depth:
        // re-cast floor ray ignoring the truck's fixtures so wheels/bumpers never create phantom steps.
        float height = __instance.ColliderHeightFromFloor;
        if (__instance.HeadPosition.HasValue && MathUtils.IsValid(__instance.HeadPosition.Value)) height = Math.Max(height, __instance.HeadPosition.Value);
        if (__instance.TorsoPosition.HasValue && MathUtils.IsValid(__instance.TorsoPosition.Value)) height = Math.Max(height, __instance.TorsoPosition.Value);
        Vector2 rayStart = simPosition;
        Vector2 rayEnd = rayStart - new Vector2(0f, height * 2f);
        Fixture bestFixture = null;
        float bestFraction = 1f;
        Vector2 bestNormal = Vector2.UnitY;
        GameMain.World.RayCast((fixture, point, normal, fraction) =>
        {
            if (fixture == null || fixture.IsSensor || ReferenceEquals(fixture.Body, truckBody)) return -1f;
            if (!fixture.CollidesWith.HasFlag(Barotrauma.Physics.CollisionCharacter)) return -1f;
            Category cat = fixture.CollisionCategories;
            if ((cat & (Barotrauma.Physics.CollisionWall | Barotrauma.Physics.CollisionLevel | Barotrauma.Physics.CollisionStairs | Barotrauma.Physics.CollisionPlatform)) == 0)
                return -1f;
            if (cat == Barotrauma.Physics.CollisionStairs && ignoreStairs) return -1f;
            if (cat == Barotrauma.Physics.CollisionPlatform && __instance.IgnorePlatforms) return -1f;
            if (fixture.Body.UserData is Submarine && character.Submarine != null) return -1f;
            if (fraction < bestFraction)
            {
                bestFraction = fraction;
                bestFixture = fixture;
                bestNormal = normal;
            }
            return bestFraction;
        }, rayStart, rayEnd);

        __instance.floorFixture = bestFixture;
        __instance.Stairs = bestFixture?.CollisionCategories == Barotrauma.Physics.CollisionStairs ? bestFixture.Body.UserData as Structure : null;
        if (bestFixture != null)
        {
            float y = rayStart.Y + (rayEnd.Y - rayStart.Y) * bestFraction;
            __result = y;
            __instance.floorNormal = bestNormal;
            float standHeight = __instance.Collider.Height * 0.5f + __instance.Collider.Radius + __instance.ColliderHeightFromFloor;
            __instance.onGround = (rayStart.Y - y) <= standHeight + 0.1f;
        }
        else
        {
            __instance.onGround = false;
            __instance.floorNormal = Vector2.UnitY;
            __result = -1000f;
        }
    }

    private static void RefreshMovingFloor(Ragdoll __instance)
    {
        if (UnwrapUserData(__instance.floorFixture?.Body?.UserData) is Item vehicle && vehicle.HasTag(Plugin.VehicleTagId))
            __instance.floorYCheckTimer = -1f;
    }

    private static void BeforeStanding(HumanoidAnimController __instance, out SupportFrame __state)
    {
        __state = default;
        Fixture support = __instance.floorFixture;
        if (!__instance.onGround || UnwrapUserData(support?.Body?.UserData) is not Item vehicle ||
            !vehicle.HasTag(Plugin.VehicleTagId) || __instance.Collider is not { PhysEnabled: true } collider) return;
        Character character = __instance.Character;
        if (character == null || VostokVehicleRiderComponent.IsSeated(character)) return;
        if (support.UserData is not VehicleFixtureRole.Roof and not VehicleFixtureRole.Turret
            and not VehicleFixtureRole.Gun and not VehicleFixtureRole.Hull and not VehicleFixtureRole.Track) return;
        Vector2 vehicleVelocity = support.Body.GetLinearVelocityFromWorldPoint(collider.SimPosition +
            (character.Submarine?.SimPosition ?? Vector2.Zero) - (vehicle.Submarine?.SimPosition ?? Vector2.Zero));
        Vector2 charSubVel = character.Submarine?.Velocity ?? Vector2.Zero;
        Vector2 vehSubVel = vehicle.Submarine?.Velocity ?? Vector2.Zero;
        Vector2 velocity = (vehicleVelocity + vehSubVel) - charSubVel;
        if (!float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y)) return;
        __state.Velocity = new Vector2(velocity.X, 0f);
        __state.Applied = true;
        collider.LinearVelocity = new Vector2(collider.LinearVelocity.X - velocity.X, collider.LinearVelocity.Y);
    }

    private static void AfterStanding(HumanoidAnimController __instance, ref SupportFrame __state)
    {
        if (__state.Applied) __instance.Collider.LinearVelocity = new Vector2(__instance.Collider.LinearVelocity.X + __state.Velocity.X, __instance.Collider.LinearVelocity.Y);
        __state.Restored = true;
    }

    private static Exception OnFailure(HumanoidAnimController __instance, ref SupportFrame __state, Exception __exception)
    {
        if (__state.Applied && !__state.Restored) __instance.Collider.LinearVelocity += __state.Velocity;
        return __exception;
    }
}
