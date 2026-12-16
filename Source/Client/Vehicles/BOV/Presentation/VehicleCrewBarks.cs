using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleCrewBarks
{
    private sealed class Voice { internal double Last = double.NegativeInfinity; internal Sound Sound; }
    private struct Pending { internal VehicleCrewLine Line; internal VehicleCrewProfile Crew; internal Item Owner; internal Vector2 Position; internal double Created; }
    private static Dictionary<string, VehicleCrewProfile> crews;
    private static readonly Dictionary<VehicleCrewLine, Voice> Voices = new();
    private static readonly Pending[] Queue = new Pending[8];
    private static uint variant;
    private static double nextVoice;
    private static OwnerCaption<Item> caption;
    private static SoundChannel voice;

    internal static void Initialize(string directory)
    {
        if (crews != null) return;
        Dictionary<string, VehicleCrewProfile> loaded = VehicleCrewProfiles.Load(Path.Combine(directory, "Data", "CrewBarks.xml"));
        string prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (VehicleCrewProfile crew in loaded.Values)
            foreach (VehicleCrewLine line in crew.Lines.Values)
            {
                if (Voices.ContainsKey(line)) continue;
                Voice state = new();
                if (!string.IsNullOrWhiteSpace(line.Audio) && GameMain.SoundManager != null)
                {
                    string path = Path.GetFullPath(Path.Combine(directory, line.Audio));
                    if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Crew audio must be a mod resource");
                    state.Sound = GameMain.SoundManager.LoadSound(path);
                }
                Voices.Add(line, state);
            }
        crews = loaded;
    }

    internal static void Enqueue(string id, Item owner, Vector2 position)
    {
        if (!VehicleClientSettings.Barks || owner == null || crews == null || !VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item local, out _) ||
            local != owner || !crews.TryGetValue(VehicleGeometry.For(owner).Name, out VehicleCrewProfile crew) ||
            !crew.Lines.TryGetValue(id, out VehicleCrewLine line) || Timing.TotalTime - Voices[line].Last < line.Cooldown) return;
        if (!Manned(owner, line.Voice)) return;
        int slot = -1, weakest = -1;
        for (int i = 0; i < Queue.Length; i++)
        {
            if (Queue[i].Line == line) return;
            if (Queue[i].Line == null && slot < 0) slot = i;
            if (weakest < 0 || Queue[i].Line?.Priority < Queue[weakest].Line?.Priority) weakest = i;
        }
        if (slot < 0)
        {
            if (weakest < 0 || Queue[weakest].Line.Priority >= line.Priority) return;
            slot = weakest;
        }
        Voices[line].Last = Timing.TotalTime;
        Queue[slot] = new Pending { Line = line, Crew = crew, Owner = owner, Position = position, Created = Timing.TotalTime };
    }

    private static bool Manned(Item owner, VehicleCrewVoice role)
    {
        VehicleGeometry geometry = VehicleGeometry.For(owner);
        for (int seat = 0; seat < geometry.SeatCount; seat++)
            if ((int)geometry.Seats[seat].Role == (int)role && VostokVehicleRiderComponent.Occupant(owner, seat) is { SpeechImpediment: < 100, IsDead: false }) return true;
        return false;
    }

    internal static string RoleName(string model, VehicleSeatRole role, bool russian, string fallback) =>
        crews != null && crews.TryGetValue(model, out VehicleCrewProfile profile)
            ? (russian ? profile.RolesRu : profile.Roles)[(int)role] ?? fallback : fallback;

    internal static void Event(Item owner, Vector2 position, VehicleCosmeticEventKind kind)
    {
        string id = kind switch
        {
            VehicleCosmeticEventKind.Shot => "shot", VehicleCosmeticEventKind.Penetration => "penetration",
            VehicleCosmeticEventKind.ArmorStop => "stop", VehicleCosmeticEventKind.Ricochet => "ricochet",
            VehicleCosmeticEventKind.ModuleFire => "fire", VehicleCosmeticEventKind.AmmunitionDetonation => "detonation",
            VehicleCosmeticEventKind.Smoke => "smoke", VehicleCosmeticEventKind.BlowOut => "blowout", _ => null
        };
        if (id != null) Enqueue(id, owner, position);
    }

    private static double squelchOffAt = double.MaxValue;

    internal static void Update(Item listener)
    {
        if (caption.Owner is { } speaker)
        {
            bool left = speaker.Removed || listener != speaker;
            if (left || caption.HasExpired(Timing.TotalTime) && voice?.IsPlaying != true)
            {
                voice?.Dispose(); voice = null; caption.Clear();
                if (left) squelchOffAt = double.MaxValue;
            }
        }
        if (Timing.TotalTime >= squelchOffAt)
        {
            squelchOffAt = double.MaxValue;
            if (listener != null && Character.Controlled is { } character) VehicleImpactAudio.PlayUi(VehicleImpactAudio.SquelchOff, character.WorldPosition, VehicleClientSettings.BarkVolume * VehicleConcussion.Hearing);
        }
        if (listener == null) { Array.Clear(Queue); nextVoice = 0; return; }
        if (Timing.TotalTime < nextVoice) return;
        int best = -1;
        for (int i = 0; i < Queue.Length; i++)
        {
            if (Queue[i].Line == null) continue;
            if (Timing.TotalTime - Queue[i].Created > 6 || Queue[i].Owner is not { Removed: false } ||
                listener != Queue[i].Owner ||
                !Manned(Queue[i].Owner, Queue[i].Line.Voice))
            { Queue[i] = default; continue; }
            if (best < 0 || Queue[i].Line.Priority > Queue[best].Line.Priority) best = i;
        }
        if (best < 0) return;
        Pending p = Queue[best]; Queue[best] = default;
        bool ru = VehicleClientSettings.Russian;
        string[] lines = ru ? p.Line.Ru : p.Line.En;
        string line = Fill(lines, p, ru);
        string text = (ru ? p.Crew.RolesRu : p.Crew.Roles)[(int)p.Line.Voice] + ": " + line;
        caption.Publish(p.Owner, text, Timing.TotalTime, Math.Clamp(line.Length * .055f, 2.5f, 6));
        nextVoice = Timing.TotalTime + 2.5;
        voice?.Dispose(); voice = null;
        VehicleImpactAudio.PlayUi(VehicleImpactAudio.SquelchOn, p.Owner.WorldPosition, VehicleClientSettings.BarkVolume * VehicleConcussion.Hearing);
        squelchOffAt = caption.Until - .2;
        if (Voices[p.Line].Sound is { } sound) voice = VehicleVoicePool.Play(sound, p.Owner.WorldPosition, VehicleClientSettings.BarkVolume * VehicleConcussion.Hearing,
            4000, 1, VoicePriority.Weapon, VehicleCabinAcoustics.Inside(p.Owner));
    }

    private static string Fill(string[] lines, in Pending p, bool ru)
    {
        string line = lines[++variant % (uint)lines.Length];
        if (line.IndexOf('{') < 0) return line;
        VehicleGeometry geometry = VehicleGeometry.For(p.Owner);
        VehicleHudWeapons weapons = VehicleHudWeapons.For(geometry);
        string ammo;
        if (weapons.Automatic)
            ammo = weapons.Name(p.Owner.GetComponent<VostokVehicleComponent>()?.Tactical.Automatic(VehicleAutomaticStation.Main)?.Belt ?? 0);
        else
        {
            byte mode = p.Owner.GetComponent<VostokVehicleWeaponComponent>()?.CurrentMode ?? 0;
            if (VehiclePresentationChannel.TryGet(p.Owner.ID, out var state)) mode = state.WeaponMode;
            ammo = mode == 0 ? ru ? "Без снаряда" : "Unloaded" : weapons.Name(mode - 1);
        }
        Vector2 direction = p.Position - p.Owner.WorldPosition;
        float front = (p.Owner.body?.Rotation ?? 0) + (p.Owner.body?.Dir >= 0 ? MathF.PI : 0);
        float bearing = MathHelper.WrapAngle(front - MathF.Atan2(direction.Y, direction.X));
        int clock = ((int)MathF.Round(bearing * (6 / MathF.PI)) + 12) % 12; if (clock == 0) clock = 12;
        int range = (int)MathF.Round(direction.Length() / 100);
        int seconds = 0;
        string charge = "";
        if (Plugin.TryGetFireControl(p.Owner.ID, out var control) || VehicleFireControlChannel.TryGet(p.Owner.ID, out control))
        {
            if (control.HasSolution) { range = (int)MathF.Round(control.RangeMetres / VehicleWorldScale.Range); seconds = (int)MathF.Round(control.FlightSeconds); }
            if (geometry.Artillery is { } artillery)
                charge = (ru ? artillery.ChargeNamesRu : artillery.ChargeNames)[Math.Min(control.Charge, artillery.ChargeNames.Length - 1)];
        }
        if (seconds == 0 && line.Contains("{seconds}", StringComparison.Ordinal))
            foreach (string other in lines)
                if (!other.Contains("{seconds}", StringComparison.Ordinal)) { line = other; break; }
        return line.Replace("{ammo}", ammo, StringComparison.Ordinal)
            .Replace("{clock}", clock.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{range}", range.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{charge}", charge, StringComparison.Ordinal)
            .Replace("{seconds}", seconds.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    internal static string Subtitle(Item owner) => VehicleClientSettings.Subtitles ? caption.Read(owner, Timing.TotalTime) : null;

    internal static void Reset()
    {
        Array.Clear(Queue); nextVoice = 0; squelchOffAt = double.MaxValue; caption.Clear(); voice?.Dispose(); voice = null;
        foreach (Voice state in Voices.Values) state.Last = double.NegativeInfinity;
    }

    internal static void Dispose() { Reset(); foreach (Voice state in Voices.Values) state.Sound?.Dispose(); Voices.Clear(); crews = null; }
}
