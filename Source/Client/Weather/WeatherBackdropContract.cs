using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;

namespace Vostok.Weather;

// Authenticate the safe target, the level and submarine draws, its first scene reader
// AND its native LOS reader. Never substitute a scene colour buffer as a "background".
internal static class WeatherBackdropContract
{
    internal static void Install(Harmony owner, MethodInfo drawMap) =>
        ModuleHost.Patch(owner, drawMap, transpiler: new HarmonyMethod(typeof(WeatherBackdropContract), nameof(Inject)));

    internal static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
    {
        FieldInfo background = AccessTools.DeclaredField(typeof(GameScreen), "renderTargetBackground");
        if (background == null || background.IsStatic || background.FieldType != typeof(RenderTarget2D)) throw Layout();
        var target = AccessTools.Method(typeof(GraphicsDevice), nameof(GraphicsDevice.SetRenderTarget), new[] { typeof(RenderTarget2D) });
        var read = AccessTools.Method(typeof(GraphicsQuad), nameof(GraphicsQuad.UseBasicEffect), new[] { typeof(Texture2D) });
        var quad = AccessTools.Method(typeof(GraphicsQuad), nameof(GraphicsQuad.Render), Type.EmptyTypes);
        var level = AccessTools.DeclaredMethod(typeof(Level), nameof(Level.DrawBack), new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(Camera) });
        var back = AccessTools.DeclaredMethod(typeof(Submarine), nameof(Submarine.DrawBack), new[] { typeof(SpriteBatch), typeof(bool), typeof(Predicate<MapEntity>) });
        var present = AccessTools.DeclaredMethod(typeof(WeatherClient), nameof(WeatherClient.ActivateBackdrop), new[] { typeof(SpriteBatch), typeof(RenderTarget2D) });
        var assign = AccessTools.DeclaredMethod(typeof(EffectParameter), nameof(EffectParameter.SetValue), new[] { typeof(Texture) });
        var losMap = AccessTools.PropertyGetter(typeof(LightManager), nameof(LightManager.LosTexture));
        if (target == null || read == null || quad == null || back == null || level == null || present == null || assign == null || losMap == null)
            throw Layout();

        var code = new List<CodeInstruction>(instructions);
        int start = -1, copy = -1, los = -1, backgroundInLos = -1, losInput = -1;
        for (int i = 1; i < code.Count; i++) {
            if (Literal(code[i], "LosShader")) Mark(ref los, i);
            if (code[i].Calls(losMap) && i + 1 < code.Count && code[i + 1].Calls(assign) &&
                i >= 3 && Literal(code[i - 3], "xLosTexture")) Mark(ref losInput, i);
            if (code[i-1].opcode != OpCodes.Ldfld || !Equals(code[i-1].operand, background)) continue;
            if (code[i].Calls(target)) Mark(ref start, i);
            if (code[i].Calls(read) && i + 1 < code.Count && code[i + 1].Calls(quad)) Mark(ref copy, i);
            if (code[i].Calls(assign) && i >= 4 && Literal(code[i - 4], "xTexture")) Mark(ref backgroundInLos, i);
        }
        if (start < 0 || copy <= start || los <= copy || backgroundInLos <= los || losInput <= backgroundInLos) throw Layout();

        VerifyLightGate(code);

        int drawLevel = -1, insert = -1;
        for (int i = start + 1; i < copy; i++) {
            if (code[i].Calls(level)) Mark(ref drawLevel, i);
            if (code[i].Calls(back)) Mark(ref insert, i);
            if (code[i].Calls(target) && insert < 0) throw Layout();
        }
        if (drawLevel < 0 || insert <= drawLevel || code[insert].blocks.Count != 0) throw Layout();

        // On this edge the DrawBack arguments are already on the stack. The observer
        // consumes only its own arguments. Preserve the native predicate and all LOS IL.
        code[insert] = new CodeInstruction(code[insert]);
        var first = new CodeInstruction(OpCodes.Ldarg_2);
        first.labels.AddRange(code[insert].labels);
        code[insert].labels.Clear();
        code.InsertRange(insert, new[] { first, new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, background), new CodeInstruction(OpCodes.Call, present) });
        return code;
    }

    // Distinguish the vanilla *multiplicative* quad from an unrelated direct
    // LightMap read, and prove that the branch whose label is relocated is
    // actually LightingEnabled. This works before or after the atmosphere adapter.
    private static void VerifyLightGate(List<CodeInstruction> code)
    {
        var flag = AccessTools.DeclaredField(typeof(LightManager), nameof(LightManager.LightingEnabled));
        var multiply = AccessTools.PropertyGetter(typeof(CustomBlendStates), nameof(CustomBlendStates.Multiplicative));
        var setBlend = AccessTools.PropertySetter(typeof(GraphicsDevice), nameof(GraphicsDevice.BlendState));
        var native = AccessTools.PropertyGetter(typeof(LightManager), nameof(LightManager.LightMap));
        var quad = AccessTools.DeclaredMethod(typeof(GraphicsQuad), nameof(GraphicsQuad.Render), Type.EmptyTypes);
        if (flag?.FieldType != typeof(bool) || multiply == null || setBlend == null || native == null || quad == null) throw Layout();
        int skip = -1, blend = -1, light = -1;
        for (int i = 0; i + 1 < code.Count; i++) {
            if (code[i].opcode == OpCodes.Ldfld && Equals(code[i].operand, flag) &&
                (code[i+1].opcode == OpCodes.Brfalse || code[i+1].opcode == OpCodes.Brfalse_S)) Mark(ref skip, i+1);
            if (code[i].Calls(multiply) && code[i+1].Calls(setBlend)) Mark(ref blend, i+1);
            if (code[i].Calls(native)) Mark(ref light, i);
        }
        if (skip < 0 || blend <= skip || light <= blend || light + 3 >= code.Count ||
            !code[light + 2].Calls(quad) || code[skip].operand is not System.Reflection.Emit.Label after ||
            !code[light + 3].labels.Contains(after)) throw Layout();
        for (int i = blend + 1; i < light; i++) if (code[i].Calls(setBlend)) throw Layout();
    }

    // Before the native multiply there is exactly one final bind in this window; its
    // contents are water + air + damageable + front structures + particles. Require that the
    // original quad and engine foreground/LOS still operate on that same final until LOS.
    internal static bool FinalWindow(List<CodeInstruction> c,int light,int los)
    {
        if(light<1 || los<=light+3 || los>=c.Count)return false;
        int final=-1,water=-1,air=-1,front=-1,character=-1,detach=-1,lightPass=-1,safe=-1;
        for(int i=1;i<los;i++){
            if(c[i].operand is not MethodInfo m || c[i].opcode!=OpCodes.Call && c[i].opcode!=OpCodes.Callvirt)continue;
            if(m.DeclaringType==typeof(GraphicsDevice) && m.Name is "SetRenderTarget" or "SetRenderTargets"){
                if(i>light)return false;
                detach=i;
                if(c[i-1].opcode==OpCodes.Ldfld && c[i-1].operand is FieldInfo {Name:"renderTargetBackground"} bg && bg.DeclaringType==typeof(GameScreen)){
                    if(safe>=0)return false; safe=i;
                }
                if(c[i-1].opcode==OpCodes.Ldfld && c[i-1].operand is FieldInfo {Name:"renderTargetFinal"} f && f.DeclaringType==typeof(GameScreen)){
                    if(final>=0)return false; final=i;
                }
            }
            if(m.DeclaringType==typeof(LightManager) && m.Name==nameof(LightManager.RenderLightMap)){
                if(lightPass>=0||detach<1||c[detach-1].opcode!=OpCodes.Ldnull||
                    c[i-1].opcode!=OpCodes.Ldfld||c[i-1].operand is not FieldInfo {Name:"renderTargetDamageable"} damage||damage.DeclaringType!=typeof(GameScreen))return false;
                lightPass=i;
            }
            if(m.DeclaringType==typeof(WaterRenderer) && m.Name==nameof(WaterRenderer.RenderWater)){if(water>=0)return false;water=i;}
            if(m.DeclaringType==typeof(WaterRenderer) && m.Name==nameof(WaterRenderer.RenderAir)){if(air>=0)return false;air=i;}
            if(m.DeclaringType==typeof(Submarine) && m.Name==nameof(Submarine.DrawFront)){if(front>=0)return false;front=i;}
            if(m.DeclaringType==typeof(Character) && m.Name==nameof(Character.DrawFront)){if(character>=0)return false;character=i;}
        }
        return lightPass>0 && lightPass<safe && safe<final && detach==final && final<water && water<air && air<front && front<light && light+2<character && character<los;
    }

    private static bool Literal(CodeInstruction i, string text) => i.opcode == OpCodes.Ldstr && Equals(i.operand, text);
    private static void Mark(ref int location, int value) { if (location >= 0) throw Layout(); location = value; }
    private static InvalidOperationException Layout() =>
        new("Vostok weather: unknown/ambiguous native safe-background/LOS layout; scene adapter not installed.");
}
