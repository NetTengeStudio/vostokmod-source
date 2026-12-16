using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Physics;
using HarmonyLib;

namespace Vostok.Vehicles;

internal static class VehicleCabinVoice
{
    private const int SampleRate = 48000;
    private static readonly int[] TapDelays = { SampleRate * 3 / 1000, SampleRate * 55 / 10000, SampleRate * 87 / 10000 };
    private static readonly float[] TapGains = { .14f, .08f, .045f };
    private const int Line = 1024;

    private sealed class State
    {
        internal float HighIn, HighOut, Low1, Low2, Peak1, Peak2, Wet;
        internal readonly float[] Delay = new float[Line];
        internal int Cursor;
    }
    private static ConditionalWeakTable<object, State> states = new();

    internal static void Install(Harmony harmony)
    {
        if (AccessTools.Method(typeof(Barotrauma.Sounds.VoipSound), "ApplyFilters") is not { } target) return;
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(VehicleCabinVoice), nameof(Colour)));
    }

    private static float Seal(Item vehicle)
    {
        if (vehicle.GetComponent<VostokVehicleComponent>() is not { } tracked) return 0;
        float opening = MathF.Max(tracked.Tactical.HatchFraction, 1 - tracked.Modules.Health(VehicleModuleId.HullSide));
        return Math.Clamp(1 - opening * 1.6f, 0, 1);
    }

    private static void Colour(object __instance, Client ___client, short[] buffer, int readSamples)
    {
        if (buffer == null || readSamples <= 0 || readSamples > buffer.Length || ___client?.Character is not { } speaker ||
            !VostokVehicleRiderComponent.TryGetSeat(speaker, out Item vehicle, out _)) return;
        float seal = Seal(vehicle);
        State s = states.GetValue(__instance, static _ => new State());
        bool sameCabin = VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item mine, out _) && mine == vehicle;
        float target = seal * VehicleClientSettings.CabinVoice;
        if (target <= .001f && s.Wet <= .001f) return;
        for (int i = 0; i < readSamples; i++)
        {
            s.Wet += (target - s.Wet) * .0005f;
            float x = buffer[i] / 32768f;
            float y;
            if (sameCabin)
            {
                s.HighOut = .9680f * (s.HighOut + x - s.HighIn); s.HighIn = x;
                s.Low1 += .3f * (s.HighOut - s.Low1); s.Low2 += .3f * (s.Low1 - s.Low2);
                s.Peak1 += .06f * (s.Low2 - s.Peak1); s.Peak2 += .06f * (s.Peak1 - s.Peak2);
                float boxed = s.Low2 + (s.Peak1 - s.Peak2) * 1.6f;
                float echo = 0;
                for (int t = 0; t < TapDelays.Length; t++) echo += s.Delay[(s.Cursor - TapDelays[t] + Line) % Line] * TapGains[t];
                s.Delay[s.Cursor] = boxed; s.Cursor = (s.Cursor + 1) % Line;
                y = x + (boxed + echo - x) * s.Wet;
            }
            else
            {
                s.Low1 += .12f * (x - s.Low1); s.Low2 += .12f * (s.Low1 - s.Low2);
                y = x + (s.Low2 * .55f - x) * s.Wet;
            }
            buffer[i] = (short)Math.Clamp((int)(y * 32767), short.MinValue, short.MaxValue);
        }
    }
    internal static void Reset() => states = new ConditionalWeakTable<object, State>();
}
