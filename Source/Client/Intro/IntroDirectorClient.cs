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
    private static double lastSnapshotAt, nextPingAt, previousFrameTime, waiting;
    private static bool cameraOwned, hudHidden, drawingIntroCamera;
    private static byte lastSentFlags;
    private static Item previousSubject;
    private static Submarine previousSubjectFrame;
    private static Vec2 previousDrawPosition;
    private static float savedZoom, savedRotation;
    private static Camera savedCamera;
    private static bool savedLos;
    private static LosMode savedMode;
    private static float savedObstruction;

    internal static int GracefulSkipCount { get; private set; }
    internal static string SkipReason => skipReason;
    internal static ClientPhase Phase => phase;
    internal static IntroStride[] Strides => latest.Actors;
    internal static bool IsCameraActive => cameraOwned;
    internal static bool BlocksInput => cameraOwned;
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
        // A delayed terminal/Idle packet must not release a newer presentation.
        bool sameRound = roundGen == boundRoundGeneration;
        if (sameRound && boundEpoch != 0 && s.Epoch != 0 && unchecked((int)(s.Epoch - boundEpoch)) < 0)
            return;
        if (s.State == IntroState.Idle)
        {
            if (sameRound && hasSnapshot && (s.Epoch == 0 || s.Epoch == boundEpoch &&
                unchecked((int)(s.Sequence - latest.Sequence)) <= 0)) return;
            if (phase is > ClientPhase.Idle and < ClientPhase.Done) GracefulSkip("server idle");
            return;
        }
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
            ResetDrawHistory();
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

        if (IntroDirectorServer.Authority)
        {
            latest = IntroDirectorServer.BuildSnapshot();
            if (latest.State == IntroState.Idle)
            {
                if (phase is > ClientPhase.Idle and < ClientPhase.Done) GracefulSkip("server idle");
                return;
            }
            boundEpoch = latest.Epoch;
            hasSnapshot = IntroPoseGate.HasBaseline(in latest) || !IsCameraPhase(latest.State);
            if (hasSnapshot) lastSnapshotAt = now;
            localElapsed = latest.ElapsedSec;
            if (latest.State == IntroState.Preparing) phase = ClientPhase.Preparing;
            else if (IsCameraPhase(latest.State) && !latest.Skipped) phase = ClientPhase.Playing;
            else if (latest.State >= IntroState.Takeoff && latest.State < IntroState.Completed) phase = ClientPhase.Releasing;
        }
        else if (onGameScreen)
        {
            byte flags = ComputeLocalReadinessFlags();
            bool flagsChanged = flags != lastSentFlags;
            bool stale = hasSnapshot && (now - lastSnapshotAt > 3.0);
            if (flagsChanged || stale || now >= nextPingAt)
            {
                lastSentFlags = flags;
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

        // A station name / hello is not a renderable scene. Leave ordinary input
        // live until a measured server baseline and the local body both exist.
        if (!cameraOwned && hasSnapshot && onGameScreen && TryResolveSubject(out _, requireFirstPose: true) &&
            GameMain.GameScreen?.Cam is Camera cam)
        {
            CinematicOverlay.PrepareArrival();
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
        if (!hasSnapshot || !TryResolveSubject(out Item subject))
        {
            GracefulSkip("airframe pose unavailable");
            return;
        }

        // Re-evaluate the exact native draw transform at the same interpolation
        // alpha as VehicleMeshRenderer. No extrapolation or alternate pose.
        Submarine subjectFrame = subject.body.Submarine;
        // DrawMap refreshes this cached offset after the camera prefix. Refresh
        // this one frame now with the same native interpolation and no physics write.
        subjectFrame?.UpdateTransform();
        subject.body.UpdateDrawPosition();
        Vector2 draw = subject.body.DrawPosition;
        Vec2 drawPosition = new Vec2(draw.X / UnitsPerMetre, draw.Y / UnitsPerMetre);
        if (!IntroPoseGate.IsPosition(drawPosition))
        {
            GracefulSkip("airframe draw pose unavailable");
            return;
        }
        double now = Now;
        float span = (float)(now - previousFrameTime);
        previousFrameTime = now;
        if (GameMain.Instance.Paused || GameMain.GameSession?.GameMode?.Paused == true) span = 0;
        float dt = Math.Clamp(span, 0f, .25f);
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
        Vec2 drawVelocity = IntroPoseGate.DrawVelocity(previousDrawPosition, drawPosition, span,
            ReferenceEquals(previousSubject, subject) && ReferenceEquals(previousSubjectFrame, subjectFrame));
        previousSubject = subject;
        previousSubjectFrame = subjectFrame;
        previousDrawPosition = drawPosition;
        if (activeState < IntroState.SlowDrift) return;

        Vector2 player = Character.Controlled is { Removed:false } ch ? ch.WorldPosition/UnitsPerMetre : new Vector2(latest.PadX,latest.PadY+1);
        // A late join can spawn on a different submarine. Cross the distance
        // only at full black rather than panning through the entire level.
        float cameraAge = distant ? (age < IntroTimeline.HandoffDuration*.5f ? 0 : IntroTimeline.HandoffDuration) : age;
        cameraRig.Step(dt,cameraAge,flight,activeState,new Vector2(latest.PadX,latest.PadY),
            new Vector2(drawPosition.X, drawPosition.Y), new Vector2(drawVelocity.X, drawVelocity.Y), player,
            savedZoom,MathF.Min(cam.Resolution.X/1280f,cam.Resolution.Y/720f),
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
            Vehicles.CinematicBridge.CameraListener(AudioListenerOwner, cameraRig.Velocity, true);
        }
        finally { drawingIntroCamera = false; }
    }

    internal static void TraceFrame(GameScreen __instance)
    {
        if (!IntroPoseTrace.Enabled || !ReferenceEquals(Screen.Selected, __instance) || !hasSnapshot ||
            !IntroPoseGate.HasBaseline(in latest) || phase is ClientPhase.Idle or ClientPhase.Done ||
            __instance.Cam is not Camera cam ||
            Entity.FindEntityByID(latest.HeliItemId) is not Item { Removed: false, body.Enabled: true } item) return;
        item.body.UpdateDrawPosition();
        IntroPoseTrace.RenderSample(item, in latest, cam, item.body.DrawPosition, Now - lastSnapshotAt, cameraOwned);
    }

    private static bool TryResolveSubject(out Item subject, bool requireFirstPose = false)
    {
        subject = null;
        if (!IntroPoseGate.HasBaseline(in latest) ||
            Entity.FindEntityByID(latest.HeliItemId) is not Item { Removed: false, body.Enabled: true } item) return false;
        Vector2 p = item.WorldPosition;
        // The entity's initial XML pose is not the first live MP pose. After
        // acquisition this condition is no longer a latch on transport authority:
        // the one draw transform follows whichever source owns the native body.
        bool poseApplied = !requireFirstPose || IntroDirectorServer.Authority ||
            Vehicles.VehicleMotionChannel.HasAppliedPose(item);
        if (!IntroPoseGate.CanPresent(in latest, new Vec2(p.X / UnitsPerMetre, p.Y / UnitsPerMetre), poseApplied)) return false;
        subject = item;
        return true;
    }

    private static void ResetDrawHistory()
    {
        previousSubject = null;
        previousSubjectFrame = null;
        previousDrawPosition = default;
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
        ResetDrawHistory();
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
        Vehicles.CinematicBridge.CameraListener(AudioListenerOwner, Vector2.Zero, false);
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
        hasSnapshot = false;
        lastSentFlags = 0;
        boundEpoch = 0;
        boundRoundGeneration = 0;
        skipReason = "none";
        ResetDrawHistory();
        cameraRig.Reset();
        latest = default;
        activeState = IntroState.Idle;
        lastTimeScale = 1;
        localElapsed = smoothedRtt = 0;
        waiting = lastSnapshotAt = nextPingAt = previousFrameTime = 0;
        savedCamera = null;
    }
}
