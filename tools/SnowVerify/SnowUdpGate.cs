using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Lidgren.Network;
using Vostok.Net;
using HarmonyLib;

namespace VostokSnowVerify;

// A forwarding socket observes actual UDP datagrams, not ReadMessage timestamps.
// No changes to the game, shared peer configuration or channel ordering.
internal static class SnowUdpGate
{
    internal static int Run(bool split)
    {
        NetPeerConfiguration Config() => new("vostok-snow-loopback")
        {
            AutoExpandMTU = false, EnableUPnP = false, LocalAddress = IPAddress.Loopback,
            DualStack = false, Port = 0
        };
        if (split) SnowDatagrams.Attach(new Harmony("vostok.test.snow"));
        var s = new NetServer(Config());
        var c = new NetClient(Config());
        using var relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        s.Start();
        c.Start();
        try
        {
            var server = new IPEndPoint(IPAddress.Loopback, s.Port);
            var client = new IPEndPoint(IPAddress.Loopback, c.Port);
            c.Connect((IPEndPoint)relay.Client.LocalEndPoint);
            var clock = Stopwatch.StartNew();
            double Now() => clock.Elapsed.TotalMilliseconds;
            var stamps = new Dictionary<int,double>();
            var sent = new double[180];
            int raw = 0, merged = 0, ordered = 0, hot = 0;
            byte[] marker = Guid.NewGuid().ToByteArray();
            void Pump()
            {
                while (relay.Available > 0)
                {
                    IPEndPoint ep = null;
                    var bytes = relay.Receive(ref ep);
                    if (ep.Equals(server))
                    {
                        ReadOnlySpan<byte> span = bytes;
                        int hits = 0, index;
                        while ((index = span.IndexOf(marker)) >= 0)
                        {
                            span = span[(index+marker.Length)..];
                            stamps.TryAdd(BitConverter.ToInt32(span), Now());
                            hits++;
                        }
                        if (hits > 0) raw++;
                        if (hits > 1) merged++;
                    }
                    relay.Send(bytes, bytes.Length, ep.Equals(server) ? client : server);
                }
                while (s.ReadMessage() is { } sm) s.Recycle(sm);
                while (c.ReadMessage() is { } m)
                {
                    if (m.MessageType == NetIncomingMessageType.Data)
                    {
                        if (m.DeliveryMethod == NetDeliveryMethod.ReliableOrdered)
                        {
                            if (m.SequenceChannel != 0 || m.ReadInt32() != ordered++) throw new Exception("ch0 order");
                        }
                        else hot++;
                    }
                    c.Recycle(m);
                }
            }
            while (s.ConnectionsCount == 0 || c.ConnectionStatus != NetConnectionStatus.Connected)
            {
                Pump();
                if (Now()>5000) throw new TimeoutException("Loopback handshake");
                Thread.Sleep(1);
            }
            var connection = s.Connections[0];
            var start = Now();
            for (int tick=0; tick<sent.Length; tick++)
            {
                while (Now() < start+tick*1000d/60) { Pump(); Thread.SpinWait(80); }
                sent[tick] = Now();
                for (int k=0; k<2; k++)
                {
                    var packet = s.CreateMessage();
                    packet.Write(marker);
                    packet.Write(tick);
                    SnowDatagrams.SendingHot = split;
                    try { s.SendMessage(packet, connection, NetDeliveryMethod.Unreliable); }
                    finally { SnowDatagrams.SendingHot = false; }
                }
                if (tick%3==0)
                {
                    var msg = s.CreateMessage();
                    msg.Write(tick/3);
                    s.SendMessage(msg, connection, NetDeliveryMethod.ReliableOrdered, 0);
                }
            }
            while ((hot<360 || ordered<60) && Now()<start+5000) Pump();
            double[] delay = stamps.Select(e => e.Value-sent[e.Key]).OrderBy(x=>x).ToArray();
            Console.WriteLine($"Lidgren={typeof(NetServer).Assembly.ManifestModule.ModuleVersionId} auto={s.Configuration.AutoFlushSendQueue} ticks={stamps.Count} datagrams={raw} merged={merged} hot={hot} ch0={ordered}");
            if (stamps.Count!=180 || hot!=360 || ordered!=60) return 1;
            double hz = 179000/(stamps[179]-stamps[0]);
            Console.WriteLine($"UDP Hz={hz:F3} p95={delay[170]:F3}ms max={delay[^1]:F3}ms");
            return hz>57 && hz<63 && delay[170]<16.7 &&
                (split ? raw==360 && merged==0 : raw>=170) ? 0 : 1;
        }
        finally { c.Shutdown("end"); s.Shutdown("end"); }
    }
}
