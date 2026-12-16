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
        foreach (string method in new[] { "UpdateStanding", "UpdateStandingSimple" })
        {
            var target = AccessTools.Method(typeof(HumanoidAnimController), method, Type.EmptyTypes)
                ?? throw new MissingMethodException(typeof(HumanoidAnimController).FullName, method);
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(BeforeStanding)),
                postfix: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(AfterStanding)),
                finalizer: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(OnFailure)));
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
