using System;
using System.Globalization;
using System.Xml.Linq;

namespace Vostok.Vehicles.Damage;

internal readonly struct DamageRules
{
    internal readonly float HullDamagePerPenetration, HullDamagePerStop, StoppedModuleDamage;
    internal readonly float CoreModuleDamage, CoreCrewDamage, FragmentModuleDamage, FragmentCrewDamage;
    internal readonly float KineticFragments, ChemicalFragments, KineticConeRadians, ChemicalConeRadians;
    internal readonly float JetReachDisplay, FragmentReachDisplay, CrewVitality, ShockModuleDamagePerKg;

    private DamageRules(ReadOnlySpan<float> v)
    {
        HullDamagePerPenetration = v[0]; HullDamagePerStop = v[1]; StoppedModuleDamage = v[2];
        CoreModuleDamage = v[3]; CoreCrewDamage = v[4]; FragmentModuleDamage = v[5]; FragmentCrewDamage = v[6];
        KineticFragments = v[7]; ChemicalFragments = v[8];
        KineticConeRadians = v[9] * (MathF.PI / 180f); ChemicalConeRadians = v[10] * (MathF.PI / 180f);
        JetReachDisplay = v[11]; FragmentReachDisplay = v[12]; CrewVitality = v[13]; ShockModuleDamagePerKg = v[14];
    }

    private static readonly (string Name, float Fallback, float Min, float Max)[] Fields =
    [
        ("hulldamageperpenetration", 250f, 0f, 1000f),
        ("hulldamageperstop", 10f, 0f, 200f),
        ("stoppedmoduledamage", .05f, 0f, 1f),
        ("coremoduledamage", .7f, 0f, 2f),
        ("corecrewdamage", .95f, 0f, 2f),
        ("fragmentmoduledamage", .08f, 0f, 1f),
        ("fragmentcrewdamage", .2f, 0f, 1f),
        ("kineticfragments", 10f, 0f, 32f),
        ("chemicalfragments", 6f, 0f, 32f),
        ("kineticconedegrees", 22f, 0f, 80f),
        ("chemicalconedegrees", 12f, 0f, 80f),
        ("jetreachdisplay", 230f, 10f, 2000f),
        ("fragmentreachdisplay", 260f, 10f, 2000f),
        ("crewvitality", 100f, 1f, 1000f),
        ("shockmoduledamageperkg", .065f, 0f, 1f)
    ];

    internal static DamageRules Default
    {
        get
        {
            Span<float> values = stackalloc float[Fields.Length];
            for (int i = 0; i < Fields.Length; i++) values[i] = Fields[i].Fallback;
            return new DamageRules(values);
        }
    }

    internal static bool TryParse(XElement element, out DamageRules rules)
    {
        Span<float> values = stackalloc float[Fields.Length];
        bool valid = true;
        for (int i = 0; i < Fields.Length; i++)
        {
            var (name, fallback, min, max) = Fields[i];
            values[i] = fallback;
            if (element?.Attribute(name) is not { } attribute) continue;
            if (float.TryParse(attribute.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) &&
                float.IsFinite(value) && value >= min && value <= max) values[i] = value;
            else valid = false;
        }
        rules = new DamageRules(values);
        return valid;
    }
}
