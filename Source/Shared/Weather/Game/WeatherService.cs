using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Weather.Snow;

namespace Vostok.Weather {
    public static class WeatherService {
        public static WeatherConfig Config { get; private set; }
        private static WeatherRuntime runtime;
        public static WeatherDirector Director => runtime?.Director;
        public static WeatherState Current => runtime?.Current ?? default;
        public static SolarState Sun => runtime?.Sun ?? default;
        public static LightColor OutdoorLight => runtime?.OutdoorLight ?? default;
        public static bool Synchronized => runtime?.Ready ?? false;
        internal static bool NeedsSnapshot => runtime?.NeedsSnapshot ?? true;
        private sealed class UpdateListener {
            internal readonly Action<float> Handler;
            internal readonly Action Step;
            internal readonly string Name;
            internal UpdateListener(Action<float> handler) { Handler = handler; Step = Invoke; Name = handler.Method.DeclaringType.FullName + "." + handler.Method.Name; }
            private void Invoke() => Handler(frameSeconds);
        }
        private static readonly List<UpdateListener> listeners = new List<UpdateListener>();
        public static event Action<float> Updated {
            add {
                if (value == null) return;
                for (int i = 0; i < listeners.Count; i++) if (listeners[i].Handler == value) return;
                listeners.Add(new UpdateListener(value));
            }
            remove {
                for (int i = listeners.Count - 1; i >= 0; i--) if (listeners[i].Handler == value) { listeners.RemoveAt(i); break; }
            }
        }
        public static WeatherGrid Grid { get; internal set; }
        public static readonly WeatherClock Clock = new WeatherClock();
        internal static SnowFlights Flights => SnowRuntime.Field?.Flights;
        public static bool Active { get; private set; }
        public static bool Authority => GameMain.NetworkMember == null || GameMain.NetworkMember.IsServer;
        public static bool FlightAllowed => !Active || PolarExposure.FlightAllowed(Current, Config);
        public static bool OutsideWorkAllowed => !Active || Current.Visibility >= 20 && Current.WindSpeed < Config.StormWind;
        public static uint Epoch => runtime?.Epoch ?? 0;
        public static bool InZone(Vector2 worldPoint) {
            Vec2 point = WeatherMap.Local(worldPoint);
            return Grid != null && Grid.Bounds.Contains(point.X, point.Y);
        }
        public static event Action<bool> StormWarning;
        private static float accumulator;
        private const string SnowSimulationName = "snow simulation", FlightsName = "snow flights", BloodName = "snow blood", SupportName = "snow support", NetworkName = "weather network", ClientName = "weather client";
        private static readonly SubsystemGuard guard = new SubsystemGuard(FaultPolicy.TripLimit, typeof(WeatherService).Assembly, ModLog.Error, FaultRecoveryMode.ResetOnTrip);
        private static readonly SubsystemGuard mapGuard = new SubsystemGuard(FaultPolicy.TripLimit, typeof(WeatherService).Assembly, ModLog.Error, FaultRecoveryMode.StatelessRetry);
        private const string MapRebuildName = "weather map";
        private static readonly Action rebuildMap = WeatherMap.Rebuild;
        private static readonly Action snowSimulation = SimulateSnow, contactLoads = StepContactLoads, flightsStep = StepFlights, bloodStep = StepBlood, supportUpdate = StepSupport, supportRelease = SnowContacts.ReleaseSupport, networkTick = WeatherNetwork.Tick;
        private static void ResetSnowSubsystem()
        {
#if SERVER
            WeatherNetwork.RetirePublisher();
#else
            WeatherNetwork.Reset();
#endif
        }
        private static void StepSupport() => SnowContacts.UpdateSupport(frameSeconds);
        private static readonly Action resetContactLoads = ResetContactLoads;
        private static void ResetContactLoads() {
            SnowRuntime.Field?.CancelContactStep();
            SnowContacts.BeginNativeStep();
            SnowContacts.ClearCharacters();
        }
        private static void StepContactLoads() {
            try
            {
                SnowRuntime.Step(frameSeconds);
                SnowRuntime.Field.CommitContactStep();
                SnowContacts.PublishStances(SnowRuntime.Field);
            }
            finally { SnowRuntime.Field?.CancelContactStep(); }
        }
#if CLIENT
        private static readonly Action clientStep = StepClient;
        private static void StepClient() => WeatherClient.Step(frameSeconds);
#endif
        private static float frameSeconds;
        private static void StepFlights() {
            SnowField snow = SnowRuntime.Field;
            if (snow == null) return;
            var journal=snow.Journal;
            // Match SnowJournal.ReplayBatch stage 1 order: StepGravity runs BEFORE BeginContactStep(false).
            snow.StepGravity(journal==null ? Current : SnowJournal.Sample(Director,journal.TickTime),
                journal==null ? frameSeconds : SnowJournal.Dt);
            journal?.Gravity();
            if (!snow.Flights.Impacts.IsEmpty) WeatherNetwork.Impacts(snow.Flights.Impacts);
        }
        private static void StepBlood() => WeatherBlood.Step(frameSeconds);
        private static void SimulateSnow() {
            if (Authority) {
                var journal=SnowRuntime.Field?.Journal;
                if (journal != null) {
                    journal.SyncWeatherControls(Director);
                    SnowRuntime.SyncJournalWakes(journal);
                }
                if (!Clock.Frozen) {
                    accumulator += frameSeconds;
                    while (accumulator >= SnowStep) {
                        accumulator -= SnowStep;
                        WeatherGameplay.Step(SnowStep);
                    }
                    double stepTime = journal == null ? Clock.Seconds
                        : (journal.Tick % SnowJournal.Interval == 0 ? Clock.Seconds : journal.TickTime + SnowJournal.Dt);
                    WeatherState stepWeather = journal==null ? Current : SnowJournal.Sample(Director,stepTime);
                    if (journal != null && Grid != null) {
                        Grid.SetPenetration(WeatherGrid.PenetrationLength(stepWeather.WindSpeed));
                        journal.SyncPenetration(Grid.Penetration);
                    }
                    journal?.Atmosphere(Clock.Seconds,false);
                    SnowRuntime.Weather(stepWeather, journal==null ? frameSeconds : SnowJournal.Dt);
                }
                else {
                    if (journal != null && Grid != null) journal.SyncPenetration(Grid.Penetration);
                    journal?.Atmosphere(Clock.Seconds,true);
                }
                WeatherGameplay.Physics(frameSeconds);
            }
#if CLIENT
            // In hybrid MP, confirmed snow state advances strictly through SnowJournal.Replay -> Adopt().
            SnowRuntime.Field?.AdvanceDisplay(frameSeconds);
#endif
        }
        private static bool warned;
        public const float UnitsPerMetre = 100, SnowStep = .25f;
        public static void Load() => Config = WeatherConfig.Load(ModAssets.Resolve("Content/Weather/weather.xml"), ModAssets.Resolve("Content/Weather/weather.xsd"));
        public static void StartRound() {
            Stop();
            if (Submarine.MainSub?.Info == null || !Config.Applies(Submarine.MainSub.Info.Name)) return;
            uint epoch = unchecked((uint)Environment.TickCount) ^ WeatherNoise.Seed(Level.Loaded?.Seed);
            if (epoch == 0) epoch = 1;
            runtime = new WeatherRuntime(Config, WeatherNoise.Seed(Level.Loaded?.Seed ?? Submarine.MainSub.Info.Name), epoch, Authority, Clock);
            Active = true; guard.Reset(); mapGuard.Reset(); pumpEscaped = 0; PumpCalls = 0;
            WeatherMap.Reset(); WeatherMap.Rebuild(); WeatherGameplay.Reset(); WeatherNetwork.Reset();
#if SERVER
            WeatherNetwork.StartSnowHistory();
#endif
            WeatherBov.Connect();
#if CLIENT
            WeatherClient.Start();
#endif
        }
        private static int pumpEscaped;
        internal static int PumpExceptions => pumpEscaped + guard.Faults(NetworkName);
        internal static long PumpCalls { get; private set; }
        internal static void PumpNetwork() {
            if (!Active) return;
            PumpCalls++;
            try {
#if CLIENT
            if (WeatherMap.RebuildDue && Screen.Selected is GameScreen) mapGuard.Run(MapRebuildName, rebuildMap);
#endif
            guard.Run(NetworkName, networkTick, ResetSnowSubsystem);
            } catch { pumpEscaped++; throw; }
        }
        internal static void Step(float dt) {
            if (!Active || dt <= 0 || !float.IsFinite(dt)) return;
            if (!Synchronized) {
                if (WeatherMap.RebuildDue) mapGuard.Run(MapRebuildName, rebuildMap);
                return;
            }
            frameSeconds = dt;
            Diagnostics.SnowSessionRecording.BeginStep(dt);
            runtime.Step(dt);
            WeatherMap.CheckMoved();
            if (WeatherMap.RebuildDue) mapGuard.Run(MapRebuildName, rebuildMap);
            WeatherMap.Refresh(Current, dt);
            Grid?.Settle(dt);
            WeatherBov.Update(Current);
#if CLIENT
            using (Diagnostics.FrameCosts.Snow.Measure())
#endif
            {
                guard.Run(SnowSimulationName, snowSimulation, ResetSnowSubsystem);
                if (Authority && SnowRuntime.Ready) guard.Run(FlightsName, flightsStep);
                else if (!Authority && SnowRuntime.Field != null && SnowRuntime.Field.Flights.Count > 0)
                {
                    SnowRuntime.Field.Flights.StepClient(SnowRuntime.Field, Current, frameSeconds);
#if CLIENT
                    if (!SnowRuntime.Field.Flights.ClientImpacts.IsEmpty)
                    {
                        WeatherClient.Particles.AddLandings(SnowRuntime.Field.Flights.ClientImpacts);
                        SnowRuntime.Field.Flights.ClearClientImpacts();
                    }
#endif
                }
                if (Authority && !Clock.Frozen) guard.Run(BloodName, bloodStep);
                guard.Run(SupportName, supportUpdate, supportRelease);
            }
            bool alarm = !OutsideWorkAllowed || Current.Warning > .5f;
            if (alarm != warned) { warned = alarm; StormWarning?.Invoke(alarm); }
            for (int i = 0; i < listeners.Count; i++) guard.Run(listeners[i].Name, listeners[i].Step);
        }
        internal static void ResolveContacts(float dt) {
            if (!Active || !(dt > 0) || !float.IsFinite(dt)) return;
            frameSeconds = dt;
#if CLIENT
            using (Diagnostics.FrameCosts.Contacts.Measure())
#endif
            {
#if CLIENT && SNOW_RD
                using (Diagnostics.FrameCosts.SnowLoads.Measure())
#endif
                if (SnowRuntime.Ready) guard.Run("snow contact loads", contactLoads, resetContactLoads);
            }
#if SERVER
            WeatherNetwork.EndSnowTick();
            VostokSnowShovel.ShovelNet.Flush();
#endif
            Diagnostics.SnowSessionRecording.EndStep();
#if CLIENT
            guard.Run(ClientName, clientStep);
#endif
        }
        internal static WeatherReceiveResult ApplyState(ReadOnlySpan<byte> payload) => runtime.ApplyState(payload);
        internal static bool SynchronizeClock(uint epoch, uint sequence, double seconds, double roundTrip, bool frozen) => runtime.SynchronizeClock(epoch, sequence, seconds, roundTrip, frozen);
        internal static void WriteState(Net.WireWriter writer, bool snapshot, uint revision) => runtime.WriteState(writer, snapshot, revision);
        public static LightColor SkylightAt(Vector2 world) {
            if (!Active || Grid == null) return default;
            Vec2 point = WeatherMap.Local(world);
            if (!Grid.Bounds.Contains(point.X, point.Y))
                return point.Y >= Grid.Bounds.Bottom - 40f ? OutdoorLight : default;
            return SkyLightField.Sample(Grid, point.X, point.Y, WeatherLighting.Environment(Current, Sun, OutdoorLight,
                Config?.SunContrast ?? 1.14f, Config?.MoonlessShare ?? WeatherLighting.MoonlessShare));
        }
        public static WeatherControl Set(WeatherControlKind kind, float a, float b = 0, float seconds = 30) {
            if (!Active || !Authority) throw new InvalidOperationException("Weather requires the authoritative Vostok round");
            WeatherControl control = runtime.Set(kind, a, b, seconds);
            WeatherNetwork.Changed(); return control;
        }
        public static void SetRegime(WeatherRegime regime, float seconds = 90) => Set(WeatherControlKind.Regime, (float)regime, seconds: seconds);
        public static void Freeze(bool value) { if (!Active || !Authority) throw new InvalidOperationException("Weather is server-owned and requires an active round"); runtime.Freeze(value); WeatherNetwork.Changed(); }
        public static void DisturbSnow(Vector2 worldPoint, float radiusMetres, float depthMetres, bool remove = false) {
            if (!Authority || !Active || SnowRuntime.Field == null) return;
            Vec2 point = WeatherMap.Local(worldPoint);
            if (remove)
                SnowRuntime.Field.Carve(point, MathF.Max(0.20f, radiusMetres), MathF.Max(depthMetres, 0.01f));
            else
                SnowRuntime.Field.PressInto(point, radiusMetres, depthMetres);
        }
        public static bool IndoorAt(Vector2 world) {
            Vec2 point = WeatherMap.Local(world);
            return Active && Grid != null && Grid.IsInterior(Grid.Index(point.X, point.Y));
        }
        public static float SkyAt(Vector2 world) {
            Vec2 point = WeatherMap.Local(world);
            return !Active || Grid == null || !Grid.Bounds.Contains(point.X, point.Y) ? 1 : Grid.ExposureAt(point.X, point.Y);
        }
        public static SnowFooting Footing(Vector2 footWorld, float below = SnowContactModel.FootBelow) => !Active || !SnowRuntime.Ready ? SnowFooting.Bare : SnowRuntime.Footing(WeatherMap.Local(footWorld), below);
        internal static float TreadLiftFromBed(in Vostok.Vehicles.Physics.StructuralBedHit hit, Vector2 up) {
            if (!Active || SnowRuntime.Field is not { } field || !WeatherMap.SnowBedId(hit.Fixture, out ulong surface)) return 0f;
            Vec2 normal = new(hit.Normal.X, hit.Normal.Y);
            Vec2 ray = new(up.X, up.Y);
            return field.TreadLiftFromBed(WeatherMap.Local(hit.WorldPoint), normal, ray, surface, predicted: !Authority) * UnitsPerMetre;
        }
        public static SnowFooting Footing(Character character) => character == null || !Active || !SnowRuntime.Ready
            ? SnowFooting.Bare
            : SnowRuntime.Footing(WeatherMap.Local(FootPoint(character)), SnowContactModel.FootBelow, character);
        public static Vector2 FootPoint(Character character) {
            Ragdoll body = character?.AnimController;
            Limb left = body?.GetLimb(LimbType.LeftFoot), right = body?.GetLimb(LimbType.RightFoot);
            if (left is { Removed: true } or { IsSevered: true }) left = null;
            if (right is { Removed: true } or { IsSevered: true }) right = null;
            Limb foot = left == null || right != null && right.WorldPosition.Y < left.WorldPosition.Y ? right : left;
            return foot?.WorldPosition ?? character?.WorldPosition ?? Vector2.Zero;
        }
        public static float Underfoot(Vector2 worldPoint, float belowMetres, out float depthMetres, out float compaction) {
            SnowFooting footing = Footing(worldPoint, belowMetres);
            depthMetres = footing.Depth; compaction = footing.Compaction;
            Vec2 point = WeatherMap.Local(worldPoint);
            return !Active || Grid == null ? 0 : Grid.Exposure(Grid.Index(point.X, point.Y));
        }
        public static void Stop() {
            Diagnostics.SnowSessionRecording.Finish("round ended");
            WeatherBlood.Clear();
#if CLIENT
            WeatherClient.Release();
#endif
            Flights?.Clear(); WeatherBov.Release(); WeatherGameplay.Reset(); WeatherMap.Reset(); SnowContacts.ReleaseSupport(); SnowRuntime.Stop();
            VostokSnowShovel.ShovelNet.Reset();
            Active = false; Grid = null; runtime = null; Clock.Reset(); accumulator = 0; warned = false;
            WeatherNetwork.Reset();
        }
    }
}
