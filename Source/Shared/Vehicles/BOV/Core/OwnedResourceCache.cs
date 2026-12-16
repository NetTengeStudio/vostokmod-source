using System;
using System.Collections.Generic;

namespace Vostok.Vehicles.Core;

internal sealed class OwnedResourceCache<TOwner, TResource> : IDisposable
    where TOwner : class
    where TResource : class, IDisposable
{
    private struct Entry
    {
        internal TResource Resource;
        internal ulong Epoch;
    }

    private readonly Dictionary<TOwner, Entry> resources = new(ReferenceEqualityComparer.Instance);
    private readonly List<TOwner> expired = new();
    private ulong epoch;

    internal int Count => resources.Count;
    internal void Begin() => epoch++;

    internal bool TryGet(TOwner owner, out TResource resource)
    {
        bool found = resources.TryGetValue(owner, out Entry entry);
        resource = entry.Resource;
        return found;
    }

    internal void Retain(TOwner owner)
    {
        if (!resources.TryGetValue(owner, out Entry entry)) return;
        entry.Epoch = epoch;
        resources[owner] = entry;
    }

    internal void Replace(TOwner owner, TResource resource)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(resource);
        if (resources.TryGetValue(owner, out Entry previous) && !ReferenceEquals(previous.Resource, resource))
            previous.Resource.Dispose();
        resources[owner] = new Entry { Resource = resource, Epoch = epoch };
    }

    internal void End()
    {
        foreach (var pair in resources)
            if (pair.Value.Epoch != epoch) expired.Add(pair.Key);
        foreach (TOwner owner in expired)
        {
            TResource resource = resources[owner].Resource;
            resources.Remove(owner);
            resource.Dispose();
        }
        expired.Clear();
    }

    public void Dispose()
    {
        foreach (Entry entry in resources.Values) entry.Resource.Dispose();
        resources.Clear();
        expired.Clear();
    }
}
