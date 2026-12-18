using System;
using Vostok.Core;

namespace Vostok.Weather {
    public readonly struct LightColor {
        public readonly float R, G, B;
        public LightColor(float r, float g, float b) { R = r; G = g; B = b; }
        public float Luma => .2126f * R + .7152f * G + .0722f * B;
        public static LightColor Lerp(LightColor a, LightColor b, float t) => new LightColor(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);
        public static LightColor operator *(LightColor c, float k) => new LightColor(c.R * k, c.G * k, c.B * k);
        public static LightColor operator +(LightColor a, LightColor b) => new LightColor(a.R + b.R, a.G + b.G, a.B + b.B);
    }

    public readonly struct SkyLightEnvironment {
        public readonly LightColor Ambient, Sunlight, Moonlight;
        public readonly float SunSample, MoonSample;
        public readonly Vec2 SunDirection, MoonDirection;
        public readonly Vec2 SunIncidence, MoonIncidence;

        public SkyLightEnvironment(LightColor ambient, LightColor sunlight, Vec2 sunDirection, LightColor moonlight, Vec2 moonDirection, float sunDepth = 0, float moonDepth = 0) {
            Ambient = ambient; Sunlight = sunlight; Moonlight = moonlight;
            SunDirection = Vec2.Normalize(sunDirection); MoonDirection = Vec2.Normalize(moonDirection);
            SunSample = Coordinate(sunDirection); MoonSample = Coordinate(moonDirection);
            SunIncidence = Incidence(sunDirection, sunDepth); MoonIncidence = Incidence(moonDirection, moonDepth);
        }
        private SkyLightEnvironment(LightColor ambient, LightColor sunlight, LightColor moonlight, float sunSample, float moonSample,
            Vec2 sunDirection, Vec2 moonDirection, Vec2 sunIncidence, Vec2 moonIncidence) {
            Ambient = ambient; Sunlight = sunlight; Moonlight = moonlight;
            SunSample = sunSample; MoonSample = moonSample;
            SunDirection = sunDirection; MoonDirection = moonDirection;
            SunIncidence = sunIncidence; MoonIncidence = moonIncidence;
        }
        public SkyLightEnvironment WithIntensity(float scale) =>
            new SkyLightEnvironment(Ambient * scale, Sunlight * scale, Moonlight * scale, SunSample, MoonSample, SunDirection, MoonDirection, SunIncidence, MoonIncidence);
        private static Vec2 Incidence(Vec2 projected, float depth) {
            float planar = projected.Length(), length = MathF.Sqrt(planar * planar + depth * depth);
            return length > 1e-8f ? new Vec2(planar / length, depth / length) : default;
        }

        public static SkyLightEnvironment Diffuse(LightColor sky) => new SkyLightEnvironment(sky, default, Vec2.UnitY, default, Vec2.UnitY);
        private static float Coordinate(Vec2 direction) => Math.Clamp((MathF.Atan2(direction.X, direction.Y) / MathF.PI + .5f) * SkyVisibility.Directions - .5f, 0, SkyVisibility.Directions - 1);

        public static float DirectionalVisibility(uint mask, float coordinate) {
            int first = (int)coordinate, second = Math.Min(first + 1, SkyVisibility.Directions - 1);
            float a = (mask >> first) & 1, b = (mask >> second) & 1;
            return a + (b - a) * (coordinate - first);
        }

        public LightColor Evaluate(uint mask) => Ambient * (System.Numerics.BitOperations.PopCount(mask) * (1f / SkyVisibility.Directions))
            + Sunlight * DirectionalVisibility(mask, SunSample) + Moonlight * DirectionalVisibility(mask, MoonSample);
    }

    public static class WeatherLighting {
        public const float AdaptLux = 50f, FullLux = 110000f, MoonlessShare = .60f, SnowReflection = .14f, CloudBreathing = .08f;
        public const float NoonLightMap = .46f;
        public const float AdaptUpSeconds = 1.2f, AdaptDownSeconds = 3.5f;
        private static readonly LightColor Overcast = new LightColor(.74f, .83f, .95f), SkyBlue = new LightColor(.44f, .68f, 1f), Moon = new LightColor(.50f, .68f, 1f);
        private static readonly LightColor LowSun = new LightColor(1f, .65f, .35f), HighSun = new LightColor(1f, .95f, .84f);

        public static float Brightness(float lux) => lux <= 0 ? 0 : Math.Clamp(MathF.Log(1 + lux / AdaptLux) / MathF.Log(1 + FullLux / AdaptLux), 0, 1);

        public static float NightFloor(float moonlight) => moonlight * MoonlessShare * Moon.Luma;
        public static LightColor Outdoor(in WeatherState state, in SolarState sun, double seconds, uint seed, float moonlight,
            float dayLight = NoonLightMap, float moonlessShare = MoonlessShare) {
            float day = Brightness(state.SkyIlluminance);
            float altitude = Math.Clamp(sun.Altitude * (180f / MathF.PI), -6f, 30f), warmth = WeatherNoise.Smooth((altitude + 2f) / 22f);
            LightColor sunlight = LightColor.Lerp(LowSun, HighSun, warmth), clear = LightColor.Lerp(SkyBlue, sunlight, .55f * WeatherNoise.Smooth(altitude / 12f));
            LightColor tint = LightColor.Lerp(Overcast, clear, (1 - Math.Clamp(state.Cloud, 0, 1)) * WeatherNoise.Smooth((altitude + 6f) / 10f));
            float dusk = 1 - WeatherNoise.Smooth((altitude + 6f) / 10f);
            tint = LightColor.Lerp(tint, Moon, dusk);
            float breathing = 1 - CloudBreathing * Math.Clamp(state.Cloud, 0, 1) * (.5f + .5f * WeatherNoise.Value(seed ^ 0x51ed270bu, seconds / 7));
            float snow = 1 + SnowReflection * Math.Clamp(state.Snowfall, 0, 1.2f);
            float moon = MathF.Max(0, MathF.Sin(sun.MoonAltitude)) * sun.MoonPhase * (1 - .6f * Math.Clamp(state.Cloud, 0, 1));
            float night = moonlight * (moonlessShare + (1 - moonlessShare) * MathF.Min(1, 2 * moon));
            float level = night + (1 - night) * day * breathing * snow * dayLight;
            LightColor lit = tint * MathF.Min(1, level);
            float aurora = AuroraLight * PolarSky.AuroraActivity(seed, seconds) * (1 - sun.Twilight) * (1 - .9f * Math.Clamp(state.Cloud, 0, 1));
            return new LightColor(lit.R + Aurora.R * aurora, lit.G + Aurora.G * aurora, lit.B + Aurora.B * aurora);
        }
        public const float AuroraLight = .032f;
        private static readonly LightColor Aurora = new LightColor(.25f, 1f, .55f);

        public static LightColor Skylight(LightColor outdoor, float exposure) => outdoor * Math.Clamp(exposure, 0, 1);

        public const float ClearAirOpticalDepth = .12f;
        public static SkyLightEnvironment Environment(in WeatherState state, in SolarState sun, LightColor outdoor,
            float sunContrast = 1.14f, float moonlessShare = MoonlessShare) {
            float clear = 1 - Math.Clamp(state.Cloud, 0, 1), day = Brightness(state.SkyIlluminance);
            float elevation = MathF.Max(0, MathF.Sin(sun.Altitude));
            // Even in polar snowfall/overcast (cloud ~0.8), filtered solar radiance preserves directional relief & shadows.
            float solarThrough = 0.22f + 0.78f * clear * clear;
            float solar = elevation > 0 ? day * solarThrough * MathF.Exp(-ClearAirOpticalDepth / MathF.Max(0.08f, elevation)) : 0;
            float lunar = (1 - day) * (1 - moonlessShare) * MathF.Min(1, 2 * MathF.Max(0, MathF.Sin(sun.MoonAltitude)) * sun.MoonPhase) * (0.20f + 0.80f * clear * clear);
            float altitude = Math.Clamp(sun.Altitude * (180f / MathF.PI), -6f, 30f), warmth = WeatherNoise.Smooth((altitude + 2f) / 22f);
            LightColor sunTint = LightColor.Lerp(LowSun, HighSun, warmth);
            LightColor skyTint = LightColor.Lerp(Overcast, SkyBlue, 0.28f + clear * .72f);
            float luma = MathF.Max(1e-4f, outdoor.Luma);
            // Physically distinct Arctic shadow vs direct-sun chromaticity (cool cobalt-cerulean sky vs warm polar sun)
            LightColor ambientCol = LightColor.Lerp(outdoor, skyTint * (luma / MathF.Max(1e-4f, skyTint.Luma)), Math.Clamp(solar * 1.15f + .36f * clear + .18f, 0, .86f));
            LightColor sunCol = LightColor.Lerp(outdoor, sunTint * (luma / MathF.Max(1e-4f, sunTint.Luma)), .78f);
            LightColor moonCol = LightColor.Lerp(outdoor, Moon * (luma / MathF.Max(1e-4f, Moon.Luma)), .66f);
            float clearSunShare = Math.Clamp(solar * 1.18f, 0f, 0.64f);
            Vec2 moon = new Vec2(-MathF.Sin(sun.MoonAzimuth) * MathF.Cos(sun.MoonAltitude), MathF.Sin(sun.MoonAltitude));
            return new SkyLightEnvironment(ambientCol * MathF.Max(0, 1 - clearSunShare - lunar) * 0.96f, sunCol * (clearSunShare * sunContrast), new Vec2(-sun.Sun.X, sun.Sun.Y), moonCol * (lunar * 1.10f), moon,
                MathF.Cos(sun.Azimuth) * MathF.Cos(sun.Altitude), MathF.Cos(sun.MoonAzimuth) * MathF.Cos(sun.MoonAltitude));
        }

        public static LightColor Adapt(LightColor current, LightColor target, float dt) {
            float up = 1 - MathF.Exp(-dt / AdaptUpSeconds), down = 1 - MathF.Exp(-dt / AdaptDownSeconds);
            return new LightColor(Step(current.R, target.R, up, down), Step(current.G, target.G, up, down), Step(current.B, target.B, up, down));
        }
        private static float Step(float from, float to, float up, float down) => from + (to - from) * (to > from ? up : down);
    }
}
