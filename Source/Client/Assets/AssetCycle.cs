using System;

namespace Vostok.Assets;

internal enum AssetPhase : byte { Offline, Pending, Applying, Ready, Blocked, Relaunching }

internal struct AssetCycle
{
    internal AssetPhase Phase { get; private set; }
    internal int Revision { get; private set; }

    internal void Request()
    {
        if (Phase is AssetPhase.Pending or AssetPhase.Relaunching) return;
        Revision++;
        Phase = AssetPhase.Pending;
    }

    internal bool Begin(out int ticket)
    {
        ticket = Revision;
        if (Phase != AssetPhase.Pending) return false;
        Phase = AssetPhase.Applying;
        return true;
    }

    internal bool Complete(int ticket, bool success)
    {
        if (Phase != AssetPhase.Applying || Revision != ticket) return false;
        Phase = success ? AssetPhase.Ready : AssetPhase.Blocked;
        return true;
    }

    internal bool Relaunch(int ticket)
    {
        if (Phase != AssetPhase.Blocked || Revision != ticket) return false;
        Phase = AssetPhase.Relaunching;
        return true;
    }

    internal void CancelRelaunch()
    {
        if (Phase == AssetPhase.Relaunching) Phase = AssetPhase.Blocked;
    }

    internal void Stop()
    {
        Revision++;
        Phase = AssetPhase.Offline;
    }
}

internal sealed class AssetFault(string message, bool restart = false) : Exception(message)
{
    internal readonly bool Restart = restart;
}
