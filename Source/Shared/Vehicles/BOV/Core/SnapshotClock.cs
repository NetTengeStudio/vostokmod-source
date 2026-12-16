namespace Vostok.Vehicles.Core;

internal struct SnapshotClock
{
    private uint tick;
    private bool initialized;

    internal readonly bool CanAccept(uint incoming) => !initialized || unchecked((int)(incoming - tick)) > 0;

    internal bool Accept(uint incoming)
    {
        if (!CanAccept(incoming)) return false;
        initialized = true;
        tick = incoming;
        return true;
    }
}
