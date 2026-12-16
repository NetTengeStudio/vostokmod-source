using System;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using Microsoft.Xna.Framework;
#else
using Barotrauma.Networking;
#endif
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Vostok.Core;
using Vostok.Diagnostics;

namespace Vostok.Weather {
    public sealed class WeatherModule : IModule, IRoundEnd {
        public void Attach(Harmony harmony) {
            WeatherService.Load();
            harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.ApplyMovementLimits), new[] { typeof(Microsoft.Xna.Framework.Vector2), typeof(float) }),
                postfix: ModuleHost.Bind(typeof(Snow.SnowContacts), nameof(Snow.SnowContacts.ResolveGait)));
            harmony.Patch(AccessTools.Method(typeof(Ragdoll), "ApplyImpact"), prefix: ModuleHost.Bind(typeof(SnowImpact), nameof(SnowImpact.Apply)));
            harmony.Patch(AccessTools.Method(typeof(Submarine), nameof(Submarine.CheckVisibility)), prefix: ModuleHost.Bind(typeof(SnowVisibility), nameof(SnowVisibility.Filter)));
            harmony.Patch(AccessTools.Method(typeof(World), nameof(World.Step), new[] { typeof(float) }),
                prefix: new HarmonyMethod(typeof(WeatherModule), nameof(Step)) { priority = Priority.First + 100 },
                postfix: ModuleHost.Bind(typeof(WeatherModule), nameof(ResolveContacts)));
#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(GameTime) }),
                postfix: ModuleHost.Bind(typeof(WeatherService), nameof(WeatherService.PumpNetwork)));
#else
            harmony.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.Update), new[] { typeof(float) }),
                postfix: ModuleHost.Bind(typeof(WeatherService), nameof(WeatherService.PumpNetwork)));
#endif
            harmony.Patch(AccessTools.Method(typeof(Structure), "UpdateSections"), postfix: ModuleHost.Bind(typeof(WeatherMap), nameof(WeatherMap.Dirty)));
            harmony.Patch(AccessTools.Method(typeof(Hull), nameof(Hull.Remove), Type.EmptyTypes), postfix: ModuleHost.Bind(typeof(WeatherMap), nameof(WeatherMap.Dirty)));
            harmony.Patch(AccessTools.Method(typeof(Structure), nameof(Structure.Remove), Type.EmptyTypes), postfix: ModuleHost.Bind(typeof(WeatherMap), nameof(WeatherMap.Dirty)));
            harmony.Patch(AccessTools.Method(typeof(Door), "SetState", new[] { typeof(bool), typeof(bool), typeof(bool), typeof(bool) }), prefix: ModuleHost.Bind(typeof(WeatherGameplay), nameof(WeatherGameplay.DoorOpening)));
            ModCommands.Register("weather", "set|wind|temp|time|season|timescale|snowdepth|freeze|forecast|dump|replica|quality|dig|hulls|cold", WeatherCommands.Request);
            ModCommands.Register("vostok_snow_record", "trace [seconds]|start [seconds]|stop|status", SnowSessionRecording.Command);
            WeatherNetwork.Attach(harmony);
#if CLIENT
            WeatherClient.Attach(harmony);
#endif
        }
        private static void Step(World __instance, float __0) {
            if (!ReferenceEquals(__instance, GameMain.World)) return;
            SnowLiveTrace.BeforeStep(__0);
            WeatherService.Step(__0);
            Snow.SnowContacts.BeginNativeStep();
        }
        private static void ResolveContacts(World __instance, float __0, bool __runOriginal) {
            if (!ReferenceEquals(__instance, GameMain.World)) return;
#if CLIENT
            if (__runOriginal && __0 > 0 && !SnowRuntime.Ready && SnowRuntime.RenderReady)
                Snow.SnowContacts.StepAll(SnowRuntime.Field, __0);
#endif
            if (__runOriginal) WeatherService.ResolveContacts(__0);
            if (SnowLiveTrace.SampleStep)
                SnowLiveTrace.Write("World.Step.after", $"original={__runOriginal} loadedBodies={Snow.SnowContacts.NativeLoadedBodies} supportBuilds={Snow.SnowContacts.SupportBuilds} revision={SnowRuntime.Field?.Revision}");
        }
        internal static void DescribeHooks() {
            Describe(AccessTools.Method(typeof(World), nameof(World.Step), new[] { typeof(float) }));
            Describe(AccessTools.Method(typeof(Ragdoll), "ApplyImpact"));
#if CLIENT
            Describe(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap)));
            Describe(AccessTools.Method(typeof(Barotrauma.Lights.LightManager), "RenderLightMap"));
            Describe(AccessTools.Method(typeof(Submarine), "DrawBack"));
            Describe(AccessTools.Method(typeof(Submarine), "DrawFront"));
#endif
            SnowLiveTrace.Write("weather.wire", $"channel={WeatherWire.Channel} ready={WeatherNetwork.SnowReady}");
        }
        private static void Describe(MethodBase target) {
            if (target == null) return;
            Patches installed = Harmony.GetPatchInfo(target);
            SnowLiveTrace.Write("hook", $"target={target.DeclaringType?.FullName}.{target.Name} token={target.MetadataToken:X8} owners={(installed == null ? "" : string.Join(",", installed.Owners))}");
        }
        public void RoundStart() => WeatherService.StartRound();
        public void RoundEnd() => WeatherService.Stop();
        public void Release() { RoundEnd(); WeatherNetwork.Release(); }
    }
}
