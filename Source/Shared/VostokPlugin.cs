using System;
using Barotrauma;
using Barotrauma.Plugins;
using Vostok.Core;
#if CLIENT
using Vostok.Assets;
using Vostok.Hud;
using Vostok.Menu;
#endif

namespace Vostok;

public sealed class VostokPlugin : IBarotraumaPlugin
{
    private enum Stage { Idle, Mounting, Attached, Loading, Ready, Closing }
    private static VostokPlugin owner;
    private Stage stage;

    public void Init()
    {
        if (stage != Stage.Idle) return;
        if (owner != null || ModuleHost.RestartRequired) throw new InvalidOperationException("vostok already active or restart required");
        var plan = ModuleCatalog.Build();
        ModuleHost.CheckOwners(plan);
        owner = this;
        stage = Stage.Mounting;
        try
        {
            VostokServices.Mount();
            ModLog.Mount(VostokServices.Console);
            ModAssets.Mount(VostokServices.ContentPackage);
            VostokServices.ItemComponents?.RegisterAllItemComponents();
            ModLog.Message("vostok assembly " + typeof(VostokPlugin).Assembly.FullName + " mvid=" + typeof(VostokPlugin).Module.ModuleVersionId + " package=" + ModAssets.Root + " game=" + GameMain.Version);
#if CLIENT
            VisualSettings.Mount(VostokServices.Settings);
            Vehicles.VehicleClientSettings.Mount(VostokServices.Settings);
#endif
            VostokNet.Mount();
            ModuleHost.Attach(plan);
#if CLIENT
            VostokNet.RoutesAttached();
#endif
            ModCommands.Register("vostok_status", "reports loaded modules and diagnostics", _ => Status());
            if (ModuleHost.Failures.Count > 0) ModLog.Error("vostok partially loaded: " + string.Join("; ", ModuleHost.Failures));
            stage = Stage.Attached;
        }
        catch { Dispose(); throw; }
    }

    private void Status()
    {
        ModLog.Message($"vostok stage={stage.ToString().ToLowerInvariant()} modules={ModuleHost.AttachedCount} round={ModuleHost.RoundGeneration}");
#if CLIENT
        ModLog.Message("vostok menu: " + (MenuRuntime.Attached ? "attached" : "missing") + "; ui " + AssetLifecycle.Phase);
        ModLog.Message("vostok multiplayer readiness: " + VostokNet.JoinStatus);
#endif
        foreach (string failure in ModuleHost.Failures) ModLog.Error("missing: " + failure);
        if (ModuleHost.RestartRequired) ModLog.Error("cleanup incomplete, restart required");
    }

    public void OnContentLoaded()
    {
        if (stage != Stage.Attached) return;
        stage = Stage.Loading;
        try
        {
            ModuleHost.ContentLoaded();
            stage = Stage.Ready;
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (!ReferenceEquals(owner, this) || stage == Stage.Closing) return;
        stage = Stage.Closing;
#if CLIENT
        ModuleHost.Cleanup("client ingress", VostokNet.CloseIngress);
#endif
        ModuleHost.Cleanup("routes", VostokNet.CloseRoutes);
        ModuleHost.Cleanup("modules", ModuleHost.Release);
        ModuleHost.Cleanup("network", VostokNet.Release);
        ModuleHost.Cleanup("watchers", Watchers.Clear);
        ModuleHost.Cleanup("commands", ModCommands.Release);
        ModuleHost.Cleanup("assets", ModAssets.Release);
#if CLIENT
        ModuleHost.Cleanup("visual settings", VisualSettings.Release);
        ModuleHost.Cleanup("vehicle settings", Vehicles.VehicleClientSettings.Dispose);
        ModuleHost.Cleanup("ui", () => AssetLifecycle.RunUi(static () =>
        {
            ModuleHost.Cleanup("hud", HudDock.Clear);
            ModuleHost.Cleanup("textures", TextureStore.Release);
            ModuleHost.Cleanup("sounds", SoundStore.Release);
            ModuleHost.Cleanup("fonts", FontStore.Release);
        }));
#endif
        ModLog.Release();
        VostokServices.Release();
        stage = Stage.Idle;
        owner = null;
    }
}
