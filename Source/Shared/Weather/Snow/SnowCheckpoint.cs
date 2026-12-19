using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Vostok.Core;
using Vostok.Net;

namespace Vostok.Weather.Snow
{
    // Bit-preserving state for the real solver. Each array is written as a
    // separate column. No object layout, pointers, padding or render state.
    public sealed partial class SnowField
    {
        private WeatherGrid replayGrid;
        internal void IsolateDoors() => replayGrid=new WeatherGrid(Topology.Grid);
        internal void ReplayDoor(int gate,float fraction,byte flags)
        {
            if(replayGrid==null || !float.IsFinite(fraction) || fraction<0 || fraction>1 || flags>15)
                throw new InvalidDataException();
            replayGrid.SetGate(gate,fraction,(flags&1)!=0,(flags&2)!=0,(flags&4)!=0);
        }
        internal int Pages => SnowFieldReplication.CountFor(Count)+1; // 0 = global solver + transfers
        internal byte[] CapturePage(int page, bool committedFormat = false)
        {
            var writer = new WireWriter(2560);
            CapturePage(page, writer, committedFormat);
            return writer.Span.ToArray();
        }

        internal void CapturePage(int page, WireWriter w, bool committedFormat = false)
        {
            w.Clear();
            if(page==0)
            {
                w.U32(Revision);
                if (committedFormat)
                {
                    Flights.SaveExact(w, committedFormat: true);
                    SaveTransportExact(w);
                    return;
                }
                WeatherWire.Double(w,weatherClock);
                w.U32((uint)weatherCursor); w.U32((uint)weatherNodeOffset);
                w.F32(gravityClock); w.F32(avalancheClock); w.F32(snowWetness); w.Bool(saltationWasActive);
                w.F32(Grid.Penetration);
                w.Var((uint)slumpQueue.Count);
                foreach(int i in slumpQueue) w.Var((uint)i);
                Flights.SaveExact(w);
                w.Var((uint)Grid.Gates);
                for(int gate=0;gate<Grid.Gates;gate++)
                {
                    int shape=Grid.GateShape(gate);
                    w.F32(Grid.Geometry.GateOpenFraction(shape));
                    w.U8(Grid.Geometry.GateFlags(shape));
                }
            }
            else
            {
                int start=(page-1)*32,n=Math.Min(32,Count-start);
                void Save<T>(T[] a) where T:unmanaged => w.Raw(MemoryMarshal.AsBytes(a.AsSpan(start,n)));
                Save(HBack); Save(HTread); Save(Density); Save(ActiveCompaction); Save(Crust); Save(Stain);
                Save(PowderMass); Save(CompactedMass); Save(MeltFilm); Save(HFront);
                if (!committedFormat)
                {
                    Save(pressedTread); Save(vehicleFrontCut); Save(weatherVisitedAt); Save(pendingSnowfall); Save(pendingRefill);
                }
                else Save(vehicleFrontCut); // Coupled rim input for native gate-mask refresh on the reader.
                Save(FrontMask);
            }
        }

        private static void ReadColumn<T>(ref WireReader r,T[] a,int start,int n) where T:unmanaged
        {
            var bytes=MemoryMarshal.AsBytes(a.AsSpan(start,n));
            var source=r.Raw(bytes.Length);
            if(r.Failed) throw new InvalidDataException();
            source.CopyTo(bytes);
        }

        internal void RestorePage(int page,ReadOnlySpan<byte> raw,bool committedFormat = false)
        {
            if((uint)page>=(uint)Pages) throw new InvalidDataException();
            var r=new WireReader(raw);
            if(page==0)
            {
                Revision=r.U32();
                if (committedFormat)
                {
                    Flights.LoadExact(ref r, committedFormat: true);
                    LoadTransportExact(ref r);
                    if (r.Failed || !r.End) throw new InvalidDataException("Snow flight page length");
                    return;
                }
                ClearTransport();
                weatherClock=WeatherWire.Double(ref r);
                weatherCursor=(int)r.U32(); weatherNodeOffset=(int)r.U32();
                gravityClock=r.F32(); avalancheClock=r.F32(); snowWetness=r.F32(); saltationWasActive=r.Bool();
                float pen=r.F32();
                if(!float.IsFinite(pen) || pen<=0f) throw new InvalidDataException();
                if(replayGrid!=null && pen!=replayGrid.Penetration)
                {
                    replayGrid.SetPenetration(pen>3f ? .6f : 6f);
                    replayGrid.SetPenetration(pen);
                }
                if((uint)weatherCursor>=(uint)Math.Max(1,Topology.Chains.Length) || (uint)weatherNodeOffset>(uint)Count)
                    throw new InvalidDataException();
                slumpQueue.Clear(); nextSlumpQueue.Clear(); Array.Clear(slumpQueued);
                int count=r.Count(Count);
                for(int k=0;k<count;k++)
                {
                    int i=r.Count(Count-1);
                    if(r.Failed || slumpQueued[i]) throw new InvalidDataException();
                    slumpQueued[i]=true; slumpQueue.Add(i);
                }
                Flights.LoadExact(ref r);
                if(r.Count(Grid.Gates)!=Grid.Gates) throw new InvalidDataException();
                for(int gate=0;gate<Grid.Gates;gate++)
                {
                    float fraction=r.F32(); byte flags=r.U8();
                    if(replayGrid!=null) ReplayDoor(gate,fraction,flags);
                }
                replayGrid?.RefreshGates();
            }
            else
            {
                int start=(page-1)*32,n=Math.Min(32,Count-start);
                ReadColumn(ref r,HBack,start,n); ReadColumn(ref r,HTread,start,n);
                ReadColumn(ref r,Density,start,n); ReadColumn(ref r,ActiveCompaction,start,n);
                ReadColumn(ref r,Crust,start,n); ReadColumn(ref r,Stain,start,n);
                ReadColumn(ref r,PowderMass,start,n); ReadColumn(ref r,CompactedMass,start,n);
                ReadColumn(ref r,MeltFilm,start,n); ReadColumn(ref r,HFront,start,n);
                if (!committedFormat)
                {
                    ReadColumn(ref r,pressedTread,start,n); ReadColumn(ref r,vehicleFrontCut,start,n);
                    ReadColumn(ref r,weatherVisitedAt,start,n); ReadColumn(ref r,pendingSnowfall,start,n); ReadColumn(ref r,pendingRefill,start,n);
                }
                else ReadColumn(ref r,vehicleFrontCut,start,n);
                ReadColumn(ref r,FrontMask,start,n);
                for(int i=start;i<start+n;i++)
                {
                    if(!double.IsFinite(HBack[i]+HTread[i]+PowderMass[i]+CompactedMass[i]) ||
                        PowderMass[i]<0 || CompactedMass[i]<0) throw new InvalidDataException();
                    if (committedFormat && (!float.IsFinite(Density[i] + ActiveCompaction[i] + Crust[i] + Stain[i] + MeltFilm[i] + HFront[i] + FrontMask[i]) ||
                        HBack[i] < 0 || HTread[i] < 0 || HTread[i] > HBack[i] || Density[i] <= 0 ||
                        !float.IsFinite(vehicleFrontCut[i]) || vehicleFrontCut[i] is <0f or >1f))
                        throw new InvalidDataException("Invalid committed snow material");
                    int chain = Topology.Nodes[i].ChainId;
                    chainMaxHeight[chain] = MathF.Max(chainMaxHeight[chain], HBack[i]);
                    TouchNode(i);
                }
            }
            if(r.Failed || !r.End) throw new InvalidDataException();
        }

        // Visual compensation drives material appearance only, never the atlas
        // geometry, contact support, prediction or physics. Repeated corrections start at the displayed value.
        private readonly Dictionary<int,(float Back,float Tread,double Born)> visualErrorOffset=new(1024);
        private readonly List<int> expiredOffsets=new(1024);
        private readonly Dictionary<int,uint> pendingStamps=new(1024);
        private double displayTime;
        internal static float Fade(double seconds)
        {
            float u=(float)Math.Clamp(seconds/.15,0,1);
            return 1-u*u*(3-2*u);
        }
        internal float DisplayHeight(int i,bool tread)
        {
            float height=tread?VisualTread(i):VisualBack(i);
            if(visualErrorOffset.TryGetValue(i,out var e))
                height+=(tread?e.Tread:e.Back)*(pendingStamps.ContainsKey(i) ? 1f : Fade(displayTime-e.Born));
            return Math.Clamp(height,0,MaxWireDepth);
        }
        internal void AdvanceDisplay(double dt)
        {
            displayTime+=dt;
            expiredOffsets.Clear();
            foreach(var pair in visualErrorOffset)
            {
                if(pendingStamps.ContainsKey(pair.Key)) continue;
                TouchNode(pair.Key);
                if(displayTime-pair.Value.Born>=.15) expiredOffsets.Add(pair.Key);
            }
            foreach(int i in expiredOffsets) visualErrorOffset.Remove(i);
        }

        internal void Present(SnowImpulse cmd,uint? tick=null)
        {
            if(!float.IsFinite(cmd.Point.X+cmd.Point.Y+cmd.Radius+cmd.Depth) || cmd.Radius<=0) return;
            int center=FindGround(cmd.Point,1.5f,1.5f);
            if(center<0) return;
            ref readonly var chain=ref Topology.Chains[Topology.Nodes[center].ChainId];
            int reach=1+(int)MathF.Ceiling(cmd.Radius/SnowTopology.NodeSpacing);
            for(int i=Math.Max(chain.NodeStart,center-reach);i<Math.Min(chain.NodeStart+chain.NodeCount,center+reach+1);i++)
            {
                float dx=(Topology.Nodes[i].X-cmd.Point.X)/cmd.Radius;
                // StampSkid tiles the chassis with adjacent strips. A bell on each
                // strip repeats a trough at the sampling pitch. Allow half a cell for
                // rounding the transmitted centre and extent, never sum the overlap.
                bool strip = cmd.Op == SnowOp.Belly;
                float drop;
                if (strip)
                {
                    ref readonly var node = ref Topology.Nodes[i];
                    if (!Supported(i) || MathF.Abs(node.X - cmd.Point.X) > cmd.Radius + .5f * node.Width) continue;
                    // Depth is the deepest cut anywhere in this strip. Apply only
                    // the stroke still available above the chassis at this node.
                    float gap = (cmd.Point.Y - node.GroundY) * node.NormalY;
                    if (gap < 0) continue;
                    drop = MathF.Min(cmd.Depth, SnowTyreMaterial.PermanentStroke(HBack[i], HBack[i] - gap));
                }
                else drop = cmd.Depth * RadialFlux(dx*dx,1);
                if(drop<=0) continue;
                if(cmd.Op==SnowOp.Deposit) drop=-drop;
                // A local swept contact is more precise than the quantized
                // radial preview. Never punch a second, wider hole around it.
                if (predActive[i] && cmd.Op is SnowOp.Foot or SnowOp.Body or SnowOp.Wheel or SnowOp.Belly or SnowOp.Prone)
                    continue;
                if (tick.HasValue && pendingStamps.TryGetValue(i,out uint newer) && newer > tick.Value) continue;
                float back=DisplayHeight(i,false)-VisualBack(i), tread=DisplayHeight(i,true)-VisualTread(i);
                float cutBack = strip ? drop : drop * .45f;
                float cutTread = strip ? MathF.Max(0, HTread[i] - (HBack[i] - cutBack)) : drop;
                // A trailing, weaker stamp must not re-date the deeper correction
                // of a previous page. Otherwise isolated edge cells freeze for an
                // extra journal interval as the wheel leaves the old footprint.
                if (drop > 0 && back <= -cutBack - PredDeltaBack[i] &&
                    tread <= -cutTread - PredDeltaTread[i]) continue;
                visualErrorOffset[i]=(MathF.Min(back,-cutBack-PredDeltaBack[i]),
                    MathF.Min(tread,-cutTread-PredDeltaTread[i]),displayTime);
                if(drop<0) visualErrorOffset[i]=(-drop,-drop,displayTime);
                if(tick.HasValue) pendingStamps[i]=Math.Max(tick.Value,pendingStamps.GetValueOrDefault(i));
                TouchNode(i);
            }
        }

        internal void ClearPresentation()
        {
            foreach(int i in visualErrorOffset.Keys) TouchNode(i);
            visualErrorOffset.Clear(); pendingStamps.Clear();
        }
        internal void Adopt(SnowField source,bool smooth,uint confirmedTick) =>
            Adopt(source,smooth,confirmedTick,0f,null);

        internal void Adopt(SnowField source,bool smooth,uint confirmedTick,float lagSeconds,uint? ackedClientOpSeq=null,bool smoothFlights = false)
        {
            if(source.Topology!=Topology && !source.Topology.CanRebind(Topology)) throw new InvalidOperationException();
            lastConfirmedTick=confirmedTick;
            if(ackedClientOpSeq.HasValue && unchecked((int)(ackedClientOpSeq.Value-lastAckedClientOpSeq))>0)
                lastAckedClientOpSeq=ackedClientOpSeq.Value;
            uint? effectiveAckOp=ackedClientOpSeq.HasValue ? lastAckedClientOpSeq : null;
            bool anyPredCleared=false;
            for(int i=0;i<Count;i++)
            {
                float b=source.HBack[i],t=source.HTread[i];
                bool pending=pendingStamps.TryGetValue(i,out uint stampTick);
                bool hasPred=predActive[i];
                bool stateChanged=b!=HBack[i] || t!=HTread[i] || source.Crust[i]!=Crust[i] || source.Stain[i]!=Stain[i]
                    || source.HFront[i]!=HFront[i] || source.FrontMask[i]!=FrontMask[i]
                    || source.MeltFilm[i]!=MeltFilm[i] || source.ActiveCompaction[i]!=ActiveCompaction[i]
                    || source.Density[i]!=Density[i] || source.PowderMass[i]!=PowderMass[i]
                    || source.CompactedMass[i]!=CompactedMass[i];
                if(!pending && !hasPred && !stateChanged) continue;
                float prevDispB=DisplayHeight(i,false), prevDispT=DisplayHeight(i,true);
#if SNOW_RD
                float oldB=HBack[i], oldT=HTread[i];
#endif
                bool predChanged=false;
                if(!smooth && hasPred && predEpoch[i] != TopologyEpoch)
                {
                    ClearPredictionNode(i);
                    PredictionRejections++;
                    predChanged=true;
                    anyPredCleared=true;
                }
                else if(hasPred)
                {
                    predChanged=RebasePredictionForAdopt(i,b,t,confirmedTick,effectiveAckOp);
                    if(!predActive[i]) anyPredCleared=true;
                }
                float targetVisB=Math.Clamp(b+PredDeltaBack[i],0f,MaxWireDepth);
                float targetVisT=Math.Clamp(t+PredDeltaTread[i],0f,MathF.Max(0f,targetVisB));
                // Keep an uncommitted impulse visible across lost or late LOG packets.
                // Only the residual after confirmation decays over 150 ms.
                bool confirmed = pending && stampTick < confirmedTick;
                if (!confirmed && smooth && !predChanged && b == HBack[i] && t == HTread[i])
                {
                    // Material-only updates must not restart a geometric correction.
                    if (stateChanged) TouchNode(i);
                    continue;
                }
                if(smooth || pending)
                {
                    float db=prevDispB-targetVisB, dt=prevDispT-targetVisT;
                    if(confirmed) pendingStamps.Remove(i);
                    if(MathF.Abs(db)+MathF.Abs(dt)>.0001f) visualErrorOffset[i]=(db,dt,displayTime);
                    else visualErrorOffset.Remove(i);
                }
                else
                {
                    visualErrorOffset.Remove(i);
                    pendingStamps.Remove(i);
                }
#if SNOW_RD
                if(b!=oldB || t!=oldT)
                    SnowMutationTrace.Record(i,SnowMutationSource.Adopt,oldB,b,oldT,t,source.Mass(i)-Mass(i));
#endif
                if(stateChanged || predChanged || pending) TouchNode(i);
            }
            if(anyPredCleared) CompactActivePredNodes();
            source.HBack.CopyTo(HBack,0); source.HTread.CopyTo(HTread,0);
            source.PowderMass.CopyTo(PowderMass,0); source.CompactedMass.CopyTo(CompactedMass,0);
            source.Density.CopyTo(Density,0); source.MeltFilm.CopyTo(MeltFilm,0);
            source.ActiveCompaction.CopyTo(ActiveCompaction,0); source.Crust.CopyTo(Crust,0);
            source.Stain.CopyTo(Stain,0); source.HFront.CopyTo(HFront,0);
            source.pressedTread.CopyTo(pressedTread,0);
            source.vehicleFrontCut.CopyTo(vehicleFrontCut,0); source.FrontMask.CopyTo(FrontMask,0);
            source.pendingSnowfall.CopyTo(pendingSnowfall,0); source.pendingRefill.CopyTo(pendingRefill,0);
            source.weatherVisitedAt.CopyTo(weatherVisitedAt,0);
            source.chainMaxHeight.CopyTo(chainMaxHeight,0);
            if(source.AirRevision!=AirRevision)
            {
                source.Airborne.CopyTo(Airborne,0);
                AirRevision=source.AirRevision;
            }
            Revision=source.Revision;
            weatherClock=source.weatherClock;
            weatherCursor=source.weatherCursor;
            weatherNodeOffset=source.weatherNodeOffset;
            gravityClock=source.gravityClock;
            avalancheClock=source.avalancheClock;
            snowWetness=source.snowWetness;
            saltationWasActive=source.saltationWasActive;
            slumpQueue.Clear(); nextSlumpQueue.Clear(); Array.Clear(slumpQueued);
            for(int k=0;k<source.slumpQueue.Count;k++)
            {
                int idx=source.slumpQueue[k];
                slumpQueued[idx]=true;
                slumpQueue.Add(idx);
            }
            AdoptTransportDisplay(source);
            Flights.AdoptFrom(source.Flights,smooth || smoothFlights,lagSeconds);
        }
    }

    internal static class SnowCheckpoint
    {
        internal const int Limit=64*1024*1024;
        internal static ushort Crc(ReadOnlySpan<byte> input)
        {
            ushort crc=0xffff;
            foreach(byte b in input)
            {
                crc^=(ushort)(b<<8);
                for(int i=0;i<8;i++) crc=unchecked((ushort)((crc<<1)^((crc&0x8000)!=0?0x1021:0)));
            }
            return crc;
        }
        internal static byte[] Pack(ReadOnlySpan<byte> raw)
        {
            using var output=new MemoryStream();
            using(var zip=new BrotliStream(output,CompressionLevel.Fastest,true)) zip.Write(raw);
            return output.ToArray();
        }
        internal static byte[] Unpack(byte[] compressed)
        {
            using var output=new MemoryStream();
            using var zip=new BrotliStream(new MemoryStream(compressed),CompressionMode.Decompress);
            Span<byte> buf=stackalloc byte[8192];
            int n;
            while((n=zip.Read(buf))>0)
            {
                if(output.Length+n>Limit) throw new InvalidDataException();
                output.Write(buf[..n]);
            }
            return output.ToArray();
        }
        internal static byte[][] Capture(SnowField f, bool committedFormat = false)
        {
            var pages=new byte[f.Pages][];
            for(int i=0;i<pages.Length;i++) pages[i]=f.CapturePage(i, committedFormat);
            return pages;
        }
        internal static byte[] Leaves(byte[][] pages)
        {
            byte[] result=new byte[32*pages.Length];
            for(int i=0;i<pages.Length;i++) SHA256.HashData(pages[i],result.AsSpan(i*32,32));
            return result;
        }
        internal static byte[] Root(byte[][] pages) => SHA256.HashData(Leaves(pages));

        // Short group signatures are bandwidth hints only. Reconstruct the
        // complete ordered set of leaves and authenticate it with the original
        // 256-bit root before asking for any page data.
        private static int GroupBytes(int size)=>32*Math.Max(16,(size/32+119)/120);
        internal static byte[] Groups(byte[] leaves)
        {
            int stride=GroupBytes(leaves.Length);
            var w=new WireWriter();
            Span<byte> digest=stackalloc byte[32];
            for(int pos=0;pos<leaves.Length;pos+=stride)
            {
                SHA256.HashData(leaves.AsSpan(pos,Math.Min(stride,leaves.Length-pos)),digest);
                w.Raw(digest[..8]);
            }
            return w.Span.ToArray();
        }
        internal static byte[] MissingGroups(byte[] leaves,ReadOnlySpan<byte> remote)
        {
            var local=Groups(leaves);
            if(remote.Length!=local.Length) return null;
            var w=new WireWriter();
            int stride=GroupBytes(leaves.Length);
            for(int i=0,pos=0;i<local.Length;i+=8,pos+=stride)
            {
                if(remote.Slice(i,8).SequenceEqual(local.AsSpan(i,8))) continue;
                w.U8((byte)(i/8));
                w.Raw(leaves.AsSpan(pos,Math.Min(stride,leaves.Length-pos)));
            }
            return w.Length==0 || w.Length>=leaves.Length ? leaves : w.Span.ToArray();
        }
        internal static byte[] ExpandGroups(byte[] local,byte[] remote)
        {
            if(remote.Length==local.Length) return remote;
            int stride=GroupBytes(local.Length),last=-1;
            var r=new WireReader(remote);
            while(!r.End)
            {
                int group=r.U8(),pos=group*stride;
                if(group<=last || (uint)pos>=(uint)local.Length) throw new InvalidDataException();
                int n=Math.Min(stride,local.Length-pos);
                r.Raw(n).CopyTo(local.AsSpan(pos,n));
                if(r.Failed) throw new InvalidDataException();
                last=group;
            }
            return local;
        }
    }
}

namespace Vostok.Weather
{
    public sealed partial class SnowFlights
    {
        internal void SaveExact(WireWriter w, bool committedFormat = false)
        {
            w.U32(serial); w.U16((ushort)nextSlot); WeatherWire.Double(w,Exported);
            w.U16(OwnedCount);
            foreach(int slot in Active)
            {
                if (flights[slot].Preview) continue;
                w.U8((byte)slot);
                WriteFlight(w, flights[slot], contacts[slot], committedFormat);
            }
            if (!committedFormat) return;
            w.Var((uint)transferOverflow.Count);
            foreach (var transfer in transferOverflow) WriteFlight(w, transfer, default, committedFormat);
        }

        private static void WriteFlight(WireWriter w, in Flight f, in Contact c, bool committedFormat)
        {
            w.U32(f.Serial);
            w.F32(f.Position.X); w.F32(f.Position.Y); w.F32(f.Velocity.X); w.F32(f.Velocity.Y);
            WeatherWire.Double(w,f.Payload.Mass); WeatherWire.Double(w,f.Payload.Volume); w.F32(f.Payload.Stain);
            w.F32(f.Width); w.F32(f.Aspect); w.F32(f.Angle); w.F32(f.Spin);
            w.F32(f.CrackStress); w.F32(f.CrackDamage); w.U8((byte)f.Fragment);
            w.Bool(f.Resting); w.Bool(f.AwaitingDeposit);
            if (committedFormat) w.Bool(f.Conservative);
            w.Bool(c.Bound);
            if(c.Bound) { w.U64(c.Source); w.F32(c.Normal.X); w.F32(c.Normal.Y); }
        }

        private static Flight ReadFlight(ref WireReader r, out Contact contact, bool committedFormat)
        {
            var f=new Flight{Serial=r.U32(),Position=new(r.F32(),r.F32()),Velocity=new(r.F32(),r.F32()),
                Payload=new SnowPayload{Mass=WeatherWire.Double(ref r),Volume=WeatherWire.Double(ref r),Stain=r.F32()},
                Width=r.F32(),Aspect=r.F32(),Angle=r.F32(),Spin=r.F32(),CrackStress=r.F32(),CrackDamage=r.F32(),
                Fragment=(FragmentStage)r.U8(),Resting=r.Bool(),AwaitingDeposit=r.Bool()};
            if (committedFormat) f.Conservative = r.Bool();
            contact = r.Bool() ? new Contact{Bound=true,Source=r.U64(),Normal=new(r.F32(),r.F32())} : default;
            if(r.Failed || !double.IsFinite(f.Payload.Mass+f.Payload.Volume+f.Position.X+f.Position.Y) ||
               f.Payload.Mass<=0 || f.Payload.Volume<=0) throw new InvalidDataException("Snow flight material");
            return f;
        }

        internal void LoadExact(ref WireReader r, bool committedFormat = false)
        {
            Clear(); rests.Clear(); Array.Clear(contacts);
            serial=r.U32(); nextSlot=r.U16(); Exported=WeatherWire.Double(ref r);
            int count=r.U16();
            if(count>Capacity || nextSlot>=Capacity) throw new InvalidDataException();
            for(int i=0;i<count;i++)
            {
                int slot=r.U8();
                var f=ReadFlight(ref r,out var c,committedFormat);
                if((uint)slot >= (uint)Capacity || positions[slot]>=0) throw new InvalidDataException("Snow flight slot");
                if(c.Bound)
                {
                    contacts[slot]=c;
                    if(!rests.TryAdd(c.Source,slot)) throw new InvalidDataException();
                }
                ReplaceCore(slot,f,false);
            }
            if (!committedFormat) return;
            // The old layouts' booked carriers can outnumber this layout's
            // preallocation. Accept only complete records inside the bounded page.
            const int TransferRecordBytes = 69;
            int extra = r.Count(r.Remaining / TransferRecordBytes);
            if (r.Failed || extra > r.Remaining / TransferRecordBytes)
                throw new InvalidDataException("Snow overflow transfer count");
            transferOverflow.EnsureCapacity(extra);
            for (int i = 0; i < extra; ++i)
            {
                Flight f = ReadFlight(ref r, out Contact c, committedFormat);
                if (!f.Conservative || f.Resting || c.Bound) throw new InvalidDataException("Snow overflow transfer");
                transferOverflow.Add(f);
            }
        }

    }
}
