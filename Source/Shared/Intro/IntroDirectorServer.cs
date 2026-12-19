using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Networking;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Vostok.Cinematics;
using Vostok.Core;
using Vostok.Net;

namespace Vostok.Intro;

internal static class IntroDirectorServer
{
    private const ulong OwnerId = 0x564F53544F4B494EuL; // "VOSTOKIN"
    private const float UnitsPerMetre = 100f;
    private sealed class CrewMember
    {
        internal Character Character;
        internal int SeatIndex;
        internal IntroDisembarkSlot Plan;
        internal CinematicActorLease Lease;
        internal bool DisembarkRequested;
        internal bool TraversalActive;
        internal bool MoveStarted;
        internal bool Arrived;
        internal bool SecondaryLookDone;
        internal float ArrivalElapsed;
        internal float Health, MaxDrop, TurnStart, StartWalking, DuckUntil;
        internal int Facing;
        internal bool Turning, Walking;

    }

    private static readonly List<CrewMember> crew = new(16);
    private static readonly List<Character> passengers = new(32), standby = new(32);
    private static readonly List<(Character Ch, int Seat)> boardedChars = new(16);
    private static readonly WireWriter writer = new(IntroWire.MaximumPacket);

    private static BovCinematicAdapter bov;
    private static Item heliItem;
    private static IntroAnchor anchor;
    private static IntroState state = IntroState.Idle;
    private static uint epoch = unchecked((uint)Environment.TickCount);
    private static uint sequence;
    private static uint seed;
    private static uint disembarkedMask;
    private static float elapsedSec;
#if SERVER
    private sealed class PeerState
    {
        internal bool HelloSeen;
        internal bool OnGameScreen;
        internal bool LocalReady;
        internal byte ReadyFlags;
        internal uint LastSentEpoch;
        internal IntroState LastSentState;
        internal double LastSeenClock;
    }

    private static double nextHeartbeatAt;
    private static readonly Dictionary<Client, double> observers = new();
    private static readonly Dictionary<Client, PeerState> peers = new();
    private static PluginClientDisconnectedDelegate disconnectHook;
    private static int lastReadyCount, lastTotalCount;

    private static void OnClientDisconnected(Client client)
    {
        if (client == null) return;
        peers.Remove(client);
        observers.Remove(client);
    }

    // Vanilla filters remote character updates by distance to the client's
    // character or its ViewTarget. The server chooses the subject, never a
    // coordinate supplied by a client. Expire the view if pings stop.
    private static void UpdateInterest()
    {
        if (GameMain.Server == null || heliItem == null) return;
        foreach (Client client in GameMain.Server.ConnectedClients)
        {
            if (client.Character is not { Removed:false } ch) continue;
            bool watching = state is > IntroState.Idle and < IntroState.Handoff && !skipped && observers.TryGetValue(client,out double until) && clock < until;
            if (watching && ch.ViewTarget == null && Vector2.DistanceSquared(ch.WorldPosition,heliItem.WorldPosition) > 4000f*4000f)
                ch.ViewTarget = heliItem;
            else if (!watching && ch.ViewTarget == heliItem) ch.ViewTarget = null;
        }
    }

    private static void ClearInterest()
    {
        observers.Clear();
        UpdateInterest();
    }
#endif
    private static bool heliAcquired, hasPublishedPose;
    private static bool peopleReleased;

    internal static bool Authority
    {
        get
        {
#if SERVER
            return true;
#else
            return GameMain.NetworkMember == null;
#endif
        }
    }

    internal static IntroState State => state;
    internal static int StepCount { get; private set; }
    internal static string DiagReason { get; private set; } = "init";
    internal static uint Epoch => epoch;
    internal static uint Seed => seed;
    internal static float ElapsedSec => elapsedSec;
    internal static uint DisembarkedMask => disembarkedMask;
    internal static bool IsActive => state is > IntroState.Idle and < IntroState.Completed;
    internal static bool IsPreparing => state == IntroState.Preparing;
    internal static bool IsCameraActive => state is > IntroState.Idle and <= IntroState.Handoff;
    internal static bool DoorHeldOpen => doorHeldOpen;
    internal static IntroAnchor Anchor => anchor;
    internal static ushort HeliItemId => hasPublishedPose && heliItem is { Removed: false } ? heliItem.ID : (ushort)0;
    internal static float LastHeliCond { get; private set; }
    internal static bool LastHeliGrounded { get; private set; }
    internal static bool LastHeliCritical { get; private set; }
    internal static Vec2 LastHeliPos { get; private set; }

    internal static IntroSnapshot BuildSnapshot(double clientEchoTime = 0.0) => new()
    {
        Epoch = epoch,
        Sequence = sequence,
        State = state,
        Seed = seed,
        HeliItemId = HeliItemId,
        PadX = anchor.PadCenterMetres.X,
        PadY = anchor.PadGroundYMetres,
        PhaseStart = phaseStart, FlightStart = flightStart, Skipped = skipped, DoorOpen = doorHeldOpen,
        X = position.X, Y = position.Y, Vx = velocity.X, Vy = velocity.Y,
        ElapsedSec = elapsedSec,
        ServerTime = Timing.TotalTime,
        ClientEchoTime = clientEchoTime,
        Actors = state is IntroState.Disembark or IntroState.Handoff ? strides : null,
        DisembarkedMask = disembarkedMask,
#if SERVER
        ReadyCount = (byte)Math.Clamp(lastReadyCount, 0, 255),
        TotalCount = (byte)Math.Clamp(lastTotalCount, 0, 255)
#else
        ReadyCount = 1,
        TotalCount = 1
#endif
    };

    internal static void Attach()
    {
#if SERVER
        VostokNet.ReceiveSpan(IntroWire.Channel, IntroWire.MaximumPacket, ReceiveFromClient);
        disconnectHook = OnClientDisconnected;
        VostokServices.Hooks?.RegisterHook(disconnectHook);
#endif
    }

    internal static void Release()
    {
#if SERVER
        if (disconnectHook != null) { VostokServices.Hooks?.DeregisterHook(disconnectHook); disconnectHook = null; }
#endif
        Reset("module unloaded");
    }

    private static IntroStride[] strides = Array.Empty<IntroStride>();
    internal static IntroStride[] Strides => strides;
    private static Vec2 start, position, velocity, departStart;
    private static float phaseStart, flightStart, stable, duration, retryAt, post, sampleAt, clock, lastDisembarkedAt = -1f;
    private static CinematicFlightEnvelope limits;
    private static VostokCineWaypoint landing;
    private static bool skipped, doorHeldOpen;
    private static float Age => elapsedSec - phaseStart;
    internal static bool OnStation => string.Equals(Submarine.MainSub?.Info?.Name, "ВОСТОК-10", StringComparison.OrdinalIgnoreCase);

    internal static void OnRoundStart()
    {
        Reset("round start");
        if (!Authority || !OnStation) return;
#if SERVER
        // A deck test needs a player on foot, before any cinematic claims the passenger seat.
        if (Environment.GetEnvironmentVariable("VOSTOK_DIAG_READONLY_PREFS") == "1" &&
            Environment.GetEnvironmentVariable("VOSTOK_DIAG_START_ON_DECK") == "1") return;
#endif
        if (++epoch == 0) epoch++;
        seed = (uint)Environment.TickCount | 1;
        state = IntroState.Preparing;
        DiagReason = "binding";
    }

    internal static void RestartNow()
    {
        if (!IsActive && OnStation && Authority) ModLog.Message("[VostokIntro] Start a new round to replay the physical arrival.");
    }

    internal static void SkipToComplete(string reason = "skip")
    {
        if (!Authority || !IsActive) return;
        Log($"skip presentation at={elapsedSec:F2} ({reason})");
        skipped = true;
        SetDoorHold(false);
        ReleaseAllPeople();
#if SERVER
        ClearInterest();
#endif
        if (state < IntroState.Cleanup)
        {
            if (state < IntroState.Takeoff && heliAcquired && heliItem is { Removed: false } && LastHeliGrounded)
                TransitionTo(IntroState.Takeoff);
            else
                TransitionTo(IntroState.Cleanup);
        }
        else
        {
            BroadcastSnapshot(DeliveryMethod.Reliable);
        }
    }

    private static void SetDoorHold(bool open)
    {
        if (doorHeldOpen == open) return;
        doorHeldOpen = open;
        if (heliItem is { Removed: false })
            Vehicles.Physics.VehicleBoardingService.SetDoorHold(heliItem, open);
        BroadcastSnapshot(DeliveryMethod.Reliable);
    }

    internal static void Step(float dt)
    {
        if (!(dt > 0) || !float.IsFinite(dt)) return;
        if (IntroPoseTrace.Enabled) IntroPoseTrace.Tick();
        if (!Authority || state == IntroState.Idle) return;
        StepCount++;
        clock += dt;
        try
        {
            if (state == IntroState.Completed)
            {
                if (post > 0 && (post -= dt) <= 0 && heliItem is { Removed:false } && bov.Read(heliItem,out var end))
                    Log($"post +8s condition={heliItem.Condition} grounded={end.Grounded} critical={end.Critical} velocity={end.Velocity.X:F2},{end.Velocity.Y:F2}");
                return;
            }
            if (state == IntroState.Cleanup) { PerformCleanup(); return; }
            if (clock > IntroTimeline.HardFailSafeDuration) { PerformCleanup("timeout"); return; }
            if (state == IntroState.Preparing && !heliAcquired && !Bind())
            {
                if (state == IntroState.Preparing && clock > IntroReadiness.BindTimeoutSec)
                    Finish($"GracefulSkip: missing airframe or landing site after {clock:F1}s");
                return;
            }
            if (heliItem == null || heliItem.Removed || !bov.Read(heliItem, out var obs))
            {
                if (state >= IntroState.Takeoff) { Finish("airframe removed"); return; }
                Finish("airframe unavailable");
                return;
            }
            Vec2 observedPosition = obs.Position * obs.Scale;
            Vec2 observedVelocity = obs.Velocity * obs.Scale;
            if (!IntroPoseGate.IsPosition(observedPosition) ||
                !float.IsFinite(observedVelocity.X) || !float.IsFinite(observedVelocity.Y))
            {
                if (!hasPublishedPose && state == IntroState.Preparing && clock <= IntroReadiness.BindTimeoutSec)
                    return;
                hasPublishedPose = false;
                Finish("invalid airframe pose");
                return;
            }
            LastHeliPos = position = observedPosition;
            velocity = observedVelocity;
            LastHeliCond = heliItem.Condition;
            LastHeliGrounded = obs.Grounded;
            LastHeliCritical = obs.Critical;
            if (clock >= sampleAt)
            {
                sampleAt = clock + 1;
                Log($"{state} t={elapsedSec:F2} x={position.X-anchor.PadCenterMetres.X:F2} h={position.Y-anchor.PadCenterMetres.Y:F2} v={velocity.X:F2},{velocity.Y:F2} rpm={obs.RotorShare:F2} gear={obs.GearReady} ground={obs.Grounded} door={doorHeldOpen} critical={obs.Critical} hp={LastHeliCond:F1}");
            }
            if (obs.Critical || heliItem.Condition < heliItem.MaxCondition)
            {
                if (state >= IntroState.Takeoff) { PerformCleanup("airframe damage during departure"); return; }
                Finish("airframe damage");
                return;
            }
            if (!hasPublishedPose)
            {
                // WarmStart was accepted, but only the live observation can admit
                // the first frame. Do not send an entity before this point.
                if (!obs.Ready)
                {
                    if (clock > IntroReadiness.BindTimeoutSec) Finish("airframe pose not ready");
                    return;
                }
                // The first flight reference and packet use the same live pose.
                start = position;
                hasPublishedPose = true;
                BroadcastSnapshot(DeliveryMethod.Reliable);
            }
            if (IntroPoseTrace.Enabled)
                IntroPoseTrace.AuthoritySample(heliItem, state, epoch, elapsedSec, position, velocity);

            if (state == IntroState.Preparing)
            {
                if (clock >= retryAt)
                {
                    retryAt = clock + .25f;
                    // Deterministically seat EVERY live player character immediately (even before client.InGame flips true)
                    // so no player can ever remain stranded on the base while others are on the Mi-8.
                    BoardMissingCrew();
#if SERVER
                    GetIntroReadiness(out int ready, out int total);
                    bool countsChanged = ready != lastReadyCount || total != lastTotalCount;
                    lastReadyCount = ready;
                    lastTotalCount = total;
                    if (countsChanged) BroadcastSnapshot(DeliveryMethod.Reliable);
                    var request = IntroReadiness.ReadyToStart(clock, ready, total, crew.Count > 0 && obs.Ready);
#else
                    bool localLoaded = Character.Controlled != null && !GameMain.Instance.LoadingScreenOpen && IntroDirectorClient.ComputeLocalReady();
                    var request = IntroReadiness.ReadyToStart(clock, localLoaded ? 1 : 0, 1, crew.Count > 0 && obs.Ready);
#endif
                    if (request == BoardingStep.Expired) { Finish("no ready crew or free seats"); return; }
                    if (request == BoardingStep.Try && crew.Count > 0)
                    {
                        Log($"barrier release clock={clock:F2} crew={crew.Count}");
                        TransitionTo(IntroState.Opening);
                    }
                }
            }
            else
            {
                elapsedSec += dt;
                // Catch any late-spawning player during the Opening title sequence before the Mi-8 begins its approach.
                if (state == IntroState.Opening && clock >= retryAt)
                {
                    retryAt = clock + .25f;
                    BoardMissingCrew();
                }
            }
            if (state == IntroState.Opening && (skipped || Age >= IntroTimeline.OpeningDuration))
            {
                flightStart = elapsedSec;
                TransitionTo(IntroState.SlowDrift);
            }
            if (state <= IntroState.Touchdown) Guide(dt, in obs);
            else if (state == IntroState.Disembark || state == IntroState.Handoff)
            {
                // Keep Mi-8 engines at idle & wheels planted during disembark and handoff so Takeoff is immediate and seamless.
                if (heliAcquired)
                    bov.Command(heliItem, OwnerId, Vector2.Zero, Vector2.Zero, MathF.PI, 8u | 2u | 1u);
            }
            if (state == IntroState.Disembark)
            {
                if (!obs.Grounded) { Finish("support lost"); return; }
                StepDisembark(dt);
                if (doorHeldOpen && AllCrewDisembarked())
                {
                    if (lastDisembarkedAt < 0f) lastDisembarkedAt = elapsedSec;
                    else if (elapsedSec - lastDisembarkedAt >= IntroTimeline.DoorCloseBufferSec)
                        SetDoorHold(false);
                }
                else if (doorHeldOpen) lastDisembarkedAt = -1;
                if (AllCrewSettled() && !doorHeldOpen) TransitionTo(IntroState.Handoff);
                else if (!doorHeldOpen && Age > MathF.Max(55, crew.Count*6+22))
                {
                    TransitionTo(IntroState.Handoff);
                }
            }
            if (state == IntroState.Handoff && Age >= IntroTimeline.HandoffDuration)
            {
                TransitionTo(IntroState.Takeoff);
            }
            if (state == IntroState.Takeoff) GuideTakeoff(dt, in obs);
            if (state == IntroState.Departure) GuideDeparture(dt, in obs);
#if SERVER
            UpdateInterest();
            if (clock >= nextHeartbeatAt)
            {
                nextHeartbeatAt = clock + (state <= IntroState.Opening ? .5 : .10);
                BroadcastSnapshot(DeliveryMethod.Unreliable);
            }
#endif
        }
        catch (Exception e) { ModLog.Error("[VostokIntro] " + e); PerformCleanup("exception"); }
    }

    private static bool Bind()
    {
        if (!BovCinematicAdapter.TryCreate(out bov, out _)) return false;
        foreach (var marker in VostokCineMarker.All)
        {
            if (marker.Owner is not { Removed:false } owner || owner.Submarine != Submarine.MainSub) continue;
            if (marker is VostokCineWaypoint wp && (CinematicWaypointKind)wp.Mode == CinematicWaypointKind.Land) landing = wp;
            if (marker.MarkerKind == CinematicMarkerKind.Scene)
                foreach (var linked in owner.linkedTo)
                    if (linked is Item item && bov.IsRotorcraft(item)) heliItem = item;
        }
        if (heliItem == null || landing == null || !bov.Read(heliItem,out var obs)) return false;
        var live = new LiveRotorcraft(bov, heliItem);
        if (!live.Envelope(out limits)) return false;
        float scale = obs.Scale;
        Vector2 site = landing.Owner.WorldPosition / (UnitsPerMetre * scale);
        if (!bov.Surface(heliItem,site,out var support) || support.Y < MathF.Cos(landing.MaxSlopeDegrees*MathF.PI/180) ||
            support.Z > limits.SuspensionTravel) return false;
        start = obs.Position * scale;
        anchor = new(new Vec2(site.X*scale,support.X*scale), site.Y*scale);
        float distance = (anchor.PadCenterMetres.X - start.X)/scale;
        float accel = MathF.Min(landing.Acceleration, 9.81f * MathF.Tan(obs.MaximumTilt)*.75f);
        // Minimum-jerk point-to-point reference. Peak velocity 1.875 D/T, acceleration 5.774 D/T².
        duration = MathF.Max(1.875f*distance/MathF.Min(15,obs.MaximumSpeed*.8f), MathF.Sqrt(5.78f*distance/accel));
        duration = MathF.Max(duration, MathF.Cbrt(60*distance/landing.Jerk));
        if (!live.Acquire(OwnerId)) return false;
        heliAcquired = true;
        Log($"acquire hp={heliItem.Condition}/{heliItem.MaxCondition} critical={obs.Critical} dx={distance:F2} h={start.Y-anchor.PadCenterMetres.Y:F2} duration={duration:F2} scale={scale} pad={site.X:F2},{site.Y:F2}");
        if (!live.WarmStart(OwnerId,Vec2.Zero)) { Finish("warm start refused"); return false; }
        return true;
    }

    private static void Guide(float dt, in CinematicFlightObservation obs)
    {
        Vec2 pad = anchor.PadCenterMetres;
        float x = position.X-pad.X, h = position.Y-pad.Y;
        float scale = obs.Scale;
        bool flying = state >= IntroState.SlowDrift;
        float u = flying ? Math.Clamp((elapsedSec-flightStart)/duration,0,1) : 0;
        float travel = pad.X-start.X;
        float progress = u*u*u*(10+u*(-15+6*u));
        float dx = travel*30*u*u*(1-u)*(1-u)/duration;
        float ax = travel*60*u*(1-u)*(1-2*u)/(duration*duration);
        float gain = MathF.Min(1,limits.PositionGain);
        float vx = (dx + gain * ((start.X + progress*travel)-position.X))/scale;
        float remaining = MathF.Max(0,-x/scale);
        float cruise = (start.Y-pad.Y)/scale;
        float blend = Math.Clamp(remaining/62,0,1);
        float targetHeight = landing.Clearance + (cruise-landing.Clearance)*blend*blend*(3-2*blend);
        float vy = Math.Clamp((targetHeight-h/scale)*gain,-1.7f,1.5f);
        if (state == IntroState.SlowDrift && x >= IntroTimeline.FlybyX) TransitionTo(IntroState.FlybyPass);
        if (state == IntroState.FlybyPass && Age > 1.5f) TransitionTo(IntroState.ApproachFlare);
        bool aligned = MathF.Abs(x/scale) < landing.Radius && MathF.Abs(obs.Velocity.X) < .55f &&
            MathF.Abs(obs.Tilt) < landing.MaxSlopeDegrees*MathF.PI/180 && obs.GearReady;
        if (u >= .95f && aligned)
            vy = -MathF.Min(.9f,MathF.Min(landing.LandingRate,limits.TouchdownRate) + .4f*MathF.Max(0,h/scale-1.0f));
        if (obs.Grounded && flying)
        {
            if (state < IntroState.Touchdown) TransitionTo(IntroState.Touchdown);
            stable = aligned && obs.Velocity.LengthSquared() < .09f && MathF.Abs(obs.AngularRate)<.15f ? stable+dt : 0;
            vx = vy = ax = 0;
        }
        else stable = 0;
        bool parked = stable >= landing.SettleSeconds;
        uint switches = 8u | 2u | (obs.Grounded ? 1u : 0u);
        if (!bov.Command(heliItem,OwnerId,new Vector2(vx,vy),new Vector2(ax/scale,0),MathF.PI,switches))
        { Finish("command refused"); return; }
        if (parked) TransitionTo(IntroState.Disembark);
    }

    private static void GuideTakeoff(float dt, in CinematicFlightObservation obs)
    {
        if (!heliAcquired) { TransitionTo(IntroState.Cleanup); return; }
        Vec2 pad = anchor.PadCenterMetres;
        float scale = obs.Scale;
        float h = position.Y - pad.Y;
        float u = Math.Clamp(Age / IntroTimeline.TakeoffDuration, 0f, 1f);
        float smooth = u * u * (3f - 2f * u);
        float targetY = pad.Y + IntroTimeline.TakeoffClearHeightMetres * smooth;
        float vx = Math.Clamp((pad.X - position.X) * 0.55f / scale, -1.6f, 1.6f);
        float vy = Math.Clamp((targetY - position.Y) * 1.15f / scale + 0.55f, 0.35f, MathF.Min(2.8f, obs.ClimbRate));
        // Keep clean nose-right heading (MathF.PI) through climb-out so 3D orthographic profile stays crisp without yaw-flip doubling.
        uint switches = 8u | 2u;
        if (!bov.Command(heliItem, OwnerId, new Vector2(vx, vy), new Vector2(0f, 0.35f), MathF.PI, switches))
        {
            TransitionTo(IntroState.Cleanup);
            return;
        }
        if (h >= IntroTimeline.TakeoffClearHeightMetres - 1.2f || Age >= IntroTimeline.TakeoffDuration)
        {
            departStart = position;
            TransitionTo(IntroState.Departure);
        }
    }

    private static void GuideDeparture(float dt, in CinematicFlightObservation obs)
    {
        if (!heliAcquired) { TransitionTo(IntroState.Cleanup); return; }
        Vec2 pad = anchor.PadCenterMetres;
        float scale = obs.Scale;
        float u = Math.Clamp(Age / 12.0f, 0f, 1f);
        float ramp = u * u * (3f - 2f * u);
        float cruiseSpeed = MathF.Min(16.0f, obs.MaximumSpeed * 0.78f);
        float vx = cruiseSpeed * (0.22f + 0.78f * ramp) / scale;
        float targetY = pad.Y + 42.0f;
        float vy = Math.Clamp((targetY - position.Y) * 0.35f / scale, 0.9f, MathF.Min(3.4f, obs.ClimbRate));
        // Retract gear during forward-right climb-out, engines running, crisp nose-forward profile
        uint switches = 2u;
        if (!bov.Command(heliItem, OwnerId, new Vector2(vx, vy), new Vector2(1.4f * (1f - ramp), 0.15f), MathF.PI, switches))
        {
            TransitionTo(IntroState.Cleanup);
            return;
        }
        float distFromPad = MathF.Abs(position.X - pad.X);
        if (distFromPad >= IntroTimeline.DepartureDistanceMetres || Age >= IntroTimeline.DepartureMaxDuration)
        {
            TransitionTo(IntroState.Cleanup);
        }
    }

    private static void PerformCleanup(string reason = "departed")
    {
        SetDoorHold(false);
        ReleaseAllPeople();
#if SERVER
        ClearInterest();
#endif
        bool hasOccupants = false;
        if (heliItem is { Removed: false } && bov != null)
        {
            Span<int> seatBuf = stackalloc int[24];
            int seats = bov.PassengerSeats(heliItem, seatBuf);
            for (int i = 0; i < seats; i++)
                if (bov.Occupant(heliItem, seatBuf[i]) is { Removed: false, IsDead: false }) { hasOccupants = true; break; }
            for (int pilotSeat = 0; pilotSeat < 3; pilotSeat++)
                if (bov.Occupant(heliItem, pilotSeat) is { Removed: false, IsDead: false }) { hasOccupants = true; break; }
        }
        ReleaseHelicopter(true);
        if (!hasOccupants && heliItem is { Removed: false })
        {
            Log($"cleanup removing Mi-8 #{heliItem.ID} ({reason})");
            if (Entity.Spawner != null) Entity.Spawner.AddEntityToRemoveQueue(heliItem);
            else heliItem.Remove();
            heliItem = null;
        }
        Finish(reason);
    }

    private static void CollectAllStartingPlayers(List<Character> result)
    {
        result.Clear();
#if SERVER
        if (GameMain.Server != null)
        {
            foreach (Client client in GameMain.Server.ConnectedClients)
            {
                // Include ALL connected players with a live spawned character regardless of client.InGame or NeedsMidRoundSync
                // so fast and slow loaders are atomically seated together in the Mi-8 with zero base/helicopter split.
                if (client?.Connection == null) continue;
                if (client.Character is { IsDead: false, Removed: false, IsIncapacitated: false, ClientDisconnected: false } ch &&
                    !result.Contains(ch))
                    result.Add(ch);
            }
        }
#else
        if (Character.Controlled is { IsDead: false, Removed: false } controlled) result.Add(controlled);
#endif
    }

#if SERVER
    private static bool IsExpectedParticipant(Client client)
    {
        if (client?.Connection == null || client.NeedsMidRoundSync) return false;
        if (client.Character is { ClientDisconnected: true }) return false;
        if (client.SpectateOnly && client.Character == null &&
            (GameMain.Server.ServerSettings.AllowSpectating || client.Connection == GameMain.Server.OwnerConnection)) return false;
        if (client.AFK && GameMain.Server.ServerSettings.AllowAFK && client.Character == null) return false;
        if (client.Character == null && client.CharacterInfo?.PermanentlyDead == true) return false;
        return true;
    }

    private static void GetIntroReadiness(out int ready, out int total)
    {
        ready = 0;
        total = 0;
        if (GameMain.Server == null || !GameMain.Server.GameStarted) return;
        foreach (Client client in GameMain.Server.ConnectedClients)
        {
            if (!IsExpectedParticipant(client)) continue;
            total++;
            bool liveChar = client.Character is { IsDead: false, Removed: false, ClientDisconnected: false };
            bool peerReady = peers.TryGetValue(client, out var p) && p.LocalReady;
            if (client.InGame && liveChar && peerReady && Vehicles.CinematicBridge.IsClientVerified(client))
                ready++;
        }
    }
#endif

    private static bool BoardMissingCrew()
    {
        if (heliItem is not { Removed: false } || bov == null) return false;
        CollectAllStartingPlayers(passengers);
        if (passengers.Count == 0) return false;

        peopleReleased = false;
        Span<int> seatBuf = stackalloc int[16];
        int seatCount = bov.PassengerSeats(heliItem, seatBuf);
        bool addedAny = false;

        // Purge any disconnected/removed entries before assigning seats.
        for (int i = crew.Count - 1; i >= 0; i--)
        {
            if (crew[i].Character is not { Removed: false, IsDead: false })
            {
                crew[i].Lease?.Dispose();
                crew.RemoveAt(i);
                addedAny = true;
            }
        }

        for (int i = 0; i < passengers.Count; i++)
        {
            Character ch = passengers[i];
            bool alreadyInCrew = false;
            for (int c = 0; c < crew.Count; c++)
                if (ReferenceEquals(crew[c].Character, ch)) { alreadyInCrew = true; break; }
            if (alreadyInCrew) continue;

            int assignedSeat = -1;
            // Reuse if already seated in Mi-8, otherwise take the first free passenger seat.
            for (int s = 0; s < seatCount; s++)
            {
                if (ReferenceEquals(bov.Occupant(heliItem, seatBuf[s]), ch)) { assignedSeat = seatBuf[s]; break; }
            }
            if (assignedSeat < 0)
            {
                if (!CinematicActors.Available(ch)) continue;
                for (int s = 0; s < seatCount; s++)
                {
                    int candidateSeat = seatBuf[s];
                    if (bov.Occupant(heliItem, candidateSeat) != null) continue;
                    if (bov.Actor(heliItem, ch, candidateSeat, 4) && ReferenceEquals(bov.Occupant(heliItem, candidateSeat), ch))
                    {
                        assignedSeat = candidateSeat;
                        break;
                    }
                }
            }
            if (assignedSeat >= 0)
            {
                crew.Add(new CrewMember { Character = ch, SeatIndex = assignedSeat, Health = ch.Vitality });
                addedAny = true;
                Log($"boarded #{ch.ID} ({ch.Name}) -> seat={assignedSeat} phase={state} total={crew.Count}/{passengers.Count}");
            }
        }

        if (addedAny && crew.Count > 0)
        {
            IntroDisembarkSlot[] plans = IntroTimeline.BuildDisembarkPlan(seed, crew.Count, in anchor);
            for (int i = 0; i < crew.Count; i++) crew[i].Plan = plans[i];
            strides = new IntroStride[crew.Count];
        }
        return crew.Count > 0;
    }

    private static void Log(string message) => ModLog.Message("[VostokIntro] " + message);
    private static void TransitionTo(IntroState next)
    {
        if (next <= state) return;
        phaseStart = elapsedSec;
        state = next;
        DiagReason = next.ToString();
        Log($"phase={next} at={phaseStart:F3} ground={LastHeliGrounded} stable={stable:F2}");
        if (state == IntroState.Disembark)
        {
            lastDisembarkedAt = -1f;
            doorHeldOpen = true;
            if (heliItem is { Removed: false }) Vehicles.Physics.VehicleBoardingService.SetDoorHold(heliItem, true);
        }
        else if (state == IntroState.Handoff)
        {
            doorHeldOpen = false;
            if (heliItem is { Removed: false }) Vehicles.Physics.VehicleBoardingService.SetDoorHold(heliItem, false);
        }
        else if (state == IntroState.Takeoff)
        {
            doorHeldOpen = false;
            if (heliItem is { Removed: false }) Vehicles.Physics.VehicleBoardingService.SetDoorHold(heliItem, false);
            ReleaseAllPeople();
#if SERVER
            ClearInterest();
#endif
        }
        BroadcastSnapshot(DeliveryMethod.Reliable);
    }

    private static void Finish(string reason)
    {
        Log($"finish={reason} crew={crew.Count} mask={disembarkedMask:X} hp={LastHeliCond:F1}");
#if SERVER
        ClearInterest();
#endif
        ReleaseAllPeople();
        ReleaseHelicopter(LastHeliGrounded);
        TransitionTo(IntroState.Completed);
        DiagReason = reason;
        post = 8;
    }

    private static bool IsCharacterDisconnected(Character ch) =>
#if SERVER
        ch != null && ch.ClientDisconnected;
#else
        false;
#endif

    private static void StepDisembark(float dt)
    {
        bool doorBusy = false;
        foreach (var actor in crew) doorBusy |= actor.TraversalActive && Vehicles.Physics.VehicleBoardingService.DoorOccupied(actor.Character);
        for (int i = 0; i < crew.Count; i++)
        {
            var m = crew[i];
            var ch = m.Character;
            if (ch == null || ch.Removed || ch.IsDead || IsCharacterDisconnected(ch))
            {
                // In MP, a single player disconnecting mid-disembark must not abort the intro for everyone else.
                if (m.TraversalActive && heliItem is { Removed: false } && ch is { Removed: false })
                    bov?.Actor(heliItem, ch, 0, 3);
                m.Lease?.Dispose();
                m.Lease = null;
                m.DisembarkRequested = true;
                m.TraversalActive = false;
                m.Arrived = true;
                m.SecondaryLookDone = true;
                MarkDisembarked(i);
                continue;
            }
            if (!m.DisembarkRequested && !doorBusy && Age >= m.Plan.ExitDelaySec && clock >= retryAt)
            {
                if (!bov.Actor(heliItem,ch,m.SeatIndex,1))
                {
                    Log($"door refused #{ch.ID}: {bov.Refusal(ch)}");
                    retryAt = clock+.5f;
                    continue;
                }
                Log($"exit start #{ch.ID} at={Age:F2} ground={LastHeliGrounded}");
                m.DisembarkRequested = m.TraversalActive = doorBusy = true;
                int next = i+1;
                retryAt = clock + (next < crew.Count ? crew[next].Plan.ExitDelaySec-m.Plan.ExitDelaySec : 0);
            }
            if (m.TraversalActive && bov.Actor(heliItem,ch,0,2))
            {
                m.TraversalActive = false;
                string result = bov.Ending(ch);
                Log($"door #{ch.ID} {result} dx={ch.WorldPosition.X/100-anchor.PadCenterMetres.X:F2}");
                if (bov.Occupant(heliItem,m.SeatIndex) == ch || result != "exited")
                {
                    if (ch.Removed || ch.IsDead || IsCharacterDisconnected(ch) || crew.Count > 1)
                    {
                        Log($"skipping failed door actor #{ch.ID} ({result}) so remaining crew continues");
                        m.Lease?.Dispose();
                        m.Lease = null;
                        m.DisembarkRequested = true;
                        m.TraversalActive = false;
                        m.Arrived = true;
                        m.SecondaryLookDone = true;
                        MarkDisembarked(i);
                        continue;
                    }
                    Finish("door traversal failed");
                    return;
                }
                MarkDisembarked(i);

                StartOrganicScatter(m);
            }
            // 3. Step organic scatter & perimeter scanning
            if (m.Lease != null)
            {
                if (!m.Walking && elapsedSec >= m.StartWalking)
                {
                    m.Walking = true;
                    m.Turning = false;
                    m.DuckUntil = elapsedSec + m.Plan.CrouchDurationSec;
                    m.Lease.Pose("Crouch",m.Plan.CrouchDurationSec);
                    m.Lease.MoveTo(new Vector2(m.Plan.ScatterTargetMetres.X*UnitsPerMetre,ch.WorldPosition.Y),
                        m.Plan.MoveSpeedMetresPerSec,.28f,18,UnitsPerMetre);
                }
                m.Lease.Step(dt);
                if (m.Lease.Failed)
                {
                    Log($"movement #{ch.ID} {m.Lease.Failure} dx={ch.WorldPosition.X/100-anchor.PadCenterMetres.X:F2}");
                    if (ch.Removed || ch.IsDead || IsCharacterDisconnected(ch) || crew.Count > 1)
                    {
                        m.Lease.Dispose();
                        m.Lease = null;
                        m.Arrived = true;
                        m.SecondaryLookDone = true;
                        continue;
                    }
                    Finish("movement failed");
                    return;
                }
                if (m.Walking && !m.Arrived && m.Lease.Done)
                {
                    m.Arrived = true;
                    m.ArrivalElapsed = 0f;
                    Log($"arrived #{ch.ID} dx={ch.WorldPosition.X/100-anchor.PadCenterMetres.X:F2} hp={ch.Vitality:F2}/{m.Health:F2} snowDrop={m.MaxDrop:F5}");
                    Vector2 look1 = m.Character.WorldPosition + new Vector2(m.Plan.InitialLookOffsetMetres.X * UnitsPerMetre, m.Plan.InitialLookOffsetMetres.Y * UnitsPerMetre);
                    m.Facing = Math.Sign(m.Plan.InitialLookOffsetMetres.X);
                    m.Lease.Face(look1);
                }
                else if (m.Arrived && !m.SecondaryLookDone)
                {
                    m.ArrivalElapsed += dt;
                    if (m.ArrivalElapsed >= m.Plan.PauseBeforeLookSec)
                    {
                        if (!m.Turning)
                        {
                            m.Turning = true;
                            m.TurnStart = elapsedSec;
                            m.Facing = Math.Sign(m.Plan.SecondaryLookOffsetMetres.X);
                            Log($"turn #{ch.ID} at={elapsedSec:F2} to={m.Facing}");
                        }
                        if (elapsedSec - m.TurnStart >= IntroPerformance.Duration(ch.ID)) m.SecondaryLookDone = true;
                        Vector2 look2 = m.Character.WorldPosition + new Vector2(m.Plan.SecondaryLookOffsetMetres.X * UnitsPerMetre, m.Plan.SecondaryLookOffsetMetres.Y * UnitsPerMetre);
                        if (elapsedSec - m.TurnStart >= .42f*IntroPerformance.Duration(ch.ID)) m.Lease.Face(look2);
                    }
                }
                byte flags = (byte)((m.Facing > 0 ? 1 : 0) | (m.Turning ? 2 : 0) | (elapsedSec < m.DuckUntil ? 4 : 0));
                strides[i] = new IntroStride(ch.ID,m.Lease.StrideSpeed,m.TurnStart,flags);
            }
        }
    }

    private static void StartOrganicScatter(CrewMember m)
    {
        if (m.MoveStarted || m.Character == null || m.Character.Removed || m.Character.IsDead) return;
        m.MoveStarted = true;
        try
        {
            if (!CinematicActors.Available(m.Character)) throw new InvalidOperationException("Actor busy");
            m.Lease = CinematicActors.Acquire(m.Character, OwnerId);
            m.Facing = m.Plan.ScatterTargetMetres.X * UnitsPerMetre < m.Character.WorldPosition.X ? -1 : 1;
            m.Turning = Math.Sign(m.Character.AnimController.Dir) != m.Facing;
            m.TurnStart = elapsedSec;
            m.StartWalking = elapsedSec + 0.08f;
        }
        catch (Exception ex)
        {
            ModLog.Error("[VostokIntro] Scatter lease error: " + ex.Message);
            throw;
        }
    }

    internal static void RecordTread(Character ch,float drop)
    {
        if (state != IntroState.Disembark || drop <= 0) return;
        foreach (var m in crew)
            if (m.Character == ch && m.MoveStarted) m.MaxDrop = MathF.Max(drop,m.MaxDrop);
    }

    private static void MarkDisembarked(int slotIdx)
    {
        if ((uint)slotIdx >= 32u) return;
        uint bit = 1u << slotIdx;
        if ((disembarkedMask & bit) != 0) return;
        disembarkedMask |= bit;
        BroadcastSnapshot(DeliveryMethod.Reliable);
    }

    private static bool AllCrewDisembarked()
    {
        if (crew.Count == 0) return true;
        for (int i = 0; i < crew.Count; i++)
            if (!crew[i].DisembarkRequested || crew[i].TraversalActive) return false;
        return true;
    }

    private static bool AllCrewSettled()
    {
        if (crew.Count == 0) return false;
        for (int i = 0; i < crew.Count; i++)
            if (!crew[i].SecondaryLookDone) return false;
        return true;
    }

    private static void ReleaseAllPeople()
    {
        if (peopleReleased) return;
        peopleReleased = true;
        IntroCrewCleanup.Drain(crew, static m =>
        {
            if (m.TraversalActive && heliItem is { Removed: false } && m.Character is { Removed: false })
                bov?.Actor(heliItem, m.Character, 0, 3);
        }, static m =>
        {
            // CinematicActorLease.Dispose removes its input owner before touching
            // the actor's current controller. A failure restoring this actor must
            // not prevent the rest of the crew from regaining control.
            var lease = m.Lease;
            m.Lease = null;
            lease?.Dispose();
        }, static error => ModLog.Error("[VostokIntro] Crew cleanup: " + error));
    }


    private static void ReleaseHelicopter(bool completed)
    {
        if (!heliAcquired) return;
        heliAcquired = false;
        if (heliItem is { Removed:false }) bov.Release(heliItem, OwnerId, completed);
    }

    private static void BroadcastSnapshot(DeliveryMethod delivery)
    {
        sequence++;
#if SERVER
        if (GameMain.Server == null) return;
        IntroSnapshot snap = BuildSnapshot(0.0);
        if (!IntroPoseGate.TryWrite(writer, in snap)) return;
        foreach (Client client in GameMain.Server.ConnectedClients)
        {
            if (client?.Connection == null) continue;
            if (delivery == DeliveryMethod.Unreliable && !client.InGame) continue;
            VostokNet.SendBytes(IntroWire.Channel, client.Connection, writer.Span, delivery, false);
            if (delivery == DeliveryMethod.Reliable && client.InGame && peers.TryGetValue(client, out var peer))
            {
                peer.LastSentEpoch = epoch;
                peer.LastSentState = state;
            }
        }
#endif
    }

#if SERVER
    private static void SendSnapshotTo(Client target, double clientEchoTime, DeliveryMethod delivery)
    {
        if (target?.Connection == null) return;
        sequence++;
        IntroSnapshot snap = BuildSnapshot(clientEchoTime);
        if (!IntroPoseGate.TryWrite(writer, in snap)) return;
        VostokNet.SendBytes(IntroWire.Channel, target.Connection, writer.Span, delivery, false);
        if (delivery == DeliveryMethod.Reliable && peers.TryGetValue(target, out var peer))
        {
            peer.LastSentEpoch = epoch;
            peer.LastSentState = state;
        }
    }

    private static bool IsConnectedClient(Client client)
    {
        if (client == null || GameMain.Server?.ConnectedClients is not { } connected) return false;
        for (int i = 0; i < connected.Count; i++)
            if (ReferenceEquals(connected[i], client)) return true;
        return false;
    }

    private static void ReceiveFromClient(Client sender, uint nonce, uint seq, ReadOnlySpan<byte> payload)
    {
        if (sender?.Connection == null || payload.Length < 2 || payload[0] != IntroWire.Version || !IsConnectedClient(sender)) return;
        byte op = payload[1];
        if (op == IntroWire.OpClientHello && IntroWire.ReadClientHello(payload, out uint clientEpoch, out double helloTime, out byte flags))
        {
            if (!peers.TryGetValue(sender, out var peer)) { peer = new PeerState(); peers[sender] = peer; }
            peer.HelloSeen = true;
            peer.ReadyFlags = flags;
            peer.OnGameScreen = (flags & IntroWire.HelloFlagOnGameScreen) != 0;
            peer.LocalReady = (flags & IntroWire.HelloFlagLocalReady) != 0;
            peer.LastSeenClock = clock;
            if (IsActive && !skipped) observers[sender] = clock + 12.0;
            // Ensure any newly arrived player is seated if still before takeoff.
            if (hasPublishedPose && (state is IntroState.Preparing or IntroState.Opening)) BoardMissingCrew();
            SendSnapshotTo(sender, helloTime, DeliveryMethod.Reliable);
            return;
        }
        if (op == IntroWire.OpClientPing && IntroWire.ReadClientPing(payload, out uint pingEpoch, out double clientTime))
        {
            if (!peers.TryGetValue(sender, out var peer)) { peer = new PeerState(); peers[sender] = peer; }
            peer.LastSeenClock = clock;
            if (IsActive && !skipped) observers[sender] = clock + 12.0;
            bool needsReliable = pingEpoch != epoch || peer.LastSentEpoch != epoch || peer.LastSentState != state;
            SendSnapshotTo(sender, clientTime, needsReliable ? DeliveryMethod.Reliable : DeliveryMethod.Unreliable);
            return;
        }
        if (op == IntroWire.OpSkipRequest && IntroWire.ReadSkipRequest(payload, out uint requestEpoch) && requestEpoch == epoch)
        {
            observers.Remove(sender);
            if (Access.Gm(sender))
                SkipToComplete("skipped by " + sender.Name);
        }
    }
#endif

    internal static void Reset(string reason)
    {
        passengers.Clear();
        standby.Clear();
        boardedChars.Clear();
        strides = Array.Empty<IntroStride>();
        StepCount = 0;
        landing = null;
        stable = flightStart = phaseStart = clock = post = sampleAt = retryAt = 0;
        lastDisembarkedAt = -1f;
        hasPublishedPose = false;
        skipped = doorHeldOpen = LastHeliGrounded = LastHeliCritical = false;
        anchor = default;
        position = velocity = departStart = default;
#if SERVER
        peers.Clear();
        lastReadyCount = lastTotalCount = 0;
        ClearInterest();
#endif
        ReleaseAllPeople();
        ReleaseHelicopter(completed: false);
        heliItem = null;
        state = IntroState.Idle;
        elapsedSec = 0f;
        disembarkedMask = 0;
#if SERVER
        nextHeartbeatAt = 0;
#endif
    }
}
