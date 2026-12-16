namespace Vostok.Vehicles.Core;

internal struct SnapshotDelivery
{
    private ulong revision;
    private double resyncAt;
    private bool initialized;
    internal bool Due(ulong current, double now, double resyncSeconds)
    {
        if (initialized && current == revision && now < resyncAt) return false;
        initialized = true; revision = current; resyncAt = now + resyncSeconds; return true;
    }
}
