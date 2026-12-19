"""Static adapter sentinel; never claims to run the engine, graphics or player controls."""
from pathlib import Path
root = Path(__file__).resolve().parents[2] / "Source"
client = (root / "Client/Intro/IntroDirectorClient.cs").read_text()
motion = (root / "Shared/Vehicles/BOV/Presentation/VehicleMotionChannel.cs").read_text()
overlay = (root / "Client/Cinematics/CinematicOverlay.cs").read_text()
def section(src, begin, end):
    return src[src.index(begin):src.index(end, src.index(begin)+len(begin))]
receive = section(client, "private static void ReceiveSnapshotInternal", "internal static void Update(")
assert receive.index("if (!onStation)") < receive.index("IntroPoseGate.CanReceive(") < receive.index("boundRoundGeneration = roundGen;")
terminal = section(receive, "if (s.State == IntroState.Idle ||", "double now = Now;")
assert terminal.index("latest = s;") < terminal.index("CompleteIntro(")
update = section(client, "internal static void Update(", "internal static void PrepareFrame(")
assert update.index("if (!IntroDirectorServer.OnStation)") < update.index("cameraOwned = true;")
assert update.index("!TryResolveSubject(out _)") < update.index('GracefulSkip("airframe pose unavailable")') < update.index("cameraOwned = true;")
assert update.index("&& TryResolveSubject(out _)") < update.index("cameraOwned = true;")
assert "VehicleMotionChannel.HasAppliedPose(item)" in section(client,"private static bool TryResolveSubject", "private static void UpdateDoorHold")
release = section(client,"private static void ReleaseCamera()", "private static void GracefulSkip(")
assert all(x in release for x in ("cameraOwned = false;", "GUI.DisableHUD = false;", "CinematicOverlay.EndArrival();", "ResumeMovement("))
assert all("ReleaseCamera();" in part for part in (section(client,"private static void CompleteIntro", "internal static void Reset()"),client[client.index("internal static void Reset()"):]))
assert "Reset();" in section(overlay,"internal static void EndArrival()", "internal static bool IntroTextPending")
assert "bool BlocksInput => cameraOwned;" in client
rx = section(motion,"private static void Receive(IReadMessage msg)", "internal static bool HasAuthority(Item item)")
assert rx.index("slot.Order.TryAdvance(") < rx.index("slot.Buffer.Clear()") < rx.index("slot.Buffer.Push(")
fallback = section(motion,"private static bool UpdateNativeBaseline","private static void CommitPose")
assert fallback.index("slot.Baseline.TryTake(") < fallback.index("body.CorrectPosition(") < fallback.index("slot.Order.FenceNative(sample.Timestamp);")
assert "double now = Lidgren.Network.NetTime.Now;" in section(motion,"internal static void SendFleet(", "#else")
print("PASS static production wiring: map/loss/terminal -> release veil+input; gate before pose buffer clear; native send clock and post-commit fence")

server = (root / "Shared/Intro/IntroDirectorServer.cs").read_text()
assert 'Finish("airframe unavailable")' in server
assert "IntroCrewCleanup.Drain(crew" in section(server, "private static void ReleaseAllPeople()", "private static void ReleaseHelicopter")
assert "ReleaseAllPeople();" in section(server, "private static void Finish(", "private static bool IsCharacterDisconnected")
print("PASS static authority wiring: lost airframe -> Finish -> per-passenger lease cleanup")
