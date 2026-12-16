using System;

namespace Vostok.Bath {

    public readonly struct BathWater {
        public readonly float Litres, Celsius;
        public BathWater(float litres, float celsius) { Litres = litres; Celsius = celsius; }
    }

    public static class BathMath {
        public const float SpecificHeat = 4186f;
        public const float LatentHeat = 2.26e6f;
        public const float KgPerLitre = 1f;
        public const float Boil = 100f;
        public const float LossWattsPerKelvin = 12f;
        public const float FusionHeat = 3.34e5f;
        public const float MeltLitresPerKg = KgPerLitre;

        public static BathWater Heat(BathWater w, float dt, float watts, float ambient) {
            if (w.Litres <= 0) { return new BathWater(0, ambient); }
            float capacity = w.Litres * KgPerLitre * SpecificHeat;
            float loss = LossWattsPerKelvin * (w.Celsius - ambient);
            float celsius = w.Celsius + (watts - loss) * dt / capacity;
            if (celsius < ambient) { celsius = ambient; }
            float litres = w.Litres;
            if (celsius > Boil) {
                float evaporated = (celsius - Boil) * capacity / LatentHeat;
                litres = MathF.Max(0, litres - evaporated / KgPerLitre);
                celsius = Boil;
            }
            return new BathWater(litres, celsius);
        }

        public static bool Heating(BathWater w, float setpoint) => w.Celsius < setpoint;

        public static BathWater Pour(BathWater w, float litres, float sourceCelsius, float capacity, out float accepted) {
            accepted = Math.Clamp(litres, 0, MathF.Max(0, capacity - w.Litres));
            if (accepted <= 0) { return w; }
            float total = w.Litres + accepted;
            return new BathWater(total, (w.Litres * w.Celsius + accepted * sourceCelsius) / total);
        }

        public static BathWater Drain(BathWater w, float dt, float rate) => new BathWater(MathF.Max(0, w.Litres - rate * dt), w.Celsius);

        public static float MeltKg(float energy, float available) => MathF.Max(0, MathF.Min(energy / FusionHeat, available));

        public static float Pumped(float dt, float rate, float available) => MathF.Max(0, MathF.Min(rate * dt, available));

        public static float SurfaceY(float bottom, float height, float litres, float capacity) =>
            bottom + height * Math.Clamp(litres / capacity, 0, 1);

        public static float Submersion(float worldY, float surfaceY) => Math.Clamp((surfaceY - (worldY - 90)) / 180, 0, 1);

        public static void ToLocal(float dx, float dy, float angle, out float x, out float y) {
            float c = MathF.Cos(angle), s = MathF.Sin(angle);
            x = dx * c + dy * s; y = -dx * s + dy * c;
        }

        public static void ToWorld(float x, float y, float angle, out float dx, out float dy) {
            float c = MathF.Cos(angle), s = MathF.Sin(angle);
            dx = x * c - y * s; dy = x * s + y * c;
        }

        public static bool Steaming(BathWater w) => w.Litres > 0 && w.Celsius >= 60;
    }
}
