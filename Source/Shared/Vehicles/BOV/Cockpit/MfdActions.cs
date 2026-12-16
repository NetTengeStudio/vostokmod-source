namespace Vostok.Vehicles.Cockpit;

internal enum MfdAction : byte { None, Page, SelectCannon, SelectMissiles, SelectRockets, NextBelt, OpticMode, Acknowledge, Lighting, Flares, Chaff, TargetLock, Count }

internal static class MfdActions
{
    internal const int LightingButton = 15, AcknowledgeButton = 19;

    internal static MfdAction For(MfdPage page, int button, CockpitStation station)
    {
        if (MfdGeometry.PageOf(button, out _)) return MfdAction.Page;
        if (button == LightingButton) return MfdAction.Lighting;
        if (button == AcknowledgeButton) return MfdAction.Acknowledge;
        bool gunner = station is CockpitStation.Operator or CockpitStation.Gunner;
        return page switch
        {
            MfdPage.Weapons when gunner && station == CockpitStation.Operator => button switch
            {
                5 => MfdAction.SelectCannon, 6 => MfdAction.SelectMissiles, 7 => MfdAction.SelectRockets, 8 => MfdAction.TargetLock, 9 => MfdAction.NextBelt, _ => MfdAction.None
            },
            MfdPage.Weapons when gunner => button == 9 ? MfdAction.NextBelt : MfdAction.None,
            MfdPage.Defense when station is CockpitStation.Pilot or CockpitStation.Operator => button switch { 5 => MfdAction.Flares, 6 => MfdAction.Chaff, _ => MfdAction.None },
            MfdPage.Optics when gunner => button == 5 ? MfdAction.OpticMode : button == 6 ? MfdAction.TargetLock : MfdAction.None,
            _ => MfdAction.None
        };
    }

    internal static Word Label(MfdAction action) => action switch
    {
        MfdAction.SelectCannon => Word.Cannon, MfdAction.SelectMissiles => Word.Missiles, MfdAction.SelectRockets => Word.Rockets,
        MfdAction.Flares => Word.Flares, MfdAction.Chaff => Word.Chaff,
        MfdAction.TargetLock => Word.Track, MfdAction.NextBelt => Word.Belt, MfdAction.OpticMode => Word.Sensor, MfdAction.Acknowledge => Word.Acknowledge, MfdAction.Lighting => Word.Day,
        _ => Word.Count
    };

    internal static Word PageLabel(MfdPage page) => page switch
    {
        MfdPage.Flight => Word.FlightShort, MfdPage.Weapons => Word.WeaponsShort, MfdPage.Optics => Word.OpticsShort, MfdPage.Radar => Word.RadarShort,
        MfdPage.Defense => Word.DefenseShort, MfdPage.Systems => Word.SystemsShort, MfdPage.Map => Word.MapShort, _ => Word.CrewShort
    };

    internal static Word PageTitle(MfdPage page) => (Word)((int)Word.Flight + (int)page);
}
