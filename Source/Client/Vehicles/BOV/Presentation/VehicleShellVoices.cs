using System;
using System.IO;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleShellVoices
{
    private const int Tracks = 24, Voices = 6;
    private const float RumbleReach = 5200f, WhooshReach = 1800f, CrackReach = 900f, MotorReach = 9000f;
    private struct Track
    {
        internal Item Shell;
        internal bool Heavy, Heard, Motor;
        internal float Calibre;
        internal double MotorEnd;
        internal Sound Voice;
        internal ShellFlightHistory History;
        internal SoundChannel Channel;
        internal float Gain, Target, Pitch;
        internal Vector2 Source;
    }
    private static readonly Track[] All = new Track[Tracks];
    private static Sound rumble, whoosh, motor;
    private static bool attempted;

    internal static void Initialize(string directory)
    {
        if (attempted || GameMain.SoundManager == null || GameMain.SoundManager.Disabled) return;
        attempted = true;
        try
        {
            string rumblePath = Path.Combine(directory, "Sounds", "Shell", "rumble_loop.ogg"), whooshPath = Path.Combine(directory, "Sounds", "Shell", "whoosh_loop.ogg");
            if (File.Exists(rumblePath)) rumble = GameMain.SoundManager.LoadSound(rumblePath);
            if (File.Exists(whooshPath)) whoosh = GameMain.SoundManager.LoadSound(whooshPath);
            string motorPath = Path.Combine(directory, "Sounds", "Shell", "motor_loop.ogg");
            if (File.Exists(motorPath)) motor = GameMain.SoundManager.LoadSound(motorPath);
        }
        catch (Exception error) { Vostok.Core.ModLog.Error("BOV: shell flight sounds could not be loaded. " + error.Message); }
    }

    internal static void Report(Item shell, Vector2 position, Vector2 velocity, float calibreMetres, bool burning)
    {
        if (shell == null || rumble == null && whoosh == null && motor == null) return;
        int slot = Find(shell);
        if (slot < 0)
        {
            slot = Admit(position);
            if (slot < 0) return;
            ref Track fresh = ref All[slot];
            fresh.History ??= new ShellFlightHistory();
            fresh.History.Clear();
            fresh.Shell = shell; fresh.Calibre = calibreMetres; fresh.Heavy = ShellAeroacoustics.Heavy(calibreMetres);
            fresh.Heard = false; fresh.Gain = fresh.Target = 0; fresh.MotorEnd = 0;
        }
        All[slot].History.Add(Timing.TotalTime, position, velocity);
        if (burning) All[slot].MotorEnd = Timing.TotalTime;
    }

    internal static void End(Item shell)
    {
        if (shell != null && Find(shell) is var slot and >= 0) All[slot].History.End(Timing.TotalTime);
    }

    private static int Find(Item owner)
    {
        for (int i = 0; i < Tracks; i++) if (ReferenceEquals(All[i].Shell, owner)) return i;
        return -1;
    }

    private static int Admit(Vector2 position)
    {
        if (GameMain.SoundManager is not { } manager) return -1;
        Vector2 listener = new(manager.ListenerPosition.X, manager.ListenerPosition.Y);
        int victim = -1;
        float farthest = Vector2.DistanceSquared(listener, position);
        for (int i = 0; i < Tracks; i++)
        {
            if (All[i].Shell == null) return i;
            if (All[i].Channel != null) continue;
            float d = All[i].History.At(All[i].History.Newest, out Vector2 p, out _) ? Vector2.DistanceSquared(listener, p) : float.MaxValue;
            if (d > farthest) { farthest = d; victim = i; }
        }
        if (victim >= 0) Release(ref All[victim]);
        return victim;
    }

    internal static void Update(float dt)
    {
        if (GameMain.SoundManager is not { Disabled: false } manager) return;
        Vector2 listener = new(manager.ListenerPosition.X, manager.ListenerPosition.Y);
        double now = Timing.TotalTime;
        float soundSpeed = VehicleAcoustics.SoundSpeed;
        float smoothing = 1f - MathF.Exp(-MathF.Min(dt, .1f) * 30f);
        for (int i = 0; i < Tracks; i++)
        {
            ref Track t = ref All[i];
            if (t.Shell == null) continue;
            float reach = t.MotorEnd > 0 && motor != null ? MathF.Max(MotorReach, t.Heavy ? RumbleReach : WhooshReach) : t.Heavy ? RumbleReach : WhooshReach;
            bool silentForGood = t.History.Expired(now, reach, soundSpeed);
            if (silentForGood) { Release(ref t); continue; }
            t.Target = 0;
            if (!ShellFlyby.Hear(t.History, listener, now, soundSpeed, reach, out ShellFlyby.Hearing heard) || heard.Distance >= reach)
            { t.Heard = false; continue; }
            float near = 1f - heard.Distance / reach;
            t.Motor = motor != null && t.MotorEnd > 0 && now - heard.Distance / soundSpeed <= t.MotorEnd;
            if (t.Motor)
            {
                t.Target = MathF.Pow(near, 1.2f);
                t.Pitch = heard.Pitch;
                t.Heard = true;
                t.Source = heard.Position;
                continue;
            }
            if (heard.Distance >= (t.Heavy ? RumbleReach : WhooshReach)) { t.Heard = false; continue; }
            near = 1f - heard.Distance / (t.Heavy ? RumbleReach : WhooshReach);
            float speed = heard.Velocity.Length() / 100f / VehicleWorldScale.Speed;
            t.Target = MathF.Pow(near, t.Heavy ? 1.4f : 1.6f) * (t.Heavy ? .9f : .8f) * ShellAeroacoustics.Loudness(t.Calibre, speed);
            t.Pitch = heard.Pitch * ShellAeroacoustics.Pitch(t.Calibre, speed);
            if (!t.Heard && heard.Mach > 1f && heard.Distance < CrackReach)
                VehicleBulletAudio.Crack(heard.Position, t.Heavy ? VehicleBulletClass.Autocannon : VehicleBulletClass.Heavy);
            t.Heard = true;
            t.Source = heard.Position;
        }
        for (int v = 0; v < Tracks; v++)
        {
            ref Track t = ref All[v];
            if (t.Shell == null) continue;
            t.Gain = t.Target > t.Gain ? t.Target : t.Gain + (t.Target - t.Gain) * smoothing;
            if (t.Gain < .01f || Rank(v) >= Voices) { VehicleVoicePool.Stop(ref t.Channel); continue; }
            Sound sound = t.Motor ? motor : t.Heavy ? rumble : whoosh;
            if (sound == null) continue;
            if (t.Voice != sound) VehicleVoicePool.Stop(ref t.Channel);
            t.Voice = sound;
            if (!VehicleVoicePool.Sustain(ref t.Channel, sound, t.Source, t.Gain * VehicleClientSettings.WeaponVolume, 24000f, 1f, VoicePriority.Weapon, in SoundOrigin.Open)) continue;
            t.Channel.Position = new Vector3(t.Source, 0);
            VehicleCabinAcoustics.Apply(t.Channel, t.Gain * VehicleClientSettings.WeaponVolume, in SoundOrigin.Open);
            t.Channel.FrequencyMultiplier = t.Motor ? Math.Clamp(t.Pitch, .5f, 2f) : Math.Clamp(t.Pitch, ShellAeroacoustics.MinimumPitch, ShellAeroacoustics.MaximumPitch);
        }
    }

    private static int Rank(int index)
    {
        int louder = 0;
        float gain = All[index].Gain;
        for (int i = 0; i < Tracks; i++) if (i != index && All[i].Shell != null && All[i].Gain > gain) louder++;
        return louder;
    }

    private static void Release(ref Track t)
    {
        VehicleVoicePool.Stop(ref t.Channel);
        ShellFlightHistory history = t.History;
        history?.Clear();
        t = default;
        t.History = history;
    }

    internal static void Reset() { for (int i = 0; i < Tracks; i++) Release(ref All[i]); }
    internal static void Dispose() { Reset(); rumble?.Dispose(); whoosh?.Dispose(); motor?.Dispose(); rumble = whoosh = motor = null; attempted = false; }
}
