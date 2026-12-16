using System;
using System.Globalization;

namespace Vostok.Vehicles.Cockpit;

internal enum Word : ushort
{
    Flight, Weapons, Optics, Radar, Defense, Systems, Map, Crew,
    FlightShort, WeaponsShort, OpticsShort, RadarShort, DefenseShort, SystemsShort, MapShort, CrewShort,
    PowerOff, NoData, NotFitted, Off, Fail, Flag,
    Rotor, Engine1, Engine2, Torque, Tot, OilPressure, OilTemperature, Fuel, FuelFlow, Endurance, Range, Hydraulics, Bus, Battery, Generator,
    Gear, GearUp, GearDown, GearTransit, Hover, Manual, Sas, SasOff, Auto, Apu,
    Airspeed, GroundSpeed, Altitude, RadarAltitude, Vertical, Heading, LoadFactor, Slip,
    Cannon, Missiles, Rockets, Selected, Ready, Reloading, Salvo, All, Empty, Belt, InArc, OutOfArc, Launch, TooClose, TooFar, InRange, NoTarget, Cooldown, Heat,
    Sensor, Zoom, Track, Lost, Tv, Thermal, LowLight, WhiteHot, BlackHot,
    Rwr, Maws, Lws, Dircm, Flares, Chaff, Smoke, Aps, Program, Automatic,
    Sections, Fire, Leak, Detached, Blades, Upper, Lower, Clearance, Resonance,
    Pilot, Operator, Driver, Gunner, Commander, Passenger, Troops, Vacant, Aboard,
    StandbyHorizon, Compass, Acknowledge, MasterWarning, MasterCaution,
    PullUp, RotorRpm, EngineFire, EngineFailure, Gearbox, VortexRing, BladeClash, BladeStall, Overtorque, GearWarning, BingoFuel, LowFuel,
    HydraulicsLow, OnBattery, AutomationLost, GearFault, OpticsFault, StoresFault, OverG, GroundResonance, OilLow, Emergency,
    Speed, Rpm, GearLever, Coolant, Temperature, Hull, Tracks, Turret, Ammunition, Charge, Elevation, Azimuth, TimeOfFlight, Mission,
    Hatch, Open, Closed, Radio, Intercom, Laser, Overheat, TrackBroken, Afloat, Halt, Laid, Reserve, Loader, Coaxial, Launcher,
    Raised, Stowed, Raising, HighAngle, LowAngle, Day, Night, Nvg, Cargo, None, Window, Target, Acquiring, Occluded, OperatorLost, TargetRemoved, OutOfRange,
    MainRotor, TailRotor, Engineer, GrossMass, MassLimit, Overweight, FixedGuns, Count
}

internal static class CockpitText
{
    private static readonly string[] English =
    [
        "FLIGHT", "WEAPONS", "OPTICS / FLIR", "RADAR", "EW / DEFENSE", "SYSTEMS / DAMAGE", "MAP", "CREW / CARGO",
        "FLT", "WPN", "OPT", "RDR", "DEF", "SYS", "MAP", "CRW",
        "POWER OFF", "NO DATA", "NOT FITTED", "OFF", "FAIL", "FLAG",
        "NR", "ENG 1", "ENG 2", "TQ", "TOT", "OIL P", "OIL T", "FUEL", "FF", "ENDUR", "RANGE", "HYD", "BUS", "BATT", "GEN",
        "GEAR", "UP", "DOWN", "TRANSIT", "HOVER", "MANUAL", "SAS", "SAS OFF", "AUTO", "APU",
        "IAS", "GS", "ALT", "RALT", "VS", "HDG", "G", "SLIP",
        "GUN", "ATGM", "NAR", "SEL", "READY", "RELOAD", "SALVO", "ALL", "EMPTY", "BELT", "IN ARC", "OUT OF ARC", "LAUNCH", "MIN RNG", "MAX RNG", "IN RANGE", "NO TGT", "WAIT", "HEAT",
        "SENSOR", "ZOOM", "TRACK", "LOST", "TV", "IR", "LLTV", "WHOT", "BHOT",
        "RWR", "MAWS", "LWS", "DIRCM", "FLARES", "CHAFF", "SMOKE", "APS", "PROG", "AUTO",
        "SECTIONS", "FIRE", "LEAK", "DETACHED", "BLADES", "UPPER", "LOWER", "CLEAR", "RESON",
        "PILOT", "OPERATOR", "DRIVER", "GUNNER", "COMMANDER", "PASSENGER", "TROOPS", "VACANT", "ABOARD",
        "STBY ATT", "COMPASS", "ACK", "WARNING", "CAUTION",
        "PULL UP", "ROTOR RPM", "ENGINE FIRE", "ENGINE FAILURE", "MAIN GEARBOX", "VORTEX RING", "BLADE CLEARANCE", "BLADE STALL", "OVERTORQUE", "GEAR", "BINGO FUEL", "LOW FUEL",
        "HYD PRESS", "ON BATTERY", "AUTOPILOT LOST", "GEAR FAULT", "OPTICS FAULT", "STORES FAULT", "OVER G", "GND RESONANCE", "OIL PRESS", "EMERGENCY",
        "SPEED", "RPM", "GEAR", "COOLANT", "TEMP", "HULL", "TRACKS", "TURRET", "AMMO", "CHARGE", "ELEV", "AZIM", "TOF", "MISSION",
        "HATCH", "OPEN", "CLOSED", "RADIO", "INTERCOM", "LASER", "OVERHEAT", "TRACK BROKEN", "AFLOAT", "HALT TO FIRE", "LAID", "RESERVE", "LOADER", "COAX", "LAUNCHER",
        "RAISED", "STOWED", "RAISING", "HIGH ANGLE", "LOW ANGLE", "DAY", "NIGHT", "NVG", "CARGO", "NONE", "WINDOW", "TGT", "ACQUIRING", "OBSCURED", "OPERATOR LOST", "TARGET REMOVED", "OUT OF RANGE",
        "MAIN ROTOR", "TAIL ROTOR", "FLIGHT ENGINEER", "GROSS MASS", "TAKEOFF LIMIT", "OVERWEIGHT", "FIXED GUNS"
    ];

    private static readonly string[] Russian =
    [
        "ПОЛЁТ", "ВООРУЖЕНИЕ", "ОПТИКА / ТПВ", "РЛС", "РЭБ / ЗАЩИТА", "СИСТЕМЫ / ПОВРЕЖД.", "КАРТА", "ЭКИПАЖ / ГРУЗ",
        "ПОЛ", "ВООР", "ОПТ", "РЛС", "ЗАЩ", "СИСТ", "КАРТ", "ЭКИП",
        "НЕТ ПИТАНИЯ", "НЕТ ДАННЫХ", "НЕ УСТАНОВЛЕНО", "ВЫКЛ", "ОТКАЗ", "БЛЕНКЕР",
        "НВ", "ДВ 1", "ДВ 2", "КР", "ТГ", "Р МАСЛ", "Т МАСЛ", "ТОПЛ", "РАСХ", "ВРЕМЯ", "ДАЛЬН", "ГИДР", "ШИНА", "АКБ", "ГЕН",
        "ШАССИ", "УБР", "ВЫП", "ХОД", "ВИСЕН", "РУЧН", "САУ", "САУ ВЫКЛ", "АВТ", "ВСУ",
        "ПРИБ", "ПУТ", "ВЫС", "РВ", "ВАР", "КУРС", "ПЕРЕГР", "СКОЛЬЖ",
        "ПУШКА", "ПТУР", "НАР", "ВЫБР", "ГОТОВ", "ПЕРЕЗАР", "ЗАЛП", "ВСЕ", "ПУСТО", "ЛЕНТА", "В СЕКТОРЕ", "ВНЕ СЕКТОРА", "ПУСК", "МИН ДАЛ", "МАКС ДАЛ", "В ЗОНЕ", "НЕТ ЦЕЛИ", "ЖДИ", "НАГРЕВ",
        "ОЭС", "КРАТН", "СОПР", "СРЫВ", "ТВ", "ТПВ", "НТВ", "БЕЛ", "ЧЁРН",
        "СПО", "УФ ПУСК", "ЛАЗЕР", "ИК ПОДАВ", "ЛТЦ", "ДИП", "ДЫМ", "КАЗ", "ПРОГ", "АВТ",
        "СЕКЦИИ", "ПОЖАР", "ТЕЧЬ", "ОТДЕЛЕНА", "ЛОПАСТИ", "ВЕРХН", "НИЖН", "ЗАЗОР", "РЕЗОН",
        "ЛЁТЧИК", "ОПЕРАТОР", "МЕХ-ВОД", "НАВОДЧИК", "КОМАНДИР", "ПАССАЖИР", "ДЕСАНТ", "СВОБОДНО", "НА БОРТУ",
        "РЕЗ АГ", "КОМПАС", "КВИТ", "ОПАСНО", "ВНИМАНИЕ",
        "ВЫВОДИ", "ОБОРОТЫ НВ", "ПОЖАР ДВИГАТЕЛЯ", "ОТКАЗ ДВИГАТЕЛЯ", "ГЛАВНЫЙ РЕДУКТОР", "ВИХРЕВОЕ КОЛЬЦО", "СХЛЁСТ ЛОПАСТЕЙ", "СРЫВ НА ЛОПАСТЯХ", "ПРЕВЫШ КРУТ МОМ", "ШАССИ", "АВАРИЙНЫЙ ОСТАТОК", "МАЛО ТОПЛИВА",
        "ДАВЛ ГИДР", "ПИТ ОТ АКБ", "ОТКАЗ АВТОПИЛОТА", "НЕИСПР ШАССИ", "ОТКАЗ ОЭС", "ОТКАЗ ПОДВЕСОК", "ПРЕВЫШ ПЕРЕГР", "ЗЕМН РЕЗОНАНС", "ДАВЛ МАСЛА", "АВАРИЯ",
        "СКОР", "ОБ/МИН", "ПЕРЕД", "ОЖ", "ТЕМП", "КОРПУС", "ГУСЕН", "БАШНЯ", "БК", "ЗАРЯД", "ВОЗВ", "АЗИМ", "ПОДЛЁТ", "ЗАДАЧА",
        "ЛЮК", "ОТКР", "ЗАКР", "РАЦИЯ", "ПЕРЕГОВ", "ЛАЗЕР", "ПЕРЕГРЕВ", "СБРОС ГУСЕН", "НА ПЛАВУ", "ОСТАНОВИСЬ", "НАВЕДЕНО", "ЗАПАС", "ЗАРЯЖ", "ПКТ", "ПУ",
        "ПОДНЯТА", "ПОХОДН", "ПОДЪЁМ", "НАВЕСНАЯ", "НАСТИЛЬН", "ДЕНЬ", "НОЧЬ", "ПНВ", "ГРУЗ", "НЕТ", "ОКНО", "ЦЕЛЬ", "ЗАХВАТ", "ЗАКРЫТА", "НЕТ ОПЕРАТОРА", "ЦЕЛЬ УДАЛЕНА", "ВНЕ ДАЛЬНОСТИ",
        "НЕСУЩИЙ ВИНТ", "РУЛЕВОЙ ВИНТ", "БОРТТЕХНИК", "ПОЛНАЯ МАССА", "ВЗЛЁТНЫЙ ПРЕДЕЛ", "ПЕРЕГРУЗ", "КУРСОВЫЕ"
    ];

    static CockpitText()
    {
        if (English.Length != (int)Word.Count || Russian.Length != (int)Word.Count) throw new InvalidOperationException("Cockpit lexicon does not match Word");
    }

    internal static string Get(Word word, bool russian) => (russian ? Russian : English)[(int)word];

    internal static int Length => (int)Word.Count;
}

internal static class CockpitNumbers
{
    internal const int Minimum = -2000, Maximum = 20000;
    private static readonly string[] Cache = new string[Maximum - Minimum + 1];

    internal static string Of(int value)
    {
        if (value < Minimum || value > Maximum) return value.ToString(CultureInfo.InvariantCulture);
        ref string slot = ref Cache[value - Minimum];
        return slot ??= value.ToString(CultureInfo.InvariantCulture);
    }
}

internal struct Readout
{
    private int shown;
    private byte decimals;
    private bool primed;
    private string text;

    internal string Format(float value, int places = 0, string invalid = "---")
    {
        places = Math.Clamp(places, 0, 3);
        double factor = places switch { 0 => 1d, 1 => 10d, 2 => 100d, _ => 1000d };
        int number = float.IsFinite(value) ? (int)Math.Clamp(Math.Round(value * factor), int.MinValue + 1d, int.MaxValue) : int.MinValue;
        if (primed && number == shown && decimals == places && text != null) return text;
        primed = true; shown = number; decimals = (byte)places;
        if (number == int.MinValue) return text = invalid;
        return text = places == 0 ? number.ToString(CultureInfo.InvariantCulture) : (number / factor).ToString(places switch { 1 => "0.0", 2 => "0.00", _ => "0.000" }, CultureInfo.InvariantCulture);
    }

    internal string Clock(float seconds)
    {
        int whole = float.IsFinite(seconds) && seconds >= 0f ? (int)MathF.Min(seconds, 359999f) : -1;
        if (primed && whole == shown && decimals == 9 && text != null) return text;
        primed = true; shown = whole; decimals = 9;
        if (whole < 0) return text = "--:--";
        return text = (whole / 3600).ToString("0", CultureInfo.InvariantCulture) + ":" + (whole / 60 % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    internal void Reset() { primed = false; text = null; }
}
