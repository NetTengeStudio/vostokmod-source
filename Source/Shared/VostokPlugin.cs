using Barotrauma;
using Barotrauma.Plugins;
using Vostok.Auth;
using Vostok.Blink;
using Vostok.Core;
using Vostok.Docs;
using Vostok.Inv;
using Vostok.Life;
using Vostok.Med;
using Vostok.Paper;
using Vostok.Pc;
using Vostok.People;
using Vostok.Rec;
using Vostok.Rp;
using Vostok.Stamina;
#if CLIENT
using Vostok.Ambient;
using Vostok.Footsteps;
using Vostok.Hud;
using Vostok.Menu;
using Vostok.Assets;
#endif

namespace Vostok;

public sealed class VostokPlugin : IBarotraumaPlugin
{
    private const string HarmonyId = "vostok";
    private Vehicles.VehiclesModule vehicles;
    private bool initialized, loaded;

    public void Init()
    {
        if (initialized) return;
        initialized = true;
        VostokServices.Mount();
        ModLog.Mount(VostokServices.Console);
        ModAssets.Mount(VostokServices.ContentPackage);
        VostokServices.ItemComponents?.RegisterAllItemComponents();
        ModLog.Message("VostokMod assembly " + typeof(VostokPlugin).Assembly.FullName + " MVID=" + typeof(VostokPlugin).Module.ModuleVersionId + " package=" + ModAssets.Root + " game=" + GameMain.Version);
#if CLIENT
        VisualSettings.Mount(VostokServices.Settings);
        Vehicles.VehicleClientSettings.Mount(VostokServices.Settings);
        MenuRuntime.Start();
#endif
        VostokNet.Mount();
        vehicles = new Vehicles.VehiclesModule();
        ModuleHost.Attach(HarmonyId, new Maps.MapModule(), new VanillaHudModule(),
#if CLIENT
            new Ui.UiModule(), new InvModule(), new AssetLifecycle(),
#endif
            new InvCheck(),
#if CLIENT
            new HudModule(),
#endif
            new PeopleModule(), new EmoteModule(), new RpModule(), new AuthModule(), new MedModule(), new LifeModule(),
#if CLIENT
            new VanillaAudioModule(),
#endif
            new CharacterControlModule(), new StaminaModule(), new BlinkModule(),
#if CLIENT
            new FootstepsModule(), new AmbientModule(), new Fire.BarrelFireModule(),
#endif
            new PaperModule(), new PcModule(), new Pool.PoolModule(), new Bath.BathModule(), new RecModule(), new DocNet(), new Diagnostics.EngineDiagnostics(),
            vehicles,
            new Weather.WeatherModule(), new Thermal.ThermalModule(), new Meteo.MeteoModule(), new Cinematics.CinematicModule(), new Intro.IntroModule(), new GunfireAcoustics());
#if CLIENT
        VostokNet.RoutesAttached();
#endif
        ModCommands.Register("vostok_status", "reports loaded Vostok modules and diagnostics", _ =>
        {
            ModLog.Message("Vostok attached modules: " + ModuleHost.AttachedCount);
#if CLIENT
            ModLog.Message("Vostok menu hook: " + (MenuRuntime.Attached ? "attached" : "MISSING") + "; UI " + AssetLifecycle.Phase);
            ModLog.Message("Vostok multiplayer readiness: " + VostokNet.JoinStatus);
#endif
            foreach (string failure in ModuleHost.Failures) { ModLog.Error("MISSING: " + failure); }
        });
        if (ModuleHost.Failures.Count > 0) { ModLog.Error("VostokMod is partially loaded: " + string.Join("; ", ModuleHost.Failures)); }
    }

    public void OnContentLoaded()
    {
        if (!initialized || loaded) return;
        loaded = true;
        vehicles?.OnContentLoaded();
#if CLIENT
        VanillaWorldHighlights.OnModsLoaded();
        MenuRuntime.OnGameLoaded();
        AssetLifecycle.Changed();
        VostokNet.ClientContentLoaded();
#endif
        if (GameMain.GameSession?.IsRunning == true) ModuleHost.StartRoundPostfix();
    }

    public void Dispose()
    {
        if (!initialized) return;
        initialized = loaded = false;
#if CLIENT
        VostokNet.CloseIngress();
        AssetLifecycle.RunUi(MenuRuntime.Stop);
#endif
        ModuleHost.Release();
        vehicles = null;
        VostokNet.Release();
        Watchers.Clear();
        ModCommands.Release();
        ModAssets.Release();
#if CLIENT
        VisualSettings.Release();
        Vehicles.VehicleClientSettings.Dispose();
        AssetLifecycle.RunUi(static () =>
        {
            HudDock.Clear();
            TextureStore.Release();
            SoundStore.Release();
            FontStore.Release();
        });
#endif
        ModLog.Release();
        VostokServices.Release();
    }
}
