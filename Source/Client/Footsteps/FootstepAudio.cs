using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Footsteps {
    public static class FootstepAudio {
        private static readonly SoundSwitch Walking = new SoundSwitch(
            new SoundCue(FootstepConfig.Bank("step")),
            new SoundCue(FootstepConfig.Bank("stepmetal")),
            new SoundCue(FootstepConfig.Bank("snowstep")),
            new SoundCue(FootstepConfig.Bank("snowdeep")));

        private static readonly SoundSwitch Running = new SoundSwitch(
            new SoundCue(FootstepConfig.Bank("run")),
            new SoundCue(FootstepConfig.Bank("runmetal")),
            new SoundCue(FootstepConfig.Bank("snowrun")),
            new SoundCue(FootstepConfig.Bank("snowdeep")));

        public static void Warm() {
            Walking.Warm();
            Running.Warm();
        }

        public static bool Audible(Vector2 worldPosition) {
            if (GameMain.SoundManager == null) { return false; }
            Vector3 listener = GameMain.SoundManager.ListenerPosition;
            return Vector2.DistanceSquared(new Vector2(listener.X, listener.Y), worldPosition) <=
                FootstepConfig.Range * FootstepConfig.Range;
        }

        public static void Play(FootstepMaterial material, bool running, Vector2 worldPosition, Hull hullGuess,
            float snowDepth = 0f, float snowCompaction = .5f, float snowSinkage = 0f) {
            SoundSwitch bank = running ? Running : Walking;
            float gain = material switch {
                FootstepMaterial.Snow => running ? FootstepConfig.SnowRunGain : FootstepConfig.SnowWalkGain,
                FootstepMaterial.DeepSnow => running ? FootstepConfig.DeepSnowRunGain : FootstepConfig.DeepSnowWalkGain,
                _ => running ? FootstepConfig.RunGain : FootstepConfig.WalkGain
            };
            float pitch = FootstepConfig.Pitch();
            if (material is FootstepMaterial.Snow or FootstepMaterial.DeepSnow) {
                float packed = Math.Clamp(snowCompaction, 0f, 1f);
                float compression = Math.Clamp(snowSinkage / .145f, 0f, 1f);
                pitch *= .91f + .19f * packed - .07f * compression;
                gain *= .81f + .20f * Math.Clamp(snowDepth / .32f, 0f, 1f) + .26f * compression;
            }
            bank.Of((int)material).PlayOnce(
                gain,
                worldPosition,
                FootstepConfig.Range,
                pitch,
                hullGuess);
        }

        internal static void RollSnow(Vector2 hub, float packed, float depth) {
            float gain = FootstepConfig.DeepSnowWalkGain * (.07f + .14f * Math.Clamp(depth / .18f, 0, 1));
            Walking.Of((int)FootstepMaterial.DeepSnow).PlayOnce(gain, hub, FootstepConfig.Range, .72f + .13f * packed, null);
        }

        public static void Release() {
            Walking.Release();
            Running.Release();
        }
    }
}
