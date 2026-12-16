using System;
using Barotrauma;
using HarmonyLib;
using Vostok.Core;

namespace Vostok.Vehicles;

internal sealed class VehiclesModule : IModule
{
    private Plugin plugin;

    public void Attach(Harmony harmony)
    {
        if (ModAssets.Package == null)
            throw new InvalidOperationException("Vostok vehicle content package is unavailable");
        plugin = new Plugin();
        try
        {
            plugin.PreInitPatching();
            plugin.Initialize();
            ModLog.Message("Vostok vehicles: C-4310 and Mi-8AMTSh-VN runtime active");
        }
        catch { Release(); throw; }
    }

    internal void OnContentLoaded()
    {
        if (plugin == null) return;
        plugin.OnLoadCompleted();
        if (GameMain.GameSession?.IsRunning == true) plugin.OnRoundStart();
    }

    public void RoundStart() { }

    public void Release()
    {
        plugin?.Dispose();
        plugin = null;
    }
}
