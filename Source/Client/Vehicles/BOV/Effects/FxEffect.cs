namespace Vostok.Vehicles.Effects;

internal enum FxEffect : byte
{
    MuzzleFlash, MuzzleFireball, MuzzleSmoke, BlastDust, Ember, SabotPetal, ShockRing, HeatHaze,
    ExplosionFlash, ExplosionFire, ExplosionSmoke, Debris,
    ModuleFlame, FireSmoke, Exhaust, ExhaustLoaded,
    TrackDust, TrackWake, ArmorDust, ImpactSpark, ImpactFlash,
    DustCloud, DustSheet, Clod, CookoffJet, CookoffEmber, Fireball,
    MgFlash, MgGas, MgSmoke, MgDust, MgSpark, MgBrassGlint,
    SootSmoke, DirtColumn, FragStreak, ShapedJet, WaterColumn, WaterDrop,
    HotChunk, FlameTongue, BurnSmoke, SmokeJet, MoltenDrop,
    FuelSpray, HydraulicSpray, SnowCloud, SprayMist,
    TipVapor, FlareCore, FlareSmoke, ChaffGlint, BladeShard,
    Count
}

internal enum FxShader : byte { Flash, Flame, Smoke, Spark, Debris, Shock, Haze }

internal enum FxLayer : byte { Alpha, Additive, Distortion }
