using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleBulletAudio
{
    private enum Kind
    {
        RifleShot, RifleShotInterior, HeavyShot, HeavyShotInterior, AutocannonShot, AutocannonShotInterior,
        HitMetal, HitMetalInterior, HitEarth, HitFlesh, Ricochet, Crack, Count
    }
    private struct Bank { internal Sound[] Sounds; internal float Gain, Range, MinimumPitch, MaximumPitch; }

    private static readonly Bank[] Banks = new Bank[(int)Kind.Count];
    private static uint variant = 0x2f6e2b1d;
    private static bool attempted;

    internal static void Initialize(string directory)
    {
        if (attempted || GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return;
        attempted = true;
        try
        {
            using XmlReader reader = XmlReader.Create(Path.Combine(directory, "Data", "BulletAudio.xml"),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            XElement root = XElement.Load(reader);
            if (root.Name != "VehicleBulletAudio" || (string)root.Attribute("version") != "1")
                throw new InvalidDataException("unsupported bullet audio version");
            string prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (XElement element in root.Elements("Bank"))
            {
                if (!Enum.TryParse((string)element.Attribute("kind"), false, out Kind kind) || kind == Kind.Count || Banks[(int)kind].Sounds != null)
                    throw new InvalidDataException("invalid/duplicate bank " + (string)element.Attribute("kind"));
                ref Bank bank = ref Banks[(int)kind];
                bank.Gain = Number(element, "gain", 0, 3); bank.Range = Number(element, "rangeDisplay", 1, 20000);
                bank.MinimumPitch = Number(element, "pitchMin", .5f, 2); bank.MaximumPitch = Number(element, "pitchMax", bank.MinimumPitch, 2);
                var loaded = new List<Sound>();
                foreach (XElement sound in element.Elements("Sound"))
                {
                    string path = Path.GetFullPath(Path.Combine(directory, (string)sound.Attribute("file") ?? ""));
                    if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                        throw new InvalidDataException("invalid sound path " + (string)sound.Attribute("file"));
                    loaded.Add(GameMain.SoundManager.LoadSound(path));
                }
                if (loaded.Count < 1 || loaded.Count > 8) throw new InvalidDataException("bullet audio bank must contain 1..8 sounds");
                bank.Sounds = loaded.ToArray();
            }
        }
        catch (Exception error)
        {
            DisposeBanks();
            Vostok.Core.ModLog.Error("BOV: BulletAudio.xml could not be loaded. " + error.Message);
        }
    }

    private static float Number(XElement e, string attribute, float min, float max)
    {
        if (!float.TryParse((string)e.Attribute(attribute), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value) || value < min || value > max) throw new InvalidDataException("invalid " + attribute);
        return value;
    }

    private static uint Next() { variant ^= variant << 13; variant ^= variant >> 17; variant ^= variant << 5; return variant; }

    private static bool Inside(Item vehicle) =>
        VehicleCabinAcoustics.InCabin(vehicle);

    private static Kind ShotKind(VehicleBulletClass kind, bool interior) => (Kind)((int)kind * 2 + (interior ? 1 : 0));

    private static float Pitch(in Bank bank, uint v) => MathHelper.Lerp(bank.MinimumPitch, bank.MaximumPitch, (v & 255) / 255f);

    private const int VoicesPerGun = 3;

    private static void Play(Sound sound, float range, Vector2 position, float gain, float pitch, VoicePriority priority, in SoundOrigin origin,
        uint emitter = 0) =>
        VehicleVoicePool.Play(sound, position, gain, range, pitch, priority, in origin, emitter, emitter == 0 ? 0 : VoicesPerGun);

    private static uint Emitter(Item vehicle, string station) => (uint)vehicle.ID << 16 ^ (uint)station.GetHashCode() & 0xffffu | 1u;

    internal static void Shot(Item vehicle, Vector2 position, string station, VehicleBulletClass kind, float chargeKilograms)
    {
        if (GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return;
        bool interior = Inside(vehicle);
        Bank own = Banks[(int)ShotKind(kind, interior)], exterior = Banks[(int)ShotKind(kind, false)];
        Bank bank = own.Sounds != null ? own : exterior;
        uint v = Next();
        VehicleEngineSoundBank model = VehicleEngineAudio.BankFor(vehicle);
        Sound chosen = (interior ? model?.OneShot(station + "Interior") : null) ?? model?.OneShot(station);
        if (chosen == null && bank.Sounds != null) chosen = bank.Sounds[(v >> 8) % (uint)bank.Sounds.Length];
        if (chosen == null) return;
        float gain = (bank.Sounds != null ? bank.Gain : 1f) * VehicleClientSettings.WeaponVolume;
        SoundOrigin origin = interior ? VehicleCabinAcoustics.Inside(vehicle) : SoundOrigin.Open;
        float range = bank.Sounds != null ? bank.Range : 9000f, pitch = bank.Sounds != null ? Pitch(in bank, v) : 1f;
        float reach = AcousticReach.Reach(chargeKilograms);
        float close = Vostok.Core.GunfireAcoustics.VehicleShot(position, reach, AcousticReach.NearEnd(reach),
            AcousticReach.FarStart(reach), interior, kind == VehicleBulletClass.Autocannon ? .68f : .91f, v);
        if (close > .01f) Play(chosen, range, position, gain * close, pitch, VoicePriority.Impact, in origin, Emitter(vehicle, station));
    }

    internal static void Impact(Vector2 position, MachineGunImpact material, VehicleBulletClass kind)
    {
        bool flesh = material == MachineGunImpact.Flesh, hard = material is not (MachineGunImpact.Earth or MachineGunImpact.Flesh);
        if (GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return;
        Vector3 listener = GameMain.SoundManager.ListenerPosition;
        if (Vector2.DistanceSquared(position, new Vector2(listener.X, listener.Y)) > 3200f * 3200f) return;
        Item seated = null;
        bool interior = Character.Controlled is { } controlled && VostokVehicleRiderComponent.TryGetSeat(controlled, out seated, out _) && !VostokVehicleRiderComponent.Exposed(controlled) &&
            Vector2.DistanceSquared(position, controlled.WorldPosition) < 900f * 900f;
        SoundOrigin origin = interior ? VehicleCabinAcoustics.Inside(seated) : SoundOrigin.Open;
        Kind bankKind = flesh ? Kind.HitFlesh : hard ? (interior ? Kind.HitMetalInterior : Kind.HitMetal) : Kind.HitEarth;
        Bank bank = Banks[(int)bankKind];
        if (bank.Sounds == null) return;
        uint v = Next();
        float weight = kind switch { VehicleBulletClass.Autocannon => 1.25f, VehicleBulletClass.Heavy => 1f, _ => .7f };
        float pitch = Pitch(in bank, v) * (kind == VehicleBulletClass.Rifle ? 1.18f : kind == VehicleBulletClass.Autocannon ? .82f : 1f);
        Play(bank.Sounds[(v >> 8) % (uint)bank.Sounds.Length], bank.Range, position, bank.Gain * weight * VehicleClientSettings.WeaponVolume, pitch, VoicePriority.Detail, in origin);
        Bank whine = Banks[(int)Kind.Ricochet];
        bool glanced = material == MachineGunImpact.ArmorGlance || material == MachineGunImpact.Metal && ((v >> 20) & 7) == 0;
        if (glanced && !interior && whine.Sounds != null)
            Play(whine.Sounds[(v >> 24) % (uint)whine.Sounds.Length], whine.Range, position, whine.Gain * .8f * VehicleClientSettings.WeaponVolume,
                Pitch(in whine, v >> 4), VoicePriority.Detail, in SoundOrigin.Open);
    }

    internal static void Crack(Vector2 position, VehicleBulletClass kind)
    {
        Bank bank = Banks[(int)Kind.Crack];
        if (bank.Sounds == null || GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return;
        uint v = Next();
        Play(bank.Sounds[(v >> 8) % (uint)bank.Sounds.Length], bank.Range, position, bank.Gain * VehicleClientSettings.WeaponVolume,
            Pitch(in bank, v) * (kind == VehicleBulletClass.Rifle ? 1.1f : .95f), VoicePriority.Detail, in SoundOrigin.Open);
    }

    private static void DisposeBanks()
    {
        for (int i = 0; i < Banks.Length; i++)
        {
            if (Banks[i].Sounds != null) foreach (Sound sound in Banks[i].Sounds) sound?.Dispose();
            Banks[i] = default;
        }
    }

    internal static void ResetRound() => VehicleVoicePool.Reset();
    internal static void Dispose() { ResetRound(); DisposeBanks(); attempted = false; }
}
