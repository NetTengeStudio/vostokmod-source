using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using HarmonyLib;
using Vostok.Core;
using Vostok.Weather;
#if CLIENT
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace Vostok.Thermal {
    public sealed class ThermalModule : IModule, IRoundEnd {
        public void Attach(Harmony owner) {
            WeatherService.Updated += ThermalRuntime.Step;
            ThermalMap.Attach(); ThermalNetwork.Attach();
            owner.Patch(AccessTools.Method(typeof(Item), nameof(Item.ApplyTreatment)), prefix: ModuleHost.Bind(typeof(ThermalModule), nameof(Treatment)));
            owner.Patch(AccessTools.Method(typeof(Gap), nameof(Gap.Remove), Type.EmptyTypes), postfix: ModuleHost.Bind(typeof(WeatherMap), nameof(WeatherMap.Dirty)));
#if CLIENT
            owner.Patch(AccessTools.Method(typeof(CharacterHealth), nameof(CharacterHealth.AddToGUIUpdateList), Type.EmptyTypes), prefix: ModuleHost.Bind(typeof(ThermalModule), nameof(PrepareFelt)));
            owner.Patch(AccessTools.PropertySetter(typeof(CharacterHealth), nameof(CharacterHealth.OpenHealthWindow)), postfix: ModuleHost.Bind(typeof(ThermalModule), nameof(HealthWindowChanged)));
            owner.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.AddToGUIUpdateList), Type.EmptyTypes), postfix: ModuleHost.Bind(typeof(ThermalModule), nameof(PollFelt)));
#endif
            ModCommands.Register("cold", "status|on|off|toggle|map air|map surface|map off|trace start|trace stop: thermal diagnostics and cold control", Read);
            ModCommands.Register("vostok_cold", "[on|off|toggle]: enable/disable cold; no arguments: toggle", Control);
        }
        public void RoundStart() {
            ThermalRuntime.Reset();
            if (!WeatherService.Active) {
                string map = Submarine.MainSub?.Info?.Name ?? "(no main submarine)";
                if (WeatherService.Config?.Applies(map) == true) {
                    ModLog.Error("Thermal expected an active weather round for " + map + ": " + ThermalRuntime.Diagnostics());
                }
                return;
            }
            ThermalRuntime.Load();
            ThermalMap.Start();
            ThermalRuntime.Begin();
            ModLog.Message("Thermal ready for " + (Submarine.MainSub?.Info?.Name ?? "(unknown submarine)") +
                "; observed sources=" + ThermalMap.SourceCount + ". Use /cold status for component and room diagnostics.");
        }
#if CLIENT
        public static void PollFelt() { ThermalHealthPanel.Poll(); ThermalFieldView.Prepare(); }
        public static void HealthWindowChanged(CharacterHealth value) => ThermalHealthPanel.Changed(value);
        public static void PrepareFelt(CharacterHealth __instance, GUIProgressBar ___healthWindowHealthBar) => ThermalHealthPanel.Prepare(__instance, ___healthWindowHealthBar);
#endif
        private static readonly Identifier TowelId = "pp_towel".ToIdentifier(), VostokTowelId = "vostok_towel".ToIdentifier(), GenericTowelId = "towel".ToIdentifier();
        private static void Treatment(Item __instance, Character character) {
            if (!WeatherService.Active) return;
            Identifier id = __instance.Prefab.Identifier;
            if (id == TowelId || id == VostokTowelId || id == GenericTowelId) ThermalRuntime.Dry(character);
        }
        private static void Control(string[] args) {
            if (args.Length > 2) { ModLog.Message("cold status|on|off|toggle|trace start|trace stop"); return; }
            var command = new string[Math.Max(2, args.Length + 1)]; command[0] = "cold";
            for (int i = 0; i < args.Length; i++) command[i + 1] = args[i];
            if (args.Length == 0) command[1] = "toggle";
            WeatherCommands.Request(command);
        }
        private static void Read(string[] args) {
            if (args.Length > 0) {
#if CLIENT
                if (args[0] == "map") { ThermalFieldView.Command(args); return; }
#endif
                if (args.Length == 1 && string.Equals(args[0], "status", StringComparison.OrdinalIgnoreCase)) {
#if CLIENT
                    if (!WeatherService.Authority) { WeatherCommands.Request(new[] { "cold", "status" }); return; }
#endif
                    ModLog.Message(ThermalRuntime.Diagnostics());
                    return;
                }
                Control(args);
                return;
            }
#if CLIENT
            if (ThermalNetwork.TryLocal(out ThermalReading r)) { ModLog.Message(ThermalClient.Describe(r)); return; }
            if (!WeatherService.Authority) { WeatherCommands.Request(new[] { "cold", "status" }); return; }
#endif
            ModLog.Message(ThermalRuntime.Diagnostics());
        }
        public void RoundEnd() => ThermalRuntime.Reset();
        public void Release() { WeatherService.Updated -= ThermalRuntime.Step; ThermalRuntime.Reset(); ThermalMap.Release(); }
    }
}
