using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal static class VehicleModelData
{
    internal static string Text(XElement e, string name)
    {
        string value = (string)e?.Attribute(name);
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512) throw new InvalidDataException("Missing model field: " + name);
        return value;
    }
    internal static float Number(XElement e, string name, float min = -5000, float max = 5000)
    {
        if (!float.TryParse(Text(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value) || value < min || value > max) throw new InvalidDataException("Invalid model field: " + name);
        return value;
    }
    internal static int Integer(XElement e, string name, int min, int max)
    {
        float value = Number(e, name, min, max);
        if (value != MathF.Truncate(value)) throw new InvalidDataException("Non-integer model field: " + name);
        return (int)value;
    }
    internal static XElement Child(XElement e, string name) => e.Element(name) ?? throw new InvalidDataException("Missing model section: " + name);
    internal static Vector2 Point(XElement e) => new(Number(e, "x"), Number(e, "y"));
    internal static Vector2[] Points(XElement e, int min, int max)
    {
        var result = new List<Vector2>();
        foreach (XElement point in e.Elements("Point")) result.Add(Point(point));
        if (result.Count < min || result.Count > max) throw new InvalidDataException("Invalid model point count: " + e.Name);
        return result.ToArray();
    }
    internal static string Resource(string directory, string relative)
    {
        if (Path.IsPathRooted(relative)) throw new InvalidDataException("Model assets must be package relative");
        string root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        string result = Path.GetFullPath(Path.Combine(root, relative));
        if (!result.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Model asset escapes its package");
        return result;
    }
}
