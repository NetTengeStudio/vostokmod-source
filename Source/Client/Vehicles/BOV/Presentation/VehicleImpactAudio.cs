using System;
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

internal static class VehicleImpactAudio
{
    private struct Bank
    {
        internal Sound[] Sounds;
        internal float Gain, Range, MinimumPitch, MaximumPitch;
    }
    internal const int InteriorShot = (int)VehicleCosmeticEventKind.Last + 1, CabinHum = InteriorShot + 1,
        SquelchOn = CabinHum + 1, SquelchOff = SquelchOn + 1,
        BurstArtNear = SquelchOff + 1, BurstArtFar = BurstArtNear + 1, BurstTankNear = BurstArtFar + 1, BurstTankFar = BurstTankNear + 1,
        BurstShapedNear = BurstTankFar + 1, BurstShapedFar = BurstShapedNear + 1, BurstEarth = BurstShapedFar + 1,
        BurstMetal = BurstEarth + 1, BurstWater = BurstMetal + 1, DestroyBoom = BurstWater + 1, DestroyFar = DestroyBoom + 1,
        DestroyPop = DestroyFar + 1, SmokeLaunch = DestroyPop + 1, Tinnitus = SmokeLaunch + 1,
        WeaponReload = Tinnitus + 1, WeaponAmmoSwitch = WeaponReload + 1, WeaponReserveFeed = WeaponAmmoSwitch + 1, WeaponReady = WeaponReserveFeed + 1,
        MachineGunReload = WeaponReady + 1, Hatch = MachineGunReload + 1, ShiftUp = Hatch + 1, ShiftDown = ShiftUp + 1, LastSlot = ShiftDown;
    private static readonly Bank[] Banks = new Bank[LastSlot + 1];
    private static uint counter;
    private static bool attempted;

    internal static void Initialize(string directory)
    {
        if (attempted || GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return;
        attempted = true;
        try
        {
            using XmlReader reader = XmlReader.Create(Path.Combine(directory, "Data", "AudioEvents.xml"),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            XElement root = XElement.Load(reader);
            if (root.Name != "VehicleAudioEvents" || (string)root.Attribute("version") != "1")
                throw new InvalidDataException("unsupported audio event version");
            string prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string gameRoot = Path.GetFullPath("Content").TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (XElement element in root.Elements("Bank"))
            {
                string kind = (string)element.Attribute("kind");
                int slot = kind switch { "ShotInterior" => InteriorShot, "CabinHum" => CabinHum, "SquelchOn" => SquelchOn, "SquelchOff" => SquelchOff,
                    "BurstArtNear" => BurstArtNear, "BurstArtFar" => BurstArtFar, "BurstTankNear" => BurstTankNear, "BurstTankFar" => BurstTankFar,
                    "BurstShapedNear" => BurstShapedNear, "BurstShapedFar" => BurstShapedFar, "BurstEarth" => BurstEarth,
                    "BurstMetal" => BurstMetal, "BurstWater" => BurstWater, "DestroyBoom" => DestroyBoom, "DestroyFar" => DestroyFar,
                    "DestroyPop" => DestroyPop, "SmokeLaunch" => SmokeLaunch, "Tinnitus" => Tinnitus,
                    "WeaponReload" => WeaponReload, "WeaponAmmoSwitch" => WeaponAmmoSwitch, "WeaponReserveFeed" => WeaponReserveFeed,
                    "WeaponReady" => WeaponReady, "MachineGunReload" => MachineGunReload, "Hatch" => Hatch, "ShiftUp" => ShiftUp, "ShiftDown" => ShiftDown,
                    _ => -1 };
                if (slot < 0) slot = Enum.TryParse(kind, true, out VehicleCosmeticEventKind eventKind) &&
                    Enum.IsDefined(typeof(VehicleCosmeticEventKind), eventKind) ? (int)eventKind : -1;
                if (slot < 0 || Banks[slot].Sounds != null) throw new InvalidDataException("invalid/duplicate bank " + kind);
                int count = 0;
                foreach (XElement sound in element.Elements("Sound")) count++;
                if (count < 1 || count > 8) throw new InvalidDataException("audio bank must contain 1..8 sounds");
                ref Bank bank = ref Banks[slot];
                bank.Gain = Number(element, "gain", 0, 2); bank.Range = Number(element, "rangeDisplay", 1, 20000);
                bank.MinimumPitch = Number(element, "pitchMin", .5f, 2); bank.MaximumPitch = Number(element, "pitchMax", bank.MinimumPitch, 2);
                bank.Sounds = new Sound[count];
                int index = 0;
                foreach (XElement sound in element.Elements("Sound"))
                {
                    bool game = (bool?)sound.Attribute("game") == true;
                    string file = (string)sound.Attribute("file") ?? "";
                    string path = Path.GetFullPath(game ? file : Path.Combine(directory, file));
                    if (!path.StartsWith(game ? gameRoot : prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                        throw new InvalidDataException("invalid sound path " + (string)sound.Attribute("file"));
                    bank.Sounds[index++] = GameMain.SoundManager.LoadSound(path);
                }
            }
        }
        catch (Exception error)
        {
            DisposeBanks();
            Vostok.Core.ModLog.Error("BOV: AudioEvents.xml could not be loaded. " + error.Message);
        }
    }

    private static float Number(XElement e, string attribute, float min, float max)
    {
        if (!float.TryParse((string)e.Attribute(attribute), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value) || value < min || value > max) throw new InvalidDataException("invalid " + attribute);
        return value;
    }

    internal static void Play(Vector2 position, VehicleCosmeticEventKind kind, byte intensity, Item owner = null, byte packedDirection = 0)
    {
        if (kind is VehicleCosmeticEventKind.MachineGun or VehicleCosmeticEventKind.Smoke || GameMain.SoundManager is not { Disabled: false }) return;
        int slot = (int)kind;
        bool interior = VehicleCabinAcoustics.InCabin(owner);
        SoundOrigin origin = interior ? VehicleCabinAcoustics.Inside(owner) : SoundOrigin.Open;
        switch (kind)
        {
            case VehicleCosmeticEventKind.Destruction when owner?.Prefab.Identifier == "bovc4310" && !owner.InWater:
                PlayDestruction(position, interior);
                return;
            case VehicleCosmeticEventKind.Ram or VehicleCosmeticEventKind.Destruction when VehicleAuxiliaryAudio.HasSlot(owner, "collision"):
                Emit(new Cue { Slot = (int)VehicleCosmeticEventKind.Ram, ModelSlot = "collision", Owner = owner, Position = position,
                    Intensity = intensity, Weight = .3f + .7f * intensity / 255f, Priority = VoicePriority.Impact, Interior = interior, Origin = origin }, interior);
                return;
            case VehicleCosmeticEventKind.Shot when owner != null: PlayShot(owner, position, interior); return;
            case VehicleCosmeticEventKind.Eject when owner != null:
                if (intensity == AircraftEjection.BladesEvent)
                    Emit(new Cue { Slot = (int)VehicleCosmeticEventKind.Explosion, Position = position, Intensity = 120, Priority = VoicePriority.Explosion, Interior = interior, Origin = origin }, interior);
                else
                    Emit(new Cue { Slot = (int)VehicleCosmeticEventKind.Shot, ModelSlot = "rocketLaunch", Owner = owner, Position = position, Priority = VoicePriority.Weapon }, false);
                return;
            case VehicleCosmeticEventKind.Launch when owner != null:
                Emit(new Cue { Slot = (int)VehicleCosmeticEventKind.Shot, ModelSlot = intensity == (byte)Rotorcraft.StoreKind.Missiles || (intensity & VehicleMissileLauncher.GroundLaunch) != 0 ? "missileLaunch" : "rocketLaunch",
                    Owner = owner, Position = position, Priority = VoicePriority.Weapon, Interior = interior, Origin = origin }, interior);
                return;
            case VehicleCosmeticEventKind.ShellBurst: PlayBurst(position, intensity, packedDirection, interior); return;
            case VehicleCosmeticEventKind.Intercept:
                Emit(new Cue { Slot = (int)VehicleCosmeticEventKind.Explosion, Position = position, Intensity = 140, Priority = VoicePriority.Explosion, Interior = interior, Origin = origin }, interior);
                return;
            case VehicleCosmeticEventKind.Cookoff:
                if (intensity == 2) PlayDestruction(position, interior);
                else if (intensity == 1) Emit(new Cue { Slot = (int)VehicleCosmeticEventKind.Explosion, Position = position, Intensity = 150, Priority = VoicePriority.Explosion, Interior = interior, Origin = origin }, interior);
                else if (intensity > 2 && packedDirection > 1) PlayPop(position, .9f);
                return;
            case VehicleCosmeticEventKind.Destruction:
                Emit(new Cue { Slot = (int)VehicleCosmeticEventKind.Ram, Position = position, Intensity = byte.MaxValue,
                    Priority = VoicePriority.Impact, Interior = interior, Origin = origin }, interior);
                return;
            case VehicleCosmeticEventKind.Repair: Emit(new Cue { Slot = BurstMetal, Position = position, Intensity = 95, Priority = VoicePriority.Detail }, false); return;
            case VehicleCosmeticEventKind.AddOn when intensity != byte.MaxValue:
                Emit(new Cue { Slot = (int)VehicleCosmeticEventKind.ArmorStop, Position = position, Intensity = (byte)(intensity == Damage.ArmorStrike.BentIntensity ? 60 : 110),
                    Priority = VoicePriority.Detail, Interior = interior, Origin = origin }, interior);
                return;
        }
        Emit(new Cue { Slot = slot, Position = position, Intensity = intensity, Priority = VoicePriority.Impact, Interior = interior, Origin = origin }, interior);
    }

    private struct Cue
    {
        internal int Slot;
        internal string ModelSlot;
        internal Item Owner;
        internal Vector2 Position;
        internal float Weight;
        internal byte Intensity;
        internal VoicePriority Priority;
        internal bool Interior;
        internal SoundOrigin Origin;
        internal double Due;
        internal float Range;
    }

    private const int QueueCapacity = 64;
    private const double MaximumTravel = AcousticReach.MaximumDelaySeconds;
    private static readonly DenseBuffer<Cue> Queue = new(QueueCapacity);

    private static float DistanceToListener(Vector2 position) =>
        GameMain.SoundManager is { } manager ? Vector2.Distance(position, new Vector2(manager.ListenerPosition.X, manager.ListenerPosition.Y)) : 0f;

    private static void Emit(Cue cue, bool immediate)
    {
        if (cue.Weight == 0f) cue.Weight = 1f;
        if (cue.Weight < .03f) return;
        double delay = immediate || cue.Interior ? 0 : VehicleAcoustics.Delay(DistanceToListener(cue.Position), MaximumTravel);
        if (delay < .03) { Deliver(in cue); return; }
        cue.Due = Timing.TotalTime + delay;
        if (Queue.Count < QueueCapacity) { Queue.Add(in cue); return; }
        int victim = -1;
        for (int i = 0; i < Queue.Count; i++)
            if (Queue.At(i).Priority < cue.Priority && (victim < 0 || Queue.At(i).Priority < Queue.At(victim).Priority)) victim = i;
        if (victim >= 0) Queue.At(victim) = cue;
    }

    private static void Deliver(in Cue cue)
    {
        if (cue.ModelSlot != null)
        {
            ref Bank bank = ref Banks[cue.Slot];
            float gain = bank.Gain * cue.Weight * VehicleAcoustics.Spreading(DistanceToListener(cue.Position));
            VehicleAuxiliaryAudio.PlaySlot(cue.ModelSlot, cue.Owner, cue.Position, gain, cue.Range > 0 ? cue.Range : bank.Range, in cue.Origin);
            return;
        }
        PlayBank(cue.Position, cue.Slot, cue.Intensity, cue.Weight, cue.Priority, in cue.Origin, VehicleClientSettings.WeaponVolume, cue.Range);
    }

    internal static void Update()
    {
        double now = Timing.TotalTime;
        for (int i = Queue.Count - 1; i >= 0; i--)
        {
            if (Queue.At(i).Due > now) continue;
            Cue due = Queue.At(i);
            Queue.RemoveAt(i);
            Deliver(in due);
        }
    }

    private static void PlayShot(Item owner, Vector2 position, bool interior)
    {
        int bank = interior ? InteriorShot : (int)VehicleCosmeticEventKind.Shot;
        if (interior)
        {
            SoundOrigin cabin = VehicleCabinAcoustics.Inside(owner);
            if (VehicleAuxiliaryAudio.PlaySlot("shotInterior", owner, position, Banks[bank].Gain, Banks[bank].Range, in cabin) == null)
                PlayBank(position, bank, byte.MaxValue, 1f, VoicePriority.Weapon, in cabin, VehicleClientSettings.WeaponVolume);
            return;
        }
        bool artillery = Core.VehicleGeometry.For(owner).Artillery != null;
        float reach = AcousticReach.Reach(AcousticReach.MuzzleBlastKilograms);
        float close = Vostok.Core.GunfireAcoustics.VehicleShot(position, reach, AcousticReach.NearEnd(reach),
            AcousticReach.FarStart(reach), false, artillery ? .46f : .61f, ++counter);
        if (close > .01f)
            Emit(new Cue { Slot = bank, ModelSlot = "shot", Owner = owner, Position = position, Weight = close, Priority = VoicePriority.Weapon }, false);
    }

    private static void PlayBurst(Vector2 position, byte signature, byte packedDirection, bool interior)
    {
        VehicleBurstProfile profile = VehicleBurstSignature.Profile(signature);
        float strength = VehicleBurstSignature.Strength(signature), distance = DistanceToListener(position);
        bool heavy = VehicleBurstSignature.Kilograms(signature) >= 5f && profile == VehicleBurstProfile.Fragmentation;
        int near = heavy ? BurstArtNear : BurstTankNear;
        int far = heavy ? BurstArtFar : BurstTankFar;
        byte level = (byte)(strength * 255f);
        float reach = AcousticReach.Reach(VehicleBurstSignature.Kilograms(signature));
        float close = 1f, distant = 0f;
        if (!interior) VehicleAcoustics.Crossfade(distance, AcousticReach.NearEnd(reach), AcousticReach.FarStart(reach), out close, out distant);
        Emit(new Cue { Slot = near, Position = position, Intensity = level, Weight = close, Priority = VoicePriority.Explosion, Interior = interior }, interior);
        if (distant > 0f) Emit(new Cue { Slot = far, Position = position, Intensity = level, Weight = distant, Priority = VoicePriority.Explosion, Range = reach }, false);
        if (profile == VehicleBurstProfile.Shaped && close > .03f)
            Emit(new Cue { Slot = BurstShapedNear, Position = position, Intensity = level, Weight = close * .3f,
                Priority = VoicePriority.Impact, Interior = interior }, interior);
        bool wet = Hull.FindHull(position) is { } hull && position.Y < hull.WorldSurface;
        int layer = wet ? BurstWater : VehicleBurstSignature.Surface(packedDirection) switch
        {
            VehicleBurstSurface.Earth or VehicleBurstSurface.Structure => BurstEarth,
            VehicleBurstSurface.Metal => BurstMetal,
            _ => -1
        };
        if (layer >= 0 && close > .03f)
            Emit(new Cue { Slot = layer, Position = position, Intensity = (byte)(level * .75f), Weight = close,
                Priority = VoicePriority.Impact, Interior = interior }, interior);
        if (!interior && VehicleBurstSignature.Kilograms(signature) >= 2f) Rain(position, heavy ? 7 : 4, distance);
    }

    private static void Rain(Vector2 position, int pieces, float distance)
    {
        if (distance > 7000f) return;
        for (int i = 0; i < pieces; i++)
        {
            uint h = (uint)(++counter * 2654435761u + i * 40503u); h ^= h >> 15; h *= 2246822519u; h ^= h >> 13;
            Vector2 at = position + new Vector2(((h & 1023) / 1023f - .5f) * 1000f, ((h >> 10 & 255) / 255f) * 160f);
            double later = .55 + i * .27 + (h >> 24) / 255.0 * .35;
            Cue cue = new() { Slot = i % 3 == 2 ? BurstMetal : BurstEarth, Position = at, Intensity = (byte)(55 + (h >> 18 & 63)), Priority = VoicePriority.Detail, Weight = 1f };
            cue.Due = Timing.TotalTime + VehicleAcoustics.Delay(DistanceToListener(at), MaximumTravel) + later;
            if (Queue.Count < QueueCapacity) Queue.Add(in cue);
        }
    }

    private static void PlayDestruction(Vector2 position, bool interior)
    {
        float reach = AcousticReach.Reach(AcousticReach.DestructionKilograms);
        float close = 1f, distant = 0f;
        if (!interior) VehicleAcoustics.Crossfade(DistanceToListener(position), AcousticReach.NearEnd(reach), AcousticReach.FarStart(reach), out close, out distant);
        Emit(new Cue { Slot = DestroyBoom, Position = position, Intensity = 255, Weight = close, Priority = VoicePriority.Explosion, Interior = interior }, interior);
        if (distant > 0f) Emit(new Cue { Slot = DestroyFar, Position = position, Intensity = 255, Weight = distant, Priority = VoicePriority.Explosion, Range = reach }, false);
    }

    internal static void PlayPop(Vector2 position, float level) =>
        Emit(new Cue { Slot = DestroyPop, Position = position, Intensity = (byte)Math.Clamp((int)(level * 255f), 40, 255), Priority = VoicePriority.Impact }, false);

    internal static void PlaySmokeLaunch(Vector2 position) =>
        Emit(new Cue { Slot = SmokeLaunch, Position = position, Intensity = 210, Priority = VoicePriority.Impact }, false);

    internal static float GainFor(int slot) => (uint)slot < (uint)Banks.Length ? Banks[slot].Gain : 0f;

    internal static SoundChannel PlayUi(int slot, Vector2 position, float gain)
    {
        ref Bank bank = ref Banks[slot];
        if (bank.Sounds == null || GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return null;
        return SoundPlayer.PlaySound(bank.Sounds[0], position, bank.Gain * gain, bank.Range, 1f, ignoreMuffling: true);
    }

    private static SoundChannel PlayBank(Vector2 position, int slot, byte intensity, float weight, VoicePriority priority, in SoundOrigin origin, float volume,
        float range = 0f)
    {
        if ((uint)slot >= (uint)Banks.Length) return null;
        ref Bank bank = ref Banks[slot];
        if (bank.Sounds == null) return null;
        uint variant = ++counter;
        Sound sound = bank.Sounds[variant % (uint)bank.Sounds.Length];
        float pitch = MathHelper.Lerp(bank.MinimumPitch, bank.MaximumPitch, (variant & 7) / 7f);
        float gain = bank.Gain * (.3f + .7f * intensity / byte.MaxValue) * volume * weight;
        gain *= VehicleAcoustics.Spreading(DistanceToListener(position));
        return VehicleVoicePool.Play(sound, position, gain, range > 0 ? range : bank.Range, pitch, priority, in origin);
    }

    internal static SoundChannel PlayMechanism(int slot, string modelSlot, Item owner, Vector2 position, float weight, in SoundOrigin origin)
    {
        if ((uint)slot >= (uint)Banks.Length || GameMain.SoundManager is not { Disabled: false }) return null;
        ref Bank bank = ref Banks[slot];
        float volume = slot >= Hatch ? VehicleClientSettings.EngineVolume : VehicleClientSettings.WeaponVolume;
        if (modelSlot != null && VehicleAuxiliaryAudio.HasSlot(owner, modelSlot))
            return VehicleAuxiliaryAudio.PlaySlot(modelSlot, owner, position, weight, bank.Range, in origin, volume);
        return PlayBank(position, slot, byte.MaxValue, weight, VoicePriority.Detail, in origin, volume);
    }

    private static void DisposeBanks()
    {
        Queue.Clear();
        for (int i = 0; i < Banks.Length; i++)
        {
            if (Banks[i].Sounds != null) foreach (Sound sound in Banks[i].Sounds) sound?.Dispose();
            Banks[i] = default;
        }
    }
    internal static void ResetRound()
    {
        VehicleVoicePool.Reset();
        counter = 0; Queue.Clear();
        VehicleCabinAmbience.Stop();
    }

    internal static void Dispose()
    {
        ResetRound();
        DisposeBanks(); attempted = false;
    }
}
