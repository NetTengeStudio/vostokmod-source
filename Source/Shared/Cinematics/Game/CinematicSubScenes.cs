using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Core;
#if SERVER
using Barotrauma.Networking;
#endif

namespace Vostok.Cinematics {
    internal static class CinematicSubScenes {
        private static bool starting;
        internal static ulong CatalogHash { get; private set; }
        internal static bool Pending => pending.Count > 0;
        internal static bool WaitingForSync
        {
            get
            {
                for (int i = 0; i < pending.Count; i++) if (pending[i].ReadySince < 0) return true;
                return false;
            }
        }
        internal static bool LaunchPending
        {
            get
            {
                if (pending.Count == 0) return false;
                for (int i = 0; i < pending.Count; i++) if (pending[i].ReadySince < 0) return false;
                return true;
            }
        }
        internal static readonly Dictionary<string, CinematicAuthoredScene> Scenes = new Dictionary<string, CinematicAuthoredScene>(StringComparer.Ordinal);
        private sealed class PendingScene {
            internal readonly CinematicAuthoredScene Scene;
            internal CinematicPreparation Preparation;
            internal double BindStartedAt = -1, WaitStartedAt = -1, ReadySince = -1;
            internal int HoldResets;
            internal bool TimeoutWarned { get; set; }
            internal PendingScene(CinematicAuthoredScene scene) => Scene = scene;
        }
        private const double ReadinessTimeoutSeconds = 60.0, LaunchHoldSeconds = 0.9, BindingTimeoutSeconds = 12.0;
        private const int MaxHoldResets = 5;
        private static readonly List<PendingScene> pending = new List<PendingScene>();

        internal static List<CinematicAuthoredScene> Compile(Submarine submarine, bool editor) {
            var records = new List<CinematicMarkerRecord>();
            var entities = new List<CinematicEntityRecord>();
            var known = new HashSet<ushort>();
            BovCinematicAdapter.TryCreate(out BovCinematicAdapter bov, out string bovFailure);
            string vehicleCause = bov == null ? "Вертолёт не опознан: " + bovFailure : null;
            Span<int> seats = stackalloc int[16];
            foreach (VostokCineMarker marker in VostokCineMarker.All) {
                Item item = marker.Owner;
                if (item.Removed || !ReferenceEquals(item.Submarine, submarine)) continue;
                if (editor && marker.MarkerKind is CinematicMarkerKind.Camera or CinematicMarkerKind.Effect) marker.CaptureSubjectOffset();
                CinematicMarkerRecord record = marker.Record();
                records.Add(record);
                foreach (MapEntity linked in item.linkedTo) {
                    if (linked is not Item other || other.Removed || other.GetComponent<VostokCineMarker>() != null || !known.Add(other.ID)) continue;
                    var entity = new CinematicEntityRecord { Id = other.ID, Kind = CinematicEntityKind.Item, Name = other.Prefab.Identifier.Value };
                    if (bov != null && bov.IsRotorcraft(other)) {
                        entity.Kind = CinematicEntityKind.Rotorcraft;
                        int count = bov.PassengerSeats(other, seats);
                        entity.PassengerSeats = seats.Slice(0, count).ToArray();
                    } else if (bov != null && other.HasTag("vostok_vehicle".ToIdentifier())) vehicleCause ??= "Предмет " + other.Prefab.Identifier.Value + " #" + other.ID + " связан, но BOV не считает его вертолётом (нет компонента машины или данных ротора)";
                    entities.Add(entity);
                }
            }
            List<CinematicAuthoredScene> scenes = CinematicAuthoring.Compile(records, entities);
            if (vehicleCause != null) foreach (CinematicAuthoredScene scene in scenes) if (!scene.Valid) scene.Diagnostics.Insert(0, new CinematicDiagnostic(scene.SceneMarker, CinematicSeverity.Error, vehicleCause));
            return scenes;
        }

        internal static void RoundStart() {
            Reset(); Scenes.Clear(); CinematicHost.Catalog.Clear();
            CatalogHash = 0;
            foreach (Submarine submarine in Submarine.Loaded) {
                foreach (CinematicAuthoredScene scene in Compile(submarine, false)) {
                    foreach (CinematicDiagnostic d in scene.Diagnostics) {
                        string line = "Cinematic " + scene.Id + " in " + submarine.Info?.Name + ": " + d;
                        if (d.Severity == CinematicSeverity.Error) ModLog.Error(line); else ModLog.Message(line);
                    }
                    if (!scene.Valid) continue;
                    RegisterScene(scene);
                }
            }
            List<CinematicAuthoredScene> documents = CinematicDocumentLoader.LoadEnabled();
            var replaced = new List<string>();
            foreach (CinematicAuthoredScene document in documents) {
                if (!document.Valid || !document.OverridesRoundStart || document.Trigger != CinematicSceneTrigger.RoundStart) continue;
                foreach (var entry in Scenes)
                    if (entry.Value.Trigger == CinematicSceneTrigger.RoundStart &&
                        (document.SceneMarker == 0 || document.SceneMarker == entry.Value.SceneMarker)) replaced.Add(entry.Key);
            }
            foreach (string id in replaced) { Scenes.Remove(id); CinematicHost.Catalog.Remove(id); }
            if (replaced.Count != 0) pending.RemoveAll(entry => !Scenes.ContainsKey(entry.Scene.Id));
            foreach (CinematicAuthoredScene document in documents) if (document.Valid) RegisterScene(document);
            if (Scenes.Count > 0) ModLog.Message("Cinematic scenes active: " + string.Join(", ", Scenes.Keys));
            CatalogHash = CinematicReadiness.Fingerprint(CinematicHost.Catalog);
#if CLIENT
            CinematicClient.CatalogReady();
#endif
        }

        private static void RegisterScene(CinematicAuthoredScene scene) {
            if (!CinematicHost.Catalog.TryAdd(scene.Plan.Id, scene.Plan)) {
                ModLog.Error("Cinematic " + scene.Id + " is duplicated; skipping extra definition");
                return;
            }
            Scenes.Add(scene.Plan.Id, scene);
            if (CinematicHost.Authority && scene.Trigger == CinematicSceneTrigger.RoundStart &&
                !(Intro.IntroDirectorServer.OnStation && scene.Id == "mi8amtshvn_vostok"))
                pending.Add(new PendingScene(scene));
        }

        internal static void Reset() {
            for (int i = pending.Count - 1; i >= 0; i--) {
                try { pending[i].Preparation?.Dispose(); }
                catch (Exception error) { ModLog.Error("Cinematic preparation recovery: " + error.Message); }
            }
            pending.Clear();
        }

        internal static void BeforeSimulation() {
            if (!Pending || !CinematicHost.Authority || starting) return;
            starting = true;
            try {
                for (int i = 0; i < pending.Count;) {
                    PendingScene entry = pending[i];
                    CinematicAuthoredScene scene = entry.Scene;
                    try {
                        if (entry.BindStartedAt < 0) entry.BindStartedAt = Timing.TotalTime;
                        if (entry.WaitStartedAt < 0) entry.WaitStartedAt = Timing.TotalTime;
                        if (entry.Preparation == null) {
                            BovCinematicAdapter bov = null;
                            entry.Preparation = new CinematicPreparation(scene.Plan, CinematicHost.ReserveId(), binding => {
                                if (bov == null && !BovCinematicAdapter.TryCreate(out bov, out string failure)) throw new CinematicBindingUnavailableException(failure);
                                string name = scene.Plan.Bindings[binding].Id;
                                if (!scene.Bindings.TryGetValue(name, out ushort id) || Entity.FindEntityByID(id) is not Item { Removed: false } item)
                                    throw new CinematicBindingUnavailableException("Preparation vehicle is missing: " + name);
                                if (!bov.Read(item, out _)) throw new CinematicBindingUnavailableException("Preparation vehicle is not live: " + name);
                                return new LiveRotorcraft(bov, item);
                            });
                        }
                        if (!entry.Preparation.Step())
                        {
                            ModLog.Message("Cinematic " + scene.Id + " preparation hold lost; resetting preparation");
                            try { entry.Preparation.Dispose(); }
                            catch (Exception ex) { ModLog.RateLimited("cinematic.prep.dispose", $"Cinematic preparation dispose failed: {ex.Message}"); }
                            entry.Preparation = null;
                            entry.ReadySince = -1;
                            if (++entry.HoldResets <= MaxHoldResets && Timing.TotalTime - entry.WaitStartedAt < ReadinessTimeoutSeconds) { i++; continue; }
                            throw new InvalidOperationException("Cinematic prepared airframe became unavailable");
                        }
                        if (!PassengersReady(entry)) { entry.ReadySince = -1; i++; continue; }
                        if (entry.ReadySince < 0) { entry.ReadySince = Timing.TotalTime; i++; continue; }
                        if (Timing.TotalTime - entry.ReadySince < LaunchHoldSeconds) { i++; continue; }
                        CinematicHost.Start(scene.Plan.Id, scene.Bindings, null, entry.Preparation);
                    } catch (CinematicBindingUnavailableException error) {
                        if (Timing.TotalTime - entry.BindStartedAt < BindingTimeoutSeconds) { i++; continue; }
                        ModLog.Error("Cinematic " + scene.Id + " binding timed out: " + error.Message);
                    }
                    catch (Exception error) { ModLog.Error("Cinematic " + scene.Id + " did not start: " + error.Message); }
                    try { entry.Preparation?.Dispose(); }
                    catch (Exception error) { ModLog.Error("Cinematic preparation recovery: " + error.Message); }
                    pending.RemoveAt(i);
                }
            } finally { starting = false; }
        }

#if SERVER
        private static bool IsSyncParticipant(Client client) {
            if (client == null || client.Connection == null || client.NeedsMidRoundSync) return false;
            if (client.SpectateOnly && client.Character == null &&
                (GameMain.Server.ServerSettings.AllowSpectating || client.Connection == GameMain.Server.OwnerConnection)) return false;
            if (client.AFK && GameMain.Server.ServerSettings.AllowAFK && client.Character == null) return false;
            if (client.Character == null && client.CharacterInfo?.PermanentlyDead == true) return false;
            return true;
        }

        private static bool IsClientSynchronized(Client client) =>
            client.InGame &&
            client.Character is { IsDead: false, Removed: false, ClientDisconnected: false } &&
            CinematicServer.Ready(client) &&
            (!Weather.WeatherService.Active || Weather.WeatherNetwork.IsClientReady(client)) &&
            Vostok.Vehicles.CinematicBridge.IsClientVerified(client);

        internal static void GetSyncCounts(out int ready, out int total) {
            ready = 0; total = 0;
            if (GameMain.Server == null || !GameMain.Server.GameStarted) return;
            foreach (Client client in GameMain.Server.ConnectedClients) {
                if (!IsSyncParticipant(client)) continue;
                total++;
                if (IsClientSynchronized(client)) ready++;
            }
        }
#endif

        private static bool PassengersReady(PendingScene entry) {
#if SERVER
            if (GameMain.Server == null || !GameMain.Server.GameStarted || GameMain.Server.ConnectedClients.Count == 0) return false;
            if (entry.WaitStartedAt < 0) entry.WaitStartedAt = Timing.TotalTime;
            bool timedOut = Timing.TotalTime - entry.WaitStartedAt >= ReadinessTimeoutSeconds;
            string unreadyNames = null;
            foreach (Client client in GameMain.Server.ConnectedClients) {
                if (!IsSyncParticipant(client) || IsClientSynchronized(client)) continue;
                if (!timedOut) return false;
                unreadyNames = unreadyNames == null ? client.Name : unreadyNames + ", " + client.Name;
            }
            if (timedOut && unreadyNames != null && !entry.TimeoutWarned) {
                entry.TimeoutWarned = true;
                ModLog.Error("Cinematic " + entry.Scene.Id + ": readiness timed out after " + ReadinessTimeoutSeconds.ToString("0") + "s for [" + unreadyNames + "]; starting with ready crew");
            }
            return true;
#elif CLIENT
            return Character.Controlled is { IsDead: false, Removed: false } && CinematicClient.LocalReady;
#else
            return true;
#endif
        }
        internal static void Signal(string signal) {
            if (!CinematicHost.Authority || string.IsNullOrEmpty(signal)) return;
            foreach (CinematicAuthoredScene scene in Scenes.Values) if (scene.Trigger == CinematicSceneTrigger.Signal && scene.TriggerSignal == signal) Begin(scene);
        }

        internal static bool Begin(CinematicAuthoredScene scene) {
            try { CinematicHost.Start(scene.Plan.Id, scene.Bindings); return true; }
            catch (Exception error) { ModLog.Error("Cinematic " + scene.Id + " did not start: " + error.Message); return false; }
        }

        internal static List<Character> PassengerCandidates() {
            var result = new List<Character>();
            CollectPassengers(result, new List<Character>());
            return result;
        }

        internal static void CollectPassengers(List<Character> result, List<Character> crew) {
            result.Clear();
            crew.Clear();
#if SERVER
            if (GameMain.Server != null)
                foreach (Client client in GameMain.Server.ConnectedClients)
                    if (client.Connection != null && client.InGame && !client.NeedsMidRoundSync &&
                        client.Character is { IsDead: false, Removed: false, IsIncapacitated: false, ClientDisconnected: false } character &&
                        !result.Contains(character))
                        result.Add(character);
#else
            if (Character.Controlled is { IsDead: false, Removed: false } controlled) result.Add(controlled);
#endif
            foreach (Character character in Character.CharacterList) {
#if SERVER
                if (character is AICharacter { IsDead: false, Removed: false, IsHuman: true, IsIncapacitated: false, ClientDisconnected: false, IsRemotePlayer: false } &&
                    character.TeamID == CharacterTeamType.Team1 && !result.Contains(character))
                    crew.Add(character);
#else
                if (character is { IsDead: false, Removed: false, IsHuman: true, IsIncapacitated: false } &&
                    character.TeamID == CharacterTeamType.Team1 && !result.Contains(character))
                    crew.Add(character);
#endif
            }
            crew.Sort((a, b) => a.ID.CompareTo(b.ID));
            result.AddRange(crew);
        }
    }
}
