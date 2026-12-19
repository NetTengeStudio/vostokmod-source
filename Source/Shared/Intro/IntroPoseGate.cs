using System;
using Vostok.Core;
using Vostok.Net;

namespace Vostok.Intro;

/// <summary>The arrival must publish a measured pose before asking a client to present it.</summary>
internal static class IntroPoseGate
{
    // A round's accepted server cursor survives terminal/Idle and local timeouts.
    // Two sends may share one simulation timestamp; in that case sequence orders them.
    internal static bool Accepts(in IntroSnapshot next, in IntroSnapshot last, bool hasLast)
    {
        if (next.Epoch == 0 || !double.IsFinite(next.ServerTime) || next.ServerTime < 0) return false;
        if (!hasLast) return true;
        if (next.ServerTime < last.ServerTime) return false;
        if (next.Epoch != last.Epoch) return unchecked((int)(next.Epoch - last.Epoch)) > 0;
        if (unchecked((int)(next.Sequence - last.Sequence)) <= 0) return false;
        return next.State == IntroState.Idle || next.State >= last.State;
    }

    internal static bool CanReceive(in IntroSnapshot next, in IntroSnapshot last, bool onStation,
        bool sameRound, bool hasSnapshot, bool done, out bool newScene)
    {
        bool hasCursor = sameRound && hasSnapshot;
        newScene = !hasCursor || next.Epoch != last.Epoch;
        return onStation && Accepts(in next, in last, hasCursor) &&
            (!sameRound || !done || hasCursor && newScene);
    }

    internal static bool IsPosition(Vec2 p) =>
        float.IsFinite(p.X) && float.IsFinite(p.Y) && (p.X != 0f || p.Y != 0f);

    internal static bool HasBaseline(in IntroSnapshot s) =>
        s.HeliItemId != 0 && IsPosition(new Vec2(s.X, s.Y)) &&
        float.IsFinite(s.Vx) && float.IsFinite(s.Vy);

    internal static bool CanPresent(in IntroSnapshot s, Vec2 bodyPosition, bool localPoseReady) =>
        localPoseReady && !s.Skipped && s.State is >= IntroState.Preparing and <= IntroState.Handoff &&
        HasBaseline(in s) && IsPosition(bodyPosition);

    internal static bool TryWrite(WireWriter writer, in IntroSnapshot s)
    {
        if (s.HeliItemId != 0 ? !HasBaseline(in s) :
            s.State is >= IntroState.Preparing and <= IntroState.Handoff)
        {
            writer.Clear();
            return false;
        }
        IntroWire.WriteSnapshot(writer, in s);
        return true;
    }

    // Camera look-ahead is derived from the same world draw pose as the sprite,
    // not from a second clock or from a transform in another submarine frame.
    internal static Vec2 DrawVelocity(Vec2 previous, Vec2 current, float dt, bool sameFrame)
    {
        if (!sameFrame || !float.IsFinite(dt) || dt <= 0f || dt > .25f) return default;
        Vec2 delta = current - previous;
        return delta.LengthSquared() >= 4f ? default : delta / dt;
    }
}
