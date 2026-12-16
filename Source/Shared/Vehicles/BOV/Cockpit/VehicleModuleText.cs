using System;
using Vostok.Vehicles.Physics;

namespace Vostok.Vehicles.Cockpit;

internal static class VehicleModuleText
{
    private static readonly string[] English =
    [ "FRONT ARMOR", "SIDE ARMOR", "REAR ARMOR", "TURRET", "MANTLET", "BARREL", "LEFT TRACK", "RIGHT TRACK",
      "ROAD WHEELS", "ENGINE", "TRANSMISSION", "FUEL TANK", "AMMUNITION", "DRIVER", "GUNNER", "COMMANDER",
      "OPTICS", "ELECTRICAL", "RADIO", "HATCH", "LOADER", "TROOPS", "SECOND ENGINE", "UPPER ROTOR", "LOWER ROTOR", "HYDRAULICS", "STORES", "LANDING GEAR",
      "RADAR", "LAUNCHER DRIVE", "WARNING RECEIVER", "POWER UNIT" ];
    private static readonly string[] Russian =
    [ "ЛОБ. БРОНЯ", "БОРТ. БРОНЯ", "КОРМ. БРОНЯ", "БАШНЯ", "МАСКА", "СТВОЛ", "ЛЕВ. ГУСЕН.", "ПРАВ. ГУСЕН.",
      "КАТКИ", "ДВИГАТЕЛЬ", "ТРАНСМИССИЯ", "ТОПЛ. БАК", "БОЕУКЛАДКА", "МЕХ-ВОД", "НАВОДЧИК", "КОМАНДИР",
      "ПРИЦЕЛ", "ЭЛЕКТРИКА", "РАЦИЯ", "ЛЮК", "ЗАРЯЖАЮЩИЙ", "ДЕСАНТ", "ДВИГАТЕЛЬ 2", "ВЕРХНИЙ НВ", "НИЖНИЙ НВ", "ГИДРОСИСТЕМА", "ПОДВЕСКИ", "ШАССИ",
      "РЛС", "ПРИВОД ПУ", "СПО", "ВСУ" ];
    private static readonly string[] EnglishCodes =
    [ "FR", "SD", "RR", "TUR", "MAN", "GUN", "LT", "RT", "WHL", "ENG", "TRN", "FUEL", "AMMO", "DRV", "GNR", "CMD", "OPT", "ELEC", "RAD", "HTCH", "LDR", "TRP", "ENG2", "URTR", "LRTR", "HYD", "STOR", "LG", "RDR", "LNCH", "RWR", "APU" ];
    private static readonly string[] RussianCodes =
    [ "ЛОБ", "БОРТ", "КОРМ", "БАШ", "МАСК", "СТВ", "Л.ГУС", "П.ГУС", "КАТ", "ДВ", "ТРАНС", "ТОПЛ", "БК", "МВ", "НАВ", "КОМ", "ПРЦ", "ЭЛ", "РАЦ", "ЛЮК", "ЗАР", "ДЕС", "ДВ2", "ВНВ", "ННВ", "ГИДР", "ПОДВ", "ШАСС", "РЛС", "ППУ", "СПО", "ВСУ" ];

    static VehicleModuleText()
    {
        int count = (int)VehicleModuleId.Count;
        if (English.Length != count || Russian.Length != count || EnglishCodes.Length != count || RussianCodes.Length != count)
            throw new InvalidOperationException("Module text tables do not match VehicleModuleId");
    }

    internal static string Name(VehicleModuleId module, bool russian) => (russian ? Russian : English)[(int)module];
    internal static string Code(VehicleModuleId module, bool russian) => (russian ? RussianCodes : EnglishCodes)[(int)module];
}
