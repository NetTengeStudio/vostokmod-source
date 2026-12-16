using System;
using Vostok.Core;

namespace Vostok.Weather.Snow;

internal readonly record struct RotorSnowSample(int X, int Y, short WindX, short WindY, ushort Grams)
{
    internal Vec2 Position => new(X * .05f, Y * .05f);
    internal Vec2 Wind => new(WindX * .05f, WindY * .05f);
    internal float Mass => Grams * .001f;
}

internal sealed class RotorSnowLift
{
    internal const int MaximumSamples = 32;
    private const float CellSize = .75f, Interval = .10f;
    private struct Cell
    {
        internal int X, Y;
        internal float Mass;
        internal Vec2 PositionSum, WindSum;
    }

    private readonly Cell[] cells = new Cell[MaximumSamples];
    private readonly RotorSnowSample[] staging = new RotorSnowSample[MaximumSamples];
    private int count;
    private float elapsed;

    internal void Record(Vec2 position, Vec2 wind, float mass)
    {
        if (!(mass > 0) || !float.IsFinite(mass + position.X + position.Y + wind.X + wind.Y)) return;
        int x = (int)MathF.Floor(position.X / CellSize), y = (int)MathF.Floor(position.Y / CellSize);
        int smallest = 0, slot = 0;
        for (; slot < count; slot++)
        {
            if (cells[slot].X == x && cells[slot].Y == y) break;
            if (cells[slot].Mass < cells[smallest].Mass) smallest = slot;
        }
        if (slot == count)
        {
            if (count < cells.Length) count++;
            else
            {
                if (cells[smallest].Mass >= mass) return;
                slot = smallest;
            }
            cells[slot] = new Cell { X = x, Y = y };
        }
        ref Cell cell = ref cells[slot];
        cell.Mass += mass;
        cell.PositionSum += position * mass;
        cell.WindSum += wind * mass;
    }

    internal ReadOnlySpan<RotorSnowSample> Finish(float seconds)
    {
        elapsed += seconds;
        if (elapsed < Interval) return default;
        elapsed %= Interval;
        int samples = 0;
        for (int i = 0; i < count;)
        {
            ref Cell cell = ref cells[i];
            int grams = (int)MathF.Min(ushort.MaxValue, MathF.Floor(cell.Mass * 1000f));
            if (grams == 0) { i++; continue; }
            Vec2 position = cell.PositionSum / cell.Mass, wind = cell.WindSum / cell.Mass;
            staging[samples++] = new RotorSnowSample(
                (int)MathF.Round(position.X * 20f), (int)MathF.Round(position.Y * 20f),
                Signed(wind.X), Signed(wind.Y), (ushort)grams);
            cells[i] = cells[--count];
        }

        return staging.AsSpan(0, samples);
    }

    private static short Signed(float velocity) => (short)Math.Clamp(MathF.Round(velocity * 20), short.MinValue, short.MaxValue);
}
