using System;

namespace Vostok.Vehicles;

// Wire scope is one bounded request/reply, not a second position protocol.
internal static class VehicleNativeBaseline
{
    internal const string Channel = "vostok.vehicles.nativebaseline.v1";
    internal const int RequestBytes = 14; // item16, generation32, ticket64
    internal const int ReplyBytes = 22;   // request echo, authenticated transport nonce32, source timestamp32
    internal const double ProofLifetime = 1.5;
}
#if CLIENT
// A new request replaces an expired marker window, never extending its proof.
// Caps apply to actual send attempts, including transient local failures.
internal struct VehicleNativeBaselineRetry
{
    internal const int MaxAttemptsPerHandoff = 4;
    internal const int MaxAttemptsPerVehicleRound = 12;
    internal const double RetryDelay = .25;
    private ulong round;
    private int handoffAttempts, roundAttempts;
    private double nextAttemptAt;
    private bool cancelled;

    internal void BeginHandoff(ulong currentRound)
    {
        if (round != currentRound)
        {
            this = default;
            round = currentRound;
        }
        handoffAttempts = 0;
        cancelled = false;
    }

    internal bool TryStart(double now)
    {
        if (cancelled || !double.IsFinite(now) || now < nextAttemptAt ||
            handoffAttempts >= MaxAttemptsPerHandoff || roundAttempts >= MaxAttemptsPerVehicleRound) return false;
        handoffAttempts++;
        roundAttempts++;
        nextAttemptAt = now + RetryDelay;
        return true;
    }

    internal void ReportSend(Vostok.Core.SendResult result, double now)
    {
        switch (result)
        {
            case Vostok.Core.SendResult.Sent:
                nextAttemptAt = now + VehicleNativeBaseline.ProofLifetime + RetryDelay;
                break;
            case Vostok.Core.SendResult.NotReady:
            case Vostok.Core.SendResult.Faulted:
            case Vostok.Core.SendResult.Offline:
                // The next attempt remains paced by TryStart's delay.
                break;
            default:
                cancelled = true;
                break;
        }
    }
}

internal struct VehicleNativeBaseline<T> where T : class
{
    private T newest;
    private float newestTime, lowerBound;
    private double requestedAt, receivedAt, appliedAt;
    private ulong ticket;
    private uint session;
    private bool confirmed, applied;

    internal void Begin(ulong requestTicket, uint nativeSession, double now)
    {
        this = default;
        ticket = requestTicket;
        session = nativeSession;
        requestedAt = now;
    }

    private readonly bool Alive(double now) =>
        ticket != 0 && double.IsFinite(now) && now >= requestedAt && now - requestedAt <= VehicleNativeBaseline.ProofLifetime;

    internal readonly bool NativeLeaseCurrent(double now) =>
        applied && double.IsFinite(now) && now >= appliedAt && now - appliedAt <= VehicleNativeBaseline.ProofLifetime;

    private readonly bool WithinAdmissionWindow(double now) => applied ? NativeLeaseCurrent(now) : Alive(now);

    internal bool AcceptMarker(ulong requestTicket, uint nativeSession, float timestamp, double now)
    {
        if (confirmed || requestTicket != ticket || nativeSession != session || !Alive(now) || !float.IsFinite(timestamp)) return false;
        lowerBound = timestamp;
        confirmed = true;
        if (newest != null && newestTime <= lowerBound) newest = null;
        return true;
    }

    internal void Observe(T sample, float timestamp, double now)
    {
        if (sample == null || !float.IsFinite(timestamp) || !double.IsFinite(now) || now < requestedAt ||
            !WithinAdmissionWindow(now) || (confirmed && timestamp <= lowerBound) ||
            (newest != null && timestamp <= newestTime)) return;
        newest = sample;
        newestTime = timestamp;
        receivedAt = now;
    }

    internal bool TryTake(double now, out T next)
    {
        next = null;
        if (!confirmed || newest == null || !WithinAdmissionWindow(now) ||
            !double.IsFinite(now) || now < receivedAt || now - receivedAt > VehicleNativeBaseline.ProofLifetime) return false;
        // Both source stamps are float(t) in monotonic *server* NetTime.Now. A strictly larger
        // encoded value must follow the marker (equal is rejected). The marker followed our
        // request, so initial source age is bounded by the local time spent since the request.
        next = newest;
        newest = null;
        lowerBound = newestTime;
        return true;
    }

    internal void Applied(double now)
    {
        applied = true;
        appliedAt = now;
    }
}
#endif
