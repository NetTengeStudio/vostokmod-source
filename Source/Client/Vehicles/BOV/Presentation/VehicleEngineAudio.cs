using System;
using System.IO;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct VehicleEngineAudio
{
    private const float Range = 5500f;
    private static readonly System.Collections.Generic.Dictionary<Core.VehicleGeometry, VehicleEngineSoundBank> Banks = new();
    private VehicleEngineSoundBank bank;
    private SoundChannel[] channels;
    private float[] gains;
    private SoundChannel[] engineChannels;
    private float[] engineGains;
    private float rpm, load, servoRate, interiorMix, previousElevation, previousTurretYaw, brakeLevel;
    private bool initialized, starterInside;
    private SoundChannel brakeChannel;
    private SoundChannel starterChannel;
    private SoundChannel tyreSlipChannel;
    private float tyreSlipGain;
    private VehicleIgnitionState previousIgnitionState;
    private VostokVehicleComponent source;
    private float[] previousWheelOffsets;

    internal static void Initialize(Item vehicle, string directory)
    {
        if (GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return;
        GetBank(Core.VehicleGeometry.For(vehicle));
    }
    internal static VehicleEngineSoundBank BankFor(Item vehicle) =>
        GameMain.SoundManager == null || GameMain.SoundManager.Disabled ? null : GetBank(Core.VehicleGeometry.For(vehicle));
    private static VehicleEngineSoundBank GetBank(Core.VehicleGeometry geometry)
    {
        if (Banks.TryGetValue(geometry, out VehicleEngineSoundBank bank)) return bank;
        bank = new VehicleEngineSoundBank(geometry.Audio, geometry.Name == "c4310");
        Banks.Add(geometry, bank);
        return bank;
    }

    private static bool Interior(int loop) => loop is 3 or 6 or 9;

    internal void Update(Item item, in TrackVisualMotion motion, bool occupied, float deltaTime)
    {
        if (item is not { Removed: false, body.Enabled: true } || GameMain.SoundManager == null || GameMain.SoundManager.Disabled)
        { Stop(); return; }
        if (!float.IsFinite(deltaTime) || deltaTime <= 0) return;
        Vector3 listener = GameMain.SoundManager.ListenerPosition;
        Vector2 position = item.WorldPosition;
        if (Screen.Selected is not GameScreen || GameMain.GameSession?.GameMode?.Paused == true ||
            Vector2.DistanceSquared(position, new Vector2(listener.X, listener.Y)) > Range * Range)
        { Stop(); return; }
        bank ??= GetBank(Core.VehicleGeometry.For(item));
        channels ??= new SoundChannel[bank.Loops.Length];
        gains ??= new float[bank.Loops.Length];
        float dt = MathF.Min(deltaTime, .25f);
        source ??= item.GetComponent<VostokVehicleComponent>();
        Core.DrivetrainSpec drivetrain = source != null ? source.Spec.Drivetrain : Core.DrivetrainSpec.Tank;
        bool inside = VehicleCabinAcoustics.InCabin(item);
        float blend = 1f - MathF.Exp(-dt * 8f);
        interiorMix += ((inside ? 1 : 0) - interiorMix) * blend;
        rpm += (MathF.Max(0, motion.EngineRpm) - rpm) * blend;
        load += (Math.Clamp(motion.EngineLoad, 0, 1) - load) * blend;
        float running = Math.Clamp(rpm / drivetrain.IdleRpm, 0, 1);
        float rev = Math.Clamp((rpm - drivetrain.IdleRpm) / MathF.Max(1, drivetrain.RedlineRpm - drivetrain.IdleRpm), 0, 1);
        float high = Smooth(.60f, .95f, rev);
        float low = Smooth(.04f, .38f, rev) * (1f - high);
        float idle = 1f - Smooth(.04f, .38f, rev);
        float clutch = 1;
        if (VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState powertrain)) clutch = powertrain.Clutch;
        else if (Plugin.TryGetVehicleTelemetry(item.ID, out VehicleTelemetry localDrive)) clutch = localDrive.Clutch;
        float coupledGain = .65f + .35f * Math.Clamp(clutch, 0, 1);
        float trackSpeed = MathF.Abs(motion.BeltSpeed);
        float brake = VehiclePresentationChannel.TryGet(item.ID, out var brakeState) ? brakeState.Brake ? 1 : 0 :
            Plugin.TryGetVehicleTelemetry(item.ID, out var brakeTelemetry) ? brakeTelemetry.Brake : 0;
        VehicleAuxiliaryAudio.Brake(ref brakeChannel, ref brakeLevel, item, brake, trackSpeed, dt);
        float rolling = Smooth(.15f, .65f, trackSpeed);
        bool wheeled = source?.Spec.Wheeled != null;
        float track = rolling * Math.Clamp((wheeled ? MathF.Abs(motion.GroundSpeed) : trackSpeed) / 5f, 0, 1) * (motion.ContactCount > 0 ? 1 : wheeled ? 0 : .15f);
        float rough = Math.Clamp(load * .6f + trackSpeed / 20f, 0, 1);
        if (wheeled)
        {
            ReadOnlySpan<float> offsets = motion.WheelOffsets;
            bool first = previousWheelOffsets == null || previousWheelOffsets.Length != offsets.Length;
            if (first) previousWheelOffsets = new float[offsets.Length];
            float squared = 0;
            for (int i = 0; i < offsets.Length; i++)
            {
                float speed = first ? 0 : (offsets[i] - previousWheelOffsets[i]) * item.Scale / (100 * dt);
                squared += speed * speed;
                previousWheelOffsets[i] = offsets[i];
            }
            rough = offsets.Length == 0 ? 0 : Math.Clamp(MathF.Sqrt(squared / offsets.Length), 0, 1);
        }
        float elevationRate = initialized ? MathF.Abs(motion.GunElevation - previousElevation) / dt : 0;
        previousElevation = motion.GunElevation;
        float turretYaw = source?.Tactical.TurretYaw ?? 0;
        float traverseRate = initialized ? MathHelper.WrapAngle(turretYaw - previousTurretYaw) / dt : 0;
        previousTurretYaw = turretYaw;
        float driveRate = MathF.Sqrt(elevationRate * elevationRate + traverseRate * traverseRate);
        servoRate += (MathF.Min(.6f, driveRate) - servoRate) * (1f - MathF.Exp(-dt * 14f));
        float servo = Smooth(.002f, .10f, servoRate);
        SoundOrigin cabin = VehicleCabinAcoustics.Inside(item);
        if (bank.EngineBands.Length != 0) UpdateEngine(item, in motion, dt);
        if (bank.TyreSlip != null)
        {
            float slip = 0;
            if (wheeled)
            {
                for (int axle = 0; axle < WheelDriveline.Axles; axle++)
                    if ((motion.ContactMask & (1 << axle)) != 0) slip = MathF.Max(slip, MathF.Abs(motion.WheelSpeed(axle) - motion.GroundSpeed));
            }
            else if (motion.ContactCount > 0) slip = MathF.Abs(motion.BeltSpeed - motion.GroundSpeed);
            float target = Smooth(.2f, 3f, slip) * .32f * VehicleClientSettings.EnvironmentVolume;
            tyreSlipGain += (target - tyreSlipGain) * (1 - MathF.Exp(-dt * 12));
            if (tyreSlipGain < .001f && target == 0) VehicleVoicePool.Stop(ref tyreSlipChannel);
            else if (VehicleVoicePool.Sustain(ref tyreSlipChannel, bank.TyreSlip, position, tyreSlipGain, bank.TyreSlipRange, 1, VoicePriority.Detail, SoundOrigin.Open))
                VehicleCabinAcoustics.Apply(tyreSlipChannel, tyreSlipGain, SoundOrigin.Open);
        }
        UpdateLoop(0, position, idle * .48f * running, Math.Clamp(rpm / (drivetrain.IdleRpm), .75f, 1.3f), in cabin, dt);
        UpdateLoop(1, position, low * (.30f + .26f * load) * running * coupledGain,
            Math.Clamp(rpm / drivetrain.PeakTorqueRpm, .72f, 1.35f), in cabin, dt);
        UpdateLoop(2, position, high * (.26f + .24f * load) * running * coupledGain,
            Math.Clamp(rpm / (drivetrain.RedlineRpm * .92f), .78f, 1.16f), in cabin, dt);
        if (source?.Interaction.Cabin is { } cab)
        {
            Vector2 dash = VehiclePoseSockets.World(item, VehiclePoseSockets.Transform(item, new Vector3(-648, 247, 0), false));
            bool seated = VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item ride, out int station) && ride == item && station < 2;
            UpdateLoop(3, dash, cab.Fan ? seated ? .20f : .07f : 0f, .98f, in cabin, dt);
            UpdateLoop(7, dash, cab.Honking ? .76f : 0f, 1, in cabin, dt);
        }
        else
        {
            UpdateLoop(3, position, interiorMix * (1 - idle) * (.24f + .22f * rev + .15f * load) * running,
                Math.Clamp(rpm / drivetrain.PeakTorqueRpm, .5f, 1.5f), in cabin, dt);
            UpdateLoop(7, position, track * (.012f + interiorMix * .025f),
                Math.Clamp(.6f + trackSpeed * .035f, .6f, 1.35f), in cabin, dt);
        }
        UpdateLoop(9, position, interiorMix * idle * .42f * running,
            Math.Clamp(rpm / drivetrain.IdleRpm, .85f, 1.15f), in cabin, dt);
        UpdateLoop(4, position, track * (1f - rough) * .32f, Math.Clamp(.65f + trackSpeed * .035f, .65f, 1.3f), in cabin, dt);
        UpdateLoop(5, position, (wheeled ? motion.ContactCount > 0 ? 1 : 0 : track) * rough * .28f,
            wheeled ? 1 : Math.Clamp(.65f + trackSpeed * .035f, .65f, 1.3f), in cabin, dt);
        Vector2 breech = Core.VehicleGeometry.For(item).Gun.WorldMountPivot(position, item.body.Rotation, item.body.Dir, item.Scale);
        UpdateLoop(6, breech, (source?.TurretDetached == true ? 0 : servo) * (.10f + interiorMix * .22f), .94f + servo * .10f, in cabin, dt);
        bool burning = VehicleMotionChannel.IsBurning(item) && !item.InWater;
        UpdateLoop(8, position, burning ? .32f : 0, 1f, in cabin, dt);
        UpdateIgnition(item, source?.Ignition, bank, position, inside, in cabin);
        initialized = true;
    }

    internal void UpdateIgnition(Item item, VehicleIgnition ignition, VehicleEngineSoundBank sounds,
        Vector2 position, bool inside, in SoundOrigin cabin)
    {
        bool truck = ignition?.Manual == true;
        VehicleIgnitionState ignitionState = truck ? VehicleIgnitionChannel.Presentation(item, ignition) :
            ignition?.State ?? VehicleIgnitionState.Off;
        if (previousIgnitionState == VehicleIgnitionState.Running && ignition?.State == VehicleIgnitionState.Off && sounds.OneShot("shutdown") is { } shutdown)
            VehicleVoicePool.Play(shutdown, position, .65f * VehicleClientSettings.EngineVolume, Range, 1,
                VoicePriority.Detail, SoundOrigin.Open);
        float gain = .9f * VehicleClientSettings.EngineVolume;
        if (truck && ignitionState == VehicleIgnitionState.Starting)
        {
            if (previousIgnitionState != VehicleIgnitionState.Starting) VehicleVoicePool.Stop(ref starterChannel);
            starterInside = false;
            VehicleVoicePool.Sustain(ref starterChannel, sounds.Crank, position, gain, Range, 1f, VoicePriority.Impact, SoundOrigin.Open);
        }
        else if (ignitionState != previousIgnitionState)
        {
            if (ignitionState != VehicleIgnitionState.Running || truck) VehicleVoicePool.Stop(ref starterChannel);
            if (ignitionState == VehicleIgnitionState.Starting ||
                truck && previousIgnitionState == VehicleIgnitionState.Starting && ignitionState == VehicleIgnitionState.Running)
            {
                starterInside = !truck && inside && sounds.StartInterior != null;
                Sound sound = starterInside ? sounds.StartInterior : sounds.StartExterior ?? sounds.StartInterior;
                starterChannel = VehicleVoicePool.Play(sound, position, gain, Range, 1f,
                    VoicePriority.Impact, starterInside ? cabin : SoundOrigin.Open);
            }
        }
        if (starterChannel?.IsPlaying == true)
        {
            starterChannel.Position = new Vector3(position, 0);
            VehicleCabinAcoustics.Apply(starterChannel, gain, starterInside ? cabin : SoundOrigin.Open);
        }
        else VehicleVoicePool.Stop(ref starterChannel);
        previousIgnitionState = ignitionState;
    }

    private void UpdateLoop(int index, Vector2 position, float targetGain, float pitch, in SoundOrigin cabin, float dt)
    {
        targetGain *= index is 4 or 5 or 8 ? VehicleClientSettings.EnvironmentVolume : VehicleClientSettings.EngineVolume;
        ref SoundChannel channel = ref channels[index];
        ref float gain = ref gains[index];
        gain += (targetGain - gain) * (1f - MathF.Exp(-dt * (targetGain > gain ? 12f : 7f)));
        Sound sound = bank.Loops[index] ?? (index == 9 ? bank.Loops[0] : null);
        if (sound == null || targetGain == 0 && (gain < .001f || index == 7 && source?.Interaction.Cabin != null))
        { VehicleVoicePool.Stop(ref channel); return; }
        SoundOrigin origin = Interior(index) ? cabin : SoundOrigin.Open;
        float radius = index == 3 && source?.Interaction.Cabin != null ? 680 : Range;
        if (!VehicleVoicePool.Sustain(ref channel, sound, position, gain, radius, pitch, VoicePriority.Impact, in origin)) return;
        channel.Position = new Vector3(position, 0);
        VehicleCabinAcoustics.Apply(channel, gain, Interior(index) ? cabin : SoundOrigin.Open);
        channel.FrequencyMultiplier = pitch;
    }

    private void UpdateEngine(Item item, in TrackVisualMotion motion, float dt)
    {
        int count = bank.EngineBands.Length;
        engineChannels ??= new SoundChannel[count * 2]; engineGains ??= new float[count * 2];
        float engineRpm = source?.Ignition is { Manual: true, State: not VehicleIgnitionState.Running } ? 0 : motion.EngineRpm;
        EngineBlend mix = EngineSoundscape.Evaluate(bank.EngineBands, engineRpm, WheelDriveline.Fuel(motion.Powertrain),
            WheelDriveline.Load(motion.Powertrain), source?.Modules.Health(VehicleModuleId.Engine) ?? 1);
        Vector2 engine = source?.EngineDamageEmitter ?? Vector2.Zero;
        Vector2 rear = new(MathF.Cos(item.body.Rotation) * item.body.Dir, MathF.Sin(item.body.Rotation) * item.body.Dir);
        Vector2 up = new(-MathF.Sin(item.body.Rotation), MathF.Cos(item.body.Rotation));
        Vector2 point = item.WorldPosition + (rear * (engine.X * (source?.Steering.Projection ?? 1)) + up * engine.Y) * item.Scale;
        Vector3 listener = GameMain.SoundManager.ListenerPosition;
        Vector2 direction = new Vector2(listener.X, listener.Y) - point;
        float doppler = 1;
        if (!VehicleCabinAcoustics.InCabin(item) && direction.LengthSquared() > 1)
        {
            direction.Normalize();
            Vector2 velocity = item.body.FarseerBody.GetLinearVelocityFromWorldPoint(ConvertUnits.ToSimUnits(point) - (item.Submarine?.SimPosition ?? Vector2.Zero)) + (item.Submarine?.Velocity ?? Vector2.Zero);
            doppler = VehicleAcoustics.DopplerMetres(Vector2.Dot(velocity, direction), Vector2.Dot(VehicleCabinAcoustics.ListenerVelocity, direction), VehicleAir.SoundSpeedReal(VehicleFireSupport.Air.TemperatureC));
        }
        float attack = 1 - MathF.Exp(-dt * 20);
        for (int band = 0; band < count; band++)
        {
            float weight = mix.Gain(band) * bank.EngineBands[band].Gain * VehicleClientSettings.EngineVolume;
            float pitch = Math.Clamp(motion.EngineRpm / bank.EngineBands[band].Rpm * doppler, SoundChannel.MinFrequencyMultiplier, SoundChannel.MaxFrequencyMultiplier);
            for (int layer = 0; layer < 2; layer++)
            {
                int slot = band * 2 + layer;
                float target = weight * (layer == 0 ? mix.Tonal : mix.Texture);
                ref float gain = ref engineGains[slot]; gain += (target - gain) * attack;
                ref SoundChannel voice = ref engineChannels[slot];
                if (gain < .001f && target == 0) { VehicleVoicePool.Stop(ref voice); continue; }
                Sound sound = layer == 0 ? bank.EngineTonal[band] : bank.EngineTexture[band];
                if (VehicleVoicePool.Sustain(ref voice, sound, point, gain, Range, pitch, VoicePriority.Impact, SoundOrigin.Open))
                {
                    voice.Position = new Vector3(point, 0);
                    voice.FrequencyMultiplier = pitch;
                    VehicleCabinAcoustics.Apply(voice, gain, SoundOrigin.Open);
                }
            }
        }
    }

    internal void Stop()
    {
        if (channels != null) for (int i = 0; i < channels.Length; i++) VehicleVoicePool.Stop(ref channels[i]);
        if (gains != null) Array.Clear(gains);
        if (engineChannels != null) for (int i = 0; i < engineChannels.Length; i++) VehicleVoicePool.Stop(ref engineChannels[i]);
        if (engineGains != null) Array.Clear(engineGains);
        VehicleVoicePool.Stop(ref brakeChannel); brakeLevel = 0;
        VehicleVoicePool.Stop(ref starterChannel); starterChannel = null;
        VehicleVoicePool.Stop(ref tyreSlipChannel); tyreSlipGain = 0;
        previousIgnitionState = VehicleIgnitionState.Off;
        initialized = false; servoRate = interiorMix = rpm = load = 0;
    }

    internal static void Dispose()
    {
        foreach (VehicleEngineSoundBank bank in Banks.Values) bank.Dispose();
        Banks.Clear();
    }

    private static float Smooth(float low, float high, float value)
    { float t = Math.Clamp((value - low) / (high - low), 0, 1); return t * t * (3f - 2f * t); }
}
