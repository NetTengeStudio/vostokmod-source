using System;
using HarmonyLib;
using Vostok.Core;

namespace Vostok.Vehicles;

internal sealed class VehiclesModule : IModule, IContentModule, IRoundEnd
{
    private Plugin plugin;

    public void Attach(Harmony harmony)
    {
        if (ModAssets.Package == null)
            throw new InvalidOperationException("vehicle content package unavailable");
        plugin = new Plugin();
        plugin.PreInitPatching(harmony);
        plugin.Initialize();
#if CLIENT
        TruckRoadCamera.Install(harmony);
#endif
    }

    public void OnContentLoaded(Harmony owner) => plugin.OnLoadCompleted();
    public void RoundStart()
    {
#if CLIENT
        TruckRoadCamera.Reset();
#endif
        plugin.OnRoundStart();
    }

    public void RoundEnd()
    {
#if CLIENT
        TruckRoadCamera.Reset();
#endif
        plugin.OnRoundEnd();
    }

    public void Release()
    {
#if CLIENT
        TruckRoadCamera.Reset();
#endif
        var current = plugin;
        plugin = null;
        current?.Dispose();
    }
}
