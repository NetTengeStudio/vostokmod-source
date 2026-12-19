using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;
using Vostok.Core;
using Vostok.Net;
using Vostok.Weather.Snow;
using Vector2 = Microsoft.Xna.Framework.Vector2;

namespace Vostok.Weather;

internal readonly record struct SnowLanding(Vec2 Position, Vec2 Normal, float Radius, float Strength, uint Seed);

public sealed partial class SnowFlights
{
    internal SnowJournal Journal;
    internal enum FragmentStage : byte { Grains, Slab, BrokenSlab, Clod, Crushed }

    internal struct Flight
    {
        internal Vec2 Position, Velocity;
        internal SnowPayload Payload;
        internal float Width, Aspect, Angle, Spin, CrackStress, CrackDamage;
        internal uint Serial;
        internal FragmentStage Fragment;
        internal bool Resting, AwaitingDeposit, Conservative;
        // Client presentation only. Never journaled, deposited or counted as world mass.
        internal bool Preview;
        internal float PreviewAge;
    }

    private struct Contact { internal ulong Source, Stamp; internal Vec2 Normal; internal bool Bound; }

    public const int Capacity = 256;
    internal const int ImpactCapacity = 24;
    private const float MergeReach = .28f, MergeReachSq = MergeReach * MergeReach, MergeSpeedSq = .95f * .95f, InvMergeCol = 1f / (2f * MergeReach);
    private const float SphereRadiusFactor = 3f / (4f * MathF.PI);
    private const double FineFlightVolume = .0015, MergeVolume = .003;
    private const int MaximumReleasedPortions = 12, SpillLimit = Capacity - MaximumReleasedPortions * 2, DriftLimit = SpillLimit - 8;

    private readonly Flight[] flights = new Flight[Capacity];
    // Owned transfer grains beyond the fixed wire/presentation slots. They use
    // the same sweep, gravity and deposition, but never block donor release.
    private readonly List<Flight> transferOverflow = new();
    internal int TransferCapacity => transferOverflow.Capacity;
    internal int TransferCount => transferOverflow.Count;
    internal Func<double> OtherOwnedTransit { get; set; }
    internal void ReserveTransferCapacity(int supports) =>
        transferOverflow.EnsureCapacity(checked(supports + Capacity));
    private readonly int[] slots = new int[Capacity], positions = new int[Capacity];
    private readonly Vec2[] posError = new Vec2[Capacity];
    private readonly float[] angError = new float[Capacity];
    private readonly double[] lastImpactAt = new double[Capacity];
    private readonly bool[] streamSeen = new bool[Capacity];
    private readonly SnowLanding[] impacts = new SnowLanding[ImpactCapacity];
    private readonly SnowLanding[] clientImpacts = new SnowLanding[ImpactCapacity];
    private readonly Contact[] contacts = new Contact[Capacity];
    private readonly Dictionary<ulong, int> rests = new(Capacity);
    private readonly Dictionary<int, int> moving = new(Capacity);
    private readonly int[] flightColumns = new int[Capacity], previousFlight = new int[Capacity], nextFlight = new int[Capacity];
    private int nextSlot, impactCount, carriedImpacts, clientImpactCount;
    private uint serial, lastStreamSeq;
    private long lastStreamMs;
    private readonly long[] replicaSeenMs = new long[Capacity];
    // Covers several full rotations of the partial flight stream.
    private const long ReplicaFlightTimeoutMs = 2000;

    internal event Action<int> Changed;
    public int Count { get; private set; }
    internal int Resting { get; private set; }
    internal float RenderLead { get; private set; }
    internal bool CanAcceptDrift => Count < DriftLimit;
    internal bool CanAcceptSpill => Count < SpillLimit;
    internal long Landings { get; private set; }
    public double Exported { get; private set; }
    internal void RecordExport(double mass) { if (mass > 0 && double.IsFinite(mass)) Exported += mass; }
    internal uint Revision { get; private set; }
    internal uint Presentation { get; private set; }
    internal ReadOnlySpan<int> Active => slots.AsSpan(0, Count);
    internal ReadOnlySpan<SnowLanding> Impacts => impacts.AsSpan(0, impactCount);
    internal ReadOnlySpan<SnowLanding> ClientImpacts => clientImpacts.AsSpan(0, clientImpactCount);
    internal void ClearClientImpacts() => clientImpactCount = 0;

    public SnowFlights() => Array.Fill(positions, -1);

    public double Mass
    {
        get
        {
            double r = 0;
            foreach (int slot in Active) if (!flights[slot].Preview) r += flights[slot].Payload.Mass;
            foreach (var transfer in transferOverflow) r += transfer.Payload.Mass;
            return r + (OtherOwnedTransit?.Invoke() ?? 0d);
        }
    }

    internal ref readonly Flight At(int id) => ref flights[id];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetRenderLead(float seconds) => RenderLead = Math.Clamp(seconds, 0f, .033f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Vec2 Position(int id) => flights[id].Position + posError[id];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Vec2 PositionAt(int id, float leadSeconds)
    {
        if (flights[id].Resting || leadSeconds <= 0f) return flights[id].Position + posError[id];
        float dt = Math.Clamp(leadSeconds, 0f, .033f);
        return flights[id].Position + posError[id] + flights[id].Velocity * dt;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float Angle(int id) => flights[id].Angle + angError[id];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float AngleAt(int id, float leadSeconds)
    {
        if (flights[id].Resting || leadSeconds <= 0f) return flights[id].Angle + angError[id];
        float dt = Math.Clamp(leadSeconds, 0f, .033f);
        return flights[id].Angle + angError[id] + flights[id].Spin * dt;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vec2 HalfExtents(in Flight flight)
    {
        float vol = MathF.Max(1e-7f, (float)flight.Payload.Volume);
        float aspect = Math.Clamp(flight.Aspect > 0.01f ? flight.Aspect : 1.0f, 0.25f, 4.0f);
        float w = MathF.Sqrt(MathF.Max(1e-8f, vol * aspect));
        return new(w * .5f, vol / (2f * w));
    }

    internal void Present(float seconds)
    {
        float elapsed = Math.Clamp(seconds, 0f, .1f);
        if (elapsed <= 0f || Count == 0) return;
        float decay = MathF.Exp(-elapsed * (1f / .055f));
        bool changed = false;
        for (int i = 0; i < Count; i++)
        {
            int slot = slots[i];
            Vec2 pe = posError[slot];
            float ae = angError[slot];
            if (pe.LengthSquared() <= 1e-8f && MathF.Abs(ae) <= 1e-4f)
            {
                if (pe != default || ae != 0f) { posError[slot] = default; angError[slot] = 0f; changed = true; }
                continue;
            }
            posError[slot] = pe * decay;
            angError[slot] = ae * decay;
            changed = true;
        }
        if (changed) Presentation++;
    }

    internal void Replace(int id, in Flight flight, bool interpolate = false)
    {
        if (interpolate && lastStreamMs != 0 && Environment.TickCount64 - lastStreamMs < 400)
        {
            int oldSlot = positions[id];
            bool nextActive = flight.Payload.Mass > 0;
            if (oldSlot >= 0 && !flights[id].Resting && (!nextActive || !flight.Resting)) return;
            if (oldSlot < 0 && nextActive && !flight.Resting) return;
        }
        ReplaceCore(id, in flight, interpolate);
    }

    private void ReplaceCore(int id, in Flight flight, bool interpolate)
    {
        int old = positions[id];
        bool active = flight.Payload.Mass > 0;
        if (old < 0 && !active) return;
        bool resting = active && flight.Resting, wasResting = old >= 0 && flights[id].Resting;
        if (resting != wasResting) Resting += resting ? 1 : -1;
        bool indexed = old >= 0 && !wasResting, movingNow = active && !resting;
        int col = movingNow ? FlightColumn(flight.Position.X) : 0;
        if (indexed && (!movingNow || flightColumns[id] != col)) RemoveMoving(id);
        if (movingNow && (!indexed || flightColumns[id] != col)) InsertMoving(id, col);
        if (!resting && contacts[id].Bound) { rests.Remove(contacts[id].Source); contacts[id] = default; }
        if (old < 0) { positions[id] = Count; slots[Count++] = id; }
        else if (!active) { int last = slots[--Count]; slots[old] = last; positions[last] = old; positions[id] = -1; }
        bool same = interpolate && old >= 0 && active && flights[id].Serial == flight.Serial && (flights[id].Position - flight.Position).LengthSquared() < 9f;
        posError[id] = same ? (flights[id].Position + posError[id]) - flight.Position : default;
        angError[id] = same ? (flights[id].Angle + angError[id]) - flight.Angle : 0f;
        if (!active || old < 0 || flights[id].Serial != flight.Serial) { lastImpactAt[id] = 0; }
        flights[id] = active ? flight : default;
        Revision++;
        Changed?.Invoke(id);
    }

    // A predicted hit retires the sprite only. The next complete server
    // snapshot transfers ownership to a deck (or corrects the trajectory).
    private bool authoritativeStream;
    private readonly Flight[] streamItems = new Flight[Capacity];
    private readonly int[] streamSlots = new int[Capacity];

    // A replica may be inspected or checkpointed during a local throw.
    // The ephemeral fragments have no payload ownership on either peer.
    private ushort OwnedCount
    {
        get
        {
            ushort count = 0;
            foreach (int slot in Active) if (!flights[slot].Preview) count++;
            return count;
        }
    }

    internal void WriteStream(WireWriter writer, uint sequence)
    {
        writer.U32(sequence);
        writer.U16(OwnedCount);
        foreach (int slot in Active)
        {
            ref readonly Flight f = ref flights[slot];
            if (f.Preview) continue;
            writer.U8((byte)slot);
            writer.U32(f.Serial);
            writer.U8((byte)((byte)f.Fragment | (f.Resting ? 128 : 0)));
            writer.F32(f.Position.X); writer.F32(f.Position.Y);
            writer.F32(f.Velocity.X); writer.F32(f.Velocity.Y);
            writer.F32(f.Angle); writer.F32(f.Spin);
            writer.F32(f.Width); writer.F32(f.Aspect);
            WeatherWire.Double(writer, f.Payload.Mass);
            WeatherWire.Double(writer, f.Payload.Volume);
            writer.U8((byte)Math.Clamp(f.Payload.Stain * 255f, 0, 255));
        }
    }

    internal bool ReadStream(ref WireReader reader, float lag)
    {
        uint seq = reader.U32();
        int n = reader.U16();
        if (reader.Failed || n > Capacity || (lastStreamSeq != 0 && unchecked((int)(seq - lastStreamSeq)) <= 0))
            return false;
        Array.Clear(streamSeen);
        for (int i = 0; i < n; ++i)
        {
            int id = reader.U8();
            if (streamSeen[id]) return false;
            streamSeen[id] = true;
            streamSlots[i] = id;
            uint serial = reader.U32();
            byte flags = reader.U8();
            var f = new Flight
            {
                Serial = serial, Resting = (flags & 128) != 0, Fragment = (FragmentStage)(flags & 127),
                Position = new(reader.F32(), reader.F32()), Velocity = new(reader.F32(), reader.F32()),
                Angle = reader.F32(), Spin = reader.F32(), Width = reader.F32(), Aspect = reader.F32(),
                Payload = new SnowPayload { Mass = WeatherWire.Double(ref reader), Volume = WeatherWire.Double(ref reader), Stain = reader.U8() / 255f }
            };
            if (reader.Failed || f.Fragment > FragmentStage.Crushed || f.Payload.Mass <= 0 || f.Payload.Volume <= 0 ||
                !double.IsFinite(f.Payload.Mass + f.Payload.Volume) || f.Width <= 0 || f.Aspect <= 0 ||
                !float.IsFinite(f.Position.X + f.Position.Y + f.Velocity.X + f.Velocity.Y + f.Angle + f.Spin + f.Width + f.Aspect))
                return false;
            streamItems[i] = f;
        }
        authoritativeStream = true;
        ApplyStream(seq, lag, streamSlots.AsSpan(0, n), streamItems.AsSpan(0, n), true);
        return true;
    }

    internal void ApplyStream(uint sequence, float lagSeconds, ReadOnlySpan<int> incomingSlots, ReadOnlySpan<Flight> incoming, bool complete)
    {
        if (lastStreamSeq != 0 && unchecked((int)(sequence - lastStreamSeq)) <= 0) return;
        lastStreamSeq = sequence;
        lastStreamMs = Environment.TickCount64;
        float lag = Math.Clamp(lagSeconds, 0f, .12f);
        if (complete) Array.Clear(streamSeen, 0, Capacity);
        for (int i = 0; i < incoming.Length; i++)
        {
            int slot = incomingSlots[i];
            if ((uint)slot >= Capacity) continue;
            if (complete) streamSeen[slot] = true;
            replicaSeenMs[slot] = lastStreamMs;
            Flight pred = incoming[i];
            if (!pred.Resting && lag > 0f)
            {
                pred.Position += pred.Velocity * lag + new Vec2(0f, -.5f * SnowMaterial.Gravity * lag * lag);
                pred.Velocity += new Vec2(0f, -SnowMaterial.Gravity * lag);
                pred.Angle += pred.Spin * lag;
            }
            ReplaceCore(slot, in pred, interpolate: true);
        }
        if (complete)
        {
            for (int i = Count - 1; i >= 0; i--)
            {
                int slot = slots[i];
                if ((authoritativeStream || !flights[slot].Resting) && !streamSeen[slot]) ReplaceCore(slot, default, interpolate: false);
            }
        }
    }

    public void Clear()
    {
        transferOverflow.Clear();
        while (Count != 0) ReplaceCore(slots[Count - 1], default, false);
        Exported = 0; nextSlot = impactCount = carriedImpacts = clientImpactCount = 0;
        authoritativeStream = false; lastStreamSeq = 0; lastStreamMs = 0; RenderLead = 0f;
        Array.Clear(replicaSeenMs);
    }

    // Reserve from the opposite end of the replica pool to avoid competing
    // with the server cursor. Preview fragments run the same drag and swept
    // collision path as received fragments, without touching authoritative snow.
    internal bool PreviewThrow(Vec2 origin, Vec2 velocity, float spin, float aspect, bool clod,
        uint seed, in SnowPayload part)
    {
        if (Journal != null || part.Mass <= 0 || !double.IsFinite(part.Volume + part.Mass) ||
            !float.IsFinite(origin.X + origin.Y + velocity.X + velocity.Y)) return false;
        for (int slot = Capacity - 1; slot >= 0; slot--)
        {
            if (positions[slot] >= 0) continue;
            var fragment = new Flight {
                Preview = true, Serial = seed, Position = origin, Velocity = velocity, Width = VostokSnowShovel.BladeSpan,
                Angle = clod ? MathF.Atan2(velocity.Y,velocity.X) : 0f, Spin = clod ? spin : 0f,
                Aspect = clod ? aspect : 1f, Payload = part,
                Fragment = clod ? FragmentStage.Clod : FragmentStage.Grains
            };
            replicaSeenMs[slot] = Environment.TickCount64;
            ReplaceCore(slot, in fragment, false);
            return true;
        }
        return false;
    }

    private int MatchPreview(in Flight incoming)
    {
        if (incoming.Resting || incoming.Width != VostokSnowShovel.BladeSpan) return -1;
        float best = .85f * .85f;
        int match = -1;
        foreach (int slot in Active)
        {
            ref readonly Flight f = ref flights[slot];
            if (!f.Preview || f.Fragment != incoming.Fragment) continue;
            float cost = (f.Position - incoming.Position).LengthSquared() +
                .025f * (f.Velocity - incoming.Velocity).LengthSquared();
            if (cost < best) { best = cost; match = slot; }
        }
        return match;
    }

    internal void AdoptFrom(SnowFlights source, bool smooth, float lagSeconds)
    {
        if (source == null) return;
        serial = source.serial;
        nextSlot = source.nextSlot;
        Exported = source.Exported;
        transferOverflow.Clear();
        transferOverflow.AddRange(source.transferOverflow);
        authoritativeStream = true;
        long now = Environment.TickCount64;
        float lag = smooth ? Math.Clamp(lagSeconds, 0f, .25f) : 0f;
        Array.Clear(streamSeen, 0, Capacity);
        ReadOnlySpan<int> active = source.Active;
        for (int i = 0; i < active.Length; i++)
        {
            int slot = active[i];
            if ((uint)slot >= Capacity) continue;
            streamSeen[slot] = true;
            replicaSeenMs[slot] = now;
            Flight next = source.flights[slot];
            bool alreadyLandedLocally = smooth && positions[slot] >= 0 && !flights[slot].Preview &&
                                        flights[slot].Serial == next.Serial &&
                                        flights[slot].AwaitingDeposit && !next.Resting;
            if (alreadyLandedLocally)
            {
                next.AwaitingDeposit = true;
                ReplaceCore(slot, in next, interpolate: false);
                continue;
            }
            if (!next.Resting && lag > 0f)
            {
                next.Position += next.Velocity * lag + new Vec2(0f, -.5f * SnowMaterial.Gravity * lag * lag);
                next.Velocity += new Vec2(0f, -SnowMaterial.Gravity * lag);
                if (next.Fragment != 0) next.Angle += next.Spin * lag;
            }
            int match = smooth && (positions[slot] < 0 || flights[slot].Preview || flights[slot].Serial != next.Serial)
                ? MatchPreview(in next) : -1;
            if (match >= 0)
            {
                Vec2 displayed = Position(match);
                float angle = Angle(match);
                ReplaceCore(match, default, false);
                ReplaceCore(slot, in next, false);
                posError[slot] = displayed - next.Position;
                angError[slot] = MathF.IEEERemainder(angle - next.Angle, MathF.Tau);
            }
            else ReplaceCore(slot, in next, interpolate: smooth);
        }
        for (int i = Count - 1; i >= 0; i--)
        {
            int slot = slots[i];
            if (!streamSeen[slot] && !(smooth && flights[slot].Preview))
                ReplaceCore(slot, default, interpolate: false);
        }
    }

    public bool Launch(Vec2 origin, Vec2 velocity, ref SnowPayload load, float width = 1f)
    {
        using var entry = Journal?.Capture(SnowOp.Launch,origin,width,0,[velocity.X,velocity.Y,width,0,1,load.Stain],load.Mass,load.Volume);
        if (!float.IsFinite(origin.X + origin.Y + velocity.X + velocity.Y + width + load.Stain) || width <= 0f || width > 100f ||
            !double.IsFinite(load.Mass + load.Volume) || load.Mass < 0 || load.Volume < 0)
            throw new ArgumentException("Invalid airborne snow");
        if (load.Mass <= 0 || load.Volume <= 0) return false;
        int merge = -1, firstPos = Count;
        for (int col = FlightColumn(origin.X - MergeReach), end = FlightColumn(origin.X + MergeReach); col <= end; col++)
        {
            if (!moving.TryGetValue(col, out int head)) continue;
            for (int id = head; id >= 0; id = nextFlight[id])
            {
                ref readonly Flight cand = ref flights[id];
                if (positions[id] >= firstPos || cand.Conservative || cand.Fragment != 0 || cand.Width != width || cand.Payload.Volume + load.Volume > MergeVolume ||
                    (cand.Position - origin).LengthSquared() > MergeReachSq || (cand.Velocity - velocity).LengthSquared() > MergeSpeedSq) continue;
                merge = id; firstPos = positions[id];
            }
        }
        if (merge >= 0)
        {
            Flight f = flights[merge];
            float ratio = (float)(load.Mass / (f.Payload.Mass + load.Mass));
            f.Position = Vec2.Lerp(f.Position, origin, ratio);
            f.Velocity = Vec2.Lerp(f.Velocity, velocity, ratio);
            f.Payload.Add(load); load = default;
            Replace(merge, f);
            return true;
        }
        if (!Insert(new Flight { Position = origin, Velocity = velocity, Width = width, Aspect = 1f, Payload = load })) return false;
        load = default;
        return true;
    }

    internal bool LaunchClod(Vec2 origin, Vec2 velocity, float spin, float aspect, ref SnowPayload load, float width = 1f)
    {
        using var entry = Journal?.Capture(SnowOp.Clod,origin,width,0,[velocity.X,velocity.Y,width,spin,aspect,load.Stain],load.Mass,load.Volume);
        if (!float.IsFinite(origin.X + origin.Y + velocity.X + velocity.Y + spin + aspect + width + load.Stain) ||
            width <= 0f || width > 100f || !double.IsFinite(load.Mass + load.Volume) || load.Mass < 0 || load.Volume < 0)
            throw new ArgumentException("Invalid airborne snow");
        if (load.Mass <= 0 || load.Volume <= 0) return false;
        if (!Insert(new Flight
        {
            Position = origin,
            Velocity = velocity,
            Width = width,
            Fragment = FragmentStage.Clod,
            Angle = MathF.Atan2(velocity.Y, velocity.X),
            Spin = spin,
            Aspect = Math.Clamp(aspect, .25f, 3.5f),
            Payload = load
        })) return false;
        load = default;
        return true;
    }

    internal bool LaunchSlab(Vec2 origin, Vec2 velocity, float spin, ref SnowPayload load, float width = 1f)
    {
        if (!float.IsFinite(origin.X + origin.Y + velocity.X + velocity.Y + spin + width + load.Stain) ||
            width <= 0f || width > 100f || !double.IsFinite(load.Mass + load.Volume) || load.Mass < 0 || load.Volume < 0)
            return false;
        if (load.Mass <= 0 || load.Volume <= 0) return false;
        if (!Insert(new Flight
        {
            Position = origin,
            Velocity = velocity,
            Width = width,
            Fragment = FragmentStage.Slab,
            Angle = MathF.Atan2(velocity.Y, velocity.X),
            Spin = spin,
            Aspect = 2.4f,
            Payload = load
        })) return false;
        load = default;
        return true;
    }

    internal bool LaunchTransfer(Vec2 origin, Vec2 velocity, ref SnowPayload load, float width)
    {
        if (!(load.Mass > 0) || !(load.Volume > 0)) return false;
        if (!double.IsFinite(load.Mass + load.Volume) ||
            !float.IsFinite(origin.X + origin.Y + velocity.X + velocity.Y + load.Stain) ||
            !float.IsFinite(width) || !(width > 0))
            throw new ArgumentException("Nonfinite owned snow transfer.");
        var flight = new Flight { Conservative = true, Position = origin, Velocity = velocity,
            Payload = load, Width = width, Aspect = 1f };
        if (CanAcceptSpill)
        {
            if (!Insert(flight)) return false;
        }
        else
        {
            if (transferOverflow.Count == TransferCapacity) return false;
            if (++serial == 0) serial++;
            flight.Serial = serial;
            transferOverflow.Add(flight);
        }
        load = default;
        return true;
    }

    // Tyre ejection has its own pending owner. Unlike a lost static support it
    // can remain loaded on the tyre when the fixed flight pool rejects it.
    internal bool LaunchTyre(Vec2 origin, Vec2 velocity, float spin, bool clod, ref SnowPayload load, float width)
    {
        if (!(load.Mass > 0) || !(load.Volume > 0)) return false;
        if (!double.IsFinite(load.Mass + load.Volume) ||
            !float.IsFinite(origin.X + origin.Y + velocity.X + velocity.Y + load.Stain + spin) ||
            !float.IsFinite(width) || !(width > 0))
            throw new ArgumentException("Nonfinite tyre snow transfer.");
        var flight = new Flight { Conservative = true, Position = origin, Velocity = velocity,
            Payload = load, Width = width, Aspect = clod ? 1.2f : 1f,
            Angle = clod ? MathF.Atan2(velocity.Y,velocity.X) : 0f, Spin = spin,
            Fragment = clod ? FragmentStage.Clod : FragmentStage.Grains };
        if (!Insert(flight)) return false;
        load = default;
        return true;
    }

    internal void CopyFrom(SnowFlights previous, Vec2 offset)
    {
        Clear();
        if (previous == null) return;
        // Rebase/remesh may have fewer receivers; size the retained transfer
        // storage before publishing the replacement field.
        transferOverflow.EnsureCapacity(previous.TransferCount);
        serial = previous.serial;
        foreach (var source in previous.transferOverflow)
        {
            var pending = source;
            pending.Position += offset;
            transferOverflow.Add(pending);
        }
        for (int i = 0; i < previous.Count; i++)
        {
            int src = previous.slots[i];
            Flight f = previous.flights[src];
            if (f.Preview || f.Payload.Mass <= 0) continue;
            f.Position += offset;
            f.Resting = false;
            Insert(f);
        }
    }

    private bool Insert(Flight flight)
    {
        if (Count == Capacity) return false;
        while (positions[nextSlot] >= 0) nextSlot = (nextSlot + 1) & (Capacity - 1);
        if (++serial == 0) serial++;
        flight.Serial = serial;
        Replace(nextSlot, flight);
        nextSlot = (nextSlot + 1) & (Capacity - 1);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FlightColumn(float x) => (int)MathF.Floor(x * InvMergeCol);

    private void RemoveMoving(int id)
    {
        int before = previousFlight[id], after = nextFlight[id], col = flightColumns[id];
        if (before >= 0) nextFlight[before] = after;
        else if (after >= 0) moving[col] = after;
        else moving.Remove(col);
        if (after >= 0) previousFlight[after] = before;
    }

    private void InsertMoving(int id, int col)
    {
        int head = moving.TryGetValue(col, out int first) ? first : -1;
        flightColumns[id] = col; nextFlight[id] = head; previousFlight[id] = -1;
        if (head >= 0) previousFlight[head] = id;
        moving[col] = id;
    }

    internal void Step(SnowField snow, in WeatherState weather, float dt)
    {
        if (snow == null) throw new ArgumentNullException(nameof(snow));
        if (!float.IsFinite(dt) || dt <= 0f || dt > 1f) throw new ArgumentOutOfRangeException(nameof(dt));
        if (carriedImpacts == 0) impactCount = 0;
        carriedImpacts = 0;
        if (Count == 0 && transferOverflow.Count == 0) return;
        int steps = Math.Max(1, (int)MathF.Ceiling(dt * 60f));
        float f = dt / steps, air = weather.Pressure * 100f / (287.05f * (weather.Temperature + 273.15f));
        for (int step = 0; step < steps; step++)
        {
            for (int i = Count - 1; i >= 0; i--)
            {
                int id = slots[i];
                Integrate(id, snow, weather, air, f, overflow: false);
            }
            // Descending iteration plus swap-remove is deterministic and does
            // not re-step a moved element from the already-visited suffix.
            for (int i = transferOverflow.Count - 1; i >= 0; i--)
                Integrate(i, snow, weather, air, f, overflow: true);
        }
    }

    internal void StepClient(SnowField snow, in WeatherState weather, float dt)
    {
        clientImpactCount = 0;
        if (snow == null || Count == 0 || dt <= 0f || !float.IsFinite(dt) || dt > 1f) return;
        long now = Environment.TickCount64;
        for (int i = Count - 1; i >= 0; i--)
        {
            int slot = slots[i];
            // The local arc ages in physics time. Pauses or a stalled renderer
            // cannot expire it in mid-air. Network silence uses wall time only
            // for objects actually received on the legacy unreliable stream.
            ref Flight f = ref flights[slot];
            bool expired = f.Preview ? (f.PreviewAge += dt) > ReplicaFlightTimeoutMs * .001f :
                !authoritativeStream && now - replicaSeenMs[slot] > ReplicaFlightTimeoutMs;
            if (expired) ReplaceCore(slot, default, interpolate: false);
        }
        float step = MathF.Min(dt, .05f);
        float air = weather.Pressure * 100f / (287.05f * (weather.Temperature + 273.15f));
        WeatherGeometry geometry = snow.Grid.Geometry;
        bool moved = false;
        for (int i = Count - 1; i >= 0; i--)
        {
            int id = slots[i];
            ref Flight flight = ref flights[id];
            if (flight.AwaitingDeposit || flight.Resting || flight.Payload.Mass <= 0) continue;
            float radius = MathF.Cbrt((float)(flight.Payload.Volume * flight.Width * SphereRadiusFactor));
            int airCell = snow.Grid.Index(flight.Position.X, flight.Position.Y);
            float transmission = airCell < 0 ? 1f : snow.Grid.ExposureAt(flight.Position.X, flight.Position.Y);
            Vec2 wind = weather.Wind * transmission + (snow.ExternalWind?.Invoke(flight.Position) ?? default);
            float drag = .4f * air * MathF.PI * radius * radius * (flight.Velocity - wind).Length() / MathF.Max(.001f, (float)flight.Payload.Mass * flight.Width);
            Vec2 velocity = (flight.Velocity + (wind * drag - new Vec2(0f, SnowMaterial.Gravity)) * step) / (1f + drag * step);
            Vec2 start = flight.Position, end = start + (flight.Velocity + velocity) * (.5f * step);
            if (flight.Fragment != 0) flight.Angle += step * flight.Spin;
            if (geometry.FlightImpact(start, end, out float limit, out Vec2 face, out _))
            {
                bool steepRoof = flight.Fragment != 0 && MathF.Abs(face.X) > face.Y * 0.45f;
                if (!steepRoof)
                {
                    Vec2 hitPt = Vec2.Lerp(start, end, limit);
                    RecordClientLanding(hitPt, face, in flight, MathF.Max(0f, -Vec2.Dot(velocity, face)));
                    if (authoritativeStream && !flight.Preview) flight.AwaitingDeposit = true;
                    else ReplaceCore(id, default, interpolate: false);
                    moved = true;
                    continue;
                }
                end = start + (end - start) * limit + face * .004f;
                velocity = (velocity - face * MathF.Min(0f, Vec2.Dot(velocity, face))) * MathF.Exp(-step * 6f);
            }
            if (snow.MayHitCover(start, end))
            {
                int hit = snow.FlightCover(end, includePrediction: true);
                if (hit >= 0)
                {
                    float top = snow.TopAt(hit, end.X, includePrediction: true);
                    if (end.Y <= top + 0.008f)
                    {
                        ref readonly var nd = ref snow.Topology.Nodes[hit];
                        Vec2 n = new(nd.NormalX, nd.NormalY);
                        RecordClientLanding(new Vec2(end.X, top), n, in flight, MathF.Max(0f, -Vec2.Dot(velocity, n)));
                        if (authoritativeStream && !flight.Preview) flight.AwaitingDeposit = true;
                        else ReplaceCore(id, default, interpolate: false);
                        moved = true;
                        continue;
                    }
                }
            }
            if (flight.Position != end || flight.Velocity != velocity)
            {
                flight.Position = end;
                flight.Velocity = velocity;
                moved = true;
            }
        }
        if (moved) Presentation++;
    }

    private void RecordClientLanding(Vec2 point, Vec2 normal, in Flight flight, float speed)
    {
        if (clientImpactCount >= clientImpacts.Length || speed < .55f || normal.Y < .22f) return;
        float density = flight.Payload.Density;
        float strength = Math.Clamp(MathF.Sqrt((float)flight.Payload.Mass) * speed * .09f * Math.Clamp((480f - density) * (1f / 360f), 0f, 1f), 0f, 1f);
        if (strength < .03f) return;
        float rad = Math.Clamp(.06f + MathF.Cbrt((float)flight.Payload.Mass / MathF.Max(50f, density)) * (.46f + .08f * speed), .08f, .65f);
        clientImpacts[clientImpactCount++] = new SnowLanding(point, normal, rad, strength, flight.Serial);
    }

    internal void TranslateOutsideStation(SnowTopology topology, Vec2 movement)
    {
        if (movement == default) return;
        for (int i = 0; i < Count; i++)
        {
            int id = slots[i];
            ref Contact c = ref contacts[id];
            if (c.Bound && (uint)c.Source < (uint)topology.Nodes.Length && topology.Nodes[(int)c.Source].StationOwned) continue;
            Flight f = flights[id]; f.Position += movement; c.Stamp = 0; Replace(id, f);
        }
        for (int i = 0; i < transferOverflow.Count; i++)
        {
            Flight f = transferOverflow[i]; f.Position += movement; transferOverflow[i] = f;
        }
    }

    private void StoreIntegrated(int id, in Flight flight, bool overflow)
    {
        if (!overflow) { Replace(id, flight); return; }
        if (flight.Payload.Mass > 0)
        {
            transferOverflow[id] = flight;
            return;
        }
        int last = transferOverflow.Count - 1;
        transferOverflow[id] = transferOverflow[last];
        transferOverflow.RemoveAt(last);
    }

    private void Integrate(int id, SnowField snow, in WeatherState weather, float air, float dt, bool overflow)
    {
        Flight flight = overflow ? transferOverflow[id] : flights[id];
        Flight original = flight;
        if (flight.Resting) { RecheckContact(id, snow, ref flight); return; }
        float radius = MathF.Cbrt((float)(flight.Payload.Volume * flight.Width * SphereRadiusFactor));
        int airCell = snow.Grid.Index(flight.Position.X, flight.Position.Y);
        float transmission = airCell < 0 ? 1f : snow.Grid.ExposureAt(flight.Position.X, flight.Position.Y);
        Vec2 wind = weather.Wind * transmission + (snow.ExternalWind?.Invoke(flight.Position) ?? default);
        float drag = .4f * air * MathF.PI * radius * radius * (flight.Velocity - wind).Length() / MathF.Max(.001f, (float)flight.Payload.Mass * flight.Width);
        Vec2 velocity = (flight.Velocity + (wind * drag - new Vec2(0f, SnowMaterial.Gravity)) * dt) / (1f + drag * dt);
        Vec2 start = flight.Position, end = start + (flight.Velocity + velocity) * (.5f * dt);
        WeatherGeometry geometry = snow.Grid.Geometry;
        float lower = 0f;
        if (flight.Fragment != 0)
        {
            flight.Angle += dt * flight.Spin;
            Vec2 ext = HalfExtents(flight);
            (float sa, float ca) = MathF.SinCos(flight.Angle);
            lower = MathF.Min(.38f, .76f * (MathF.Abs(sa) * ext.X + MathF.Abs(ca) * ext.Y));
            start = new(start.X, start.Y - lower); end = new(end.X, end.Y - lower);
        }
        bool solid = geometry.FlightImpact(start, end, out float limit, out Vec2 face, out float stair);
        if (velocity.Y < -.35f && limit > 0f)
        {
            Vec2 stop = Vec2.Lerp(start, end, limit);
            var charHit = snow.CharacterFallHit?.Invoke(start, stop) ?? default;
            bool onStair = stair < limit && (!charHit.Hit || Vec2.Lerp(start, end, stair).Y > charHit.Point.Y);
            if ((onStair && flight.Fragment is not (FragmentStage.Grains or FragmentStage.Crushed)) || (!onStair && charHit.Hit))
            {
                Vec2 point = onStair ? Vec2.Lerp(start, end, stair) : charHit.Point;
                float side = !onStair && MathF.Abs(charHit.Normal.X) > .15f ? MathF.Sign(charHit.Normal.X) : ((flight.Serial & 1u) == 0 ? 1f : -1f);
                RecordSpray(point, new Vec2(side * .4f, .9f), .14f, Math.Clamp(-velocity.Y * .18f, .12f, .55f), flight.Serial);
                if (flight.Fragment != FragmentStage.Grains)
                {
                    ShedOnImpact(ref flight, snow, point, Vec2.UnitY, Vec2.UnitX, side, -velocity.Y);
                    flight.Fragment = FragmentStage.Crushed;
                }
                velocity = new Vec2(velocity.X * .5f + side * .65f, MathF.Max(velocity.Y * .55f, -1.6f));
                end = point + new Vec2(side * .01f, -.012f);
                solid = geometry.FlightImpact(start, end, out limit, out face, out _);
            }
        }
        if (solid && limit == 0f && !geometry.SnowSegmentClear(start, start) && geometry.EscapeSnowSolid(start, face, out Vec2 clear))
        {
            end += clear - start; start = clear;
            geometry.FlightImpact(start, end, out limit, out face, out _);
        }
        if (Sweep(snow, start, end, limit, face, out Vec2 impact, out Vec2 normal, out int support))
        {
            if (support >= 0)
            {
                float impactSpeed = MathF.Max(0f, -Vec2.Dot(velocity, normal));
                Vec2 tangent = new(normal.Y, -normal.X);
                float sliding = Vec2.Dot(velocity, tangent), density = flight.Payload.Density;
                if (impactSpeed > .3f)
                {
                    var lump = new SnowNode { Mass = (float)flight.Payload.Mass, Volume = (float)flight.Payload.Volume };
                    float span = 2f * HalfExtents(flight).X;
                    float thickness = lump.Volume / span;
                    SnowMaterial.Compact(ref lump, span, .5f * density * impactSpeed * impactSpeed,
                        thickness, .5f * span, thickness / impactSpeed);
                    flight.Payload.Volume = lump.Volume;
                }
                float decel = SnowMaterial.Gravity * MathF.Max(.14f, SnowMaterial.ReposeTangent * normal.Y + MathF.Sign(sliding) * tangent.Y);
                float runout = MathF.Abs(sliding) > 0.01f ? Math.Clamp(sliding * MathF.Abs(sliding) * tangent.X / (2f * decel), -2f, 2f) : 0f;
                // Only genuine roof slabs hitting a genuinely steep roof (>~24 deg) slide downhill off eaves;
                // small clods & loose snow on flat/walkable snow NEVER slide or roll — they embed immediately!
                bool steepSlide = flight.Fragment is FragmentStage.Slab or FragmentStage.BrokenSlab &&
                                  MathF.Abs(normal.X) > normal.Y * 0.34f;
                if (steepSlide)
                {
                    if (snow.TryLeaveLip(support, impact, normal, MathF.Abs(velocity.X) > 0.1f ? velocity.X : -MathF.Sign(normal.X), out Vec2 eaveOut, out float eaveDir))
                    {
                        flight.Position = new(eaveOut.X, eaveOut.Y + lower);
                        flight.Velocity = new(eaveDir * MathF.Max(0.85f, MathF.Abs(velocity.X)), MathF.Min(-0.35f, velocity.Y));
                        StoreIntegrated(id, flight, overflow);
                        return;
                    }
                    // Slide smoothly downhill along the roof tangent under reduced basal friction
                    Vec2 downSlope = tangent.Y <= 0f ? tangent : -tangent;
                    float slideSpd = MathF.Max(0.75f, Vec2.Dot(velocity, downSlope));
                    float accelAlong = SnowMaterial.Gravity * MathF.Max(0.08f, -downSlope.Y - 0.24f * normal.Y);
                    Vec2 slideVel = downSlope * MathF.Min(9.5f, slideSpd + accelAlong * dt);
                    end = impact + normal * (lower + 0.012f) + downSlope * (slideVel.Length() * dt * 0.5f);
                    flight.Position = end;
                    flight.Velocity = slideVel;
                    flight.Angle = MathF.Atan2(downSlope.Y, downSlope.X);
                    flight.Spin = MathF.CopySign(MathF.Min(3.5f, slideSpd * 0.4f), -downSlope.X);
                    StoreIntegrated(id, flight, overflow);
                    return;
                }
                if (flight.Fragment is FragmentStage.Slab or FragmentStage.BrokenSlab or FragmentStage.Clod && normal.Y > .22f)
                    ShedOnImpact(ref flight, snow, impact, normal, tangent, sliding, impactSpeed);
                double before = flight.Payload.Mass;
                if (flight.Payload.Mass > 0)
                {
                    float spread = Math.Clamp(radius * 2f, .16f, 2f);
                    if (flight.Fragment == 0 && density < 180f)
                    {
                        // Loose grains rebound along the surface in a fan after impact.
                        spread = MathF.Max(spread, .43f + .16f * MathF.Min(5f, MathF.Abs(sliding)));
                    }
                    snow.DepositPayload(impact, spread, ref flight.Payload, support, runout);
                }
                double deposited = before - flight.Payload.Mass;
                if (deposited > 0) Landings++;
                if (flight.Fragment == 0 && deposited > .045 && impactSpeed > .6f && density < 480f && normal.Y > .22f)
                    Spray(impact, normal, deposited, impactSpeed, density, flight.Serial);
                if (flight.Payload.Mass <= 0) { StoreIntegrated(id, default, overflow); return; }
                if (snow.TryLeaveLip(support, impact, normal, velocity.X, out Vec2 outlet, out float dir))
                {
                    flight.Position = new(outlet.X, outlet.Y + lower);
                    flight.Velocity = new(dir * MathF.Max(.28f, MathF.Abs(velocity.X)), MathF.Min(0f, velocity.Y));
                    StoreIntegrated(id, flight, overflow); return;
                }
                if (!flight.Conservative && flight.Fragment == FragmentStage.Grains && flight.Payload.Volume < .008)
                { Exported += flight.Payload.Mass; StoreIntegrated(id, default, overflow); return; }
                if (!overflow && MathF.Abs(sliding) <= .28f && MathF.Abs(normal.X) <= normal.Y * SnowMaterial.ReposeTangent)
                { Rest(id, snow, support, impact, normal, ref flight); return; }
            }
            end = impact + normal * .004f;
            velocity = (velocity - normal * MathF.Min(0f, Vec2.Dot(velocity, normal))) * MathF.Exp(-dt * 5f);
        }
        end = new(end.X, end.Y + lower);
        if (!snow.Grid.Bounds.Contains(end.X, end.Y)) { Exported += flight.Payload.Mass; StoreIntegrated(id, default, overflow); return; }
        if (flight.Position == end && flight.Velocity == velocity && flight.Payload.Mass == original.Payload.Mass && flight.Payload.Volume == original.Payload.Volume) return;
        flight.Position = end; flight.Velocity = velocity;
        if (flight.Fragment is FragmentStage.Slab or FragmentStage.BrokenSlab) FractureInAir(ref flight, geometry, dt, air, wind);
        StoreIntegrated(id, flight, overflow);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Strength(in SnowPayload load) => SnowMaterial.Cohesion(load.Density);

    private void FractureInAir(ref Flight flight, WeatherGeometry geometry, float seconds, float air, Vec2 wind)
    {
        if (flight.Payload.Volume < .003 || Count == Capacity) return;
        Vec2 size = HalfExtents(flight);
        float span = MathF.Max(size.X, size.Y), density = flight.Payload.Density;
        float strength = MathF.Max(8f, Strength(flight.Payload));
        float stress = flight.CrackStress + .5f * (density * flight.Spin * flight.Spin * span * span + air * (flight.Velocity - wind).LengthSquared());
        float waveSpeed = MathF.Sqrt(900000f / density), traversal = 2f * span / waveSpeed;
        flight.CrackStress *= MathF.Exp(-seconds / MathF.Max(.025f, traversal));
        flight.CrackDamage += MathF.Max(0f, 1f - strength / MathF.Max(stress, 1f)) * seconds / MathF.Max(.016f, traversal);
        if (flight.CrackDamage < 1f) return;

        bool horiz = size.X > size.Y;
        (float sa, float ca) = MathF.SinCos(flight.Angle + (horiz ? 0f : MathF.PI * .5f));
        Vec2 axis = new(ca, sa);
        float extent = horiz ? size.X : size.Y, share = .35f + .30f * WeatherNoise.Unit(flight.Serial * 747796405u), keep = 1f - share;
        Vec2 first = flight.Position - axis * (extent * share), second = flight.Position + axis * (extent * keep);
        if (!geometry.SnowSegmentClear(first, second)) return;

        SnowPayload remaining = flight.Payload, removed = remaining.TakeVolume(remaining.Volume * share);
        float recoil = MathF.Min(.8f, stress / (density * waveSpeed)), spin = recoil * 3f / MathF.Max(.025f, extent * share);
        Vec2 separating = axis * recoil + new Vec2(-sa, ca) * (flight.Spin * extent);
        FragmentStage gen = flight.Fragment == FragmentStage.Slab ? FragmentStage.BrokenSlab : FragmentStage.Clod;
        if (!Insert(new Flight
        {
            Position = second,
            Velocity = flight.Velocity + separating * keep,
            Payload = removed,
            Width = flight.Width,
            Fragment = gen,
            Angle = flight.Angle,
            Spin = flight.Spin + spin,
            Aspect = SplitAspect(flight.Aspect, share, horiz),
            Conservative = flight.Conservative
        })) return;

        flight.Position = first; flight.Velocity -= separating * share; flight.Payload = remaining;
        flight.Aspect = SplitAspect(flight.Aspect, keep, horiz); flight.Spin -= spin * share / keep;
        flight.Fragment = gen; flight.CrackStress = flight.CrackDamage = 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SplitAspect(float aspect, float fraction, bool horizontal) => Math.Clamp(horizontal ? aspect * fraction : aspect / fraction, .14f, 4f);

    private void ShedOnImpact(ref Flight flight, SnowField snow, Vec2 point, Vec2 normal, Vec2 tangent, float slide, float speed)
    {
        float density = flight.Payload.Density, traction = .5f * density * speed * speed;
        float resistance = SnowMaterial.YieldPressure(density) * .12f + Strength(flight.Payload);
        bool chip = flight.Fragment == FragmentStage.Clod && speed > .65f;
        if (!chip && (traction <= resistance || flight.Payload.Volume < .007)) return;
        if (chip) resistance = MathF.Min(resistance, traction * .45f);
        // Always emit fine impact powder/crumb spray instead of rubbery bouncing balls
        Spray(point, normal, flight.Payload.Mass, speed, MathF.Min(density, 380f), flight.Serial);
        if (Count == Capacity || flight.Payload.Volume < .0002) return;
        SnowPayload remaining = flight.Payload;
        SnowPayload chips = remaining.TakeVolume(remaining.Volume * (.22 * (1.0 - resistance / traction)));
        float scatter = MathF.CopySign(.22f + speed * .09f, MathF.Abs(slide) > .07f ? slide : flight.Spin == 0f ? 1f : flight.Spin);
        Vec2 origin = point + normal * (MathF.Sqrt((float)chips.Volume) * .35f + .016f) + tangent * Math.Clamp(scatter * .04f, -.08f, .08f);
        if (!snow.Grid.Geometry.SnowSegmentClear(point + normal * .003f, origin)) return;
        if (Insert(new Flight
        {
            Position = origin,
            Velocity = normal * MathF.Min(speed * .08f, 0.35f) + tangent * scatter,
            Width = flight.Width,
            Fragment = FragmentStage.Crushed,
            Payload = chips,
            Aspect = 1.15f,
            Angle = MathF.Atan2(tangent.Y, tangent.X),
            Spin = scatter * 4f,
            Conservative = flight.Conservative
        })) { flight.Payload = remaining; flight.Fragment = FragmentStage.Crushed; }
    }

    private void Rest(int id, SnowField snow, int support, Vec2 point, Vec2 normal, ref Flight flight)
    {
        ulong source = (ulong)(uint)support;
        if (rests.TryGetValue(source, out int other))
        {
            Flight settled = flights[other];
            settled.Width = MathF.Max(settled.Width, flight.Width);
            settled.Conservative |= flight.Conservative;
            settled.Payload.Add(flight.Payload);
            Replace(other, settled); Replace(id, default);
            return;
        }
        flight.Resting = true; flight.Position = point + normal * .004f; flight.Velocity = default; flight.Spin = 0f;
        contacts[id] = new Contact { Bound = true, Source = source, Stamp = snow.SurfaceStamp(point.X - 2f, point.X + 2f), Normal = normal };
        rests.Add(source, id);
        Replace(id, flight);
    }

    private void RecheckContact(int id, SnowField snow, ref Flight flight)
    {
        ref Contact c = ref contacts[id];
        ulong stamp = snow.SurfaceStamp(flight.Position.X - 2f, flight.Position.X + 2f);
        if (c.Stamp == stamp && c.Bound) return;
        int support = (int)c.Source;
        if (!c.Bound || (uint)support >= (uint)snow.Count || !snow.Supported(support))
        { flight.Resting = false; Replace(id, flight); return; }
        ref readonly SnowTopologyNode g = ref snow.Topology.Nodes[support];
        if (flight.Position.X < g.LeftX - .05f || flight.Position.X > g.RightX + .05f) { flight.Resting = false; Replace(id, flight); return; }
        Vec2 pt = new(Math.Clamp(flight.Position.X, g.LeftX, g.RightX), MathF.Max(flight.Position.Y, snow.TopAt(support, flight.Position.X)));
        float radius = MathF.Cbrt((float)(flight.Payload.Volume * flight.Width * SphereRadiusFactor));
        bool deposited = snow.DepositPayload(pt, Math.Clamp(radius * 2f, .16f, 2f), ref flight.Payload, support);
        if (flight.Payload.Mass <= 0) { Replace(id, default); return; }
        if (snow.TryLeaveLip(support, pt, c.Normal, 0f, out Vec2 outlet, out float dir))
        { flight.Resting = false; flight.Position = outlet; flight.Velocity = new(dir * .28f, 0f); Replace(id, flight); return; }
        c.Stamp = snow.SurfaceStamp(flight.Position.X - 2f, flight.Position.X + 2f);
        if (deposited) Replace(id, flight);
    }

    internal void EmitSpray(Vec2 point, Vec2 normal, float radius, float strength, uint seed)
    {
        if (!float.IsFinite(point.X + point.Y + normal.X + normal.Y + radius + strength) || strength < .025f) return;
        float len = normal.Length();
        if (len <= 1e-4f) return;
        normal /= len;
        if (normal.Y < .25f) normal = Vec2.Normalize(new(normal.X, .25f));
        radius = Math.Clamp(radius, .06f, .75f); strength = Math.Clamp(strength, .025f, 1f);
        if (carriedImpacts == 0) impactCount = 0;
        RecordSpray(point, normal, radius, strength, seed);
        carriedImpacts = impactCount;
    }

    private void Spray(Vec2 point, Vec2 normal, double mass, float speed, float density, uint seed)
    {
        float strength = Math.Clamp(MathF.Sqrt((float)mass) * speed * .09f * Math.Clamp((480f - density) * (1f / 360f), 0f, 1f), 0f, 1f);
        if (strength < .025f) return;
        RecordSpray(point, normal, Math.Clamp(.06f + MathF.Cbrt((float)mass / density) * (.46f + .08f * speed), .08f, .65f), strength, seed);
    }

    private void RecordSpray(Vec2 point, Vec2 normal, float radius, float strength, uint seed)
    {
        int weakest = 0;
        for (int i = 0; i < impactCount; i++)
        {
            ref SnowLanding old = ref impacts[i];
            if ((old.Position - point).LengthSquared() < .0225f && Vec2.Dot(old.Normal, normal) > .9f)
            {
                impacts[i] = new(Vec2.Lerp(old.Position, point, strength / (old.Strength + strength)), normal, MathF.Max(old.Radius, radius), MathF.Min(1f, old.Strength + strength), old.Seed);
                return;
            }
            if (old.Strength < impacts[weakest].Strength) weakest = i;
        }
        if (impactCount < impacts.Length) weakest = impactCount++;
        else if (impacts[weakest].Strength >= strength) return;
        impacts[weakest] = new(point, normal, radius, strength, seed);
    }

    private static bool Sweep(SnowField snow, Vec2 start, Vec2 end, float limit, Vec2 face, out Vec2 impact, out Vec2 normal, out int support)
    {
        Vec2 delta = end - start;
        impact = start + delta * limit; normal = face; support = -1;
        if (limit == 0f) return true;
        if (!snow.MayHitCover(start, impact))
        {
            if (limit >= 1f) return false;
            if (normal.Y > .22f) support = snow.FindGround(impact, .04f, .12f);
            return true;
        }
        int buried = snow.FlightCover(start);
        if (buried >= 0)
        {
            float top = snow.TopAt(buried, start.X);
            float slope = snow.Topology.Nodes[buried].Slope;
            if (start.Y + .001f < top) { impact = new(start.X, top); normal = Vec2.Normalize(new(-slope, 1f)); support = buried; return true; }
        }
        float length = delta.Length();
        int steps = Math.Clamp((int)MathF.Ceiling(length * limit * 25f), 1, 128);
        float invSteps = limit / steps, before = 0f;
        for (int i = 1; i <= steps; i++)
        {
            float after = i * invSteps;
            int hit = snow.FlightCover(start + delta * after);
            if (hit < 0) { before = after; continue; }
            for (int it = 0; it < 10 && length * (after - before) > .0005f; it++)
            {
                float mid = (before + after) * .5f;
                int next = snow.FlightCover(start + delta * mid);
                if (next < 0) before = mid; else { after = mid; hit = next; }
            }
            impact = start + delta * after;
            float top = snow.TopAt(hit, impact.X);
            float slope = snow.Topology.Nodes[hit].Slope;
            support = hit;
            normal = MathF.Abs(top - impact.Y) > .010f && before > 0f && MathF.Abs(delta.X) > 1e-5f ? new(-MathF.Sign(delta.X), 0f) : Vec2.Normalize(new(-slope, 1f));
            return true;
        }
        if (limit >= 1f) return false;
        if (normal.Y > .22f) support = snow.FindGround(impact, .04f, .12f);
        return true;
    }
}
