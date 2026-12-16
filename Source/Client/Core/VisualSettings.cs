using System;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;
using Vostok.Rendering;

namespace Vostok.Core {
    public enum VisualQualityTier : byte { Low = 0, Medium = 1, High = 2, Auto = 3 }

    internal static class VisualSettings {
        private static VisualQualityTier requestedTier = VisualQualityTier.High;
        private static VisualQualityTier effectiveTier = VisualQualityTier.High;
        private static float frameTimeEmaMs = 10f;
        private static float autoDegradeTimer, autoUpgradeTimer;

        internal static VisualQualityTier RequestedTier => requestedTier;
        internal static VisualQualityTier EffectiveTier => effectiveTier;
        internal static bool IsLowTier => effectiveTier == VisualQualityTier.Low;
        internal static float SkyVisibilityScale => effectiveTier switch { VisualQualityTier.Low => 0.30f, VisualQualityTier.Medium => 0.38f, _ => 0.50f };
        internal static int SdfWidth => effectiveTier switch { VisualQualityTier.Low => 240, VisualQualityTier.Medium => 384, _ => 480 };
        internal static int SdfHeight => effectiveTier switch { VisualQualityTier.Low => 135, VisualQualityTier.Medium => 216, _ => 270 };
        internal static int SdfDirectSteps => effectiveTier switch { VisualQualityTier.Low => 22, VisualQualityTier.Medium => 28, _ => 34 };
        internal static int SdfLocalSteps => effectiveTier switch { VisualQualityTier.Low => 14, VisualQualityTier.Medium => 18, _ => 24 };
        internal static int SdfSkySteps => effectiveTier switch { VisualQualityTier.Low => 10, VisualQualityTier.Medium => 12, _ => 14 };
        internal static int GiPassCount => effectiveTier switch { VisualQualityTier.Low => 5, VisualQualityTier.Medium => 5, _ => 6 };
        internal static int JfaStartStep => effectiveTier switch { VisualQualityTier.Low => 64, _ => 128 };
        internal static int MaxShadowedLocalLights => effectiveTier switch { VisualQualityTier.Low => 4, VisualQualityTier.Medium => 6, _ => 10 };
        internal static int VolumetricShaftMode => effectiveTier switch { VisualQualityTier.Low => 1, VisualQualityTier.Medium => 1, _ => 2 };
        internal static float CosmeticParticleScale => effectiveTier switch { VisualQualityTier.Low => 0.40f, VisualQualityTier.Medium => 0.65f, _ => 1.0f };
        internal static float SnowShaderDetailMode => effectiveTier switch { VisualQualityTier.Low => 0f, VisualQualityTier.Medium => 1f, _ => 2f };
        internal static bool AllowVehicleSupersampling => effectiveTier == VisualQualityTier.High;
        internal static int BloomMipCount => effectiveTier switch { VisualQualityTier.Low => 2, VisualQualityTier.Medium => 3, _ => 4 };
        internal static bool BloomUseHalfFloat => effectiveTier != VisualQualityTier.Low;
        internal static float SkyTargetScale => effectiveTier switch { VisualQualityTier.Low => 0.40f, VisualQualityTier.Medium => 0.65f, _ => 1.0f };

        internal static void SetQualityTier(VisualQualityTier tier, bool persist = true) {
            requestedTier = tier;
            if (tier != VisualQualityTier.Auto) {
                effectiveTier = tier;
                autoDegradeTimer = autoUpgradeTimer = 0f;
            }
            if (persist) Prefs.Set("visual.quality_tier", tier.ToString());
        }

        internal static void ObserveFrameTimeMs(float ms, float dt) {
            if (requestedTier != VisualQualityTier.Auto || !float.IsFinite(ms) || ms <= 0f || dt <= 0f) return;
            frameTimeEmaMs += (Math.Clamp(ms, 1f, 100f) - frameTimeEmaMs) * Math.Clamp(dt * 3f, 0.02f, 0.25f);
            if (frameTimeEmaMs > 18.5f) {
                autoUpgradeTimer = 0f;
                autoDegradeTimer += dt;
                if (autoDegradeTimer >= 2.0f && effectiveTier > VisualQualityTier.Low) {
                    effectiveTier = effectiveTier == VisualQualityTier.High ? VisualQualityTier.Medium : VisualQualityTier.Low;
                    autoDegradeTimer = 0f;
                }
            } else if (frameTimeEmaMs < 11.5f) {
                autoDegradeTimer = 0f;
                autoUpgradeTimer += dt;
                if (autoUpgradeTimer >= 6.0f && effectiveTier < VisualQualityTier.High) {
                    effectiveTier = effectiveTier == VisualQualityTier.Low ? VisualQualityTier.Medium : VisualQualityTier.High;
                    autoUpgradeTimer = 0f;
                }
            } else {
                autoDegradeTimer = MathF.Max(0f, autoDegradeTimer - dt * 0.5f);
                autoUpgradeTimer = MathF.Max(0f, autoUpgradeTimer - dt * 0.5f);
            }
        }

        internal static void LoadQualityPref() {
            string saved = Prefs.Text("visual.quality_tier", "High");
            if (Enum.TryParse<VisualQualityTier>(saved, true, out VisualQualityTier parsed)) {
                requestedTier = parsed;
                effectiveTier = parsed == VisualQualityTier.Auto ? VisualQualityTier.High : parsed;
            }
        }
        private sealed class WatchedBool : BooleanSetting {
            private readonly Action<bool> onChanged;
            internal WatchedBool(Identifier id, bool def, LocalizedString label, Action<bool> onChanged) : base(id, def, label) {
                this.onChanged = onChanged;
                ShowInUI = true;
                SyncMode = SettingSyncMode.NoSync;
            }
            public override void Set(bool newValue) { base.Set(newValue); onChanged(Value); }
            public override void Load(XElement element) { base.Load(element); onChanged(Value); }
            public override void ResetToDefault() { base.ResetToDefault(); onChanged(Value); }
            public override void Apply() { base.Apply(); onChanged(Value); }
        }

        private sealed class WatchedFloat : FloatSetting {
            private readonly float min, max, fallback;
            private readonly Action<float> onChanged;
            internal WatchedFloat(Identifier id, float def, float min, float max, float step, LocalizedString label, Action<float> onChanged) : base(id, def, label) {
                this.min = min; this.max = max; fallback = def; this.onChanged = onChanged;
                Range = new Vector2(min, max);
                StepValue = step;
                UseSlider = true;
                ShowInUI = true;
                SyncMode = SettingSyncMode.NoSync;
            }
            private void Notify() => onChanged(float.IsFinite(Value) ? Math.Clamp(Value, min, max) : fallback);
            public override void Set(float newValue) { base.Set(newValue); Notify(); }
            public override void Load(XElement element) { base.Load(element); Notify(); }
            public override void ResetToDefault() { base.ResetToDefault(); Notify(); }
            public override void Apply() { base.Apply(); Notify(); }
        }

        internal static bool BloomEnabled { get; private set; } = true;
        internal static float BloomIntensity { get; private set; } = 1f;
        internal static float BloomThreshold { get; private set; } = 1f;
        internal static float BloomRadius { get; private set; } = 1f;
        internal static float BarrelBloom { get; private set; } = 1f;
        internal static float BarrelEmberBloom { get; private set; } = 1f;
        internal static float BarrelLight { get; private set; } = 1f;
        internal static float BarrelSmoke { get; private set; } = 1f;
        internal static bool SnowBloomFilter { get; private set; } = true;
        internal static float WeatherHaloBloom { get; private set; } = 1f;
        internal static float SkyLightIntensity { get; private set; } = 1f;
        internal static float VehicleGlowBloom { get; private set; } = 1f;
        internal static float ExplosionBloom { get; private set; } = 1f;
        internal static bool MotionBlurEnabled { get; private set; } = true;

        internal static void Mount(ISettingsService settings) {
            ResetDefaults();
            LoadQualityPref();
            ModCommands.Register("vostok_quality", "low|medium|high|auto", args => {
                if (args is { Length: 1 } && Enum.TryParse<VisualQualityTier>(args[0], true, out VisualQualityTier t)) {
                    SetQualityTier(t, true);
                    ModLog.Message($"Vostok visual quality set to {requestedTier} (effective: {effectiveTier})");
                } else {
                    ModLog.Message($"Current visual quality: {requestedTier} (effective: {effectiveTier}). Usage: vostok_quality low|medium|high|auto");
                }
            });
            if (settings == null) return;
            RegBool(settings, "bloomEnabled", true, v => { BloomEnabled = v; Weather.SnowBloomBridge.ReconsiderPrimaryBloom(); });
            RegFloat(settings, "bloomIntensity", 1f, 0f, 2f, 0.05f, v => { BloomIntensity = v; Weather.SnowBloomBridge.ReconsiderPrimaryBloom(); });
            RegFloat(settings, "bloomThreshold", 1f, 0f, 2f, 0.05f, v => BloomThreshold = v);
            RegFloat(settings, "bloomRadius", 1f, 0.25f, 2f, 0.05f, v => BloomRadius = v);
            RegFloat(settings, "barrelBloom", 1f, 0f, 2f, 0.05f, v => BarrelBloom = v);
            RegFloat(settings, "barrelEmberBloom", 1f, 0f, 2f, 0.05f, v => BarrelEmberBloom = v);
            RegFloat(settings, "barrelLight", 1f, 0f, 2f, 0.05f, v => BarrelLight = v);
            RegFloat(settings, "barrelSmoke", 1f, 0f, 2f, 0.05f, v => BarrelSmoke = v);
            RegBool(settings, "snowBloomFilter", true, v => SnowBloomFilter = v);
            RegFloat(settings, "weatherHaloBloom", 1f, 0f, 2f, 0.05f, v => WeatherHaloBloom = v);
            RegFloat(settings, "skyLightIntensity", 1f, 0.25f, 2f, 0.05f, v => SkyLightIntensity = v);
            RegFloat(settings, "vehicleGlowBloom", 1f, 0f, 2f, 0.05f, v => VehicleGlowBloom = v);
            RegFloat(settings, "explosionBloom", 1f, 0f, 2f, 0.05f, v => ExplosionBloom = v);
            RegBool(settings, "motionBlurEnabled", true, v => { MotionBlurEnabled = v; MotionBlur.Enabled = v; });
        }

        internal static void Release() => ResetDefaults();

        private static LocalizedString Label(string name) =>
            TextManager.Get($"vostok.visual.{name}").Fallback(TextManager.Get($"config.vostokmod.{name}.name").Fallback(name));

        private static void RegBool(ISettingsService s, string name, bool def, Action<bool> apply) {
            var setting = new WatchedBool(name.ToIdentifier(), def, Label(name), apply);
            s.RegisterSetting(setting);
            apply(def);
        }

        private static void RegFloat(ISettingsService s, string name, float def, float min, float max, float step, Action<float> apply) {
            var setting = new WatchedFloat(name.ToIdentifier(), def, min, max, step, Label(name), apply);
            s.RegisterSetting(setting);
            apply(def);
        }

        private static void ResetDefaults() {
            BloomEnabled = true;
            BloomIntensity = 1f;
            BloomThreshold = 1f;
            BloomRadius = 1f;
            BarrelBloom = 1f;
            BarrelEmberBloom = 1f;
            BarrelLight = 1f;
            BarrelSmoke = 1f;
            SnowBloomFilter = true;
            WeatherHaloBloom = 1f;
            SkyLightIntensity = 1f;
            VehicleGlowBloom = 1f;
            ExplosionBloom = 1f;
            MotionBlurEnabled = true;
            MotionBlur.Enabled = true;
        }
    }
}
