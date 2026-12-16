using System;
using System.IO;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleAuxiliaryAudio
{
    private static Sound radio;

    internal static void Initialize()
    {
        if (radio != null || GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return;
        string path = Path.GetFullPath(Path.Combine("Content", "Sounds", "UI", "RadioMsg.ogg"));
        if (File.Exists(path)) radio = GameMain.SoundManager.LoadSound(path);
    }

    internal static void PlayRadio(Item owner, float gain) =>
        VehicleVoicePool.Play(radio, owner.WorldPosition, gain * VehicleClientSettings.RadioVolume, 1200, 1, VoicePriority.Impact, VehicleCabinAcoustics.Inside(owner));

    private static VoicePriority PriorityOf(string slot) => slot switch
    {
        "shot" or "shotFar" => VoicePriority.Explosion,
        "shotInterior" or "commander" or "commanderInterior" or "coaxial" or "coaxialInterior" or "automatic" or "automaticInterior" => VoicePriority.Weapon,
        _ => VoicePriority.Detail
    };

    internal static bool HasSlot(Item owner, string slot) => owner != null && VehicleEngineAudio.BankFor(owner)?.HasOneShot(slot) == true;

    internal static SoundChannel PlaySlot(string slot, Item owner, Vector2 position, float gain, float range, in SoundOrigin origin, float volume = -1)
    {
        if (owner == null || VehicleEngineAudio.BankFor(owner) is not { } bank || bank.OneShot(slot) is not { } sound) return null;
        return VehicleVoicePool.Play(sound, position, gain * (volume < 0 ? VehicleClientSettings.WeaponVolume : volume), range, 1, PriorityOf(slot), in origin);
    }

    internal static void Brake(ref SoundChannel channel, ref float level, Item item, float effort, float speed, float dt)
    {
        if (VehicleEngineAudio.BankFor(item)?.OneShot("brake") is not { } squeal) return;
        if (item.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled != null)
        {
            if (level >= .25f && effort < .1f)
            {
                VehicleVoicePool.Stop(ref channel);
                channel = VehicleVoicePool.Play(squeal, item.WorldPosition, .5f * VehicleClientSettings.EngineVolume, 1800, 1,
                    VoicePriority.Detail, SoundOrigin.Open);
            }
            level = effort;
            return;
        }
        float target = effort * Math.Clamp(speed / 5, 0, 1) * .55f * VehicleClientSettings.EngineVolume;
        level += (target - level) * (1 - MathF.Exp(-MathF.Min(dt, .1f) * 10));
        if ((channel == null || !channel.IsPlaying) && target < .002f) { VehicleVoicePool.Stop(ref channel); return; }
        if (!VehicleVoicePool.Sustain(ref channel, squeal, item.WorldPosition, MathF.Max(level, target), 5500, 1, VoicePriority.Detail, in SoundOrigin.Open)) return;
        channel.Position = new Vector3(item.WorldPosition, 0);
        VehicleCabinAcoustics.Apply(channel, level, in SoundOrigin.Open);
        channel.FrequencyMultiplier = Math.Clamp(.8f + speed * .025f, .8f, 1.2f);
        if (level < .001f && target == 0) VehicleVoicePool.Stop(ref channel);
    }

    internal static void Reset() => VehicleVoicePool.Reset();

    internal static void Dispose() { Reset(); radio?.Dispose(); radio = null; }
}

internal struct VehicleMechanismAudio
{
    private const float Range = 2400f;
    private WeaponCycleObserver cycle;
    private bool initialized, hatchOpen, machineGunReloading;
    private sbyte gear;
    private SoundChannel cycleChannel;
    private VostokVehicleWeaponComponent weapon;

    internal void Update(Item item, VostokVehicleComponent tracked, in TrackVisualMotion motion)
    {
        if (tracked == null) return;
        VehicleTacticalState s = tracked.Tactical;
        weapon ??= item.GetComponent<VostokVehicleWeaponComponent>();
        float progress;
        byte stamp;
        if (VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState state)) { progress = state.CooldownProgress; stamp = state.CycleStamp; }
        else { progress = Plugin.GetLocalWeaponCooldownProgress(item.ID); stamp = weapon?.CycleStamp ?? 0; }
        WeaponCycleCue cue = cycle.Observe(stamp, progress, out WeaponCycleKind kind);
        bool reloading = s.MachineGunReload > 0;
        if (!initialized)
        {
            initialized = true; hatchOpen = s.HatchOpen; machineGunReloading = reloading; gear = motion.Gear;
            return;
        }
        Vector2 breech = Core.VehicleGeometry.For(item).Gun.WorldMountPivot(item.WorldPosition, item.body.Rotation, item.body.Dir, item.Scale);
        SoundOrigin turret = VehicleCabinAcoustics.Inside(item);
        if (cue == WeaponCycleCue.Started)
        {
            cycleChannel = kind switch
            {
                WeaponCycleKind.AmmoSwitch => VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.WeaponAmmoSwitch, "ammoSwitch", item, breech, 1f, in turret),
                WeaponCycleKind.ReserveFeed => VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.WeaponReserveFeed, "reserveFeed", item, breech, 1f, in turret),
                _ => VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.WeaponReload, "loader", item, breech, 1f, in turret)
            };
        }
        else if (cue == WeaponCycleCue.Completed && kind != WeaponCycleKind.ReserveFeed)
            VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.WeaponReady, "reloadComplete", item, breech, 1f, in turret);
        if (cycleChannel != null)
        {
            if (cycleChannel.IsPlaying) cycleChannel.Position = new Vector3(breech, 0);
            else cycleChannel = null;
        }
        SoundOrigin roof = new(item.ID, 1f);
        if (hatchOpen != s.HatchOpen)
            VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.Hatch, "hatch", item, VehiclePoseSockets.HatchWorld(item, 2), .55f, in roof);
        if (reloading && !machineGunReloading)
            VehicleImpactAudio.PlayMechanism(VehicleImpactAudio.MachineGunReload, "machineGunReload", item, VehiclePoseSockets.HatchWorld(item, 2), 1f, in roof);
        if (motion.Gear != gear && motion.Gear * gear > 0)
            VehicleImpactAudio.PlayMechanism(Math.Abs(motion.Gear) > Math.Abs(gear) ? VehicleImpactAudio.ShiftUp : VehicleImpactAudio.ShiftDown, Math.Abs(motion.Gear) > Math.Abs(gear) ? "shiftUp" : "shiftDown",
                item, item.WorldPosition, 1f, in turret);
        hatchOpen = s.HatchOpen; machineGunReloading = reloading; gear = motion.Gear;
    }

    internal void Stop()
    {
        VehicleVoicePool.Stop(ref cycleChannel);
        this = default;
    }
}
