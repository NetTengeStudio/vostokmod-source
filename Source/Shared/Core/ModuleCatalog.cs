using System;
using System.Collections.Generic;
using Vostok.Auth;
using Vostok.Blink;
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
using Vostok.Assets;
using Vostok.Footsteps;
using Vostok.Hud;
using Vostok.Menu;
#endif

namespace Vostok.Core;

internal enum ModuleSide { Both, Client, Server }

internal sealed record ModuleSpec(int Order, string Id, IModule Module, ModuleSide Side = ModuleSide.Both,
    string[] Requires = null, string[] After = null);

internal static class ModuleCatalog
{
#if CLIENT
    internal const ModuleSide Target = ModuleSide.Client;
#else
    internal const ModuleSide Target = ModuleSide.Server;
#endif

    internal static ModuleSpec[] Build() => Sort([
        new(-1, "entity.diagnostics", new EntityStartupDiagnostics()),
        new(0, "map", new Maps.MapModule()),
        new(1, "vanilla.hud", new VanillaHudModule()),
#if CLIENT
        new(2, "ui", new Ui.UiModule(), ModuleSide.Client),
        new(3, "inventory", new InvModule(), ModuleSide.Client, After: ["ui"]),
        new(4, "assets", new AssetLifecycle(), ModuleSide.Client, After: ["inventory"]),
#endif
        new(5, "inventory.check", new InvCheck()),
#if CLIENT
        new(6, "hud", new HudModule(), ModuleSide.Client, After: ["vanilla.hud"]),
#endif
        new(7, "people", new PeopleModule()),
        new(8, "emotes", new EmoteModule()),
        new(9, "roleplay", new RpModule(), After: ["people"]),
        new(10, "auth", new AuthModule()),
        new(11, "med", new MedModule()),
        new(12, "life", new LifeModule()),
#if CLIENT
        new(13, "vanilla.audio", new VanillaAudioModule(), ModuleSide.Client),
#endif
        new(14, "control", new CharacterControlModule()),
        new(15, "stamina", new StaminaModule(), After: ["control"]),
        new(16, "blink", new BlinkModule(), After: ["control"]),
#if CLIENT
        new(17, "footsteps", new FootstepsModule(), ModuleSide.Client),
        new(18, "ambient", new AmbientModule(), ModuleSide.Client),
        new(19, "barrel.fire", new Fire.BarrelFireModule(), ModuleSide.Client),
#endif
        new(20, "documents", new DocNet()),
        new(21, "paper", new PaperModule(), Requires: ["documents"]),
        new(22, "computer", new PcModule(), Requires: ["documents"], After: ["people"]),
        new(23, "pool", new Pool.PoolModule()),
        new(24, "bath", new Bath.BathModule()),
        new(25, "recording", new RecModule()),
        new(26, "diagnostics", new Diagnostics.EngineDiagnostics()),
        new(27, "vehicles.physics", new Vehicles.VehiclesModule()),
        new(28, "weather", new Weather.WeatherModule(), After: ["vehicles.physics"]),
        new(29, "thermal", new Thermal.ThermalModule(), Requires: ["weather"]),
        new(30, "meteo", new Meteo.MeteoModule(), After: ["weather"]),
        new(31, "cinematics", new Cinematics.CinematicModule(), After: ["control"]),
        new(32, "intro", new Intro.IntroModule(), Requires: ["vehicles.physics", "cinematics"]),
        new(33, "gunfire.audio", new GunfireAcoustics()),
#if CLIENT
        new(34, "menu", new MenuRuntime(), ModuleSide.Client, After: ["assets"]),
#if SNOW_RD
        new(35, "inspect", new Diagnostics.InspectorModule(), ModuleSide.Client),
#endif
#endif
    ]);

#if SERVER
    internal static void DeclareDocuments()
    {
        DocNet.Register(PaperRules.Type());
        DocNet.Register(PcCore.Node());
        DocNet.Register(PcCore.Dossier());
    }
#endif

    internal static ModuleSpec[] Sort(ModuleSpec[] specs)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var types = new HashSet<Type>();
        foreach (var spec in specs)
        {
            if (spec?.Module == null || string.IsNullOrWhiteSpace(spec.Id) || spec.Id == "host")
                throw new InvalidOperationException("invalid module");
            if (spec.Side != ModuleSide.Both && spec.Side != Target)
                throw new InvalidOperationException("wrong side: " + spec.Id);
            if (!ids.Add(spec.Id) || !types.Add(spec.Module.GetType()))
                throw new InvalidOperationException("duplicate module: " + spec.Id);
        }
        foreach (var spec in specs)
        {
            Check(spec, spec.Requires);
            Check(spec, spec.After);
        }

        var done = new HashSet<string>(StringComparer.Ordinal);
        var plan = new ModuleSpec[specs.Length];
        for (int i = 0; i < plan.Length; i++)
        {
            ModuleSpec next = null;
            foreach (var spec in specs)
            {
                if (done.Contains(spec.Id) || !Ready(spec.Requires) || !Ready(spec.After)) continue;
                if (next == null || spec.Order < next.Order ||
                    spec.Order == next.Order && string.CompareOrdinal(spec.Id, next.Id) < 0) next = spec;
            }
            if (next == null) throw new InvalidOperationException("cyclic module dependencies");
            plan[i] = next;
            done.Add(next.Id);
        }
        return plan;

        void Check(ModuleSpec spec, string[] dependencies)
        {
            if (dependencies == null) return;
            foreach (string id in dependencies)
                if (!ids.Contains(id)) throw new InvalidOperationException("missing dependency: " + spec.Id + " -> " + id);
        }

        bool Ready(string[] dependencies) => dependencies == null || done.IsSupersetOf(dependencies);
    }
}
