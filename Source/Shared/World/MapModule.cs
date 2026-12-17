using System;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Vostok.Core;
using Vostok.Weather;

namespace Vostok.Maps {
    // One lease on one live body. The prefix never replaces, repeats, or suppresses World.Step.
    public sealed class MapModule : IModule, IRoundEnd {
        private static MapModule active;
        private GameSession session;
        private Level level;
        private World world;
        private Submarine station;
        private PhysicsBody observed;
        private Body native;
        private bool ownsStatic, disabledForRound, expectWrapper, expectNative;

        public void Attach(Harmony harmony) {
            if (active != null) throw new InvalidOperationException("map owner already attached");
            var step = AccessTools.Method(typeof(World), nameof(World.Step), new[] { typeof(float) })
                ?? throw new MissingMethodException(typeof(World).FullName, nameof(World.Step));
            // Observe an explicit third-party write, even Static -> Static (the wrapper can return early)
            // or Dynamic -> Static between two steps. Never redirect a setter or touch unrelated bodies.
            var wrapperSetter = AccessTools.PropertySetter(typeof(PhysicsBody), nameof(PhysicsBody.BodyType))
                ?? throw new MissingMethodException(typeof(PhysicsBody).FullName, "set_BodyType");
            var nativeSetter = AccessTools.PropertySetter(typeof(Body), nameof(Body.BodyType))
                ?? throw new MissingMethodException(typeof(Body).FullName, "set_BodyType");
            harmony.Patch(wrapperSetter, prefix: new HarmonyMethod(typeof(MapModule), nameof(WrapperWrite)) { priority = Priority.First });
            harmony.Patch(nativeSetter, prefix: new HarmonyMethod(typeof(MapModule), nameof(NativeWrite)) { priority = Priority.First });
            harmony.Patch(step, prefix: new HarmonyMethod(typeof(MapModule), nameof(BeforeStep)) { priority = Priority.First + 200 });
            active = this; // Never mutate physics during patch installation.
        }

        public void RoundStart() {
            if (!ReferenceEquals(active, this)) return;
            RoundEnd();
            session = GameMain.GameSession;
            level = session?.Level;
            world = GameMain.World;
            disabledForRound = false;
        }

        public void RoundEnd() {
            try { Relinquish(); }
            finally { session = null; level = null; world = null; }
        }

        public void Release() {
            if (!ReferenceEquals(active, this)) return;
            active = null;
            RoundEnd();
        }

        private static void BeforeStep(World __instance) {
            if (ReferenceEquals(__instance, GameMain.World)) active?.Synchronize();
        }

        private static void WrapperWrite(PhysicsBody __instance, BodyType __0) {
            var owner = active;
            if (owner == null || !owner.ownsStatic || !ReferenceEquals(__instance, owner.observed)) return;
            if (owner.expectWrapper && __0 == BodyType.Static) owner.expectWrapper = false;
            else owner.YieldToOtherOwner();
        }

        private static void NativeWrite(Body __instance, BodyType __0) {
            var owner = active;
            if (owner == null || !owner.ownsStatic || !ReferenceEquals(__instance, owner.native)) return;
            if (owner.expectNative && __0 == BodyType.Static) owner.expectNative = false;
            else owner.YieldToOtherOwner();
        }

        private void YieldToOtherOwner() {
            ownsStatic = false;
            disabledForRound = true;
        }

        private bool SameRound => session != null && ReferenceEquals(session, GameMain.GameSession)
            && level != null && ReferenceEquals(level, session.Level)
            && world != null && ReferenceEquals(world, GameMain.World);

        private static bool Supported(GameModePreset mode) => mode != null
            && (ReferenceEquals(mode, GameModePreset.Sandbox) || ReferenceEquals(mode, GameModePreset.DevSandbox)
                || ReferenceEquals(mode, GameModePreset.Mission) || ReferenceEquals(mode, GameModePreset.SinglePlayerCampaign)
                || ReferenceEquals(mode, GameModePreset.MultiPlayerCampaign));

        private static bool StationProfile(string name, string[] maps) {
            // The authored station gets its own opt-in. A validated wildcard weather profile covers it
            // too, but never turns another map into a station. Mirror Config.Applies without its per-step closure.
            if (!string.Equals(name, "ВОСТОК-10", StringComparison.OrdinalIgnoreCase) || maps == null) return false;
            foreach (string entry in maps)
                if (entry == "*" || string.Equals(name, entry, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private void Synchronize() {
            if (session == null) return;
            if (!SameRound || !session.IsRunning || session.RoundEnding || Submarine.Unloading) { RoundEnd(); return; }
            if (world.IsLocked || disabledForRound) return;
            Submarine sub = Submarine.MainSub;
            PhysicsBody body = sub?.PhysicsBody;
            Body current = body?.FarseerBody;
            bool eligible = sub != null && !sub.Removed && sub.Info?.IsPlayer == true
                && body != null && !body.Removed && current != null && ReferenceEquals(current.World, world) && ReferenceEquals(current.UserData, sub)
                && Supported(session.GameMode?.Preset) && WeatherService.Active && WeatherService.Synchronized
                && StationProfile(sub.Info.Name, WeatherService.Config?.Maps);

            if (observed != null && (!eligible || !ReferenceEquals(station, sub) || !ReferenceEquals(observed, body) || !ReferenceEquals(native, current))) {
                Relinquish();
                return; // A type change can invoke other owners. Resolve a fresh candidate next step.
            }
            if (!eligible) return;
            if (observed == null) {
                station = sub; observed = body; native = current;
                // Do not claim a native static body or take control of a kinematic one.
                if (body.BodyType != BodyType.Dynamic) return;
                try {
                    // Record the pending write first: native setters can throw after changing the value.
                    ownsStatic = expectWrapper = expectNative = true;
                    body.BodyType = BodyType.Static;
                } catch (Exception error) {
                    disabledForRound = true;
                    Relinquish();
                    ModuleHost.ReportFailure("map anchor", error);
                } finally { expectWrapper = expectNative = false; }
            } else if (ownsStatic && body.BodyType != BodyType.Static) {
                // A competing owner changed the type. Don't fight it next tick or undo it on release.
                YieldToOtherOwner();
            }
        }

        private void Relinquish() {
            bool restore = ownsStatic && SameRound && !Submarine.Unloading && station != null && !station.Removed
                && station.Info?.IsPlayer == true && observed != null && !observed.Removed
                && ReferenceEquals(station.PhysicsBody, observed) && ReferenceEquals(observed.FarseerBody, native)
                && native != null && ReferenceEquals(native.World, world) && ReferenceEquals(native.UserData, station) && observed.BodyType == BodyType.Static;
            PhysicsBody body = observed;
            ownsStatic = false; station = null; observed = null; native = null;
            if (!restore) return;
            try {
                if (world.IsLocked) throw new InvalidOperationException("cannot release map body inside a locked physics step");
                body.BodyType = BodyType.Dynamic; // Only the type this lease replaced. Never replay velocity.
            } catch (Exception error) {
                disabledForRound = true;
                ModuleHost.ReportFailure("map unanchor", error);
            }
        }
    }
}
