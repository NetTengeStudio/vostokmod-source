using Vostok.Core;
using System;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleApproachService
{
    private const string NetworkId = "vostok.vehicles.approach.v1";
    private const float Tolerance = 14f, WalkSpeed = 1f, SecondsPerUnit = .012f, GraceSeconds = 2.5f;
    private const float MovingSpeedSquared = .25f, MovingSpin = .2f;

    private struct Session
    {
        internal Character Worker;
        internal Item Vehicle;
        internal HumanoidAnimController CrouchController;
        internal AnimationType PreviousAnimation;
        internal float TargetLocalX;
        internal double Deadline;
        internal byte Seat;
        internal bool Active;
#if SERVER
        internal Client Owner;
#endif
    }

    private static Session[] Sessions = new Session[32];
    private static bool active;

    internal static void Initialize()
    {
        active = true; Reset();
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, Ignore);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
#endif
    }

    internal static void Dispose() { Reset(); active = false; VostokNet.ReceiveFrame(NetworkId, null); }

    internal static void Reset()
    {
        for (int i = 0; i < Sessions.Length; i++) Stop(ref Sessions[i]);
        Array.Clear(Sessions);
    }

    internal static bool IsApproaching(Character worker) => TryGetVehicle(worker, out _);

    internal static bool TryGetVehicle(Character worker, out Item vehicle)
    {
        for (int i = 0; i < Sessions.Length; i++)
            if (Sessions[i].Active && Sessions[i].Worker == worker) { vehicle = Sessions[i].Vehicle; return true; }
        vehicle = null;
        return false;
    }

    internal static bool Reserved(Item vehicle, int seat, Character except)
    {
        for (int i = 0; i < Sessions.Length; i++)
            if (Sessions[i].Active && Sessions[i].Vehicle == vehicle && Sessions[i].Seat == seat && Sessions[i].Worker != except) return true;
        return false;
    }

    internal static bool Begin(Character worker, Item vehicle, byte seat, float targetLocalX)
    {
        if (GameMain.NetworkMember?.IsClient == true || worker == null || vehicle == null) return false;
        int slot = -1;
        for (int i = 0; i < Sessions.Length; i++)
        {
            if (Sessions[i].Active && Sessions[i].Worker == worker) { slot = i; break; }
            if (!Sessions[i].Active && slot < 0) slot = i;
        }
        if (slot < 0) { slot = Sessions.Length; VehicleStorage.Ensure(ref Sessions, slot + 1); }
        float distance = MathF.Abs(VehicleAccessGeometry.World(vehicle, new Vector2(targetLocalX, 0f)).X - worker.WorldPosition.X);
        Stop(ref Sessions[slot]);
        Sessions[slot] = new Session { Worker = worker, Vehicle = vehicle, Seat = seat, TargetLocalX = targetLocalX, Active = true,
            Deadline = Timing.TotalTime + GraceSeconds + distance * SecondsPerUnit };
#if SERVER
        Sessions[slot].Owner = VehicleCharacterOwnership.OwnerFor(worker);
#endif
        Publish(in Sessions[slot]);
        return true;
    }

    internal static void Cancel(Character worker)
    {
        for (int i = 0; i < Sessions.Length; i++)
        {
            if (!Sessions[i].Active || Sessions[i].Worker != worker) continue;
            Stop(ref Sessions[i]);
            Publish(in Sessions[i]);
        }
    }

    internal static void Step(float dt)
    {
        if (!active || !float.IsFinite(dt) || dt <= 0f) return;
        bool authoritative = GameMain.NetworkMember?.IsClient != true;
        for (int i = 0; i < Sessions.Length; i++)
        {
            ref Session session = ref Sessions[i];
            if (!session.Active) continue;
            Character worker = session.Worker;
            Item vehicle = session.Vehicle;
            bool expired = Timing.TotalTime > session.Deadline;
            bool lost = false;
#if SERVER
            lost = session.Owner != null && !VehicleCharacterOwnership.StillControls(session.Owner, worker);
#endif
            if (lost || !Valid(worker, vehicle) || expired || Steered(worker, vehicle, session.TargetLocalX) ||
                C4310Passage.IsTruck(vehicle) && (!C4310Passage.Stationary(vehicle) || worker.IsRagdolled || worker.Stun > 0))
            {
                if (authoritative && expired && worker != null && vehicle != null)
                    VehicleBoardingService.Deny(worker, vehicle, session.Seat, VehicleAccessFailure.TooFar);
                Stop(ref session);
                if (authoritative) Publish(in session);
                continue;
            }
            float target = VehicleAccessGeometry.World(vehicle, new Vector2(session.TargetLocalX, VehicleAccessGeometry.Local(vehicle, worker.WorldPosition).Y)).X;
            float remaining = target - worker.WorldPosition.X;
            if (MathF.Abs(remaining) <= Tolerance)
            {
                Stop(ref session);
                if (!authoritative) continue;
                Publish(in session);
                VehicleBoardingService.Begin(worker, vehicle, session.Seat, approach: false);
                continue;
            }
            Drive(ref session, worker, vehicle, remaining);
        }
    }

    private static bool Valid(Character worker, Item vehicle) =>
        worker is { Removed: false, IsDead: false, IsIncapacitated: false, CanInteract: true, AnimController: HumanoidAnimController } &&
        vehicle is { Removed: false, Condition: > 0f, body: { Enabled: true } body } &&
        body.LinearVelocity.LengthSquared() <= MovingSpeedSquared && MathF.Abs(body.AngularVelocity) <= MovingSpin &&
        !VostokVehicleRiderComponent.IsSeated(worker) && !VehicleBoardingService.IsBoarding(worker);

    private static bool Steered(Character worker, Item vehicle, float targetX)
    {
        if (worker.IsKeyDown(InputType.Up) || worker.IsKeyDown(InputType.Down)) return true;
        bool left = worker.IsKeyDown(InputType.Left), right = worker.IsKeyDown(InputType.Right);
        if (!left && !right) return false;
        if (!C4310Passage.IsTruck(vehicle) || left && right) return true;
        // Keeping the walk key held toward the requested door is still an approach.
        float remaining = (targetX - VehicleAccessGeometry.Local(vehicle, worker.WorldPosition).X) * vehicle.body.Dir * vehicle.Scale;
        return left ? remaining > Tolerance : remaining < -Tolerance;
    }

    private static void Drive(ref Session session, Character worker, Item vehicle, float remaining)
    {
#if CLIENT
        if (GameMain.NetworkMember?.IsClient == true && worker != Character.Controlled) return;
#endif
        worker.OverrideMovement = new Vector2(MathF.Sign(remaining) * WalkSpeed, 0f);
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        Vector2 local = VehicleAccessGeometry.Local(vehicle, worker.WorldPosition);
        HumanoidAnimController crouch = worker.AnimController as HumanoidAnimController;
        if (C4310Passage.IsTruck(vehicle) || VehicleAccessGeometry.OnDeck(worker, vehicle) || local.X <= geometry.FrontExtent || local.X >= geometry.RearExtent)
            crouch = null;
        if (session.CrouchController == crouch) return;
        ReleaseCrouch(ref session);
        if (crouch == null) return;
        session.CrouchController = crouch;
        session.PreviousAnimation = crouch.ForceSelectAnimationType;
        crouch.ForceSelectAnimationType = AnimationType.Crouch;
    }

    private static void ReleaseCrouch(ref Session session)
    {
        if (session.CrouchController is { ForceSelectAnimationType: AnimationType.Crouch } crouch)
            crouch.ForceSelectAnimationType = session.PreviousAnimation;
        session.CrouchController = null;
    }

    private static void Stop(ref Session session)
    {
        if (!session.Active) return;
        if (session.Worker is { Removed: false } worker) worker.OverrideMovement = null;
        ReleaseCrouch(ref session);
        session.Active = false;
#if SERVER
        session.Owner = null;
#endif
    }

#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }

    private static void Publish(in Session session)
    {
        if (!active || GameMain.Server == null || session.Worker == null || session.Vehicle == null ||
            VehicleCharacterOwnership.OwnerFor(session.Worker) is not { Connection: { } connection } owner ||
            !Input.VehicleConfigChannel.IsVerified(owner)) return;
        IWriteMessage message = VostokNet.StartFrame();
        message.WriteUInt16(session.Vehicle.ID); message.WriteUInt16(session.Worker.ID); message.WriteByte(session.Seat);
        message.WriteBoolean(session.Active); message.WriteSingle(session.TargetLocalX);
        message.WriteSingle((float)Math.Max(0, session.Deadline - Timing.TotalTime));
        VostokNet.SendFrame(NetworkId, message, connection);
    }
#else
    private static void Publish(in Session session) { }

    private static void Receive(IReadMessage message)
    {
        if (!active || !Input.VehicleConfigChannel.IsReady) return;
        ushort vehicleId = message.ReadUInt16(), workerId = message.ReadUInt16();
        byte seat = message.ReadByte();
        bool running = message.ReadBoolean();
        float targetX = message.ReadSingle(), remaining = message.ReadSingle();
        if (!float.IsFinite(targetX) || !float.IsFinite(remaining) || Entity.FindEntityByID(vehicleId) is not Item vehicle ||
            Entity.FindEntityByID(workerId) is not Character worker || worker != Character.Controlled) return;
        int slot = -1;
        for (int i = 0; i < Sessions.Length; i++)
        {
            if (Sessions[i].Active && Sessions[i].Worker == worker) { slot = i; break; }
            if (!Sessions[i].Active && slot < 0) slot = i;
        }
        if (slot < 0)
        {
            if (!running) return;
            slot = Sessions.Length; VehicleStorage.Ensure(ref Sessions, slot + 1);
        }
        if (!running)
        {
            if (Sessions[slot].Worker == worker) Stop(ref Sessions[slot]);
            return;
        }
        Stop(ref Sessions[slot]);
        Sessions[slot] = new Session { Worker = worker, Vehicle = vehicle, Seat = seat, TargetLocalX = targetX, Active = true,
            Deadline = Timing.TotalTime + Math.Clamp(remaining, 0f, 30f) };
    }
#endif
}
