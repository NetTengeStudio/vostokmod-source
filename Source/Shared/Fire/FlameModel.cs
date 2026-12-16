using System;

namespace Vostok.Fire {

    public static class FlameModel {

        public const float FuelQStar = .28f;
        public static float Length(float diameter, float qStar) => MathF.Max(.5f * diameter, diameter * (3.7f * MathF.Pow(qStar, .4f) - 1.02f));

        public static float PuffHertz(float diameter) => 1.5f / MathF.Sqrt(MathF.Max(.05f, diameter));

        public const float LeanPerWind = .045f;

        public const int ClockWrap = 1024;
        public const float EmberCoolKelvin = 450f, FlameBaseKelvin = 1750f, FlameTipKelvin = 900f;

        public static float Flicker(uint seed, double clock, float puffHertz) {
            float puff = MathF.Cos(MathF.Tau * puffHertz * (float)(clock % ClockWrap));
            float slow = Weather.WeatherNoise.Value(seed ^ 0x3c6ef372u, clock * 1.6), fast = Weather.WeatherNoise.Value(seed ^ 0xa54ff53au, clock * 5.3);
            return .45f * puff + .35f * slow + .2f * fast;
        }

        public static void Blackbody(float kelvin, out float r, out float g, out float b) {
            float t = Math.Clamp(kelvin, 1000f, 40000f) / 100f;
            float sr = t <= 66 ? 255 : 329.698727446f * MathF.Pow(t - 60, -.1332047592f);
            float sg = t <= 66 ? 99.4708025861f * MathF.Log(t) - 161.1195681661f : 288.1221695283f * MathF.Pow(t - 60, -.0755148492f);
            float sb = t >= 66 ? 255 : t <= 19 ? 0 : 138.5177312231f * MathF.Log(t - 10) - 305.0447927307f;
            r = Linear(sr / 255); g = Linear(sg / 255); b = Linear(sb / 255);
        }
        private static float Linear(float c) { c = Math.Clamp(c, 0, 1); return c <= .04045f ? c / 12.92f : MathF.Pow((c + .055f) / 1.055f, 2.4f); }

        public static float Radiance(float kelvin) { float x = kelvin / 1500f; x *= x; return x * x; }

        public static float EmberKelvin(float launch, float tau, float age) => EmberCoolKelvin + (launch - EmberCoolKelvin) * MathF.Exp(-age / tau);

        public static float Drift(float air, float v0, float drag, float age) => air * age + (v0 - air) * (1 - MathF.Exp(-drag * age)) / drag;
    }
}
