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
    private const float UnitsPerMetre = 100f;
    private const ulong AudioListenerOwner = 0x564F53544F4B494EuL;
    private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
    private const double PacketTimeoutSec = 5.5;
    private const float MaxTimeDilation = 0.05f; // +-5% smooth clock rate adjustment

    private static readonly IntroCameraRig cameraRig = new();
    private static readonly WireWriter writer = new(IntroWire.MaximumPacket);

    private static IntroSnapshot latest;
    private static bool hasSnapshot;
    private static IntroState activeState = IntroState.Idle;
    private static float localElapsed;
    private static float smoothedRtt;
    private static float lastTimeScale = 1f;
    private static double lastSnapshotAt, nextPingAt, previousFrameTime, waiting;
    private static bool cameraOwned, hudHidden, drawingIntroCamera, abandoned, running, subjectSmoothReady;
    private static Vector2 smoothedSubject, smoothedSubjectVel;
    private static float savedZoom, savedRotation;
    private static BovCinematicAdapter bov;
    private static Camera savedCamera;
    private static bool savedLos;
    private static LosMode savedMode;
    private static float savedObstruction;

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
        running = IntroDirectorServer.OnStation;
    }

    internal static void RequestSkip()
    {
        if (!running) return;
        if (IntroDirectorServer.Authority) IntroDirectorServer.SkipToComplete("local");
        else
        {
            IntroWire.WriteSkipRequest(writer, latest.Epoch);
            VostokNet.SendBytes(IntroWire.Channel, writer.Span, DeliveryMethod.Reliable);
        }
        Abandon();
    }

    private static bool IsCameraPhase(IntroState s) => s is >= IntroState.Preparing and <= IntroState.Handoff;

    private static void ReceiveSnapshot(ReadOnlySpan<byte> payload)
    {
        if (!running || abandoned || !IntroWire.ReadSnapshot(payload,out var s) || s.State == IntroState.Idle) return;
        if (hasSnapshot && (s.Epoch != latest.Epoch || unchecked((int)(s.Sequence-latest.Sequence)) <= 0 ||
            s.State < latest.State)) return;
        double now = Now;
        if (s.ClientEchoTime > 0 && now >= s.ClientEchoTime)
        {
            float rtt = (float)Math.Min(.6,now-s.ClientEchoTime);
            smoothedRtt = smoothedRtt == 0 ? rtt : .8f*smoothedRtt + .2f*rtt;
        }
        if (!hasSnapshot || latest.State == IntroState.Preparing) localElapsed = s.ElapsedSec;
        latest = s;
        lastSnapshotAt = now;
        hasSnapshot = true;
        if (s.HeliItemId != 0 && Entity.FindEntityByID(s.HeliItemId) is Item heli && !heli.Removed)
            Vehicles.Physics.VehicleBoardingService.SetDoorHold(heli, s.DoorOpen);
        if (s.Skipped || s.State >= IntroState.Takeoff) ReleaseCamera();
        if (s.State == IntroState.Completed) Abandon();
    }

    internal static void Update(double dt)
    {
        if (!running || abandoned) return;
        double now = Now;
        if (IntroDirectorServer.Authority)
        {
            latest = IntroDirectorServer.BuildSnapshot();
            hasSnapshot = true;
            lastSnapshotAt = now;
            localElapsed = latest.ElapsedSec;
        }
        else if (now >= nextPingAt)
        {
            nextPingAt = now + (hasSnapshot ? 1.5 : .4);
            IntroWire.WriteClientPing(writer,latest.Epoch,now);
            VostokNet.SendBytes(IntroWire.Channel,writer.Span,hasSnapshot ? DeliveryMethod.Unreliable : DeliveryMethod.Reliable);
        }
        if (!IntroDirectorServer.Authority || !GameMain.Instance.Paused) waiting += dt;
        if (waiting > IntroTimeline.HardFailSafeDuration+5 || (!hasSnapshot ? waiting>20 :
            now-lastSnapshotAt > PacketTimeoutSec || latest.State == IntroState.Completed))
        { Abandon(); return; }
        if (!hasSnapshot || latest.State == IntroState.Idle) return;
        activeState = latest.State;
        if (latest.HeliItemId != 0 && Entity.FindEntityByID(latest.HeliItemId) is Item heli && !heli.Removed)
            Vehicles.Physics.VehicleBoardingService.SetDoorHold(heli, latest.DoorOpen);
        if (latest.Skipped || !IsCameraPhase(activeState))
        {
            ReleaseCamera();
            return;
        }
        if (!cameraOwned && latest.HeliItemId != 0 && Screen.Selected is GameScreen && GameMain.GameScreen?.Cam is Camera cam)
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
    }

    internal static void PrepareFrame(GameScreen screen)
    {
        if (!cameraOwned || !ReferenceEquals(Screen.Selected,screen) || screen.Cam is not Camera cam) return;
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
        if (Diagnostics.InEngineDiagHost.HasCameraOverride) return;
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

    private static void Abandon()
    {
        abandoned = true;
        activeState = IntroState.Completed;
        ReleaseCamera();
    }

    internal static void Reset()
    {
        Abandon();
        running = abandoned = hasSnapshot = subjectSmoothReady = false;
        smoothedSubject = smoothedSubjectVel = default;
        cameraRig.Reset();
        latest = default;
        activeState = IntroState.Idle;
        lastTimeScale = 1;
        localElapsed = smoothedRtt = 0;
        waiting = lastSnapshotAt = nextPingAt = previousFrameTime = 0;
        savedCamera = null;
        bov = null;
    }
}
