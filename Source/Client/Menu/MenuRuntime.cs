using System;
using Barotrauma;
using HarmonyLib;
using Vostok.Core;

namespace Vostok.Menu {
    internal static class MenuRuntime {
        private const string HarmonyId = "vostok.menu";
        private static Harmony harmony;
        private static bool local;

        internal static bool Attached => local;

        public static void Start() {
            if (local) { return; }
            if (string.IsNullOrWhiteSpace(ModAssets.Root)) {
                ModLog.Error("main menu hook skipped because content package root is unavailable");
                return;
            }
            AttachLocal();
        }

        internal static HarmonyMethod Bind(Type type, string method) => new HarmonyMethod(AccessTools.Method(type, method));

        internal static void RegisterHost(Action<string[]> handler) =>
            ModCommands.Register("createlobby", "client: open the native host-server dialog", handler);

        internal static void Fail(Exception error) {
            ModLog.Error("Main menu hook failed: " + error.Message);
            Stop();
        }

        public static void OnGameLoaded() {
            if (!local) { Start(); }
            if (local && Screen.Selected is MainMenuScreen open) { MainMenuView.SelectPostfix(open); }
        }

        private static void AttachLocal() {
            if (local) { return; }
            try {
                harmony = new Harmony(HarmonyId);
                MainMenuView.Attach(harmony);
                local = true;
            } catch (Exception error) {
                ModLog.Error("Main menu hook failed: " + error.Message);
                try { harmony?.UnpatchSelf(); } catch { }
                harmony = null;
                local = false;
            }
        }

        public static void Stop() {
            if (local) {
                MainMenuView.Release();
                try { harmony?.UnpatchSelf(); } catch { }
                harmony = null;
                local = false;
            }
        }
    }
}
