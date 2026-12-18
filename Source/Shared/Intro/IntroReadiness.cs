namespace Vostok.Intro;

internal enum BoardingStep : byte { Wait, Try, Expired }

internal static class IntroReadiness
{
    internal const float BindTimeoutSec = 10f;
    internal const float FirstSnapshotSafetyTimeoutSec = 12f;
    internal const float BarrierTimeoutSec = 14f;
    internal const float HardFallbackSec = 20f;
    internal const float ExpireSec = 28f;

    internal static BoardingStep ReadyToStart(float clock, int ready, int total, bool crewAndAirframeReady)
    {
        if (clock > ExpireSec) return BoardingStep.Expired;
        if (!crewAndAirframeReady) return BoardingStep.Wait;
        if (total > 0 && ready >= total) return BoardingStep.Try;
        if (clock >= BarrierTimeoutSec && ready > 0) return BoardingStep.Try;
        if (clock >= HardFallbackSec) return BoardingStep.Try;
        return BoardingStep.Wait;
    }

    internal static BoardingStep Boarding(float clock, bool synchronized, bool available)
        => ReadyToStart(clock, synchronized ? 1 : 0, 1, available);

    internal static bool AwaitWeather(double waited, double timeout, ref bool reported, out bool warn)
    {
        warn = waited >= timeout && !reported;
        reported |= warn;
        return waited < timeout;
    }
}
