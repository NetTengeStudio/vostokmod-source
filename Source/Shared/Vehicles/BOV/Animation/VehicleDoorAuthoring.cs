using System;
using System.IO;
using System.Xml.Linq;

namespace Vostok.Vehicles.Animation;

internal enum VehicleDoorAction : byte
{
    Seated, PlantFeet, Anticipate, Rise, Stand, Walk, Orient, Reach, Brace, UpperStep, LowerStep, Hang, Touchdown, Absorb, Recover
}

internal sealed class VehicleDoorAuthoring
{
    internal readonly float PlantNear, PlantFar, CockpitPlantNear, CockpitPlantFar;

    internal VehicleDoorAuthoring(XElement e)
    {
        if (e == null) throw new InvalidDataException("Door motion authoring is missing");
        PlantNear = Read(e, "plantNear", .05f, .5f); PlantFar = Read(e, "plantFar", .05f, .6f);
        if (PlantNear >= PlantFar) throw new InvalidDataException("Invalid foot placement order");
        CockpitPlantNear = Read(e, "cockpitPlantNear", .05f, .8f); CockpitPlantFar = Read(e, "cockpitPlantFar", .05f, .8f);
        if (CockpitPlantNear >= CockpitPlantFar) throw new InvalidDataException("Invalid cockpit foot placement order");
    }

    private static float Read(XElement e, string name, float min, float max)
    {
        if (!float.TryParse((string)e.Attribute(name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value) || value < min || value > max) throw new InvalidDataException("Invalid motion parameter: " + name);
        return value;
    }
}
