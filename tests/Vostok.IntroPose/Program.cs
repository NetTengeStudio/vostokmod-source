using Vostok.Core;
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
