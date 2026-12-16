using System;
using Vostok.Motion;

namespace Vostok.Vehicles;

internal sealed class TruckMotion : IDisposable
{
    private object lease;
    private readonly float[] values = new float[8];
    internal bool Connected => lease != null && MotionBridge.Alive(lease);

    internal bool Start()
    {
        if (!MotionBridge.IsActive) return false;
        if (!Connected) { lease = MotionBridge.Open(values); MotionBridge.Show(lease, true); }
        return true;
    }

    internal void Set(int index, float value, byte profile = 0)
    {
        if (!float.IsFinite(value)) return;
        values[index] = value;
        if (Connected) MotionBridge.Target(lease, index, value, profile);
    }

    internal float Value(int index) => Connected ? MotionBridge.Read(lease, index) : index == 0 ? 1f : values[index];
    internal void Kick(int index, float velocity) { if (Connected) MotionBridge.Impulse(lease, index, velocity); }
    public void Dispose() { if (lease != null) MotionBridge.Close(lease); lease = null; Array.Clear(values); }
}
