using System;
using System.Collections.Generic;
using System.IO;
using Vostok.Core;
using Vostok.Net;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    private float[] detachedAperture;
    private FallingSource[] gateEscrow;
    private Dictionary<int, SnowPayload> windCarry;

    private struct FallingSource
    {
        internal Vec2 Origin;
        internal SnowPayload Payload;
    }

    private void InitializeTransport()
    {
        if (gateChains.Length > 0)
        {
            detachedAperture = new float[Count];
            gateEscrow = new FallingSource[Count];
        }
        // Keys address a physically adjacent cell and a direction. The storage
        // is reserved for all such keys; no resize is permitted on the tick.
        windCarry = new Dictionary<int, SnowPayload>(checked(2 * Count));
        Flights.OtherOwnedTransit = OwnedEscrowMass;
    }

    private void ClearTransport()
    {
        if (detachedAperture != null) Array.Clear(detachedAperture);
        if (gateEscrow != null) Array.Clear(gateEscrow);
        windCarry?.Clear();
    }

    private void StepHorizontalGateDetach(float dt)
    {
        if (!(dt > 0f) || detachedAperture == null) return;
        WeatherGeometry geo = Grid.Geometry;
        foreach (int c in gateChains)
        {
            ref readonly var chain = ref Topology.Chains[c];
            for (int i = chain.NodeStart, stop = i + chain.NodeCount; i < stop; i++)
            {
                ref readonly var node = ref Topology.Nodes[i];
                if (!node.IsGate) continue;
                ref FallingSource waiting = ref gateEscrow[i];
                if (waiting.Payload.Mass > 0)
                    Flights.LaunchTransfer(waiting.Origin, new Vec2(0, -.42f), ref waiting.Payload, node.Width);

                float wasExposed = detachedAperture[i];
                float exposed = geo.ExposedWidth(node.Shape, node.X, node.Width, out float centroid);
                detachedAperture[i] = exposed;
                // A scheduled wind parcel is addressed to the cell centre.
                // If that part of the gate has lost support, its parcel owns
                // a physical fall even when both neighbouring lips are open.
                // Check on every gravity tick: weather can feed this key
                // after the initial aperture change.
                if (exposed > 0f && !Supported(i) && windCarry.Count > 0)
                {
                    windCarry.Remove(WindKey(i, -1), out var wind);
                    if (windCarry.Remove(WindKey(i, 1), out var rightWind)) wind.Add(rightWind);
                    QueueGateFall(i, new Vec2(node.X, node.GroundY + .02f), ref wind);
                }
                float newlyExposed = exposed - wasExposed;
                if (!(newlyExposed > 0f)) continue;
                double available = Mass(i);
                float supportBefore = node.Width - wasExposed;
                if (!(available > 0d) || !(supportBefore > 0f)) continue;
                float remaining = node.Width - exposed;
                double share = remaining <= 1e-6f ? 1d : Math.Clamp((double)newlyExposed / supportBefore, 0d, 1d);
                double volume = NodeVolume(i);
                if (!(volume > 0d) || !(share > 0d)) continue;
                var load = new SnowPayload { Mass = available * share, Volume = volume * share, Stain = Stain[i] };
                float outward = (geo.GateFlags(node.Shape) & 4) != 0 ? -1f : 1f;
                var origin = new Vec2(centroid - outward * wasExposed * .5f, node.GroundY + .02f);
                QueueGateFall(i, origin, ref load);
                float keep = (float)(1 - share);
                Withdraw(i, HBack[i] * keep, HTread[i] * keep, available * share);
                if (keep == 0f) ActiveCompaction[i] = Crust[i] = Stain[i] = 0f;
                MarkDirty(i, isContact: true, queueSlump: true);
            }
        }
    }

    private void QueueGateFall(int node, Vec2 origin, ref SnowPayload load)
    {
        if (!(load.Mass > 0d) ||
            Flights.LaunchTransfer(origin, new Vec2(0f, -.42f), ref load, Topology.Nodes[node].Width)) return;
        // The only remaining owner is this bounded gate-source escrow. The
        // next gravity tick retries it even if no further aperture opens.
        ref var waiting = ref gateEscrow[node];
        if (waiting.Payload.Mass <= 0d) waiting.Origin = origin;
        waiting.Payload.Add(load);
        load = default;
    }

    // This is inventory already removed from a previous physical donor. A
    // renderer page, scheduler cut, or temporarily full wall is not an outlet.
    internal double DetachedTransportMass => OwnedEscrowMass();

    private double OwnedEscrowMass()
    {
        double total = 0;
        if (gateEscrow != null)
            foreach (var item in gateEscrow) total += item.Payload.Mass;
        if (windCarry != null)
            foreach (var pair in windCarry) total += pair.Value.Mass;
        return total;
    }

    private static int WindKey(int node, int direction) => 2 * node + (direction > 0 ? 1 : 0);

    private bool HasWind(int start, int first, int count, int direction)
    {
        if (windCarry is not { Count: > 0 }) return false;
        int offset = direction > 0 ? 1 : 0;
        foreach (int key in windCarry.Keys)
            if ((key & 1) == offset && (uint)((key >> 1) - start - first) < (uint)count) return true;
        return false;
    }

    private void HoldWind(int node, int direction, float volume, double mass, double stainMass)
    {
        if (!(mass > 0d)) return;
        if ((uint)node >= (uint)Count || !double.IsFinite(mass + volume + stainMass))
            throw new InvalidOperationException("Wind parcel has no physical continuation.");
        // Preserve at least the minimum representable bulk volume through a
        // floating point cancellation; a subtotal must never disappear.
        double bulk = volume > 0f ? volume : mass / SnowMaterial.MaxDensity;
        int key = WindKey(node, direction);
        var parcel = new SnowPayload { Mass = mass, Volume = bulk, Stain = (float)Math.Clamp(stainMass / mass, 0d, 1d) };
        if (windCarry.TryGetValue(key, out SnowPayload pending)) parcel.Add(pending);
        windCarry[key] = parcel;
    }

    private void TakeWind(int node, int direction, ref float volume, ref double mass, ref double stainMass)
    {
        if (!windCarry.Remove(WindKey(node, direction), out SnowPayload parcel)) return;
        volume += (float)parcel.Volume;
        mass += parcel.Mass;
        stainMass += parcel.Mass * parcel.Stain;
    }

    private void CopyTransportFrom(SnowField old, Vec2 offset, bool identical)
    {
        if (identical)
        {
            if (detachedAperture != null && old.detachedAperture != null)
            {
                Array.Copy(old.detachedAperture, detachedAperture, Count);
                Array.Copy(old.gateEscrow, gateEscrow, Count);
            }
            foreach (var pair in old.windCarry) windCarry.Add(pair.Key, pair.Value);
            return;
        }
        // A rebuilt, same-ID gate still starts from its previous swept extent.
        if (detachedAperture != null && old.detachedAperture != null)
        {
            var openings = new Dictionary<(ulong,int), float>();
            for (int i = 0; i < old.Grid.Gates; i++)
            {
                WeatherGeometry prior = old.Grid.Geometry;
                int shape = old.Grid.GateShape(i);
                openings[(prior.SnowSurfaceId(shape), prior.SnowOwner(shape))] = prior.GateOpenFraction(shape);
            }
            for (int i = 0; i < Count; i++)
            {
                ref readonly var n = ref Topology.Nodes[i];
                if (!n.IsGate) continue;
                WeatherGeometry geometry = Topology.Grid.Geometry;
                if (!openings.TryGetValue((geometry.SnowSurfaceId(n.Shape), geometry.SnowOwner(n.Shape)), out float open)) continue;
                detachedAperture[i] = geometry.ExposedWidth(n.Shape, n.X, n.Width, open, out _);
            }
        }
        // Rebase changed physical address spaces by resuming suspended loads
        // from their actual previous location, never by borrowing a new floor.
        foreach (var pair in old.windCarry)
        {
            ref readonly var n = ref old.Topology.Nodes[pair.Key >> 1];
            var d = n.StationOwned ? default : offset;
            var point = new Vec2(n.X+d.X,n.GroundY+old.Depth(pair.Key>>1)+.018f+d.Y);
            ReleaseRemesh(point, pair.Value.Mass, pair.Value.Volume, pair.Value.Stain, n.Width);
        }
        if (old.gateEscrow == null) return;
        for (int i = 0; i < old.Count; i++)
        {
            var wait = old.gateEscrow[i];
            if (wait.Payload.Mass <= 0d) continue;
            ref readonly var n = ref old.Topology.Nodes[i];
            ReleaseRemesh(wait.Origin + (n.StationOwned ? default : offset),
                wait.Payload.Mass, wait.Payload.Volume, wait.Payload.Stain, n.Width);
        }
    }

    // Both fields address the same proven support intervals; a display adopt
    // copies the booked state without running transport or reusing its inputs.
    private void AdoptTransportDisplay(SnowField confirmed)
    {
        ClearTransport();
        CopyTransportFrom(confirmed, default, identical: true);
    }

    private static void SavePayload(WireWriter w, in SnowPayload p)
    {
        WeatherWire.Double(w, p.Mass);
        WeatherWire.Double(w, p.Volume);
        w.F32(p.Stain);
    }

    private static SnowPayload ReadTransportPayload(ref WireReader r)
    {
        var p = new SnowPayload { Mass = WeatherWire.Double(ref r), Volume = WeatherWire.Double(ref r), Stain = r.F32() };
        if (!(p.Mass > 0d) || !(p.Volume > 0d) || !double.IsFinite(p.Mass + p.Volume) ||
            !float.IsFinite(p.Stain) || p.Stain < 0f || p.Stain > 1f || r.Failed) throw new InvalidDataException();
        return p;
    }

    private void SaveTransportExact(WireWriter w)
    {
        int n = 0;
        if (detachedAperture != null)
            for (int i = 0; i < Count; i++) if (detachedAperture[i] > 0f || gateEscrow[i].Payload.Mass > 0d) n++;
        w.Var((uint)n);
        if (n > 0)
            for (int i = 0; i < Count; i++)
            {
                float aperture = detachedAperture[i];
                ref readonly var hold = ref gateEscrow[i];
                if (aperture <= 0f && hold.Payload.Mass <= 0d) continue;
                w.Var((uint)i);
                w.F32(aperture);
                w.Bool(hold.Payload.Mass > 0d);
                if (hold.Payload.Mass <= 0d) continue;
                w.F32(hold.Origin.X); w.F32(hold.Origin.Y);
                SavePayload(w, in hold.Payload);
            }
        w.Var((uint)windCarry.Count);
        if (windCarry.Count > 0)
            for (int key = 0; key < Count * 2; key++)
            {
                if (!windCarry.TryGetValue(key, out var parcel)) continue;
                w.Var((uint)key);
                SavePayload(w, in parcel);
            }
    }

    private void LoadTransportExact(ref WireReader r)
    {
        ClearTransport();
        int n = r.Count(detachedAperture != null ? Count : 0), last = -1;
        for (int a = 0; a < n; a++)
        {
            int i = r.Count(Count-1);
            float aperture = r.F32();
            if (r.Failed || i <= last || !Topology.Nodes[i].IsGate || !float.IsFinite(aperture) ||
                aperture < 0 || aperture > Topology.Nodes[i].Width) throw new InvalidDataException();
            last = i;
            detachedAperture[i] = aperture;
            if (!r.Bool()) continue;
            var point = new Vec2(r.F32(),r.F32());
            if (!float.IsFinite(point.X+point.Y)) throw new InvalidDataException();
            gateEscrow[i] = new FallingSource { Origin = point, Payload = ReadTransportPayload(ref r) };
        }
        n = r.Count(checked(2 * Count));
        last = -1;
        for (int a = 0; a < n; a++)
        {
            int key = r.Count(checked(Count*2-1));
            if (r.Failed || key <= last) throw new InvalidDataException();
            last = key;
            windCarry.Add(key, ReadTransportPayload(ref r));
        }
    }
}
