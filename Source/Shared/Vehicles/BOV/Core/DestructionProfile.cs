using System;

namespace Vostok.Vehicles.Core;

internal readonly struct DestructionState
{
    internal readonly float Size;
    internal readonly float Fuel, Propellant;
    internal readonly bool Detonation;
    internal readonly uint Seed;

    internal DestructionState(float size, float fuel, float propellant, bool detonation, uint seed)
    {
        Size = Math.Clamp(size, .3f, 1.6f); Fuel = Math.Clamp(fuel, 0f, 1f); Propellant = Math.Clamp(propellant, 0f, 1f);
        Detonation = detonation; Seed = seed;
    }

    internal byte PackedLoad => (byte)((int)MathF.Round(Fuel * 15f) | (int)MathF.Round(Propellant * 15f) << 4);

    internal static DestructionState Unpack(float size, byte load, bool detonation, uint seed) =>
        new(size, (load & 15) / 15f, (load >> 4) / 15f, detonation, seed);
}

internal readonly struct DestructionProfile
{
    internal const float FuelKg = 1000f, PropellantKg = 300f, ExplosiveKg = 110f;
    internal const float FlashingFuel = .05f;
    internal const float PropellantTnt = .1f, FuelTnt = .02f;
    internal const float ShockScaledDistance = 12f;

    internal readonly float TntKg, BurnedKg;
    internal readonly float ShockRadius, FireballRadius, FireballSeconds;
    internal readonly int Ejecta;
    internal readonly float EjectaSpeed, EjectaCone;
    internal readonly int Tongues, Pops;
    internal readonly float PopSeconds;
    internal readonly float FireSeconds, SmokeRate, SmokeDarkness;
    internal readonly float Lean, VentAlong;
    internal readonly float JetHeight, JetSeconds;
    internal readonly float CapHeight;

    internal DestructionProfile(in DestructionState state)
    {
        float mass = state.Size * state.Size * state.Size;
        float fuel = state.Fuel * FuelKg * mass, propellant = state.Propellant * PropellantKg * mass;
        float explosive = state.Detonation ? state.Propellant * ExplosiveKg * mass : 0f;
        BurnedKg = FlashingFuel * fuel + propellant + .5f * explosive;
        TntKg = explosive + PropellantTnt * propellant + FuelTnt * fuel + .5f;
        float tnt = MathF.Cbrt(TntKg), burned = MathF.Cbrt(MathF.Max(1f, BurnedKg));
        ShockRadius = ShockScaledDistance * tnt;
        FireballRadius = 2.9f * burned;
        FireballSeconds = Math.Clamp(.45f * burned, .5f, 4f);
        Ejecta = (int)MathF.Round(Math.Clamp(6f + 4.5f * tnt * state.Size, 6f, 48f));
        EjectaSpeed = Math.Clamp(20f + 9f * tnt, 20f, 95f);
        EjectaCone = state.Detonation ? 1.35f : .85f;
        Tongues = (int)MathF.Round(Math.Clamp(3f + 6f * state.Fuel + 4f * state.Propellant, 3f, 12f));
        Pops = state.Detonation ? 0 : (int)MathF.Round(state.Propellant * 10f + Unit(state.Seed, 1) * 2f);
        PopSeconds = 1.5f + 4f * state.Propellant;
        FireSeconds = 25f + 65f * state.Fuel + 20f * state.Propellant;
        SmokeRate = 1.2f + 3.2f * state.Fuel + 1.6f * state.Propellant;
        SmokeDarkness = Math.Clamp(.35f + .65f * state.Fuel / MathF.Max(.05f, state.Fuel + .6f * state.Propellant), 0f, 1f);
        Lean = (Unit(state.Seed, 2) * 2f - 1f) * .4f;
        float rear = state.Fuel / MathF.Max(.05f, state.Fuel + state.Propellant);
        VentAlong = Math.Clamp(.55f * rear + (Unit(state.Seed, 3) - .5f) * .35f, -1f, 1f);
        float charge = MathF.Cbrt(MathF.Max(0f, propellant));
        JetHeight = state.Detonation && propellant > 1f ? Math.Clamp(3f + 2.4f * charge, 4f, 26f) : 0f;
        JetSeconds = JetHeight > 0f ? Math.Clamp(.5f + .26f * charge, .6f, 3f) : 0f;
        CapHeight = 4f * FireballRadius * (state.Detonation ? 1f : .7f);
    }

    internal static float Unit(uint seed, uint channel)
    {
        uint h = seed * 2654435761u ^ channel * 40503u;
        h ^= h >> 15; h *= 2246822519u; h ^= h >> 13; h *= 3266489917u; h ^= h >> 16;
        return (h & 0xffffff) / 16777216f;
    }
}
