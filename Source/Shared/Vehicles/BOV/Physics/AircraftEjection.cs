using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class AircraftEjection
{
    internal const byte BladesEvent = 0, SeatEvent = 1;
    private const int Capacity = 16;
    private const float SeatClearanceDisplay = 160f, LandedAfterSeconds = 3f, ForgetAfterSeconds = 120f;
    private struct Jumper { internal Character Character; internal float Age; }
    private static readonly Jumper[] Jumpers = new Jumper[Capacity];
    private static int count;

    internal static int Count => count;
    internal static Character At(int index, out float age) { age = Jumpers[index].Age; return Jumpers[index].Character; }

    internal static bool Command(Item vehicle, VostokVehicleComponent tracked)
    {
        if (GameMain.NetworkMember?.IsClient == true || tracked.Rotor is not { } runtime || vehicle.body?.FarseerBody is not { } body) return false;
        Attitude attitude = runtime.State.Attitude;
        Vector2 up = new(attitude.Up.X, attitude.Up.Y);
        up = up.LengthSquared() > .01f ? Vector2.Normalize(up) : Vector2.UnitY;
        if (!runtime.Ejected)
        {
            runtime.Ejected = true;
            tracked.Modules.ApplyDamage(VehicleModuleId.UpperRotor, 4f);
            tracked.Modules.ApplyDamage(VehicleModuleId.LowerRotor, 4f);
            Vector2 hubWorld = VehiclePoseSockets.Airframe(vehicle, runtime, body, runtime.Spec.Rotor.Hub);
            VehicleImpactChannel.Emit(vehicle.ID, hubWorld, VehicleCosmeticEventKind.Eject, 0, BladesEvent);
        }
        Vector2 carrier = body.LinearVelocity + (vehicle.Submarine?.Velocity ?? Vector2.Zero);
        bool any = false;
        for (int seat = 0; seat < VehicleGeometry.For(vehicle).SeatCount; seat++)
        {
            if (VostokVehicleRiderComponent.Occupant(vehicle, seat) is not { Removed: false } crew) continue;
            Vector2 cockpit = VehicleBoardingService.Hatch(vehicle, (byte)seat) + up * SeatClearanceDisplay;
            if (!Plugin.Eject(crew, vehicle.ID)) continue;
            VostokVehicleRiderComponent.ApplyServerExit(crew, cockpit, carrier + up * ParachuteMath.ExtractionSpeed);
            Deploy(crew);
            VehicleImpactChannel.Emit(vehicle.ID, cockpit, VehicleCosmeticEventKind.Eject, (byte)seat, SeatEvent);
            any = true;
        }
        return any;
    }

    internal static void Deploy(Character character)
    {
        if (character == null) return;
        for (int i = 0; i < count; i++) if (Jumpers[i].Character == character) { Jumpers[i].Age = 0f; return; }
        if (count < Capacity) Jumpers[count++] = new Jumper { Character = character };
    }

    internal static void Step(float dt)
    {
        if (!(dt > 0f)) return;
        for (int i = count - 1; i >= 0; i--)
        {
            ref Jumper jumper = ref Jumpers[i];
            Character c = jumper.Character;
            jumper.Age += dt;
            if (c is not { Removed: false, AnimController.Collider: { } collider } || jumper.Age > ForgetAfterSeconds ||
                jumper.Age > LandedAfterSeconds && c.AnimController.OnGround || c.InWater)
            { Jumpers[i] = Jumpers[--count]; Jumpers[count] = default; continue; }
            Vector2 frame = c.Submarine?.Velocity ?? Vector2.Zero;
            Vector2 velocity = collider.LinearVelocity + frame;
            ParachuteMath.Step(ref velocity, jumper.Age, MathF.Max(40f, c.Mass), dt);
            Vector2 change = velocity - frame - collider.LinearVelocity;
            collider.LinearVelocity += change;
            foreach (Limb limb in c.AnimController.Limbs)
                if (limb is { Removed: false, IsSevered: false, body: { } part }) part.LinearVelocity += change;
        }
    }

    internal static void Reset() { Array.Clear(Jumpers); count = 0; }
}
