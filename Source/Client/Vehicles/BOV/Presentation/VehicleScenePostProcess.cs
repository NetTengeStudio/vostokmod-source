using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Barotrauma;
using Vostok.Vehicles.Effects;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Vehicles;

internal static class VehicleScenePostProcess
{
    private static bool trailsComposed;

    internal static void Install(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap)),
            prefix: new HarmonyMethod(typeof(VehicleScenePostProcess), nameof(BeginFrame)),
            transpiler: new HarmonyMethod(typeof(VehicleScenePostProcess), nameof(Rewire)));

    private static void BeginFrame() => trailsComposed = false;

    private static IEnumerable<CodeInstruction> Rewire(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        FieldInfo distortions = AccessTools.Field(typeof(GameScreen), "positionalDistortions") ??
            throw new InvalidOperationException("BOV scene composition: GameScreen.positionalDistortions not found");
        FieldInfo final = AccessTools.Field(typeof(GameScreen), "renderTargetFinal") ??
            throw new InvalidOperationException("BOV scene composition: GameScreen.renderTargetFinal not found");
        Type quadType = typeof(GraphicsQuad);
        MethodInfo basic = AccessTools.Method(quadType, "UseBasicEffect", new[] { typeof(Texture2D) }) ??
            throw new InvalidOperationException("BOV scene composition: GraphicsQuad.UseBasicEffect not found");
        MethodInfo setTexture = AccessTools.Method(typeof(EffectParameter), nameof(EffectParameter.SetValue), new[] { typeof(Texture) }) ??
            throw new InvalidOperationException("BOV scene composition: EffectParameter.SetValue(Texture) not found");
        MethodInfo render = AccessTools.Method(quadType, "Render", Type.EmptyTypes) ??
            throw new InvalidOperationException("BOV scene composition: GraphicsQuad.Render not found");
        MethodInfo drawBubbles = AccessTools.Method(typeof(SpeechBubbleManager), nameof(SpeechBubbleManager.DrawSpeechBubbles), new[] { typeof(SpriteBatch), typeof(Camera) }) ??
            throw new InvalidOperationException("BOV scene composition: SpeechBubbleManager.DrawSpeechBubbles not found");

        int clearIdx = -1, clearCount = 0;
        int bubblesIdx = -1, bubblesCount = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (i + 1 < code.Count && code[i].opcode == OpCodes.Ldfld && Equals(code[i].operand, distortions) &&
                code[i + 1].operand is MethodInfo clearMethod && clearMethod.Name == nameof(List<int>.Clear) && clearMethod.DeclaringType == distortions.FieldType)
            {
                clearIdx = i + 1;
                clearCount++;
            }
            if (code[i].Calls(drawBubbles))
            {
                bubblesIdx = i;
                bubblesCount++;
            }
        }
        if (clearCount != 1 || bubblesCount != 1 || clearIdx >= bubblesIdx)
            throw new InvalidOperationException($"BOV scene composition: unexpected DrawMap window (clearCount={clearCount}, bubblesCount={bubblesCount}, clear={clearIdx}, bubbles={bubblesIdx})");

        int bIdx = -1, bCount = 0;
        int sIdx = -1, sCount = 0;
        int renderIdx = -1, renderCount = 0;
        for (int i = clearIdx + 1; i < bubblesIdx; i++)
        {
            if (code[i].Calls(render))
            {
                renderIdx = i;
                renderCount++;
            }
            if (i + 1 >= bubblesIdx || code[i].opcode != OpCodes.Ldfld || !Equals(code[i].operand, final)) continue;
            if (code[i + 1].Calls(basic)) { bIdx = i; bCount++; }
            else if (code[i + 1].Calls(setTexture)) { sIdx = i; sCount++; }
        }
        if (bCount != 1 || sCount != 1 || renderCount != 1)
            throw new InvalidOperationException($"BOV scene composition: final pass counts mismatch (basic={bCount}, setTexture={sCount}, render={renderCount})");
        if (bIdx > renderIdx || sIdx > renderIdx)
            throw new InvalidOperationException("BOV scene composition: final presentation sites out of order");

        // Native lighting ends at the quad immediately following LightManager.LightMap.
        // Insert at the branch target as well, so scene fog also works with lighting disabled.
        MethodInfo lightMap = AccessTools.PropertyGetter(typeof(Barotrauma.Lights.LightManager), nameof(Barotrauma.Lights.LightManager.LightMap));
        int lit = -1;
        for (int i = 0; i + 3 < clearIdx; i++)
            if (code[i].Calls(lightMap) && code[i + 1].Calls(basic) && code[i + 2].Calls(render))
            {
                if (lit >= 0) throw new InvalidOperationException("Multiple native lighting passes in DrawMap");
                lit = i + 3;
            }
        if (lit < 0) throw new InvalidOperationException("Native lighting multiply was not found in DrawMap");

        code[lit - 2].operand = AccessTools.Method(typeof(Weather.WeatherClient), nameof(Weather.WeatherClient.ApplyLightMap));
        MethodInfo compose = AccessTools.Method(typeof(VehicleScenePostProcess), nameof(Compose));
        code[bIdx].opcode = OpCodes.Call;
        code[bIdx].operand = compose;
        code[sIdx].opcode = OpCodes.Call;
        code[sIdx].operand = compose;
        code[renderIdx].operand = AccessTools.Method(typeof(VehicleScenePostProcess), nameof(Present));
        int shader = code.FindIndex(lit, clearIdx - lit, op => op.opcode == OpCodes.Ldstr && Equals(op.operand, "LosShader"));
        int sight = shader < 0 ? -1 : code.FindIndex(shader, clearIdx - shader, op => op.Calls(render));
        if (sight < 0) throw new InvalidOperationException("Native LOS quad was not found in DrawMap");
        code[sight].operand = AccessTools.Method(typeof(Weather.WeatherClient), nameof(Weather.WeatherClient.RenderSight));
        code.Insert(sight, new CodeInstruction(OpCodes.Ldarg_2));
        var atmosphere = new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(Weather.WeatherClient), nameof(Weather.WeatherClient.DrawLitAtmosphere)));
        var loadBatch = new CodeInstruction(OpCodes.Ldarg_2);
        loadBatch.labels.AddRange(code[lit].labels);
        code[lit].labels.Clear();
        code.Insert(lit, loadBatch);
        code.Insert(lit + 1, atmosphere);
        return code;
    }

    private static Texture2D Compose(GameScreen screen)
    {
        Texture2D scene = screen.renderTargetFinal;
        GraphicsDevice graphics = GameMain.Instance.GraphicsDevice;
        if (scene == null || graphics == null) return scene;
        Vostok.Diagnostics.SnowLiveTrace.RenderState("scene.compose.before", graphics);
        if (Vostok.Diagnostics.GpuPipelineProbe.Capturing) Vostok.Diagnostics.GpuPipelineProbe.OnBeforeCompose(screen, scene);
        bool inCinematic = Cinematics.CinematicClient.BlocksInput;
        Texture2D refracted = FxRenderer.Refract(graphics, scene);
        Vostok.Diagnostics.SnowLiveTrace.RenderState("scene.refract.after", graphics);
        Texture2D concussed = inCinematic ? refracted : FxRenderer.Concuss(graphics, refracted, VehicleConcussion.Level);
        Vostok.Diagnostics.SnowLiveTrace.RenderState("scene.concuss.after", graphics);
        Texture2D bloomed = Vostok.Rendering.VostokPostProcess.Apply(graphics, concussed);
        Vostok.Diagnostics.SnowLiveTrace.RenderState("scene.bloom.after", graphics);
        Texture2D composed = inCinematic ? bloomed : VehicleOptics.Compose(graphics, screen, bloomed);
#if SNOW_RD
        Vostok.Diagnostics.InEngineDiagHost.SnowSeries.Record(composed);
#endif
        if (Vostok.Diagnostics.GpuPipelineProbe.Capturing) Vostok.Diagnostics.GpuPipelineProbe.OnAfterCompose(composed);
        trailsComposed = !ReferenceEquals(composed, bloomed);
        graphics.Textures[0] = null;
        graphics.Textures[1] = null;
        graphics.SetRenderTarget(null);
        graphics.BlendState = BlendState.Opaque;
        graphics.SamplerStates[0] = SamplerState.LinearClamp;
        graphics.DepthStencilState = DepthStencilState.None;
        graphics.RasterizerState = RasterizerState.CullNone;
        Vostok.Diagnostics.SnowLiveTrace.RenderState("scene.present.before", graphics);
        return composed;
    }

    private static void Present()
    {
        GraphicsQuad.Render();
        GraphicsDevice graphics = GameMain.Instance.GraphicsDevice;
        if (!trailsComposed) VehicleProjectileTrails.Draw(graphics, GameMain.GameScreen.Cam);
        if (!Cinematics.CinematicClient.BlocksInput && VehicleCrewScreen.OwnsWorld) VehicleOptics.DrawOpticalMarkings(graphics);
    }
}
