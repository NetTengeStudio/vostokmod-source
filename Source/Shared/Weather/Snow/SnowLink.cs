using System;
using System.Collections.Generic;
using System.IO;
using Vostok.Net;

namespace Vostok.Weather.Snow;

// Application selective repeat. A missed fragment does not stall HOT or another peer.
internal sealed class SnowLink
{
    internal const string Channel="vostok.snow.cmd.v1";
    internal const int Mtu=1024, Chunk=920;
    internal const int HeaderSize=17;
    internal const int Rate=7800, ServerCap=2000;
    internal readonly uint Generation;
    internal readonly uint Epoch;
    internal float Tokens=1600;
    internal int Retries;
    internal double Loss, Jitter=4, FrameWait=8;
    internal int Backlog=>outbox.Count;
    private uint sequence;
    private readonly Dictionary<uint,Packet> outbox=new();
    private readonly Queue<uint> ready=new();
    private readonly PriorityQueue<uint,double> retry=new();
    private readonly Dictionary<(SnowMessage,uint,uint),Assembly> inbox=new();
    private readonly HashSet<uint> seen=new();
    private readonly Queue<uint> seenOrder=new();
    internal bool Overloaded=>Backlog>16384;

    private sealed class Packet
    {
        internal byte[] Data;
        internal double Sent=-1;
    }
    private sealed class Assembly
    {
        internal byte[] Data;
        internal bool[] Have;
        internal int Count;
    }

    internal SnowLink(uint epoch,uint generation) { Epoch=epoch; Generation=generation; }
    internal WireWriter Header(SnowMessage kind,uint tick,uint seq=0)
    {
        var w=new WireWriter(128);
        w.U8((byte)kind); w.U32(Epoch); w.U32(Generation); w.U32(tick); w.U32(seq);
        return w;
    }
    internal void Enqueue(SnowMessage kind,uint tick,byte[] payload)
    {
        if(payload.Length==0 || payload.Length>SnowCheckpoint.Limit) throw new InvalidDataException();
        uint first=sequence+1;
        for(int pos=0;pos<payload.Length;pos+=Chunk)
        {
            var w=Header(kind,tick,++sequence);
            w.U32(first); w.U32((uint)payload.Length);
            w.Raw(payload.AsSpan(pos,Math.Min(Chunk,payload.Length-pos)));
            outbox.Add(sequence,new Packet{Data=w.Span.ToArray()});
            ready.Enqueue(sequence);
        }
    }

    internal void Refill() => Tokens=Math.Min(2048,Tokens+Rate/60f);
    internal void Ack(uint id,double now,int ping)
    {
        if(!outbox.TryGetValue(id,out var p) || p.Sent<0) return;
        outbox.Remove(id);
        Jitter=.93*Jitter+.07*Math.Clamp(Math.Abs((now-p.Sent)*1000-ping),1,100);
        Loss*=.975;
    }
    internal int Copies(int ping,bool edge,int activeHotPeers=1)
    {
        // Adaptive copy governor: under 16p clustered load + 10% loss, cap redundant copies
        // so server S->C stays <= 120 KB/s (2000 B/tick) and NIC queue < 2.0 ms,
        // while Primary HOT (k=0) is ALWAYS delivered immediately with 0 ms delay.
        int maxCopies = activeHotPeers >= 12 ? (edge ? 2 : 1)
            : activeHotPeers >= 6 ? (edge ? 3 : 2)
            : (edge ? 4 : 3);
        if(edge) return maxCopies;
        double slack=Math.Max(0,1000d/60-FrameWait);
        double miss=Loss+(1-Loss)*Math.Clamp(.5-(slack-1)/Math.Max(1,Jitter),0,1);
        int count=Loss>=.02 || ping>=120 ? 2 : 1;
        while(count<maxCopies && Math.Pow(miss,count)>.048) count++;
        if(Loss>=.02 && slack<Jitter*.25 && count<maxCopies) count++;
        return Math.Min(count,maxCopies);
    }
    internal byte[] Poll(double now,int ping,int remaining,bool allowBulkBurst=false)
    {
        while(retry.TryPeek(out uint id,out double due) && due<=now)
        {
            retry.Dequeue();
            if(outbox.ContainsKey(id)) ready.Enqueue(id);
        }
        while(ready.TryPeek(out uint seq))
        {
            if(!outbox.TryGetValue(seq,out var packet)) { ready.Dequeue(); continue; }
            int size=47+packet.Data.Length;
            if(size>remaining) return null;
            if(!allowBulkBurst && Tokens<size+256) return null;
            ready.Dequeue();
            Tokens=MathF.Max(0f,Tokens-size);
            if(packet.Sent>=0) { Retries++; Loss=Math.Min(.5,Loss+.025); }
            packet.Sent=now;
            retry.Enqueue(seq,now+Math.Clamp((ping+2*Jitter+70)*.001,.12,2));
            return packet.Data;
        }
        return null;
    }

    internal byte[] Receive(SnowMessage kind,uint tick,uint seq,ref WireReader r)
    {
        uint first=r.U32(); int length=(int)r.U32();
        int part=unchecked((int)(seq-first));
        if(r.Failed || length<=0 || length>SnowCheckpoint.Limit || part<0 || part>=(length+Chunk-1)/Chunk ||
            r.Remaining!=Math.Min(Chunk,length-part*Chunk)) throw new InvalidDataException();
        if(!seen.Add(seq)) return null;
        seenOrder.Enqueue(seq);
        while(seenOrder.Count>32768) seen.Remove(seenOrder.Dequeue());
        var key=(kind,tick,first);
        if(!inbox.TryGetValue(key,out var message))
        {
            if(inbox.Count>=128) throw new InvalidDataException();
            message=new Assembly{Data=new byte[length],Have=new bool[(length+Chunk-1)/Chunk]};
            inbox.Add(key,message);
        }
        if(message.Data.Length!=length || message.Have[part]) throw new InvalidDataException();
        r.Raw(r.Remaining).CopyTo(message.Data.AsSpan(part*Chunk));
        message.Have[part]=true;
        if(++message.Count<message.Have.Length) return null;
        inbox.Remove(key);
        return message.Data;
    }
}
