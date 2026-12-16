using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Physics;
using HarmonyLib;

namespace Vostok.Vehicles;

internal static class VehicleRadioAudio
{
    private const float SampleRate = 48000f;

    private struct Biquad
    {
        private float b0, b1, b2, a1, a2, z1, z2;

        internal static Biquad LowPass(float frequency, float q) => Design(frequency, q, 0, 0);
        internal static Biquad HighPass(float frequency, float q) => Design(frequency, q, 0, 1);
        internal static Biquad Peak(float frequency, float q, float gainDb) => Design(frequency, q, gainDb, 2);
        internal static Biquad BandPass(float frequency, float q) => Design(frequency, q, 0, 3);

        private static Biquad Design(float frequency, float q, float gainDb, int kind)
        {
            float w = 2 * MathF.PI * frequency / SampleRate, cos = MathF.Cos(w), alpha = MathF.Sin(w) / (2 * q);
            float b0, b1, b2, a0, a1, a2;
            switch (kind)
            {
                case 0: b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = b0; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case 1: b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = b0; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case 2:
                    float amplitude = MathF.Pow(10, gainDb / 40);
                    b0 = 1 + alpha * amplitude; b1 = -2 * cos; b2 = 1 - alpha * amplitude;
                    a0 = 1 + alpha / amplitude; a1 = -2 * cos; a2 = 1 - alpha / amplitude; break;
                default: b0 = alpha; b1 = 0; b2 = -alpha; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
            }
            return new Biquad { b0 = b0 / a0, b1 = b1 / a0, b2 = b2 / a0, a1 = a1 / a0, a2 = a2 / a0 };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float Process(float x)
        {
            float y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            return y;
        }
    }

    private sealed class Channel
    {
        internal Biquad High1 = Biquad.HighPass(300, .541f), High2 = Biquad.HighPass(300, 1.307f);
        internal Biquad Low1 = Biquad.LowPass(3400, .541f), Low2 = Biquad.LowPass(3400, 1.307f);
        internal Biquad Presence = Biquad.Peak(1800, 1f, 4f);
        internal Biquad Static = Biquad.BandPass(2200, .7f);
        internal float Envelope, Gate;
        internal uint Noise = 0x963EA1u;
        internal int Crackle;
    }

    private const float AttackCoefficient = .0069f, ReleaseCoefficient = .00017f;
    private const float Threshold = .125f, Ratio = 4f, Makeup = 2.2f, Drive = 1.6f, StaticLevel = .012f;
    private static ConditionalWeakTable<object, Channel> channels = new();

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Barotrauma.Sounds.VoipSound), "ApplyFilters"), prefix: new HarmonyMethod(typeof(VehicleRadioAudio), nameof(Process)));
    }

    private static bool Process(object __instance, Client ___client, short[] buffer, int readSamples)
    {
        if (buffer == null || readSamples <= 0 || readSamples > buffer.Length ||
            !VehicleRadio.Route(___client?.Character, Character.Controlled, out bool handled, out _) || !handled) return true;
        Channel c = channels.GetValue(__instance, static _ => new Channel());
        float gain = VehicleClientSettings.RadioVolume * VehicleConcussion.Hearing;
        for (int i = 0; i < readSamples; i++)
        {
            float x = buffer[i] / 32768f;
            x = c.High2.Process(c.High1.Process(x));
            x = c.Low2.Process(c.Low1.Process(x));
            x = c.Presence.Process(x);

            float level = MathF.Abs(x);
            c.Envelope += (level - c.Envelope) * (level > c.Envelope ? AttackCoefficient : ReleaseCoefficient);
            float compression = c.Envelope > Threshold ? (Threshold + (c.Envelope - Threshold) / Ratio) / c.Envelope : 1f;
            c.Gate += ((c.Envelope > .004f ? 1f : 0f) - c.Gate) * .0015f;

            c.Noise ^= c.Noise << 13; c.Noise ^= c.Noise >> 17; c.Noise ^= c.Noise << 5;
            float white = (c.Noise & 65535) / 32767.5f - 1f;
            if (c.Crackle > 0) c.Crackle--;
            else if ((c.Noise >> 20) == 0) c.Crackle = 24 + (int)(c.Noise & 63);
            float noise = c.Static.Process(white) * StaticLevel * (c.Crackle > 0 ? 6f : 1f) * c.Gate;

            float output = MathF.Tanh((x * compression * Makeup + noise) * Drive * gain) / MathF.Tanh(Drive);
            buffer[i] = (short)Math.Clamp((int)(output * 32767), short.MinValue, short.MaxValue);
        }
        return false;
    }

    internal static void Reset() => channels = new ConditionalWeakTable<object, Channel>();
}
