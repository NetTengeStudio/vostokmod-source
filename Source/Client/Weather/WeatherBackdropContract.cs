using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Weather;

// Check the producer AND first scene reader by field identity, not "second DrawBack"
// (which is also called outside DrawMap). Leave both native consumers unchanged.
internal static class WeatherBackdropContract
{
    internal static void Install(Harmony owner, MethodInfo drawMap) =>
        owner.Patch(drawMap, transpiler: new HarmonyMethod(typeof(WeatherBackdropContract), nameof(Inject)));

    internal static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
    {
        var background = AccessTools.Field(typeof(GameScreen), "renderTargetBackground")
            ?? throw new MissingFieldException(nameof(GameScreen), "renderTargetBackground");
        var target = AccessTools.Method(typeof(GraphicsDevice), nameof(GraphicsDevice.SetRenderTarget), new[] { typeof(RenderTarget2D) });
        var read = AccessTools.Method(typeof(GraphicsQuad), nameof(GraphicsQuad.UseBasicEffect), new[] { typeof(Texture2D) });
        var back = AccessTools.Method(typeof(Submarine), nameof(Submarine.DrawBack));
        var present = AccessTools.Method(typeof(WeatherClient), nameof(WeatherClient.ActivateBackdrop));
        if (target == null || read == null || back == null || present == null)
            throw new MissingMethodException("Vostok weather: cannot identify the native backdrop pass.");
        var code = new List<CodeInstruction>(instructions);
        int start = -1, copy = -1, insert = -1;
        for (int i = 1; i < code.Count; i++) {
            if (code[i-1].opcode != OpCodes.Ldfld || !Equals(code[i-1].operand, background)) continue;
            if (code[i].Calls(target)) { if (start >= 0) throw Layout(); start = i; }
            if (code[i].Calls(read)) { if (copy >= 0) throw Layout(); copy = i; }
        }
        if (start < 0 || copy <= start) throw Layout();
        for (int i = start + 1; i < copy; i++) {
            if (!code[i].Calls(back)) continue;
            if (insert >= 0 || code[i].blocks.Count != 0) throw Layout();
            insert = i;
        }
        if (insert < 0) throw Layout();
        var first = new CodeInstruction(OpCodes.Ldarg_2);
        first.labels.AddRange(code[insert].labels);
        code[insert].labels.Clear();
        code.InsertRange(insert, new[] { first, new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, background), new CodeInstruction(OpCodes.Call, present) });
        return code;
    }

    private static InvalidOperationException Layout() =>
        new("Vostok weather: unknown/ambiguous native safe-background layout; scene feature not installed.");
}
