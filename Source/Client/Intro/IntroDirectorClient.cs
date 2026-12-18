using System;
using Barotrauma;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Cinematics;
using Vostok.Core;
using Vostok.Net;

namespace Vostok.Intro;

internal static class IntroDirectorClient
{
    internal enum ClientPhase : byte
    {
        Idle = 0,
        WaitingForServer = 1,
        Preparing = 2,
        Playing = 3,
        Releasing = 4,
        Done = 5
    }

    private const float UnitsPerMetre = 100f;
    private const ulong AudioListenerOwner = 0x564F53544F4B494EuL;
    private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
    private const double PacketTimeoutSec = 18.0;
    private const float MaxTimeDilation = 0.05f; // +-5% smooth clock rate adjustment

    private static readonly IntroCameraRig cameraRig = new();
    private static readonly WireWriter writer = new(IntroWire.MaximumPacket);

    private static IntroSnapshot latest;
    private static bool hasSnapshot;
    private static ClientPhase phase = ClientPhase.Idle;
    private static ulong boundRoundGeneration;
    private static uint boundEpoch;
    private static string skipReason = "none";
    private static IntroState activeState = IntroState.Idle;
    private static float localElapsed;
    private static float smoothedRtt;
    private static float lastTimeScale = 1f;
    private static double lastSnapshotAt, nextPingAt, previousFrameTime, waiting, gameScreenEnteredAt;
    private static bool cameraOwned, hudHidden, drawingIntroCamera, subjectSmoothReady, lastSentLocalReady;
    private static byte lastSentFlags;
    private static Vector2 smoothedSubject, smoothedSubjectVel;
    private static float savedZoom, savedRotation;
    private static BovCinematicAdapter bov;
    private static Camera savedCamera;
    private static bool savedLos;
    private static LosMode savedMode;
    private static float savedObstruction;

    internal static int GracefulSkipCount { get; private set; }
    internal static string SkipReason => skipReason;
    internal static ClientPhase Phase => phase;
    internal static IntroStride[] Strides => latest.Actors;
    internal static bool IsCameraActive => cameraOwned;
    internal static bool BlocksInput => cameraOwned || (phase == ClientPhase.WaitingForServer && Screen.Selected is GameScreen);
    internal static IntroState ActiveState => activeState;
    internal static float LocalElapsed => localElapsed;
    internal static float SmoothedRttMs => smoothedRtt * 1000;
    internal static float TimeScale => lastTimeScale;

    internal static void Attach() => VostokNet.ReceiveSpan(IntroWire.Channel, IntroWire.MaximumPacket, ReceiveSnapshot);

    internal static void OnRoundStart()
    {
        Reset();
        boundRoundGeneration = ModuleHost.RoundGeneration;
        if (IntroDirectorServer.OnStation)
            phase = ClientPhase.WaitingForServer;
    }

    internal static void RequestSkip()
    {
        if (phase is ClientPhase.Idle or ClientPhase.Done) return;
        if (IntroDirectorServer.Authority) IntroDirectorServer.SkipToComplete("local");
        else
        {
            IntroWire.WriteSkipRequest(writer, latest.Epoch);
            VostokNet.SendBytes(IntroWire.Channel, writer.Span, DeliveryMethod.Reliable);
        }
        GracefulSkip("local skip requested");
    }

    private static bool IsCameraPhase(IntroState s) => s is >= IntroState.Preparing and <= IntroState.Handoff;

    internal static byte ComputeLocalReadinessFlags()
    {
        if (Screen.Selected is not GameScreen || GameMain.Instance.LoadingScreenOpen) return 0;
        byte flags = IntroWire.HelloFlagOnGameScreen;
        bool weatherReady = !Weather.WeatherService.Active || Weather.WeatherService.Synchronized;
        bool snowReady = !Weather.WeatherService.Active || Weather.SnowRuntime.Ready;
        bool vehiclesReady = !Vehicles.CinematicBridge.IsActive() || Vehicles.CinematicBridge.IsRoundReadyClient();
        if (weatherReady) flags |= IntroWire.HelloFlagWeatherReady;
        if (snowReady) flags |= IntroWire.HelloFlagSnowReady;
        if (vehiclesReady) flags |= IntroWire.HelloFlagVehiclesReady;
        if (weatherReady && snowReady && vehiclesReady) flags |= IntroWire.HelloFlagLocalReady;
        return flags;
    }

    internal static bool ComputeLocalReady() =>
        (ComputeLocalReadinessFlags() & IntroWire.HelloFlagLocalReady) != 0;

    private static void ReceiveSnapshot(ReadOnlySpan<byte> payload) =>
        ReceiveSnapshotInternal(payload, IntroDirectorServer.OnStation, ModuleHost.RoundGeneration);

    internal static void ReceiveSnapshotForTest(ReadOnlySpan<byte> payload, bool onStation, ulong roundGen) =>
        ReceiveSnapshotInternal(payload, onStation, roundGen);

    private static void ReceiveSnapshotInternal(ReadOnlySpan<byte> payload, bool onStation, ulong roundGen)
    {
        if (!IntroWire.ReadSnapshot(payload, out var s)) return;
        if (s.State == IntroState.Idle)
        {
            if (phase is > ClientPhase.Idle and < ClientPhase.Done) GracefulSkip("server idle");
            return;
        }
        // Reject regressive/out-of-order epochs within the same round so stale UDP packets can never resurrect a completed intro.
        if (roundGen == boundRoundGeneration && boundEpoch != 0 && s.Epoch != 0 && unchecked((int)(s.Epoch - boundEpoch)) < 0)
            return;
        // If this round timed out / gracefully skipped before receiving any snapshot, do not let a late mid-intro packet hijack the camera.
        if (phase == ClientPhase.Done && roundGen == boundRoundGeneration && boundEpoch == 0 && s.State > IntroState.Preparing)
            return;
        bool newRoundOrEpoch = (roundGen != boundRoundGeneration) ||
            (s.Epoch != 0 && (boundEpoch == 0 || unchecked((int)(s.Epoch - boundEpoch)) > 0));
        if (newRoundOrEpoch && onStation && s.State < IntroState.Completed)
        {
            // A strictly newer server Epoch or RoundGeneration atomically supersedes any previous Done/GracefulSkip state.
            boundRoundGeneration = roundGen;
            boundEpoch = s.Epoch;
            hasSnapshot = false;
            subjectSmoothReady = false;
            lastSentLocalReady = false;
            lastSentFlags = 0;
            waiting = 0;
            skipReason = "none";
            phase = s.State == IntroState.Preparing ? ClientPhase.Preparing : ClientPhase.Playing;
        }
        else if (phase == ClientPhase.Idle && onStation && s.State < IntroState.Completed)
        {
            boundRoundGeneration = roundGen;
            boundEpoch = s.Epoch;
            phase = s.State == IntroState.Preparing ? ClientPhase.Preparing : ClientPhase.Playing;
        }
        if (phase is ClientPhase.Idle or ClientPhase.Done) return;
        if (hasSnapshot && (unchecked((int)(s.Sequence - latest.Sequence)) <= 0 || s.State < latest.State)) return;
        double now = Now;
        if (s.ClientEchoTime > 0 && now >= s.ClientEchoTime)
        {
            float rtt = (float)Math.Min(.6, now - s.ClientEchoTime);
            smoothedRtt = smoothedRtt == 0 ? rtt : .8f * smoothedRtt + .2f * rtt;
        }
        bool phaseAdvanced = !hasSnapshot || s.State > latest.State || latest.State == IntroState.Preparing;
        float rttLead = s.State > IntroState.Preparing ? smoothedRtt * 0.5f : 0f;
        if (phaseAdvanced || MathF.Abs(s.ElapsedSec + rttLead - localElapsed) > 1.25f)
            localElapsed = s.ElapsedSec + rttLead;
        latest = s;
        boundEpoch = s.Epoch;
        lastSnapshotAt = now;
        hasSnapshot = true;
        if (s.State == IntroState.Preparing) phase = ClientPhase.Preparing;
        else if (IsCameraPhase(s.State) && !s.Skipped) phase = ClientPhase.Playing;
        else if (s.State >= IntroState.Takeoff && s.State < IntroState.Completed) phase = ClientPhase.Releasing;
        if (s.HeliItemId != 0 && Entity.FindEntityByID(s.HeliItemId) is Item heli && !heli.Removed)
            Vehicles.Physics.VehicleBoardingService.SetDoorHold(heli, s.DoorOpen);
        if (s.State == IntroState.Preparing && s.TotalCount > 0)
            CinematicOverlay.SetSyncProgress(s.ReadyCount, s.TotalCount, s.ReadyCount >= s.TotalCount, false);
        if (s.Skipped || s.State >= IntroState.Takeoff) ReleaseCamera();
        if (s.State == IntroState.Completed) CompleteIntro("server completed");
    }

    internal static void Update(double dt)
    {
        ulong roundGen = ModuleHost.RoundGeneration;
        if (phase == ClientPhase.Idle)
        {
            if (IntroDirectorServer.OnStation && Screen.Selected is GameScreen && GameMain.GameSession?.IsRunning == true)
            {
                boundRoundGeneration = roundGen;
                phase = ClientPhase.WaitingForServer;
            }
            else return;
        }
        if (phase == ClientPhase.Done) return;
        if (!IntroDirectorServer.OnStation) { GracefulSkip("left station"); return; }
        double now = Now;
        bool onGameScreen = Screen.Selected is GameScreen && !GameMain.Instance.LoadingScreenOpen;
        if (onGameScreen && gameScreenEnteredAt <= 0) gameScreenEnteredAt = now;

        if (IntroDirectorServer.Authority)
        {
            latest = IntroDirectorServer.BuildSnapshot();
            if (latest.State == IntroState.Idle)
            {
                if (phase is > ClientPhase.Idle and < ClientPhase.Done) GracefulSkip("server idle");
                return;
            }
            boundEpoch = latest.Epoch;
            hasSnapshot = true;
            lastSnapshotAt = now;
            localElapsed = latest.ElapsedSec;
            if (latest.State == IntroState.Preparing) phase = ClientPhase.Preparing;
            else if (IsCameraPhase(latest.State) && !latest.Skipped) phase = ClientPhase.Playing;
            else if (latest.State >= IntroState.Takeoff && latest.State < IntroState.Completed) phase = ClientPhase.Releasing;
        }
        else if (onGameScreen)
        {
            byte flags = ComputeLocalReadinessFlags();
            bool localReady = (flags & IntroWire.HelloFlagLocalReady) != 0;
            bool flagsChanged = flags != lastSentFlags;
            bool stale = hasSnapshot && (now - lastSnapshotAt > 3.0);
            if (flagsChanged || stale || now >= nextPingAt)
            {
                lastSentFlags = flags;
                lastSentLocalReady = localReady;
                nextPingAt = now + (!hasSnapshot ? .40 : activeState <= IntroState.Opening ? .80 : 1.5);
                if (!hasSnapshot || activeState == IntroState.Preparing || flagsChanged || stale)
                {
                    IntroWire.WriteClientHello(writer, latest.Epoch, now, flags);
                    VostokNet.SendBytes(IntroWire.Channel, writer.Span, DeliveryMethod.Reliable);
                }
                else
                {
                    IntroWire.WriteClientPing(writer, latest.Epoch, now);
                    VostokNet.SendBytes(IntroWire.Channel, writer.Span, DeliveryMethod.Unreliable);
                }
            }
        }
        bool clientLoading = GameMain.Instance.LoadingScreenOpen || GameMain.Client?.RoundStarting == true;
        if (!clientLoading && (!IntroDirectorServer.Authority || !GameMain.Instance.Paused)) waiting += dt;
        if (waiting > IntroTimeline.HardFailSafeDuration + 10) { GracefulSkip("hard failsafe duration exceeded"); return; }
        if (!hasSnapshot && waiting > IntroReadiness.FirstSnapshotSafetyTimeoutSec) { GracefulSkip($"no server snapshot after {waiting:F1}s"); return; }
        if (hasSnapshot && now - lastSnapshotAt > PacketTimeoutSec) { GracefulSkip($"server snapshot timeout after {now - lastSnapshotAt:F1}s"); return; }
        if (hasSnapshot && latest.State == IntroState.Completed) { CompleteIntro("server completed"); return; }

        bool shouldOwnCamera = phase == ClientPhase.WaitingForServer
            ? (onGameScreen && waiting < IntroReadiness.FirstSnapshotSafetyTimeoutSec)
            : (hasSnapshot && !latest.Skipped && IsCameraPhase(latest.State));
        if (!cameraOwned && shouldOwnCamera && onGameScreen && GameMain.GameScreen?.Cam is Camera cam)
        {
            CinematicOverlay.PrepareArrival();
            CinematicOverlay.ArrivalFrame(IntroState.Preparing, 0, 0, false);
            savedCamera = cam;
            savedZoom = Math.Clamp(cam.DefaultZoom * new Vector2(GUI.UIWidth, cam.Resolution.Y).Length() / GUI.ReferenceResolution.Length(), cam.MinZoom, cam.MaxZoom);
            savedRotation = cam.Rotation;
            cameraOwned = true;
            if (GameMain.LightManager is { } lights)
            {
                savedLos = lights.LosEnabled; savedMode = lights.LosMode;
                savedObstruction = lights.ObstructVisionAmount;
            }
            CharacterControlKernel.ResetInput(Character.Controlled);
            if (!GUI.DisableHUD) { GUI.DisableHUD = true; hudHidden = true; }
            previousFrameTime = now;
        }
        if (!hasSnapshot || latest.State == IntroState.Idle) return;
        activeState = latest.State;
        if (latest.HeliItemId != 0 && Entity.FindEntityByID(latest.HeliItemId) is Item heli && !heli.Removed)
            Vehicles.Physics.VehicleBoardingService.SetDoorHold(heli, latest.DoorOpen);
        if (latest.Skipped || !IsCameraPhase(activeState))
        {
            phase = ClientPhase.Releasing;
            ReleaseCamera();
            return;
        }
    }

    internal static void PrepareFrame(GameScreen screen)
    {
        if (!cameraOwned || !ReferenceEquals(Screen.Selected, screen) || screen.Cam is not Camera cam) return;
        if (!hasSnapshot)
        {
            CinematicOverlay.ArrivalFrame(IntroState.Preparing, 0, 0, false);
            return;
        }
        if (!IsCameraPhase(activeState)) { ReleaseCamera(); return; }
        double now = Now;
        float dt = (float)Math.Clamp(now-previousFrameTime,0,.25);
        previousFrameTime = now;
        if (GameMain.Instance.Paused || GameMain.GameSession?.GameMode?.Paused == true) dt = 0;
        if (!IntroDirectorServer.Authority && dt > 0 && activeState > IntroState.Preparing)
        {
            float target = latest.ElapsedSec + (float)Math.Clamp(now-lastSnapshotAt,0,.5) + smoothedRtt*.5f;
            float error = target - (localElapsed+dt);
            lastTimeScale = Math.Clamp(1+error*.8f,1-MaxTimeDilation,1+MaxTimeDilation);
            // Do not run ahead on stale data, or replay a backlog after a frame stall.
            float advance = localElapsed + dt*lastTimeScale;
            localElapsed = MathF.Max(localElapsed, Math.Clamp(advance,target-.12f,target+.04f));
            if (localElapsed < latest.PhaseStart) localElapsed = latest.PhaseStart;
        }
        float age = MathF.Max(0,localElapsed-latest.PhaseStart);
        float flight = localElapsed-latest.FlightStart;
        bool distant = activeState == IntroState.Handoff && Character.Controlled is { Removed:false } actor &&
            Vector2.DistanceSquared(actor.WorldPosition / UnitsPerMetre,new Vector2(latest.PadX,latest.PadY)) > 40*40;
        CinematicOverlay.ArrivalFrame(activeState,age,flight,distant);
        if (activeState < IntroState.SlowDrift) return;

        float snapAge = IntroDirectorServer.Authority ? 0f : (float)Math.Clamp(now - lastSnapshotAt + smoothedRtt * 0.5, 0.0, 0.35);
        Vector2 predictedPos = new(latest.X + latest.Vx * snapAge, latest.Y + latest.Vy * snapAge);
        Vector2 predictedVel = new(latest.Vx, latest.Vy);
        Vector2 rawSubject = predictedPos;
        Vector2 rawVel = predictedVel;
        if (bov == null) BovCinematicAdapter.TryCreate(out bov,out _);
        if (Entity.FindEntityByID(latest.HeliItemId) is Item item && bov != null && bov.Read(item,out var obs))
        {
            Vector2 livePos = new Vector2(obs.Position.X, obs.Position.Y) * obs.Scale;
            Vector2 liveVel = new Vector2(obs.Velocity.X, obs.Velocity.Y) * obs.Scale;
            // On MP clients blend smoothly with RTT-extrapolated server snapshot when far or during network hiccups
            float liveTrust = IntroDirectorServer.Authority ? 1f : (Vector2.DistanceSquared(livePos, predictedPos) < 12f * 12f ? 0.72f : 0.25f);
            rawSubject = Vector2.Lerp(predictedPos, livePos, liveTrust);
            rawVel = Vector2.Lerp(predictedVel, liveVel, liveTrust);
        }
        if (!subjectSmoothReady)
        {
            subjectSmoothReady = true;
            smoothedSubject = rawSubject;
            smoothedSubjectVel = rawVel;
        }
        else if (dt > 0f)
        {
            float blend = IntroDirectorServer.Authority ? 1f : (1f - MathF.Exp(-dt * 18f));
            smoothedSubject = Vector2.Lerp(smoothedSubject, rawSubject, blend);
            smoothedSubjectVel = Vector2.Lerp(smoothedSubjectVel, rawVel, blend);
        }

        Vector2 player = Character.Controlled is { Removed:false } ch ? ch.WorldPosition/UnitsPerMetre : new Vector2(latest.PadX,latest.PadY+1);
        // A late join can spawn on a different submarine. Cross the distance
        // only at full black rather than panning through the entire level.
        float cameraAge = distant ? (age < IntroTimeline.HandoffDuration*.5f ? 0 : IntroTimeline.HandoffDuration) : age;
        cameraRig.Step(dt,cameraAge,flight,activeState,new Vector2(latest.PadX,latest.PadY),smoothedSubject,smoothedSubjectVel,player,savedZoom,MathF.Min(cam.Resolution.X/1280f,cam.Resolution.Y/720f),
            latest.Seed, Motion.MotionClient.Runtime.ReducedMotion,out Vector2 frame,out float zoom,out float roll);
#if VOSTOK_DIAG
        if (Diagnostics.InEngineDiagHost.HasCameraOverride) return;
#endif
        drawingIntroCamera = true;
        try
        {
            cam.Position = cam.TargetPos = frame*UnitsPerMetre;
            cam.Zoom = zoom;
            cam.Rotation = roll;
            cam.UpdateTransform(false,false);
            if (GameMain.SoundManager is { } sound)
                sound.ListenerPosition = new Vector3(cam.Position, -100f / MathF.Max(.01f, zoom));
            bov?.Listener?.Invoke(AudioListenerOwner,cameraRig.Velocity,true);
        }
        finally { drawingIntroCamera = false; }
    }

    internal static bool AllowMoveCamera(Camera cam) => !cameraOwned || !ReferenceEquals(GameMain.GameScreen?.Cam, cam);

    internal static void PatchCameraTransform(Camera cam, ref bool interpolate, ref bool updateListener)
    {
        if (cameraOwned && ReferenceEquals(GameMain.GameScreen?.Cam, cam))
        {
            if (drawingIntroCamera) interpolate = false;
            updateListener = false;
        }
    }

    internal static bool AllowObstructVision(Barotrauma.Lights.LightManager lm, GraphicsDevice graphics)
    {
        if (!cameraOwned) return true;
        if (lm != null)
        {
            lm.LosEnabled = false;
            lm.LosMode = LosMode.None;
            lm.ObstructVisionAmount = 0f;
            RenderTarget2D los = lm.LosTexture;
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


    private static void ReleaseCamera()
    {
        if (!cameraOwned) return;
        cameraOwned = false;
        if (hudHidden) { GUI.DisableHUD = false; hudHidden = false; }
        if (savedCamera != null)
        {
            savedCamera.Rotation = savedRotation;
            savedCamera.Zoom = savedZoom;
            if (Character.Controlled is { Removed:false } ch) savedCamera.TargetPos = ch.WorldPosition;
        }
        if (GameMain.LightManager is { } lights)
        {
            lights.LosEnabled = savedLos; lights.LosMode = savedMode;
            lights.ObstructVisionAmount = savedObstruction;
        }
        CinematicOverlay.EndArrival();
        bov?.Listener?.Invoke(AudioListenerOwner,Vector2.Zero,false);
        CharacterControlKernel.ResumeMovement(Character.Controlled,true);
    }

    private static void GracefulSkip(string reason)
    {
        skipReason = reason;
        GracefulSkipCount++;
        ModLog.RateLimited("intro.graceful_skip", $"[VostokIntro] GracefulSkip: {reason} (round={boundRoundGeneration}, epoch={boundEpoch}, total={GracefulSkipCount})");
        CompleteIntro(reason);
    }

    private static void CompleteIntro(string reason)
    {
        skipReason = reason;
        phase = ClientPhase.Done;
        activeState = IntroState.Completed;
        ReleaseCamera();
    }

    internal static void Reset()
    {
        ReleaseCamera();
        phase = ClientPhase.Idle;
        hasSnapshot = subjectSmoothReady = lastSentLocalReady = false;
        lastSentFlags = 0;
        boundEpoch = 0;
        boundRoundGeneration = 0;
        skipReason = "none";
        smoothedSubject = smoothedSubjectVel = default;
        cameraRig.Reset();
        latest = default;
        activeState = IntroState.Idle;
        lastTimeScale = 1;
        localElapsed = smoothedRtt = 0;
        waiting = lastSnapshotAt = nextPingAt = previousFrameTime = gameScreenEnteredAt = 0;
        savedCamera = null;
        bov = null;
    }
}
