using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Core {

    public static class VanillaWorldHighlights {
        private static Harmony attachedHarmony;
        private static bool externalHalosPatched;

        public static void Attach(Harmony harmony) {
            attachedHarmony = harmony;
            externalHalosPatched = false;

            MethodInfo updateHighlights = AccessTools.Method(
                typeof(LightManager),
                "UpdateHighlights",
                new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(Matrix), typeof(Camera) });
            if (updateHighlights != null) {
                harmony.Patch(
                    updateHighlights,
                    prefix: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(UpdateHighlightsPrefix)));
            }

            MethodInfo renderLightMap = AccessTools.Method(
                typeof(LightManager),
                nameof(LightManager.RenderLightMap),
                new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(Camera), typeof(RenderTarget2D) });
            if (renderLightMap != null) {
                harmony.Patch(
                    renderLightMap,
                    transpiler: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(RenderLightMapTranspiler)));
            }

            MethodInfo spriteSheetDraw = AccessTools.Method(
                typeof(GUISpriteSheet),
                nameof(GUISpriteSheet.Draw),
                new[] {
                    typeof(ISpriteBatch), typeof(int), typeof(Vector2), typeof(Color),
                    typeof(Vector2), typeof(float), typeof(Vector2), typeof(SpriteEffects), typeof(float?)
                });
            if (spriteSheetDraw != null) {
                harmony.Patch(
                    spriteSheetDraw,
                    prefix: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(FocusIndicatorPrefix)));
            }

            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(typeof(LightManager))) {
                if (method.Name.Contains("g__DrawHalo|", StringComparison.Ordinal)) {
                    harmony.Patch(
                        method,
                        prefix: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(DrawHaloPrefix)));
                }
            }

            OnModsLoaded();
        }

        public static void OnModsLoaded() {
            if (externalHalosPatched || attachedHarmony == null) { return; }
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies()) {
                Type lightLos = assembly.GetType("IEngine.Render.LightLosFeature", throwOnError: false);
                if (lightLos == null) { continue; }
                bool patchedAny = false;
                MethodInfo drawHalo = AccessTools.Method(lightLos, "DrawHalo");
                if (drawHalo != null) {
                    attachedHarmony.Patch(
                        drawHalo,
                        prefix: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(DrawHaloPrefix)));
                    patchedAny = true;
                }
                MethodInfo renderPrefix = AccessTools.Method(lightLos, "RenderLightMapPrefix");
                if (renderPrefix != null) {
                    attachedHarmony.Patch(
                        renderPrefix,
                        transpiler: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(RenderLightMapTranspiler)));
                    patchedAny = true;
                }
                MethodInfo drawGapGlows = AccessTools.Method(lightLos, "DrawGapGlows");
                if (drawGapGlows != null) {
                    attachedHarmony.Patch(
                        drawGapGlows,
                        transpiler: ModuleHost.Bind(typeof(Weather.WeatherLight), nameof(Weather.WeatherLight.FilterExternalGapGlow)));
                    patchedAny = true;
                }
                externalHalosPatched = patchedAny;
                break;
            }
        }

        // Strip vanilla LightManager.RenderLightMap calls to local DrawHalo so the 512px glow around characters
        // is eliminated even when ReadyToRun or JIT inlining would bypass patching the compiler-generated helper.
        public static IEnumerable<CodeInstruction> RenderLightMapTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original = null) {
            var code = new List<CodeInstruction>(1152);
            int replaced = 0;
            foreach (CodeInstruction instruction in instructions) {
                if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
                    instruction.operand is MethodInfo target &&
                    (target.Name.Contains("g__DrawHalo|", StringComparison.Ordinal) ||
                     (target.Name == "DrawHalo" && target.DeclaringType?.FullName == "IEngine.Render.LightLosFeature"))) {
                    int pops = target.GetParameters().Length + (target.IsStatic ? 0 : 1);
                    for (int i = 0; i < pops; i++) {
                        var pop = new CodeInstruction(OpCodes.Pop);
                        if (i == 0) {
                            pop.labels.AddRange(instruction.labels);
                            pop.blocks.AddRange(instruction.blocks);
                        }
                        code.Add(pop);
                    }
                    replaced++;
                    continue;
                }
                code.Add(instruction);
            }
            if (replaced == 0 && (original == null || original.DeclaringType == typeof(LightManager))) {
                throw new InvalidOperationException("VanillaWorldHighlights: LightManager.RenderLightMap DrawHalo callsite not found");
            }
            return code;
        }

        public static bool UpdateHighlightsPrefix(ref bool __result) {
            if (Screen.Selected != GameMain.GameScreen) { return true; }
            __result = false;
            return false;
        }

        public static bool FocusIndicatorPrefix(GUISpriteSheet __instance) =>
            Screen.Selected != GameMain.GameScreen || !ReferenceEquals(__instance, GUIStyle.FocusIndicator);

        public static bool DrawHaloPrefix() => false;
    }
}
