namespace Vostok.Vehicles.Core;

internal static class SuspensionTravel
{
    internal static float Mean(ulong packedCompressions, int wheels)
    {
        if (wheels <= 0) return 0f;
        int count = wheels < 8 ? wheels : 8;
        float sum = 0f;
        for (int i = 0; i < count; i++) sum += (byte)(packedCompressions >> (i * 8)) / 255f;
        return sum / count;
    }
}
