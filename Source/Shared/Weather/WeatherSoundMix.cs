using System;

namespace Vostok.Weather {

    public static class WeatherSoundMix {
        public const float StormWind = 27f, WindBed = .20f, WindExponent = .52f, GustExponent = .70f;

        public static float Wind(float windSpeed, float gain, float transmission) =>
            gain * transmission * (WindBed + (1 - WindBed) * MathF.Pow(Math.Clamp(windSpeed / StormWind, 0, 1), WindExponent));

        public static float Gust(float windSpeed, float gustiness, float gustPhase, float gain, float transmission) =>
            gain * transmission * MathF.Pow(Math.Clamp(windSpeed / StormWind, 0, 1), GustExponent) * Math.Clamp(gustiness * 2.4f, 0, 1) * (.35f + .65f * Math.Clamp(gustPhase, 0, 1));

        public static float Whistle(float windSpeed, float gustPhase, float gain, float transmission) {
            float speed = Math.Clamp((windSpeed - 5f) / (StormWind - 5f), 0, 1);
            return gain * transmission * transmission * speed * speed * (.72f + .28f * Math.Clamp(gustPhase, 0, 1));
        }
    }
}
