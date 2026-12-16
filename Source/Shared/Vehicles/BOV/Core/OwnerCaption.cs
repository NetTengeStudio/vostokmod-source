using System;

namespace Vostok.Vehicles.Core;

internal struct OwnerCaption<TOwner> where TOwner : class
{
    private TOwner owner;
    private string text;
    private double began, until;

    internal readonly TOwner Owner => owner;
    internal readonly double Until => until;

    internal void Publish(TOwner source, string caption, double time, double duration)
    {
        double end = time + duration;
        if (source == null || string.IsNullOrEmpty(caption) || !double.IsFinite(time) ||
            !double.IsFinite(duration) || !(duration > 0) || !double.IsFinite(end) || !(end > time))
        {
            Clear();
            return;
        }
        owner = source; text = caption; began = time; until = end;
    }

    internal readonly bool HasExpired(double time) => owner == null || !double.IsFinite(time) || time < began || time >= until;

    internal readonly string Read(TOwner viewer, double time) => ReferenceEquals(owner, viewer) && !HasExpired(time) ? text : null;

    internal void Clear() => this = default;
}
