using System;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Effects;

internal static class FxCatalog
{
    private static readonly FxRecipe[] recipes = new FxRecipe[(int)FxEffect.Count];
    internal static bool Loaded { get; private set; }

    internal static ref readonly FxRecipe Get(FxEffect effect) => ref recipes[(int)effect];

    internal static void Load(string file)
    {
        XElement root = XDocument.Load(file).Root ?? throw new InvalidDataException("Empty FX catalog");
        Span<bool> defined = stackalloc bool[(int)FxEffect.Count];
        foreach (XElement entry in root.Elements("Effect"))
        {
            FxEffect effect = Parse<FxEffect>(entry, "id");
            if (effect == FxEffect.Count || defined[(int)effect]) throw new InvalidDataException("Duplicate FX recipe " + effect);
            defined[(int)effect] = true;
            recipes[(int)effect] = new FxRecipe(Parse<FxShader>(entry, "shader"), Parse<FxLayer>(entry, "layer"),
                Number(entry, "life", .01f, 30), Number(entry, "radius", .5f, 600), Number(entry, "growth", 0, 6000),
                Number(entry, "growthDecay", 0, 60), Number(entry, "drag", 0, 30), Number(entry, "gravity", -2000, 4000),
                Number(entry, "buoyancy", -500, 500), Number(entry, "turbulence", 0, 400), Number(entry, "stretch", 0, 10),
                Number(entry, "spin", 0, 30), Number(entry, "emissive", 0, 8), Number(entry, "opacity", 0, 1),
                Number(entry, "light", 0, 4), Color(entry, "low"), Color(entry, "high"), (byte)Number(entry, "priority", 0, 3),
                entry.Attribute("variance") == null ? .3f : Number(entry, "variance", 0, 1.6f));
        }
        for (int i = 0; i < defined.Length; i++)
            if (!defined[i]) throw new InvalidDataException("Missing FX recipe " + (FxEffect)i);
        Loaded = true;
    }

    private static T Parse<T>(XElement element, string name) where T : struct, Enum =>
        Enum.TryParse(element.Attribute(name)?.Value, false, out T value) && Enum.IsDefined(value) ? value :
            throw new InvalidDataException($"Invalid FX {name}: {element.Attribute(name)?.Value}");

    private static float Number(XElement element, string name, float minimum, float maximum)
    {
        if (!float.TryParse(element.Attribute(name)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value) || value < minimum || value > maximum)
            throw new InvalidDataException($"Invalid FX {name}: {element.Attribute(name)?.Value}");
        return value;
    }

    private static Vector3 Color(XElement element, string name)
    {
        string[] parts = element.Attribute(name)?.Value.Split(',') ?? Array.Empty<string>();
        if (parts.Length != 3) throw new InvalidDataException("Invalid FX color " + name);
        Span<float> rgb = stackalloc float[3];
        for (int i = 0; i < 3; i++)
            rgb[i] = byte.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte channel) ? channel / 255f :
                throw new InvalidDataException("Invalid FX color component " + name);
        return new Vector3(rgb[0], rgb[1], rgb[2]);
    }
}
