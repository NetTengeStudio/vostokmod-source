// The Barotrauma host, weather, and wrapper are fixtures. World, Body, Step and Harmony are real.
using System;
using System.Collections.Generic;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;

#if !MAP_SCOPE_REAL_API
namespace Barotrauma {
    public static class GameMain { public static GameSession GameSession; public static World World; }
    public sealed class GameSession { public bool IsRunning, RoundEnding; public Level Level; public GameMode GameMode; }
    public sealed class Level { }
    public sealed class GameMode { public GameModePreset Preset; }
    public sealed class GameModePreset {
        public static readonly GameModePreset Sandbox = new(), DevSandbox = new(), Mission = new(), SinglePlayerCampaign = new(), MultiPlayerCampaign = new();
    }
    public sealed class Submarine {
        public static Submarine MainSub; public static bool Unloading;
        public bool Removed;
        public SubmarineInfo Info; public PhysicsBody PhysicsBody;
    }
    public sealed class SubmarineInfo { public string Name; public bool IsPlayer; }
    public sealed class PhysicsBody {
        public Body FarseerBody; public bool Removed;
        public int Writes; public bool FailAfterWrite;
        public void ResetDynamics() => FarseerBody.ResetDynamics(); // Used by the 8e13288 red control.
        public BodyType BodyType {
            get => FarseerBody.BodyType;
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            set {
                if (FarseerBody.BodyType == value) return; // Real wrapper's early exit matters for takeover.
                Writes++; FarseerBody.BodyType = value;
                if (FailAfterWrite) { FailAfterWrite = false; throw new InvalidOperationException("injected post-write failure"); }
            }
        }
    }
}

#endif

namespace Vostok.Core {
    public interface IModule { void Attach(Harmony h); void RoundStart(); void Release(); }
    public interface IRoundEnd { void RoundEnd(); }
    public static class ModuleHost {
        public static readonly List<string> Errors = new();
        public static void ReportFailure(string feature, Exception error) => Errors.Add(feature + ": " + error.Message);
    }
}

namespace Vostok.Weather {
    public sealed class WeatherConfig { public string[] Maps { get; set; } }
    public static class WeatherService { public static WeatherConfig Config { get; set; } public static bool Active { get; set; } public static bool Synchronized { get; set; } }
}
