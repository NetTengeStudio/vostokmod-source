#nullable enable annotations
using System;
using System.Globalization;
using System.Xml.Linq;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Damage;

internal static class ArmorData
{
    internal static bool TryParseZone(XElement element, out VehicleHitZone zone, out string rejection)
    {
        zone = default;
        string name = (string?)element.Attribute("module") ?? string.Empty;
        rejection = "invalid integer coordinates, armor or module in damage zone '" + name + "'";
        if (!Enum.TryParse(name, false, out VehicleModuleId module) || module >= VehicleModuleId.Count ||
            !ReadInteger(element, "xDisplay", -100_000, 100_000, out int x) ||
            !ReadInteger(element, "yDisplay", -100_000, 100_000, out int y) ||
            !ReadInteger(element, "widthDisplay", 1, 100_000, out int w) ||
            !ReadInteger(element, "heightDisplay", 1, 100_000, out int h) ||
            !ReadInteger(element, "priority", 1, 255, out int priority) ||
            !Read(element, "frontArmorMm", .1f, 10000f, out float front) ||
            !Read(element, "sideArmorMm", .1f, 10000f, out float side) ||
            !Read(element, "rearArmorMm", .1f, 10000f, out float rear) ||
            !ReadOptional(element, "frontHeatMm", front, out float frontHeat) ||
            !ReadOptional(element, "sideHeatMm", side, out float sideHeat) ||
            !ReadOptional(element, "rearHeatMm", rear, out float rearHeat) ||
            !ReadOptional(element, "topArmorMm", side, out float top) ||
            !ReadOptional(element, "topHeatMm", top, out float topHeat)) return false;
        zone = new VehicleHitZone(module, new Rectangle(x, y, w, h), (byte)priority, new ArmorProfile(front, side, rear, top, frontHeat, sideHeat, rearHeat, topHeat));
        rejection = null!;
        return true;
    }

    internal static bool TryKind(string elementName, out AddOnKind kind)
    {
        switch (elementName)
        {
            case "ReactiveArmor": kind = AddOnKind.Explosive; return true;
            case "Screen": kind = AddOnKind.Screen; return true;
            case "AppliquePlate": kind = AddOnKind.Plate; return true;
            case "Stowage": kind = AddOnKind.Stowage; return true;
            default: kind = default; return false;
        }
    }

    internal static bool TryParseAddOn(XElement section, AddOnKind kind, out AddOnSection result)
    {
        result = default;
        float toughness = 0f;
        if (!ReadInteger(section, "xDisplay", -100_000, 100_000, out int x) ||
            !ReadInteger(section, "yDisplay", -100_000, 100_000, out int y) ||
            !ReadInteger(section, "widthDisplay", 1, 100_000, out int w) ||
            !ReadInteger(section, "heightDisplay", 1, 100_000, out int h) ||
            !Read(section, "kineticFactor", .05f, 1f, out float kinetic) ||
            !Read(section, "heatFactor", .05f, 1f, out float heat) ||
            section.Attribute("toughnessKJ") != null && !Read(section, "toughnessKJ", 1f, 100_000f, out toughness) ||
            !TryParseFacings((string?)section.Attribute("facings"), kind == AddOnKind.Screen ? AddOnSection.FacingsSides : AddOnSection.FacingsAll, out byte facings)) return false;
        result = new AddOnSection(new Rectangle(x, y, w, h), kinetic, heat, facings, kind, toughness * 1000f);
        return true;
    }

    private static bool TryParseFacings(string? text, byte fallback, out byte facings)
    {
        facings = 0;
        if (string.IsNullOrWhiteSpace(text)) { facings = fallback; return true; }
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            facings |= part switch { "front" => 1, "side" => 2, "rear" => 4, "top" => 8, _ => 0 };
        return facings != 0;
    }

    private static bool Read(XElement element, string name, float min, float max, out float value)
    {
        if (!float.TryParse((string?)element.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !float.IsFinite(value)) return false;
        return value >= min && value <= max;
    }

    private static bool ReadOptional(XElement element, string name, float fallback, out float value)
    {
        if (element.Attribute(name) == null) { value = fallback; return true; }
        return Read(element, name, .1f, 10000f, out value);
    }

    private static bool ReadInteger(XElement element, string name, int min, int max, out int value)
        => int.TryParse((string?)element.Attribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
}
