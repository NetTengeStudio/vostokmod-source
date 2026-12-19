using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using Vostok.People;
using Vostok.Net;
#if CLIENT
using System.Net;
using System.Collections.Immutable;
using System.Threading;
using HarmonyLib;
using Vostok.Assets;
#endif

namespace Vostok.Core;

internal static class FirstJoinChecks
{
    internal static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    private static void Main()
    {
#if CLIENT
        VostokNet.CheckJoin();
#else
        var server = new PeopleServer(new ProfileStore());
        var reply = new WireWriter(1024);
        var request = new WireWriter(64);
        request.U8(PeopleServer.Proto);
        request.U8((byte)PeopleOp.Book);
        request.U64(1);
        request.U64(2);
        request.Var(1);
        var first = new PipeConnection(Option.None);
        var replacement = new PipeConnection(Option.None);
        var delayed = new PipeConnection(Option.None);
        PeopleServer.Header(reply, new PeopleReply { Request = 1, Op = PeopleOp.Book, Result = PeopleError.RateLimited });
        Require(!PeopleHost.FirstBook(delayed, PeopleOp.Book, reply.Span), "rate-limited reply must not refresh");
        foreach (var connection in new[] { first, replacement, delayed })
        {
            for (uint sequence = 1; sequence <= 2; sequence++)
            {
                Require(server.Handle(1, connection, 5, sequence, request.Span, sequence, reply, out var op), "accepted profile request");
                Require(!PeopleHost.FirstBook(connection, PeopleOp.Select, reply.Span), "only Book may refresh");
                Require(PeopleHost.FirstBook(connection, op, reply.Span) == (sequence == 1), "one refresh per actual connection");
            }
        }
        Console.WriteLine("PASS 3 accepted Book fixtures, refresh once per connection, repeat suppressed, quota retained");
#endif
    }
}

#if CLIENT
public static partial class VostokNet
{
    private static void Require(bool ok, string description) => FirstJoinChecks.Require(ok, description);

    private static T Empty<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static ClientPeer NewPeer(bool p2p = false)
    {
        ClientPeer peer = p2p ? Empty<P2PClientPeer>() : Empty<LidgrenClientPeer>();
        peer.ServerConnection = new PipeConnection(Option.None);
        peer.isActive = true;
        peer.ContentPackageOrderReceived = true;
        return peer;
    }

    private static void SetPhase(AssetPhase phase)
    {
        var cycle = new AssetCycle();
        cycle.Request();
        if (phase != AssetPhase.Pending)
        {
            Require(cycle.Begin(out var ticket), "begin assets");
            Require(cycle.Complete(ticket, phase == AssetPhase.Ready, phase == AssetPhase.Blocked), "publish assets");
        }
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        typeof(AssetLifecycle).GetField("cycle", flags).SetValue(null, cycle);
        typeof(AssetLifecycle).GetField("mounted", flags).SetValue(null, true);
        Require(AssetLifecycle.Readiness.Phase == phase, "passive asset snapshot");
    }

    private const uint TestHash = 0x11223344;
    private const string Word = "join.test.word", Span = "join.test.span", Bytes = "join.test.bytes", Frame = "join.test.frame";
    private static long checksum;
    private static int received;
    private static byte[] retained;
    private static bool badFrame;

    private static void Got(int value)
    {
        checksum = unchecked(checksum * 10 + value);
        received++;
    }

    private static void Routes()
    {
        Receive(Word, ByteWord, static value => Got((int)value));
        ReceiveSpan(Span, VostokNetProtocol.MaxPayloadBytes, static bytes => Got(bytes[0]));
        ReceiveBytes(Bytes, 128, static bytes => { retained = bytes; Got(bytes[0]); });
        ReceiveFrame(Frame, static message =>
        {
            if (message.LengthBits != 13 || (message.Buffer[1] & 0xE0) != 0 ||
                !ReferenceEquals(message.Sender, GameMain.Client.ClientPeer.ServerConnection)) badFrame = true;
            Got(message.ReadByte());
        });
    }

    private static BoundedReadMessage Fixture(string id, byte value, int bytes = 1, uint hash = TestHash)
    {
        var msg = new WriteOnlyMessage();
        VostokNetHeader kind = id == Word ? VostokNetHeader.ModWord : id == Frame ? VostokNetHeader.BitFrame : VostokNetHeader.ModServerBytes;
        msg.WriteUInt32(hash);
        msg.WriteRangedInteger((int)kind, VostokNetProtocol.MinHeader, VostokNetProtocol.MaxHeader);
        msg.WriteUInt16(HashChannel(id));
        if (kind == VostokNetHeader.ModWord) msg.WriteUInt32(value);
        else if (kind == VostokNetHeader.BitFrame)
        {
            msg.WriteVariableUInt32(13);
            msg.WriteByte(value);
            msg.WriteByte(0x1F);
        }
        else
        {
            msg.WriteVariableUInt32((uint)bytes);
            msg.WriteByte(value);
            if (bytes > 1) msg.WriteBytes(new byte[bytes - 1], 0, bytes - 1);
        }
        var result = new BoundedReadMessage();
        result.Reset(msg.Buffer, msg.LengthBits, GameMain.Client.ClientPeer.ServerConnection);
        return result;
    }

    private static void Deliver(BoundedReadMessage packet)
    {
        packet.BitPosition = 0;
        PluginData.ClientRead(packet);
    }

    private static void Feed(string id, byte value)
    {
        var message = Fixture(id, value);
        Deliver(message);
        message.Buffer.AsSpan().Clear();
        message.Clear();
    }

    private static void Startup(GameClient client, ClientJoin join)
    {
        var session = join.Current;
        var inbox = session.Inbox;
        var foreign = Fixture(Word, 1, hash: TestHash + 1);
        Require(FastClientReadPrefix(foreign) && foreign.BitPosition == 0, "another plugin retains its cursor");
        Feed("join.test.unknown", 1);
        Require(inbox.Count == 0, "unknown routes are never retained");
        Feed(Word, 1);
        Require(join.Stage(session) == JoinStage.Registering && inbox.Count == 1, "known route before barrier");
        PeopleClient.Attach();
        RoutesAttached();
        Require(ClientRoutesReady && join.Stage(session) == JoinStage.Content, "attached, awaiting content");
        Feed(Span, 2);
        ClientContentLoaded();
        Feed(Bytes, 3);
        Feed(Frame, 4);
        TickJoin(client);
        Require(join.Stage(session) == JoinStage.Applying && received == 0 && inbox.Count == 4, "hot-apply owns 4 early packets");
        SetPhase(AssetPhase.Ready);
        Feed(Word, 5);
        Require(received == 0 && inbox.Count == 5, "no overtaking and no callback-stack drain");
        TickJoin(client);
        Require(received == 5 && checksum == 12345 && retained[0] == 3 && !badFrame && inbox.Count == 0 &&
            inbox.Bytes == 0 && session.WasReady, "ordered live word/span/owned bytes/13-bit frame replay");
        TickJoin(client);
        Require(received == 5, "no duplicate callbacks");
        Require(ReferenceEquals(join.Observe(client), session) && session.Next(Word) == 1 && session.Next(Word) == 2, "one session per live peer");
        Console.WriteLine("PASS registration → content → hot-apply → ordered delivery, owned bytes and sender identity");
    }

    private static void DeferredFifo(GameClient client, ClientJoin join)
    {
        int before = received;
        long prefix = checksum;

        // Start with a known native-bound packet in JoinInbox (assets pending).
        SetPhase(AssetPhase.Pending);
        Feed(Word, 6);
        Require(join.Current.Inbox.Count == 1, "first receipt held before assets complete");
        var deferred = Fixture(Word, 7);
        Exception receiveError = null;
        var thread = new Thread(() =>
        {
            try { Deliver(deferred); }
            catch (Exception error) { receiveError = error; }
        });
        thread.Start();
        thread.Join();
        if (receiveError != null) throw new InvalidOperationException("deferred test callback failed", receiveError);
        Require(join.HasOffThreadPending && received == before, "valid off-main receipt waits for the main thread");

        SetPhase(AssetPhase.Ready);
        Feed(Word, 8);
        var unbound = Fixture(Word, 9);
        unbound.Reset(unbound.Buffer, unbound.LengthBits, null);
        Deliver(unbound);
        Require(received == before, "ready main-thread receipt cannot pass either older queue");
        TickJoin(client);
        Require(received == before + 3 && checksum == unchecked(prefix * 1000 + 678) &&
            join.Current.Inbox.Count == 0 && !join.HasOffThreadPending,
            "known sender: held → off-main → ready-main is FIFO; unknown null sender is never delivered");
        TickJoin(client);
        Require(received == before + 3, "deferred receipts delivered exactly once");
        Console.WriteLine("PASS native PluginData dispatch: held/off-main/ready-main FIFO on bound connection");
    }

    private static void Boundaries(GameClient client, ClientJoin join)
    {
        var session = join.Current;
        var inbox = session.Inbox;
        int before = received;
        SetPhase(AssetPhase.Pending);
        Feed(Frame, 1);
        Feed(Span, 2);
        Feed(Word, 3);
        ReceiveFrame(Frame, null);
        ReceiveSpan(Span, 16, static _ => Got(9));
        SetPhase(AssetPhase.Ready);
        TickJoin(client);
        Require(received == before + 1 && checksum % 10 == 3, "missing and changed receivers cannot inherit a packet");
        Routes();
        SetPhase(AssetPhase.Pending);
        var small = Fixture(Word, 1);
        for (int i = 0; i < JoinInbox.PacketLimit + 1; i++) Deliver(small);
        Require(inbox.Count == JoinInbox.PacketLimit && inbox.Dropped == 1, "bounded count");
        SetPhase(AssetPhase.Ready);
        TickJoin(client);
        Require(inbox.Count == JoinInbox.PacketLimit - 32, "bounded per-tick drain");
        for (int i = 0; i < 3; i++) TickJoin(client);
        Require(inbox.Count == 0 && inbox.Bytes == 0 && received == before + 1 + JoinInbox.PacketLimit, "count bounded FIFO drains once");
        SetPhase(AssetPhase.Pending);
        var maximum = Fixture(Span, 4, VostokNetProtocol.MaxPayloadBytes);
        for (int i = 0; i < 5; i++) Deliver(maximum);
        Require(inbox.Count > 0 && inbox.Count < 5 && inbox.Bytes <= JoinInbox.ByteLimit, "bounded actual backing capacity");
        inbox.Expire(Stopwatch.GetTimestamp() + JoinInbox.Lifetime, join.RoundRevision);
        Require(inbox.Count == 0 && inbox.Bytes == 0, "bounded lifetime");
        Feed(Word, 6);
        SetPhase(AssetPhase.Blocked);
        TickJoin(client);
        Feed(Word, 7);
        Require(inbox.Count == 0 && join.Stage(session) == JoinStage.Blocked, "failed hot-apply purges pending data");
        SetPhase(AssetPhase.Ready);
        client.roundInitStatus = GameClient.RoundInitStatus.Starting;
        Feed(Word, 8);
        RoundStarted();
        TickJoin(client);
        Require(inbox.Count == 1, "native round startup still pending");
        client.roundInitStatus = GameClient.RoundInitStatus.Started;
        TickJoin(client);
        Require(inbox.Count == 0 && received == before + 2 + JoinInbox.PacketLimit, "round delivery after module start");
        var blocked = new VostokRuntimeReadiness(AssetPhase.Blocked, 3, true);
        Require(join.Stage(blocked, false, true, false) == JoinStage.Blocked &&
            join.Stage(blocked, false, true, session.WasReady) == JoinStage.Ready, "never skip first apply, do not stop an admitted round");
        SetPhase(AssetPhase.Pending);
        Feed(Frame, 1);
        RoundEnded();
        SetPhase(AssetPhase.Ready);
        TickJoin(client);
        Require(inbox.Count == 0 && received == before + 2 + JoinInbox.PacketLimit && session.Next(Word) == 3,
            "round fence without resetting connection nonce/sequence");
        client.roundInitStatus = GameClient.RoundInitStatus.Starting;
        Feed(Frame, 2);
        client.roundInitStatus = GameClient.RoundInitStatus.Interrupted;
        TickJoin(client);
        Require(inbox.Count == 0 && received == before + 2 + JoinInbox.PacketLimit, "cancelled round cannot leak into lobby");
        Console.WriteLine($"PASS route drift, failure, round fence, FIFO limits {JoinInbox.PacketLimit} packets/{JoinInbox.ByteLimit} B/30 s");
    }

    private static void Reconnect(GameClient client, ClientJoin join)
    {
        var previous = join.Current;
        int before = received;
        SetPhase(AssetPhase.Pending);
        Feed(Word, 3);
        var stale = Fixture(Word, 4);
        client.ClientPeer = NewPeer();
        Joined(client);
        var next = join.Current;
        Require(!ReferenceEquals(previous, next) && !previous.Current && previous.Inbox.Count == 0 &&
            next.Next(Word) == 1 && next.Nonce != 0 && !next.WasReady, "same client, new peer epoch");
        SetPhase(AssetPhase.Ready);
        Deliver(stale);
        Feed(Word, 5);
        TickJoin(client);
        Require(received == before + 1, "old sender rejected while ready");
        SetPhase(AssetPhase.Pending);
        Feed(Word, 2);
        client.ClientPeer.ServerConnection = new PipeConnection(Option.None);
        TickJoin(client);
        Require(next.Inbox.Count == 0 && !next.Current && !join.Current.WasReady, "new server connection under same peer");
        Feed(Word, 7);
        var ending = join.Current;
        client.ClientPeer.isActive = false;
        Leaving(client, PeerDisconnectPacket.WithReason(DisconnectReason.Disconnected));
        Require(join.Current == null && ending.Inbox.Count == 0 && !IsClientConnected, "disconnect cleanup");
        client.ClientPeer = NewPeer();
        client.connected = false;
        TickJoin(client);
        Require(join.Current == null, "handshake has not completed");
        client.connected = true;
        SetPhase(AssetPhase.Ready);
        TickJoin(client);
        Require(join.Current != null && received == before + 1, "recovery after disconnect");
        Console.WriteLine("PASS native peer/connection replacement, disconnect and repeat join");
    }

    private static void Book(GameClient client)
    {
        var package = Empty<RegularPackage>();
        package.Hash = Md5Hash.CalculateForString("Vostok legitimate first book", Md5Hash.StringHashOptions.BytePerfect);
        typeof(ModAssets).GetProperty("Package", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, package);
        var listed = new ServerContentPackage { IsMandatory = true, Hash = package.Hash };
        var other = new ServerContentPackage { IsMandatory = true, Hash = Md5Hash.CalculateForString("Other package", Md5Hash.StringHashOptions.BytePerfect) };
        var peer = NewPeer(true);
        client.ClientPeer = peer;
        peer.ServerContentPackages = ImmutableArray.Create(other);
        TransportMetrics.Reset();
        TickJoin(client);
        PeopleClient.RequestBook();
        Require(!ServerRequiresMod(client) && TransportMetrics.FormatSummary(0).Contains("tx 0 "), "no Book sent to different server");
        peer = NewPeer(true);
        client.ClientPeer = peer;
        peer.ServerContentPackages = ImmutableArray.Create(listed);
        Screen.Selected = Empty<ModDownloadScreen>();
        PeopleClient.RequestBook();
        TickJoin(client);
        Require(ServerRequiresMod(client) && TransportMetrics.FormatSummary(0).Contains("tx 0 "), "download boundary");
        Screen.Selected = Empty<NetLobbyScreen>();
        SetPhase(AssetPhase.Pending);
        PeopleClient.RequestBook();
        TickJoin(client);
        Require(TransportMetrics.FormatSummary(0).Contains("tx 0 "), "first Book held until hot apply");
        SetPhase(AssetPhase.Ready);
        PeopleClient.RequestBook();
        TickJoin(client);
        TickJoin(client);
        Require(TransportMetrics.FormatSummary(0).Contains("tx 1 "), "no duplicate Book after lobby selection");
        int revision = PeopleClient.BookRevision;
        client.ClientPeer = NewPeer(true);
        client.ClientPeer.ServerContentPackages = ImmutableArray.Create(listed);
        Joined(client);
        TickJoin(client);
        TickJoin(client);
        Require(TransportMetrics.FormatSummary(0).Contains("tx 2 ") && PeopleClient.BookRevision > revision, "one Book after peer-only reconnect");
        Require(PeopleClient.BookRevision == revision + 1, "stable peer keeps active profile scope");
        Console.WriteLine("PASS same client: verified package Book once, repeat suppressed, peer replacement once without Select (no socket)");
        Screen.Selected = null;
        ModAssets.Release();
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Allocations(GameClient client)
    {
        var word = Fixture(Word, 1);
        var span = Fixture(Span, 2);
        var frame = Fixture(Frame, 3);
        const int samples = 30240;
        void Cycle(bool buffering)
        {
            if (buffering) client.roundInitStatus = GameClient.RoundInitStatus.Starting;
            Deliver(word);
            Deliver(span);
            Deliver(frame);
            if (buffering) client.roundInitStatus = GameClient.RoundInitStatus.Started;
            TickJoin(client);
        }
        RoundStarted();
        foreach (bool buffering in new[] { false, true })
        {
            for (int i = 0; i < 4096; i++) Cycle(buffering);
            int before = received;
            long from = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < samples; i++) Cycle(buffering);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - from;
            Require(received == before + samples * 3 && !badFrame, "all measured callbacks delivered");
            Console.WriteLine($"{(buffering ? "defer/drain" : "ready")} {samples} ticks, {samples * 3} managed callbacks: {allocated} B");
            Require(allocated == 0, "warmed word/span/frame ingress must not allocate");
        }
        RoundEnded();
    }

    internal static void CheckJoin()
    {
        GameMain.MainThread = Thread.CurrentThread;
        var client = Empty<GameClient>();
        GameMain.Client = client;
        client.ClientPeer = NewPeer();
        client.connected = true;
        var ip = new LidgrenEndpoint(IPAddress.Loopback, 27015);
        Require(TryTarget(ip, out var command) && command.NameAndLidgrenEndpointOption.TryUnwrap(out var target)
            && ip.Equals(target.Endpoint), "native IP target");
        var steam = new SteamP2PEndpoint(new SteamId(0x0110000100001234UL));
        Require(TryTarget(steam, out var p2pCommand) && p2pCommand.NameAndP2PEndpointsOption.TryUnwrap(out var p2p)
            && p2p.Endpoints.Length == 1 && steam.Equals(p2p.Endpoints[0]), "native P2P target");
        Require(!TryTarget(new PipeEndpoint(), out _), "no local host relaunch target");
        Console.WriteLine("Native client: " + typeof(GameClient).Assembly.FullName);
        var harmony = new Harmony("vostok.firstjoin.checks");
        try
        {
            InstallJoinHooks(harmony);
            var method = AccessTools.Method(typeof(PluginData), nameof(PluginData.ClientRead), new[] { typeof(IReadMessage) });
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(VostokNet), nameof(FastClientReadPrefix)) { priority = Priority.First });
            activeContext = new MountedContext(TestHash, harmony);
            Mount();
            SetPhase(AssetPhase.Pending);
            var join = activeContext.Join;
            long from = GC.GetAllocatedBytesForCurrentThread();
            TickJoin(client);
            long cost = GC.GetAllocatedBytesForCurrentThread() - from;
            Require(join.Current != null, "peer established");
            Console.WriteLine($"First observed peer: {cost} B");
            Routes();
            Startup(client, join);
            DeferredFifo(client, join);
            Boundaries(client, join);
            Reconnect(client, join);
            Book(client);
            Allocations(client);
            SetPhase(AssetPhase.Pending);
            Feed(Word, 3);
            var closing = join.Current;
            CloseIngress();
            Require(join.Closing && closing.Inbox.Count == 0 && !ClientRoutesReady, "release fence");
            Release();
            Release();
            Require(router.RegisteredChannelCount == 0 && !Harmony.HasAnyPatches(harmony.Id), "no stale handlers or Harmony owners");
            Mount();
            RoutesAttached();
            Require(!ClientRoutesReady, "missing transport cannot be reported ready");
            Console.WriteLine("PASS native PluginData.ClientRead, idempotent release and missing transport; no network or renderer started");
        }
        finally
        {
            CloseIngress();
            Release();
            harmony.UnpatchSelf();
            Screen.Selected = null;
            GameMain.Client = null;
        }
    }
}
#endif
