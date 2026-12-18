using System;
using System.Collections.Generic;
using System.Globalization;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Core;
using Vostok.Net;
using Vostok.Intro;

namespace Vostok.Cinematics;

internal static class CinematicClient
{
    private const double WeatherSyncTimeout = 25.0, AudioWarmTimeout = 8.0, VehicleReadyTimeout = 12.0, ReadyConfirmTimeout = 12.0, IntroTextTimeout = 36.0, MaxVeilDuration = 65.0;
    private const double ClientVeilGrace = .35, HostVeilGrace = .25;

    private static readonly CinematicReplica replica = new();
    private static readonly Dictionary<ulong, CinematicPresentation> views = new();
    private static readonly HashSet<ulong> hidden = new(), current = new(), waitingBindings = new();
    private static readonly List<ulong> expired = new();
    private static readonly WireWriter writer = new(2048);
    private static readonly Predicate<ulong> NotCurrentPredicate = static id => !current.Contains(id);

    private static CinematicCameraLease camera;
    private static CinematicPresentation selected;
    private static Camera handoverCamera;
    private static Vector2 handoverFromPos, handoverFromVel;
    private static float handoverFromLogZoom, handoverTargetLogZoom, handoverFromRot, handoverTargetRot, handoverElapsed;
    private static bool handoverActive;
    private const float HandoverDuration = 1.45f;
    private static object connection;
    private static CinematicReadiness readiness;
    private static double nextHello, nextViewport, previousMotion, nextReady, readyWaitSince, readySentAt, veilGraceUntil;
    private static float framePeriod = 1f / 60f;
    private static long sentBytes, receivedBytes;
    private static ulong readyCatalog, overlayOwner;
    private static uint readyEpoch, readySession, firstReadySequence, lastReadySequence, serverSyncEpoch;
    private static int syncReadyCount, syncTotalCount;
    private static byte serverSyncState;
    private static bool weatherReported;
    private static bool bindingsDirty, restoringCamera, drawingCamera, hudHidden, readyPending, readySent, overlayShown, syncVeil, roundSyncDone = true;

    internal static bool BlocksInput => camera != null || Intro.IntroDirectorClient.BlocksInput;
    internal static bool LocalReady => IsLocalEnvironmentReady();
    internal static int ActiveViewCount => views.Count;

    internal static void ApplyLocalActorMovement(Character character)
    {
        if (camera == null || selected == null || !ReferenceEquals(character, Character.Controlled) ||
            character.AnimController is not HumanoidAnimController anim ||
            anim.Collider?.LastServerState is not CharacterStateInfo state) return;
        CinematicStage stage = selected.Bindings.Plan.StageAt(selected.State.Stage);
        for (int i = 0; i < stage.CueCount; i++)
        {
            CinematicCue cue = stage.CueAt(i);
            if (cue.Action != CinematicAction.Move || (selected.State.Fired & (1UL << i)) == 0 ||
                selected.Age >= cue.At + cue.Duration || !ReferenceEquals(selected.Bindings.Entities[cue.Target], character)) continue;
            anim.TargetMovement = state.TargetMovement;
            if (MathF.Abs(state.TargetMovement.X) > .08f)
                anim.TargetDir = state.TargetMovement.X > 0f ? Direction.Right : Direction.Left;
            return;
        }
    }

    internal static void Attach(Harmony harmony)
    {
        Tagged.Changed += BindingsChanged;
        Humans.Changed += BindingsChanged;
        VostokNet.ReceiveSpan(CinematicWire.Channel, CinematicWire.MaximumPacket, Receive);
        CinematicEditor.Attach(harmony);
        harmony.Patch(AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(GameTime) }), postfix: ModuleHost.Bind(typeof(CinematicClient), nameof(Pump)));
        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Update), new[] { typeof(double) }), postfix: ModuleHost.Bind(typeof(CinematicClient), nameof(Update)));
        harmony.Patch(AccessTools.Method(typeof(Camera), nameof(Camera.MoveCamera)), prefix: ModuleHost.Bind(typeof(CinematicClient), nameof(MoveCamera)));
        harmony.Patch(AccessTools.Method(typeof(Camera), nameof(Camera.UpdateTransform), new[] { typeof(bool), typeof(bool) }),
            prefix: ModuleHost.Bind(typeof(CinematicClient), nameof(Transform)), postfix: ModuleHost.Bind(typeof(CinematicClient), nameof(Listener)));
        harmony.Patch(AccessTools.Method(typeof(GUI), nameof(GUI.Draw), new[] { typeof(Camera), typeof(SpriteBatch) }), postfix: ModuleHost.Bind(typeof(CinematicOverlay), nameof(CinematicOverlay.Draw)));
        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Draw), new[] { typeof(double), typeof(GraphicsDevice), typeof(SpriteBatch) }),
            prefix: new HarmonyMethod(typeof(CinematicClient), nameof(PrepareFrame)) { priority = Priority.First },
            finalizer: ModuleHost.Bind(typeof(CinematicClient), nameof(EndFrame)));
        harmony.Patch(AccessTools.Method(typeof(Barotrauma.Lights.LightManager), nameof(Barotrauma.Lights.LightManager.UpdateObstructVision)),
            prefix: ModuleHost.Bind(typeof(CinematicClient), nameof(AllowObstructVision)));
    }

    private static bool AllowObstructVision(Barotrauma.Lights.LightManager __instance, GraphicsDevice graphics)
    {
        if (Intro.IntroDirectorClient.IsCameraActive) return Intro.IntroDirectorClient.AllowObstructVision(__instance, graphics);
        if (camera == null) return true;
        if (__instance != null)
        {
            __instance.LosEnabled = false;
            __instance.LosMode = LosMode.None;
            __instance.ObstructVisionAmount = 0f;
            RenderTarget2D los = __instance.LosTexture;
            if (graphics != null && los != null && !los.IsDisposed)
            {
                using (Rendering.GraphicsPass.Capture(graphics))
                {
                    graphics.Textures[0] = null;
                    graphics.SetRenderTarget(los);
                    graphics.Clear(Color.White);
                }
            }
        }
        return false;
    }

    internal static void Request(byte operation, string[] args)
    {
        int len = args?.Length ?? 0;
        if (len > 20) throw new ArgumentException("Too many cinematic arguments");
        CinematicWire.Header(writer, operation);
        writer.U8((byte)len);
        for (int i = 0; i < len; i++)
        {
            if (args[i].Length > 128) throw new ArgumentException("Cinematic argument too long");
            writer.Text(args[i]);
        }
        sentBytes += writer.Length;
        VostokNet.SendBytes(CinematicWire.Channel, writer.Span, DeliveryMethod.Reliable);
    }

    private static void Receive(ReadOnlySpan<byte> payload)
    {
        receivedBytes += payload.Length;
        if (payload.Length >= 2 && payload[0] == CinematicWire.Version)
        {
            byte op = payload[1];
            if (op == CinematicWire.ReadyAccepted)
            {
                CinematicRoster currentRoster = replica.Latest;
                if (readyPending && readySent && currentRoster != null &&
                    CinematicWire.ReadReadyAccepted(payload, out uint epoch, out ulong catalog, out uint session, out uint sequence) &&
                    epoch == readyEpoch && catalog == readyCatalog && session == readySession &&
                    unchecked(sequence - firstReadySequence) <= unchecked(lastReadySequence - firstReadySequence) &&
                    readiness.Accept(epoch, catalog, currentRoster.Epoch, CinematicSubScenes.CatalogHash))
                {
                    readyPending = false;
                    veilGraceUntil = Timing.TotalTime + ClientVeilGrace;
                    NetTrace.State(CinematicWire.Channel, "ready-confirm", 0, epoch, sequence, session, 0, catalog);
                }
                return;
            }
            if (op == CinematicWire.SyncStatus)
            {
                if (CinematicWire.ReadSyncStatus(payload, out uint syncEpoch, out ushort readyCount, out ushort totalCount, out byte syncState))
                {
                    serverSyncEpoch = syncEpoch;
                    syncReadyCount = readyCount;
                    syncTotalCount = totalCount;
                    serverSyncState = syncState;
                }
                return;
            }
            if (op == 7)
            {
                var reader = new WireReader(payload.Slice(2));
                string message = reader.Text(512);
                if (!reader.Failed && reader.End) ModLog.Error("Cinematic server: " + message);
                return;
            }
        }
        if (!CinematicWire.ReadRoster(payload, out CinematicRoster roster)) return;
        bool accepted = replica.Accept(roster, Timing.TotalTime);
        if (NetTrace.Enabled)
        {
            NetTrace.State(CinematicWire.Channel, accepted ? "roster-accept" : "roster-stale", 0, roster.Epoch, roster.Sequence, 0, roster.Scenes.Length, CinematicWire.PayloadHash(payload), roster.ServerTime);
            if (accepted)
                for (int i = 0; i < roster.Scenes.Length; i++)
                {
                    CinematicSnapshot sc = roster.Scenes[i];
                    NetTrace.State(CinematicWire.Channel, "scene-accept", sc.Id, roster.Epoch, roster.Sequence, sc.Revision, sc.Stage,
                        CinematicWire.StateHash(sc.Revision, sc.Stage, sc.Fired, sc.Removed, sc.Retiring), roster.ServerTime);
                }
        }
        if (accepted)
        {
            bindingsDirty = true;
            ulong catalog = CinematicSubScenes.CatalogHash;
            if (catalog == 0 || !readiness.Ready(roster.Epoch, catalog)) readyPending = true;
        }
    }

    private static void BindingsChanged() => bindingsDirty = true;
    internal static void DetachBindings() { Tagged.Changed -= BindingsChanged; Humans.Changed -= BindingsChanged; }
    internal static void CatalogReady()
    {
        connection = GameMain.Client;
        readyPending = true;
        bindingsDirty = true;
        roundSyncDone = false;
        serverSyncState = 0;
        syncReadyCount = 0;
        syncTotalCount = 0;
        readyWaitSince = Timing.TotalTime;
        readySentAt = 0;
        CinematicOverlay.ArmSyncIntro();
        // Legacy RoundStart sync veil disabled when no legacy RoundStart scenes are pending (Vostok.Intro owns round start)
        if (CinematicSubScenes.Pending)
        {
            veilGraceUntil = Timing.TotalTime + (CinematicHost.Authority ? HostVeilGrace : ClientVeilGrace);
            CinematicOverlay.SetSyncProgress(0, 0, false, false);
            SetVeil(true);
            return;
        }
        roundSyncDone = true;
    }

    private static bool IsLocalEnvironmentReady()
    {
        double now = Timing.TotalTime;
        if (Screen.Selected is not GameScreen) { readyWaitSince = now; return false; }
        double waited = readyWaitSince > 0 ? now - readyWaitSince : 0;
        if (Weather.WeatherService.Active)
        {
            if (!Weather.WeatherService.Synchronized || !Weather.SnowRuntime.Ready)
            {
                if (readyWaitSince <= 0) readyWaitSince = now;
                if (IntroReadiness.AwaitWeather(waited, WeatherSyncTimeout, ref weatherReported, out bool warn)) return false;
                if (warn) ModLog.Warning("Cinematic weather sync timed out; continuing without full snow readiness");
            }
            if (!Weather.WeatherAudio.Warmed && waited < AudioWarmTimeout) return false;
        }
        if (Vostok.Vehicles.CinematicBridge.IsActive() && !Vostok.Vehicles.CinematicBridge.IsRoundReadyClient() && waited < VehicleReadyTimeout)
            return false;
        if (CinematicOverlay.IntroTextPending && waited < IntroTextTimeout)
            return false;
        return true;
    }

    private static void Ready()
    {
        CinematicRoster roster = replica.Latest;
        ulong catalog = CinematicSubScenes.CatalogHash;
        if (catalog == 0) { readyPending = false; return; }
        if (roster == null) return;
        if (readiness.Ready(roster.Epoch, catalog)) { readyPending = false; return; }
        double now = Timing.TotalTime;
        if (readyEpoch != roster.Epoch || readyCatalog != catalog)
        {
            readyEpoch = roster.Epoch; readyCatalog = catalog; nextReady = 0; readySent = false; readySentAt = 0; readyWaitSince = now;
        }
        if (!IsLocalEnvironmentReady() || now < nextReady) return;
        nextReady = now + 1.0;
        CinematicWire.WriteReady(writer, CinematicWire.ReadyRequest, roster.Epoch, catalog);
        sentBytes += writer.Length;
        if (VostokNet.TrySendBytes(CinematicWire.Channel, writer.Span, DeliveryMethod.Reliable, out uint session, out uint sequence))
        {
            if (readySentAt <= 0) readySentAt = now;
            if (!readySent || readySession != session || unchecked(sequence - firstReadySequence) >= 0x80000000u)
            { readySession = session; firstReadySequence = sequence; readySent = true; }
            lastReadySequence = sequence;
            NetTrace.State(CinematicWire.Channel, "ready-send", 0, roster.Epoch, sequence, session, 0, catalog);
        }
    }

    private static void UpdateVeil(bool pending, bool launching, double grace)
    {
        if (roundSyncDone) { if (syncVeil) SetVeil(false); return; }
        double now = Timing.TotalTime;
        if (readyWaitSince > 0 && now - readyWaitSince >= MaxVeilDuration)
        {
            roundSyncDone = true;
            veilGraceUntil = 0;
            SetVeil(false);
            return;
        }
        if (views.Count > 0) { roundSyncDone = true; veilGraceUntil = 0; SetVeil(false); return; }
        if (pending) { veilGraceUntil = now + grace; SetVeil(true); return; }
        if (launching) { veilGraceUntil = now + grace; SetVeil(true); CinematicOverlay.BeginSyncLaunch(); return; }
        if (syncVeil)
        {
            if (now < veilGraceUntil) return;
            roundSyncDone = true;
            SetVeil(false);
            return;
        }
        roundSyncDone = true;
    }

    private static void SetVeil(bool enabled)
    {
        if (syncVeil == enabled) return;
        syncVeil = enabled;
        CinematicOverlay.SetSyncVeil(enabled, views.Count > 0);
    }

    private static void Pump(GameTime __0)
    {
        float dt = (float)Math.Clamp(__0?.ElapsedGameTime.TotalSeconds ?? (1.0 / 60.0), 0.0, 0.05);
        if (Screen.Selected is GameScreen && GameMain.GameSession != null && !GameMain.Instance.LoadingScreenOpen && GameMain.GameSession.GameMode?.Paused != true)
        {
            Intro.IntroDirectorClient.Update(dt);
        }
        if (Screen.Selected is not GameScreen || !ReferenceEquals(connection, GameMain.Client))
        {
            bool roundLoading = GameMain.GameSession != null &&
                (GameMain.Instance.LoadingScreenOpen || ReferenceEquals(connection, GameMain.Client) && GameMain.Client?.RoundStarting == true);
            if (!roundLoading && (Screen.Selected is not GameScreen || !ReferenceEquals(connection, GameMain.Client)) &&
                Intro.IntroDirectorClient.Phase != Intro.IntroDirectorClient.ClientPhase.Idle)
                Intro.IntroDirectorClient.Reset();
            if (!roundLoading && (views.Count > 0 || camera != null || replica.Latest != null || readyPending || syncVeil)) Reset();
            connection = GameMain.Client;
            if (Screen.Selected is not GameScreen && CinematicHost.Authority && CinematicHost.Sessions.Count > 0) CinematicHost.Reset("Game screen left");
        }
    }

    private static void Update(double __0)
    {
        if (!ReferenceEquals(connection, GameMain.Client)) { Reset(); connection = GameMain.Client; }
        current.Clear();
        bool retryBindings = bindingsDirty;
        bindingsDirty = false;
        double now = Timing.TotalTime;

        if (CinematicHost.Authority)
        {
            foreach (CinematicSession session in CinematicHost.Sessions)
            {
                current.Add(session.Id);
                if (!views.TryGetValue(session.Id, out CinematicPresentation view))
                {
                    if (hidden.Contains(session.Id)) continue;
                    try { views.Add(session.Id, view = new CinematicPresentation(session.Bindings, Snapshot(session))); }
                    catch (Exception error) { hidden.Add(session.Id); ModLog.Once("Cinematic presentation: " + error.Message); continue; }
                }
                CopyState(session, view.State);
                view.SyncAge(session.Sequencer.StageElapsed, Motion.MotionClient.Runtime.Time);
            }
            bool localReady = IsLocalEnvironmentReady();
            int hostReady = localReady ? 1 : 0, hostTotal = 1;
#if SERVER
            if (GameMain.Server != null) CinematicSubScenes.GetSyncCounts(out hostReady, out hostTotal);
#endif
            bool waiting = CinematicSubScenes.WaitingForSync || !localReady;
            bool launching = CinematicSubScenes.LaunchPending && localReady;
            CinematicOverlay.SetSyncProgress(hostReady, hostTotal, localReady, launching || (!waiting && hostTotal > 0 && hostReady >= hostTotal));
            UpdateVeil(waiting, launching, HostVeilGrace);
        }
        else
        {
            if (readyPending) Ready();
            bool hasActiveScenes = views.Count > 0 || replica.Latest?.Scenes is { Length: > 0 };
            if (hasActiveScenes && now >= nextViewport && GameMain.GameScreen?.Cam is Camera obs)
            {
                nextViewport = now + .2;
                float rx = obs.Resolution.X, ry = obs.Resolution.Y;
                float diagonal = MathF.Sqrt(rx * rx + ry * ry) / (2f * MathF.Max(.05f, obs.Zoom));
                CinematicWire.Header(writer, 9);
                writer.F32(obs.Position.X); writer.F32(obs.Position.Y); writer.F32(diagonal); writer.F32(diagonal);
                sentBytes += writer.Length;
                VostokNet.SendBytes(CinematicWire.Channel, writer.Span, DeliveryMethod.Unreliable);
            }
            if (now >= nextHello)
            {
                CinematicRoster curRoster = replica.Latest;
                bool synced = curRoster != null && CinematicSubScenes.CatalogHash != 0 && readiness.Ready(curRoster.Epoch, CinematicSubScenes.CatalogHash);
                nextHello = now + (synced ? 10.0 : .5);
                CinematicWire.Header(writer, 0);
                writer.U64(BitConverter.DoubleToUInt64Bits(now));
                sentBytes += writer.Length;
                VostokNet.SendBytes(CinematicWire.Channel, writer.Span, DeliveryMethod.Reliable);
            }
            CinematicRoster roster = replica.Latest;
            if (roster != null && now - replica.ReceivedAt < 6.0)
            {
                double replicaAge = replica.Age(now);
                for (int s = 0; s < roster.Scenes.Length; s++)
                {
                    CinematicSnapshot state = roster.Scenes[s];
                    current.Add(state.Id);
                    if (!views.TryGetValue(state.Id, out CinematicPresentation view))
                    {
                        if (hidden.Contains(state.Id)) continue;
                        if (waitingBindings.Contains(state.Id) && !retryBindings) continue;
                        if (CinematicSubScenes.CatalogHash == 0) { waitingBindings.Add(state.Id); continue; }
                        try
                        {
                            if (!CinematicHost.Catalog.TryGetValue(state.Plan, out CinematicPlan plan) || plan.Hash != state.PlanHash ||
                                state.Bindings.Length != plan.BindingCount || state.Stage >= plan.StageCount)
                                throw new InvalidOperationException("Cinematic definition differs from the server: " + state.Plan);
                            var bindings = new Dictionary<string, ushort>(plan.BindingCount, StringComparer.Ordinal);
                            for (int i = 0; i < state.Bindings.Length; i++) bindings.Add(plan.Bindings[i].Id, state.Bindings[i]);
                            view = new CinematicPresentation(new CinematicBindings(plan, bindings, false, state.Removed, state.UnitsPerMetre), state);
                            views.Add(state.Id, view);
                            waitingBindings.Remove(state.Id);
                        }
                        catch (CinematicBindingUnavailableException error)
                        {
                            if (waitingBindings.Add(state.Id)) ModLog.Warning("Cinematic presentation waiting for entities: " + error.Message);
                            continue;
                        }
                        catch (Exception error) { hidden.Add(state.Id); ModLog.Once("Cinematic presentation rejected: " + error.Message); continue; }
                    }
                    if (state.Stage >= view.Bindings.Plan.StageCount || state.PlanHash != view.Bindings.Plan.Hash) { hidden.Add(state.Id); continue; }
                    view.Bindings.Retire(state.Removed);
                    view.State = state;
                    view.SyncAge(state.StageElapsed + replicaAge, Motion.MotionClient.Runtime.Time);
                }
            }
            bool readyWaitTimedOut = readySentAt > 0 && now - readySentAt >= ReadyConfirmTimeout;
            bool localReady = (!readyPending || (readyWaitTimedOut && serverSyncState == 0)) && IsLocalEnvironmentReady();
            int shownReady = syncTotalCount > 0 ? syncReadyCount : (localReady ? 1 : 0);
            int shownTotal = syncTotalCount > 0 ? syncTotalCount : 1;
            bool epochMatches = replica.Latest == null || serverSyncEpoch == replica.Latest.Epoch;
            bool waitingAll = !localReady || (serverSyncState == 1 && epochMatches);
            bool launching = !waitingAll && serverSyncState == 2 && epochMatches;
            CinematicOverlay.SetSyncProgress(shownReady, shownTotal, localReady, launching);
            UpdateVeil(waitingAll, launching, ClientVeilGrace);
        }

        if (views.Count > 0)
        {
            expired.Clear();
            foreach (var pair in views) if (!current.Contains(pair.Key)) expired.Add(pair.Key);
            for (int i = 0; i < expired.Count; i++)
            {
                ulong id = expired[i];
                CinematicPresentation gone = views[id];
                if (ReferenceEquals(selected, gone)) ReleaseCamera(true);
                gone.Dispose();
                views.Remove(id); hidden.Remove(id); waitingBindings.Remove(id);
            }
        }
        if (waitingBindings.Count > 0) waitingBindings.RemoveWhere(NotCurrentPredicate);
        if (hidden.Count > 0) hidden.RemoveWhere(NotCurrentPredicate);

        bool visible = false;
        CinematicPresentation next = null;
        if (views.Count > 0)
        {
            foreach (CinematicPresentation view in views.Values)
            {
                bool suppressed = view.State.Hidden || hidden.Contains(view.Id);
                view.Suppressed = suppressed;
                if (suppressed) { view.StopSounds(); view.RestoreLights(); continue; }
                visible = true;
                if (view.Bindings.Alive && view.Shot() != null && (next == null || view.Id > next.Id)) next = view;
            }
            ulong owner = next?.Id ?? 0;
            if (owner != overlayOwner) { CinematicOverlay.ResetScene(); overlayOwner = owner; }
            foreach (CinematicPresentation view in views.Values) view.OwnOverlay(ReferenceEquals(view, next));
        }
        else if (overlayOwner != 0)
        {
            CinematicOverlay.ResetScene();
            overlayOwner = 0;
        }

        if (visible) overlayShown = true;
        else if (overlayShown) { overlayShown = false; CinematicOverlay.Clear(); }

        if (!ReferenceEquals(next, selected))
        {
            ReleaseCamera(next == null);
            selected = next;
            if (selected != null && GameMain.GameScreen?.Cam != null)
            {
                handoverActive = false;
                handoverCamera = null;
                CharacterControlKernel.ResetInput(Character.Controlled);
                camera = new CinematicCameraLease(GameMain.GameScreen.Cam, selected);
            }
        }

        bool wantHideHud = camera != null;
        if (wantHideHud && !GUI.DisableHUD) { GUI.DisableHUD = true; hudHidden = true; }
        else if (!wantHideHud && hudHidden) { GUI.DisableHUD = false; hudHidden = false; }
    }

    private static CinematicSnapshot Snapshot(CinematicSession session)
    {
        Entity[] entities = session.Bindings.Entities;
        var state = new CinematicSnapshot
        {
            Id = session.Id, Plan = session.Bindings.Plan.Id, PlanHash = session.Bindings.Plan.Hash,
            Bindings = new ushort[entities.Length], FadeAges = new float[entities.Length]
        };
        for (int i = 0; i < entities.Length; i++) state.Bindings[i] = session.Bindings.Id(i);
        CopyState(session, state);
        return state;
    }

    private static void CopyState(CinematicSession session, CinematicSnapshot state)
    {
        CinematicSequencer q = session.Sequencer;
        var lifetime = session.Player.Lifetime;
        state.Stage = (ushort)q.Stage; state.StageElapsed = (float)q.StageElapsed; state.Elapsed = (float)q.Elapsed; state.Revision = q.Revision;
        for (int i = 0; i < state.FadeAges.Length; i++) state.FadeAges[i] = lifetime.FadeAge(i);
        state.Fired = q.Fired; state.Removed = lifetime.Removed; state.Retiring = lifetime.Retiring;
        state.UnitsPerMetre = session.Bindings.UnitsPerMetre;
        state.Hidden = q.Status != CinematicStatus.Running || q.PresentationSkipped;
    }

    private static bool MoveCamera(Camera __instance) =>
        Intro.IntroDirectorClient.AllowMoveCamera(__instance) &&
        (camera == null || !ReferenceEquals(camera.Camera, __instance)) &&
        (!handoverActive || !ReferenceEquals(handoverCamera, __instance));

    private static void Transform(Camera __instance, ref bool __0, ref bool __1)
    {
        Intro.IntroDirectorClient.PatchCameraTransform(__instance, ref __0, ref __1);
        if (restoringCamera || !drawingCamera || !ReferenceEquals(GameMain.GameScreen?.Cam, __instance)) return;
        if (camera != null || handoverActive) { __0 = false; __1 = false; }
    }

    private static void PrepareFrame(GameScreen __instance)
    {
        if (!ReferenceEquals(Screen.Selected, __instance)) return;
        if (Intro.IntroDirectorClient.IsCameraActive)
        {
            Intro.IntroDirectorClient.PrepareFrame(__instance);
            return;
        }
        Camera frame = __instance.Cam;
        double time = Motion.MotionClient.Runtime.Time;
        if (camera == null && !handoverActive && views.Count == 0 && !CinematicSoundTails.Active) { previousMotion = time; return; }
        drawingCamera = true;
        try
        {
            float dt = (float)Math.Clamp(time - previousMotion, 0.0, .1);
            previousMotion = time;
            bool paused = CinematicHost.Authority ? GameMain.GameSession?.GameMode?.Paused == true : replica.Latest?.Paused == true;
            if (paused) dt = 0f;
            else if (dt > 0f) framePeriod = dt;
            if (camera != null)
            {
                if (!camera.Prepare(framePeriod, time, paused)) ReleaseCamera(true);
            }
            if (handoverActive && ReferenceEquals(handoverCamera, frame))
            {
                Character controlled = Character.Controlled;
                if (controlled == null || controlled.Removed || controlled.IsDead)
                {
                    handoverActive = false;
                    handoverCamera = null;
                    frame.Zoom = MathF.Exp(handoverTargetLogZoom);
                    frame.Rotation = handoverTargetRot;
                }
                else
                {
                    handoverElapsed += dt;
                    float u = Math.Clamp(handoverElapsed / HandoverDuration, 0f, 1f);
                    float ease = u * u * u * (u * (u * 6f - 15f) + 10f);
                    controlled.AnimController?.Collider?.UpdateDrawPosition();
                    Vector2 drawPos = controlled.AnimController?.Collider?.DrawPosition ?? controlled.DrawPosition;
                    Vector2 targetPos = float.IsFinite(drawPos.X) && float.IsFinite(drawPos.Y) && Vector2.DistanceSquared(drawPos, controlled.WorldPosition) < 250000f
                        ? drawPos : controlled.WorldPosition;
                    Vector2 carry = handoverFromPos + handoverFromVel * (HandoverDuration * u * (1f - u) * (1f - u));
                    frame.Position = Vector2.Lerp(carry, targetPos, ease);
                    frame.TargetPos = targetPos;
                    frame.Zoom = MathF.Exp(MathHelper.Lerp(handoverFromLogZoom, handoverTargetLogZoom, ease));
                    frame.Rotation = MathHelper.Lerp(handoverFromRot, handoverTargetRot, ease);
                    if (u >= 1f)
                    {
                        handoverActive = false;
                        handoverCamera = null;
                    }
                }
            }
            if (camera != null || handoverActive) frame.UpdateTransform(false, false);
            CinematicSoundTails.Step(dt);
            if (views.Count > 0)
            {
                Vector2 pos = frame.Position, vel = camera?.Velocity ?? Vector2.Zero;
                foreach (CinematicPresentation view in views.Values) view.Effects(dt, pos, vel);
            }
        }
        catch (Exception error)
        {
            ModLog.Once("Cinematic camera recovered: " + error.Message);
            if (selected != null) hidden.Add(selected.Id);
            ReleaseCamera(false);
        }
    }

    private static void Listener(Camera __instance)
    {
        if (drawingCamera && camera != null && ReferenceEquals(camera.Camera, __instance)) camera.Listener();
    }

    private static Exception EndFrame(Exception __exception)
    {
        drawingCamera = false;
        if (views.Count > 0) foreach (CinematicPresentation view in views.Values) view.RestoreLights();
        return __exception;
    }

    internal static int StopAll()
    {
        var ids = new HashSet<ulong>();
        foreach (ulong id in views.Keys) if (id != 0) ids.Add(id);
        if (replica.Latest?.Scenes is { Length: > 0 } scenes)
            for (int i = 0; i < scenes.Length; i++)
                if (scenes[i].Id != 0) ids.Add(scenes[i].Id);
        if (selected != null && selected.Id != 0) ids.Add(selected.Id);

        foreach (ulong id in ids)
        {
            hidden.Add(id);
            if (views.TryGetValue(id, out CinematicPresentation view)) { view.StopSounds(); view.RestoreLights(); }
            CinematicModule.Command(2, new[] { id.ToString(CultureInfo.InvariantCulture) });
        }
        if (camera != null || selected != null) ReleaseCamera(false);
        SetVeil(false);
        return ids.Count;
    }

    internal static void Skip(string[] args)
    {
        if (Intro.IntroDirectorClient.IsCameraActive && args is not { Length: > 0 })
        {
            Intro.IntroDirectorClient.RequestSkip();
            return;
        }
        ulong id = selected?.Id ?? 0;
        if (args is { Length: > 0 } && !ulong.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out id))
        { ModLog.Error("Invalid cinematic instance id"); return; }
        if (id == 0) return;
        hidden.Add(id);
        if (views.TryGetValue(id, out CinematicPresentation view)) { view.StopSounds(); view.RestoreLights(); }
        if (selected?.Id == id) ReleaseCamera(true);
        if (!CinematicHost.Authority)
        {
            CinematicWire.Header(writer, 6); writer.U64(id);
            sentBytes += writer.Length;
            VostokNet.SendBytes(CinematicWire.Channel, writer.Span, DeliveryMethod.Reliable);
        }
    }

    private static void ReleaseCamera(bool allowHandover = false)
    {
        CinematicCameraLease owned = camera;
        camera = null; selected = null;
        bool smooth = allowHandover && owned != null && !Motion.MotionClient.Runtime.ReducedMotion &&
            Character.Controlled is { Removed: false, IsDead: false };
        if (smooth)
        {
            handoverCamera = owned.Camera;
            handoverFromPos = owned.CurrentPosition;
            handoverFromVel = owned.Velocity;
            handoverFromLogZoom = MathF.Log(MathF.Max(.05f, owned.CurrentZoom));
            handoverTargetLogZoom = MathF.Log(MathF.Max(.05f, owned.OriginalZoom));
            handoverFromRot = owned.CurrentRotation;
            handoverTargetRot = owned.OriginalRotation;
            handoverElapsed = 0f;
            handoverActive = true;
        }
        else
        {
            handoverActive = false;
            handoverCamera = null;
        }
        restoringCamera = true;
        try {
            if (owned != null) {
                owned.Release(smooth);
                CharacterControlKernel.ResumeMovement(Character.Controlled, true);
            }
        }
        catch (Exception error) { ModLog.Error("Cinematic camera release: " + error.Message); handoverActive = false; handoverCamera = null; }
        finally
        {
            restoringCamera = false;
            if (hudHidden) { GUI.DisableHUD = false; hudHidden = false; }
        }
    }

    internal static void Reset()
    {
        SetVeil(false);
        CinematicOverlay.Reset();
        overlayShown = false; overlayOwner = 0; veilGraceUntil = 0;
        handoverActive = false; handoverCamera = null;
        ReleaseCamera(false);
        foreach (CinematicPresentation view in views.Values) view.Dispose();
        CinematicSoundTails.Reset();
        views.Clear(); hidden.Clear(); current.Clear(); expired.Clear(); waitingBindings.Clear();
        bindingsDirty = false;
        replica.Reset();
        nextHello = nextViewport = nextReady = readyWaitSince = readySentAt = 0;
        previousMotion = Motion.MotionClient.Runtime.Time;
        readiness = default;
        readyPending = readySent = weatherReported = false;
        roundSyncDone = true;
        serverSyncState = 0;
        readyEpoch = readySession = firstReadySequence = lastReadySequence = serverSyncEpoch = 0;
        syncReadyCount = syncTotalCount = 0;
        readyCatalog = 0;
        framePeriod = 1f / 60f;
    }

    internal static void Status() =>
        ModLog.Message($"cinematic client views={views.Count} camera={selected?.Id ?? 0} sent={sentBytes}B received={receivedBytes}B rtt={replica.RoundTripSeconds:F3}s motion properties={Motion.MotionClient.Runtime.Statistics().Properties}; GPU time unmeasured");
}