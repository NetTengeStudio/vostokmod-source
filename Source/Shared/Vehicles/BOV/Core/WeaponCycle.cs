namespace Vostok.Vehicles.Core;

internal enum WeaponCycleKind : byte
{
    None,
    Reload,
    AmmoSwitch,
    ReserveFeed
}

internal enum WeaponCycleCue : byte { None, Started, Completed }

internal static class WeaponCycleStamp
{
    internal const int Bits = 7, KindBits = 3, RevisionMask = 15;

    internal static byte Next(byte stamp, WeaponCycleKind kind) =>
        (byte)((((stamp >> KindBits) + 1) & RevisionMask) << KindBits | (byte)kind);

    internal static WeaponCycleKind Kind(byte stamp) => (WeaponCycleKind)(stamp & ((1 << KindBits) - 1));

    internal static bool Valid(byte stamp) => stamp < 1 << Bits && (byte)Kind(stamp) <= (byte)WeaponCycleKind.ReserveFeed;
}

internal struct WeaponCycleObserver
{
    internal const float Complete = .995f;
    private byte stamp;
    private bool known, running;

    internal WeaponCycleCue Observe(byte current, float progress, out WeaponCycleKind kind)
    {
        if (!known)
        {
            known = true; stamp = current; running = progress < Complete;
            kind = WeaponCycleStamp.Kind(current);
            return WeaponCycleCue.None;
        }
        if (current != stamp)
        {
            stamp = current; running = true;
            kind = WeaponCycleStamp.Kind(current);
            return WeaponCycleCue.Started;
        }
        kind = WeaponCycleStamp.Kind(stamp);
        if (running && progress >= Complete) { running = false; return WeaponCycleCue.Completed; }
        return WeaponCycleCue.None;
    }

    internal void Reset() => this = default;
}
