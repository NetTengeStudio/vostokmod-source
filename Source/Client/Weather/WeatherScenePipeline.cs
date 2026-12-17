using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Weather
{
    // One map adapter owned by the Weather Harmony feature. Vehicle post processing
    // stays independent and the engine remains the owner of the actual LOS pass.
    internal static class WeatherScenePipeline
    {
        internal static void Install(Harmony harmony)
        {
            MethodInfo target = AccessTools.DeclaredMethod(typeof(GameScreen), nameof(GameScreen.DrawMap),
                new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) })
                ?? throw new MissingMethodException(nameof(GameScreen), nameof(GameScreen.DrawMap));
            if (target.IsStatic || target.ReturnType != typeof(void))
                throw new InvalidOperationException("Vostok weather: incompatible instance DrawMap signature.");
            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(WeatherScenePipeline), nameof(Inject)));
        }

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo lightMap = AccessTools.PropertyGetter(typeof(LightManager), nameof(LightManager.LightMap))
                ?? throw new MissingMethodException(nameof(LightManager), "get_LightMap");
            MethodInfo useBasicEffect = AccessTools.Method(typeof(GraphicsQuad), nameof(GraphicsQuad.UseBasicEffect), new[] { typeof(Texture2D) })
                ?? throw new MissingMethodException(nameof(GraphicsQuad), nameof(GraphicsQuad.UseBasicEffect));
            MethodInfo renderQuad = AccessTools.Method(typeof(GraphicsQuad), nameof(GraphicsQuad.Render), Type.EmptyTypes)
                ?? throw new MissingMethodException(nameof(GraphicsQuad), nameof(GraphicsQuad.Render));
            MethodInfo apply = AccessTools.Method(typeof(WeatherClient), nameof(WeatherClient.ApplyLightMap), new[] { typeof(Texture2D) })
                ?? throw new MissingMethodException(nameof(WeatherClient), nameof(WeatherClient.ApplyLightMap));
            MethodInfo atmosphere = AccessTools.Method(typeof(WeatherClient), nameof(WeatherClient.DrawLitAtmosphere), new[] { typeof(SpriteBatch) })
                ?? throw new MissingMethodException(nameof(WeatherClient), nameof(WeatherClient.DrawLitAtmosphere));

            var code = new List<CodeInstruction>(instructions);
            int beginAfterLighting = -1;
            int losLookup = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (i + 3 < code.Count && code[i].Calls(lightMap) &&
                    code[i + 1].Calls(useBasicEffect) && code[i + 2].Calls(renderQuad))
                {
                    if (beginAfterLighting >= 0)
                        throw new InvalidOperationException("Vostok weather: ambiguous native LightMap draw; no scene hooks installed.");
                    beginAfterLighting = i + 3;
                }
                if (code[i].opcode == OpCodes.Ldstr && Equals(code[i].operand, "LosShader")) {
                    if (losLookup >= 0) throw new InvalidOperationException("Vostok weather: ambiguous native LOS site.");
                    losLookup = i;
                }
            }

            // Reject before mutating any instructions. There must be a unique branch
            // skipping exactly the native lighting quad (the disabled-light path).
            if (beginAfterLighting < 0 || losLookup < beginAfterLighting ||
                code[beginAfterLighting].blocks.Count != 0 ||
                !HasLightingBranch(code, beginAfterLighting))
                throw new InvalidOperationException("Vostok weather: unexpected native LightMap/LOS layout; no scene hooks installed.");

#if CLIENT
            // A V1-safe site need not be a V2-safe S2/S3 site. Leave the old graph
            // untouched when only the extra renderTargetFinal/water/front proof fails.
            Vostok.Rendering.LightingV2.LightingPipelineV2.RecordLayout(
                WeatherBackdropContract.FinalWindow(code,beginAfterLighting-3,losLookup));
#endif
            code[beginAfterLighting - 2] = new CodeInstruction(code[beginAfterLighting - 2]) { operand = apply };
            code[beginAfterLighting] = new CodeInstruction(code[beginAfterLighting]);
            // Redirect the branch for LightingEnabled == false as well. Arg 2 is
            // the SpriteBatch in the instance method GameScreen.DrawMap.
            var loadBatch = new CodeInstruction(OpCodes.Ldarg_2);
            loadBatch.labels.AddRange(code[beginAfterLighting].labels);
            code[beginAfterLighting].labels.Clear();
            code.Insert(beginAfterLighting, loadBatch);
            code.Insert(beginAfterLighting + 1, new CodeInstruction(OpCodes.Call, atmosphere));
            return code;
        }

        private static bool HasLightingBranch(List<CodeInstruction> code, int after)
        {
            for (int i = after - 3; i < after; ++i)
                if (code[i].blocks.Count != 0 || code[i].labels.Count != 0) return false;
            int skips = 0;
            for (int i = 0; i < after - 3; ++i) {
                if (code[i].operand is not System.Reflection.Emit.Label label || !code[after].labels.Contains(label)) continue;
                if (code[i].opcode != OpCodes.Brfalse && code[i].opcode != OpCodes.Brfalse_S) return false;
                ++skips;
            }
            return skips == 1;
        }
    }
}
