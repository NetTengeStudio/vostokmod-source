using System;
using Barotrauma;
using Vostok.Vehicles.Cockpit;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Rotorcraft;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class RotorcraftCockpitView
{
    private const double CcipInterval = .1;
    private static readonly GameComputerFont Font = new();
    private static readonly CockpitDisplayStore Store = new();
    private static readonly CockpitRect[] DisplayRects = new CockpitRect[2];
    private static Texture2D white;
    private static RotorcraftCockpitModel model;
    private static Item owner;
    private static VehicleLaserQuery ccipQuery;
    private static double ccipAt;
    private static int ccipStation = -1;
    private static double previous;
    private static CockpitLayout layout;
    private static bool laidOut;
    private static uint glareRevision;

    internal static void Update(Item item, int seat)
    {
        if (model == null || item == null || item != owner || !laidOut || Station(item, seat) == CockpitStation.Passenger) return;
        if (!VehicleUiInput.KeyboardBlocked && VehicleClientSettings.MasterCaution.IsHit()) model.Alerts.Acknowledge();
        int count = Displays(out ReadOnlySpan<CockpitRect> rects);
        CockpitPress press = VehicleCockpitInput.Displays(model.Displays, rects[..count], model.Station, Timing.TotalTime, out model.HoverDisplay, out model.HoverButton);
        switch (press.Action)
        {
            case MfdAction.Acknowledge: model.Alerts.Acknowledge(); break;
            case MfdAction.Lighting: VehicleCockpitInput.CycleLight(); break;
            case MfdAction.SelectCannon: VehicleWeaponInputSender.RequestStore(item, item.GetComponent<VostokVehicleComponent>().Rotor, StoreSelection.Cannon); break;
            case MfdAction.SelectMissiles: VehicleWeaponInputSender.RequestStore(item, item.GetComponent<VostokVehicleComponent>().Rotor, StoreSelection.Missiles); break;
            case MfdAction.SelectRockets: VehicleWeaponInputSender.RequestStore(item, item.GetComponent<VostokVehicleComponent>().Rotor, StoreSelection.Rockets); break;
            case MfdAction.Flares: VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Flare); break;
            case MfdAction.Chaff: VehicleTacticalChannel.Send(item, VehicleTacticalCommand.Chaff); break;
            case MfdAction.TargetLock: VehicleSightInput.ToggleTrack(item); break;
            case MfdAction.NextBelt: VehicleTacticalChannel.Send(item, VehicleTacticalCommand.SelectBelt); break;
            case MfdAction.OpticMode: VehicleOptics.RequestOpticCycle(); break;
        }
    }

    private static int Displays(out ReadOnlySpan<CockpitRect> rects)
    {
        int count;
        if (model.Station == CockpitStation.Pilot) { DisplayRects[0] = layout[CockpitRegion.RightDisplay]; count = 1; }
        else { DisplayRects[0] = layout[CockpitRegion.LeftDisplay]; DisplayRects[1] = layout[CockpitRegion.RightDisplay]; count = 2; }
        rects = DisplayRects;
        return count;
    }

    internal static void Draw(SpriteBatch batch, Item item, VostokVehicleComponent tracked, RotorcraftRuntime runtime, int seat)
    {
        CockpitStation station = Station(item, seat);
        if (station == CockpitStation.Passenger || item.body?.FarseerBody is not { } body) return;
        if (white == null || white.IsDisposed)
        {
            white = new Texture2D(batch.GraphicsDevice, 1, 1);
            white.SetData(new[] { Color.White });
        }
        if (model == null || owner != item)
        {
            model = new RotorcraftCockpitModel(runtime.Spec.Airframe.FuelMassKg);
            owner = item;
            ccipQuery = new VehicleLaserQuery(item, hitCharacters: true, projectileParts: true);
            ccipAt = 0; ccipStation = -1;
            previous = Timing.TotalTime;
            glareRevision = VehicleConcussion.GlareRevision;
        }
        if (model.Station != station) { model.Station = station; model.Reset(); }
        model.Russian = VehicleClientSettings.Russian;
        model.Light = VehicleCockpitInput.Light;
        model.CursorMode = VehicleCockpitInput.Cursor;
        model.Displays = station == CockpitStation.Pilot
            ? Store.For(item.ID, station, MfdPage.Systems, MfdPage.Flight)
            : station == CockpitStation.Engineer ? Store.For(item.ID, station, MfdPage.Systems, MfdPage.Crew)
            : Store.For(item.ID, station, MfdPage.Weapons, MfdPage.Optics);
        ulong pages = CockpitDisplays.FittedPages(runtime.Spec.Countermeasures.Flares + runtime.Spec.Countermeasures.Chaff > 0, station);
        if (model.Displays.PageMask != pages) model.Displays.Fit(pages, Timing.TotalTime);
        Read(item, tracked, runtime, item.body);
        bool paused = GameMain.GameSession?.GameMode?.Paused == true;
        float dt = paused ? 0f : (float)Math.Clamp(Timing.TotalTime - previous, 0d, .25d);
        previous = Timing.TotalTime;
        Sense(item, tracked);
        model.Advance(dt == 0f ? 1e-6f : dt, Timing.TotalTime);
        if (model.PeekVoice(out int alert))
        {
            var cue = (AlertCue)model.Alerts.Spec(alert).Cue;
            RotorcraftAudio.PlayCue(item, cue);
            model.Speak(alert, RotorcraftAudio.CueDuration(cue));
        }
        float dpi = GUI.Scale / MathF.Max(.1f, (GameMain.GraphicsWidth / 1920f + GameMain.GraphicsHeight / 1080f) * .5f);
        var viewport = new CockpitViewport(GameMain.GraphicsWidth, GameMain.GraphicsHeight, VehicleClientSettings.HudScale, dpi);
        layout = new CockpitLayout(in viewport, station);
        laidOut = true;
        float zoom = Screen.Selected?.Cam?.Zoom ?? 1f;
        Vector2 shake = VehicleOptics.LocalVehicleId == item.ID ? new Vector2(-VehicleOptics.AppliedShake.X, VehicleOptics.AppliedShake.Y) * zoom : Vector2.Zero;
        var canvas = new CockpitCanvas(batch, white, Font, model.Light, viewport.Unit, 1f, shake);
        if (VehicleOptics.LocalView != VehicleCrewView.GunnerSight)
            CabinImmersionRenderer.Canopy(batch, in canvas, model.Cabin, in viewport, CabinImmersionRenderer.CanopyBottom(in layout));
        if (station == CockpitStation.Pilot) Ccip(item, runtime, body, in canvas);
        RotorcraftCockpitRenderer.Draw(in canvas, model, in layout);
        CabinImmersionRenderer.Eye(batch, in canvas, model.Cabin, in viewport, VehicleClientSettings.FlashStrength);
    }

    private static void Sense(Item item, VostokVehicleComponent tracked)
    {
        ref CabinStimulus cabin = ref model.Stimulus;
        cabin.Seed = (uint)item.ID * 0x9E3779B1u ^ (uint)model.Station;
        cabin.WashLift = tracked.CanopyWash.Read(Timing.TotalTime, out cabin.Wash);
        Physics.VehicleMeteoState air = Physics.VehicleFireSupport.Air;
        if (air.Precipitation > .04f && Vostok.Weather.WeatherService.SkyAt(item.WorldPosition) > .25f)
        {
            float precipLift = Math.Clamp(air.Precipitation * (.28f + MathF.Abs(cabin.Airspeed) * .025f), 0f, .72f);
            if (precipLift > cabin.WashLift)
            {
                cabin.WashLift = precipLift;
                cabin.Wash = air.TemperatureC <= 1f ? CanopyFilm.Snow : CanopyFilm.Water;
            }
        }
        if (VehicleCrewFeedback.Read(item, out Vector2 impulse, out _, out float hit)) { cabin.Hit = hit; cabin.HitDirection = new Vector2(impulse.X, -impulse.Y); }
        else cabin.Hit = 0f;
        if (VehicleConcussion.GlareRevision != glareRevision)
        {
            glareRevision = VehicleConcussion.GlareRevision;
            Vector2 toward = VehicleConcussion.GlarePosition - item.WorldPosition;
            float exposure = CabinImmersion.Exposure(VehicleConcussion.GlareWeight, toward.Length(), VehicleConcussion.GlareReference);
            model.Cabin.Flash(exposure, toward);
        }
    }

    private static CockpitStation Station(Item item, int seat)
    {
        VehicleGeometry geometry = VehicleGeometry.For(item);
        if ((uint)seat >= (uint)geometry.SeatCount) return CockpitStation.Passenger;
        return geometry.Seats[seat].Role switch
        {
            VehicleSeatRole.Driver => CockpitStation.Pilot,
            VehicleSeatRole.Gunner => CockpitStation.Operator,
            VehicleSeatRole.Engineer => CockpitStation.Engineer,
            _ => CockpitStation.Passenger
        };
    }

    private static void Read(Item item, VostokVehicleComponent tracked, RotorcraftRuntime runtime, PhysicsBody body)
    {
        VehicleModuleState modules = tracked.Modules;
        if (VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote)) modules = remote;
        float fuel = Plugin.TryGetVehicleTelemetry(item.ID, out VehicleTelemetry telemetry) && telemetry.FuelPercent != byte.MaxValue
            ? telemetry.FuelPercent / 255f : item.GetComponent<VostokVehicleFuelComponent>()?.Fraction ?? float.NaN;
        Vector2 velocity = body.LinearVelocity + (item.Submarine?.Velocity ?? Vector2.Zero);
        float bottom = Level.Loaded?.BottomPos ?? 0f;
        float baro = ConvertUnits.ToSimUnits(item.WorldPosition.Y - bottom);
        var world = new RotorcraftWorldReading(velocity / runtime.WorldScale, RotorcraftRadarAltimeter.WheelClearance(body.FarseerBody, runtime),
            baro / runtime.WorldScale, fuel, VehicleMotionChannel.IsBurning(item), modules, sensors: tracked.Sensors);
        ref RotorcraftCockpitInputs i = ref model.Inputs;
        RotorcraftCockpitSource.Read(runtime, in world, ref i, model);
        if (tracked.Tactical.Automatic(VehicleAutomaticStation.Main) is { } gun)
        {
            i.GunFitted = true; i.GunName = model.Russian ? gun.Spec.NameRu : gun.Spec.Name; i.GunBeltCode = gun.Bullet.Code;
            i.GunFixed = tracked.Spec.Geometry.Gun.Fixed;
            i.GunReady = gun.Ready[gun.Belt]; i.GunReserve = gun.Reserve[gun.Belt]; i.GunBox = gun.Spec.Box; i.GunBelt = gun.Belt;
            i.GunHeat = gun.Heat; i.GunReload = gun.Reload; i.GunSwitch = gun.Switch; i.GunRange = gun.Bullet.Range * VehicleWorldScale.Range;
        }
        else i.GunFitted = false;
        i.GunAligned = tracked.Tactical.GunAligned;
        StoresSpec stores = runtime.Spec.Stores;
        i.MissileMinRange = i.MissileMaxRange = i.RocketMaxRange = 0f;
        for (int s = 0; s < stores.Stations.Length; s++)
        {
            ref readonly StoreStation station = ref stores.Stations[s];
            if (!station.Loaded) continue;
            if (station.Type.Kind == StoreKind.Missiles && i.MissileMaxRange <= 0f && VehicleProjectileCatalog.TryGetMissile(station.Type.Ammunition, out VehicleMissileSpec missile))
            {
                i.MissileMaxRange = missile.ControlRange;
                i.MissileMinRange = missile.GatherSeconds * missile.CruiseSpeed;
            }
            if (station.Type.Kind == StoreKind.Rockets && i.RocketMaxRange <= 0f && VehicleProjectileCatalog.TryGetForPrefab(station.Type.Ammunition, out VehicleProjectileSpec rocket))
                i.RocketMaxRange = rocket.MaximumRangeMetres * VehicleWorldScale.Range;
        }
        Combat.SensorSuite sensors = tracked.Sensors;
        VehicleSightLine sight = VehicleMissileSight.Of(item);
        i.TargetRange = sensors.Track.Active ? sensors.Track.Range * VehicleWorldScale.Range : float.NaN;
        i.MissileLaunchAligned = false;
        int candidate = AircraftStores.MissileStation(stores, runtime.Stores);
        if (candidate >= 0 && sensors.Track.Active && VehicleProjectileCatalog.TryGetMissile(stores.Stations[candidate].Type.Ammunition, out VehicleMissileSpec launchSpec))
        {
            Vector3 offset = runtime.WorldOffset(stores.Stations[candidate].Muzzle), forward = runtime.State.Attitude.Forward;
            Vector2 muzzle = item.body.FarseerBody.WorldCenter + new Vector2(offset.X, offset.Y) + (item.Submarine?.SimPosition ?? Vector2.Zero);
            i.MissileLaunchAligned = VehicleMissileMath.LaunchEnvelope(in launchSpec, muzzle, new Vector2(forward.X, forward.Y), in sight, sensors.Track.Position);
            i.MissileMinRange = launchSpec.GatherSeconds * launchSpec.CruiseSpeed; i.MissileMaxRange = launchSpec.ControlRange;
        }
        i.SensorHealth = sensors.SightHealth;
        i.Zoom = VehicleOptics.LocalVehicleId == item.ID ? VehicleOptics.ZoomFactor : 1f;
        i.OpticMode = (byte)(VehicleOptics.LocalVehicleId == item.ID ? VehicleOptics.OpticMode : 0);
        i.SoloPilot = VostokVehicleRiderComponent.WeaponStation(item) == 0;
        model.CrewCount = model.Passengers = model.PassengerCapacity = 0;
        VehicleGeometry geometry = tracked.Spec.Geometry;
        for (int seat = 0; seat < geometry.SeatCount; seat++)
        {
            VehicleSeatRole role = geometry.Seats[seat].Role;
            Character occupant = VostokVehicleRiderComponent.Occupant(item, seat);
            if (role == VehicleSeatRole.Passenger)
            {
                model.PassengerCapacity++;
                if (occupant != null) model.Passengers++;
                continue;
            }
            int crew = model.CrewCount++;
            model.CrewRoles[crew] = role;
            model.CrewNames[crew] = occupant?.Name;
        }
    }

    private struct ImpactProbe : IVehicleTrajectoryProbe
    {
        private readonly VehicleLaserQuery query;
        private Hull hull;

        internal ImpactProbe(VehicleLaserQuery query, Hull hull) { this.query = query; this.hull = hull; }

        public VehicleAir Medium(Vector2 position, in VehicleAir air)
        {
            Vector2 display = ConvertUnits.ToDisplayUnits(position);
            hull = Hull.FindHull(display, hull);
            return hull == null || hull.WaterVolume > 0f && display.Y < hull.WorldSurface ? VehicleAir.Water : air;
        }

        public bool Sweep(Vector2 from, Vector2 to, out Vector2 point)
        {
            Vector2 delta = to - from;
            float length = delta.Length();
            point = default;
            return length > 0f && query.Measure(from, delta / length, length, out point, out _);
        }
    }

    private static void Ccip(Item item, RotorcraftRuntime runtime, FarseerPhysics.Dynamics.Body body, in CockpitCanvas canvas)
    {
        if (!model.Powered || !model.Inputs.StoresOperable || !runtime.Spec.Stores.Has(StoreKind.Rockets) ||
            !AircraftStores.InPlane(runtime.State.Attitude.Forward) || Screen.Selected?.Cam is not { } cam)
        {
            model.CcipCount = 0; model.CcipValid = false; ccipStation = -1;
            return;
        }
        StoresSpec spec = runtime.Spec.Stores;
        int station = AircraftStores.RocketStation(spec, runtime.Stores);
        if (station < 0 || !VehicleProjectileCatalog.TryGetForPrefab(spec.Stations[station].Type.Ammunition, out VehicleProjectileSpec shell) ||
            !VehicleProjectileCatalog.TryGetMissile(spec.Stations[station].Type.Ammunition, out VehicleMissileSpec motor))
        {
            model.CcipCount = 0; model.CcipValid = false; ccipStation = -1;
            return;
        }
        double now = Timing.TotalTime;
        if (now >= ccipAt || station != ccipStation || now < ccipAt - CcipInterval)
        {
            ccipAt = now + CcipInterval; ccipStation = station;
            Vector3 forward = runtime.State.Attitude.Forward;
            Vector2 direction = Vector2.Normalize(new Vector2(forward.X, forward.Y));
            Vector3 muzzle = runtime.WorldOffset(spec.Stations[station].Muzzle);
            Vector2 local = body.WorldCenter + new Vector2(muzzle.X, muzzle.Y);
            Vector2 start = local + (item.Submarine?.SimPosition ?? Vector2.Zero);
            Vector2 velocity = body.GetLinearVelocityFromWorldPoint(local) + (item.Submarine?.Velocity ?? Vector2.Zero) +
                direction * shell.MuzzleVelocityMetersPerSecond;
            VehicleAir air = VehicleFireSupport.AirFlight;
            var probe = new ImpactProbe(ccipQuery, item.CurrentHull);
            VehicleTrajectoryResult result = VehicleRocketPrediction.Trace(in shell, in motor, start, velocity, in air,
                shell.LifetimeSeconds, model.Ccip, ref probe);
            model.CcipCount = result.Count; model.CcipValid = result.Impact;
        }
        for (int i = 0; i < model.CcipCount; i++)
        {
            Vector2 screen = cam.WorldToScreen(ConvertUnits.ToDisplayUnits(model.Ccip[i]));
            float size = (i % 8 == 7 ? 3.5f : 2f) * canvas.U;
            canvas.Fill(new CockpitRect(screen.X - size, screen.Y - size, size * 2f, size * 2f), CockpitInk.Symbol, .85f * model.Power);
        }
        if (model.CcipValid && model.CcipCount > 0)
        {
            Vector2 impact = cam.WorldToScreen(ConvertUnits.ToDisplayUnits(model.Ccip[model.CcipCount - 1]));
            canvas.Circle(impact, 10f * canvas.U, CockpitInk.Symbol, CockpitTokens.Stroke, model.Power);
        }
    }

    internal static void ReleaseOwner()
    {
        model = null; owner = null; ccipQuery = null; ccipAt = 0; ccipStation = -1; laidOut = false; previous = 0;
    }

    internal static void Reset()
    {
        white?.Dispose(); white = null; ReleaseOwner(); glareRevision = 0;
        Store.Clear();
        CabinImmersionRenderer.Dispose();
    }
}
