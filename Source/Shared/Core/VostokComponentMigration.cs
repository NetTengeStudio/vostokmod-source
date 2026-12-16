using System;
using System.Collections.Generic;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace Vostok.Core;

/// <summary>
/// Preserves 100% map and save compatibility (including ВОСТОК-10.sub) while all runtime
/// components, prefabs, and tags use clean Vostok naming.
/// </summary>
internal static class VostokComponentMigration
{
    private static readonly Dictionary<string, string> LegacyComponents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ScpBovTrackedVehicleComponent"] = "VostokVehicleComponent",
        ["ScpBovVisualComponent"] = "VostokVehicleVisualComponent",
        ["ScpBovAccessComponent"] = "VostokVehicleAccessComponent",
        ["ScpBovRiderComponent"] = "VostokVehicleRiderComponent",
        ["ScpBovFuelComponent"] = "VostokVehicleFuelComponent",
        ["ScpBovWeaponComponent"] = "VostokVehicleWeaponComponent",
        ["ScpBovMissileComponent"] = "VostokVehicleMissileComponent",
        ["ScpBovDesignatorComponent"] = "VostokVehicleDesignatorComponent",
        ["ScpBovFlareComponent"] = "VostokVehicleFlareComponent",
        ["ScpBovRepairPartsComponent"] = "VostokVehicleRepairPartsComponent",
        ["ScpBovTowCableComponent"] = "VostokVehicleTowCableComponent",
        ["ScpBovSupplyComponent"] = "VostokVehicleSupplyComponent",
        ["ScpBovCargoComponent"] = "VostokVehicleCargoComponent",
        ["ScpBovTurretWreckComponent"] = "VostokVehicleTurretWreckComponent",
        ["ScpBovSectionWreckComponent"] = "VostokVehicleSectionWreckComponent",
        ["ScpCineScene"] = "VostokCineScene",
        ["ScpCineShot"] = "VostokCineShot",
        ["ScpCineCamera"] = "VostokCineCamera",
        ["ScpCineWaypoint"] = "VostokCineWaypoint",
        ["ScpCineActor"] = "VostokCineActor",
        ["ScpCineEffect"] = "VostokCineEffect",
        ["ScpMeteoInstrument"] = "VostokMeteoInstrument",
        ["ScpMeteoDeicer"] = "VostokMeteoDeicer",
        ["ScpWeatherShovel"] = "VostokSnowShovel",
    };

    private static readonly Dictionary<string, string> LegacyTags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bovvehicle"] = "vostok_vehicle",
        ["scpitd_cinematic"] = "vostok_cinematic",
        ["scpitd_thermal"] = "vostok_thermal",
        ["scpitd_terminal"] = "vostok_terminal",
        ["scpitd_server"] = "vostok_server",
        ["scpitd_met_station"] = "vostok_met_station",
        ["scpitd_disk"] = "vostok_disk",
        ["scpitd_deicer"] = "vostok_deicer",
        ["scpitd_snow_shovel"] = "vostok_snow_shovel",
        ["scpitd_barograph"] = "vostok_barograph",
        ["scpitd_met_antenna"] = "vostok_met_antenna",
        ["scpitd_reader"] = "vostok_reader",
        ["scpitd_bath"] = "vostok_bath",
        ["scpitd_chess"] = "vostok_chess",
        ["scpitd_pool"] = "vostok_pool",
        ["scpitd_durak"] = "vostok_durak",
        ["scpitd_paper"] = "vostok_paper",
        ["scpitd_printer"] = "vostok_printer",
        ["scpitd_camera"] = "vostok_camera",
        ["scpitd_monitor"] = "vostok_monitor",
        ["scpitd_meteo_vostok"] = "vostok_meteo_station",
        ["scpitd_pad_supply_a"] = "vostok_pad_supply_a",
        ["scpitd_pad_supply_b"] = "vostok_pad_supply_b",
    };

    private static readonly Dictionary<string, string> LegacyParticles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["scpitd_rotorsnow"] = "vostok_rotorsnow",
        ["scpitd_rotordust"] = "vostok_rotordust",
        ["scpitd_rotorair"] = "vostok_rotorair",
        ["scpitd_rotortip"] = "vostok_rotortip",
        ["scpitd_rotorroll"] = "vostok_rotorroll",
    };

    private static Dictionary<string, ConstructorInfo> componentConstructors;

    internal static void Attach(Harmony harmony)
    {
        BuildConstructorCache();
        MethodInfo itemLoad = ModuleHost.ResolveItemLoad();
        if (itemLoad != null)
            harmony.Patch(itemLoad, prefix: new HarmonyMethod(typeof(VostokComponentMigration), nameof(ItemLoadPrefix)) { priority = Priority.First });

        MethodInfo compLoad = AccessTools.Method(typeof(ItemComponent), nameof(ItemComponent.Load),
            new[] { typeof(ContentXElement), typeof(Item), typeof(bool) });
        if (compLoad != null)
            harmony.Patch(compLoad, prefix: new HarmonyMethod(typeof(VostokComponentMigration), nameof(ComponentLoadPrefix)) { priority = Priority.First });
    }

    internal static void Release() => componentConstructors = null;

    internal static string MapComponentName(string name) =>
        name != null && LegacyComponents.TryGetValue(name, out string mapped) ? mapped : name;

    internal static string MapParticleName(string name) =>
        name != null && LegacyParticles.TryGetValue(name, out string mapped) ? mapped : name;

    internal static bool IsLegacyOrCurrentTag(string tag, string current) =>
        string.Equals(tag, current, StringComparison.OrdinalIgnoreCase) ||
        (LegacyTags.TryGetValue(tag ?? string.Empty, out string mapped) && string.Equals(mapped, current, StringComparison.OrdinalIgnoreCase));

    private static void BuildConstructorCache()
    {
        var map = new Dictionary<string, ConstructorInfo>(StringComparer.OrdinalIgnoreCase);
        Assembly asm = typeof(VostokComponentMigration).Assembly;
        Type[] sig = { typeof(Item), typeof(ContentXElement) };
        foreach (Type t in asm.GetTypes())
        {
            if (t.IsAbstract || !typeof(ItemComponent).IsAssignableFrom(t)) continue;
            ConstructorInfo ctor = t.GetConstructor(sig);
            if (ctor != null) map[t.Name] = ctor;
        }
        componentConstructors = map;
    }

    private static void ItemLoadPrefix(ContentXElement element)
    {
        XElement raw = element?.Element;
        if (raw == null) return;

        // Normalize legacy component child elements on transient submarine/save XML
        foreach (XElement child in raw.Elements())
        {
            string local = child.Name.LocalName;
            if (LegacyComponents.TryGetValue(local, out string mapped))
                child.Name = XName.Get(mapped, child.Name.NamespaceName);
        }

        // Normalize legacy tags serialized in older submarine/save files
        XAttribute tagsAttr = raw.Attribute("tags") ?? raw.Attribute("Tags");
        if (tagsAttr != null && !string.IsNullOrEmpty(tagsAttr.Value))
        {
            string val = tagsAttr.Value;
            if (val.Contains("scpitd", StringComparison.OrdinalIgnoreCase) || val.Contains("bovvehicle", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = val.Split(',');
                bool changed = false;
                for (int i = 0; i < parts.Length; i++)
                {
                    string trimmed = parts[i].Trim();
                    if (LegacyTags.TryGetValue(trimmed, out string mapped))
                    {
                        parts[i] = mapped;
                        changed = true;
                    }
                }
                if (changed) tagsAttr.Value = string.Join(",", parts);
            }
        }
    }

    private static bool ComponentLoadPrefix(ContentXElement element, Item item, ref ItemComponent __result)
    {
        if (element == null || item == null) return true;
        string rawName = element.Name.LocalName;
        if (!LegacyComponents.TryGetValue(rawName, out string mapped)) return true;
        if (componentConstructors == null || !componentConstructors.TryGetValue(mapped, out ConstructorInfo ctor)) return true;

        var ic = (ItemComponent)ctor.Invoke(new object[] { item, element });
        ic.name = mapped;
        __result = ic;
        return false;
    }
}
