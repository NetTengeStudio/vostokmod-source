using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Maps;
using Vostok.Weather;

internal static class Program {
    private const float Dt = 1f / 60f;
    private const string Station = "ВОСТОК-10";
    private static readonly MapModule Mod = new();
    private static readonly Vector2 Speed = new(3f, 0f);

    private static void Check(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
    private static void Tick(int n = 1) { for (int i = 0; i < n; i++) GameMain.World.Step(Dt); }
    private static Submarine Make(string name, World world, BodyType type = BodyType.Dynamic) {
        var native = new Body { BodyType = type };
        world.Add(native, false);
        native.LinearVelocity = Speed;
        var submarine = new Submarine { Info = new() { Name = name, IsPlayer = true }, PhysicsBody = new() { FarseerBody = native } };
        native.UserData = submarine;
        return submarine;
    }
    private static PhysicsBody NewRound(string name = Station, BodyType type = BodyType.Dynamic, bool start = true) {
        Mod.RoundEnd();
        GameMain.GameSession = new() { IsRunning = true, GameMode = new() { Preset = GameModePreset.Sandbox }, Level = new() };
        GameMain.World = new World(Vector2.Zero);
        Submarine.MainSub = Make(name, GameMain.World, type);
        WeatherService.Config = new() { Maps = new[] { Station } };
        WeatherService.Active = WeatherService.Synchronized = true;
        if (start) Mod.RoundStart();
        return Submarine.MainSub.PhysicsBody;
    }
    private static void CheckVanilla(string name, string[] maps) {
        var body = NewRound(name);
        WeatherService.Config.Maps = maps;
        Tick(60);
        Check(body.Writes == 0 && body.BodyType == BodyType.Dynamic && body.FarseerBody.LinearVelocity == Speed
            && MathF.Abs(body.FarseerBody.Position.X - 3f) < .001f, "vanilla motion: " + name);
    }
    private static void Main() {
        var harmony = new Harmony("test.vostok.map-scope");
        Mod.Attach(harmony);
        try {
            CheckVanilla("Dugong", new[] { "*" });
            CheckVanilla("Dugong", new[] { "Dugong", Station });
            CheckVanilla("ВОСТОК-100", new[] { "ВОСТОК-100" });
            var wildcard = NewRound(); WeatherService.Config.Maps = new[] { "*" }; Tick(); Mod.RoundEnd();
            Check(wildcard.Writes == 2, "validated wildcard still covers the known authored station");
            CheckVanilla(Station, new[] { "Dugong" });
            var body = NewRound(start: false);
            Tick(); Check(body.Writes == 0, "pre-round");
            Mod.RoundStart(); WeatherService.Config = null;
            Tick(); Check(body.Writes == 0, "no config");
            WeatherService.Config = new() { Maps = new[] { "восток-10" } };
            WeatherService.Active = false;
            Tick(); Check(body.Writes == 0, "inactive");
            WeatherService.Active = true; WeatherService.Synchronized = false;
            Tick(); Check(body.Writes == 0, "no snapshot");
            WeatherService.Synchronized = true;
            var peer = new World(); peer.Step(Dt);
            Check(body.Writes == 0, "foreign world");
            GameMode mode = GameMain.GameSession.GameMode;
            mode.Preset = new(); Tick();
            mode.Preset = null; Tick();
            Check(body.Writes == 0, "unknown or absent game mode");
            mode.Preset = GameModePreset.DevSandbox;
            var before = body.FarseerBody.Position;
            Tick(120);
            new MapModule().Release(); // A different module did not create this lease.
            Check(body.Writes == 1 && body.BodyType == BodyType.Static && body.FarseerBody.Position == before, "station anchor");
            GameMain.GameSession.IsRunning = false; Mod.RoundEnd(); Mod.RoundEnd(); Tick();
            Check(body.Writes == 2 && body.BodyType == BodyType.Dynamic && body.FarseerBody.LinearVelocity == Vector2.Zero, "once-only release, no old momentum");
            CheckVanilla("Barsuk", new[] { Station });

            foreach (var type in new[] { BodyType.Static, BodyType.Kinematic }) {
                body = NewRound(type: type); Tick(); Mod.RoundEnd(); Check(body.Writes == 0 && body.BodyType == type, "pre-existing body type");
            }
            body = NewRound(); Tick();
            body.FarseerBody.BodyType = BodyType.Kinematic; Tick(10); Mod.RoundEnd();
            Check(body.BodyType == BodyType.Kinematic && body.Writes == 1, "external type change");
            body = NewRound(); Tick(); body.FarseerBody.BodyType = BodyType.Dynamic;
            WeatherService.Active = false; Tick(); WeatherService.Active = true; Tick(); Mod.RoundEnd();
            Check(body.BodyType == BodyType.Dynamic && body.Writes == 1, "don't reclaim after profile toggle and foreign write");
            body = NewRound(); Tick(); body.BodyType = BodyType.Static; Mod.RoundEnd();
            Check(body.BodyType == BodyType.Static && body.Writes == 1, "same-value wrapper write takes ownership");
            body = NewRound(); Tick(); body.FarseerBody.BodyType = BodyType.Dynamic; body.FarseerBody.BodyType = BodyType.Static;
            Tick(); Mod.RoundEnd(); Check(body.BodyType == BodyType.Static && body.Writes == 1, "native ABA between ticks");
            body = NewRound(); Tick(); WeatherService.Config.Maps = new[] { "Barsuk" }; Tick(8);
            Check(body.BodyType == BodyType.Dynamic && body.Writes == 2, "profile invalidated");
            body = NewRound(); Tick(); body.Removed = true; Mod.RoundEnd(); Check(body.Writes == 1, "removed wrapper");
            body = NewRound(); Tick(); body.FarseerBody.UserData = new object(); Mod.RoundEnd(); Check(body.Writes == 1, "reassigned native owner");
            body = NewRound(); Tick(); Submarine.MainSub.Removed = true; Mod.RoundEnd(); Check(body.Writes == 1, "removed sub");
            body = NewRound(); Tick(); Submarine.MainSub.Info.IsPlayer = false; Tick(); Mod.RoundEnd();
            Check(body.BodyType == BodyType.Static && body.Writes == 1, "native wreck takeover");
            body = NewRound(); Tick(); GameMain.World.Remove(body.FarseerBody); Mod.RoundEnd(); Check(body.Writes == 1, "removed native body");
            body = NewRound(); Tick(); var next = Make("Dugong", GameMain.World);
            Submarine.MainSub.PhysicsBody = next.PhysicsBody; Submarine.MainSub.Info.Name = "Dugong"; Tick(); Mod.RoundEnd();
            Check(body.Writes == 1 && next.PhysicsBody.Writes == 0, "replacement wrapper");
            body = NewRound(); Tick(); var oldNative = body.FarseerBody;
            body.FarseerBody = Make("foreign", GameMain.World).PhysicsBody.FarseerBody;
            Submarine.MainSub.Info.Name = "Dugong"; Tick(); Mod.RoundEnd();
            Check(body.Writes == 1 && oldNative.BodyType == BodyType.Static && body.BodyType == BodyType.Dynamic, "replacement native");
            body = NewRound(); Tick(); Submarine.MainSub = Make("Dugong", GameMain.World); Tick(); Mod.RoundEnd();
            Check(body.Writes == 2 && Submarine.MainSub.PhysicsBody.Writes == 0, "live old sub releases only its own body");
            body = NewRound(); Tick(); GameMain.World = new World(); Tick(); Mod.RoundEnd(); Check(body.Writes == 1, "retired world");
            body = NewRound(); Tick(); GameMain.GameSession.Level = new(); Tick(); Mod.RoundEnd(); Check(body.Writes == 1, "retired level");
            body = NewRound(); Tick(); GameMain.GameSession = new(); Tick(); Mod.RoundEnd(); Check(body.Writes == 1, "retired session");
            body = NewRound(); Tick(); Submarine.Unloading = true; Mod.RoundEnd(); Submarine.Unloading = false; Check(body.Writes == 1, "unloading");
            body = NewRound(); body.FailAfterWrite = true; Tick(12);
            Check(ModuleHost.Errors.Count == 1 && body.BodyType == BodyType.Dynamic && body.Writes == 2, "partial native write rollback + circuit breaker");
            body = NewRound(); Tick(); Mod.Release(); Tick(12); Check(body.Writes == 2 && body.BodyType == BodyType.Dynamic, "plugin unload");
            Console.WriteLine("PASS real HarmonyX World.Step + Farseer: motion, gates, ownership, teardown, rollback, unload.");
        } finally { Mod.Release(); harmony.UnpatchSelf(); }
    }
}
