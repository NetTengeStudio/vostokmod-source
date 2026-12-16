using System;
using System.Globalization;
using System.Xml.Linq;

namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleFireControlSpec
{
    internal readonly float MaximumRangeMetres, UnderwaterRangeMetres, DelaySeconds, CooldownSeconds;
    internal readonly float ErrorMetres, RelativeError, BatteryJoules, PulseJoules, RechargeWatts;
    internal readonly float HeatPerPulseC, MaximumTemperatureC, CoolingWattsPerKelvin, HeatCapacity;
    internal readonly float MeasurementLifetimeSeconds, ManualStepMetres;
    internal readonly bool WeatherSensors;

    private VehicleFireControlSpec(ReadOnlySpan<float> v, bool weatherSensors)
    {
        WeatherSensors = weatherSensors;
        MaximumRangeMetres = v[0]; UnderwaterRangeMetres = v[1]; DelaySeconds = v[2]; CooldownSeconds = v[3];
        ErrorMetres = v[4]; RelativeError = v[5]; BatteryJoules = v[6]; PulseJoules = v[7]; RechargeWatts = v[8];
        HeatPerPulseC = v[9]; MaximumTemperatureC = v[10]; CoolingWattsPerKelvin = v[11]; HeatCapacity = v[12];
        MeasurementLifetimeSeconds = v[13]; ManualStepMetres = v[14];
    }

    internal VehicleFireControlSpec ToWorld(float scale)
    {
        if (!float.IsFinite(scale) || scale <= 0f) throw new ArgumentOutOfRangeException(nameof(scale));
        return new VehicleFireControlSpec([MaximumRangeMetres * scale, UnderwaterRangeMetres * scale, DelaySeconds, CooldownSeconds,
            ErrorMetres * scale, RelativeError, BatteryJoules, PulseJoules, RechargeWatts, HeatPerPulseC, MaximumTemperatureC,
            CoolingWattsPerKelvin, HeatCapacity, MeasurementLifetimeSeconds, ManualStepMetres * scale], WeatherSensors);
    }

    internal static bool TryParse(XElement element, out VehicleFireControlSpec spec)
    {
        string[] names = ["maximumRangeMetres", "underwaterRangeMetres", "delaySeconds", "cooldownSeconds",
            "errorMetres", "relativeError", "batteryJoules", "pulseJoules", "rechargeWatts", "heatPerPulseC",
            "maximumTemperatureC", "coolingWattsPerKelvin", "heatCapacity", "measurementLifetimeSeconds", "manualStepMetres"];
        ReadOnlySpan<float> minimum = [1, 1, .02f, .1f, 0, 0, 1, 1, 0, 0, 20, .1f, 1, .1f, .1f];
        ReadOnlySpan<float> maximum = [60000, 100, 5, 30, 10, .1f, 100000, 10000, 10000, 50, 200, 10000, 1000000, 30, 100];
        Span<float> values = stackalloc float[] { 2000, 25, .22f, 1.5f, .25f, .002f, 12000, 120, 300, 2, 80, 12, 800, 8, 25 };
        spec = default;
        for (int i = 0; i < names.Length; i++)
        {
            XAttribute attribute = element?.Attribute(names[i]);
            if (attribute == null) continue;
            if (!float.TryParse(attribute.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                !float.IsFinite(value) || value < minimum[i] || value > maximum[i]) return false;
            values[i] = value;
        }
        if (values[1] > values[0] || values[3] < values[2] || values[7] > values[6]) return false;
        bool sensors = false;
        if (element?.Attribute("weatherSensors") is { } flag)
        {
            if (flag.Value is not ("true" or "false")) return false;
            sensors = flag.Value == "true";
        }
        spec = new(values, sensors);
        return true;
    }
}
