using System;
using System.Collections.Generic;
using System.IO;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Lights;
using Barotrauma.Particles;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Fire {
    internal static class BarrelFire {
        private const string Tag = "barreldeconstructor";
        private const string Kind = "barrel_erc";
        private const float Breath = .14f, LightFloor = .35f, KindleSeconds = 1.4f, SmotherSeconds = .7f, RimShare = .84f;
        private const float EmberChance = .7f, EmberBrightness = 5f, SmokeOpacity = .5f, MaximumTilt = .9f;
        private const int EmberSlots = 64, SmokeSlots = 18;
        private const float CullMargin = 400;
        private static readonly Identifier[] Replaced = { "flame_barrel".ToIdentifier(), "DarkSmoke".ToIdentifier() };

        private sealed class Burn {
            internal Item Item;
            internal Color BaseColor;
            internal float BaseRange, Vigour, Seed, Radiance;
            internal double Offset;
        }
        private static readonly Dictionary<Item, Burn> burning = new Dictionary<Item, Burn>();
        private static readonly List<Burn> drawn = new List<Burn>();
        private static readonly List<Item> stale = new List<Item>();
        private static FlameRenderer renderer;
        private static bool broken, smoked, glowed;
        private static int watch = -1;
        private static double previous = double.NaN;

        internal static float Radiance(Item item) => burning.TryGetValue(item, out var burn) ? burn.Radiance : 0f;

        internal static void Step() {
            if (watch < 0) { watch = Tagged.Watch(Tag.ToIdentifier()); }
            IReadOnlyList<Item> items = Tagged.Of(watch);
            double time = Timing.TotalTime;
            float dt = double.IsNaN(previous) ? 0 : (float)Math.Clamp(time - previous, 0, .1);
            previous = time;
            for (int i = 0; i < items.Count; i++) {
                Item item = items[i];
                if (item.Removed || item.Prefab.Identifier != Kind.ToIdentifier()) { continue; }
                var burner = item.GetComponent<LightComponent>();
                LightSource light = burner?.Light;
                if (light == null) { continue; }
                if (!burning.TryGetValue(item, out Burn burn)) {
                    Suppress(item);
                    uint id = WeatherNoise.Hash((uint)item.ID * 2654435761u);
                    burn = new Burn { Item = item, BaseColor = light.Color, BaseRange = light.Range, Seed = (id & 0xffff) / 65536f * 40f, Offset = (id >> 16) / 65536.0 * 20 };
                    burning[item] = burn;
                }
                // Renderer culling and native flicker can temporarily disable
                // LightSource. The component switch owns ignition.
                bool lit = burner.IsOn && !item.InWater && item.Condition > 0;
                float rate = lit ? KindleSeconds : SmotherSeconds;
                burn.Vigour += ((lit ? 1 : 0) - burn.Vigour) * (1 - MathF.Exp(-dt / rate));
                if (!lit && burn.Vigour < .004f) { burn.Vigour = 0; }
                if (!lit && burn.Vigour <= 0) { burn.Radiance = 0; continue; }
                float diameter = item.Rect.Width / 100f;
                float flicker = FlameModel.Flicker(WeatherNoise.Hash((uint)item.ID), time + burn.Offset, FlameModel.PuffHertz(diameter));
                burn.Radiance = burn.Vigour * (.88f + .11f * flicker + .035f * MathF.Sin((float)time * 7.1f + burn.Seed));
                float lightScale = VisualSettings.BarrelLight;
                if (lightScale <= 0.001f) {
                    light.Range = 0f;
                    light.Color = new Color(burn.BaseColor.R, burn.BaseColor.G, burn.BaseColor.B, (byte)0);
                } else {
                    light.Range = MathF.Max(1f, MathF.Min(360f, burn.BaseRange) * (LightFloor + (1 - LightFloor) * burn.Vigour) * (1 + Breath * flicker) * lightScale);
                    light.Color = new Color(burn.BaseColor.R, burn.BaseColor.G, burn.BaseColor.B,
                        (byte)Math.Clamp((int)MathF.Round(burn.BaseColor.A * Math.Min(lightScale, 1f)), 0, 255));
                }
            }
            Forget();
        }

        private static void Suppress(Item item) {
            foreach (ItemComponent component in item.Components) {
                var lists = component.GetRawStatusEffectLists();
                if (lists == null) { continue; }
                foreach (List<StatusEffect> effects in lists.Values) {
                    for (int i = 0; i < effects.Count; i++) {
                        effects[i].particleEmitters?.RemoveAll(e => Array.IndexOf(Replaced, e.Prefab.ParticlePrefabName) >= 0);
                    }
                }
            }
        }

        internal static void BeginFrame() { smoked = false; glowed = false; }

        internal static void DrawSmoke(SpriteBatch batch) {
            if (smoked || VisualSettings.BarrelSmoke <= 0.001f || !Collect()) { return; }
            smoked = true;
            Camera cam = GameMain.GameScreen.Cam;
            batch.End();
            try {
                for (int i = 0; i < drawn.Count; i++) { FlameFrame f = Frame(drawn[i], cam); renderer.DrawSmoke(f, cam.Transform); }
            } finally { batch.Begin(SpriteSortMode.BackToFront, BlendState.NonPremultiplied, null, DepthStencilState.None, null, null, cam.Transform); }
        }

        internal static void DrawGlow(SpriteBatch batch) {
            float flameScale = VisualSettings.BarrelBloom;
            if (glowed || (flameScale <= 0.001f && VisualSettings.BarrelEmberBloom <= 0.001f) || !Collect()) { return; }
            glowed = true;
            Camera cam = GameMain.GameScreen.Cam;
            batch.End();
            try {
                for (int i = 0; i < drawn.Count; i++) { FlameFrame f = Frame(drawn[i], cam); renderer.DrawGlow(f, cam.Transform, flameScale); }
            } finally { batch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearWrap, DepthStencilState.None, transformMatrix: cam.Transform); }
        }

        // Deck flames belong to their prop. Draw them into the same scene
        // before characters and skip those burners in the later overlay hooks.
        internal static void DrawDeckFire(SpriteBatch batch, Camera cam) {
            if (!Collect(deck: true)) return;
            batch.End();
            try {
                for (int i = 0; i < drawn.Count; i++) {
                    FlameFrame f = Frame(drawn[i], cam);
                    if (VisualSettings.BarrelSmoke > .001f) renderer.DrawSmoke(f, cam.Transform);
                    renderer.DrawGlow(f, cam.Transform, 1.52f * VisualSettings.BarrelBloom);
                }
            } finally {
                batch.Begin(SpriteSortMode.BackToFront, BlendState.NonPremultiplied, null, DepthStencilState.None, null, null, cam.Transform);
            }
        }
        private static bool Collect(bool deck = false) {
            drawn.Clear();
            if (broken || burning.Count == 0 || GameMain.GameScreen?.Cam == null) { return false; }
            Rectangle view = GameMain.GameScreen.Cam.WorldView;
            foreach (Burn burn in burning.Values) {
                if (burn.Vigour <= 0 || burn.Item.Removed || Vostok.Weather.WeatherClient.IsImmersedProp(burn.Item) != deck) { continue; }
                Vector2 p = burn.Item.DrawPosition;
                if (p.X < view.X - CullMargin || p.X > view.Right + CullMargin || p.Y > view.Y + CullMargin || p.Y < view.Y - view.Height - CullMargin) { continue; }
                drawn.Add(burn);
            }
            if (drawn.Count == 0) { return false; }
            if (renderer == null) {
                try {
                    string profile = OperatingSystem.IsWindows() ? "dx11" : "opengl";
                    renderer = new FlameRenderer(GameMain.Instance.GraphicsDevice, File.ReadAllBytes(ModAssets.Resolve("Shaders/fire_" + profile + ".mgfxo")));
                } catch (Exception e) { broken = true; ModLog.Error("Barrel fire renderer disabled: " + e.Message); return false; }
            }
            return true;
        }

        private static FlameFrame Frame(Burn burn, Camera cam) {
            Item item = burn.Item;
            float tilt = Math.Clamp(item.body?.Rotation ?? 0, -MaximumTilt, MaximumTilt);
            Vector2 mouth = item.DrawPosition + new Vector2(-MathF.Sin(tilt), MathF.Cos(tilt)) * item.Rect.Height * .5f;
            float diameter = item.Rect.Width / 100f;
            float pixelsPerMetre = MathF.Max(1, cam.WorldToScreen(new Vector2(100, 0)).X - cam.WorldToScreen(Vector2.Zero).X);
            Vec2 wind = WeatherClient.WindAt(mouth);
            float vigour = burn.Vigour;
            return new FlameFrame {
                Mouth = new Vector2(mouth.X, -mouth.Y), Radius = diameter * .5f * RimShare, Length = FlameModel.Length(diameter, FlameModel.FuelQStar),
                Clock = (float)((Timing.TotalTime + burn.Offset) % FlameModel.ClockWrap), PuffHertz = FlameModel.PuffHertz(diameter), Vigour = vigour,
                MetresPerPixel = 1 / pixelsPerMetre, Seed = burn.Seed, Wind = new Vector2(wind.X, wind.Y),
                EmberChance = EmberChance, EmberBrightness = EmberBrightness * VisualSettings.BarrelEmberBloom, EmberSlots = (int)(EmberSlots * vigour), SmokeOpacity = SmokeOpacity * VisualSettings.BarrelSmoke, SmokeSlots = SmokeSlots
            };
        }

        internal static void Release() {
            burning.Clear(); drawn.Clear();
            renderer?.Dispose(); renderer = null; broken = false; smoked = glowed = false;
            previous = double.NaN;
            watch = -1;
        }

        private static void Forget() {
            stale.Clear();
            foreach (KeyValuePair<Item, Burn> pair in burning) {
                if (pair.Key.Removed) { stale.Add(pair.Key); }
            }
            for (int i = 0; i < stale.Count; i++) { burning.Remove(stale[i]); }
        }
    }
}
