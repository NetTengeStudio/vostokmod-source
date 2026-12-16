using System;

namespace Vostok.Weather {
    public static class PolarExposure {
        public static float WindChill(float temperature, float windMetresPerSecond) {
            float kph = MathF.Max(0f, windMetresPerSecond) * 3.6f;
            if (temperature > 0f || kph <= 0f) return temperature;
            if (kph >= 4.8f) {
                float v = MathF.Pow(kph, 0.16f);
                return 13.12f + 0.6215f * temperature - 11.37f * v + 0.3965f * temperature * v;
            }
            // Exact C1-continuous Hermite cubic join on [0, 4.8 km/h]: eliminates the 6.7C NWS jump!
            // Matches f(0)=T, f'(0)=0, f(1)=W(4.8), f'(1)=4.8*W'(4.8).
            const float k0 = 4.8f;
            float v0 = MathF.Pow(k0, 0.16f);
            float w1 = 13.12f + 0.6215f * temperature - 11.37f * v0 + 0.3965f * temperature * v0;
            float m1 = 0.16f * (-11.37f + 0.3965f * temperature) * v0; // k0 * dW/dk at k0
            float u = kph / k0;
            float u2 = u * u, u3 = u2 * u;
            float h00 = 2f * u3 - 3f * u2 + 1f;
            float h01 = -2f * u3 + 3f * u2;
            float h11 = u3 - u2;
            return h00 * temperature + h01 * w1 + h11 * m1;
        }
        public const float LegLengthPerDeepSnow = 1.5f;
        public static float SnowWading(float sinkage, float deepSnow) {
            if (!float.IsFinite(sinkage) || sinkage <= 0) return 1;
            float immersion = Math.Min(1.4f, sinkage / (deepSnow * LegLengthPerDeepSnow));
            return 1 / (1 + immersion * (1 + immersion));
        }
        public static bool FlightAllowed(in WeatherState state, WeatherConfig config) => state.WindSpeed < config.StormWind && state.Visibility >= config.FlightVisibility && state.Regime != WeatherRegime.Storm;
    }
}
