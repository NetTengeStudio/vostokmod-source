#nullable enable annotations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

using Vostok.Vehicles.Damage;

namespace Vostok.Vehicles.Physics;

internal static class VehicleProjectileCatalog
{
    private static readonly (string Name, float Min, float Max)[] ThermalFields =
    [
        ("ambienttemperaturec", -50f, 60f), ("engineheatcapacity", 1000f, 10000000f),
        ("barrelheatcapacity", 1000f, 10000000f), ("engineheatwatts", 0f, 5000000f),
        ("fireheatwatts", 0f, 5000000f), ("enginecoolingwattsperkelvin", 1f, 100000f),
        ("barrelcoolingwattsperkelvin", 1f, 100000f), ("watercoolingmultiplier", 1f, 100f),
        ("shotheatfraction", 0f, .5f)
    ];
    private static readonly (string Name, float Min, float Max)[] VehicleCommonFields =
    [
        ("exhaustxdisplay", -2000f, 2000f), ("exhaustydisplay", -2000f, 2000f),
        ("enginedamagexdisplay", -2000f, 2000f), ("enginedamageydisplay", -2000f, 2000f)
    ];
    private static readonly (string Name, float Min, float Max)[] GroundPhysicsFields =
    [
        ("contactheight", -2f, 2f), ("sweepspeedthreshold", 1f, 30f), ("sweepskin", .005f, .5f),
        ("surfacetransitionlength", .05f, 4f), ("probetravel", .1f, 3f), ("restlength", .05f, 2f),
        ("suspensionfrequency", .25f, 8f), ("compressiondampingratio", 0f, 3f),
        ("rebounddampingratio", 0f, 3f), ("bumpstoplength", 0f, 2f),
        ("bumpstopmultiplier", 0f, 20f), ("maxloadfactor", 1f, 12f), ("grip", .05f, 1.5f),
        ("maxdriveforce", 1000f, 1000000f), ("maxbrakeforce", 1000f, 1000000f),
        ("maxspeed", 1f, 30f), ("maxreversespeed", .1f, 20f), ("slipgain", .1f, 100f),
        ("rollingcoefficient", 0f, .3f), ("idlerpm", 100f, 3000f),
        ("ratedrpm", 100f, 10000f), ("peaktorquerpm", 100f, 6000f), ("redlinerpm", 101f, 10000f),
        ("peaktorque", 100f, 50000f), ("engineresponserate", 100f, 30000f),
        ("finaldrive", .1f, 30f), ("sprocketradius", .05f, 2f),
        ("efficiency", .1f, 1f), ("reverseratio", .1f, 20f),
        ("gear1", .1f, 20f), ("gear2", .1f, 20f),
        ("shiftuprpm", 100f, 10000f), ("shiftdownrpm", 100f, 10000f),
        ("shifttime", 0f, 2f), ("clutchengagerate", .1f, 50f),
        ("clutchreleaserate", .1f, 100f), ("trackequivalentmass", 100f, 100000f),
        ("maximumpowerwatts", 100000f, 2000000f), ("enginedrag", 0f, 100000f), ("engineinertia", 0f, 50f)
    ];
    private static VehicleProjectileSpec[]? loaded;
    private static Dictionary<string, VehicleProjectileSpec>? projectilesByPrefab;
    private static Dictionary<string, VehicleAmmunitionLabel>? labels;
    private static Dictionary<string, VehicleMissileSpec>? missiles;
    private static Dictionary<string, VehicleMissileLook>? looks;
    private static Dictionary<string, VehicleHomingSpec>? homings;
    private static Dictionary<string, VehicleBodyDefinition>? vehicles;
    private static Dictionary<string, VehicleSurfaceDefinition>? surfaces;
    private static VehicleSurfaceZone[] surfaceZones = [];
    private static string? loadedDirectory;
    private static readonly HashSet<string> WarnedMessages = new(StringComparer.Ordinal);
    internal static float MaximumSensorDisplayReach { get; private set; }
    internal static string? LoadedSha256 { get; private set; }
    internal static bool IsInitialized => loadedDirectory != null;

    internal static void InitializeEnabledPackages()
    {
        if (IsInitialized) return;
        foreach (string root in Core.VehicleModelCatalog.DataDirectories())
        {
            if (!File.Exists(Path.Combine(root, "Data", "VehicleDefinitions.xml"))) continue;
            Initialize(root);
            return;
        }
    }

    internal static bool TryGetVehicle(string prefab, out VehicleBodyDefinition definition)
    {
        if (vehicles != null && vehicles.TryGetValue(prefab, out definition)) return true;
        definition = default;
        return false;
    }

    internal static VehicleSurfaceDefinition ResolveSurface(Fixture fixture,
        Vector2 contactPointSim, bool inWater, bool classifyWater = true)
    {
        Submarine frame = fixture?.Body.UserData switch
        {
            Item item => item.Submarine,
            Structure structure => structure.Submarine,
            _ => null
        };
        Vector2 display = ConvertUnits.ToDisplayUnits(contactPointSim + (frame?.SimPosition ?? Vector2.Zero));
        Hull contactHull = Hull.FindHull(display);
        float waterDepthDisplay = !classifyWater ? 0 : contactHull != null ? MathF.Max(0, contactHull.WorldSurface - display.Y) :
            inWater ? float.PositiveInfinity : 0;
        string id = waterDepthDisplay > 120f ? "vostok:deep-water" : waterDepthDisplay > .5f ? "vostok:shallow-water" :
            fixture != null && (fixture.CollisionCategories & Category.Cat8) != Category.None
                ? "vostok:rock" : "vostok:metal";
        byte priority = 0;
        for (int i = 0; i < surfaceZones.Length; i++)
        {
            ref readonly VehicleSurfaceZone zone = ref surfaceZones[i];
            if (zone.Priority <= priority || !zone.Contains(display)) continue;
            id = zone.SurfaceId;
            priority = zone.Priority;
        }
        return surfaces != null && surfaces.TryGetValue(id, out VehicleSurfaceDefinition result)
            ? result : VehicleSurfaceDefinition.Fallback;
    }

    internal static bool TryGet(VehicleAmmunitionType type, out VehicleProjectileSpec spec)
    {
        VehicleProjectileSpec[]? current = loaded;
        int index = (int)type;
        if (current != null && index > 0 && index < current.Length && current[index].Type == type)
        {
            spec = current[index];
            return true;
        }
        spec = default;
        return false;
    }

    internal static bool TryGetForPrefab(string prefab, out VehicleProjectileSpec spec)
    {
        if (prefab != null && projectilesByPrefab != null && projectilesByPrefab.TryGetValue(prefab, out spec)) return true;
        spec = default;
        return false;
    }

    internal static bool TryGetMissile(string prefab, out VehicleMissileSpec spec)
    {
        if (prefab != null && missiles != null && missiles.TryGetValue(prefab, out spec)) return true;
        spec = default;
        return false;
    }

    internal static bool TryGetHoming(string prefab, out VehicleHomingSpec spec)
    {
        if (prefab != null && homings != null && homings.TryGetValue(prefab, out spec)) return true;
        spec = default;
        return false;
    }

    internal static bool TryGetMissileLook(string prefab, out VehicleMissileLook look)
    {
        if (prefab != null && looks != null && looks.TryGetValue(prefab, out look)) return true;
        look = default;
        return false;
    }

    internal static bool TryGetLabel(string prefab, out VehicleAmmunitionLabel label)
    {
        if (labels != null && prefab != null && labels.TryGetValue(prefab, out label)) return true;
        label = default;
        return false;
    }

    internal static void Initialize(string packageDirectory)
    {
        packageDirectory = Core.VehicleModelCatalog.PackageRoot(packageDirectory);
        Core.VehicleModelCatalog.Initialize(packageDirectory);
        if (string.IsNullOrWhiteSpace(packageDirectory) || loadedDirectory != null) return;

        loaded = null;
        projectilesByPrefab = null;
        missiles = null;
        looks = null;
        homings = null;
        vehicles = null;
        surfaces = null;
        surfaceZones = [];
        LoadedSha256 = null;
        MaximumSensorDisplayReach = 0;
        loadedDirectory = packageDirectory;
        VehicleProjectileSpec[] next = new VehicleProjectileSpec[4];
        Dictionary<string, VehicleProjectileSpec> nextProjectiles = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, VehicleAmmunitionLabel> nextLabels = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, VehicleMissileSpec> nextMissiles = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, VehicleMissileLook> nextLooks = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, VehicleHomingSpec> nextHomings = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, VehicleBodyDefinition> nextVehicles = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, XElement> vehicleSources = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, VehicleSurfaceDefinition> nextSurfaces = new(StringComparer.OrdinalIgnoreCase);
        List<VehicleSurfaceZone> nextSurfaceZones = new(16);
        try
        {
            XDocument document = LoadEnabledDocuments(packageDirectory, out string hash);
            Core.VehicleWorldScale.Configure(Core.VehicleWorldScale.Default);
            foreach (XElement element in document.Root.Elements("Ballistics"))
            {
                if (Read(element, "worldScale", Core.VehicleWorldScale.Minimum, Core.VehicleWorldScale.Maximum, out float worldScale))
                    Core.VehicleWorldScale.Configure(worldScale);
                else Warn("ignored invalid ballistics world scale");
            }

            foreach (XElement element in document.Root.Elements("Ammunition"))
            {
                VehicleAmmunitionType type = (string?)element.Attribute("kind") switch
                {
                    "apfsds" => VehicleAmmunitionType.Apfsds,
                    "he" => VehicleAmmunitionType.HighExplosive,
                    "heat" => VehicleAmmunitionType.Heat,
                    _ => VehicleAmmunitionType.Safe
                };
                string prefab = (string?)element.Attribute("prefab") ?? string.Empty;
                string code = (string?)element.Attribute("code") ?? string.Empty, name = (string?)element.Attribute("name") ?? string.Empty,
                    nameRu = (string?)element.Attribute("nameRu") ?? string.Empty;
                if (type == VehicleAmmunitionType.Safe || prefab.Length == 0 || code.Length is 0 or > 6 || name.Length is 0 or > 32 ||
                    nameRu.Length is 0 or > 32 || !TryParse(element, type, out VehicleProjectileSpec spec) ||
                    !nextProjectiles.TryAdd(prefab, spec))
                {
                    Warn($"ignored invalid ammunition '{(string?)element.Attribute("id")}'");
                    continue;
                }
                nextLabels.Add(prefab, new VehicleAmmunitionLabel(code, name, nameRu));
                if ((string?)element.Attribute("guidance") is { } guidance)
                {
                    if (TryParseMissile(element, guidance, out VehicleMissileSpec missile) && TryParseLook(element, spec.CaliberMeters, out VehicleMissileLook look))
                    {
                        nextMissiles.Add(prefab, missile); nextLooks.Add(prefab, look);
                        if (missile.Guidance == VehicleMissileGuidance.Homing)
                        {
                            if (TryParseHoming(element, out VehicleHomingSpec homing)) nextHomings.Add(prefab, homing);
                            else { nextMissiles.Remove(prefab); nextLooks.Remove(prefab); Warn($"ignored invalid homing of '{(string?)element.Attribute("id")}'"); }
                        }
                    }
                    else Warn($"ignored invalid guidance or body of '{(string?)element.Attribute("id")}'");
                }
                if (prefab is "bovapshell" or "bovheshell" or "bovheatshell")
                    next[(int)type] = spec;
            }
            foreach (XElement element in document.Root.Elements("Vehicle"))
            {
                string prefab = (string?)element.Attribute("prefab") ?? string.Empty;
                string id = (string?)element.Attribute("id") ?? string.Empty;
                if (!TryParseVehicle(element, out VehicleBodyDefinition definition, out string rejection) ||
                    !HasAmmunition(nextProjectiles, in definition) ||
                    nextVehicles.ContainsKey(prefab) || vehicleSources.ContainsKey(id))
                {
                    Warn($"ignored invalid vehicle '{id}': {rejection ?? "missing ammunition or duplicate identity"}");
                    continue;
                }
                nextVehicles.Add(prefab, definition);
                vehicleSources.Add(id, element);
            }
            List<XElement> patches = new(document.Root.Elements("VehiclePatch"));
            bool[] applied = new bool[patches.Count];
            for (int pass = 0; pass < patches.Count; pass++)
            {
                bool progress = false;
                for (int i = 0; i < patches.Count; i++)
                {
                    if (applied[i]) continue;
                    XElement patch = patches[i];
                    string baseId = (string?)patch.Attribute("base") ?? string.Empty;
                    if (!vehicleSources.TryGetValue(baseId, out XElement? parent)) continue;
                    applied[i] = true;
                    progress = true;
                    XElement merged = MergeVehicle(parent, patch);
                    string prefab = (string?)merged.Attribute("prefab") ?? string.Empty;
                    string id = (string?)merged.Attribute("id") ?? string.Empty;
                    if (!TryParseVehicle(merged, out VehicleBodyDefinition definition, out string rejection) ||
                        !HasAmmunition(nextProjectiles, in definition) ||
                        nextVehicles.ContainsKey(prefab) || vehicleSources.ContainsKey(id))
                    {
                        Warn($"ignored invalid vehicle patch '{id}': {rejection ?? "missing ammunition or duplicate identity"}");
                        continue;
                    }
                    nextVehicles.Add(prefab, definition);
                    vehicleSources.Add(id, merged);
                }
                if (!progress) break;
            }
            for (int i = 0; i < patches.Count; i++)
            {
                if (!applied[i]) Warn($"unresolved or cyclic vehicle patch '{(string?)patches[i].Attribute("id")}'");
            }
            foreach (XElement element in document.Root.Elements("Surface"))
            {
                string id = (string?)element.Attribute("id") ?? string.Empty;
                if (!TryParseSurface(element, out VehicleSurfaceDefinition definition) ||
                    nextSurfaces.Count >= byte.MaxValue ||
                    !nextSurfaces.TryAdd(id, definition))
                {
                    Warn($"ignored invalid surface '{id}'");
                }
            }
            foreach (XElement element in document.Root.Elements("SurfaceZone"))
            {
                string id = (string?)element.Attribute("surface") ?? string.Empty;
                if (nextSurfaceZones.Count >= 64 || !nextSurfaces.ContainsKey(id) ||
                    !TryParseSurfaceZone(element, out VehicleSurfaceZone zone))
                {
                    Warn($"ignored invalid surface zone '{id}'");
                    continue;
                }
                nextSurfaceZones.Add(zone);
            }
            loaded = next;
            projectilesByPrefab = nextProjectiles;
            labels = nextLabels;
            missiles = nextMissiles;
            looks = nextLooks;
            homings = nextHomings;
            vehicles = nextVehicles;
            float sensorRange = 0;
            foreach (VehicleBodyDefinition vehicle in vehicles.Values) sensorRange = MathF.Max(sensorRange, vehicle.FireControl.MaximumRangeMetres);
            foreach (VehicleMissileSpec missile in missiles.Values) sensorRange = MathF.Max(sensorRange, missile.ControlRange);
            foreach (VehicleHomingSpec homing in homings.Values) sensorRange = MathF.Max(sensorRange, homing.Seeker.RangeMetres);
            MaximumSensorDisplayReach = sensorRange * 100;
            surfaces = nextSurfaces;
            surfaceZones = nextSurfaceZones.ToArray();
            LoadedSha256 = hash;
            Vostok.Core.ModLog.Message($"VOSTOK_VEHICLES_DATA vehicles={vehicles.Count} ammunition={projectilesByPrefab.Count} surfaces={surfaces.Count} version=1 sha256={LoadedSha256}");
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Warn($"vehicle data unavailable: {ex.Message}");
        }
    }

    private static XDocument LoadEnabledDocuments(string ownDirectory, out string hash)
    {
        XElement root = new("VehicleDefinitions", new XAttribute("version", "1"));
        using IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int accepted = 0;
        foreach (string directory in Core.VehicleModelCatalog.DataDirectories(ownDirectory))
        {
            if (accepted >= 32) break;
            string path = Path.Combine(directory, "Data", "VehicleDefinitions.xml");
            if (!File.Exists(path)) continue;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length > 1_048_576) { Warn($"ignored oversized vehicle data '{path}'"); continue; }
                XmlReaderSettings settings = new()
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 1_048_576,
                    MaxCharactersFromEntities = 0
                };
                using MemoryStream source = new(bytes, writable: false);
                using XmlReader reader = XmlReader.Create(source, settings);
                XDocument document = XDocument.Load(reader, LoadOptions.None);
                if (document.Root?.Name.LocalName != "VehicleDefinitions" ||
                    (string?)document.Root.Attribute("version") != "1")
                {
                    Warn($"ignored unsupported vehicle data '{path}'");
                    continue;
                }
                digest.AppendData(BitConverter.GetBytes(bytes.Length));
                digest.AppendData(bytes);
                foreach (XElement element in document.Root.Elements()) root.Add(new XElement(element));
                accepted++;
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                Warn($"ignored vehicle data '{path}': {ex.Message}");
            }
        }
        VehiclePackageFingerprint.Append(digest, ownDirectory);
        hash = Convert.ToHexString(digest.GetHashAndReset());
        return new XDocument(root);
    }

    internal static void Reset()
    {
        loaded = null;
        projectilesByPrefab = null;
        labels = null; missiles = null; looks = null; homings = null; MaximumSensorDisplayReach = 0;
        vehicles = null;
        surfaces = null;
        surfaceZones = [];
        loadedDirectory = null;
        Core.VehicleModelCatalog.Reset();
        Core.VehicleWorldScale.Configure(Core.VehicleWorldScale.Default);
        LoadedSha256 = null;
        WarnedMessages.Clear();
    }

    internal static bool TryParse(XElement e, VehicleAmmunitionType type, out VehicleProjectileSpec spec)
    {
        spec = default;
        if (!Read(e, "massKg", 0.001f, 1000f, out float mass) ||
            !Read(e, "caliberMeters", 0.001f, 2f, out float caliber) ||
            !Read(e, "muzzleSpeedMetersPerSecond", 1f, 5000f, out float speed) ||
            !Read(e, "ballisticCoefficient", 0.001f, 1000f, out float coefficient) ||
            !Read(e, "gravityScale", 0f, 10f, out float gravity) ||
            !Read(e, "penetrationMm", 0f, 10000f, out float penetration) ||
            !Read(e, "ricochetStartDegrees", 0f, 90f, out float start) ||
            !Read(e, "ricochetCertainDegrees", 0f, 90f, out float certain) ||
            !Read(e, "normalizationDegrees", 0f, 90f, out float normalization) ||
            !Read(e, "ricochetEnergyRetention", 0f, 1f, out float retention) ||
            !Read(e, "explosiveMassKg", 0f, 1000f, out float explosive) ||
            !Read(e, "explosionRadiusDisplay", 0f, 100000f, out float radius) ||
            certain <= start || normalization > start || (explosive == 0f) != (radius == 0f)) return false;
        float jetFraction = .35f, lifetime = 5f;
        if (e.Attribute("shapedChargeEnergyFraction") != null &&
            !Read(e, "shapedChargeEnergyFraction", 0f, 1f, out jetFraction)) return false;
        if (e.Attribute("lifetimeSeconds") != null &&
            !Read(e, "lifetimeSeconds", .05f, VehicleBallistics.MaximumFlightSeconds, out lifetime)) return false;
        if (!ReadOptional(e, "maximumRangeMetres", 50f, 50000f, 6000f, out float maximumRange) ||
            !ReadOptional(e, "dispersionMilliradians", 0f, 20f, .3f, out float dispersion)) return false;
        if (!ReadOptional(e, "muzzleVelocitySigma", 0f, .05f, -1f, out float velocitySigma) ||
            !ReadOptional(e, "armingDistanceMetres", 0f, 500f, -1f, out float arming)) return false;
        VehicleRodMaterial rod = VehicleRodMaterial.Default;
        if ((string?)e.Attribute("rodMaterial") is { } material)
        {
            if (type != VehicleAmmunitionType.Apfsds) return false;
            rod = material switch { "tungsten" => VehicleRodMaterial.TungstenAlloy, "uranium" => VehicleRodMaterial.DepletedUranium, "steel" => VehicleRodMaterial.Steel, _ => VehicleRodMaterial.Default };
            if (rod == VehicleRodMaterial.Default) return false;
        }
        VehicleBlastSpec defaults = VehicleBlastSpec.For(type);
        if (!ReadOptional(e, "blastImpulseEnergyFraction", 0, 1, defaults.ImpulseEnergyFraction, out float impulseFraction) ||
            !ReadOptional(e, "blastFragmentEnergyFraction", 0, 1, defaults.FragmentEnergyFraction, out float fragmentFraction) ||
            !ReadOptional(e, "blastFragmentPenetrationMm", 0, 10000, defaults.FragmentPenetrationMm, out float fragmentPenetration) ||
            !ReadOptional(e, "blastCharacterImpulse", 0, 10000, defaults.CharacterImpulse, out float characterImpulse) ||
            !ReadOptional(e, "blastCharacterDamage", 0, 10000, defaults.CharacterDamage, out float characterDamage) ||
            !ReadOptional(e, "blastStructureDamage", 0, 10000, defaults.StructureDamage, out float structureDamage) ||
            !ReadOptional(e, "blastItemDamage", 0, 10000, defaults.ItemDamage, out float itemDamage) ||
            impulseFraction + fragmentFraction + (type == VehicleAmmunitionType.Heat ? jetFraction : 0) > 1) return false;

        spec = new VehicleProjectileSpec(type, mass, caliber, speed, coefficient, gravity,
            penetration, start, certain, normalization, retention, explosive, radius, jetFraction, lifetime,
            new VehicleBlastSpec(impulseFraction, fragmentFraction, fragmentPenetration,
                characterImpulse, characterDamage, structureDamage, itemDamage),
            Core.VehicleWorldScale.Range, maximumRange, dispersion, velocitySigma, arming, rod);
        return true;
    }

    private static bool ReadOptional(XElement element, string name, float min, float max, float fallback, out float value)
    {
        value = fallback;
        return element.Attribute(name) == null || Read(element, name, min, max, out value);
    }

    internal static bool TryParseVehicle(XElement e, out VehicleBodyDefinition definition)
        => TryParseVehicle(e, out definition, out _);

    private static bool TryParseVehicle(XElement e, out VehicleBodyDefinition definition, out string rejection)
    {
        definition = default;
        rejection = "invalid vehicle identity, mass or dimensions";
        string prefab = (string?)e.Attribute("prefab") ?? string.Empty;
        if (prefab.Length == 0 || prefab.Length > 128 ||
            !Read(e, "massKg", 100f, 1_000_000f, out float mass) ||
            !Read(e, "widthDisplay", 1f, 100_000f, out _) ||
            !Read(e, "lengthDisplay", 1f, 100_000f, out float length)) return false;
        string model = (string?)e.Attribute("geometry") ?? string.Empty;
        rejection = "unknown vehicle geometry profile";
        if (!Core.VehicleModelCatalog.Contains(model)) return false;
        Core.VehicleGeometry layout = Core.VehicleModelCatalog.Get(model);
        foreach (var (name, min, max) in VehicleCommonFields)
        {
            rejection = "invalid physics attribute '" + name + "'";
            if (!Read(e, name, min, max, out _)) return false;
        }
        foreach (var field in ThermalFields)
        {
            rejection = "invalid thermal attribute '" + field.Name + "'";
            if (e.Attribute(field.Name) != null && !Read(e, field.Name, field.Min, field.Max, out _)) return false;
        }
        if (!layout.IsRotorcraft && !TryValidateGround(e, out rejection)) return false;
        if (e.Element("Wheeled") is { } wheeled)
        {
            rejection = "invalid wheeled drivetrain configuration";
            if (layout.Mobility.Kind != Core.VehicleMobilityKind.Wheeled || layout.RoadWheelCount != 3 ||
                !Read(e, "engineinertia", .001f, 1000, out _)) return false;
            try
            {
                Core.WheeledSpec spec = new(wheeled);
                spec.ValidateAxles(layout.LeftWheels);
                if (spec.LaunchRpm <= e.GetAttributeFloat("idlerpm", 0) || spec.LaunchRpm >= e.GetAttributeFloat("redlinerpm", 0)) return false;
            }
            catch (ArgumentException error) { rejection = error.Message; return false; }
        }
        bool carriesShells = layout.WeaponKind is Core.VehicleWeaponKind.Cannon or Core.VehicleWeaponKind.Howitzer || layout.Launcher != null;
        int shellSlots = 0;
        while (shellSlots < VehicleBodyDefinition.AmmunitionSlots && !string.IsNullOrEmpty((string?)e.Attribute(VehicleBodyDefinition.SlotAttribute(shellSlots)))) shellSlots++;
        rejection = carriesShells ? "a gun or launcher needs ammunition1 and filled slots in order" : "a belt-fed main weapon takes no shell slots";
        if (carriesShells != (shellSlots > 0)) return false;
        string[] ammunition = new string[shellSlots];
        for (int slot = 0; slot < VehicleBodyDefinition.AmmunitionSlots; slot++)
        {
            string shell = (string?)e.Attribute(VehicleBodyDefinition.SlotAttribute(slot)) ?? string.Empty;
            string capacity = VehicleBodyDefinition.CapacityAttribute(slot);
            rejection = "invalid ammunition capacity '" + capacity + "'";
            if (slot < shellSlots)
            {
                ammunition[slot] = shell;
                if (!ReadInteger(e, capacity, 1, Core.VehicleWeaponLimits.MaximumStowed, out _)) return false;
            }
            else if (shell.Length != 0 || e.Attribute(capacity) != null) return false;
        }
        rejection = "invalid ammunition capacity 'stowedRounds'";
        if (shellSlots > 0 ? !ReadInteger(e, "stowedRounds", 1, Core.VehicleWeaponLimits.MaximumStowed, out _) : e.Attribute("stowedRounds") != null) return false;
        rejection = "prefab identity does not match its geometry profile";
        if (Core.VehicleGeometry.TryForPrefab(prefab.ToIdentifier(), out Core.VehicleGeometry owned) && owned.Name != model) return false;

        List<VehicleBodyFixtureSpec> fixtures = new(8);
        float hullMargin = (layout.RearExtent - layout.FrontExtent) * 0.05f;
        float massShares = 0f;
        int weightedFixtures = 0;
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        foreach (XElement fixture in e.Elements("BodyFixture"))
        {
            string id = (string?)fixture.Attribute("id") ?? string.Empty;
            string role = (string?)fixture.Attribute("role") ?? string.Empty;
            rejection = "invalid fixture bounds, role or duplicate id '" + id + "'";
            if (fixtures.Count == 12 || id.Length == 0 || !ids.Add(id) ||
                role is not ("hull" or "roof" or "track" or "turret") ||
                !Read(fixture, "xDisplay", -100_000f, 100_000f, out float x) ||
                !Read(fixture, "yDisplay", -100_000f, 100_000f, out float y) ||
                !Read(fixture, "widthDisplay", 1f, 100_000f, out float w) ||
                !Read(fixture, "heightDisplay", 1f, 100_000f, out float h) ||
                x - w * 0.5f < layout.FrontExtent - hullMargin || x + w * 0.5f > layout.RearExtent + hullMargin ||
                MathF.Abs(y) + h * 0.5f > length * 0.55f) return false;
            VehicleFixtureRole fixtureRole = role switch
            {
                "roof" => VehicleFixtureRole.Roof,
                "track" => VehicleFixtureRole.Track,
                "turret" => VehicleFixtureRole.Turret,
                _ => VehicleFixtureRole.Hull
            };
            List<Vector2> points = new(8);
            foreach (XElement vertex in fixture.Elements("Vertex"))
            {
                rejection = "vertex outside bounds in fixture '" + id + "'";
                if (points.Count == 8 || !ReadFixtureCoordinate(vertex, "xDisplay", x - w * .5f, x + w * .5f, out float vx) ||
                    !ReadFixtureCoordinate(vertex, "yDisplay", y - h * .5f, y + h * .5f, out float vy)) return false;
                points.Add(new Vector2(vx, vy));
            }
            Vector2[] polygon = points.Count == 0 ? null : points.ToArray();
            rejection = "invalid convex polygon in fixture '" + id + "'";
            if (polygon != null && !IsValidFixturePolygon(polygon)) return false;
            float share = 0f;
            rejection = "invalid mass share in fixture '" + id + "'";
            if (fixture.Attribute("massShare") != null)
            {
                if (!Read(fixture, "massShare", .0001f, 1f, out share)) return false;
                weightedFixtures++; massShares += share;
            }
            float z0 = 0f, z1 = 0f;
            if (layout.IsRotorcraft)
            {
                rejection = "missing or invalid mesh depth in fixture '" + id + "'";
                if (polygon == null || !Read(fixture, "minimumDepthDisplay", -100_000f, 100_000f, out z0) ||
                    !Read(fixture, "maximumDepthDisplay", -100_000f, 100_000f, out z1) || z1 <= z0) return false;
            }
            Vector2[] wreckPolygon = null;
            if (fixture.Element("Wreck") is { } wreck)
            {
                points.Clear();
                foreach (XElement vertex in wreck.Elements("Vertex"))
                {
                    rejection = "invalid wreck vertex in fixture '" + id + "'";
                    if (points.Count == 8 || !Read(vertex, "xDisplay", -100_000f, 100_000f, out float vx) ||
                        !Read(vertex, "yDisplay", -100_000f, 100_000f, out float vy)) return false;
                    points.Add(new Vector2(vx, vy));
                }
                wreckPolygon = points.ToArray();
                rejection = "invalid convex wreck polygon in fixture '" + id + "'";
                if (!IsValidFixturePolygon(wreckPolygon)) return false;
            }
            fixtures.Add(new VehicleBodyFixtureSpec(x, y, w, h, fixtureRole, polygon, share, z0, z1, id, (string)fixture.Attribute("band"), wreckPolygon));
        }
        rejection = "missing fixtures or mass shares do not total one";
        if (fixtures.Count == 0) return false;
        if (weightedFixtures != 0 && (weightedFixtures != fixtures.Count || MathF.Abs(massShares - 1f) > .001f)) return false;
        List<VehicleHitZone> zones = new((int)VehicleModuleId.Count);
        ulong seenModules = 0ul;
        foreach (XElement zoneElement in e.Elements("DamageZone"))
        {
            string? zoneRejection = "too many damage zones";
            VehicleHitZone zone = default;
            if (zones.Count >= 64 || !ArmorData.TryParseZone(zoneElement, out zone, out zoneRejection))
            { rejection = zoneRejection ?? "invalid damage zone"; return false; }
            rejection = "duplicate projected rectangle for module '" + zone.Module + "'";
            for (int i = 0; i < zones.Count; i++)
                if (zones[i].Module == zone.Module && zones[i].Bounds == zone.Bounds) return false;
            seenModules |= 1ul << (int)zone.Module;
            zones.Add(zone);
        }

        rejection = "damage zones do not cover every module of this layout";
        ulong required = (1ul << (int)VehicleModuleId.Count) - 1ul;
        for (VehicleModuleId module = 0; module < VehicleModuleId.Count; module++)
            if (!VehicleCrewModules.Present(layout, module)) required &= ~(1ul << (int)module);
        if ((seenModules & required) != required) return false;
        XElement? audioElement = e.Element("AudioCurve");
        rejection = "missing or invalid audio curve";
        VehicleAudioDefinition audio = default;
        if (!layout.IsRotorcraft && (audioElement == null || !TryParseAudio(audioElement, out audio))) return false;
        rejection = "invalid fire control parameters";
        if (!VehicleFireControlSpec.TryParse(e.Element("FireControl"), out VehicleFireControlSpec fireControl)) return false;
        rejection = "invalid damage rules";
        if (!DamageRules.TryParse(e.Element("DamageRules"), out _)) return false;
        List<AddOnSection> addOns = new();
        foreach (XElement section in e.Elements())
        {
            if (!ArmorData.TryKind(section.Name.LocalName, out AddOnKind kind)) continue;
            rejection = "invalid add-on armor section";
            if (addOns.Count >= AddOnSection.Capacity || !ArmorData.TryParseAddOn(section, kind, out AddOnSection addOn)) return false;
            addOns.Add(addOn);
        }
        definition = new VehicleBodyDefinition(mass, fixtures.ToArray(), zones.ToArray(), addOns.ToArray(), audio,
            ammunition, e, fireControl);
        rejection = null;
        return true;
    }

    private static bool TryValidateGround(XElement e, out string? rejection)
    {
        foreach (var (name, min, max) in GroundPhysicsFields)
        {
            rejection = "invalid physics attribute '" + name + "'";
            if (!Read(e, name, min, max, out _)) return false;
        }
        rejection = "invalid suspension travel or engine/shift RPM ordering";
        if (!Read(e, "probetravel", .1f, 3f, out float travel) ||
            !Read(e, "restlength", .05f, 2f, out float rest) ||
            !Read(e, "bumpstoplength", 0f, 2f, out float bump) ||
            !Read(e, "idlerpm", 100f, 3000f, out float idle) ||
            !Read(e, "peaktorquerpm", 100f, 6000f, out float peak) ||
            !Read(e, "redlinerpm", 101f, 10000f, out float redline) ||
            !Read(e, "shiftdownrpm", 100f, 10000f, out float shiftDown) ||
            !Read(e, "shiftuprpm", 100f, 10000f, out float shiftUp) ||
            rest >= travel || bump >= rest || idle >= peak || peak >= redline ||
            shiftDown >= shiftUp) return false;
        foreach (XAttribute attribute in e.Attributes())
        {
            string name = attribute.Name.LocalName;
            bool reverse = name.StartsWith("reversegear", StringComparison.Ordinal);
            if (!reverse && !name.StartsWith("gear", StringComparison.Ordinal)) continue;
            int prefix = reverse ? 11 : 4, maximum = reverse ? Core.DrivetrainSpec.MaximumReverseGears : Core.DrivetrainSpec.MaximumForwardGears;
            rejection = "unsupported transmission ratio '" + name + "'";
            if (name.Length != prefix + 1 || name[prefix] < '1' || name[prefix] > '0' + maximum) return false;
        }
        float previousGear = float.MaxValue;
        bool forwardEnded = false;
        for (int gear = 1; gear <= Core.DrivetrainSpec.MaximumForwardGears; gear++)
        {
            string name = "gear" + gear.ToString(CultureInfo.InvariantCulture);
            if (gear > Core.DrivetrainSpec.MinimumForwardGears && e.Attribute(name) == null) { forwardEnded = true; continue; }
            rejection = "invalid or non-descending forward gear " + gear.ToString(CultureInfo.InvariantCulture);
            if (forwardEnded || !Read(e, name, .1f, 20f, out float ratio) || ratio >= previousGear) return false;
            previousGear = ratio;
        }
        rejection = "unknown engine type";
        if ((string?)e.Attribute("engine") is { } engine && engine != "diesel" && engine != "turbine" && engine != "petrol") return false;
        previousGear = float.MaxValue;
        bool reverseEnded = false;
        for (int gear = 1; gear <= Core.DrivetrainSpec.MaximumReverseGears; gear++)
        {
            string name = "reversegear" + gear.ToString(CultureInfo.InvariantCulture);
            if (e.Attribute(name) == null) { reverseEnded = true; continue; }
            rejection = "invalid, non-descending or non-contiguous reverse gear " + gear.ToString(CultureInfo.InvariantCulture);
            if (reverseEnded || !Read(e, name, .1f, 20f, out float ratio) || ratio >= previousGear) return false;
            if (gear == 1 && MathF.Abs(e.GetAttributeFloat("reverseratio", ratio) - ratio) > .0001f) return false;
            previousGear = ratio;
        }
        rejection = null;
        return true;
    }

    internal static bool TryParseAudio(XElement e, out VehicleAudioDefinition curve)
    {
        curve = default;
        if (!Read(e, "forwardReferenceSpeed", .5f, 50f, out float forward) ||
            !Read(e, "reverseReferenceSpeed", .5f, 50f, out float reverse) ||
            !Read(e, "reverseIdleGain", 0f, 1f, out float idle) ||
            !Read(e, "reverseLowBaseGain", 0f, 1f, out float lowBase) ||
            !Read(e, "reverseLowSpeedGain", 0f, 1f, out float lowSpeed) ||
            !Read(e, "reverseHighBaseGain", 0f, 1f, out float highBase) ||
            !Read(e, "reverseHighRpmGain", 0f, 1f, out float highRpm) ||
            !Read(e, "reverseTrackBaseGain", 0f, 1f, out float trackBase) ||
            !Read(e, "reverseTrackSpeedGain", 0f, 1f, out float trackSpeed) ||
            !Read(e, "reverseLowPitchBase", 0f, 1f, out float lowPitchBase) ||
            !Read(e, "reverseLowPitchRpm", 0f, 1f, out float lowPitchRpm) ||
            !Read(e, "reverseLowPitchSpeed", 0f, 1f, out float lowPitchSpeed) ||
            !Read(e, "reverseTrackPitchBase", 0f, 1f, out float trackPitchBase) ||
            !Read(e, "reverseTrackPitchSpeed", 0f, 1f, out float trackPitchSpeed)) return false;
        curve = new VehicleAudioDefinition(forward, reverse, idle, lowBase, lowSpeed,
            highBase, highRpm, trackBase, trackSpeed, lowPitchBase, lowPitchRpm,
            lowPitchSpeed, trackPitchBase, trackPitchSpeed);
        return true;
    }

    private static bool TryParseLook(XElement element, float calibre, out VehicleMissileLook look)
    {
        look = default;
        string[] colour = ((string?)element.Attribute("bodyColour") ?? string.Empty).Split(',');
        if (!Read(element, "lengthMetres", .2f, 8f, out float length) || length < calibre * 3f || colour.Length != 3) return false;
        Span<byte> channels = stackalloc byte[3];
        for (int i = 0; i < 3; i++)
            if (!byte.TryParse(colour[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out channels[i])) return false;
        look = new VehicleMissileLook(length, calibre, new Color(channels[0], channels[1], channels[2]));
        return true;
    }

    private static bool TryParseMissile(XElement element, string guidance, out VehicleMissileSpec spec)
    {
        spec = default;
        VehicleMissileGuidance? parsed = guidance switch
        {
            "wire" => VehicleMissileGuidance.Wire, "beam" => VehicleMissileGuidance.Beam, "radio" => VehicleMissileGuidance.Radio,
            "homing" => VehicleMissileGuidance.Homing, "none" => VehicleMissileGuidance.None, _ => null
        };
        if (parsed is not { } kind ||
            !Read(element, "cruiseSpeed", 50f, 1500f, out float cruise) || !Read(element, "burnSeconds", 0f, 60f, out float burn)) return false;
        float g = .5f, range = 100f;
        if (kind != VehicleMissileGuidance.None && (!Read(element, "maximumG", .5f, 60f, out g) || !Read(element, "controlRangeMetres", 100f, 15000f, out range))) return false;
        float hertz = Read(element, "loopHertz", .05f, 10f, out float h) ? h : .9f;
        float damping = Read(element, "loopDamping", .2f, 2f, out float d) ? d : .8f;
        float overfly = Read(element, "overflyMetres", 0f, 10f, out float o) ? o : 0f;
        float fuze = Read(element, "proximityMetres", 0f, 10f, out float f) ? f : 0f;
        float gather = Read(element, "gatherSeconds", 0f, 3f, out float t) ? t : .25f;
        float autopilot = Read(element, "autopilotSeconds", .005f, 2f, out float a) ? a : .08f;
        float angular = Read(element, "guidanceNoiseMilliradians", 0f, 20f, out float n) ? n : -1f;
        float linear = Read(element, "guidanceNoiseMetres", 0f, 20f, out float m) ? m : -1f;
        float reacquire = Read(element, "reacquireSeconds", 0f, 10f, out float r) ? r : .5f;
        MissileFuze mode = ((string?)element.Attribute("fuze") ?? "overfly") switch
        { "contact" => MissileFuze.Contact, "overfly" => MissileFuze.Overfly, "proximity" => MissileFuze.Proximity, _ => (MissileFuze)255 };
        if ((byte)mode > (byte)MissileFuze.Proximity) return false;
        float minimum = Read(element, "minimumLaunchRangeMetres", 0f, 15000f, out float minimumRange) ? minimumRange : 0f;
        if (minimum > range || mode == MissileFuze.Proximity && !(fuze > 0f)) return false;
        bool ground = (bool?)element.Attribute("proximityGroundTargets") ?? false;
        spec = new VehicleMissileSpec(kind, cruise, burn, g, range, hertz, damping, overfly, fuze, gather, Core.VehicleWorldScale.Range, autopilot, angular, linear, reacquire, mode, minimum, ground);
        return true;
    }

    private static bool TryParseHoming(XElement element, out VehicleHomingSpec spec)
    {
        spec = default;
        Combat.SeekerCue? cue = (string?)element.Attribute("seeker") switch
        {
            "heat" => Combat.SeekerCue.Heat, "laser" => Combat.SeekerCue.Laser, "radar" => Combat.SeekerCue.Radar, _ => null
        };
        Combat.AttackProfile? profile = (string?)element.Attribute("attack") switch
        {
            null or "direct" => Combat.AttackProfile.Direct, "top" => Combat.AttackProfile.Top, _ => null
        };
        if (cue is not { } seeker || profile is not { } attack ||
            !Read(element, "coneDegrees", 1f, 60f, out float cone) || !Read(element, "lockRangeMetres", 100f, 15000f, out float range) ||
            !Read(element, "lockSeconds", 0f, 10f, out float lockSeconds) || !Read(element, "turnDegreesPerSecond", 1f, 360f, out float turn)) return false;
        float hold = Read(element, "holdSeconds", 0f, 10f, out float h) ? h : .5f;
        float decoy = Read(element, "decoyChance", 0f, 1f, out float d) ? d : 0f;
        float decoyRadius = Read(element, "decoyRadiusMetres", 0f, 500f, out float r) ? r : 60f;
        float smoke = Read(element, "smokeToleranceMetres", 0f, 500f, out float m) ? m : 10f;
        float topHeight = Read(element, "topHeightMetres", 0f, 1000f, out float t) ? t : 0f;
        float topDive = Read(element, "topDiveDegrees", 5f, 85f, out float dive) ? dive : 40f;
        float scale = Core.VehicleWorldScale.Range, sim = scale, time = MathF.Sqrt(scale);
        float degrees = MathF.PI / 180f;
        ushort laserCode=0;
        if(seeker==Combat.SeekerCue.Laser && (element.Attribute("laserCode")==null || !ushort.TryParse((string)element.Attribute("laserCode"),out laserCode) || laserCode==0)) return false;
        var seekerSpec = new Combat.SeekerSpec(seeker, cone * degrees, range * sim, lockSeconds * time, hold * time, decoy, decoyRadius * sim, smoke * sim,laserCode);
        var homingSpec = new Combat.HomingSpec(turn * degrees / time, 1f, topHeight * sim, topDive * degrees);
        spec = new VehicleHomingSpec(in seekerSpec, in homingSpec, attack);
        return true;
    }

    private static XElement MergeVehicle(XElement parent, XElement patch)
    {
        XElement merged = new(parent);
        foreach (XAttribute attribute in patch.Attributes())
        {
            if (attribute.Name.LocalName != "base") merged.SetAttributeValue(attribute.Name, attribute.Value);
        }
        foreach (XElement replacement in patch.Elements())
        {
            string? key = (string?)replacement.Attribute("id") ??
                (string?)replacement.Attribute("module");
            XElement? old = null;
            foreach (XElement candidate in merged.Elements(replacement.Name))
            {
                string? candidateKey = (string?)candidate.Attribute("id") ??
                    (string?)candidate.Attribute("module");
                if (key == null || string.Equals(key, candidateKey, StringComparison.OrdinalIgnoreCase))
                {
                    old = candidate;
                    break;
                }
            }
            if (old == null) merged.Add(new XElement(replacement));
            else
            {
                foreach (XAttribute attribute in replacement.Attributes())
                    old.SetAttributeValue(attribute.Name, attribute.Value);
            }
        }
        return merged;
    }

    private static bool HasAmmunition(Dictionary<string, VehicleProjectileSpec> available,
        in VehicleBodyDefinition vehicle)
    {
        for (byte mode = 1; mode <= vehicle.ShellSlots; mode++)
            if (!available.ContainsKey(vehicle.Prefab(mode))) return false;
        return true;
    }

    internal static bool TryParseSurface(XElement e, out VehicleSurfaceDefinition definition)
    {
        definition = default;
        string id = (string?)e.Attribute("id") ?? string.Empty;
        if (id.Length < 3 || id.Length > 128 || id.IndexOf(':') < 1 ||
            !Read(e, "grip", 0f, 1f, out float grip) ||
            !Read(e, "rollingResistance", 0.001f, 100f, out float resistance) ||
            !Read(e, "slip", 0f, 1f, out float slip)) return false;
        string kindName = (string?)e.Attribute("effect") ?? id[(id.IndexOf(':') + 1)..].Replace("-", "");
        if (!Enum.TryParse(kindName, true, out VehicleSurfaceKind kind) || !Enum.IsDefined(typeof(VehicleSurfaceKind), kind))
        {
            if (e.Attribute("effect") != null) return false;
            kind = VehicleSurfaceKind.Metal;
        }
        float ricochetArmor = kind switch
        {
            VehicleSurfaceKind.Metal => 80f,
            VehicleSurfaceKind.Concrete => 100f,
            VehicleSurfaceKind.Rock => 160f,
            VehicleSurfaceKind.Ice => 10f,
            _ => 0f
        };
        if (e.Attribute("ricochetResistanceMm") != null &&
            !Read(e, "ricochetResistanceMm", 0, 10000, out ricochetArmor)) return false;
        float dust = kind switch { VehicleSurfaceKind.Dirt => 1f, VehicleSurfaceKind.Sand => 1.2f, VehicleSurfaceKind.Rock => .5f, VehicleSurfaceKind.Concrete => .35f,
            VehicleSurfaceKind.Snow => .3f, VehicleSurfaceKind.Mud => .05f, _ => 0f };
        float cohesion = kind switch { VehicleSurfaceKind.Mud => 1f, VehicleSurfaceKind.Snow => .8f, VehicleSurfaceKind.Dirt => .5f, VehicleSurfaceKind.Sand => .1f,
            VehicleSurfaceKind.Rock => .05f, _ => 0f };
        if (e.Attribute("dust") != null && !Read(e, "dust", 0, 2, out dust)) return false;
        if (e.Attribute("cohesion") != null && !Read(e, "cohesion", 0, 1, out cohesion)) return false;
        definition = new VehicleSurfaceDefinition(grip, resistance, slip, kind, ricochetArmor, dust, cohesion);
        return true;
    }

    private static bool TryParseSurfaceZone(XElement e, out VehicleSurfaceZone zone)
    {
        zone = default;
        string id = (string?)e.Attribute("surface") ?? string.Empty;
        if (!Read(e, "minXDisplay", -10_000_000f, 10_000_000f, out float minX) ||
            !Read(e, "minYDisplay", -10_000_000f, 10_000_000f, out float minY) ||
            !Read(e, "maxXDisplay", -10_000_000f, 10_000_000f, out float maxX) ||
            !Read(e, "maxYDisplay", -10_000_000f, 10_000_000f, out float maxY) ||
            !ReadInteger(e, "priority", 1, 255, out int priority) ||
            maxX <= minX || maxY <= minY) return false;
        zone = new VehicleSurfaceZone(id, minX, minY, maxX, maxY, (byte)priority);
        return true;
    }

    internal static bool IsValidFixturePolygon(ReadOnlySpan<Vector2> points)
    {
        if (points.Length is < 3 or > 8) return false;
        float areaTwice = 0f;
        for (int i = 0; i < points.Length; i++)
        {
            Vector2 a = points[i], b = points[(i + 1) % points.Length], c = points[(i + 2) % points.Length];
            if (!float.IsFinite(a.X) || !float.IsFinite(a.Y)) return false;
            Vector2 ab = b - a, bc = c - b;
            if (ab.LengthSquared() < 1f || ab.X * bc.Y - ab.Y * bc.X <= .01f) return false;

            for (int j = 0; j < points.Length; j++)
            {
                if (j == i || j == (i + 1) % points.Length) continue;
                Vector2 interior = points[j] - a;
                if (ab.X * interior.Y - ab.Y * interior.X <= .01f) return false;
            }
            areaTwice += a.X * b.Y - a.Y * b.X;
        }
        return float.IsFinite(areaTwice) && areaTwice > 2f;
    }

    private const float DisplayGrid = .1f;

    private static bool ReadFixtureCoordinate(XElement element, string name, float min, float max, out float value) =>
        Read(element, name, min - DisplayGrid * .5f, max + DisplayGrid * .5f, out value);

    private static bool Read(XElement element, string name, float min, float max, out float value)
    {
        if (!float.TryParse((string?)element.Attribute(name), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value) || !float.IsFinite(value)) return false;
        return value >= min && value <= max;
    }

    private static bool ReadInteger(XElement element, string name, int min, int max, out int value)
        => int.TryParse((string?)element.Attribute(name), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    private static int Count(VehicleProjectileSpec[] data)
    {
        int count = 0;
        for (int i = 1; i < data.Length; i++) if (data[i].Type != VehicleAmmunitionType.Safe) count++;
        return count;
    }

    private static void Warn(string message)
    {
        if (WarnedMessages.Count >= 32 || !WarnedMessages.Add(message)) return;
        Vostok.Core.ModLog.Error($"VOSTOK_VEHICLES_DATA {message}");
    }
}

internal readonly struct VehicleAmmunitionLabel
{
    internal readonly string Code, Name, NameRu;
    internal VehicleAmmunitionLabel(string code, string name, string nameRu) { Code = code; Name = name; NameRu = nameRu; }
}

internal enum VehicleFixtureRole : byte
{
    Hull,
    Roof,
    Track,
    Turret,
    Gun,
    SuspensionStop
}

internal readonly struct VehicleBodyFixtureSpec
{
    internal readonly float XDisplay;
    internal readonly float YDisplay;
    internal readonly float WidthDisplay;
    internal readonly float HeightDisplay;
    internal readonly VehicleFixtureRole Role;
    internal readonly Vector2[] VerticesDisplay;
    internal readonly Vector2[] WreckVerticesDisplay;
    internal readonly float MassShare;
    internal readonly Vector2 DepthDisplay;
    internal readonly string Id, Band;

    internal VehicleBodyFixtureSpec(float xDisplay, float yDisplay, float widthDisplay,
        float heightDisplay, VehicleFixtureRole role, Vector2[] verticesDisplay = null, float massShare = 0f, float minimumDepthDisplay = 0f, float maximumDepthDisplay = 0f,
        string id = null, string band = null, Vector2[] wreckVerticesDisplay = null)
    {
        Id = id;
        Band = band ?? id;
        XDisplay = xDisplay;
        YDisplay = yDisplay;
        WidthDisplay = widthDisplay;
        HeightDisplay = heightDisplay;
        Role = role;
        VerticesDisplay = verticesDisplay;
        WreckVerticesDisplay = wreckVerticesDisplay;
        MassShare = massShare;
        DepthDisplay = new Vector2(minimumDepthDisplay, maximumDepthDisplay);
    }
}

internal readonly struct VehicleMissileLook(float lengthMetres, float diameterMetres, Color colour)
{
    internal readonly float LengthMetres = lengthMetres, DiameterMetres = diameterMetres;
    internal readonly Color Colour = colour;
}

internal readonly struct VehicleBodyDefinition
{
    internal readonly float MassKg;
    internal readonly VehicleBodyFixtureSpec[] Fixtures;
    internal readonly VehicleBodyFixtureSpec[] WreckFixtures;
    internal readonly VehicleHitZone[] Zones;
    internal readonly AddOnSection[] AddOns;
    internal readonly VehicleAudioDefinition Audio;
    internal const int AmmunitionSlots = 3;
    private readonly string[] ammunition;
    internal readonly XElement Source;
    internal readonly VehicleFireControlSpec FireControl;
    internal readonly float TurretMassShare;

    internal VehicleBodyDefinition(float massKg, VehicleBodyFixtureSpec[] fixtures,
        VehicleHitZone[] zones, AddOnSection[] addOns, VehicleAudioDefinition audio, string[] ammunition,
        XElement source, VehicleFireControlSpec fireControl = default)
    {
        MassKg = massKg;
        Fixtures = fixtures;
        WreckFixtures = new VehicleBodyFixtureSpec[fixtures.Length];
        for (int i = 0; i < fixtures.Length; i++)
        {
            ref readonly VehicleBodyFixtureSpec shape = ref fixtures[i];
            WreckFixtures[i] = new VehicleBodyFixtureSpec(shape.XDisplay, shape.YDisplay, shape.WidthDisplay, shape.HeightDisplay,
                shape.Role, shape.WreckVerticesDisplay ?? shape.VerticesDisplay, shape.MassShare,
                shape.DepthDisplay.X, shape.DepthDisplay.Y, shape.Id, shape.Band);
        }
        Zones = zones;
        AddOns = addOns;
        Audio = audio;
        this.ammunition = ammunition;
        Source = source;
        FireControl = fireControl;
        TurretMassShare = 0f;
        for (int i = 0; i < fixtures.Length; i++)
            if (fixtures[i].Role == VehicleFixtureRole.Turret) TurretMassShare += fixtures[i].MassShare;
    }

    internal uint BandMask(string band)
    {
        uint mask = 0u;
        for (int i = 0; i < Fixtures.Length; i++) if (Fixtures[i].Band == band) mask |= 1u << i;
        if (mask == 0u) throw new InvalidOperationException("Vehicle definition has no body fixture band " + band);
        return mask;
    }

    internal VehicleBodyFixtureSpec[] CollisionFixtures(bool wrecked) => wrecked ? WreckFixtures : Fixtures;

    internal string Prefab(byte mode) => mode >= 1 && mode <= ShellSlots ? ammunition[mode - 1] : null;
    internal int Capacity(byte mode) => mode >= 1 && mode <= ShellSlots ? Source.GetAttributeInt(CapacityAttribute(mode - 1), 1) : 0;
    internal int StowedRounds => ShellSlots == 0 ? 0 : Source.GetAttributeInt("stowedRounds", 1);
    internal int ShellSlots => ammunition?.Length ?? 0;
    internal static string SlotAttribute(int slot) => "ammunition" + (slot + 1).ToString(CultureInfo.InvariantCulture);
    internal static string CapacityAttribute(int slot) => "capacity" + (slot + 1).ToString(CultureInfo.InvariantCulture);
}

internal readonly struct VehicleAudioDefinition
{
    internal static VehicleAudioDefinition Fallback => new(14f, 1.2f, .18f, .045f, .10f,
        .025f, .06f, .035f, .15f, .72f, .18f, .02f, .70f, .18f);
    internal readonly float ForwardReferenceSpeed, ReverseReferenceSpeed;
    internal readonly float ReverseIdleGain, ReverseLowBaseGain, ReverseLowSpeedGain;
    internal readonly float ReverseHighBaseGain, ReverseHighRpmGain;
    internal readonly float ReverseTrackBaseGain, ReverseTrackSpeedGain;
    internal readonly float ReverseLowPitchBase, ReverseLowPitchRpm, ReverseLowPitchSpeed;
    internal readonly float ReverseTrackPitchBase, ReverseTrackPitchSpeed;

    internal VehicleAudioDefinition(float forwardReferenceSpeed, float reverseReferenceSpeed,
        float reverseIdleGain, float reverseLowBaseGain, float reverseLowSpeedGain,
        float reverseHighBaseGain, float reverseHighRpmGain, float reverseTrackBaseGain,
        float reverseTrackSpeedGain, float reverseLowPitchBase, float reverseLowPitchRpm,
        float reverseLowPitchSpeed, float reverseTrackPitchBase, float reverseTrackPitchSpeed)
    {
        ForwardReferenceSpeed = forwardReferenceSpeed;
        ReverseReferenceSpeed = reverseReferenceSpeed;
        ReverseIdleGain = reverseIdleGain;
        ReverseLowBaseGain = reverseLowBaseGain;
        ReverseLowSpeedGain = reverseLowSpeedGain;
        ReverseHighBaseGain = reverseHighBaseGain;
        ReverseHighRpmGain = reverseHighRpmGain;
        ReverseTrackBaseGain = reverseTrackBaseGain;
        ReverseTrackSpeedGain = reverseTrackSpeedGain;
        ReverseLowPitchBase = reverseLowPitchBase;
        ReverseLowPitchRpm = reverseLowPitchRpm;
        ReverseLowPitchSpeed = reverseLowPitchSpeed;
        ReverseTrackPitchBase = reverseTrackPitchBase;
        ReverseTrackPitchSpeed = reverseTrackPitchSpeed;
    }
}

internal enum VehicleSurfaceKind : byte
{
    Metal, Concrete, Dirt, Sand, Rock, Mud, Snow, Ice, ShallowWater, DeepWater
}

internal readonly struct VehicleSurfaceDefinition
{
    internal static VehicleSurfaceDefinition Fallback => new(1f, 1f, 0f);
    internal readonly float Grip;
    internal readonly float RollingResistance;
    internal readonly float Slip;
    internal readonly VehicleSurfaceKind Kind;
    internal readonly float RicochetResistanceMm;
    internal readonly float Dust, Cohesion;

    internal VehicleSurfaceDefinition(float grip, float rollingResistance, float slip, VehicleSurfaceKind kind = VehicleSurfaceKind.Metal,
        float ricochetResistanceMm = 80f, float dust = 0f, float cohesion = 0f)
    {
        Dust = dust; Cohesion = cohesion;
        Grip = grip;
        RollingResistance = rollingResistance;
        Slip = slip;
        Kind = kind;
        RicochetResistanceMm = ricochetResistanceMm;
    }
}

internal readonly struct VehicleSurfaceZone
{
    internal readonly string SurfaceId;
    internal readonly float MinX, MinY, MaxX, MaxY;
    internal readonly byte Priority;

    internal VehicleSurfaceZone(string id, float minX, float minY, float maxX, float maxY, byte priority)
    {
        SurfaceId = id;
        MinX = minX;
        MinY = minY;
        MaxX = maxX;
        MaxY = maxY;
        Priority = priority;
    }

    internal bool Contains(Vector2 point)
        => point.X >= MinX && point.X <= MaxX && point.Y >= MinY && point.Y <= MaxY;
}
