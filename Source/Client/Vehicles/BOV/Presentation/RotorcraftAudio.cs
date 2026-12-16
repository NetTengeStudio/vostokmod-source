using System;
using System.Collections.Generic;
using System.IO;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal sealed class RotorcraftSoundBank : IDisposable
{
    private static readonly string[] LayerFiles =
    [
        "rotor", "rotor_slap", "rotor_far", "rotor_distant", "rotor_cockpit", "turbine_idle", "turbine_low", "turbine_full",
        "turbine_idle_interior", "turbine_low_interior", "turbine_full_interior", "gearbox", "apu", "wind", "wind_fast", "vibration",
        "buffet", "rotor_damage", "turbine_damage"
    ];
    internal readonly Sound[] Layers = new Sound[LayerFiles.Length];
    internal readonly Sound Start, StartInterior, Stop, StopInterior, Touchdown, Gear, WarnRotor, WarnCritical, WarnGear, WarnMissile, WarnLaser;

    internal RotorcraftSoundBank(string directory)
    {
        try
        {
            for (int i = 0; i < Layers.Length; i++) Layers[i] = Load(directory, LayerFiles[i]);
            Start = Load(directory, "start"); StartInterior = Load(directory, "start_interior");
            Stop = Load(directory, "stop"); StopInterior = Load(directory, "stop_interior");
            Touchdown = Load(directory, "touchdown"); Gear = Load(directory, "gear");
            WarnRotor = Load(directory, "warn_rotor"); WarnCritical = Load(directory, "warn_critical"); WarnGear = Load(directory, "warn_gear");
            WarnMissile = Load(directory, "warn_missile"); WarnLaser = Load(directory, "warn_laser");
        }
        catch { Dispose(); throw; }
    }

    private static Sound Load(string directory, string name)
    {
        string path = Path.Combine(directory, name + ".ogg");
        if (!File.Exists(path)) throw new FileNotFoundException("Rotorcraft audio resource is missing", path);
        return GameMain.SoundManager.LoadSound(path);
    }

    public void Dispose()
    {
        foreach (Sound sound in Layers) sound?.Dispose();
        foreach (Sound sound in new[] { Start, StartInterior, Stop, StopInterior, Touchdown, Gear, WarnRotor, WarnCritical, WarnGear, WarnMissile, WarnLaser })
            sound?.Dispose();
    }
}

internal struct RotorcraftAudio
{
    private const float AudibleRange = 45000f, TouchdownSpeed = .8f;
    private static readonly Dictionary<VehicleGeometry, RotorcraftSoundBank> Banks = new();
    private SoundChannel[] channels;
    private float[] gains;
    private float interior;
    private TurboshaftMode mode0, mode1;
    private bool gearMoving, initialized;
    private GearEventTracker gearEvents;

    internal static RotorcraftSoundBank BankFor(Item vehicle)
    {
        if (GameMain.SoundManager is not { Disabled: false }) return null;
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        if (geometry.RotorAudioDirectory == null) return null;
        if (!Banks.TryGetValue(geometry, out RotorcraftSoundBank bank)) Banks.Add(geometry, bank = new RotorcraftSoundBank(geometry.RotorAudioDirectory));
        return bank;
    }

    internal void Update(Item item, RotorcraftRuntime runtime, VehicleModuleState modules, float deltaTime, float presentationGain)
    {
        if (runtime == null || runtime.Lifecycle.Asleep || item?.body is not { Enabled: true } || GameMain.SoundManager is not { Disabled: false } manager ||
            Screen.Selected is not GameScreen || GameMain.GameSession?.GameMode?.Paused == true || !(deltaTime > 0f)) { Stop(); return; }
        Vector2 listener = new(manager.ListenerPosition.X, manager.ListenerPosition.Y), position = item.WorldPosition;
        float distance = Vector2.Distance(listener, position);
        if (distance > AudibleRange) { Stop(); return; }
        RotorcraftSoundBank bank = BankFor(item);
        if (bank == null) return;
        channels ??= new SoundChannel[RotorcraftSoundscape.Layers];
        gains ??= new float[RotorcraftSoundscape.Layers];
        float dt = MathF.Min(deltaTime, .25f);
        bool inside = VehicleCabinAcoustics.InCabin(item);
        interior += ((inside ? 1f : 0f) - interior) * (1f - MathF.Exp(-dt * 8f));
        Vector2 velocity = item.body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero);
        ref readonly RotorcraftState state = ref runtime.State;
        RotorcraftSpec spec = runtime.Spec;
        float weight = item.body.FarseerBody.Mass * RotorcraftFlightModel.Gravity;
        SoundscapeInput input = new()
        {
            RotorShare = state.Power.RotorSpeed / spec.Rotor.NominalSpeed,
            GasGenerator = state.Power.Engine0.GasGenerator,
            SecondGasGenerator = state.Power.Engine1.GasGenerator,
            IdleGasGenerator = spec.Engines.IdleGasGenerator,
            Running = state.Power.Engine0.Mode is TurboshaftMode.Running or TurboshaftMode.LightOff ? 1f : 0f,
            SecondRunning = state.Power.Engine1.Mode is TurboshaftMode.Running or TurboshaftMode.LightOff ? 1f : 0f,
            Auxiliary = state.Power.AuxiliaryRunning ? state.Power.Auxiliary : 0f,
            ThrustShare = state.Flow.Thrust / MathF.Max(1f, weight),
            Airspeed = runtime.Report.Airspeed,
            Descent = -velocity.Y / runtime.WorldScale,
            VortexRing = state.Flow.VortexRing,
            Stall = state.Flow.StallFraction,
            Blade = runtime.Report.Vibration.X,
            Imbalance = runtime.Report.Vibration.Y,
            Buffet = runtime.Report.Vibration.Z,
            RotorHealth = MathF.Min(modules?.Health(VehicleModuleId.UpperRotor) ?? 1f, modules?.Health(VehicleModuleId.LowerRotor) ?? 1f),
            Blades = ((modules?.Health(VehicleModuleId.UpperRotor) ?? 1f) > 0f ? .5f : 0f) + ((modules?.Health(VehicleModuleId.LowerRotor) ?? 1f) > 0f ? .5f : 0f),
            EngineHealth = modules?.Health(VehicleModuleId.Engine) ?? 1f,
            SecondEngineHealth = modules?.Health(VehicleModuleId.SecondEngine) ?? 1f,
            RealDistance = distance / 100f / VehicleWorldScale.Range,
            Interior = interior
        };
        Span<float> target = stackalloc float[RotorcraftSoundscape.Layers];
        Span<float> pitch = stackalloc float[RotorcraftSoundscape.Layers];
        RotorcraftSoundscape.Mix(in input, target, pitch);
        Vector2 toListener = distance > 1f ? (listener - position) / distance : Vector2.Zero;
        float doppler = inside ? 1f : RotorcraftSoundscape.Doppler(Vector2.Dot(velocity, toListener) / runtime.WorldScale, Vector2.Dot(VehicleCabinAcoustics.ListenerVelocity, toListener) / runtime.WorldScale);
        SoundOrigin cabin = VehicleCabinAcoustics.Inside(item);
        for (int i = 0; i < RotorcraftSoundscape.Layers; i++)
        {
            RotorLayer layer = (RotorLayer)i;
            bool inner = RotorcraftSoundscape.Interior(layer);
            float volume = layer is RotorLayer.Wind or RotorLayer.WindFast ? VehicleClientSettings.EnvironmentVolume : VehicleClientSettings.EngineVolume;
            float layerGain = target[i] * volume;
            float rate = RotorcraftSoundscape.Playback(pitch[i], inner ? 1f : doppler, ref layerGain);
            UpdateLayer(i, bank.Layers[ResourceIndex(i)], position, layerGain, rate, RotorcraftSoundscape.Range(layer),
                inner ? cabin : SoundOrigin.Open, dt, presentationGain);
        }
        Events(item, runtime, bank, position, inside, cabin, modules, dt);
        initialized = true;
    }

    private static int ResourceIndex(int layer) => layer >= (int)RotorLayer.SecondIdle ?
        layer == (int)RotorLayer.SecondDamage ? (int)RotorLayer.TurbineDamage : layer - (int)RotorLayer.SecondIdle + (int)RotorLayer.TurbineIdle : layer;

    private void Events(Item item, RotorcraftRuntime runtime, RotorcraftSoundBank bank, Vector2 position, bool inside, in SoundOrigin cabin,
        VehicleModuleState modules, float dt)
    {
        ref readonly RotorcraftPowertrain power = ref runtime.State.Power;
        SoundOrigin origin = inside ? cabin : SoundOrigin.Open;
        if (initialized)
        {
            EngineEvent(mode0, power.Engine0.Mode, bank, position, inside, in origin);
            EngineEvent(mode1, power.Engine1.Mode, bank, position, inside, in origin);
        }
        GearObservation gear = gearEvents.Observe(runtime.Spec.Gear, in runtime.State.Gear);
        if (initialized) GearSounds(item, runtime, bank, in gear, in origin);
        gearMoving = gear.Moving != 0;
        mode0 = power.Engine0.Mode; mode1 = power.Engine1.Mode;
    }

    private void GearSounds(Item item, RotorcraftRuntime runtime, RotorcraftSoundBank bank, in GearObservation gear, in SoundOrigin origin)
    {
        if (gear.Moving != 0 && !gearMoving)
            VehicleVoicePool.Play(bank.Gear, item.WorldPosition, .8f * MathF.Max(.3f, gear.Pressure) * VehicleClientSettings.EngineVolume, 4000f, .85f + .15f * gear.Pressure, VoicePriority.Detail, in origin);
        if (!gear.Any || item.body?.FarseerBody is not { } body) return;
        float sink = MathF.Max(0f, -body.LinearVelocity.Y);
        GearLeg[] legs = runtime.Spec.Gear;
        for (int i = 0; i < legs.Length; i++)
        {
            byte bit = (byte)(1 << i);
            if (((gear.Touchdown | gear.Locked | gear.Burst | gear.Broken | gear.Jammed) & bit) == 0) continue;
            Vector2 at = Physics.VehiclePoseSockets.Airframe(item, runtime, body, GearEventTracker.WheelBody(legs[i], runtime.State.Gear.Legs[i]));
            if ((gear.Touchdown & bit) != 0 && sink > TouchdownSpeed * .5f)
                VehicleVoicePool.Play(bank.Touchdown, at, Math.Clamp(sink / 4f, .2f, 1.2f) * legs[i].Strut.StaticLoad / MaximumLegLoad(legs) * VehicleClientSettings.EngineVolume,
                    6000f, .9f + .2f * (legs[i].Tyre.Radius < .25f ? 1f : 0f), VoicePriority.Impact, in origin);
            if ((gear.Locked & bit) != 0) VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.Hatch, "hatch", item, at, .5f, in origin);
            if ((gear.Burst & bit) != 0) VehicleImpactAudio.PlayPop(at, .7f);
            if ((gear.Broken & bit) != 0) VehicleImpactAudio.Play(at, VehicleCosmeticEventKind.Ram, 200, item);
            if ((gear.Jammed & bit) != 0) VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.ShiftDown, "shiftDown", item, at, .8f, in origin);
        }
    }

    private static float MaximumLegLoad(GearLeg[] legs)
    {
        float maximum = 1f;
        foreach (GearLeg leg in legs) maximum = MathF.Max(maximum, leg.Strut.StaticLoad);
        return maximum;
    }

    private static readonly float[] CueSeconds = [0f, 1.53f, 1.91f, .71f, 3.32f, 4.48f];
    private static readonly float[] CueLoudness = [0f, -10.9f, -12.4f, -15.9f, -15.3f, -14.6f];
    private const float CueReferenceLufs = -16f;

    internal static float CueDuration(Cockpit.AlertCue cue) => CueSeconds[(int)cue];

    internal static void PlayCue(Item item, Cockpit.AlertCue cue)
    {
        if (cue == Cockpit.AlertCue.None || item == null || BankFor(item) is not { } bank) return;
        Sound sound = cue switch
        {
            Cockpit.AlertCue.Critical => bank.WarnCritical, Cockpit.AlertCue.Rotor => bank.WarnRotor, Cockpit.AlertCue.Gear => bank.WarnGear,
            Cockpit.AlertCue.Missile => bank.WarnMissile, _ => bank.WarnLaser
        };
        float gain = MathF.Pow(10f, (CueReferenceLufs - CueLoudness[(int)cue]) / 20f);
        SoundOrigin cabin = VehicleCabinAcoustics.Inside(item);
        VehicleVoicePool.Play(sound, item.WorldPosition, gain * VehicleClientSettings.EngineVolume, 3000f, 1f, VoicePriority.Impact, in cabin);
    }

    private static void EngineEvent(TurboshaftMode before, TurboshaftMode now, RotorcraftSoundBank bank, Vector2 position, bool inside, in SoundOrigin origin)
    {
        if (before == now) return;
        Sound sound = now == TurboshaftMode.Cranking ? (inside ? bank.StartInterior : bank.Start) :
            now is TurboshaftMode.Stopping or TurboshaftMode.Failed && before == TurboshaftMode.Running ? (inside ? bank.StopInterior : bank.Stop) : null;
        if (sound != null) VehicleVoicePool.Play(sound, position, .9f * VehicleClientSettings.EngineVolume, 9000f, 1f, VoicePriority.Impact, in origin);
    }

    // Smooth exponential -60 dB (0.001) audio tails: never hard-cut channels on presentationGain drop.
    private const float Minus60DbGain = 0.001f;

    private void UpdateLayer(int index, Sound sound, Vector2 position, float targetGain, float pitch, float range, in SoundOrigin origin, float dt, float presentationGain)
    {
        ref SoundChannel channel = ref channels[index];
        ref float gain = ref gains[index];
        float desired = MathF.Max(0f, targetGain * MathF.Max(0f, presentationGain));
        // Exponential attack (10 s^-1) and smooth -60 dB decay (~5.5 s^-1 -> 1.25s to -60dB, zero clicks)
        float rate = desired > gain ? 10f : 5.5f;
        gain += (desired - gain) * (1f - MathF.Exp(-dt * rate));
        if (sound == null || (gain < Minus60DbGain && desired < Minus60DbGain))
        {
            gain = 0f;
            VehicleVoicePool.Stop(ref channel);
            return;
        }
        if (!VehicleVoicePool.Sustain(ref channel, sound, position, gain, range, pitch, VoicePriority.Impact, in origin)) return;
        channel.Position = new Vector3(position, 0);
        VehicleCabinAcoustics.Apply(channel, gain, in origin);
        channel.FrequencyMultiplier = pitch;
    }

    internal void Stop()
    {
        if (channels != null) for (int i = 0; i < channels.Length; i++) VehicleVoicePool.Stop(ref channels[i]);
        if (gains != null) Array.Clear(gains);
        initialized = false; interior = 0;
    }

    internal static void Dispose()
    {
        foreach (RotorcraftSoundBank bank in Banks.Values) bank.Dispose();
        Banks.Clear();
    }
}
