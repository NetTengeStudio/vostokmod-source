using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Vostok.Assets;
using Vostok.People;

namespace Vostok.Core;

public static partial class VostokNet
{
    internal enum JoinStage : byte { Offline, Registering, MissingRoute, Content, Applying, Blocked, StartingRound, Ready, ProtocolMismatch, Closing }
    internal enum HandshakeStatus : byte { Pending = 0, Matched = 1, Mismatch = 2 }

    internal sealed class JoinedPeer
    {
        private sealed class Counter { internal int Value; }
        private readonly ConcurrentDictionary<string, Counter> sequences = new(StringComparer.Ordinal);
        internal readonly GameClient Client;
        internal readonly ClientPeer Peer;
        internal readonly NetworkConnection Connection;
        internal readonly uint Nonce = GenerateNonce();
        internal readonly JoinInbox Inbox = new();
        internal bool Remembered, Draining, WasReady, BookStarted, SawServerPacket;
        internal int HandshakeAttempts;
        internal long NextHandshakeStamp;
        internal volatile HandshakeStatus Handshake;

        internal JoinedPeer(GameClient client, ClientPeer peer)
        {
            Client = client;
            Peer = peer;
            Connection = peer.ServerConnection;
        }

        internal bool Current => ReferenceEquals(GameMain.Client, Client) && ReferenceEquals(Client.ClientPeer, Peer) &&
            Peer.IsActive && ReferenceEquals(Peer.ServerConnection, Connection) && Client.connected;

        internal uint Next(string id)
        {
            if (!sequences.TryGetValue(id, out Counter counter)) counter = sequences.GetOrAdd(id, static _ => new Counter());
            return unchecked((uint)Interlocked.Increment(ref counter.Value));
        }
    }

    internal sealed class ClientJoin
    {
        internal const int OffThreadLimit = 128;
        internal const int OffThreadByteLimit = 2 * VostokNetProtocol.MaxPayloadBytes;

        private readonly struct OffThreadPacket
        {
            internal readonly byte[] Data;
            internal readonly int FirstBit, EndBit;
            internal readonly NetworkConnection Sender;
            internal readonly long Stamp;
            internal OffThreadPacket(byte[] data, int firstBit, int endBit, NetworkConnection sender, long stamp)
            {
                Data = data; FirstBit = firstBit; EndBit = endBit; Sender = sender; Stamp = stamp;
            }
        }

        private readonly object offThreadGate = new();
        private readonly System.Collections.Generic.Queue<OffThreadPacket> offThreadQueue = new();
        private int offThreadBytes;

        internal volatile bool Attached, RoutesValid, ProfileRouteReady, Loaded, RoundActive, Closing;
        internal int RoundRevision;
        private JoinedPeer current;
        internal JoinedPeer Current => Volatile.Read(ref current);

        internal bool HasOffThreadPending { get { lock (offThreadGate) return offThreadQueue.Count > 0; } }

        internal void EnqueueOffThread(IReadMessage inc)
        {
            if (Closing || inc?.Buffer is not { } backing) { TransportMetrics.RecordOffThreadDropped(); return; }
            int start = inc.BitPosition;
            long end = VostokNetProtocol.GetEffectiveBitLimit(inc);
            if (start < 0 || end <= start) { TransportMetrics.RecordOffThreadDropped(); return; }
            int offset = start >> 3;
            int bits = checked((int)(end - 8L * offset));
            int len = (bits + 7) >> 3;
            lock (offThreadGate)
            {
                if (Closing || offThreadQueue.Count >= OffThreadLimit || len > OffThreadByteLimit - offThreadBytes)
                {
                    TransportMetrics.RecordOffThreadDropped();
                    ModLog.RateLimited("net.offthread.drop", $"off-thread ingress queue full/closed (count={offThreadQueue.Count}, bytes={offThreadBytes})");
                    return;
                }
                byte[] copy = new byte[len];
                backing.AsSpan(offset, len).CopyTo(copy);
                offThreadQueue.Enqueue(new OffThreadPacket(copy, start & 7, bits, inc.Sender, Stopwatch.GetTimestamp()));
                offThreadBytes += len;
                TransportMetrics.RecordOffThreadQueued();
            }
        }

        private void ClearOffThread()
        {
            lock (offThreadGate)
            {
                offThreadQueue.Clear();
                offThreadBytes = 0;
            }
        }

        internal void DrainOffThread(JoinedPeer session, int maxPackets = 32)
        {
            if (session == null || Screen.Selected is ModDownloadScreen) return;
            int budget = maxPackets;
            while (budget-- > 0)
            {
                if (!session.Current || !ReferenceEquals(session, Current) || Closing) return;
                OffThreadPacket pkt;
                lock (offThreadGate)
                {
                    if (offThreadQueue.Count == 0) return;
                    if (Stage(session) != JoinStage.Ready && session.Inbox.Count >= JoinInbox.PacketLimit) return;
                    pkt = offThreadQueue.Dequeue();
                    offThreadBytes -= pkt.Data.Length;
                }
                if (Stopwatch.GetTimestamp() - pkt.Stamp >= JoinInbox.Lifetime)
                {
                    TransportMetrics.RecordOffThreadDropped();
                    ModLog.RateLimited("net.offthread.ttl", "expired deferred client packet past TTL");
                    continue;
                }
                if (!MatchesSessionSender(pkt.Sender, session)) continue;
                JoinStage stage = Stage(session);
                if (stage is JoinStage.Blocked or JoinStage.MissingRoute or JoinStage.ProtocolMismatch or JoinStage.Closing)
                {
                    TransportMetrics.RecordOffThreadDropped();
                    continue;
                }
                session.SawServerPacket = true;
                using var lease = ThreadLocalScratchPool.AcquireRead(0, needReader: true);
                lease.Reader.Reset(pkt.Data, pkt.EndBit, pkt.Sender ?? session.Connection);
                lease.Reader.BitPosition = pkt.FirstBit;
                var hold = stage == JoinStage.Ready && session.Inbox.Count == 0 && !session.Draining ? null : session;
                DispatchClientPacket(lease.Reader, hold, stage == JoinStage.StartingRound || session.Client.RoundStarting, session.Connection);
            }
        }

        internal JoinStage Stage(in VostokRuntimeReadiness assets, bool starting, bool running, bool wasReady)
        {
            if (Closing) return JoinStage.Closing;
            if (Current?.Handshake == HandshakeStatus.Mismatch) return JoinStage.ProtocolMismatch;
            if (!Attached) return JoinStage.Registering;
            if (!RoutesValid) return JoinStage.MissingRoute;
            if (!Loaded) return JoinStage.Content;
            if (!(wasReady && running && RoundActive))
            {
                if (assets.Blocked) return JoinStage.Blocked;
                if (!assets.Ready) return JoinStage.Applying;
            }
            if (starting || running && !RoundActive) return JoinStage.StartingRound;
            return JoinStage.Ready;
        }

        internal JoinStage Stage(JoinedPeer session)
        {
            var assets = AssetLifecycle.Readiness;
            var stage = Stage(assets, session.Client.RoundStarting, GameMain.GameSession?.IsRunning == true, session.WasReady);
            if (stage == JoinStage.Ready && assets.Ready) session.WasReady = true;
            return stage;
        }

        internal JoinedPeer Observe(GameClient client)
        {
            if (Closing || !ReferenceEquals(GameMain.Client, client)) return null;
            var previous = Current;
            if (previous != null && previous.Current) return previous;
            if (Thread.CurrentThread != GameMain.MainThread) return null;
            if (previous != null) Disconnect(previous);
            if (client is not { connected: true, ClientPeer: { IsActive: true, ServerConnection: not null } peer } ||
                !peer.ContentPackageOrderReceived && !client.IsServerOwner) return null;
            var next = new JoinedPeer(client, peer);
            Volatile.Write(ref current, next);
            return next;
        }

        internal void Disconnect(JoinedPeer session)
        {
            if (session == null || !ReferenceEquals(Interlocked.CompareExchange(ref current, null, session), session)) return;
            ClearOffThread();
            lock (session.Inbox) session.Inbox.Clear();
        }

        internal void Close()
        {
            Closing = true;
            ClearOffThread();
            Disconnect(Current);
        }

        internal void Tick(JoinedPeer session)
        {
            if (session == null || session.Draining || Screen.Selected is ModDownloadScreen) return;
            JoinStage stage = Stage(session);
            if (stage is JoinStage.StartingRound or JoinStage.Ready &&
                session.Handshake == HandshakeStatus.Pending &&
                session.HandshakeAttempts < 4 &&
                (ServerRequiresMod(session.Client) || session.SawServerPacket || (session.Client.IsServerOwner && session.Peer.ServerContentPackages.IsDefaultOrEmpty)))
            {
                long now = Stopwatch.GetTimestamp();
                if (session.HandshakeAttempts == 0 || now >= session.NextHandshakeStamp)
                {
                    session.HandshakeAttempts++;
                    session.NextHandshakeStamp = now + (long)(1.5 * Stopwatch.Frequency);
                    SendClientHandshake(session);
                }
            }
            if (stage == JoinStage.Ready && ProfileRouteReady && !session.BookStarted)
            {
                session.BookStarted = true;
                if (ServerRequiresMod(session.Client))
                {
                    try { PeopleClient.RequestBook(); }
                    catch (Exception error) { ModLog.Warning("Vostok profile sync deferred: " + error.GetType().Name); }
                }
            }
            // Drain JoinInbox BEFORE off-thread queue so strict FIFO is preserved without overflowing JoinInbox.
            if (session.Inbox.Count > 0)
            {
                var inbox = session.Inbox;
                session.Draining = true;
                try
                {
                    int budget = Math.Min(32, inbox.Count);
                    while (budget-- > 0 && session.Current && ReferenceEquals(session, Current) && !Closing)
                    {
                        JoinInbox.Packet packet;
                        lock (inbox)
                        {
                            inbox.Expire(Stopwatch.GetTimestamp(), Volatile.Read(ref RoundRevision));
                            if (inbox.Count == 0) break;
                            var curStage = Stage(session);
                            if (curStage is JoinStage.Blocked or JoinStage.MissingRoute or JoinStage.ProtocolMismatch or JoinStage.Closing) inbox.Clear();
                            if (curStage != JoinStage.Ready) break;
                            packet = inbox.Take();
                        }
                        using (packet)
                        {
                            if (!session.Current || !ReferenceEquals(session, Current) || Closing) continue;
                            if (packet.Scope == RoundScope.ActiveRound && packet.Round != Volatile.Read(ref RoundRevision))
                            {
                                ModLog.RateLimited("joininbox.skip.round", "skipped stale-round packet");
                                continue;
                            }
                            if (packet.RequiresRound && !RoundActive)
                            {
                                ModLog.RateLimited("joininbox.skip.noround", "skipped cancelled-round packet");
                                continue;
                            }
                            if (!packet.Matches(router.Current)) { TransportMetrics.RecordUnregistered(); continue; }
                            using var lease = ThreadLocalScratchPool.AcquireRead(0, needReader: true);
                            packet.Open(lease.Reader, session.Connection);
                            DispatchClientPacket(lease.Reader, null, false);
                        }
                    }
                }
                finally { session.Draining = false; }
            }
            DrainOffThread(session);
        }
    }

    internal static bool ClientRoutesReady => activeContext?.Join is { Attached: true, RoutesValid: true, Closing: false };

    internal static string JoinStatus
    {
        get
        {
            if (activeContext?.Join is not { } join) return "offline";
            var session = join.Current;
            var stage = session == null ? JoinStage.Offline : join.Stage(AssetLifecycle.Readiness,
                session.Client.RoundStarting, GameMain.GameSession?.IsRunning == true, session.WasReady);
            return $"{stage}; routes {(ClientRoutesReady ? "ready" : "missing")} ({router.RegisteredChannelCount}); " +
                $"held {session?.Inbox.Count ?? 0}, {session?.Inbox.Bytes ?? 0} B; discarded {session?.Inbox.Dropped ?? 0}";
        }
    }

    internal static bool ServerRequiresMod(GameClient client)
    {
        if (!ReferenceEquals(client, GameMain.Client) || client is not { connected: true, ClientPeer: { IsActive: true,
            ContentPackageOrderReceived: true, ServerConnection: not null } peer } || ModAssets.Package?.Hash is not { } hash ||
            hash.ByteRepresentation is not { Length: 16 } || peer.ServerContentPackages.IsDefaultOrEmpty) return false;
        foreach (var package in peer.ServerContentPackages)
            if (package is { IsMandatory: true } && hash.ByteRepresentation.AsSpan().SequenceEqual(package.HashBytes)) return true;
        return false;
    }

    internal static void SendBook(ReadOnlySpan<byte> payload)
    {
        if (Screen.Selected is ModDownloadScreen || activeContext?.Join is not { } join ||
            join.Observe(GameMain.Client) is not { } session || join.Stage(session) != JoinStage.Ready ||
            !(session.Client.IsServerOwner && session.Peer.ServerContentPackages.IsDefaultOrEmpty) && !ServerRequiresMod(session.Client)) return;
        if (TrySendBytes(PeopleClient.Channel, payload, DeliveryMethod.Reliable, out uint nonce, out _) &&
            session.Nonce == nonce) session.BookStarted = true;
    }

    internal static bool TryTarget(Endpoint endpoint, out ConnectCommand command)
    {
        command = default;
        if (endpoint is not (LidgrenEndpoint { Port: > 0 } or P2PEndpoint)) return false;
        if (!ConnectCommand.Parse(new[] { "-connect", "Vostok", endpoint.StringRepresentation }).TryUnwrap(out var parsed)) return false;
        if (parsed.NameAndLidgrenEndpointOption.TryUnwrap(out var ip) && ip.Endpoint.Equals(endpoint) ||
            parsed.NameAndP2PEndpointsOption.TryUnwrap(out var p2p) && p2p.Endpoints.Length == 1 && p2p.Endpoints[0].Equals(endpoint))
        {
            command = parsed;
            return true;
        }
        return false;
    }

    private static void Remember(ClientJoin join, JoinedPeer session)
    {
        if (session == null || session.Remembered || !join.Loaded || !session.Current || Thread.CurrentThread != GameMain.MainThread) return;
        session.Remembered = true;
        if (session.Client.IsServerOwner || !ServerRequiresMod(session.Client)) return;
        try
        {
            if (TryTarget(session.Peer.ServerEndpoint, out var command)) AssetLifecycle.RememberServer(session.Client, command);
        }
        catch (Exception error) { ModLog.Warning("Vostok reconnect target unavailable: " + error.GetType().Name); }
    }

    internal static void RoutesAttached()
    {
        if (activeContext is not { } ctx) return;
        ctx.Join.RoutesValid = ctx.Harmony != null && ctx.PluginHash != 0;
        ctx.Join.ProfileRouteReady = ctx.Join.RoutesValid &&
            router.Current.TryGetPayload(HashChannel(PeopleClient.Channel), out var book) &&
            book.Id == PeopleClient.Channel && book.BytesHandler != null && book.MaxBytes > 0;
        ctx.Join.Attached = true;
        if (!ctx.Join.RoutesValid) ModLog.Warning("Vostok multiplayer transport unavailable.");
        else if (!ctx.Join.ProfileRouteReady) ModLog.Warning("Vostok profile route (vostok.people) unavailable; other channels remain active.");
    }

    internal static void ClientContentLoaded()
    {
        if (activeContext?.Join is not { } join) return;
        join.Loaded = true;
        if (Thread.CurrentThread == GameMain.MainThread) Remember(join, join.Observe(GameMain.Client));
    }

    internal static void RoundTransitionStarting(ulong generation)
    {
        if (activeContext?.Join is not { } join) return;
        // If transitioning directly from an already-active round without RoundEnded(), fence the old round.
        // If opening from lobby/StartingRound, keep RoundRevision intact so StartingRound packets held for
        // this incoming round are admitted rather than spuriously expired.
        if (join.RoundActive) Interlocked.Increment(ref join.RoundRevision);
        join.RoundActive = true;
    }

    internal static void RoundStarted()
    {
        if (activeContext?.Join is { } join) join.RoundActive = true;
    }

    internal static void RoundEnded()
    {
        if (activeContext?.Join is not { } join) return;
        join.RoundActive = false;
        Interlocked.Increment(ref join.RoundRevision);
    }

    internal static void CloseIngress() => activeContext?.Join.Close();

    private static void TickJoin(GameClient __instance)
    {
        if (activeContext?.Join is not { } join || Thread.CurrentThread != GameMain.MainThread) return;
        var session = join.Observe(__instance);
        Remember(join, session);
        join.Tick(session);
    }

    private static void Joined(GameClient __instance)
    {
        if (activeContext?.Join is { } join) Remember(join, join.Observe(__instance));
    }

    private static void Leaving(GameClient __instance, PeerDisconnectPacket __0)
    {
        if (activeContext?.Join is not { } join || join.Current is not { } session ||
            !ReferenceEquals(session.Client, __instance) || !ReferenceEquals(session.Peer, __instance.ClientPeer)) return;
        join.Disconnect(session);
        if (Thread.CurrentThread != GameMain.MainThread || !session.Remembered || __0.ShouldAttemptReconnect ||
            __0.DisconnectReason == DisconnectReason.ServerFull || Screen.Selected is ModDownloadScreen ||
            AssetLifecycle.Readiness.Blocked) return;
        try { AssetLifecycle.ForgetServer(__instance); }
        catch (Exception error) { ModLog.Warning("Vostok reconnect cleanup: " + error.GetType().Name); }
    }

    private static void InstallJoinHooks(Harmony harmony)
    {
        var client = typeof(GameClient);
        harmony.Patch(AccessTools.Method(client, nameof(GameClient.Update), new[] { typeof(float) }),
            prefix: ModuleHost.Bind(typeof(VostokNet), nameof(TickJoin)));
        harmony.Patch(AccessTools.Method(client, "OnConnectionInitializationComplete", Type.EmptyTypes),
            postfix: ModuleHost.Bind(typeof(VostokNet), nameof(Joined)));
        harmony.Patch(AccessTools.Method(client, "OnClientPeerDisconnect", new[] { typeof(PeerDisconnectPacket) }),
            prefix: ModuleHost.Bind(typeof(VostokNet), nameof(Leaving)));
    }
}
