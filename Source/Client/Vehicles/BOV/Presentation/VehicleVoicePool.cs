using System;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal enum VoicePriority : byte
{
    Detail,
    Impact,
    Weapon,
    Explosion
}

internal static class VehicleVoicePool
{
    private const int Capacity = 64;
    private const int EngineReserve = 4, LoopReserve = 10, ShotReserve = 8;
    private const float Silence = .004f, Audible = .008f, Hysteresis = 1.5f;

    private struct Voice
    {
        internal SoundChannel Channel;
        internal VoicePriority Priority;
        internal double Started;
        internal float Audibility;
        internal uint Emitter;
        internal bool Loop;
    }

    private static readonly Voice[] Voices = new Voice[Capacity];

    internal static float Falloff(float distance, float range)
    {
        float near = range * .4f;
        return distance <= near ? 1f : Math.Clamp(1f - (distance - near) / MathF.Max(1f, range - near), 0f, 1f);
    }

    private static float Worth(VoicePriority priority, float audibility, double started, bool loop) =>
        (int)priority * 10f + MathF.Min(audibility, 1f) * 6f - (loop ? 0f : (float)Math.Min(8.0, Timing.TotalTime - started) * .4f);

    private static float Worth(in Voice voice) => Worth(voice.Priority, voice.Audibility, voice.Started, voice.Loop);

    private static float Audibility(Vector2 position, float gain, float range, in SoundOrigin origin, out bool muffled)
    {
        muffled = false;
        if (GameMain.SoundManager is not { Disabled: false } manager) return 0f;
        float path = VehicleCabinAcoustics.Gain(in origin, out muffled);
        Vector2 listener = new(manager.ListenerPosition.X, manager.ListenerPosition.Y);
        return gain * path * Falloff(Vector2.Distance(listener, position), range);
    }

    internal static SoundChannel Play(Sound sound, Vector2 position, float gain, float range, float pitch, VoicePriority priority, in SoundOrigin origin,
        uint emitter = 0, int emitterVoices = 0)
    {
        if (sound == null || GameMain.SoundManager is not { Disabled: false }) return null;
        float audibility = Audibility(position, gain, range, in origin, out bool muffled);
        if (audibility < Audible) return null;
        float worth = Worth(priority, audibility, Timing.TotalTime, false);
        int slot = emitter != 0 && emitterVoices > 0 ? EmitterSlot(emitter, emitterVoices) : -1;
        if (slot >= 0) Release(slot);
        else slot = Take(worth, false);
        if (slot < 0 || !Secure(worth, Reserve(priority), false)) return null;
        SoundChannel channel = SoundPlayer.PlaySound(sound, position, gain * VehicleCabinAcoustics.Gain(in origin, out _), range, pitch, ignoreMuffling: true);
        if (channel == null) return null;
        channel.Muffled = muffled;
        Voices[slot] = new Voice { Channel = channel, Priority = priority, Started = Timing.TotalTime, Audibility = audibility, Emitter = emitter };
        return channel;
    }

    internal static bool Sustain(ref SoundChannel channel, Sound sound, Vector2 position, float gain, float range, float pitch, VoicePriority priority,
        in SoundOrigin origin)
    {
        float audibility = sound == null ? 0f : Audibility(position, gain, range, in origin, out _);
        if (audibility < Silence)
        {
            Stop(ref channel);
            return false;
        }
        int known = Find(channel);
        if (channel != null && channel.IsPlaying && known >= 0)
        {
            Voices[known].Audibility = audibility;
            return true;
        }
        if (known >= 0) Voices[known] = default;
        channel?.Dispose();
        channel = null;
        float worth = Worth(priority, audibility, Timing.TotalTime, true);
        int slot = Take(worth, true);
        if (slot < 0 || !Secure(worth, Reserve(priority), true)) return false;
        channel = SoundPlayer.PlaySound(sound, position, .001f, range, pitch, ignoreMuffling: true);
        if (channel == null) return false;
        channel.Looping = true;
        Voices[slot] = new Voice { Channel = channel, Priority = priority, Started = Timing.TotalTime, Audibility = audibility, Loop = true };
        return true;
    }

    internal static void Stop(ref SoundChannel channel)
    {
        if (channel == null) return;
        int known = Find(channel);
        if (known >= 0) Voices[known] = default;
        channel.Dispose();
        channel = null;
    }

    private static int Reserve(VoicePriority priority) => priority >= VoicePriority.Weapon ? 1 : 1 + EngineReserve;

    private static int Find(SoundChannel channel)
    {
        if (channel == null) return -1;
        for (int i = 0; i < Capacity; i++) if (ReferenceEquals(Voices[i].Channel, channel)) return i;
        return -1;
    }

    private static int EmitterSlot(uint emitter, int limit)
    {
        int held = 0, oldest = -1;
        for (int i = 0; i < Capacity; i++)
        {
            if (Voices[i].Emitter != emitter || Voices[i].Channel is not { IsPlaying: true }) continue;
            held++;
            if (oldest < 0 || Voices[i].Started < Voices[oldest].Started) oldest = i;
        }
        return held >= limit ? oldest : -1;
    }

    private static bool Protected(in Voice voice, bool loop, int loops, int shots) =>
        voice.Loop != loop && (voice.Loop ? loops <= LoopReserve : shots <= ShotReserve);

    private static void Census(out int loops, out int shots)
    {
        loops = shots = 0;
        for (int i = 0; i < Capacity; i++)
        {
            if (Voices[i].Channel is not { IsPlaying: true }) continue;
            if (Voices[i].Loop) loops++; else shots++;
        }
    }

    private static int Take(float worth, bool loop)
    {
        int victim = -1;
        float lowest = float.MaxValue;
        Census(out int loops, out int shots);
        for (int i = 0; i < Capacity; i++)
        {
            if (Voices[i].Channel is not { IsPlaying: true }) { Release(i); return i; }
            if (Protected(in Voices[i], loop, loops, shots)) continue;
            float value = Worth(in Voices[i]);
            if (value < lowest) { lowest = value; victim = i; }
        }
        if (victim < 0 || lowest > worth - Hysteresis) return -1;
        Release(victim);
        return victim;
    }

    private static bool Secure(float worth, int needed, bool loop)
    {
        while (FreeEngineSources(needed) < needed)
        {
            int victim = -1;
            float lowest = worth - Hysteresis;
            Census(out int loops, out int shots);
            for (int i = 0; i < Capacity; i++)
            {
                if (Voices[i].Channel is not { IsPlaying: true } || Protected(in Voices[i], loop, loops, shots)) continue;
                float value = Worth(in Voices[i]);
                if (value < lowest) { lowest = value; victim = i; }
            }
            if (victim < 0) return false;
            Release(victim);
        }
        return true;
    }

    private static int FreeEngineSources(int enough)
    {
        SoundManager manager = GameMain.SoundManager;
        if (manager == null || manager.Disabled) return 0;
        int free = 0;
        for (int i = 0; i < SoundManager.SourceCount && free < enough; i++)
            if (manager.GetSoundChannelFromIndex(SoundManager.SourcePoolIndex.Default, i) is not { IsPlaying: true }) free++;
        return free;
    }

    private static void Release(int slot)
    {
        Voices[slot].Channel?.Dispose();
        Voices[slot] = default;
    }

    internal static void Reset()
    {
        for (int i = 0; i < Capacity; i++) Release(i);
    }
}
