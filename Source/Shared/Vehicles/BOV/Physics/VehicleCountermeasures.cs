using System;
using Barotrauma;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleCountermeasures
{
    internal static bool Operable(Item vehicle, VostokVehicleComponent tracked) =>
        vehicle is { Removed: false, Condition: > 0f, body: { Enabled: true } } && tracked.Rotor is { Ejected: false } &&
        tracked.Modules.Condition(VehicleModuleId.Stores) < VehicleModuleCondition.Disabled &&
        tracked.Modules.Condition(VehicleModuleId.Electrical) < VehicleModuleCondition.Disabled;

    internal static bool Deploy(Item vehicle, VostokVehicleComponent tracked, DecoyKind kind)
    {
        if (GameMain.NetworkMember?.IsClient == true || !Operable(vehicle, tracked)) return false;
        RotorcraftRuntime runtime = tracked.Rotor;
        CountermeasureSpec spec = runtime.Spec.Countermeasures;
        var body = vehicle.body.FarseerBody;
        Vector2 centre = body.WorldCenter + ConvertUnits.ToSimUnits(vehicle.Submarine?.Position ?? Vector2.Zero);
        Vector2 carrierVelocity = body.LinearVelocity + (vehicle.Submarine?.Velocity ?? Vector2.Zero);
        float ejectSpeed = DecoyField.Spec(kind).EjectSpeed * VehicleWorldScale.Speed;
        for (int i = 0; i < spec.Outlets.Length; i++)
        {
            CountermeasureKinematics.Sample(in runtime.State.Attitude, runtime.Mass.Center, runtime.WorldScale, centre, carrierVelocity,
                runtime.State.AngularVelocity, in spec.Outlets[i], ejectSpeed, out Vector2 position, out Vector2 velocity);
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y)) return false;
        }
        int count = runtime.Countermeasures.Begin(spec, kind, true, out int first);
        if (count == 0) return false;
        for (int i = 0; i < count; i++)
        {
            CountermeasureKinematics.Sample(in runtime.State.Attitude, runtime.Mass.Center, runtime.WorldScale, centre, carrierVelocity,
                runtime.State.AngularVelocity, in spec.Outlets[(first + i) % spec.Outlets.Length], ejectSpeed, out Vector2 position, out Vector2 velocity);
            VehicleCombatWorld.Decoys.Launch(kind, vehicle.ID, position, velocity);
        }
        runtime.Revision++;
        return true;
    }
}
