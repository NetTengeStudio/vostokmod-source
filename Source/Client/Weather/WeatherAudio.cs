using System;
using Barotrauma;
using Barotrauma.Sounds;
using Vostok.Core;

namespace Vostok.Weather {
    internal static class WeatherAudio {
        private const int Wind = 0, Gust = 1, Whistle = 2, Siren = 3, Count = 4;
        private const float RetrySeconds = 1;
        private static readonly SoundChannel[] channels = new SoundChannel[Count];
        private static readonly float[] levels = new float[Count];
        private static readonly float[] retry = new float[Count];
        private static float smoothExposure = 1;
        private static bool alarm, exposureReady;

        internal static void Start() { Release(); Warm(); }
        internal static bool Warmed {
            get {
                if (!SoundStore.Ready || WeatherService.Config is not { } c) return true;
                return Ready(c.WindSound) && Ready(c.GustSound) && Ready(c.WhistleSound) && Ready(c.SirenSound);
            }
        }
        private static void Warm() {
            if (!SoundStore.Ready || WeatherService.Config is not { } c) return;
            WarmFile(c.WindSound); WarmFile(c.GustSound); WarmFile(c.WhistleSound); WarmFile(c.SirenSound);
        }
        private static void WarmFile(string path) { if (!string.IsNullOrEmpty(path)) SoundStore.File(path); }
        private static bool Ready(string path) {
            if (string.IsNullOrEmpty(path) || ModAssets.Resolve(path).Length == 0) return true;
            Sound sound = SoundStore.File(path);
            return sound == null || !sound.Loading;
        }
        internal static void Step(float dt) {
            if (!SoundStore.Ready || WeatherService.Grid == null) return;
            WeatherState s = WeatherService.Current; WeatherConfig c = WeatherService.Config;
            var listener = Cinematics.CinematicClient.BlocksInput ? GameMain.GameScreen.Cam.Position :
                Character.Controlled?.WorldPosition ?? GameMain.GameScreen.Cam.Position;
            var point = WeatherMap.Local(listener);
            int at = WeatherService.Grid.Index(point.X, point.Y);

            float rawExposure = WeatherService.InZone(listener) ? WeatherService.Grid.ExposureShown(at) : 1;
            if (!exposureReady) { smoothExposure = rawExposure; exposureReady = true; }
            else smoothExposure += (rawExposure - smoothExposure) * (1 - MathF.Exp(-dt * 6));
            float cabin = WeatherBov.EnvironmentGain(out bool cabinMuffled);
            float indoor = 1 - smoothExposure;
            float transmission = c.IndoorTransmission + (1 - c.IndoorTransmission) * smoothExposure;
            float speed = Math.Clamp(s.WindSpeed / WeatherSoundMix.StormWind, 0, 1);
            float gustSlow = .5f + .5f * WeatherNoise.Value(WeatherService.Director.Seed ^ 0x672f14a9u, WeatherService.Clock.Seconds / 4.2);
            float gustFast = .5f + .5f * WeatherNoise.Value(WeatherService.Director.Seed ^ 0x2c1b3c6du, WeatherService.Clock.Seconds / 1.7);
            float localSpeed = WeatherClient.Airflow != null && at >= 0
                ? WeatherClient.Airflow.Sample(point).Length() : s.WindSpeed;
            float lee = Math.Clamp(localSpeed / MathF.Max(1.5f, s.WindSpeed), .23f, 1.22f);
            float gust = Math.Clamp((gustSlow * .72f + gustFast * .28f) * (.52f + .48f * lee), 0, 1);
            bool warning = !WeatherService.OutsideWorkAllowed || s.Warning > .5f;
            if (warning && !alarm) {
                Sound sirenSound = string.IsNullOrEmpty(c.SirenSound) ? null : SoundStore.File(c.SirenSound);
                if (sirenSound != null && !sirenSound.Loading) {
                    channels[Siren]?.Dispose(); channels[Siren] = sirenSound.Play(c.SirenGain);
                    alarm = true;
                }
            } else if (!warning) { alarm = false; }
            for (int i = 0; i < Siren; i++) Keep(i, LoopPath(i, c), dt);
            Span<float> gains = stackalloc float[Count];
            float driftFactor = Math.Clamp(.75f + .55f * s.Drifting + .25f * s.Snowfall, .75f, 1.45f);
            gains[Wind] = WeatherSoundMix.Wind(s.WindSpeed, c.WindGain, transmission);
            gains[Gust] = WeatherSoundMix.Gust(s.WindSpeed, s.Gustiness, gust, c.GustGain, transmission * (.65f + .35f * smoothExposure)) * driftFactor;
            gains[Whistle] = WeatherSoundMix.Whistle(s.WindSpeed, gust, c.WhistleGain, transmission) * (.85f + .35f * s.Drifting);
            gains[Siren] = c.SirenGain;
            float slew = 1 - MathF.Exp(-dt * 10);
            float outdoorPitch = .93f + .13f * speed + .08f * gust * s.Gustiness;
            float indoorPitch = 1 - .22f * indoor;
            for (int i = 0; i < channels.Length; i++) {
                SoundChannel channel = channels[i]; if (channel?.IsPlaying != true) continue;
                float target = i == Siren ? gains[i] : gains[i] * cabin;
                levels[i] += (target - levels[i]) * slew;
                channel.Gain = levels[i];
                bool muffled = i != Siren && (cabinMuffled || smoothExposure < c.MuffleBelowExposure);
                channel.Muffled = muffled;
                if (i != Siren) {
                    float pitch = i == Whistle ? outdoorPitch * (1 - .30f * indoor) : outdoorPitch * indoorPitch;
                    channel.FrequencyMultiplier = Math.Clamp(cabinMuffled ? pitch * .86f : pitch, .62f, 1.25f);
                }
            }
        }

        private static void Keep(int i, string path, float dt) {
            if (channels[i]?.IsPlaying == true) return;
            retry[i] -= dt;
            if (retry[i] > 0) return;
            retry[i] = RetrySeconds;
            Sound sound = SoundStore.File(path);
            if (sound == null) return;
            if (sound.Loading) { retry[i] = 0; return; }
            channels[i]?.Dispose();
            channels[i] = sound.Play(0);
            if (channels[i] != null) channels[i].Looping = true;
        }
        private static string LoopPath(int i, WeatherConfig c) => i == Wind ? c.WindSound : i == Gust ? c.GustSound : c.WhistleSound;
        internal static void Release() {
            for (int i = 0; i < channels.Length; i++) { channels[i]?.Dispose(); channels[i] = null; levels[i] = 0; retry[i] = 0; }
            alarm = false; exposureReady = false; smoothExposure = 1;
        }
    }
}
