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
    }

    public void OnContentLoaded(Harmony owner) => plugin.OnLoadCompleted();
    public void RoundStart() => plugin.OnRoundStart();
    public void RoundEnd() => plugin.OnRoundEnd();

    public void Release()
    {
        var current = plugin;
        plugin = null;
        current?.Dispose();
    }
}
