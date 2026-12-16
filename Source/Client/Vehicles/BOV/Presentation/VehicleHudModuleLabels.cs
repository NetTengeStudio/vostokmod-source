using Barotrauma;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles;

internal static class VehicleHudModuleLabels
{
    private static readonly string[] Defaults = Table(code: false);
    private static readonly string[] DefaultCodes = Table(code: true);
    private static readonly string[] Names = (string[])Defaults.Clone();
    private static readonly string[] Codes = (string[])DefaultCodes.Clone();
    private static string[] Table(bool code)
    {
        var table = new string[VehicleModuleState.ModuleCount];
        for (int i = 0; i < table.Length; i++)
            table[i] = code ? Cockpit.VehicleModuleText.Code((VehicleModuleId)i, false) : Cockpit.VehicleModuleText.Name((VehicleModuleId)i, false);
        return table;
    }
    internal static string Name(VehicleModuleId id) => Names[(int)id];
    internal static string[] All => Names;
    internal static string[] AllCodes => Codes;
    internal static string Code(VehicleModuleId id) => Codes[(int)id];
    internal static void Localize()
    {
        for (int i = 0; i < Names.Length; i++)
        {
            string key = "bov.module." + ((VehicleModuleId)i).ToString();
            LocalizedString name = TextManager.Get(key), code = TextManager.Get(key + ".code");
            Names[i] = name.Loaded ? name.Value : Defaults[i];
            Codes[i] = code.Loaded ? code.Value : DefaultCodes[i];
        }
    }
}
