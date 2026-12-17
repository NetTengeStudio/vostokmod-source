namespace Vostok.Intro;

internal enum BoardingStep : byte { Wait, Try, Expired }

internal static class IntroReadiness
{
    internal static BoardingStep Boarding(float clock, bool synchronized, bool available)
    {
        if (clock > 32f) return BoardingStep.Expired;
        return available && (synchronized || clock >= 28f) ? BoardingStep.Try : BoardingStep.Wait;
    }

    internal static bool AwaitWeather(double waited, double timeout, ref bool reported, out bool warn)
    {
        warn = waited >= timeout && !reported;
        reported |= warn;
        return waited < timeout;
    }
}
