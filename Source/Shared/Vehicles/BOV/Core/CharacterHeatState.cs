namespace Vostok.Vehicles.Core;

internal struct CharacterHeatState
{
    internal float Temperature;
    internal bool Initialized;

    internal void Initialize(bool human, bool dead)
    {
        if (Initialized) return;
        Initialized = true; Temperature = dead ? 10f : human ? 33f : 24f;
    }

    internal void Advance(bool human, bool dead, bool water, float dt) => Temperature = dead
        ? HeatBalance.Advance(Temperature, 10f, 0f, 200000f, water ? 1200f : 180f, dt)
        : HeatBalance.Advance(Temperature, water ? 10f : 20f, human ? 120f : 35f, 200000f, water ? 1200f : 9f, dt);
}
