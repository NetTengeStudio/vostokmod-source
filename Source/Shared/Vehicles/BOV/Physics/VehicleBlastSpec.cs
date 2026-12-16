namespace Vostok.Vehicles.Physics;

internal readonly struct VehicleBlastSpec
{
    internal readonly float ImpulseEnergyFraction, FragmentEnergyFraction, FragmentPenetrationMm;
    internal readonly float CharacterImpulse, CharacterDamage, StructureDamage, ItemDamage;
    internal readonly bool Specified;
    internal VehicleBlastSpec(float impulseEnergyFraction, float fragmentEnergyFraction, float fragmentPenetrationMm,
        float characterImpulse, float characterDamage, float structureDamage, float itemDamage)
    {
        ImpulseEnergyFraction = impulseEnergyFraction; FragmentEnergyFraction = fragmentEnergyFraction;
        FragmentPenetrationMm = fragmentPenetrationMm; CharacterImpulse = characterImpulse;
        CharacterDamage = characterDamage; StructureDamage = structureDamage; ItemDamage = itemDamage;
        Specified = true;
    }
    internal static VehicleBlastSpec For(VehicleAmmunitionType type) => type == VehicleAmmunitionType.Heat
        ? new(.002f, .03f, 30f, 20f, 40f, 80f, 50f) : new(.002f, .03f, 48f, 35f, 80f, 120f, 75f);
}
