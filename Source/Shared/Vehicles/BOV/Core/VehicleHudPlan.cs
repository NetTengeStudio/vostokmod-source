using System;

namespace Vostok.Vehicles.Core;

internal static class VehicleHudPlan
{
    internal const int GridColumns = 11;
    internal const float CellWidth = 32f, RowHeight = 19f;

    private static readonly float[] NiceSteps = [5f, 10f, 15f, 20f, 25f, 50f, 100f];

    internal static float DialScale(float maximum, int preferredTicks, out int ticks, out float step)
    {
        maximum = float.IsFinite(maximum) && maximum > 0f ? maximum : 1f;
        step = NiceSteps[^1];
        foreach (float candidate in NiceSteps)
            if (maximum / candidate <= preferredTicks + 1) { step = candidate; break; }
        ticks = Math.Max(1, (int)MathF.Ceiling(maximum / step - 1e-4f));
        return ticks * step;
    }

    internal static int ModuleGrid(ulong present, int moduleCount, Span<byte> output)
    {
        int count = 0;
        for (int module = 0; module < moduleCount && module < 64 && count < output.Length; module++)
            if ((present >> module & 1) != 0) output[count++] = (byte)module;
        return count;
    }
}
