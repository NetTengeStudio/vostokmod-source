using Vostok.Core;
using Vostok.Vehicles;
using System.Buffers.Binary;
using Vostok.Intro;
using Vostok.Net;

static void Require(bool pass, string message)
{
    if (!pass) throw new InvalidOperationException(message);
}

var writer = new WireWriter(IntroWire.MaximumPacket);
var snapshot = new IntroSnapshot { State = IntroState.Preparing, Epoch = 7, Sequence = 1 };
var live = new Vec2(-282.31f, 19.2f);

// A pending hello must not publish the scene without a live binding.
Require(!IntroPoseGate.TryWrite(writer, in snapshot) && writer.Length == 0, "prebind packet escaped");
snapshot.HeliItemId = 2297;
Require(!IntroPoseGate.TryWrite(writer, in snapshot) && writer.Length == 0, "origin placeholder with an entity escaped");
Require(!IntroPoseGate.CanPresent(in snapshot, live, localPoseReady: true), "missing server baseline opened the view");
snapshot.X = live.X;
snapshot.Y = live.Y;
snapshot.Vx = .55f;
Require(!IntroPoseGate.CanPresent(in snapshot, default, localPoseReady: true), "missing body pose opened the view");
Require(!IntroPoseGate.CanPresent(in snapshot, new Vec2(float.NaN, 1), localPoseReady: true), "NaN body pose opened the view");
Require(IntroPoseGate.TryWrite(writer, in snapshot), "first measured pose was not published");
Require(IntroWire.ReadSnapshot(writer.Span, out var first) && first.HeliItemId == 2297 &&
    first.X == live.X && first.Y == live.Y && first.Vx == .55f, "first published bytes lost the measured pose");
Require(!IntroPoseGate.CanPresent(in first, live, localPoseReady: false), "map placeholder passed as applied MP pose");
Require(IntroPoseGate.CanPresent(in first, live, localPoseReady: true), "measured baseline and body pose did not open the view");
Console.WriteLine("PASS first-pose packet bytes and two-sided presentation gate");

// A rejected attempt must not leave the previous packet in a reused buffer.
snapshot.X = float.NaN;
Require(!IntroPoseGate.TryWrite(writer, in snapshot) && writer.Length == 0, "stale/invalid reusable buffer");
snapshot.X = live.X;
snapshot.Vy = float.PositiveInfinity;
Require(!IntroPoseGate.TryWrite(writer, in snapshot), "invalid velocity was published");
snapshot = new IntroSnapshot { State = IntroState.Completed, Epoch = 7, Sequence = 2 };
Require(IntroPoseGate.TryWrite(writer, in snapshot), "valid terminal was not published");
Require(IntroWire.ReadSnapshot(writer.Span, out var terminal) && terminal.State == IntroState.Completed && terminal.HeliItemId == 0, "terminal with no airframe was suppressed");
Require(!IntroPoseGate.CanPresent(in terminal, live, localPoseReady: true), "terminal packet took over presentation");
Console.WriteLine("PASS rejected-packet buffer and no-airframe terminal");

var before = new Vec2(10, -5);
var after = new Vec2(10.5f, -4.75f);
Require(IntroPoseGate.DrawVelocity(before, after, .125f, true) == new Vec2(4, 2), "look-ahead not from draw poses");
Require(IntroPoseGate.DrawVelocity(before, after, .125f, false) == default, "look-ahead crossed frames");
Require(IntroPoseGate.DrawVelocity(before, new Vec2(18, 19), .125f, true) == default, "look-ahead used a relocation");
Require(IntroPoseGate.DrawVelocity(before, after, 0f, true) == default, "look-ahead advanced while paused");
Require(IntroPoseGate.DrawVelocity(before, after, 1f, true) == default, "look-ahead integrated a backlog");
Console.WriteLine("PASS draw look-ahead; reset on frame change, discontinuity, pause and stall");

// Feed production admission from decoded wire bytes, not local arrival time.
IntroSnapshot last = default;
bool seen = false, done = false;
bool Receive(uint epoch, uint seq, double srv, IntroState state, bool onMap = true)
{
    var snap = new IntroSnapshot { Epoch = epoch, Sequence = seq, ServerTime = srv, State = state };
    IntroWire.WriteSnapshot(writer, in snap);
    Require(IntroWire.ReadSnapshot(writer.Span, out var candidate), "invalid wire");
    if (!IntroPoseGate.CanReceive(in candidate, in last, onMap, true, seen, done, out _)) return false;
    last = candidate; seen = true;
    done = candidate.State is IntroState.Idle or IntroState.Completed || candidate.Skipped;
    return true;
}
Require(!Receive(7, 1, 100, IntroState.Opening, false), "ordinary map admitted an arrival");
Require(Receive(7, 8, 100, IntroState.Completed), "terminal first discarded");
Require(!Receive(7, 7, 99, IntroState.Opening) && !Receive(7, 9, 101, IntroState.Preparing), "terminal-first resurrection");
Require(Receive(8, 1, 101, IntroState.Opening), "new epoch refused");
Require(!Receive(0, 100, 170, IntroState.Idle) && !Receive(7, 20, 200, IntroState.Idle), "delayed control packet closed current epoch");
Require(!Receive(8, 3, 100, IntroState.Handoff) && !Receive(8, 1, 102, IntroState.Idle), "send time or seq rollback");
Require(Receive(8, 2, 101, IntroState.Handoff), "same tick with newer server sequence vanished");
Require(Receive(9, 1, 103, IntroState.Idle) && !Receive(9, 2, 104, IntroState.Preparing), "Idle-before-start replay");
seen = false; done = true;
Require(!Receive(11, 1, 105, IntroState.Preparing), "pre-packet skip reopened");
seen = false; done = false;
Require(Receive(uint.MaxValue,uint.MaxValue,1,IntroState.Opening) && Receive(uint.MaxValue,0,2,IntroState.Opening) &&
        Receive(1,1,3,IntroState.Preparing), "epoch/sequence wrap");
Console.WriteLine("PASS wire admission: non-intro map, pre-snapshot cancel, terminal-first, Idle, duplicate, timestamp and epoch/sequence wrap");

// Same authoritative packet stream is delivered to two independent client states
// at unrelated local clock origins. Native timestamps are only source stamps.
for (int client = 0; client < 2; client++)
{
    double local = client == 0 ? 10 : 9_000_000;
    var baseline = new VehicleNativeBaseline<string>(); var order = new VehicleMotionOrder();
    var proof = new VehicleClockProof(); object peer = new(), alien = new();
    uint h = 0x00010001, h2 = 0x00010002;
    ulong ticket = ulong.MaxValue - 1;
    ulong a = VehicleClockProof.Next(ref ticket), b = VehicleClockProof.Next(ref ticket);
    Require(a == ulong.MaxValue && b == 1, "full ticket range / zero skip");
    Require(!VehicleClockProof.IsProbe(3, VehicleClockProof.Signature) &&
        !VehicleClockProof.IsProbe(0, h) && VehicleClockProof.IsProbe(0, VehicleClockProof.Signature), "legacy item classified as probe");
    var req = new byte[VehicleNativeBaseline.RequestBytes]; var reply = new byte[VehicleNativeBaseline.ReplyBytes];
    BinaryPrimitives.WriteUInt16LittleEndian(req, 3);
    BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(2), h);
    BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(6), a);
    VehicleClockProof.WriteReply(req, reply, 44, 31);
    Require(req.AsSpan().SequenceEqual(reply.AsSpan(0,14)) && BinaryPrimitives.ReadUInt64LittleEndian(reply.AsSpan(6)) == ulong.MaxValue &&
        BinaryPrimitives.ReadSingleLittleEndian(reply.AsSpan(18)) == 31, "old client -> new server v1 echo");
    VehicleClockProof.WriteProbe(req,b);
    bool oldServerCanMatch = BinaryPrimitives.ReadUInt16LittleEndian(req) == 3 && BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(2)) == h;
    Require(!oldServerCanMatch && VehicleClockProof.IsProbe(BinaryPrimitives.ReadUInt16LittleEndian(req),
        BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(2))), "new probe aliases legacy real vehicle");
    VehicleClockProof.WriteReply(req,reply,44,31);
    proof.Start(peer, 1, b, 44, local);
    Require(!proof.Accept(alien, 1, b, 44) && !proof.Accept(peer, 2, b, 44) && !proof.Accept(peer, 1, a, 44) &&
        !proof.Accept(peer, 1, b, 45), "stale proof accepted");
    Require(order.TryAdvance(h, uint.MaxValue - 1, 30, false, out _), "initial motion");
    baseline.Begin(a,44,local);
    baseline.Observe("old-before-marker",30.2f,local+.01);
    Require(baseline.AcceptMarker(a,44,31,local+.02), "full legacy ticket was altered");
    order.FenceNative(31);
    Require(!baseline.TryTake(local+.03,out _), "pre-marker native replay");
    baseline.Observe("equal",31,local+.04);
    Require(!baseline.TryTake(local+.05,out _), "equal timestamp admitted");
    baseline.Observe("native",32,local+.06);
    Require(baseline.TryTake(local+.07,out var sample) && sample == "native","fresh server pose lost");
    baseline.Applied(local+.07); order.FenceNative(32);
    Require(!order.TryAdvance(h2,uint.MaxValue,5000,false,out _), "legacy server's game clock compared to native");
    // Capability arrives last. Its clock claims cannot be obtained by a timeout or unknown peer.
    Require(proof.Accept(peer,1,BinaryPrimitives.ReadUInt64LittleEndian(reply.AsSpan(6)),
        BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(14))), "verified capability not accepted");
    bool clock = proof.Confirmed(peer,1);
    Require(!order.TryAdvance(h2,uint.MaxValue,31.9,clock,out _) &&
        !order.TryAdvance(h2,uint.MaxValue,32.00000001,clock,out _), "reordered native->motion or equal float bucket");
    Require(order.TryAdvance(h2, uint.MaxValue, 32.5, clock, out bool cut) && cut, "fresh return did not rebase");
    Require(!order.TryAdvance(h, uint.MaxValue-1, 32.6, clock, out _) &&
        !order.TryAdvance(h, 0, 32.4, clock, out _), "old slot bypassed tick/server time fence");
    Require(order.TryAdvance(h, 0, 33, clock, out cut) && cut, "wrap/new slot rejected");
    Require(!baseline.NativeLeaseCurrent(local+4), "local expiry extended ownership");
}
Console.WriteLine("PASS two independent replica clocks: native marker, legacy opaque ticket + wrap, scoped proof, post-native ordering, slot change and tick wrap");


// Loss during disembark: one traversal and one actor-restoration callback fail.
// Everyone's input owner must still be released; a second cleanup is harmless.
var passengers = new List<int> { 1, 2, 3 };
var locked = new HashSet<int>(passengers);
int errors = 0;
void ReleaseCrew() => IntroCrewCleanup.Drain(passengers,
    i => { if (i == 3) throw new InvalidOperationException("airframe already gone"); },
    i => { Require(locked.Remove(i), "released twice"); if (i == 2) throw new InvalidOperationException("actor already gone"); },
    _ => errors++);
ReleaseCrew(); ReleaseCrew();
Require(errors == 2 && locked.Count == 0 && passengers.Count == 0, "failed cleanup stranded input");
Console.WriteLine("PASS authority cancellation: failed traversal + actor restoration still release all three leases, cleanup idempotent");
