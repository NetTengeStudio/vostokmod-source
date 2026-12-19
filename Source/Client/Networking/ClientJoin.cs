using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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

        internal readonly record struct Ingress(JoinedPeer Session, int Round, bool RoundExpected, long Stamp);

        private readonly record struct OffThreadPacket(byte[] Data, int FirstBit, int EndBit, Ingress Origin, RoundScope Scope);

        // Orders admission versus disconnect/round changes. Never held while invoking a domain handler.
        private readonly object ingressGate = new();
        private readonly System.Collections.Generic.Queue<OffThreadPacket> offThreadQueue = new();
        private int offThreadBytes;
        private bool startingRound;

        internal volatile bool Attached, RoutesValid, ProfileRouteReady, Loaded, RoundActive, Closing;
        internal int RoundRevision;
        private JoinedPeer current;
        internal JoinedPeer Current => Volatile.Read(ref current);

        internal bool HasOffThreadPending { get { lock (ingressGate) return offThreadQueue.Count > 0; } }

        internal Ingress Capture(GameClient client, NetworkConnection sender, bool nativeCallback = false)
        {
            bool mainThread = Thread.CurrentThread == GameMain.MainThread;
            lock (ingressGate)
            {
                var session = mainThread ? Observe(client) : Current;
                if (Closing || session == null || !session.Current || !ReferenceEquals(client, session.Client) ||
                    (!ReferenceEquals(sender, session.Connection) &&
                        !(nativeCallback && mainThread && MatchesSessionSender(sender, session)))) return default;

                if (mainThread) ObserveRoundPhase(session);
                return new Ingress(session, RoundRevision, RoundActive || startingRound, Stopwatch.GetTimestamp());
            }
        }

        // Must run under ingressGate. A failed native startup can go back to lobby without a module RoundEnd.
        private void ObserveRoundPhase(JoinedPeer session)
        {
            bool starting = session.Client.RoundStarting;
            if (startingRound && !starting && !RoundActive) FenceRound();
            startingRound = starting;
        }

        internal bool CanDispatch(in Ingress origin, RoundScope scope)
        {
            lock (ingressGate) return IsCurrent(origin, scope);
        }

        private bool IsCurrent(in Ingress origin, RoundScope scope) =>
            !Closing && origin.Session != null && ReferenceEquals(origin.Session, Current) && origin.Session.Current &&
            (scope != RoundScope.ActiveRound || origin.Round == RoundRevision);

        internal void EnqueueOffThread(IReadMessage inc) =>
            EnqueueDeferred(inc, Capture(GameMain.Client, inc?.Sender), onlyBehind: false);

        internal bool EnqueueDeferred(IReadMessage inc, in Ingress origin, bool onlyBehind)
        {
            lock (ingressGate)
            {
                if (onlyBehind && offThreadQueue.Count == 0) return false;
                if (inc?.Buffer is not { } backing || !IsCurrent(origin, RoundScope.Session))
                {
                    TransportMetrics.RecordOffThreadDropped();
                    return true;
                }
                int start = inc.BitPosition;
                bool header = VostokNetProtocol.TryReadEnvelopeHeader(inc, out _, out ushort key);
                inc.BitPosition = start;
                if (!header) { TransportMetrics.RecordMalformed(); return true; }
                RoundScope scope = ChannelRegistry.ScopeOf(key);
                long end = VostokNetProtocol.GetEffectiveBitLimit(inc);
                if (start < 0 || end <= start || !IsCurrent(origin, scope))
                {
                    TransportMetrics.RecordOffThreadDropped();
                    return true;
                }
                int offset = start >> 3;
                int bits = checked((int)(end - 8L * offset));
                int len = (int)((bits + 7L) >> 3);
                if (offThreadQueue.Count >= OffThreadLimit || len > OffThreadByteLimit - offThreadBytes)
                {
                    TransportMetrics.RecordOffThreadDropped();
                    ModLog.RateLimited("net.offthread.drop", $"deferred ingress queue full (count={offThreadQueue.Count}, bytes={offThreadBytes})");
                    return true;
                }
                byte[] copy = new byte[len];
                backing.AsSpan(offset, len).CopyTo(copy);
                offThreadQueue.Enqueue(new OffThreadPacket(copy, start & 7, bits, origin, scope));
                offThreadBytes += len;
                TransportMetrics.RecordOffThreadQueued();
                return true;
            }
        }

        // Hold the original receipt time and round, even if a packet changed defer queues before being parsed.
        internal void Hold(in Ingress origin, IReadMessage inc, int start, int payloadBytes, ChannelRouter.RouteSnapshot routes,
            VostokNetHeader kind, ushort channel, RoundScope scope, bool requiresRound)
        {
            lock (ingressGate)
            {
                if (!IsCurrent(origin, scope)) return;
                var inbox = origin.Session.Inbox;
                lock (inbox) inbox.Hold(inc, start, payloadBytes, routes, kind, channel, origin.Round, scope, requiresRound, origin.Stamp);
            }
        }

        internal void DrainOffThread(JoinedPeer session, int maxPackets = 32)
        {
            if (Thread.CurrentThread != GameMain.MainThread || session == null || Screen.Selected is ModDownloadScreen) return;
            while (maxPackets-- > 0)
            {
                OffThreadPacket pkt;
                lock (ingressGate)
                {
                    if (Closing || !ReferenceEquals(session, Current) || !session.Current) return;
                    if (offThreadQueue.Count == 0) return;
                    if (Stage(session) != JoinStage.Ready && session.Inbox.Count >= JoinInbox.PacketLimit) return;
                    pkt = offThreadQueue.Dequeue();
                    offThreadBytes -= pkt.Data.Length;
                    if (!IsCurrent(pkt.Origin, pkt.Scope)) { TransportMetrics.RecordOffThreadDropped(); continue; }
                }
                if (Stopwatch.GetTimestamp() - pkt.Origin.Stamp >= JoinInbox.Lifetime)
                {
                    TransportMetrics.RecordOffThreadDropped();
                    ModLog.RateLimited("net.offthread.ttl", "expired deferred client packet past TTL");
                    continue;
                }
                JoinStage stage = Stage(session);
                if (stage is JoinStage.Blocked or JoinStage.MissingRoute or JoinStage.ProtocolMismatch or JoinStage.Closing)
                {
                    TransportMetrics.RecordOffThreadDropped();
                    continue;
                }
                session.SawServerPacket = true;
                using var lease = ThreadLocalScratchPool.AcquireRead(0, needReader: true);
                lease.Reader.Reset(pkt.Data, pkt.EndBit, pkt.Origin.Session.Connection);
                lease.Reader.BitPosition = pkt.FirstBit;
                bool hold = stage != JoinStage.Ready || session.Inbox.Count != 0 || session.Draining;
                DispatchClientPacket(lease.Reader, this, pkt.Origin, hold);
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
            lock (ingressGate)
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
        }

        internal void Disconnect(JoinedPeer session)
        {
            lock (ingressGate)
            {
                if (session == null || !ReferenceEquals(Current, session)) return;
                Volatile.Write(ref current, null);
                RoundActive = startingRound = false;
                RoundRevision++;
                offThreadQueue.Clear();
                offThreadBytes = 0;
                lock (session.Inbox) session.Inbox.Clear();
            }
        }

        // A direct round replacement fences the active epoch; initial startup preserves its held frames.
        internal void StartRound(bool replace)
        {
            lock (ingressGate)
            {
                if (Closing) return;
                if (replace && RoundActive) FenceRound();
                RoundActive = true;
            }
        }

        internal void EndRound()
        {
            lock (ingressGate)
            {
                RoundActive = startingRound = false;
                FenceRound();
            }
        }

        private void FenceRound()
        {
            RoundRevision++;
            for (int i = offThreadQueue.Count; i > 0; i--)
            {
                var pending = offThreadQueue.Dequeue();
                if (pending.Scope == RoundScope.ActiveRound)
                {
                    offThreadBytes -= pending.Data.Length;
                    TransportMetrics.RecordOffThreadDropped();
                }
                else offThreadQueue.Enqueue(pending);
            }
            if (Current?.Inbox is { } inbox)
            {
                lock (inbox) inbox.DropOldRound(RoundRevision);
            }
        }

        internal void Close()
        {
            lock (ingressGate)
            {
                Closing = true;
                Disconnect(Current);
            }
        }

        internal void Tick(JoinedPeer session)
        {
            if (session == null || session.Draining || Screen.Selected is ModDownloadScreen) return;
            lock (ingressGate)
            {
                if (Closing || !ReferenceEquals(session, Current) || !session.Current) return;
                ObserveRoundPhase(session);
            }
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
                            DispatchClientPacket(lease.Reader, this, new Ingress(session, packet.Round, packet.RequiresRound, packet.Stamp), hold: false);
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

    internal static void RoundTransitionStarting(ulong generation) => activeContext?.Join.StartRound(replace: true);

    internal static void RoundStarted() => activeContext?.Join.StartRound(replace: false);

    internal static void RoundEnded() => activeContext?.Join.EndRound();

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

    private sealed class NativeDeferredIngress(ClientJoin.Ingress origin)
    {
        internal readonly ClientJoin.Ingress Origin = origin;
    }

    private readonly record struct NativeIngress(IReadMessage Message, ClientJoin.Ingress Origin);
    private static readonly ConditionalWeakTable<IReadMessage, NativeDeferredIngress> nativePending = new();
    [ThreadStatic] private static NativeIngress nativeIngress;

    // Native can replay the same IReadMessage after STARTGAMEFINALIZE. Record only our plugin envelopes
    // and restore the cursor; vanilla still owns what to queue, read and disconnect.
    private static void CaptureNativeIngress(GameClient __instance, IReadMessage __0, out NativeIngress __state)
    {
        __state = nativeIngress;
        nativeIngress = default;
        var ctx = activeContext;
        if (ctx == null || ctx.PluginHash == 0 || __0 == null || !VostokNetProtocol.HasBits(__0, 40)) return;

        int start = __0.BitPosition;
        try
        {
            try
            {
                if (__0.ReadByte() != (byte)ServerPacketHeader.PLUGIN_CUSTOM ||
                    !VostokNetProtocol.TryMatchPluginHash(__0, ctx.PluginHash)) return;
                nativeIngress = new NativeIngress(__0, default);
            }
            finally { __0.BitPosition = start; }

            if (nativePending.TryGetValue(__0, out var saved))
            {
                nativeIngress = new NativeIngress(__0, saved.Origin);
                return;
            }
            var origin = ctx.Join.Capture(__instance, __0.Sender, nativeCallback: true);
            // Keep even an unbound receipt as a tombstone: a later peer must not claim it.
            if (__instance.RoundStarting)
                nativePending.GetValue(__0, _ => new NativeDeferredIngress(origin));
            nativeIngress = new NativeIngress(__0, origin);
        }
        catch (Exception ex) when (!FaultPolicy.IsFatal(ex))
        {
            ModLog.RateLimited("net.native.receipt", $"failed to observe native plugin receipt: {ex.GetType().Name}");
        }
    }

    private static void RestoreNativeIngress(NativeIngress __state) => nativeIngress = __state;

    private static void InstallJoinHooks(Harmony harmony)
    {
        var client = typeof(GameClient);
        harmony.Patch(AccessTools.Method(client, "ReadDataMessage", new[] { typeof(IReadMessage) }),
            prefix: ModuleHost.Bind(typeof(VostokNet), nameof(CaptureNativeIngress)),
            finalizer: ModuleHost.Bind(typeof(VostokNet), nameof(RestoreNativeIngress)));
        harmony.Patch(AccessTools.Method(client, nameof(GameClient.Update), new[] { typeof(float) }),
            prefix: ModuleHost.Bind(typeof(VostokNet), nameof(TickJoin)));
        harmony.Patch(AccessTools.Method(client, "OnConnectionInitializationComplete", Type.EmptyTypes),
            postfix: ModuleHost.Bind(typeof(VostokNet), nameof(Joined)));
        harmony.Patch(AccessTools.Method(client, "OnClientPeerDisconnect", new[] { typeof(PeerDisconnectPacket) }),
            prefix: ModuleHost.Bind(typeof(VostokNet), nameof(Leaving)));
    }
}
