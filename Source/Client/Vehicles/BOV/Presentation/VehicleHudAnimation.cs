using System;
using Vostok.Vehicles.Cockpit;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal sealed class VehicleHudAnimation
{
    internal const float SnapGap = .5f, FadeRate = 10f, SeatSeconds = .35f, GearRollSeconds = .22f, ReadyFlashSeconds = .45f, HitSeconds = 1.2f, FaultSlideSeconds = .3f;
    internal const float SpeedHz = 1.4f, SpeedDamping = .65f, RpmHz = 2.2f, RpmDamping = .6f, ElevationHz = 2.8f, ElevationDamping = 1f;
    internal const float FuelHz = .6f, HullHz = 2f, ReloadHz = 3.5f, ModuleHz = 2.5f, EngineJitter = .006f;
    private static readonly Color Absent = new(151, 158, 150), Good = new(73, 205, 108), Warn = new(235, 169, 55), Bad = new(220, 64, 51);

    private struct Instrument
    {
        internal float Value, Velocity;
        internal void Reset(float value) { Value = float.IsFinite(value) ? value : 0; Velocity = 0; }
        internal void Advance(float target, float hertz, float damping, float dt)
        {
            if (!float.IsFinite(target)) return;
            SecondOrder.Step(ref Value, ref Velocity, target, MathF.Tau * hertz, damping, dt);
        }
    }

    private Instrument speed, rpm, fuel, hull, reload, elevation;
    private readonly Color[] moduleColors = new Color[VehicleModuleState.ModuleCount];
    private readonly Instrument[] moduleHealth = new Instrument[VehicleModuleState.ModuleCount];
    private readonly float[] moduleHit = new float[VehicleModuleState.ModuleCount];
    private readonly float[] faultIn = new float[VehicleModuleState.ModuleCount];
    private readonly float[] lastHealth = new float[VehicleModuleState.ModuleCount];
    private readonly float[] selectedAmmo = new float[3];
    private readonly float[] ammoPop = new float[3];
    private double previousTime;
    private ushort vehicleId;
    private int seat;
    private bool initialized;
    private sbyte gear;
    private float enginePhase, readyFlash, lastCooldown;
    private byte mode;

    internal float Speed => speed.Value;
    internal float SpeedVelocity => speed.Velocity;
    internal float RpmVelocity => rpm.Velocity;
    internal float Rpm => rpm.Value;
    internal float RpmShaken(float redline) => rpm.Value * (1f + EngineJitter * MathF.Min(1f, rpm.Value / MathF.Max(1f, redline)) * MathF.Sin(enginePhase));
    internal float Fuel => Math.Clamp(fuel.Value, 0, 1);
    internal float Hull => Math.Clamp(hull.Value, 0, 1);
    internal float Reload => Math.Clamp(reload.Value, 0, 1);
    internal float Elevation => elevation.Value;
    internal float Opacity { get; private set; }
    internal void ReleaseOwner() { initialized = false; Opacity = 0f; }
    internal float GearPulse { get; private set; }
    internal float GearRoll { get; private set; } = 1f;
    internal sbyte PreviousGear { get; private set; }
    internal float SeatEntry { get; private set; } = 1f;
    internal float ReadyFlash => readyFlash;

    internal void Reset(ushort id, in VehicleHudSnapshot state, double now)
    {
        bool sameVehicle = initialized && id == vehicleId;
        vehicleId = id; seat = state.Seat; gear = PreviousGear = state.Gear; previousTime = now; initialized = true; mode = state.Mode;
        Snap(in state);
        if (!sameVehicle) Opacity = 0;
        GearPulse = 0; GearRoll = 1f; SeatEntry = sameVehicle ? SeatEntry : 0f; readyFlash = 0f; lastCooldown = state.Cooldown;
        for (int i = 0; i < moduleColors.Length; i++)
        {
            moduleColors[i] = TargetModuleColor(in state, i);
            moduleHit[i] = 0f;
            lastHealth[i] = Health(in state, i);
            faultIn[i] = lastHealth[i] < .98f ? 1f : 0f;
        }
        for (int i = 0; i < selectedAmmo.Length; i++) { selectedAmmo[i] = state.Mode == i + 1 ? 1 : 0; ammoPop[i] = 0f; }
    }

    private void Snap(in VehicleHudSnapshot state)
    {
        speed.Reset(MathF.Abs(state.Speed)); rpm.Reset(state.Rpm); fuel.Reset(state.Fuel); hull.Reset(state.Hull);
        reload.Reset(state.Cooldown); elevation.Reset(state.GunElevation);
        for (int i = 0; i < moduleHealth.Length; i++) moduleHealth[i].Reset(Health(in state, i));
    }

    internal void Advance(ushort id, in VehicleHudSnapshot state, double now, bool shown)
    {
        if (!initialized || id != vehicleId || now < previousTime) Reset(id, in state, now);
        double elapsed = now - previousTime;
        previousTime = now;
        if (elapsed > SnapGap) { Snap(in state); elapsed = 0; }
        float dt = (float)elapsed;
        speed.Advance(MathF.Abs(state.Speed), SpeedHz, SpeedDamping, dt);
        rpm.Advance(state.Rpm, RpmHz, RpmDamping, dt);
        fuel.Advance(state.Fuel, FuelHz, 1f, dt);
        hull.Advance(state.Hull, HullHz, 1f, dt);
        bool reloaded = lastCooldown < .995f && state.Cooldown >= .995f;
        if (state.Cooldown < reload.Value - .2f) reload.Reset(state.Cooldown);
        reload.Advance(state.Cooldown, ReloadHz, 1f, dt);
        lastCooldown = state.Cooldown;
        if (reloaded && state.Mode != 0) readyFlash = 1f;
        readyFlash = Decay(readyFlash, ReadyFlashSeconds, dt);
        elevation.Advance(state.GunElevation, ElevationHz, ElevationDamping, dt);
        enginePhase = (enginePhase + dt * MathF.Tau * MathF.Max(0f, rpm.Value) / 60f * 3f) % MathF.Tau;
        if (state.Seat != seat) { seat = state.Seat; SeatEntry = 0f; }
        SeatEntry = MathF.Min(1f, SeatEntry + dt / SeatSeconds);
        Opacity += ((shown ? 1 : 0) - Opacity) * (1 - MathF.Exp(-FadeRate * dt));
        if (state.Gear != gear) { PreviousGear = gear; gear = state.Gear; GearPulse = 1; GearRoll = 0f; }
        GearPulse *= MathF.Exp(-7 * dt);
        GearRoll = MathF.Min(1f, GearRoll + dt / GearRollSeconds);
        float blend = 1 - MathF.Exp(-12 * dt);
        for (int i = 0; i < moduleColors.Length; i++)
        {
            float health = Health(in state, i);
            if (health < lastHealth[i] - .01f) moduleHit[i] = 1f;
            lastHealth[i] = health;
            moduleHit[i] = Decay(moduleHit[i], HitSeconds, dt);
            faultIn[i] = health < .98f ? MathF.Min(1f, faultIn[i] + dt / FaultSlideSeconds) : 0f;
            moduleColors[i] = Color.Lerp(moduleColors[i], TargetModuleColor(in state, i), blend);
            moduleHealth[i].Advance(health, ModuleHz, 1f, dt);
        }
        if (state.Mode != mode) { if (state.Mode is >= 1 and <= 3) ammoPop[state.Mode - 1] = 1f; mode = state.Mode; }
        for (int i = 0; i < selectedAmmo.Length; i++)
        {
            selectedAmmo[i] += ((state.Mode == i + 1 ? 1 : 0) - selectedAmmo[i]) * blend;
            ammoPop[i] = Decay(ammoPop[i], .3f, dt);
        }
    }

    private static float Decay(float value, float seconds, float dt) => MathF.Max(0f, value - dt / seconds);

    private static float Health(in VehicleHudSnapshot state, int slot) => state.HasModules && state.Modules != null ? state.Modules.Health((VehicleModuleId)slot) : 1f;

    internal Color ModuleColor(VehicleModuleId module) => moduleColors[(int)module];
    internal float ModuleHealth(VehicleModuleId module) => Math.Clamp(moduleHealth[(int)module].Value, 0, 1);
    internal float ModuleHit(VehicleModuleId module) => moduleHit[(int)module];
    internal float FaultIn(VehicleModuleId module) => CockpitTokens.EaseOut(faultIn[(int)module]);
    internal float AmmoSelection(int slot) => selectedAmmo[slot];
    internal float AmmoPop(int slot) => ammoPop[slot];

    private static Color TargetModuleColor(in VehicleHudSnapshot state, int slot)
    {
        if (!state.HasModules || state.Modules == null) return Absent;
        float hp = state.Modules.Health((VehicleModuleId)slot);
        return hp >= .75f ? Good : hp >= .25f ? Warn : Bad;
    }
}
