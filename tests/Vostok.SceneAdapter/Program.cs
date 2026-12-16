using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Barotrauma;
using Barotrauma.Lights;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Weather;

// Structural integration test: real Harmony/JIT and the exact shipping
// transpiler, against deliberately minimal stand-ins for the native calls.
// This is not a GPU/game or a substitute for validating the published DLL.
internal static class Program
{
    internal static readonly List<string> Trace = new();
    internal static SpriteBatch? Expected;
    private static int cases;

    private static void Main()
    {
        var scene = new GameScreen();
        Expected = new SpriteBatch();
        Expect(scene, true, true, "basic,mapquad,after,LosShader,losquad");
        var feature = new Harmony("vostok.test.weather-scene");
        WeatherScenePipeline.Install(feature);
        Expect(scene, true, true, "weather-map,basic,mapquad,weather-atmosphere,after,LosShader,losquad");
        Expect(scene, false, true, "weather-atmosphere,after,LosShader,losquad");
        Expect(scene, true, false, "weather-map,basic,mapquad,weather-atmosphere,after");
        Expect(scene, false, false, "weather-atmosphere,after");
        feature.UnpatchSelf();
        Expect(scene, false, true, "after,LosShader,losquad");

        var map = AccessTools.PropertyGetter(typeof(LightManager), nameof(LightManager.LightMap));
        var basic = AccessTools.Method(typeof(GraphicsQuad), nameof(GraphicsQuad.UseBasicEffect));
        var render = AccessTools.Method(typeof(GraphicsQuad), nameof(GraphicsQuad.Render));
        var m = typeof(WeatherScenePipeline).GetMethod("Inject", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new Exception("Test cannot find production transpiler.");
        CodeInstruction[] complete =
        {
            new(OpCodes.Callvirt, map), new(OpCodes.Call, basic), new(OpCodes.Call, render),
            new(OpCodes.Nop), new(OpCodes.Ldstr, "LosShader"), new(OpCodes.Ret)
        };
        Rejected(m, new[] { new CodeInstruction(OpCodes.Ret) }, "missing");
        Rejected(m, complete.Concat(complete.Select(x => new CodeInstruction(x))).ToArray(), "ambiguous");
        var guarded = complete.Select(x => new CodeInstruction(x)).ToArray();
        guarded[3].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        Rejected(m, guarded, "exception boundary");
        Console.WriteLine($"PASS {cases} WeatherScenePipeline checks with real HarmonyX");
    }

    private static void Expect(GameScreen scene, bool light, bool los, string expected)
    {
        scene.Lighting = light;
        scene.LineOfSight = los;
        Trace.Clear();
        scene.DrawMap(new GraphicsDevice(), Expected!, 1.0 / 60);
        string actual = string.Join(",", Trace);
        if (actual != expected) throw new Exception($"light={light}, los={los}: {actual} != {expected}");
        cases++;
    }

    private static void Rejected(MethodInfo m, CodeInstruction[] code, string reason)
    {
        var original = code.Select(x => (x.opcode, x.operand, x.labels.Count, x.blocks.Count)).ToArray();
        try { m.Invoke(null, new object[] { code }); }
        catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException)
        {
            if (!original.SequenceEqual(code.Select(x => (x.opcode, x.operand, x.labels.Count, x.blocks.Count))))
                throw new Exception($"{reason}: rejected instructions were mutated");
            cases++;
            return;
        }
        throw new Exception($"{reason}: invalid layout accepted");
    }
}

namespace Microsoft.Xna.Framework.Graphics
{
    public sealed class Texture2D {}
    public sealed class SpriteBatch {}
    public sealed class GraphicsDevice {}
}

namespace Barotrauma.Lights
{
    public sealed class LightManager
    {
        public Texture2D LightMap { [MethodImpl(MethodImplOptions.NoInlining)] get; } = new();
    }
}

namespace Barotrauma
{
    public static class GraphicsQuad
    {
        internal static bool IsLos;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void UseBasicEffect(Texture2D _) => Program.Trace.Add("basic");
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Render() => Program.Trace.Add(IsLos ? "losquad" : "mapquad");
    }

    public sealed class GameScreen
    {
        private readonly LightManager lights = new();
        internal bool Lighting, LineOfSight;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void DrawMap(GraphicsDevice device, SpriteBatch batch, double deltaTime)
        {
            GraphicsQuad.IsLos = false;
            if (Lighting)
            {
                GraphicsQuad.UseBasicEffect(lights.LightMap);
                GraphicsQuad.Render();
            }
            Program.Trace.Add("after");
            if (LineOfSight)
            {
                Program.Trace.Add("LosShader");
                GraphicsQuad.IsLos = true;
                GraphicsQuad.Render();
            }
        }
    }
}

namespace Vostok.Weather
{
    internal static class WeatherClient
    {
        internal static void ApplyLightMap(Texture2D map)
        {
            Program.Trace.Add("weather-map");
            GraphicsQuad.UseBasicEffect(map);
        }

        internal static void DrawLitAtmosphere(SpriteBatch batch)
        {
            if (!ReferenceEquals(batch, Program.Expected)) throw new Exception("Wrong SpriteBatch forwarded");
            Program.Trace.Add("weather-atmosphere");
        }
    }
}
