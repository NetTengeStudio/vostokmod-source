using System;
using System.IO;
using Barotrauma;
using Barotrauma.Items.Components;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleCrewHud
{
    private static readonly string[] RawNames = new string[3];
    private static readonly int[] NameWidths = new int[3];
    private static readonly string[] Names = new string[3];
    private static string modDirectory;
    private static Texture2D atlas;
    private static bool atlasAttempted;
    private static VehicleHudView view;
    private static VehicleCrewMonitorView monitor;
    private static VehicleSightView sight;
    private static VehicleBoardingProgressView boarding;
    private static TruckDashboardView truck;
    private static LanguageIdentifier language;
    private static bool localized;
    private static VehicleGeometry labelGeometry;
    private static VehicleHudLabels labels = VehicleHudLabels.Default;

    internal static void Initialize(string directory)
    {
        if (string.Equals(modDirectory, directory, StringComparison.OrdinalIgnoreCase)) return;
        modDirectory = directory;
        atlasAttempted = false;
        localized = false;
    }

    internal static void AddToGUIUpdateList()
    {
        VehicleTacticalInput.Update();
        VehicleTacticalHud.Update();
        VehicleCrewScreen.UpdateOwner();
        VehicleFreecamTeleport.AddToGUIUpdateList();
        VehicleServicePrompt.AddToGUIUpdateList();
        VehicleFireComputer.AddToGUIUpdateList();
        VehicleDesignatorHud.AddToGUIUpdateList();
        if (view != null) view.Visible = false;
        view?.SetShown(false);
        if (monitor != null) monitor.Visible = false;
        monitor?.SetShown(false);
        if (sight != null) sight.Visible = false;
        if (boarding != null) boarding.Visible = false;
        if (truck != null) truck.Visible = false;
        if (Screen.Selected != GameMain.GameScreen || GUI.DisableHUD || GameMain.GameSession == null ||
            Character.Controlled is not { IsDead: false } observer) { truck?.ReleaseOwner(); return; }
        if (VostokVehicleRiderComponent.IsSeated(observer) && !VehicleCrewScreen.OwnsWorld) return;
        if (VehicleSupplyChannel.TryRead(out VehicleSupplySnapshot supply) && !VostokVehicleRiderComponent.IsSeated(observer) && !VehicleBoardingService.IsBoarding(observer))
        {
            EnsureView();
            if (boarding != null) { boarding.Supply = supply; boarding.Visible = true; boarding.AddToGUIUpdateList(order: -100); }
            return;
        }
        if (boarding != null) boarding.Supply = null;
        if (VehicleBoardingService.Progress(observer, out float climbProgress, out byte climbSeat))
        {
            EnsureView();
            if (boarding != null)
            { boarding.Seat = climbSeat; boarding.Progress = climbProgress; boarding.Failed = false; boarding.Visible = true; boarding.AddToGUIUpdateList(order: -100); }
            return;
        }
        if (!VostokVehicleRiderComponent.IsSeated(observer) && VehicleBoardingService.Failure(out VehicleAccessFailure reason))
        {
            EnsureView();
            if (boarding != null)
            { boarding.Failed = true; boarding.Reason = reason; boarding.Visible = true; boarding.AddToGUIUpdateList(order: -100); }
            return;
        }
        if (!TryGetVehicle(observer, out Item vehicle, out int seat))
        {
            truck?.ReleaseOwner();
            if (view?.HasVisiblePresentation == true)
            {
                view.Visible = true;
                view.AddToGUIUpdateList(order: -100);
            }
            else if (monitor?.HasVisiblePresentation == true)
            { monitor.Visible = true; monitor.AddToGUIUpdateList(order: -100); }
            return;
        }
        if (vehicle.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled != null)
        {
            EnsureView();
            view?.ReleaseOwner(); monitor?.ReleaseOwner();
            if (VostokVehicleRiderComponent.IsSeated(observer) && truck != null && vehicle.Condition > 0)
            {
                truck.Prepare(vehicle, seat, modDirectory); truck.Visible = true; truck.AddToGUIUpdateList(order: -100);
            }
            else truck?.ReleaseOwner();
            return;
        }
        truck?.ReleaseOwner();
        EnsureAtlas();
        if (VehicleHudPrimitives.Initialize(GameMain.Instance.GraphicsDevice) is { } failure) Vostok.Core.ModLog.Error(failure);
        EnsureLocalization(VehicleGeometry.For(vehicle));
        EnsureView();
        if (view == null) { return; }
        if (VostokVehicleRiderComponent.IsSeated(observer))
        {
            sight.Visible = true;
            sight.AddToGUIUpdateList(order: -90);
            if (VehicleGeometry.For(vehicle).IsRotorcraft) return;
        }

        ResolveTelemetry(vehicle, out float speed, out float rpm, out sbyte gear, out float fuel,
            out byte mode, out byte ap, out byte he, out byte heat, out float cooldown);
        int ready = -1, reserve = -1, readyCapacity = -1;
        if (vehicle.GetComponent<VostokVehicleComponent>()?.Tactical is { } tactical &&
            tactical.Automatic(VehicleAutomaticStation.Main) is { } automatic)
        {
            VehicleAutomaticMount coaxial = tactical.Automatic(VehicleAutomaticStation.Coaxial);
            mode = (byte)(automatic.Belt + 1);
            ap = (byte)Math.Min(automatic.Ready[0], byte.MaxValue); he = (byte)Math.Min(automatic.Ready[1], byte.MaxValue);
            heat = (byte)Math.Min(coaxial?.Ready[0] ?? 0, byte.MaxValue);
            cooldown = automatic.Reload > 0 ? 1 - automatic.Reload / automatic.Spec.ReloadSeconds :
                automatic.Switch > 0 ? 1 - automatic.Switch / automatic.Spec.SwitchSeconds : 1;
            ready = automatic.Ready[automatic.Belt]; reserve = automatic.Reserve[automatic.Belt]; readyCapacity = automatic.Spec.Box;
        }
        float hull = vehicle.MaxCondition > 0f ? Math.Clamp(vehicle.Condition / vehicle.MaxCondition, 0f, 1f) : 1f;
        bool hasModules = VehicleModuleChannel.TryGet(vehicle.ID, out VehicleModuleState modules) ||
            (GameMain.NetworkMember == null && Plugin.TryGetVehicleModules(vehicle.ID, out modules));
        byte crewMask = 0;
        string driver = CrewName(vehicle, 0, ref crewMask);
        string gunner = CrewName(vehicle, 1, ref crewMask);
        string commander = CrewName(vehicle, 2, ref crewMask);
        VostokVehicleComponent tracked = vehicle.GetComponent<VostokVehicleComponent>();
        float engineTemperature = tracked?.EngineTemperatureC ?? 10f;
        float barrelTemperature = tracked?.BarrelTemperatureC ?? 10f;
        if (VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState thermal))
        { engineTemperature = thermal.EngineTemperatureC; barrelTemperature = thermal.BarrelTemperatureC; }
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        ushort magazine = GameMain.NetworkMember == null ? vehicle.GetComponent<VostokVehicleWeaponComponent>()?.PackedMagazine ?? (ushort)0 :
            VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState magazineState) ? magazineState.Magazine : (ushort)0;
        VehicleIgnitionState ignition = tracked?.Ignition.State ?? VehicleIgnitionState.Off;
        VehicleCrewFeedback.Read(vehicle, out _, out _, out float hitFlash);
        VehicleHudSnapshot snapshot = new(speed, rpm, gear, fuel, hull, mode, ap, he, heat, cooldown,
            seat, crewMask, VehicleOptics.ThermalEnabled, hasModules, modules,
            driver, gunner, commander, vehicle.body?.Dir ?? 1f,
            GameMain.NetworkMember == null || seat == 1 ? Plugin.GetLocalGunElevation(vehicle.ID) :
                VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState presentation)
                    ? geometry.Gun.ElevationFromAim(presentation.TurretAim) : 0f, tracked?.ActiveDamageZones,
            engineTemperature, barrelTemperature,
            (tracked?.Spec.Drivetrain.MaxSpeed ?? 16.67f) * 3.6f,
            tracked?.Spec.Drivetrain.RedlineRpm ?? 3000f,
            (byte)(magazine & VehiclePresentationCodec.MagazineCountMask), (magazine & VehiclePresentationCodec.MagazineFeedingBit) != 0,
            (magazine & VehiclePresentationCodec.MagazineReadyBit) != 0,
            turretDetached: tracked?.TurretDetached == true, vehicle: VehicleHudWeapons.Vehicle(geometry),
            ready: ready, reserve: reserve, readyCapacity: readyCapacity, role: Role(vehicle, seat),
            troopsAboard: Troops(vehicle, out byte troopCapacity), troopCapacity: troopCapacity, presentModules: PresentModules(geometry),
            starting: ignition == VehicleIgnitionState.Starting, running: ignition == VehicleIgnitionState.Running, hitFlash: hitFlash);
        if (VostokVehicleRiderComponent.IsSeated(observer))
        {
            monitor.Prepare(vehicle.ID, in snapshot, in labels, atlas, geometry);
            monitor.SetShown(true); monitor.Visible = true;
            monitor.AddToGUIUpdateList(order: -100);
            return;
        }
        view.Prepare(vehicle.ID, in snapshot, in labels, atlas, geometry);
        view.SetShown(true);
        view.Visible = true;
        view.AddToGUIUpdateList(order: -100);
    }

    private static VehicleSeatRole Role(Item vehicle, int seat)
    {
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        return (uint)seat < (uint)geometry.SeatCount ? geometry.Seats[seat].Role : VehicleSeatRole.Passenger;
    }

    private static byte Troops(Item vehicle, out byte capacity)
    {
        VehicleGeometry geometry = VehicleGeometry.For(vehicle);
        int aboard = 0, seats = 0;
        for (int seat = 0; seat < geometry.SeatCount; seat++)
        {
            if (!VehicleSeats.IsTroop(geometry.Seats[seat].Role, seat)) continue;
            seats++;
            if (VostokVehicleRiderComponent.Occupant(vehicle, seat) is { IsDead: false, Removed: false }) aboard++;
        }
        capacity = (byte)Math.Min(seats, byte.MaxValue);
        return (byte)Math.Min(aboard, byte.MaxValue);
    }

    private static readonly System.Collections.Generic.Dictionary<VehicleGeometry, ulong> PresentMasks = new();

    private static ulong PresentModules(VehicleGeometry geometry)
    {
        if (PresentMasks.TryGetValue(geometry, out ulong mask)) return mask;
        for (int module = 0; module < VehicleModuleState.ModuleCount; module++)
            if (VehicleCrewModules.Present(geometry, (VehicleModuleId)module)) mask |= 1ul << module;
        PresentMasks[geometry] = mask;
        return mask;
    }

    private static string CrewName(Item vehicle, int seat, ref byte mask)
    {
        Character occupant = VostokVehicleRiderComponent.Occupant(vehicle, seat);
        if (occupant is not { IsDead: false, Removed: false }) { return labels.Vacant; }
        mask |= (byte)(1 << seat);
        return VehicleCrewHudCache.FitNameCached(occupant.Name, 13,
            ref RawNames[seat], ref NameWidths[seat], ref Names[seat]);
    }

    private static void EnsureView()
    {
        if (view != null || GUI.Canvas == null) { return; }
        RectTransform rect = new(new Point(VehicleHudView.BaseWidth, VehicleHudView.BaseHeight), GUI.Canvas,
            Anchor.BottomCenter, Pivot.BottomCenter, ScaleBasis.Normal, true);
        view = new VehicleHudView(rect);
        truck = new TruckDashboardView(new RectTransform(Vector2.One, GUI.Canvas));
        monitor = new VehicleCrewMonitorView(new RectTransform(new Point(VehicleCrewMonitorView.BaseWidth,
            VehicleCrewMonitorView.BaseHeight), GUI.Canvas, Anchor.BottomCenter, Pivot.BottomCenter, ScaleBasis.Normal, true));
        sight = new VehicleSightView(new RectTransform(Vector2.One, GUI.Canvas));
        boarding = new VehicleBoardingProgressView(new RectTransform(new Point(500, 52), GUI.Canvas,
            Anchor.BottomCenter, Pivot.BottomCenter, ScaleBasis.Normal, true));
        boarding.RectTransform.AbsoluteOffset = new Point(0, -100);
    }

    private static void ResolveTelemetry(Item vehicle, out float speed, out float rpm, out sbyte gear,
        out float fuel, out byte mode, out byte ap, out byte he, out byte heat, out float cooldown)
    {
        PhysicsBody body = vehicle.body;
        if (body == null) { speed = 0f; }
        else
        {
            float r = body.Rotation;
            Vector2 forward = new(-MathF.Cos(r) * body.Dir, -MathF.Sin(r) * body.Dir);
            speed = Vector2.Dot(body.LinearVelocity, forward) * 3.6f;
        }
        if (VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState state))
        {
            rpm = state.EngineRpm; gear = state.Gear; fuel = state.FuelPercent / 255f;
            mode = state.WeaponMode; ap = state.Rounds1; he = state.Rounds2; heat = state.Rounds3;
            cooldown = state.CooldownProgress; return;
        }
        if (Plugin.TryGetVehicleTelemetry(vehicle.ID, out VehicleTelemetry local))
        { rpm = local.EngineRpm; gear = local.Gear; }
        else { rpm = 0f; gear = 0; }
        fuel = vehicle.GetComponent<VostokVehicleFuelComponent>()?.Fraction ?? 1f;
        VostokVehicleWeaponComponent weapon = vehicle.GetComponent<VostokVehicleWeaponComponent>();
        mode = weapon?.CurrentMode ?? 0; ap = weapon?.Count(1) ?? 0; he = weapon?.Count(2) ?? 0;
        heat = weapon?.Count(3) ?? 0; cooldown = Plugin.GetLocalWeaponCooldownProgress(vehicle.ID);
    }

    private static bool TryGetVehicle(Character observer, out Item vehicle, out int seat)
    {
        if (VostokVehicleRiderComponent.TryGetSeat(observer, out vehicle, out seat)) { return true; }
        if (observer.SelectedItem is { Removed: false } inspected && inspected.HasTag(Plugin.VehicleTagId) && VehicleRepairService.HasWrench(observer))
        { vehicle = inspected; seat = 2; return true; }
        for (int i = 0; i < Plugin.VehicleSlotCount; i++)
        {
            Item candidate = Plugin.VehicleAt(i);
            if (candidate is not { Removed: false } || candidate.body is not { Enabled: true }) { continue; }
            for (int s = 0; s < 3; s++)
            {
                if (!ReferenceEquals(VostokVehicleRiderComponent.Occupant(candidate, s), observer)) { continue; }
                vehicle = candidate; seat = s; return true;
            }
        }
        vehicle = null; seat = -1; return false;
    }

    private static void EnsureAtlas()
    {
        if (atlasAttempted || string.IsNullOrEmpty(modDirectory)) { return; }
        atlasAttempted = true;
        string path = Path.Combine(modDirectory, "UI", "HudAtlas.png");
        if (!File.Exists(path)) { return; }
        try { atlas = TextureLoader.FromFile(path); }
        catch (Exception error) { atlas = null; Vostok.Core.ModLog.Error("BOV: crew HUD atlas could not be loaded: " + error.Message); }
    }

    private static void EnsureLocalization(VehicleGeometry geometry)
    {
        LanguageIdentifier current = GameSettings.CurrentConfig.Language;
        if (localized && current == language && labelGeometry == geometry) { return; }
        localized = true; language = current; labelGeometry = geometry;
        VehicleHudModuleLabels.Localize();
        labels = new VehicleHudLabels(
            SeatLabel(geometry, 0), SeatLabel(geometry, 1), SeatLabel(geometry, 2), Tag("bov.hud.vacant", "VACANT"),
            Tag("bov.hud.hull", "HULL"), Tag("bov.hud.fuel", "FUEL"), Tag("bov.hud.gear", "GEAR"),
            Tag("bov.hud.ammo.safe", "SAFE"),
            Tag("bov.hud.ready", "READY"), Tag("bov.hud.reloading", "RELOADING"),
            Tag("bov.hud.optics.thermal", "THERMAL"), Tag("bov.hud.optics.day", "DAY"));
    }

    private static string SeatLabel(VehicleGeometry geometry, int seat)
    {
        if ((uint)seat >= (uint)geometry.SeatCount || VehicleSeats.IsTroop(geometry.Seats[seat].Role, seat)) return string.Empty;
        VehicleSeatRole role = geometry.Seats[seat].Role;
        return VehicleCrewBarks.RoleName(geometry.Name, role, VehicleClientSettings.Russian, RoleDefault(role));
    }

    private static string RoleDefault(VehicleSeatRole role) => role switch
    {
        VehicleSeatRole.Driver => Tag("bov.hud.driver", "DRIVER"),
        VehicleSeatRole.Gunner => Tag("bov.hud.gunner", "GUNNER"),
        VehicleSeatRole.Commander => Tag("bov.hud.commander", "COMMANDER"),
        VehicleSeatRole.Loader => Tag("bov.hud.loader", "LOADER"),

        _ => Tag("bov.hud.passenger", "PASSENGER")
    };

    private static string Tag(string key, string fallback)
    {
        LocalizedString value = TextManager.Get(key);
        return value.Loaded && !string.IsNullOrEmpty(value.Value) ? value.Value : fallback;
    }

    internal static void Dispose()
    {
        truck?.Dispose(); truck = null;
        VehicleCrewScreen.Reset();
        VehicleHudWeapons.Reset();
        VehicleHudPrimitives.Dispose();
        if (view != null) { view.RectTransform.Parent = null; }
        if (sight != null) { sight.RectTransform.Parent = null; }
        VehicleFreecamTeleport.Dispose();
        VehicleServicePrompt.Dispose();
        VehicleFireComputer.Dispose();
        VehicleDesignatorHud.Dispose();
        sight = null;
        if (boarding != null) boarding.RectTransform.Parent = null;
        boarding = null;
        if (monitor != null) monitor.RectTransform.Parent = null;
        monitor = null;
        view = null; atlas?.Dispose(); atlas = null; atlasAttempted = false; modDirectory = null;
        localized = false; language = default;
        for (int i = 0; i < 3; i++) { RawNames[i] = null; NameWidths[i] = 0; Names[i] = null; }
    }
}

internal sealed class VehicleSightView : GUIComponent
{
    internal VehicleSightView(RectTransform rect) : base(null, rect) { CanBeFocused = false; }
    protected override void Draw(SpriteBatch spriteBatch)
    {
        if (Screen.Selected != GameMain.GameScreen || GUI.DisableHUD ||
            Character.Controlled is not { IsDead: false } observer || !VostokVehicleRiderComponent.IsSeated(observer)) return;
        VehicleTacticalHud.Draw(spriteBatch);
    }
}
