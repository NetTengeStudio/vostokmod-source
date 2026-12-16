using System;
using System.Diagnostics;
using Vostok.Core;
using Vostok.Net;
#if SERVER
using System.Runtime.CompilerServices;
using Barotrauma.Networking;
#endif

namespace Vostok.Diagnostics;

internal static class PerformanceTelemetry
{
    private const string Channel = "vostok.performance.v1";
    private static readonly WireWriter writer = new(PerformanceRemoteSample.MaximumBytes);
    internal static readonly ulong Machine = MachineId();
    internal static PerformanceRemoteSample Remote { get; private set; }
    internal static double ReceivedAt { get; private set; }
    internal static double RoundTripMilliseconds { get; private set; }
    private static ulong MachineId()
    { ulong value = 14695981039346656037; string name = Environment.MachineName; for (int i = 0; i < name.Length; i++) value = (value ^ char.ToUpperInvariant(name[i])) * 1099511628211; return value; }
#if CLIENT
    private static uint request, awaiting;
    private static long nextPoll, sentAt;
    private readonly struct Probe { internal readonly uint Request; internal readonly long Sent; internal Probe(uint request, long sent) { Request = request; Sent = sent; } }
    private static readonly Probe[] probes = new Probe[8];
    private static uint receivedRequest;
    internal static void Attach() => VostokNet.ReceiveSpan(Channel, PerformanceRemoteSample.MaximumBytes, Receive);
    private static void Receive(ReadOnlySpan<byte> payload)
    {
        if (!PerformanceRemoteSample.TryRead(payload, out PerformanceRemoteSample sample)) return;
        Probe probe = probes[sample.Request % (uint)probes.Length];
        if (probe.Request != sample.Request || probe.Request == 0 || sample.Echo != (ulong)probe.Sent || receivedRequest != 0 && unchecked((int)(sample.Request - receivedRequest)) <= 0) return;
        long now = Stopwatch.GetTimestamp();
        if (probe.Sent <= 0 || now < probe.Sent || now - probe.Sent > Stopwatch.Frequency * 10) return;
        Remote = sample; receivedRequest = sample.Request; ReceivedAt = now / (double)Stopwatch.Frequency; RoundTripMilliseconds = (now - probe.Sent) * 1000d / Stopwatch.Frequency;
    }
    private static void Send(byte kind, double seconds = 0)
    {
        if (Barotrauma.GameMain.Client == null) return;
        sentAt = Stopwatch.GetTimestamp(); awaiting = ++request;
        if (awaiting == 0) awaiting = ++request;
        probes[awaiting % (uint)probes.Length] = new Probe(awaiting, sentAt);
        writer.Clear(); writer.U8(1); writer.U8(kind); writer.U32(awaiting); writer.U64((ulong)sentAt); writer.U16((ushort)seconds);
        VostokNet.SendBytes(Channel, writer.Span, kind == 1 ? Barotrauma.Networking.DeliveryMethod.Reliable : Barotrauma.Networking.DeliveryMethod.Unreliable);
    }
    internal static void StartServer(double seconds) { Send(1, Math.Clamp(seconds, 1, 120)); nextPoll = Stopwatch.GetTimestamp() + Stopwatch.Frequency; }
    internal static void Poll() { long now = Stopwatch.GetTimestamp(); if (now < nextPoll) return; nextPoll = now + Stopwatch.Frequency; Send(0); }
    internal static void Reset() { awaiting = receivedRequest = 0; nextPoll = sentAt = 0; Array.Clear(probes); Remote = default; ReceivedAt = RoundTripMilliseconds = 0; }
#else
    private sealed class Peer { internal RequestSession Session; internal double Next; }
    private static readonly ConditionalWeakTable<Client, Peer> peers = new();
    internal static void Attach() => VostokNet.ReceiveSpan(Channel, 64, Receive);
    private static void Receive(Client sender, uint nonce, uint sequence, ReadOnlySpan<byte> payload)
    {
        if (sender?.Connection == null) return;
        Peer peer = peers.GetValue(sender, static _ => new Peer()); double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        if (now < peer.Next || !peer.Session.Accept(sender.Connection, nonce, sequence, false, out _)) return;
        var reader = new WireReader(payload);
        if (reader.U8() != 1) return;
        byte kind = reader.U8(); uint request = reader.U32(); ulong echo = reader.U64(); int seconds = reader.U16();
        if (reader.Failed || !reader.End || kind > 1 || kind == 1 && (seconds < 1 || seconds > 120)) return;
        peer.Next = now + .5;
        bool denied = kind == 1 && !Access.Gm(sender);
        bool busy = false;
        if (kind == 1 && !denied && EngineDiagnostics.Capture?.Running != true) { try { EngineDiagnostics.Start("remote-host", seconds); } catch (Exception) { busy = true; } }
        PerformanceSummary stats = EngineDiagnostics.Summary; PerformanceProcessSample cpu = EngineDiagnostics.ProcessSample;
        Weather.WeatherNetwork.Diagnostics(out int pending, out _);
        var sample = new PerformanceRemoteSample { Status = denied ? (byte)2 : busy ? (byte)3 : EngineDiagnostics.Capture?.Running == true ? (byte)1 : (byte)0, Request = request, Echo = echo,
            Machine = Machine, Process = (uint)Environment.ProcessId, Seconds = (float)cpu.Seconds(Stopwatch.Frequency), CpuMilliseconds = (float)cpu.CpuMilliseconds,
            AllocatedMegabytes = cpu.Allocated / 1000000f, FramesPerSecond = (float)stats.Fps, P95 = (float)stats.P95, P99 = (float)stats.P99,
            TickSelfMilliseconds = (float)(stats.Zones[(int)PerformanceZone.EngineUpdate].SelfMilliseconds / Math.Max(1, stats.Frames)),
            SnowMilliseconds = (float)(stats.Zones[(int)PerformanceZone.Weather].TotalMilliseconds / Math.Max(1, stats.Frames)), Pending = (uint)Math.Max(0, pending), Gen0 = (uint)stats.Gen0, Gen1 = (uint)stats.Gen1, Gen2 = (uint)stats.Gen2 };
        writer.Clear(); sample.Write(writer); VostokNet.SendBytes(Channel, sender.Connection, writer.Span, DeliveryMethod.Unreliable);
    }
    internal static void StartServer(double seconds) { if (EngineDiagnostics.Capture?.Running != true) EngineDiagnostics.Start("host", seconds); }
    internal static void Reset() => peers.Clear();
#endif
}
