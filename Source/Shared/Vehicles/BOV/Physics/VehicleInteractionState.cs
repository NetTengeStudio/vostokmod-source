using System;
namespace Vostok.Vehicles.Physics;

internal sealed class VehicleInteractionState
{
    internal C4310Hatches Hatches;
    internal C4310Cabin Cabin;
    private int traversals;
    internal bool HasTraversal => traversals != 0;
    internal void HoldForTraversal(ref float drive, ref float turn, ref float brake, float brakeCapacity)
    {
        if (!HasTraversal && Cabin?.Parking != true) return;
        drive = turn = 0;
        brake = MathF.Max(brake, brakeCapacity);
    }
    internal IDisposable AcquireTraversal()
    {
        traversals++;
        return new Traversal(this);
    }
    private sealed class Traversal(VehicleInteractionState owner) : IDisposable
    {
        private VehicleInteractionState state = owner;
        public void Dispose()
        {
            if (state == null) return;
            state.traversals--;
            state = null;
        }
    }
}
