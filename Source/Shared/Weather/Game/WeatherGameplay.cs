using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Vostok.Core;

namespace Vostok.Weather {
    internal static class WeatherGameplay {
        private sealed class PowerLease {
            internal Item Item;
            internal RelayComponent Relay;
            internal bool WasOn, Held;
        }

        private static readonly List<PowerLease> power = new List<PowerLease>();
        private static int objectsTag = -1, powerTag = -1;
        internal static void Reset() {
            for (int i = 0; i < power.Count; i++) if (power[i].Held && !power[i].Item.Removed) power[i].Relay.SetState(power[i].WasOn, false);
            power.Clear();
            if (objectsTag < 0) {
                objectsTag = Tagged.Watch("weather_external".ToIdentifier());
                powerTag = Tagged.Watch("weather_power".ToIdentifier());
            }
        }
        internal static void Physics(float dt) {
            if (!WeatherService.Authority) return;
            WeatherState s = WeatherService.Current; WeatherGrid grid = WeatherService.Grid;
            float density = s.Pressure * 100 / (287.05f * (s.Temperature + 273.15f));
            IReadOnlyList<Item> external = Tagged.Of(objectsTag);
            for (int i = 0; i < external.Count; i++) {
                Item item = external[i]; if (item.body == null || item.ParentInventory != null || !item.body.Enabled) continue;
                Vec2 p = WeatherMap.Local(item.WorldPosition); float exposure = grid.Exposure(grid.Index(p.X, p.Y));
                float area = item.WorldRect.Width * item.WorldRect.Height * .0001f;
                float relative = s.Wind.X - item.body.LinearVelocity.X;
                item.body.ApplyForce(new Vector2(Math.Clamp(.5f * density * area * relative * MathF.Abs(relative) * exposure, -10000, 10000), 0));
            }
        }
        internal static void Step(float dt) => UpdatePower();

        internal static bool DoorOpening(Door __instance, bool open, bool isNetworkMessage, bool forcedOpen) {
            if (!open || forcedOpen || isNetworkMessage || __instance == null || __instance.IsHorizontal || __instance.IsOpen) return true;
            if (!WeatherService.Active || !WeatherService.Authority || !SnowRuntime.Ready || SnowRuntime.Field == null) return true;
            Item doorItem = __instance.Item;
            if (doorItem == null || doorItem.Removed) return true;

            float threshold = WeatherService.Config?.DoorDepth ?? 0.55f;
            if (!(threshold > 0f)) return true;

            Rectangle rect = doorItem.WorldRect;
            float baseY = rect.Y - rect.Height;
            float probeOffset = MathF.Max(rect.Width * 0.5f + 24f, 44f);
            Vector2 leftProbe = new(doorItem.WorldPosition.X - probeOffset, baseY + 18f);
            Vector2 rightProbe = new(doorItem.WorldPosition.X + probeOffset, baseY + 18f);

            WeatherService.Underfoot(leftProbe, 0.85f, out float leftDepth, out _);
            WeatherService.Underfoot(rightProbe, 0.85f, out float rightDepth, out _);
            float bankDepth = MathF.Max(leftDepth, rightDepth);
            if (bankDepth < threshold) return true;

            // Visually disturb the snow bank against the jammed door so the player gets immediate physical feedback
            Vector2 bankWorld = leftDepth >= rightDepth ? leftProbe : rightProbe;
            Vec2 localBank = WeatherMap.Local(bankWorld);
            SnowRuntime.Field.StampBody(localBank, 0.32f, 0.30f, 0f, false);
            return false;
        }
        private static void UpdatePower() {
            IReadOnlyList<Item> items = Tagged.Of(powerTag);
            for (int i = 0; i < items.Count; i++) {
                Item item = items[i]; bool found = false; for (int j = 0; j < power.Count; j++) if (power[j].Item == item) { found = true; break; }
                if (!found && item.GetComponent<RelayComponent>() is { } relay) {
                    power.Add(new PowerLease { Item = item, Relay = relay });
                }
            }
            double time = WeatherService.Clock.Seconds; WeatherState state = WeatherService.Current;
            bool outage = state.Regime == WeatherRegime.Storm && state.WindSpeed > WeatherService.Config.StormWind && WeatherNoise.Value(WeatherService.Director.Seed ^ 0x36b72941u, time / 45) > .35f;
            for (int i = power.Count - 1; i >= 0; i--) {
                PowerLease p = power[i]; if (p.Item.Removed) { power.RemoveAt(i); continue; }
                if (outage && !p.Held) { p.WasOn = p.Relay.IsOn; p.Held = true; p.Relay.SetState(false, false); }
                else if (!outage && p.Held) { p.Relay.SetState(p.WasOn, false); p.Held = false; }
            }
        }
    }
}
