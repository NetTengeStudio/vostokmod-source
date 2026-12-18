using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
namespace Vostok.Vehicles.Core;

internal sealed class VehicleGeometry
{
    internal static VehicleGeometry Reference => VehicleModelCatalog.Get("c4310");
    internal readonly string NightSight, NightSightRu;
    internal readonly string Name, Title, TitleRu, Renderer, Directory, Contract, VehiclePrefab, WreckPrefab, WreckLeftPrefab, LoaderName, LoaderNameRu;
    internal readonly string PrefabFile, WreckFile, MeshFile, WreckMeshFile;
    internal readonly float NominalScale, WidthMetres, TrackGaugeMetres, StartSeconds, BodyDragArea;
    internal float LengthMetres => HullWidth * NominalScale / 100;
    internal float FlankChance => VehicleAspect.FlankChance(LengthMetres, WidthMetres);
    internal readonly float DrawRadius, BeltRadius, LinkPitch, LowerRun, LinkThickness, WheelRadius, EndWheelRadius, IdlerRadius, ReturnRadius, GroundY;
    internal readonly float FrontExtent, RearExtent, BeltFront, BeltRear, SweepLower, SweepUpper, HullWidth, HullHeight;
    internal readonly float FrontLanding, RearLanding, ReloadSeconds, IdleFuelUse, FullLoadFuelUse, CargoReach;
    internal readonly Vector2 CargoCenter;
    internal readonly int MagazineCapacity, LinkCount;
    internal readonly Vector2 FrontGrip, RearGrip, FrontStep, RearStep, Idler, Sprocket, WreckCenter;
    internal readonly bool FrontClimb, RearClimb;
    internal readonly Vector4 ViewBounds;
    internal readonly Vector2[] Hatches, LeftWheels, RightWheels, LeftRollers, RightRollers;
    internal readonly VehicleGunGeometry Gun;
    internal readonly VehicleClass Class;
    internal readonly VehicleMobilitySpec Mobility;
    internal readonly Rotorcraft.RotorcraftSpec Rotorcraft;
    internal bool IsRotorcraft => Rotorcraft != null;
    internal bool CrewVisibleSeated => IsRotorcraft || Name == "c4310";
    internal bool SuspensionStop => !IsRotorcraft;
    internal bool SmokeLaunchers => !IsRotorcraft && Name != "c4310";
    internal bool CrewHatch => !IsRotorcraft;
    internal readonly string RotorAudioDirectory;
    internal readonly VehicleSeatSpec[] Seats;
    internal readonly Animation.VehicleDoorGeometry DoorGeometry;
    internal readonly VehicleWeaponKind WeaponKind;
    internal readonly bool Mantlet;
    internal readonly VehicleAutomaticSpec[] Automatic = new VehicleAutomaticSpec[VehicleAutomaticStations.Count];
    internal readonly VehicleArtillerySpec Artillery;
    internal readonly Combat.LauncherSpec Launcher;
    internal readonly VehicleLoadingSpec Loading;
    internal int RoadWheelCount => LeftWheels.Length;
    internal int SeatCount => Seats.Length;
    internal readonly VehicleAtlasRegion[] AtlasRegions;
    internal readonly VehicleAudioProfile Audio;
    internal readonly VehicleTacticalSpec Tactical;
    internal readonly Combat.SensorSuiteSpec Sensors;
    private readonly uint equipment;
    internal VehicleGeometry(XElement e, string directory)
    {
        Name = VehicleModelData.Text(e,"id"); Title = VehicleModelData.Text(e,"title"); TitleRu = VehicleModelData.Text(e,"titleRu");
        Directory = directory; Contract = e.ToString(SaveOptions.DisableFormatting);
        Mobility = new VehicleMobilitySpec(e.Element("Mobility"));
        if (Mobility.Kind == VehicleMobilityKind.Rotorcraft)
        {
            Rotorcraft = new Rotorcraft.RotorcraftSpec(VehicleModelData.Child(e, "Rotorcraft"));
            RotorAudioDirectory = VehicleModelData.Resource(directory, VehicleModelData.Text(VehicleModelData.Child(e, "RotorAudio"), "directory"));
        }
        VehiclePrefab = VehicleModelData.Text(e,"vehiclePrefab");
        bool detachableTurret = !IsRotorcraft && (string)e.Element("Weapon")?.Attribute("kind") != "none";
        if (detachableTurret) { WreckPrefab = VehicleModelData.Text(e,"wreckPrefab"); WreckLeftPrefab = VehicleModelData.Text(e,"wreckLeftPrefab"); }
        Renderer = VehicleModelData.Text(e,"renderer");
        if (Renderer != "atlas" && Renderer != "mesh") throw new InvalidDataException("Unknown vehicle renderer: " + Renderer);
        Class = ((string)e.Attribute("class") ?? "tank") switch
        {
            "tank" => VehicleClass.Tank, "spg" => VehicleClass.SelfPropelledGun, "apc" => VehicleClass.ArmouredCarrier, "helicopter" => VehicleClass.Helicopter, "transport" => VehicleClass.Transport,
            _ => throw new InvalidDataException("Unknown vehicle class: " + Name)
        };
        PrefabFile = VehicleModelData.Resource(directory,VehicleModelData.Text(e,"prefabFile"));
        WreckFile = detachableTurret ? VehicleModelData.Resource(directory,VehicleModelData.Text(e,"wreckFile")) : null;
        MeshFile = e.Attribute("meshFile") is { } mesh ? VehicleModelData.Resource(directory, mesh.Value) : null;
        WreckMeshFile = e.Attribute("wreckMeshFile") is { } wreckMesh ? VehicleModelData.Resource(directory, wreckMesh.Value) : null;
        if (Renderer == "mesh" && MeshFile == null) throw new InvalidDataException("A mesh-rendered vehicle needs a mesh: " + Name);
        XElement s = VehicleModelData.Child(e,"Shape");
        NominalScale = VehicleModelData.Number(s,"nominalScale",.001f,10); WidthMetres = VehicleModelData.Number(s,"widthMetres",.1f,20);
        TrackGaugeMetres = VehicleModelData.Number(s,"trackGaugeMetres",.1f,IsRotorcraft ? 20f : WidthMetres); StartSeconds = VehicleModelData.Number(s,"startSeconds",.1f,30);
        DrawRadius = VehicleModelData.Number(s,"drawRadius",1); FrontExtent = VehicleModelData.Number(s,"frontExtent"); RearExtent = VehicleModelData.Number(s,"rearExtent");
        BeltFront = VehicleModelData.Number(s,"beltFront"); BeltRear = VehicleModelData.Number(s,"beltRear"); SweepLower = VehicleModelData.Number(s,"sweepLower"); SweepUpper = VehicleModelData.Number(s,"sweepUpper");
        HullWidth = VehicleModelData.Number(s,"hullWidth",1); HullHeight = VehicleModelData.Number(s,"hullHeight",1);
        BodyDragArea = s.Attribute("dragAreaSquareMetres") != null ? VehicleModelData.Number(s, "dragAreaSquareMetres", 0f, 100f) : 0f;
        if (FrontExtent >= RearExtent || BeltFront >= BeltRear && !IsRotorcraft || SweepLower >= SweepUpper) throw new InvalidDataException("Inverted vehicle bounds: " + Name);
        if (IsRotorcraft)
        {
            LeftWheels = RightWheels = LeftRollers = RightRollers = Array.Empty<Vector2>();
            LinkPitch = 1; LinkCount = 0;
            GroundY = VehicleModelData.Number(VehicleModelData.Child(e,"Ground"),"y");
        }
        else
        {
            XElement t = VehicleModelData.Child(e,"Tracks");
            BeltRadius = VehicleModelData.Number(t,"beltRadius",1); LinkPitch = VehicleModelData.Number(t,"linkPitch",1); LowerRun = VehicleModelData.Number(t,"lowerRun",1);
            LinkThickness = VehicleModelData.Number(t,"linkThickness",1); WheelRadius = VehicleModelData.Number(t,"wheelRadius",1); EndWheelRadius = VehicleModelData.Number(t,"sprocketRadius",1);
            IdlerRadius = VehicleModelData.Number(t,"idlerRadius",1); ReturnRadius = VehicleModelData.Number(t,"returnRadius",0); GroundY = VehicleModelData.Number(t,"groundY"); LinkCount = VehicleModelData.Integer(t,"linkCount",16,160);
            Idler = VehicleModelData.Point(VehicleModelData.Child(e,"Idler")); Sprocket = VehicleModelData.Point(VehicleModelData.Child(e,"Sprocket"));
            int minimumWheels = Mobility.Kind == VehicleMobilityKind.Wheeled ? TrackedLayout.MinWheeledAxles : TrackedLayout.MinRoadWheels;
            LeftWheels = VehicleModelData.Points(VehicleModelData.Child(e,"LeftWheels"),minimumWheels,TrackedLayout.MaxRoadWheels);
            RightWheels = VehicleModelData.Points(VehicleModelData.Child(e,"RightWheels"),LeftWheels.Length,LeftWheels.Length);
            LeftRollers = VehicleModelData.Points(VehicleModelData.Child(e,"LeftRollers"),0,5); RightRollers = VehicleModelData.Points(VehicleModelData.Child(e,"RightRollers"),0,5);
        }
        if (LeftRollers.Length != RightRollers.Length) throw new InvalidDataException("Mismatched track supports: " + Name);
        for (int i=1;i<LeftWheels.Length;i++) if (LeftWheels[i].X <= LeftWheels[i-1].X || RightWheels[i].X <= RightWheels[i-1].X) throw new InvalidDataException("Invalid wheel order: " + Name);
        Gun = (string)e.Element("Weapon")?.Attribute("kind") == "none" ? VehicleGunGeometry.None : new(VehicleModelData.Child(e,"Gun"));
        XElement a = VehicleModelData.Child(e,"Access");
        FrontLanding = VehicleModelData.Number(a,"frontLanding"); RearLanding = VehicleModelData.Number(a,"rearLanding");
        FrontClimb = (string)a.Attribute("frontClimb") != "false";
        RearClimb = (string)a.Attribute("rearClimb") != "false";
        FrontGrip = VehicleModelData.Point(VehicleModelData.Child(a,"FrontGrip")); RearGrip = VehicleModelData.Point(VehicleModelData.Child(a,"RearGrip"));
        FrontStep = VehicleModelData.Point(VehicleModelData.Child(a,"FrontStep")); RearStep = VehicleModelData.Point(VehicleModelData.Child(a,"RearStep"));
        Seats = VehicleSeatSpec.Parse(a, e.Element("Crew"), WidthMetres * 100 / NominalScale);
        DoorGeometry = a.Element("DoorTraversal") is { } traversal ? new Animation.VehicleDoorGeometry(traversal) : null;
        CargoReach = e.Element("Cargo") is { } cargo ? VehicleModelData.Number(cargo, "reach", 20f, 1000f) : 0f;
        CargoCenter = e.Element("Cargo") is { } cargoMass && cargoMass.Attribute("x") != null
            ? VehicleModelData.Point(cargoMass) : default;
        Hatches = new Vector2[Seats.Length];
        for (int i = 0; i < Seats.Length; i++) Hatches[i] = new Vector2(Seats[i].Hatch.X, Seats[i].Hatch.Y);
        WreckCenter = VehicleModelData.Point(VehicleModelData.Child(e,"WreckCenter"));
        XElement v = VehicleModelData.Child(e,"ViewBounds");
        ViewBounds = new(VehicleModelData.Number(v,"left"),VehicleModelData.Number(v,"top"),VehicleModelData.Number(v,"right"),VehicleModelData.Number(v,"bottom"));
        if (ViewBounds.Z <= ViewBounds.X || ViewBounds.W <= ViewBounds.Y) throw new InvalidDataException("Invalid vehicle view bounds");
        XElement w = VehicleModelData.Child(e,"Weapon");
        WeaponKind = ((string)w.Attribute("kind") ?? "cannon") switch
        {
            "cannon" => VehicleWeaponKind.Cannon, "howitzer" => VehicleWeaponKind.Howitzer, "automatic" => VehicleWeaponKind.Automatic, "none" => VehicleWeaponKind.None,
            _ => throw new InvalidDataException("Unknown weapon kind: " + Name)
        };
        Mantlet = (string)w.Attribute("mantlet") != "false";
        MagazineCapacity = WeaponKind == VehicleWeaponKind.None ? 0 : VehicleModelData.Integer(w,"magazineCapacity",1,VehicleWeaponLimits.MaximumReady);
        ReloadSeconds = WeaponKind == VehicleWeaponKind.None ? 0 : VehicleModelData.Number(w,"reloadSeconds",.1f,60);
        LoaderName = WeaponKind == VehicleWeaponKind.None ? "" : VehicleModelData.Text(w,"loaderName");
        LoaderNameRu = WeaponKind == VehicleWeaponKind.None ? "" : VehicleModelData.Text(w,"loaderNameRu");
        Loading = new VehicleLoadingSpec(w);
        if (Loading.Loaders > 0 && !HasRole(VehicleSeatRole.Loader)) throw new InvalidDataException("Manual loading needs a loader seat: " + Name);
        if (WeaponKind == VehicleWeaponKind.Automatic) Automatic[(int)VehicleAutomaticStation.Main] = new VehicleAutomaticSpec(VehicleModelData.Child(w, "Automatic"));
        if (WeaponKind == VehicleWeaponKind.Howitzer) Artillery = new VehicleArtillerySpec(VehicleModelData.Child(w, "Artillery"));
        if (w.Element("Launcher") is { } launcher) Launcher = new Combat.LauncherSpec(launcher);
        if (e.Element("Coaxial") is { } coaxial) Automatic[(int)VehicleAutomaticStation.Coaxial] = new VehicleAutomaticSpec(coaxial);
        XElement optics = VehicleModelData.Child(e, "Optics");
        NightSight = VehicleModelData.Text(optics, "night"); NightSightRu = VehicleModelData.Text(optics, "nightRu");
        XElement f = VehicleModelData.Child(e,"Fuel");
        IdleFuelUse = VehicleModelData.Number(f,"idleLitresPerSecond",0,1); FullLoadFuelUse = VehicleModelData.Number(f,"fullLoadLitresPerSecond",IdleFuelUse,2);
        Audio = new(VehicleModelData.Child(e,"Audio"),directory);
        Tactical = new(e.Element("Tactical"));
        Sensors = e.Element("Sensors") is { } sensors ? new Combat.SensorSuiteSpec(sensors) : Combat.SensorSuiteSpec.None;
        for (int i = 0; i < (int)VehicleModuleId.Count; i++)
            if (VehicleModuleState.IsEquipment((VehicleModuleId)i) && Sensors.Uses((VehicleModuleId)i)) equipment |= 1u << i;
        if (Launcher is { Mount: not Combat.LauncherMount.Bore }) equipment |= 1u << (int)VehicleModuleId.LauncherDrive;
        if (Tactical.CommanderGun && Tactical.MachineGunModule is { } gunModule && VehicleModuleState.IsEquipment(gunModule))
            equipment |= 1u << (int)gunModule;
        if (e.Element("Equipment") is { } fitted)
            foreach (XElement module in fitted.Elements("Module"))
            {
                string id = VehicleModelData.Text(module, "id");
                if (!Enum.TryParse(id, out VehicleModuleId kind) || !VehicleModuleState.IsEquipment(kind))
                    throw new InvalidDataException("Unknown vehicle equipment: " + Name + "/" + id);
                equipment |= 1u << (int)kind;
            }
        var regions = new List<VehicleAtlasRegion>(); var unique = new HashSet<string>(StringComparer.Ordinal);
        if (Renderer == "atlas")
        {
            string[] required = ["backhull","hull","turret","cradle","tube","idler","sprocket","returnroller","link","belt","wreck",..Enumerable.Range(1,LeftWheels.Length).Select(i => "wheel" + i.ToString("00"))];
            var allowed = new HashSet<string>(required,StringComparer.Ordinal);
            foreach (XElement r in VehicleModelData.Child(e,"Atlas").Elements("Sprite"))
            {
                VehicleAtlasRegion region = new(r,directory);
                if (!allowed.Contains(region.Part)) throw new InvalidDataException("Unknown vehicle sprite part: " + region.Part);
                if (!unique.Add((region.RightSide ? "right:" : "left:")+region.Part)) throw new InvalidDataException("Duplicate vehicle sprite");
                regions.Add(region);
            }
            foreach (string part in required) if (!unique.Contains("left:"+part) || !unique.Contains("right:"+part)) throw new InvalidDataException("Missing vehicle sprite: " + Name + "/" + part);
        }
        AtlasRegions = regions.ToArray();
    }
    internal bool Equips(VehicleModuleId module) => (uint)module < (uint)VehicleModuleId.Count && (equipment & 1u << (int)module) != 0;

    internal Vector3 ModelMetres(Vector3 local) => MeshArticulation.ModelMetres(local, NominalScale);

    internal Vector3 ModelDisplay(Vector3 metres) => MeshArticulation.ModelDisplay(metres, NominalScale);

    internal bool HasRole(VehicleSeatRole role)
    {
        for (int i = 0; i < Seats.Length; i++) if (Seats[i].Role == role) return true;
        return false;
    }
    internal Vector2 Wheel(int index, bool rightSide) => (rightSide ? RightWheels : LeftWheels)[index];
    internal static VehicleGeometry FromName(string name) => VehicleModelCatalog.Get(name);
    internal static bool TryForPrefab(Identifier id, out VehicleGeometry geometry) => VehicleModelCatalog.TryForPrefab(id,out geometry);
    internal static VehicleGeometry For(Item item)
    {
        if (item == null) return Reference;
        if (TryForPrefab(item.Prefab.Identifier,out VehicleGeometry owned)) return owned;
        return item.GetComponent<VostokVehicleComponent>()?.Spec.Geometry ?? throw new InvalidDataException("Unregistered vehicle model: " + item.Prefab.Identifier);
    }
}

internal readonly struct VehicleAtlasRegion
{
    internal readonly string Texture, Part;
    internal readonly Rectangle Rect;
    internal readonly Vector2 Origin;
    internal readonly bool RightSide;
    internal VehicleAtlasRegion(XElement e,string directory)
    {
        Texture = VehicleModelData.Resource(directory,VehicleModelData.Text(e,"file")); Part = VehicleModelData.Text(e,"part"); string side = VehicleModelData.Text(e,"side");
        if (side != "left" && side != "right") throw new InvalidDataException("Unknown atlas side"); RightSide = side == "right";
        Rect = new(VehicleModelData.Integer(e,"x",0,16384),VehicleModelData.Integer(e,"y",0,16384),VehicleModelData.Integer(e,"width",1,16384),VehicleModelData.Integer(e,"height",1,16384));
        Origin = new(VehicleModelData.Number(e,"originX",-16384,16384),VehicleModelData.Number(e,"originY",-16384,16384));
    }
}
internal sealed class VehicleAudioProfile
{
    internal const int LoopCount = 10;
    internal static readonly string[] OneShotNames = ["shot", "shotInterior", "coaxial", "coaxialInterior", "automatic", "automaticInterior", "commander", "commanderInterior",
        "loader", "ammoSwitch", "reserveFeed", "reloadComplete", "machineGunReload", "shiftUp", "shiftDown", "hatch", "brake", "shotFar",
        "automaticFar", "coaxialFar", "commanderFar", "rocketLaunch", "missileLaunch", "collision", "shutdown"];
    internal readonly string[] Loops = new string[LoopCount];
    internal readonly string StartExterior, StartInterior, TyreSlip;
    internal readonly float TyreSlipRange;
    internal readonly EngineRpmBand[] EngineBands;
    internal readonly string[] EngineTonal, EngineTexture;
    private readonly Dictionary<string, string[]> oneShots = new(StringComparer.Ordinal);
    internal VehicleAudioProfile(XElement e,string directory)
    {
        StartExterior = Optional(e, "startExterior", directory); StartInterior = Optional(e, "startInterior", directory);
        TyreSlip = Optional(e, "tyreSlip", directory);
        TyreSlipRange = TyreSlip == null ? 0 : VehicleModelData.Number(e, "tyreSlipRange", 100, 6000);
        var bands = new List<EngineRpmBand>();
        var tonal = new List<string>(); var texture = new List<string>();
        foreach (XElement band in e.Elements("EngineBand"))
        {
            float rpm = VehicleModelData.Number(band, "rpm", 100, 10000);
            if (bands.Count != 0 && rpm <= bands[^1].Rpm) throw new InvalidDataException("Engine recordings must be ordered by their measured RPM");
            bands.Add(new EngineRpmBand(rpm, VehicleModelData.Number(band, "gain", .01f, 2)));
            tonal.Add(VehicleModelData.Resource(directory, VehicleModelData.Text(band, "tonal")));
            texture.Add(VehicleModelData.Resource(directory, VehicleModelData.Text(band, "texture")));
        }
        if (bands.Count == 1 || bands.Count > 16) throw new InvalidDataException("An engine soundscape requires two to sixteen RPM recordings");
        EngineBands = bands.ToArray(); EngineTonal = tonal.ToArray(); EngineTexture = texture.ToArray();
        foreach (XElement l in e.Elements("Loop"))
        {
            int slot = VehicleModelData.Integer(l,"slot",0,LoopCount - 1);
            if (Loops[slot] != null) throw new InvalidDataException("Duplicate audio slot");
            string path = (string)l.Attribute("file") ?? string.Empty;
            Loops[slot] = path.Length == 0 ? string.Empty : path == "@fire" ? Path.GetFullPath("Content/Sounds/FireMedium.ogg") : VehicleModelData.Resource(directory,path);
            if (l.Attribute("localFile") is { } localFile)
            {
                string local = VehicleModelData.Resource(directory, localFile.Value);
                if (File.Exists(local)) Loops[slot] = local;
            }
        }
        for (int i=0;i<Loops.Length;i++)
        {
            if (Loops[i] == null) throw new InvalidDataException("Undeclared engine audio slot " + i);
            if (Loops[i].Length == 0) Loops[i] = null;
        }
        foreach (XElement slot in e.Elements("Slot"))
        {
            string name = VehicleModelData.Text(slot, "name");
            if (Array.IndexOf(OneShotNames, name) < 0 || oneShots.ContainsKey(name)) throw new InvalidDataException("Unknown or duplicate audio slot " + name);
            string path = (string)slot.Attribute("file") ?? string.Empty;
            oneShots.Add(name, path.Length == 0 ? null : Array.ConvertAll(path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                variant => VehicleModelData.Resource(directory, variant)));
        }
    }
    private static string Optional(XElement e, string name, string directory)
    {
        string value = (string)e.Attribute(name);
        return string.IsNullOrEmpty(value) ? null : VehicleModelData.Resource(directory, value);
    }
    internal string[] OneShot(string name) => oneShots.TryGetValue(name, out string[] paths) ? paths : null;
}
