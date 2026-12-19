using Vostok.Core;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using FarseerPhysics;
using System;
#if CLIENT
using System.Collections.Generic;
#endif
using Barotrauma;
using Barotrauma.Networking;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleMotionChannel
{
#if CLIENT
    private enum PoseSource : byte { Unclaimed, Motion, AwaitingNativeBaseline, Native }
    private static ulong nextBaselineTicket;
    private static VehicleClockProof clockProof;
#endif
    private const string NetworkId = "vostok.vehicles.motion.v7";
    private static bool active;
    internal static void Initialize()
    {
        active = true; Reset();
#if SERVER
        VostokNet.ReceiveFrame(NetworkId, Ignore);
        VostokNet.ReceiveSpan(VehicleNativeBaseline.Channel, VehicleNativeBaseline.RequestBytes, ReceiveBaselineRequest);
#else
        VostokNet.ReceiveFrame(NetworkId, Receive);
        VostokNet.ReceiveSpan(VehicleNativeBaseline.Channel, VehicleNativeBaseline.ReplyBytes, ReceiveBaselineReply);
#endif
    }
    internal static void Dispose() { active = false; Reset(); }
    internal static string Diagnostics(ushort id)
    {
#if CLIENT
        int index = Map[id] - 1;
        if (index < 0 || Slots[index] is not { } slot) return "net=local";
        return FormattableString.Invariant($"net=replica epoch={slot.Epoch} driver={slot.Driver} ack={slot.Ack} delay={slot.Clock.Delay:F3}s jitter={slot.Clock.Jitter:F3}s age={Timing.TotalTime-slot.Clock.ReceivedAt:F3}s positionError={slot.PositionCorrection.Length():F3}m angularError={slot.RotationCorrection:F3}rad authority={slot.HasAuthority(Timing.TotalTime)} source={slot.Source} frame={slot.Item.body?.Submarine?.ID ?? 0}");
#else
        return "net=authority";
#endif
    }
    internal static bool FireSuppressed(Item item)
    {
#if CLIENT
        if (GameMain.NetworkMember != null && item != null)
        {
            int index = Map[item.ID] - 1;
            return index >= 0 && Slots[index]?.Item == item && Slots[index].FireSuppressed;
        }
#endif
        return item?.GetComponent<VostokVehicleComponent>()?.FireSuppressed == true;
    }
    internal static bool IsBurning(Item item)
    {
#if CLIENT
        if (GameMain.NetworkMember != null && item != null)
        { int i = Map[item.ID] - 1; return i >= 0 && Slots[i]?.Item == item && Slots[i].HasAuthority(Timing.TotalTime) && Slots[i].Burning; }
#endif
        return item?.GetComponent<VostokVehicleComponent>()?.Burning == true;
    }
    internal static void Reset()
    {
#if SERVER
        sendSlot = 0;
        baselineRequests.Clear();
#else
        Array.Clear(Slots); Array.Clear(Map); clockProof = default;
#endif
    }

    private const float VelocityStep = .01f, AngularStep = 1f / 300f, YawRateStep = 1f / 16000f, SteerStep = 1f / 120f;
    private const int RecordBits = 248;
    private static short Quantize(float value, float step) =>
        (short)Math.Clamp((int)MathF.Round((float.IsFinite(value) ? value : 0) / step), short.MinValue + 1, short.MaxValue);
    private static sbyte QuantizeSteer(float value) =>
        (sbyte)Math.Clamp((int)MathF.Round((float.IsFinite(value) ? value : 0) / SteerStep), sbyte.MinValue + 1, sbyte.MaxValue);

#if SERVER
    private static void Ignore(IReadMessage message, Client client) { }
    private sealed class BaselineBudget { internal Vostok.Net.Gate Gate, ClockProbeGate; }
    private static readonly ConditionalWeakTable<NetworkConnection, BaselineBudget> baselineRequests = new();

    private static void ReceiveBaselineRequest(Client sender, uint session, uint sequence, ReadOnlySpan<byte> payload)
    {
        if (!active || payload.Length != VehicleNativeBaseline.RequestBytes ||
            sender?.Connection is not { } connection || !sender.InGame || !VehicleConfigChannel.IsVerified(sender) ||
            GameMain.GameSession?.IsRunning != true || session == 0) return;
        var budget = baselineRequests.GetValue(connection, static _ => new BaselineBudget());
        ushort id = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        uint epoch = BinaryPrimitives.ReadUInt32LittleEndian(payload[2..]);
        ulong ticket = BinaryPrimitives.ReadUInt64LittleEndian(payload[6..]);
        bool probe = VehicleClockProof.IsProbe(id, epoch);
        double now = Lidgren.Network.NetTime.Now;
        if (ticket == 0 || !(probe ? budget.ClockProbeGate.Take(now, 1, 1) : budget.Gate.Take(now, 12, 12)) ||
            (!probe && !Plugin.MatchesVehiclePoseHandle(id, epoch))) return;

        Span<byte> reply = stackalloc byte[VehicleNativeBaseline.ReplyBytes];
        // Same raw server clock and float encoding as GameServer UPDATE_INGAME's position segments.
        VehicleClockProof.WriteReply(payload, reply, session, (float)now);
        VostokNet.SendBytes(VehicleNativeBaseline.Channel, connection, reply, DeliveryMethod.Reliable, compress: false);
    }

    private const float NearRelevanceSquared = 6000f * 6000f, DistantRelevanceSquared = 14000f * 14000f;
    internal const uint IntervalTicks = 3u;
    internal const uint FarEverySends = 2u, DistantEverySends = 10u, RestingEverySends = 20u;
    private static uint sendSlot;

    // Schedule in units of SendFleet invocations (sendSlot), never raw world ticks,
    // so external call cadence (tick % 1/2/3/4/5) can never starve any peer remainder.
    internal static bool ShouldSendForPeer(uint slot, int peerIndex, uint everySends) =>
        everySends <= 1u || unchecked(slot + (uint)peerIndex) % everySends == 0u;
    private struct Rest { internal Vector2 Position; internal float Rotation, Heading, SteerAngle; internal byte Flags; internal uint Since; internal bool Valid; }
    private static Rest[] Rests = new Rest[VehicleStore.InitialCapacity];
    private static readonly SlotMask Resting = new();

    private static void UpdateResting(VehicleFleet fleet, uint tick)
    {
        VehicleStorage.Ensure(ref Rests, fleet.SlotCount);
        Resting.Clear();
        for (int j = 0; j < fleet.SlotCount; j++)
        {
            Item item = fleet.ItemAt(j);
            if (item is not { Removed: false, body: { Enabled: true } }) { Rests[j].Valid = false; continue; }
            PhysicsBody body = item.body;
            VostokVehicleComponent tracked = item.GetComponent<VostokVehicleComponent>();
            Vector2 position = body.SimPosition + (item.Submarine?.SimPosition ?? Vector2.Zero);
            float heading = tracked?.Steering.Heading ?? 0;
            float steer = tracked?.Steering.SteerAngle ?? 0;
            byte flags = (byte)((tracked?.FireSuppressed == true ? 1 : 0) | (tracked?.Burning == true ? 2 : 0) | (tracked?.TurretDetached == true ? 4 : 0));
            ref Rest last = ref Rests[j];
            bool still = last.Valid && Vector2.DistanceSquared(position, last.Position) < .0004f && MathF.Abs(body.Rotation - last.Rotation) < .002f &&
                MathF.Abs(heading - last.Heading) < .002f && MathF.Abs(steer - last.SteerAngle) < .008f && flags == last.Flags && body.LinearVelocity.LengthSquared() < .0025f && MathF.Abs(body.AngularVelocity) < .01f;
            if (!still) { last = new Rest { Position = position, Rotation = body.Rotation, Heading = heading, SteerAngle = steer, Flags = flags, Since = tick, Valid = true }; continue; }
            if (tick - last.Since > 60u) Resting.Add(j);
        }
    }

    private struct EncodedMotion
    {
        internal bool Valid;
        internal ushort Id, Driver, Rotation, Heading;
        internal uint Handle;
        internal byte Ack, Flags;
        internal sbyte SteerAngle;
        internal float PosX, PosY;
        internal short VelX, VelY, AngVel, YawRate;
        internal Vector2 WorldPos;
    }
    private static EncodedMotion[] Encoded = new EncodedMotion[VehicleStore.InitialCapacity];

    internal static void SendFleet(VehicleFleet fleet, uint tick)
    {
        if (!active || GameMain.Server == null) return;
        UpdateResting(fleet, tick);
        var clients = GameMain.Server.ConnectedClients;
        if (clients.Count == 0 || fleet.SlotCount == 0) return;

        // Encode-Once outside client fan-out loop (0 repeated Farseer/Component lookups across 16 clients)
        VehicleStorage.Ensure(ref Encoded, fleet.SlotCount);
        for (int j = 0; j < fleet.SlotCount; j++)
        {
            Item item = fleet.ItemAt(j);
            if (item is not { Removed: false, body: { Enabled: true } }) { Encoded[j].Valid = false; continue; }
            PhysicsBody body = item.body;
            Vector2 worldPos = item.WorldPosition;
            Vector2 position = ConvertUnits.ToSimUnits(worldPos);
            Vector2 velocity = body.FarseerBody.GetLinearVelocityFromWorldPoint(body.FarseerBody.Position) + (item.Submarine?.Velocity ?? Vector2.Zero);
            VostokVehicleComponent tracked = item.GetComponent<VostokVehicleComponent>();
            Encoded[j] = new EncodedMotion
            {
                Valid = true,
                Id = item.ID,
                Handle = fleet.HandleAt(j),
                Driver = fleet.DriverAt(j),
                Ack = fleet.InputAckAt(j),
                PosX = position.X,
                PosY = position.Y,
                VelX = Quantize(velocity.X, VelocityStep),
                VelY = Quantize(velocity.Y, VelocityStep),
                Rotation = VehicleTacticalChannel.Angle(body.Rotation),
                AngVel = Quantize(body.AngularVelocity, AngularStep),
                Heading = VehicleTacticalChannel.Angle(tracked?.Steering.Heading ?? 0),
                YawRate = Quantize(tracked?.Steering.YawRate ?? 0, YawRateStep),
                SteerAngle = QuantizeSteer(tracked?.Steering.SteerAngle ?? 0),
                Flags = (byte)((tracked?.FireSuppressed == true ? 1 : 0) | (tracked?.Burning == true ? 2 : 0) | (tracked?.TurretDetached == true ? 4 : 0) | (((tracked?.Relocations ?? 0) & 31) << 3)),
                WorldPos = worldPos
            };
        }

        // GameServer.UpdateInGame and native PosInfo use server NetTime.Now.
        // Motion keeps its double wire type; playout still estimates its own local offset.
        double now = Lidgren.Network.NetTime.Now;
        uint slot = sendSlot++;
        for (int c = 0; c < clients.Count; c++)
        {
            Client client = clients[c];
            if (client?.Connection == null || !VehicleConfigChannel.IsVerified(client)) continue;
            for (int first = 0; first < fleet.SlotCount; first += 32)
            {
                uint mask = 0;
                for (int j = first; j < Math.Min(first + 32, fleet.SlotCount); j++)
                {
                    if (!Encoded[j].Valid) continue;
                    Item item = fleet.ItemAt(j);
                    float distance = VehicleViewChannel.InterestDistanceSquared(client, Encoded[j].WorldPos);
                    bool occupied = client.Character != null && VostokVehicleRiderComponent.TryGetSeat(client.Character, out Item seated, out _) && seated == item;
                    if (!occupied && Resting.Contains(j) && !ShouldSendForPeer(slot, c, RestingEverySends)) continue;
                    if (!occupied && distance > NearRelevanceSquared &&
                        !ShouldSendForPeer(slot, c, distance > DistantRelevanceSquared ? DistantEverySends : FarEverySends)) continue;
                    mask |= 1u << (j - first);
                }
                if (mask == 0) continue;
                IWriteMessage msg = VostokNet.StartFrame();
                msg.WriteByte((byte)System.Numerics.BitOperations.PopCount(mask));
                msg.WriteUInt32(tick); msg.WriteDouble(now);
                while (mask != 0)
                {
                    int j = first + System.Numerics.BitOperations.TrailingZeroCount(mask); mask &= mask - 1;
                    ref readonly EncodedMotion e = ref Encoded[j];
                    msg.WriteUInt16(e.Id); msg.WriteUInt32(e.Handle);
                    msg.WriteUInt16(e.Driver); msg.WriteByte(e.Ack);
                    msg.WriteSingle(e.PosX); msg.WriteSingle(e.PosY);
                    msg.WriteInt16(e.VelX); msg.WriteInt16(e.VelY);
                    msg.WriteUInt16(e.Rotation); msg.WriteInt16(e.AngVel);
                    msg.WriteUInt16(e.Heading); msg.WriteInt16(e.YawRate);
                    msg.WriteByte(unchecked((byte)e.SteerAngle));
                    msg.WriteByte(e.Flags);
                }
                VostokNet.SendFrame(NetworkId, msg, client.Connection, DeliveryMethod.Unreliable);
            }
        }
    }
#else
    private sealed class Slot
    {
        internal Item Item;
        internal readonly VehicleMotionBuffer Buffer = new();
        internal readonly VehicleMotionBuffer Prediction = new();
        internal VehiclePlayoutClock Clock;
        internal VehicleMotionOrder Order;
        internal bool HasAuthority(double now) => Clock.HasAuthority(now);
        internal PoseSource Source;
        internal PhysicsBody PoseBody;
        internal uint AppliedPoseEpoch;
        internal VehicleNativeBaseline<PosInfo> Baseline;
        internal VehicleNativeBaselineRetry BaselineRetry;
        internal NetworkConnection MotionPeer, BaselinePeer;
        internal ulong MotionRound;
        internal ulong BaselineRound;
        internal uint BaselineHandle;

        internal bool BaselineCurrent => BaselinePeer != null && ReferenceEquals(BaselinePeer, GameMain.Client?.ClientPeer?.ServerConnection) &&
            BaselineRound == ModuleHost.RoundGeneration && BaselineHandle == Epoch;
        internal bool NativeLeaseCurrent(double now) => BaselineCurrent && Baseline.NativeLeaseCurrent(now);
        internal Vector2 PositionCorrection, VelocityCorrection;
        internal float RotationCorrection, AngularCorrection;
        internal uint Epoch, PredictionTick;
        internal ushort Driver;
        internal byte Ack, Relocations;
        internal bool FireSuppressed, Burning, HasAck, HasCorrection, Relocated;
    }
    private static Slot[] Slots = new Slot[VehicleStore.InitialCapacity];
    private static readonly ushort[] Map = new ushort[65536];
    private struct Entry { internal uint Epoch; internal ushort Id, Driver; internal byte Ack, Flags; internal VehicleMotionSnapshot Snapshot; }
    private static void Receive(IReadMessage msg)
    {
        if (!active || !VehicleConfigChannel.IsReady || msg.BitPosition < 0 || msg.LengthBits - msg.BitPosition < 104) return;
        int count = msg.ReadByte();
        if (count is < 1 or > 32 || msg.LengthBits - msg.BitPosition != 96 + count * RecordBits) return;
        uint tick = msg.ReadUInt32(); double time = msg.ReadDouble();
        if (!double.IsFinite(time)) return;
        Span<Entry> entries = stackalloc Entry[32];
        for (int i = 0; i < count; i++)
        {
            entries[i] = new Entry { Id = msg.ReadUInt16(), Epoch = msg.ReadUInt32(), Driver = msg.ReadUInt16(), Ack = msg.ReadByte(),
                Snapshot = new VehicleMotionSnapshot { Tick = tick, Time = time,
                    Position = new Vector2(msg.ReadSingle(), msg.ReadSingle()),
                    Velocity = new Vector2(msg.ReadInt16() * VelocityStep, msg.ReadInt16() * VelocityStep),
                    Rotation = VehicleTacticalChannel.Angle(msg.ReadUInt16()), AngularVelocity = msg.ReadInt16() * AngularStep,
                    Heading = VehicleTacticalChannel.Angle(msg.ReadUInt16()), YawRate = msg.ReadInt16() * YawRateStep,
                    SteerAngle = unchecked((sbyte)msg.ReadByte()) * SteerStep }, Flags = msg.ReadByte() };
            ref readonly Entry e = ref entries[i];
            if (e.Id == 0 || (e.Epoch & 65535) < 1 || (e.Epoch >> 16) == 0 || !float.IsFinite(e.Snapshot.Position.X) || !float.IsFinite(e.Snapshot.Position.Y) ||
                !float.IsFinite(e.Snapshot.Velocity.X) || !float.IsFinite(e.Snapshot.Velocity.Y) ||
                !float.IsFinite(e.Snapshot.Rotation) || !float.IsFinite(e.Snapshot.AngularVelocity) || !float.IsFinite(e.Snapshot.Heading) ||
                !float.IsFinite(e.Snapshot.YawRate) || MathF.Abs(e.Snapshot.YawRate) > 2.05f) return;
            for (int j = 0; j < i; j++) if (entries[j].Id == e.Id) return;
        }
        double now = Timing.TotalTime;
        bool commonClock = clockProof.Confirmed(GameMain.Client?.ClientPeer?.ServerConnection, ModuleHost.RoundGeneration);
        for (int i = 0; i < count; i++)
        {
            ref readonly Entry e = ref entries[i];
            if (Entity.FindEntityByID(e.Id) is not Item item || item.Removed || !item.HasTag(Plugin.VehicleTagId)) continue;
            int index = Map[e.Id] - 1;
            if (index < 0 || Slots[index]?.Item != item)
            {
                index = -1;
                for (int j = 0; j < Slots.Length; j++)
                    if (Slots[j] == null || Slots[j].Item.Removed) { index = j; break; }
                if (index < 0) { index = Slots.Length; VehicleStorage.Ensure(ref Slots, index + 1); }
                if (Slots[index] != null) Map[Slots[index].Item.ID] = 0;
                Slots[index] = new Slot { Item = item };
                Map[e.Id] = (ushort)(index + 1);
            }
            Slot slot = Slots[index];
            if (!commonClock && slot.Order.NeedsSharedClock && GameMain.Client?.ClientPeer?.ServerConnection is { } connection)
                ProbeClock(connection, ModuleHost.RoundGeneration, Lidgren.Network.NetTime.Now);
            if (!slot.Order.TryAdvance(e.Epoch, tick, time, commonClock, out bool cutHistory)) continue;
            if (slot.Clock.Silent(now))
            { slot.HasAck = slot.HasCorrection = false; slot.Prediction.Clear(); }
            if (cutHistory)
            {
                slot.Buffer.Clear(); slot.Prediction.Clear(); slot.HasCorrection = slot.HasAck = false;
                slot.Clock = default;
                slot.Relocated = true;
            }
            slot.Epoch = e.Epoch;
            byte relocations = (byte)(e.Flags >> 3);
            if (relocations != slot.Relocations)
            {
                slot.Buffer.Clear(); slot.Prediction.Clear(); slot.HasCorrection = slot.HasAck = false;
                slot.Clock = default; slot.Relocations = relocations; slot.Relocated = true;
            }
            bool hadPrevious = slot.Buffer.TryLatest(out VehicleMotionSnapshot previous);
            if (hadPrevious)
            {
                float gap = (float)(time - previous.Time);
                Vector2 expected = previous.Position + previous.Velocity * gap;
                float allowed = MathF.Max(2, 25 * gap * gap);
                if (slot.Clock.Break(gap) || Vector2.DistanceSquared(e.Snapshot.Position, expected) > allowed * allowed)
                {
                    slot.Buffer.Clear(); slot.Prediction.Clear(); slot.HasCorrection = false;
                    hadPrevious = false;
                }
            }
            if (!slot.Buffer.Push(in e.Snapshot)) continue;
            slot.Clock.Observe(now, time);
            if (slot.Driver != e.Driver)
            {
                slot.Prediction.Clear(); slot.HasCorrection = slot.HasAck = false;
            }
            bool acknowledged = !slot.HasAck || slot.Ack == e.Ack || Sequence8.IsNewer(e.Ack, slot.Ack);
            bool cinematic = item.GetComponent<VostokVehicleComponent>()?.Rotor?.CinematicControlled == true;
            if (cinematic) { slot.Prediction.Clear(); slot.HasCorrection = false; }
            if (!cinematic && e.Driver != 0 && e.Driver == Character.Controlled?.ID && acknowledged &&
                slot.Prediction.SampleHistory(time + slot.Clock.Offset, out VehicleMotionSnapshot predicted))
            {
                slot.PositionCorrection = e.Snapshot.Position - predicted.Position;
                slot.VelocityCorrection = e.Snapshot.Velocity - predicted.Velocity;
                slot.RotationCorrection = MathHelper.WrapAngle(e.Snapshot.Rotation - predicted.Rotation);
                slot.AngularCorrection = e.Snapshot.AngularVelocity - predicted.AngularVelocity;
                slot.HasCorrection = true;
            }
            if (acknowledged) { slot.Ack = e.Ack; slot.HasAck = true; }
            slot.Driver = e.Driver;
            slot.FireSuppressed = (e.Flags & 1) != 0; slot.Burning = (e.Flags & 2) != 0;
            if (item.GetComponent<VostokVehicleComponent>() is { } tracked) tracked.TurretDetached = (e.Flags & 4) != 0;
        }
    }

    internal static bool HasAuthority(Item item)
    {
        if (!active || item == null) return false;
        int index = Map[item.ID] - 1;
        return index >= 0 && Slots[index] is { } slot && ReferenceEquals(slot.Item, item) &&
            (slot.HasAuthority(Timing.TotalTime) || (ReferenceEquals(slot.PoseBody, item.body) &&
                (slot.Source is PoseSource.Motion or PoseSource.AwaitingNativeBaseline ||
                    slot.Source == PoseSource.Native && !slot.NativeLeaseCurrent(Lidgren.Network.NetTime.Now))));
    }

    // Read-only readiness for consumers of the actual item draw pose; never marks a map/XML pose as received.
    internal static bool HasAppliedPose(Item item)
    {
        if (!active || item?.body == null) return false;
        int index = Map[item.ID] - 1;
        if (index < 0 || Slots[index] is not { } slot || !ReferenceEquals(slot.Item, item) ||
            !ReferenceEquals(slot.PoseBody, item.body) || slot.AppliedPoseEpoch == 0 || slot.AppliedPoseEpoch != slot.Epoch)
            return false;
        return slot.Source switch
        {
            PoseSource.Motion => slot.HasAuthority(Timing.TotalTime),
            PoseSource.Native => slot.NativeLeaseCurrent(Lidgren.Network.NetTime.Now),
            _ => false
        };
    }

    internal static void RecordPrediction(Item item)
    {
        if (!active || item?.body == null) return;
        int index = Map[item.ID] - 1;
        if (index < 0 || Slots[index]?.Item != item) return;
        Slot slot = Slots[index];
        VehicleMotionSnapshot pose = new() { Time = Timing.TotalTime, Tick = ++slot.PredictionTick,
            Position = ConvertUnits.ToSimUnits(item.WorldPosition),
            Velocity = item.body.FarseerBody.GetLinearVelocityFromWorldPoint(item.body.FarseerBody.Position) + (item.Submarine?.Velocity ?? Vector2.Zero),
            Rotation = item.body.Rotation, AngularVelocity = item.body.AngularVelocity };
        slot.Prediction.Push(in pose);
    }

    // Called after real native decoding. A controlled item can retain at most one sample;
    // a reordered native sample may arrive before the Reliable marker reply.
    internal static void ObserveNativePosition(Item item, List<PosInfo> nativeBuffer)
    {
        if (!active || item == null || nativeBuffer.Count == 0) return;
        int index = Map[item.ID] - 1;
        if (index < 0 || Slots[index] is not { } slot || !ReferenceEquals(slot.Item, item) ||
            !ReferenceEquals(slot.PoseBody, item.body) || slot.Source == PoseSource.Unclaimed) return;
        PosInfo newest = nativeBuffer[^1];
        nativeBuffer.Clear();
        if (slot.BaselineCurrent && (slot.Source is PoseSource.AwaitingNativeBaseline or PoseSource.Native))
            slot.Baseline.Observe(newest, newest.Timestamp, Lidgren.Network.NetTime.Now);
    }

    private static void ReceiveBaselineReply(ReadOnlySpan<byte> payload)
    {
        if (!active || payload.Length != VehicleNativeBaseline.ReplyBytes) return;
        ushort id = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        ulong echo = BinaryPrimitives.ReadUInt64LittleEndian(payload[6..]);
        uint session = BinaryPrimitives.ReadUInt32LittleEndian(payload[14..]);
        if (VehicleClockProof.IsProbe(id, BinaryPrimitives.ReadUInt32LittleEndian(payload[2..])))
        {
            clockProof.Accept(GameMain.Client?.ClientPeer?.ServerConnection, ModuleHost.RoundGeneration, echo, session);
            return;
        }
        int index = Map[id] - 1;
        if (index < 0 || Slots[index] is not { } slot || slot.Source != PoseSource.AwaitingNativeBaseline ||
            slot.Item is not { Removed: false, body: { Enabled: true } body } || !ReferenceEquals(slot.PoseBody, body) ||
            !slot.BaselineCurrent || BinaryPrimitives.ReadUInt32LittleEndian(payload[2..]) != slot.Epoch) return;
        float marker = BinaryPrimitives.ReadSingleLittleEndian(payload[18..]);
        if (slot.Baseline.AcceptMarker(echo, session, marker, Lidgren.Network.NetTime.Now))
            slot.Order.FenceNative(marker);
    }

    private static void RequestBaseline(Item item, Slot slot, double now)
    {
        if (GameMain.Client?.ClientPeer?.ServerConnection is not { } connection ||
            !ReferenceEquals(connection, slot.MotionPeer) || slot.MotionRound != ModuleHost.RoundGeneration ||
            slot.Epoch == 0 || slot.AppliedPoseEpoch != slot.Epoch || !slot.BaselineRetry.TryStart(now)) return;

        // A retry starts a new causal proof: discard the old marker and any candidate tied to it.
        slot.BaselinePeer = null;
        slot.Baseline = default;
        Span<byte> request = stackalloc byte[VehicleNativeBaseline.RequestBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(request, item.ID);
        BinaryPrimitives.WriteUInt32LittleEndian(request[2..], slot.Epoch);
        ulong ticket = VehicleClockProof.Next(ref nextBaselineTicket);
        BinaryPrimitives.WriteUInt64LittleEndian(request[6..], ticket);
        SendResult sent = VostokNet.TrySendBytesResult(VehicleNativeBaseline.Channel, request, DeliveryMethod.Reliable,
            out uint session, out _, compress: false);
        if (sent == SendResult.Sent && session == 0) sent = SendResult.Faulted;
        slot.BaselineRetry.ReportSend(sent, now);
        if (sent != SendResult.Sent) return;

        slot.BaselinePeer = connection;
        slot.BaselineRound = ModuleHost.RoundGeneration;
        slot.BaselineHandle = slot.Epoch;
        slot.Baseline.Begin(ticket, session, now);
        ProbeClock(connection, slot.BaselineRound, now);
    }

    private static void ProbeClock(NetworkConnection connection, ulong round, double now)
    {
        if (!clockProof.ShouldProbe(connection, round, now)) return;
        // The entire probe is optional, bounded and separate from the real vehicle
        // request. A lost/rate-limited probe may be retried on motion recovery.
        Span<byte> request = stackalloc byte[VehicleNativeBaseline.RequestBytes];
        ulong ticket = VehicleClockProof.Next(ref nextBaselineTicket);
        VehicleClockProof.WriteProbe(request, ticket);
        SendResult sent = VostokNet.TrySendBytesResult(VehicleNativeBaseline.Channel, request, DeliveryMethod.Reliable,
            out uint nonce, out _, compress: false);
        clockProof.Start(connection, round, ticket, sent == SendResult.Sent ? nonce : 0u, now);
    }

    internal static bool UpdatePosition(Item item, float deltaTime, List<PosInfo> nativeBuffer)
    {
        if (!active || item?.body is not { Enabled: true } body || item.Removed || item.ParentInventory != null ||
            GameMain.Client == null) return false;
        int index = Map[item.ID] - 1;
        if (index < 0 || Slots[index]?.Item != item) return false;
        Slot slot = Slots[index]; double now = Timing.TotalTime;
        if (!ReferenceEquals(slot.PoseBody, body))
        {
            if (slot.PoseBody != null)
            {
                // A body instance cannot inherit interpolation history or queued
                // native local coordinates from its predecessor. Keep the server
                // cursor so their delayed motion cannot seed the replacement.
                slot.Buffer.Clear(); slot.Prediction.Clear(); nativeBuffer.Clear();
                slot.Clock = default; slot.HasCorrection = slot.HasAck = false;
                slot.Relocated = true;
            }
            slot.PoseBody = body;
            slot.Source = PoseSource.Unclaimed;
            slot.MotionPeer = slot.BaselinePeer = null;
            slot.Baseline = default;
            slot.AppliedPoseEpoch = 0;
        }
        if (!float.IsFinite(deltaTime) || deltaTime <= 0)
        {
            if (slot.Source == PoseSource.Unclaimed) return false;
            nativeBuffer.Clear();
            return true;
        }
        if (slot.Clock.Silent(now)) { slot.Prediction.Clear(); slot.HasCorrection = false; }
        bool cinematic = item.GetComponent<VostokVehicleComponent>()?.Rotor?.CinematicControlled == true;
        if (cinematic) { slot.Prediction.Clear(); slot.HasCorrection = false; }
        bool local = !cinematic && (
            RotorcraftInputSampler.Flying(item, out _) ||
            slot.Driver == Character.Controlled?.ID && VostokVehicleRiderComponent.TryGetSeat(Character.Controlled,
                out Item vehicle, out int seat) && vehicle == item && seat == 0 &&
                VehicleInputSampler.TrySample(item, VostokVehicleRiderComponent.ControllerForSeat(item, 0), out _, out _));
        if (!slot.HasAuthority(now) || !slot.Buffer.Sample(slot.Clock.Advance(now, local), out VehicleMotionSnapshot sample, slot.Clock.Reckon))
        {
            slot.Prediction.Clear();
            slot.HasCorrection = false;
            return UpdateNativeBaseline(item, body, slot, nativeBuffer, local);
        }

        bool changedOwner = slot.Source != PoseSource.Motion;
        VostokVehicleComponent tracked = item.GetComponent<VostokVehicleComponent>();
        if (local && tracked?.Spec.Wheeled != null)
        {
            tracked.Steering.ReconcileWheeled(sample.Heading, sample.YawRate, sample.SteerAngle, deltaTime, slot.Relocated);
            item.body.Dir = MathF.Cos(tracked.Steering.Heading) < 0 ? -1 : 1;
        }
        else tracked?.Steering.Remote(sample.Heading, sample.YawRate, item, sample.SteerAngle);
        Submarine oldFrame = body.Submarine;
        Vector2 current = body.SimPosition + (oldFrame?.SimPosition ?? Vector2.Zero);
        Vector2 error = sample.Position - current;
        float angleError = MathHelper.WrapAngle(sample.Rotation - item.body.Rotation);
        Vector2 oldWorldVelocity = body.FarseerBody.GetLinearVelocityFromWorldPoint(body.FarseerBody.Position) + (oldFrame?.Velocity ?? Vector2.Zero);
        Vector2 velocityError = sample.Velocity - oldWorldVelocity;
        float angularError = sample.AngularVelocity - item.body.AngularVelocity;
        if (local && slot.HasCorrection)
        {
            error = slot.PositionCorrection; angleError = slot.RotationCorrection;
            velocityError = slot.VelocityCorrection; angularError = slot.AngularCorrection;
        }
        else if (local && slot.Prediction.SampleHistory(slot.Buffer.TryLatest(out VehicleMotionSnapshot latest) ?
            latest.Time + slot.Clock.Offset : double.NaN, out _))
        {
            if (slot.Source == PoseSource.Unclaimed) return false;
            nativeBuffer.Clear();
            if (changedOwner) RebaseDraw(body);
            return true;
        }
        float remoteBlend = 1f - MathF.Exp(-20f * Math.Clamp(deltaTime, 0, .1f));
        float blend = local ? 1f - MathF.Exp(-8f * Math.Clamp(deltaTime, 0, .1f)) : remoteBlend;
        bool snap = slot.Relocated || error.LengthSquared() > 4f || MathF.Abs(angleError) > .5f;
        slot.Relocated = false;
        float applied = snap ? 1 : blend;
        Vector2 world = current + error * applied;
        float rotation = item.body.Rotation + angleError * applied;
        Hull hull = Hull.FindHull(ConvertUnits.ToDisplayUnits(world), item.CurrentHull);
        Submarine frame = hull?.Submarine;
        CommitPose(item, body, world - (frame?.SimPosition ?? Vector2.Zero), rotation, hull, frame, snap || changedOwner);
        slot.Source = PoseSource.Motion;
        slot.MotionPeer = GameMain.Client?.ClientPeer?.ServerConnection;
        slot.MotionRound = ModuleHost.RoundGeneration;
        slot.BaselinePeer = null;
        slot.Baseline = default;
        slot.AppliedPoseEpoch = slot.Epoch;
        nativeBuffer.Clear();
        Vector2 correctedVelocity = oldWorldVelocity + velocityError * applied;
        item.body.AngularVelocity += angularError * applied;
        Vector2 arm = item.body.FarseerBody.WorldCenter - item.body.FarseerBody.Position;
        item.body.LinearVelocity = RigidMotion2D.AtPoint(correctedVelocity - (frame?.Velocity ?? Vector2.Zero), item.body.AngularVelocity, arm);
        if (local && slot.HasCorrection)
        {
            slot.Prediction.Shift(error * applied, velocityError * applied, angleError * applied, angularError * applied);
            slot.PositionCorrection *= 1 - applied; slot.VelocityCorrection *= 1 - applied;
            slot.RotationCorrection *= 1 - applied; slot.AngularCorrection *= 1 - applied;
        }
        return true;
    }

    private static bool UpdateNativeBaseline(Item item, PhysicsBody body, Slot slot, List<PosInfo> nativeBuffer, bool local)
    {
        if (slot.Source == PoseSource.Unclaimed) return false;
        nativeBuffer.Clear();
        if (slot.Source == PoseSource.Motion)
        {
            slot.Source = PoseSource.AwaitingNativeBaseline;
            slot.BaselineRetry.BeginHandoff(slot.MotionRound);
        }
        double now = Lidgren.Network.NetTime.Now;
        if (slot.Source == PoseSource.Native && !slot.NativeLeaseCurrent(now))
        {
            // A native silence gap revokes the old causal proof. Even a queued newest packet
            // cannot revive control until it passes a new server marker for this transition.
            slot.Source = PoseSource.AwaitingNativeBaseline;
            slot.BaselinePeer = null;
            slot.Baseline = default;
            slot.BaselineRetry.BeginHandoff(slot.MotionRound);
        }
        if (!slot.BaselineCurrent || !slot.Baseline.TryTake(now, out var sample))
        {
            if (slot.Source == PoseSource.AwaitingNativeBaseline)
            {
                RequestBaseline(item, slot, now);
                if (!local)
                {
                    body.LinearVelocity = Vector2.Zero;
                    body.AngularVelocity = 0f;
                }
            }
            return true;
        }

        // Apply exactly one decoded native sample through the stock physics timestamp cursor.
        nativeBuffer.Add(sample);
        float rotation, angularVelocity;
        Vector2 position, velocity;
        try { body.CorrectPosition(nativeBuffer, out position, out velocity, out rotation, out angularVelocity); }
        finally { nativeBuffer.Clear(); }

        Vector2 displayPosition = ConvertUnits.ToDisplayUnits(position);
        Hull hull = null;
        Submarine frame = null;
        if (Level.Loaded != null && Level.IsPositionAboveLevel(displayPosition))
        {
            hull = Hull.FindHull(displayPosition, item.CurrentHull, useWorldCoordinates: false);
            frame = hull?.Submarine ?? Submarine.FindContainingInLocalCoordinates(displayPosition, inflate: 0f);
        }
        if (frame == null)
        {
            hull = Hull.FindHull(displayPosition, item.CurrentHull);
            frame = hull?.Submarine;
            if (frame != null)
            {
                position -= frame.SimPosition;
                velocity -= frame.Velocity;
            }
        }
        CommitPose(item, body, position, rotation, hull, frame, slot.Source != PoseSource.Native);
        body.LinearVelocity = velocity;
        body.AngularVelocity = angularVelocity;
        slot.Source = PoseSource.Native;
        slot.Baseline.Applied(now);
        slot.Order.FenceNative(sample.Timestamp);
        slot.AppliedPoseEpoch = slot.Epoch;
        return true;
    }

    private static void CommitPose(Item item, PhysicsBody body, Vector2 localPosition, float rotation,
        Hull hull, Submarine frame, bool resetDraw)
    {
        bool frameChanged = !ReferenceEquals(body.Submarine, frame) || !ReferenceEquals(item.Submarine, frame);
        bool rebase = frameChanged || resetDraw;
        item.SetTransform(localPosition, rotation, findNewHull: false, setPrevTransform: rebase);
        item.CurrentHull = hull;
        item.Submarine = frame;
        body.Submarine = frame;
        item.IsActive = true;
        if (rebase) RebaseDraw(body);
        if (frameChanged)
        {
            foreach (Item contained in item.ContainedItems)
            {
                if (contained != null) contained.Submarine = frame;
            }
        }
    }

    private static void RebaseDraw(PhysicsBody body)
    {
        // Native draw interpolation also has residual offsets from MoveToTargetPosition.
        // Rebasing a frame/owner must clear those offsets and pair previous/current transforms.
        body.TargetPosition = null;
        body.TargetRotation = null;
        body.UpdateDrawPosition(interpolate: false);
    }
#endif
}
