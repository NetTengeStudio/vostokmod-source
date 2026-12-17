using System;
using System.Threading;

namespace Vostok.Assets;

internal enum AssetPhase : byte { Offline, Pending, Applying, Ready, Blocked, Relaunching }

internal readonly struct VostokRuntimeReadiness(AssetPhase phase, int revision, bool restart)
{
    internal AssetPhase Phase { get; } = phase;
    internal int Revision { get; } = revision;
    internal bool Ready => Phase == AssetPhase.Ready;
    internal bool Pending => Phase is AssetPhase.Pending or AssetPhase.Applying;
    internal bool Blocked => Phase is AssetPhase.Blocked or AssetPhase.Relaunching;
    internal bool RestartRequired { get; } = phase == AssetPhase.Blocked && restart;
}

internal struct AssetCycle
{
    private long state;
    internal AssetPhase Phase => (AssetPhase)(byte)state;
    internal int Revision => (int)(state >> 32);
    internal VostokRuntimeReadiness Read(bool mounted, bool dirty)
    {
        long snapshot = Volatile.Read(ref state);
        var phase = (AssetPhase)(byte)snapshot;
        if (!mounted) phase = AssetPhase.Offline;
        else if (dirty && phase != AssetPhase.Relaunching) phase = AssetPhase.Pending;
        return new VostokRuntimeReadiness(phase, (int)(snapshot >> 32), (snapshot & 256) != 0);
    }

    private void Publish(AssetPhase phase, int revision, bool restart = false) =>
        Volatile.Write(ref state, ((long)revision << 32) | (byte)phase | (restart ? 256L : 0));

    internal void Request()
    {
        if (Phase is AssetPhase.Pending or AssetPhase.Relaunching) return;
        Publish(AssetPhase.Pending, Revision + 1);
    }

    internal bool Begin(out int ticket)
    {
        ticket = Revision;
        if (Phase != AssetPhase.Pending) return false;
        Publish(AssetPhase.Applying, ticket);
        return true;
    }

    internal bool Complete(int ticket, bool success, bool restart = false)
    {
        if (Phase != AssetPhase.Applying || Revision != ticket) return false;
        Publish(success ? AssetPhase.Ready : AssetPhase.Blocked, ticket, !success && restart);
        return true;
    }

    internal bool Relaunch(int ticket)
    {
        if (Phase != AssetPhase.Blocked || Revision != ticket) return false;
        Publish(AssetPhase.Relaunching, ticket, (state & 256) != 0);
        return true;
    }

    internal void CancelRelaunch()
    {
        if (Phase == AssetPhase.Relaunching) Publish(AssetPhase.Blocked, Revision, (state & 256) != 0);
    }

    internal void Stop()
    {
        Publish(AssetPhase.Offline, Revision + 1);
    }
}

internal sealed class AssetFault(string message, bool restart = false) : Exception(message)
{
    internal readonly bool Restart = restart;
}
