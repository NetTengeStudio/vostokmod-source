using System;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleCabinAcoustics
{
    private static double placeTime = double.NaN;
    private static ListenerPlace place;
    private static readonly ListenerPlace cinematicPlace = new(0, 1f, 1f, 0f);

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(SoundPlayer), nameof(SoundPlayer.ShouldMuffleSound)),
            postfix: new HarmonyMethod(typeof(VehicleCabinAcoustics), nameof(Muffle)));
        harmony.Patch(AccessTools.Method(typeof(SoundPlayer), nameof(SoundPlayer.PlaySound), new[] {
            typeof(Sound), typeof(Vector2), typeof(float?), typeof(float?), typeof(float?), typeof(Hull), typeof(bool), typeof(bool) }),
            postfix: new HarmonyMethod(typeof(VehicleCabinAcoustics), nameof(Mix)));
    }

    internal static ref readonly ListenerPlace Listener
    {
        get
        {
            if (CinematicBridge.ListenerActive) return ref cinematicPlace;
            if (placeTime != Timing.TotalTime)
            {
                placeTime = Timing.TotalTime;
                ushort vehicle = 0;
                float opening = 1f;
                if (VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item seated, out _) && !VostokVehicleRiderComponent.Exposed(Character.Controlled) &&
                    seated.GetComponent<VostokVehicleComponent>() is { } tracked)
                { vehicle = seated.ID; opening = Opening(tracked); }
                place = new ListenerPlace(vehicle, opening, VehicleConcussion.Hearing, VehicleConcussion.Deafness);
            }
            return ref place;
        }
    }

    internal static float Opening(VostokVehicleComponent tracked) =>
        MathF.Max(tracked.Interaction.Hatches is { } doors ? MathF.Max(doors.Opening(0), doors.Opening(1)) :
            tracked.Tactical.HatchFraction, 1f - tracked.Modules.Health(VehicleModuleId.HullSide));

    internal static SoundOrigin Inside(Item vehicle) =>
        vehicle?.GetComponent<VostokVehicleComponent>() is { } tracked ? new SoundOrigin(vehicle.ID, Opening(tracked)) : SoundOrigin.Open;

    internal static bool InCabin(Item vehicle) =>
        !CinematicBridge.ListenerActive && vehicle != null && VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item seated, out _) && seated == vehicle && !VostokVehicleRiderComponent.Exposed(Character.Controlled);

    internal static bool Sealed => Listener.Vehicle != 0 && Listener.Opening < AcousticPath.MuffleBelow;

    internal static Vector2 ListenerVelocity
    {
        get
        {
            if (CinematicBridge.ListenerActive) return CinematicBridge.ListenerVelocity;
            if (VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item item, out _) && item.body != null)
                return item.body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero);
            Character listener = Character.Controlled;
            return listener?.AnimController?.Collider is { } body ? body.LinearVelocity + (listener.Submarine?.Velocity ?? Vector2.Zero) : Vector2.Zero;
        }
    }

    internal static float Gain(in SoundOrigin origin, out bool muffled) => AcousticPath.Gain(in Listener, in origin, out muffled);

    internal static void Apply(SoundChannel channel, float gain, in SoundOrigin origin)
    {
        if (channel == null) return;
        channel.Gain = gain * Gain(in origin, out bool muffled);
        channel.Muffled = muffled;
    }

    private static void Muffle(Character listener, Vector2 soundWorldPos, Hull hullGuess, ref bool __result)
    {
        if (listener == null || listener != Character.Controlled || !VostokVehicleRiderComponent.TryGetSeat(listener, out _, out _)) return;
        Hull listenerHull = Hull.FindHull(listener.WorldPosition), soundHull = Hull.FindHull(soundWorldPos, hullGuess);
        bool lowPassed = listener.LowPassMultiplier < .5f || listener.AnimController?.HeadInWater == true;
        __result = AcousticPath.RiderMuffles(Listener.Vehicle != 0 && Sealed, lowPassed, listenerHull != null, soundHull != null, listenerHull == soundHull, __result);
    }

    private static void Mix(bool ignoreMuffling, SoundChannel __result)
    {
        if (__result == null || ignoreMuffling) return;
        float volume = !CinematicBridge.ListenerActive && VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out _, out _) ? VehicleClientSettings.EnvironmentVolume : 1f;
        __result.Gain *= Gain(in SoundOrigin.Open, out bool muffled) * volume;
        if (muffled) __result.Muffled = true;
    }
}
