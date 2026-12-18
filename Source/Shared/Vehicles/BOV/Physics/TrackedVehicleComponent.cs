using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;

using Vostok.Vehicles.Damage;
namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleComponent : ItemComponent
{
    internal readonly VehicleInteractionState Interaction = new();
    [Serialize(false, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool CabHeater { get => Interaction.Cabin?.Requested ?? false; set { if (Interaction.Cabin is { } cab) cab.Requested = value; } }
    [Serialize(false, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool ParkingBrake { get => Interaction.Cabin?.Parking ?? false; set { if (Interaction.Cabin is { } cab) cab.Parking = value; } }
    [Serialize(true, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool RoadLights { get => Interaction.Cabin?.Lights ?? true; set { if (Interaction.Cabin is { } cab) cab.Lights = value; } }
    [Serialize(-150f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float CabTemperatureC
    {
        get => Interaction.Cabin?.Temperature ?? -150f;
        set { if (Interaction.Cabin is { } cab && float.IsFinite(value) && value is >= -100 and <= 100) cab.Temperature = value; }
    }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int OpenTruckDoors
    {
        get => Interaction.Hatches?.OpenMask ?? Interaction.Cabin?.SavedDoors ?? 0;
        set { if (Interaction.Cabin is { } cab) cab.SavedDoors = value & 15; }
    }
    internal VehicleOpticalTracking OpticalTracking;
    internal VehicleSensorSystem.Horizon SensorHorizon;
    internal VehicleLaserDesignator LaserDesignator;
    internal VehicleSeekerVisibility StoreSeekerVisibility;
    private Combat.SensorSuite sensors;
    internal Combat.SensorSuite Sensors => sensors ??= new Combat.SensorSuite(Spec.Geometry.Sensors);
#if CLIENT
    internal Vostok.Vehicles.Cockpit.CanopyWashSample CanopyWash;
#endif
    internal GunClearanceMemo GunClearance;
    private VehicleWorldClearance missileSightClearance;
    internal VehicleWorldClearance MissileSightClearance => missileSightClearance ??= new VehicleWorldClearance(null, item);
    internal readonly VehicleSpec Spec;
    private CharacterTeamType vehicleTeam;
    [Serialize(CharacterTeamType.None, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public CharacterTeamType VehicleTeam { get => vehicleTeam; set => vehicleTeam = value is CharacterTeamType.Team1 or CharacterTeamType.Team2 ? value : CharacterTeamType.None; }
    private VehicleTacticalState tactical;
    internal VehicleTacticalState Tactical => tactical ??= new VehicleTacticalState(item, this);
    [Serialize(false, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool CommanderHatchOpen { get => Tactical.HatchOpen; set => Tactical.HatchOpen = value; }
    [Serialize(150, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int MachineGunRounds { get => Tactical.MachineGunRounds; set => Tactical.MachineGunRounds = Math.Clamp(value, 0, 150); }
    [Serialize(450, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int MachineGunReserve { get => Tactical.MachineGunReserve; set => Tactical.MachineGunReserve = Math.Clamp(value, 0, 1500); }
    [Serialize(6, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int SmokeRounds { get => Tactical.SmokeRounds; set => Tactical.SmokeRounds = Math.Clamp(value, 0, 24); }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float TurretYaw { get => Tactical.TurretYaw; set { if (float.IsFinite(value)) Tactical.TurretTarget = Tactical.TurretYaw = MathHelper.WrapAngle(value); } }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float WreckAgeSeconds { get => Tactical.WreckAge; set { if (float.IsFinite(value)) Tactical.WreckAge = Math.Clamp(value, 0, 65535); } }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int CrewRadioMode { get => Tactical.RadioMode; set => Tactical.RadioMode = (byte)Math.Clamp(value, 0, 1); }
    [Serialize(1, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int CrewRadioChannel { get => Tactical.RadioChannel; set => Tactical.RadioChannel = (byte)Math.Clamp(value, 1, 16); }
    [Serialize(-1f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float CookoffAgeSeconds { get => Tactical.CookoffAge; set { if (float.IsFinite(value)) Tactical.CookoffAge = Math.Clamp(value, -1, 60); } }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int CookoffStage { get => Tactical.CookoffStage; set => Tactical.CookoffStage = Math.Clamp(value, 0, 5); }
    [Serialize(0, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public int CookoffExplosiveRounds { get => Tactical.CookoffRounds; set => Tactical.CookoffRounds = Math.Clamp(value, 0, 1000); }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float CommanderGunYaw { get => Tactical.MachineGunYaw; set { if (float.IsFinite(value)) Tactical.MachineGunYaw = MathHelper.WrapAngle(value); } }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float CommanderGunElevation { get => Tactical.MachineGunPitch; set { if (float.IsFinite(value)) Tactical.MachineGunPitch = Math.Clamp(value, -.6f, 1.5f); } }
    [Serialize("", IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public string AutomaticAmmunition
    {
        get
        {
            var text = new System.Text.StringBuilder(32);
            for (int station = 0; station < VehicleAutomaticStations.Count; station++)
            {
                if (station > 0) text.Append('|');
                Tactical.Automatic((VehicleAutomaticStation)station)?.Write(text);
            }
            return text.ToString();
        }
        set
        {
            if (string.IsNullOrEmpty(value)) return;
            string[] records = value.Split('|');
            if (records.Length != VehicleAutomaticStations.Count) return;
            for (int station = 0; station < records.Length; station++)
                if (records[station].Length > 0) Tactical.Automatic((VehicleAutomaticStation)station)?.Read(records[station]);
        }
    }
    internal readonly VehicleSteeringState Steering = new();
    internal readonly Rotorcraft.RotorcraftRuntime Rotor;
    private Character rotorInputOwner, storeSelectionOwner;
    internal Character RotorInputOwner => rotorInputOwner;

    internal bool AcceptRotorInput(Character pilot, uint sequence, in Rotorcraft.PilotInput input, uint? ownerEpoch = null)
    {
        if (Rotor == null || pilot == null || Rotor.Cinematic.Active) return false;
        AcceptRotorOwner(pilot);
        return Rotor.Accept(pilot.ID, sequence, in input, ownerEpoch);
    }

    internal void AcceptRotorOwner(Character pilot)
    {
        if (Rotor == null || Rotor.Cinematic.Active || ReferenceEquals(rotorInputOwner, pilot)) return;
        rotorInputOwner = pilot;
        Rotor.InputOwner = 0; Rotor.InputSequence = 0; Rotor.InputAge = float.PositiveInfinity;
        Rotor.Stores.BeginSalvoOwner(pilot?.ID ?? 0);
    }

    internal void AcceptStoreOwner(Character gunner)
    {
        if (Rotor == null || ReferenceEquals(storeSelectionOwner, gunner)) return;
        storeSelectionOwner = gunner;
        Rotor.Stores.BeginSelectionOwner(gunner?.ID ?? 0);
        Tactical.TriggerHeld[(int)VehicleAutomaticStation.Main] = 0f;
    }
    [Serialize(true, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool RotorGearDown { get => Rotor?.GearDown ?? savedGearDown; set { savedGearDown = value; if (Rotor != null) Rotor.GearDown = value; } }
    private bool savedGearDown = true;
    private string savedRotorState = "";
    private bool rotorStateLoaded;
    [Serialize("", IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public string RotorcraftState
    {
        get => Rotor == null ? savedRotorState : Rotorcraft.RotorcraftSave.Write(Rotor, Ignition.Requested);
        set
        {
            savedRotorState = value ?? "";
            if (rotorStateLoaded) RestoreRotorcraft();
        }
    }
    private void RestoreRotorcraft()
    {
        if (Rotor == null || savedRotorState.Length == 0) return;
        if (!Rotorcraft.RotorcraftSave.Restore(savedRotorState, Rotor, item.body?.Rotation ?? 0f, Steering.Heading, out bool master))
        { Vostok.Core.ModLog.Error("BOV_ROTOR_SAVE invalid rotorcraft record; previous state retained"); return; }
        Ignition.Requested = master;
        Rotor.WrittenTiltRate = item.body?.AngularVelocity ?? 0f;
    }
    internal readonly VehicleIgnition Ignition = new();
    [Serialize(false, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool TurretDetached { get; set; }
    internal Vector2 SeparationImpulse, SeparationPoint;
    [Serialize(false, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool IgnitionOn { get => Ignition.Requested; set => Ignition.Requested = value; }
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float HullHeading { get => Steering.Heading; set => Steering.Restore(value); }
    internal readonly float SimulationMassKg;
    internal readonly VehicleThermalSpec ThermalSpec;
    internal readonly VehicleContactDamageSpec ContactDamage;
    internal readonly DamageRules Rules;
    internal readonly AddOnSection[] AddOns = System.Array.Empty<AddOnSection>();
    internal readonly VehicleHitZone[] DamageZones;
    private readonly VehicleHitZone[] detachedDamageZones;
    private readonly Vector2[] moduleCentres = new Vector2[VehicleModuleState.ModuleCount];
    private uint measuredModuleCentres;
    internal VehicleHitZone[] ActiveDamageZones => TurretDetached ? detachedDamageZones : DamageZones;
    internal readonly Microsoft.Xna.Framework.Vector2 ExhaustEmitter, EngineDamageEmitter;
    internal readonly VehicleDamageDecalState Decals = new();
    [Serialize("", IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public string DamageMarks
    {
        get => Decals.Save();
        set { if (!Decals.Restore(value)) Vostok.Core.ModLog.Error("BOV_DECAL_SAVE invalid record; previous marks retained"); }
    }
    private float engineTemperature = 10f, barrelTemperature = 10f;
    private float fireSuppression;
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float FireSuppressionSeconds
    { get => fireSuppression; set { if (float.IsFinite(value)) fireSuppression = Math.Clamp(value, 0, 30); } }
    internal bool FireSuppressed => fireSuppression > 0;
    internal bool Burning { get; private set; }
    internal byte Relocations;
    private float wreckFire, sootExposure;
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float SootExposureSeconds
    { get => sootExposure; set { if (float.IsFinite(value)) sootExposure = Math.Clamp(value, 0f, 84f); } }
    internal byte SootLevel => (byte)Math.Clamp((int)MathF.Ceiling(sootExposure / 7f), 0, 12);
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float WreckFireSeconds
    { get => wreckFire; set { if (float.IsFinite(value)) wreckFire = Math.Clamp(value, 0, 90); } }

    [Serialize(10f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float EngineTemperatureC
    { get => engineTemperature; set { if (float.IsFinite(value)) engineTemperature = Math.Clamp(value, -100f, 1000f); } }

    [Serialize(10f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float BarrelTemperatureC
    { get => barrelTemperature; set { if (float.IsFinite(value)) barrelTemperature = Math.Clamp(value, -100f, 1000f); } }
    private bool previousBullet;
    private bool ccdConfigured;
    private VehicleModuleState modules;
    private bool invalidSaveReported;
    internal TreadSnowState TreadSnow;
    internal VehicleModuleState Modules => modules ??= new VehicleModuleState();
    internal readonly Damage.ArmorWear ArmorWear = new();

    [Serialize("", IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public string ModuleHealth
    {
        get => Modules.SaveHealth();
        set
        {
            if (Modules.RestoreHealth(value) || invalidSaveReported) return;
            invalidSaveReported = true;
            Vostok.Core.ModLog.Error("BOV_MODULE_SAVE invalid module health record; current state retained");
        }
    }

    public VostokVehicleComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "TrackedVehicleComponent";
        VehicleProjectileCatalog.Initialize(VehicleModelCatalog.PackageRoot(element.ContentPackage.Dir));
        bool hasDefinition = VehicleProjectileCatalog.TryGetVehicle(item.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition);
        if (!hasDefinition && VehicleGeometry.TryForPrefab(item.Prefab.Identifier, out VehicleGeometry owned))
            throw new InvalidOperationException($"VOSTOK_VEHICLES_MODEL missing '{owned.Name}' definition for '{item.Prefab.Identifier}'; refusing to substitute another vehicle profile. See VOSTOK_VEHICLES_DATA diagnostics.");
        ContentXElement source = hasDefinition ? new ContentXElement(element.ContentPackage, definition.Source) : element;
        Spec = hasDefinition ? VehicleSpec.FromXml(source) : VehicleSpec.Tank;
        Ignition.Configure(Spec.Geometry.StartSeconds, Spec.Geometry.Name == "c4310");
        if (Spec.Geometry.Rotorcraft is { } rotorcraft)
        {
            Rotor = new Rotorcraft.RotorcraftRuntime(rotorcraft, (uint)item.ID * 2654435761u) { GearDown = savedGearDown };
            Modules.Detachable = Rotorcraft.AirframeSections.Modules(rotorcraft.Sections);
        }
        Vostok.Core.ModLog.Message(FormattableString.Invariant($"BOV_MODEL prefab={item.Prefab.Identifier} geometry={Spec.Geometry.Name} scale={item.Scale:0.000000}"));
        ThermalSpec = new(source);
        if (Spec.Geometry.Name == "c4310") Interaction.Cabin = new C4310Cabin(source);
        ContactDamage = new(source);
        DamageZones = definition.Zones;
        if (DamageZones != null)
        {
            int count = 0;
            for (int i = 0; i < DamageZones.Length; i++)
            {
                int module = (int)DamageZones[i].Module;
                uint bit = 1u << module;
                if ((measuredModuleCentres & bit) == 0)
                {
                    moduleCentres[module] = new Vector2(-DamageZones[i].Bounds.Center.X, -DamageZones[i].Bounds.Center.Y);
                    measuredModuleCentres |= bit;
                }
                if (!VehicleCrewModules.TurretMounted(Spec.Geometry, DamageZones[i].Module)) count++;
            }
            detachedDamageZones = new VehicleHitZone[count];
            for (int i = 0, next = 0; i < DamageZones.Length; i++)
                if (!VehicleCrewModules.TurretMounted(Spec.Geometry, DamageZones[i].Module)) detachedDamageZones[next++] = DamageZones[i];
        }
        SimulationMassKg = definition.MassKg > 0 ? definition.MassKg : 46000f;
        DamageRules.TryParse((definition.Source ?? element.Element)?.Element("DamageRules"), out Rules);
        if (definition.AddOns != null) AddOns = definition.AddOns;
        ExhaustEmitter = new(ReadEmitter(source, "exhaustxdisplay", 425), ReadEmitter(source, "exhaustydisplay", 142));
        EngineDamageEmitter = new(ReadEmitter(source, "enginedamagexdisplay", 325), ReadEmitter(source, "enginedamageydisplay", 160));
    }

    internal Vector2 ModuleWorldCenter(VehicleModuleId module, Vector2 fallbackDisplay)
    {
        int index = (int)module;
        Vector2 local = (uint)index < (uint)moduleCentres.Length && (measuredModuleCentres & (1u << index)) != 0 ? moduleCentres[index] : fallbackDisplay;
        Vector3 point = new(local.X, local.Y, 0);
        return VehiclePoseSockets.World(item, VehiclePoseSockets.Transform(item, point, VehicleCrewModules.TurretMounted(Spec.Geometry, module)));
    }

    private static float ReadEmitter(ContentXElement source, string name, float fallback)
    {
        float value = source.GetAttributeFloat(name, fallback);
        return float.IsFinite(value) && MathF.Abs(value) <= 2000 ? value : fallback;
    }

    internal void AdvanceThermal(float engineRpm, float load, bool engineRunning, bool fire, float dt)
    {
        fire |= wreckFire > 0 && !FireSuppressed && !item.InWater;
        Burning = fire;
        if (fire && VehicleFleetStore.IsAuthoritative && float.IsFinite(dt) && dt > 0f)
        {
            SootExposureSeconds += dt;
            if (wreckFire > 0 && Spec.Wheeled != null && Weather.SnowRuntime.Field is { } snow)
                snow.Melt(Weather.WeatherMap.Local(item.WorldPosition), 3.5f, ThermalSpec.FireHeatWatts * .4f * dt);
        }
        if (float.IsFinite(dt) && dt > 0) WreckFireSeconds -= dt;
        if (float.IsFinite(dt) && dt > 0) FireSuppressionSeconds -= dt;
        float cooling = item.InWater ? ThermalSpec.WaterCoolingMultiplier : 1f;
        float power = engineRunning && engineRpm > 0 ? ThermalSpec.EngineHeatWatts * (.15f + .85f * Math.Clamp(load, 0, 1)) : 0f;
        if (fire) power += ThermalSpec.FireHeatWatts;
        float ambient = ThermalSpec.Ambient;
        if (Interaction.Cabin is { } cab && VehicleFleetStore.IsAuthoritative)
        {
            ambient = cab.Ambient(this);
            if (engineRunning && engineRpm > 0) power += ThermalSpec.EngineHeatWatts * .12f * (1f - Math.Clamp(load, 0, 1));
            // Thermostat bypasses the radiator while the block is cold.
            cooling *= .22f + .98f * Math.Clamp((engineTemperature - 76f) / 18f, 0, 1);
            power -= cab.Step(this, ambient, engineRunning, fire, dt);
        }
        EngineTemperatureC = VehicleThermalModel.Advance(engineTemperature, ambient, power,
            ThermalSpec.EngineCapacity, ThermalSpec.EngineCooling * cooling, dt);
        BarrelTemperatureC = VehicleThermalModel.Advance(barrelTemperature, ThermalSpec.Ambient, 0,
            ThermalSpec.BarrelCapacity, ThermalSpec.BarrelCooling * cooling, dt);
    }

    internal void HeatBarrel(in VehicleProjectileSpec ammunition)
    {
        float muzzleEnergy = .5f * ammunition.MassKg * ammunition.ReferenceMuzzleVelocityMetersPerSecond * ammunition.ReferenceMuzzleVelocityMetersPerSecond;
        BarrelTemperatureC += muzzleEnergy * ThermalSpec.ShotHeatFraction / ThermalSpec.BarrelCapacity;
    }

    public override void OnItemLoaded()
    {
        base.OnItemLoaded();
        if (item?.body?.FarseerBody == null) { return; }
        if (!ccdConfigured)
        {
            if (HullHeading == 0 && item.body.Dir < 0) Steering.Restore(MathF.PI);
            previousBullet = item.body.FarseerBody.IsBullet;
            item.body.FarseerBody.IsBullet = true;
            ccdConfigured = true;
        }
        rotorStateLoaded = true;
        RestoreRotorcraft();
        Plugin.RegisterVehicle(item);
    }

    protected override void RemoveComponentSpecific()
    {
        if (OpticalTracking != null && sensors != null) OpticalTracking.Release(this, Combat.TrackLoss.Released);
        OpticalTracking = null;
        StoreSeekerVisibility = null;
        if (ccdConfigured && item?.body?.FarseerBody != null)
        {
            item.body.FarseerBody.IsBullet = previousBullet;
        }
        ccdConfigured = false;
        base.RemoveComponentSpecific();
    }
}
