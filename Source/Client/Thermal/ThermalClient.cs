using System;
using System.Collections.Generic;
using System.Globalization;
using Barotrauma;
using Barotrauma.Particles;
using Microsoft.Xna.Framework;
using FarseerPhysics;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Thermal {
    internal static class ThermalClient {
        private struct BreathCycle {
            internal double NextCycle;
            internal float ExhaleRemaining, ExhaleDuration, PuffTimer;
            internal uint Seed;
        }
        private static readonly Dictionary<Character, BreathCycle> breath = new Dictionary<Character, BreathCycle>();
        private static readonly List<Character> removed = new List<Character>();
        private static ParticlePrefab vapour;
        internal static void Reset() {
            breath.Clear(); removed.Clear(); vapour = null;
            ThermalHealthPanel.Reset();
            ThermalFieldView.Reset();
        }
        internal static string Describe(in ThermalReading r) => string.Format(CultureInfo.InvariantCulture,
            "Тело {0:0.00} °C; холодный участок кожи {1:0.0} °C; воздух {2:0.0} °C; ветер {3:0.0} м/с; влага {4:0}%; резерв дрожи {5:0}%; повреждение тканей {6:0.0}%; кисти {7:0}%; ходьба {8:0}%; боль {9:0}%; холодовой шок {10:0}%; мокрый холод {11:0}%.", r.Core, r.Skin, r.Air, r.Wind, r.Wetness * 100, r.Reserve * 100, r.Frostbite * 100, r.Dexterity * 100, r.Gait * 100, r.Pain * 100, r.ColdShock * 100, r.WetCold * 100);
        internal static void Step(float dt) {
            Camera camera = GameMain.GameScreen?.Cam;
            if (camera == null || GameMain.ParticleManager == null || dt <= 0) return;
            if (vapour == null && !ParticlePrefab.Prefabs.TryGet("vostok_breath".ToIdentifier(), out vapour)) throw new InvalidOperationException("Thermal breath particle missing");
            IReadOnlyList<Character> people = Humans.All;
            double time = WeatherService.Clock.Seconds; Rectangle view = camera.WorldView;
            for (int i = 0; i < people.Count; i++) {
                Character c = people[i];
                if (c.Removed || c.IsDead || c.AnimController == null || c.AnimController.HeadInWater) continue;
                Limb head = c.AnimController.GetLimb(LimbType.Head); if (head is not { Removed: false, IsSevered: false }) continue;
                Vector2? mouth = c.AnimController.GetMouthPosition();
                if (!mouth.HasValue || c.InvisibleTimer > 0) continue;
                Vector2 at = ConvertUnits.ToDisplayUnits(mouth.Value) + (c.Submarine?.Position ?? Vector2.Zero);
                if (at.X < view.X - 100 || at.X > view.Right + 100 || at.Y > view.Y + 100 || at.Y < view.Y - view.Height - 100) continue;
                float air = WeatherService.IndoorAt(at) ? WeatherService.Config.IndoorTemperature : WeatherService.Current.Temperature;
                if (c == Character.Controlled && ThermalNetwork.TryLocal(out ThermalReading reading)) air = reading.Air;
                float condensation = ThermalBreath.Condensation(air, WeatherService.Current.Humidity);
                if (condensation <= .04f) continue;
                Item mask = c.Inventory?.GetItemInLimbSlot(InvSlotType.Head);
                Item suit = c.Inventory?.GetItemInLimbSlot(InvSlotType.OuterClothes);
                if (mask != null && (mask.Prefab.Identifier.Value.IndexOf("gasmask", StringComparison.OrdinalIgnoreCase) >= 0 || mask.HasTag("diving".ToIdentifier())) ||
                    suit != null && suit.HasTag("divingsuit".ToIdentifier())) continue;
                if (!breath.TryGetValue(c, out BreathCycle cycle)) {
                    breath[c] = new BreathCycle { NextCycle = time + (c.ID % 31) / 10.0, Seed = unchecked((uint)(c.ID * 2654435761u + 17)) };
                    continue;
                }
                float speed = c.AnimController.Collider?.LinearVelocity.Length() ?? 0;
                float exertion = Math.Clamp(speed * .55f, 0, 1.8f);
                if (cycle.ExhaleRemaining <= 0) {
                    if (time < cycle.NextCycle) { breath[c] = cycle; continue; }
                    float duration = Math.Clamp(.78f - exertion * .14f, .46f, .82f);
                    cycle.ExhaleDuration = duration;
                    cycle.ExhaleRemaining = duration;
                    cycle.PuffTimer = 0;
                    cycle.NextCycle = time + 3.4 / (1 + exertion * .72);
                }
                cycle.ExhaleRemaining = MathF.Max(0, cycle.ExhaleRemaining - dt);
                cycle.PuffTimer -= dt;
                if (cycle.PuffTimer <= 0) {
                    cycle.PuffTimer = .062f;
                    cycle.Seed = unchecked(cycle.Seed * 1664525u + 1013904223u);
                    float phase = 1f - cycle.ExhaleRemaining / MathF.Max(.05f, cycle.ExhaleDuration);
                    float bell = MathF.Sin(Math.Clamp(phase, 0, 1) * MathF.PI);
                    float jitter = ((cycle.Seed & 255) / 255f - .5f);
                    float direction = c.AnimController.Dir;
                    float angle = head.Rotation + jitter * .22f;
                    Vector2 outward = new Vector2(direction * MathF.Cos(angle), direction * MathF.Sin(angle) - .12f);
                    Vec2 localWind = WeatherClient.WindAt(at);
                    Vector2 bodyVel = (c.AnimController.Collider?.LinearVelocity ?? Vector2.Zero) * 75f;
                    float jet = (26f + exertion * 22f) * (.45f + .55f * bell);
                    Vector2 vel = bodyVel + outward * jet + new Vector2(localWind.X * 16f, 10f + localWind.Y * 8f + bell * 12f);
                    Particle p = GameMain.ParticleManager.CreateParticle(vapour, at + outward * 3.5f, vel, hullGuess: c.CurrentHull);
                    if (p != null) {
                        float scale = (.45f + condensation * .75f) * (.65f + .55f * bell) * (1f + exertion * .22f);
                        p.Size *= scale;
                    }
                }
                breath[c] = cycle;
            }
            removed.Clear(); foreach (var pair in breath) if (pair.Key.Removed || pair.Key.IsDead) removed.Add(pair.Key);
            for (int i = 0; i < removed.Count; i++) breath.Remove(removed[i]);
        }
    }
}
