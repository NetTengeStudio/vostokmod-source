using System;
using System.Collections.Generic;
using System.Globalization;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace Vostok.Vehicles;

internal sealed class GameComputerFont : IVehicleDisplayFont
{
    public Vector2 Measure(string text, float scale) => (GUIStyle.Font.Value?.MeasureString(text) ?? new Vector2(text.Length * 8, 16)) * scale;
    public void Draw(SpriteBatch batch, string text, Vector2 position, Color color, float scale) =>
        GUIStyle.Font.DrawString(batch, text, position, color, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f, Alignment.TopLeft, ForceUpperCase.No);
}

internal sealed class VehicleFireComputerView : GUIComponent
{
    internal VehicleFireComputerView(RectTransform rect) : base(null, rect) { CanBeFocused = true; }
    protected override void Draw(SpriteBatch spriteBatch) => VehicleFireComputer.Draw(spriteBatch);
}

internal static class VehicleFireComputer
{
    private const float DesignateStepMetres = 1f;
    private static bool open;
    private static FireComputerResources resources;
    private static readonly GameComputerFont Font = new();
    private static readonly ComputerModel Model = new();
    private static VehicleFireComputerView view;
    private static ComputerLayout layout;
    private static ushort vehicleId, selected;
    private static bool viewReady, designating;
    private static readonly Dictionary<ushort, FireMissionState> knownStates = new();
    private static readonly Dictionary<ushort, bool> knownImpacts = new();
    private static readonly Dictionary<ushort, bool> knownCalls = new();
    private static double solveStamp = double.NegativeInfinity, openedAt;
    private static ulong solveKey;
    private static Solution solution;
    private static bool wired;

    internal static bool IsOpen => open;

    private struct Solution
    {
        internal bool Has;
        internal float Elevation, Flight, Apex, ImpactAngle, ImpactSpeed, Probable, Cep, MinRange, MaxRange, WindMil, AirMil, PowderMil;
        internal ChargeBand[] Bands;
        internal int Recommended;
        internal Vector2[] Arc;
        internal string Round, Charge;
        internal float DangerRadius;
    }

    private static string T(string english, string russian) => VehicleClientSettings.Russian ? russian : english;

    internal static void ResetRound()
    {
        open = false; selected = 0; vehicleId = 0; viewReady = false; designating = false;
        knownStates.Clear(); knownImpacts.Clear(); knownCalls.Clear(); Model.Log.Clear(); solution = default; solveKey = 0;
        VehicleReconMap.Reset();
    }

    internal static void Dispose()
    {
        ResetRound();
        resources?.Dispose(); resources = null;
        if (view != null) { view.RectTransform.Parent = null; view = null; }
        if (wired) { VehicleFireSupportChannel.CallReceived -= OnCall; wired = false; }
    }

    private static void OnCall(FireMission mission)
    {
        if (!VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item vehicle, out int seat) || VehicleGeometry.For(vehicle).Artillery == null ||
            seat is not (1 or 2)) return;
        string kind = KindName(mission.Kind);
        Model.Toast = T($"NEW CALL #{mission.Id}  {kind}", $"НОВЫЙ ВЫЗОВ #{mission.Id}  {kind}"); Model.ToastAge = 0;
        Log(T($"CALL #{mission.Id} {kind.ToLowerInvariant()}, {Observer(mission)}", $"ВЫЗОВ #{mission.Id} {kind.ToLowerInvariant()}, {Observer(mission)}"));
        VehicleImpactAudio.PlayUi(VehicleImpactAudio.SquelchOn, vehicle.WorldPosition, .9f);
    }

    private static string KindName(FireMissionKind kind) => kind switch
    {
        FireMissionKind.Laser => T("LASER", "ЛАЗЕР"), FireMissionKind.Flare => T("FLARE", "РАКЕТА"), _ => T("MAP", "КАРТА")
    };

    private static string Observer(FireMission mission) => Entity.FindEntityByID(mission.Observer) is Character c && !string.IsNullOrEmpty(c.Name) ? c.Name : "—";

    private static void Log(string line)
    {
        double t = VehicleFireSupport.RoundSeconds;
        Model.Log.Add($"{(int)t / 60:00}:{(int)t % 60:00}  {line}");
        if (Model.Log.Count > 40) Model.Log.RemoveAt(0);
    }

    private static bool CanOpen(out Item vehicle, out int seat)
    {
        seat = -1;
        return VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out vehicle, out seat) && VehicleGeometry.For(vehicle).Artillery != null && seat is 1 or 2;
    }

    internal static void AddToGUIUpdateList()
    {
        if (!wired) { VehicleFireSupportChannel.CallReceived += OnCall; wired = true; }
        if (Screen.Selected != GameMain.GameScreen || GUI.DisableHUD || Character.Controlled is not { IsDead: false }) { open = false; return; }
        bool valid = CanOpen(out Item vehicle, out int seat);
        if (open && (!valid || vehicle.ID != vehicleId || GUI.InputBlockingMenuOpen || DebugConsole.IsOpen)) { open = false; designating = false; }
        if (!open)
        {
            bool free = !DebugConsole.IsOpen && !GUI.InputBlockingMenuOpen && GUI.KeyboardDispatcher.Subscriber == null;
            if (valid && free && VehicleClientSettings.FireComputer.IsHit()) Open(vehicle);
            if (!open) return;
        }
        resources ??= new FireComputerResources(GameMain.Instance.GraphicsDevice);
        EnsureView();
        Update(vehicle, seat, (float)Timing.Step);
        view.AddToGUIUpdateList(order: 100);
    }

    private static void EnsureView()
    {
        if (view != null) return;
        view = new VehicleFireComputerView(new RectTransform(Vector2.One, GUI.Canvas));
    }

    private static void Open(Item vehicle)
    {
        open = true; vehicleId = vehicle.ID; viewReady = false; designating = false; openedAt = Timing.TotalTime;
        FireMission own = VehicleFireSupport.Book.ForVehicle(vehicle.ID);
        selected = own?.Id ?? 0;
        solveKey = 0;
        Log(T("FDC online", "ВУ на связи"));
    }

    private static void Close() { open = false; designating = false; }

    private static void Update(Item vehicle, int seat, float dt)
    {
        Model.Time = Timing.TotalTime; Model.ToastAge += dt;
        VehicleGeometry g = VehicleGeometry.For(vehicle);
        Vector2 pivot = g.Gun.WorldMountPivot(vehicle);
        int w = GameMain.GraphicsWidth, h = GameMain.GraphicsHeight;
        layout = FireComputerRenderer.Layout(w, h, Model);
        bool ready = VehicleReconMap.TryGet(7f, out Texture2D map, out Vector2 worldMin, out Vector2 worldSize);
        bool blank = !ready && VehicleReconMap.Unavailable;
        Model.Map = ready ? map : null; Model.MapProgress = ready || blank ? 1f : VehicleReconMap.Progress;
        if (!ready) { worldMin = pivot - new Vector2(200000, 80000); worldSize = new Vector2(400000, 160000); }
        Model.NoTerrain = blank;
        Model.WorldMin = worldMin; Model.WorldSize = worldSize;
        Model.UnitsPerMetre = 100f * VehicleWorldScale.Range;
        if (!viewReady)
        {
            viewReady = true; Model.ViewCenter = pivot;
            Model.PixelsPerUnit = layout.Map.Width / 130000f;
        }
        float minPpu = layout.Map.Width / MathF.Max(worldSize.X, 1f);
        float maxPpu = MathF.Max(minPpu, layout.Map.Width / 9000f);
        Model.PixelsPerUnit = Math.Clamp(Model.PixelsPerUnit, minPpu, maxPpu);

        Point mouse = PlayerInput.MousePosition.ToPoint();
        Model.Cursor = mouse;
        Model.CursorOnMap = layout.Map.Contains(mouse) && GUI.MouseOn == view;
        Model.Hover = FireComputerRenderer.ButtonAt(Model, mouse);
        if (Model.Hover != ComputerButtonId.None && !Model.ButtonEnabled[(int)Model.Hover]) Model.Hover = ComputerButtonId.None;

        if (VehicleClientSettings.FireComputer.IsHit() && Timing.TotalTime - openedAt > .25) { Close(); return; }
        List<FireMission> list = Ordered();
        if (PlayerInput.KeyHit(Keys.Tab) && list.Count > 0)
        {
            int index = list.FindIndex(m => m.Id == selected);
            selected = list[(index + 1) % list.Count].Id;
        }
        if (PlayerInput.KeyHit(Keys.Enter)) Press(ComputerButtonId.Accept, vehicle, seat);
        if (PlayerInput.KeyHit(Keys.Space)) Press(ComputerButtonId.Fire, vehicle, seat);
        if (PlayerInput.KeyHit(Keys.Delete)) Press(ComputerButtonId.Cancel, vehicle, seat);
        if (PlayerInput.KeyHit(Keys.PageUp)) Zoom(1.2f, Model.Cursor);
        if (PlayerInput.KeyHit(Keys.PageDown)) Zoom(1 / 1.2f, Model.Cursor);

        if (Model.CursorOnMap)
        {
            int wheel = PlayerInput.ScrollWheelSpeed;
            if (wheel != 0) Zoom(MathF.Pow(1.18f, Math.Sign(wheel) * Math.Min(3, Math.Abs(wheel) / 120f + 1)), Model.Cursor);
            if (PlayerInput.SecondaryMouseButtonHeld() || PlayerInput.MidButtonHeld())
            {
                Vector2 speed = PlayerInput.MouseSpeed;
                Model.ViewCenter += new Vector2(-speed.X, speed.Y) / Model.PixelsPerUnit;
            }
            if (PlayerInput.DoubleClicked()) Model.ViewCenter = FireComputerRenderer.ScreenToWorld(Model, layout.Map, Model.Cursor.ToVector2());
        }
        if (PlayerInput.PrimaryMouseButtonClicked() && GUI.MouseOn == view)
        {
            ComputerButtonId id = Model.Hover;
            if (id != ComputerButtonId.None) Press(id, vehicle, seat);
            else if (FireComputerRenderer.MinimapRect(Model, layout.Map, layout.Unit).Contains(mouse) && !designating) JumpToMinimap(mouse);
            else if (Model.CursorOnMap) ClickMap(Model.Cursor);
            else ClickList(mouse);
        }
        ClampView();
        Build(vehicle, seat, g, pivot);
    }

    private static void Zoom(float factor, Point around)
    {
        Vector2 before = FireComputerRenderer.ScreenToWorld(Model, layout.Map, around.ToVector2());
        float minPpu = layout.Map.Width / MathF.Max(Model.WorldSize.X, 1f);
        float maxPpu = MathF.Max(minPpu, layout.Map.Width / 9000f);
        Model.PixelsPerUnit = Math.Clamp(Model.PixelsPerUnit * factor, minPpu, maxPpu);
        Vector2 after = FireComputerRenderer.ScreenToWorld(Model, layout.Map, around.ToVector2());
        Model.ViewCenter += before - after;
    }

    private static void ClampView()
    {
        float halfW = layout.Map.Width * .5f / Model.PixelsPerUnit, halfH = layout.Map.Height * .5f / Model.PixelsPerUnit;
        Model.ViewCenter = new Vector2(
            Math.Clamp(Model.ViewCenter.X, Model.WorldMin.X + MathF.Min(halfW, Model.WorldSize.X * .5f), Model.WorldMin.X + Model.WorldSize.X - MathF.Min(halfW, Model.WorldSize.X * .5f)),
            Math.Clamp(Model.ViewCenter.Y, Model.WorldMin.Y - halfH * .25f, Model.WorldMin.Y + Model.WorldSize.Y + halfH * .25f));
    }

    private static void JumpToMinimap(Point at)
    {
        Rectangle r = FireComputerRenderer.MinimapRect(Model, layout.Map, layout.Unit);
        Model.ViewCenter = new Vector2(Model.WorldMin.X + (at.X - r.X) / (float)r.Width * Model.WorldSize.X,
            Model.WorldMin.Y + (r.Bottom - at.Y) / (float)r.Height * Model.WorldSize.Y);
    }

    private static void ClickMap(Point at)
    {
        Vector2 world = FireComputerRenderer.ScreenToWorld(Model, layout.Map, at.ToVector2());
        if (designating) { VehicleFireSupportChannel.MapCall(world); designating = false; Log(T("Call sent from the map", "Вызов с карты отправлен")); return; }
        float best = 22f * layout.Unit * 22f * layout.Unit; ushort pick = 0;
        foreach (ComputerMarker marker in Model.Markers)
        {
            if (marker.Kind != ComputerMarkerKind.Target || marker.MissionId == 0) continue;
            float d = Vector2.DistanceSquared(FireComputerRenderer.WorldToScreen(Model, layout.Map, marker.World), at.ToVector2());
            if (d < best) { best = d; pick = marker.MissionId; }
        }
        if (pick != 0) selected = pick;
    }

    private static void ClickList(Point at)
    {
        float u = layout.Unit, rowHeight = 64 * u, top = layout.Left.Y + 40 * u;
        if (!layout.Left.Contains(at) || at.Y < top) return;
        int index = (int)((at.Y - top) / rowHeight);
        List<FireMission> list = Ordered();
        if (index >= 0 && index < list.Count) selected = list[index].Id;
    }

    private static List<FireMission> Ordered()
    {
        var list = new List<FireMission>(VehicleFireSupport.Book.Missions);
        list.Sort((a, b) =>
        {
            int ao = a.Open ? 0 : 1, bo = b.Open ? 0 : 1;
            if (ao != bo) return ao - bo;
            int av = a.Vehicle == vehicleId ? 0 : 1, bv = b.Vehicle == vehicleId ? 0 : 1;
            return av != bv ? av - bv : b.Id - a.Id;
        });
        return list;
    }

    private static FireMission Selected()
    {
        FireMission mission = VehicleFireSupport.Book.Find(selected);
        if (mission != null) return mission;
        mission = VehicleFireSupport.Book.ForVehicle(vehicleId);
        if (mission == null) foreach (FireMission m in Ordered()) { mission = m; break; }
        selected = mission?.Id ?? 0;
        return mission;
    }

    private static void Press(ComputerButtonId id, Item vehicle, int seat)
    {
        if (!Model.ButtonEnabled[(int)id] && id != ComputerButtonId.Close) return;
        FireMission mission = Selected();
        float step = DesignateStepMetres * 100f;
        VehicleGeometry g = VehicleGeometry.For(vehicle);
        switch (id)
        {
            case ComputerButtonId.Close: Close(); break;
            case ComputerButtonId.Accept: if (mission != null) VehicleFireSupportChannel.Accept(mission.Id, vehicle.ID); break;
            case ComputerButtonId.Release: if (mission != null) VehicleFireSupportChannel.Release(mission.Id); break;
            case ComputerButtonId.Cancel: if (mission != null) VehicleFireSupportChannel.Cancel(mission.Id); break;
            case ComputerButtonId.RoundsMinus: if (mission != null) VehicleFireSupportChannel.Rounds(mission.Id, mission.Rounds - 1); break;
            case ComputerButtonId.RoundsPlus: if (mission != null) VehicleFireSupportChannel.Rounds(mission.Id, mission.Rounds + 1); break;
            case ComputerButtonId.AutoLay: if (mission != null) VehicleFireSupportChannel.Auto(mission.Id, !mission.AutoLay, false); break;
            case ComputerButtonId.AutoFire: if (mission != null) VehicleFireSupportChannel.Auto(mission.Id, true, !mission.AutoFire); break;
            case ComputerButtonId.Fire: VehicleWeaponInputSender.Request(vehicle, CurrentMode(vehicle), true); break;
            case ComputerButtonId.CorrectLeft20: Correct(mission, new Vector2(-20 * step, 0)); break;
            case ComputerButtonId.CorrectLeft5: Correct(mission, new Vector2(-5 * step, 0)); break;
            case ComputerButtonId.CorrectLeft1: Correct(mission, new Vector2(-step, 0)); break;
            case ComputerButtonId.CorrectRight1: Correct(mission, new Vector2(step, 0)); break;
            case ComputerButtonId.CorrectRight5: Correct(mission, new Vector2(5 * step, 0)); break;
            case ComputerButtonId.CorrectRight20: Correct(mission, new Vector2(20 * step, 0)); break;
            case ComputerButtonId.ApplySplash:
                if (mission is { HasImpact: true }) { Correct(mission, new Vector2(-(mission.LastImpact.X - mission.Aim.X), 0)); Log(T("Splash correction applied", "Поправка по разрыву применена")); }
                break;
            case ComputerButtonId.CenterSelf: Model.ViewCenter = g.Gun.WorldMountPivot(vehicle); break;
            case ComputerButtonId.CenterTarget: if (mission != null) Model.ViewCenter = mission.Aim; break;
            case ComputerButtonId.ZoomIn: Zoom(1.4f, layout.Map.Center); break;
            case ComputerButtonId.ZoomOut: Zoom(1 / 1.4f, layout.Map.Center); break;
            case ComputerButtonId.CallFire: designating = !designating; break;
            case ComputerButtonId.Charge: VehicleRangeInputSender.Request(vehicle, VehicleRangeCommand.Charge); solveKey = 0; break;
            case ComputerButtonId.Trajectory: VehicleRangeInputSender.Request(vehicle, VehicleRangeCommand.Trajectory); solveKey = 0; break;
            case ComputerButtonId.Ammunition:
                {
                    VostokVehicleWeaponComponent weapon = vehicle.GetComponent<VostokVehicleWeaponComponent>();
                    byte current = CurrentMode(vehicle);
                    for (int offset = 1; offset <= VostokVehicleWeaponComponent.Slots; offset++)
                    {
                        byte candidate = (byte)((current - 1 + offset) % VostokVehicleWeaponComponent.Slots + 1);
                        if (weapon == null || weapon.Count(candidate) == 0) continue;
                        VehicleWeaponInputSender.Request(vehicle, candidate, false);
                        break;
                    }
                    solveKey = 0;
                    break;
                }
            case ComputerButtonId.Met: VehicleFireSupportChannel.Met(); Log(T("Met sounding sent", "Метеозондирование отправлено")); break;
        }
    }

    private static void Correct(FireMission mission, Vector2 shift)
    {
        if (mission == null) return;
        VehicleFireSupportChannel.Correct(mission.Id, shift);
    }

    private static byte CurrentMode(Item vehicle)
    {
        VostokVehicleWeaponComponent weapon = vehicle.GetComponent<VostokVehicleWeaponComponent>();
        byte mode = VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState state) ? state.WeaponMode : weapon?.CurrentMode ?? 0;
        return mode == 0 ? weapon?.FirstLoadedMode() ?? 1 : mode;
    }

    private static void Build(Item vehicle, int seat, VehicleGeometry g, Vector2 pivot)
    {
        ComputerModel m = Model;
        m.Russian = VehicleClientSettings.Russian;
        FireMissionBook book = VehicleFireSupport.Book;
        double now = Timing.TotalTime;
        VostokVehicleWeaponComponent weapon = vehicle.GetComponent<VostokVehicleWeaponComponent>();
        byte mode = CurrentMode(vehicle);
        bool gunner = seat == 1;
        FireMission mission = Selected();

        m.HeaderLeft = $"{vehicle.Name}   FDC";
        double round = VehicleFireSupport.RoundSeconds;
        m.HeaderRight = $"T+{(int)round / 60:00}:{(int)round % 60:00}   {T("LINK OK", "СВЯЗЬ")}";
        m.Title = T("FIRE DIRECTION COMPUTER", "ВЫЧИСЛИТЕЛЬ ОГНЕВОЙ ПОДДЕРЖКИ");
        VehicleMetBook.Message met;
        bool hasMet = VehicleFireSupport.Met.TryGet(vehicle.ID, out met);
        float metAge = hasMet ? (float)(now - met.Taken) : 0;
        float trust = hasMet ? VehicleMeteo.Trust(metAge) : 0;
        m.MetTrust = hasMet ? trust : 0;
        m.MetColor = !hasMet ? new Color(255, 200, 96) : trust >= 1 ? new Color(110, 222, 140) : trust > 0 ? new Color(255, 200, 96) : new Color(255, 98, 76);
        m.MetAge = !hasMet ? T("NO MET", "НЕТ МЕТЕО") : $"{(int)metAge / 60}:{(int)metAge % 60:00} " + (trust >= 1 ? T("FRESH", "СВЕЖЕЕ") : trust > 0 ? T("AGEING", "СТАРЕЕТ") : T("STALE", "УСТАРЕЛО"));
        VehicleMeteoState assumed = VehicleFireSupport.Met.Assumed(vehicle.ID);
        m.HasMet = hasMet; m.TemperatureC = assumed.TemperatureC; m.PressureHpa = assumed.PressureHectopascal; m.WindWorld = assumed.Wind;
        m.DensityPercent = assumed.AirDensity / VehicleMeteoState.Standard.AirDensity * 100f; m.VelocityCorrectionPercent = (assumed.MuzzleVelocityFactor - 1) * 100f;
        float windAlong = 0;
        if (mission != null) windAlong = assumed.Wind.X * (mission.Aim.X < pivot.X ? -1 : 1);
        m.WindText = $"{assumed.Wind.Length():0.0} m/s  " + (windAlong >= 0 ? T("tail ", "попутный ") : T("head ", "встречный ")) + $"{Math.Abs(windAlong):0.0}";

        m.Markers.Clear(); m.Missions.Clear();
        m.Pivot = pivot;
        m.Markers.Add(new ComputerMarker { Kind = ComputerMarkerKind.Own, World = pivot, Label = "", State = 2 });
        Character me = Character.Controlled;
        VehicleProjectileSpec shell = default; bool haveShell = false;
        if (VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition))
        {
            string prefab = definition.Prefab(mode);
            haveShell = prefab != null && VehicleProjectileCatalog.TryGetForPrefab(prefab, out shell);
        }
        float danger = haveShell ? shell.ExplosionRadiusDisplay * 1.5f : 0;
        m.HasAim = false; m.DangerRadius = 0; m.DangerClose = false; m.HasMiss = false;
        foreach (FireMission call in Ordered())
        {
            Vector2 aim = call.Aim;
            float dx = (aim.X - pivot.X) / 100f, dy = (aim.Y - pivot.Y) / 100f;
            double age = now - call.Created;
            string observerName = Observer(call);
            m.Missions.Add(new ComputerMissionRow
            {
                Id = call.Id, Selected = call.Id == selected, Mine = call.Observer == me.ID || call.Vehicle == vehicle.ID,
                Title = $"#{call.Id}  {KindName(call.Kind)}  {observerName}",
                Detail = $"{T("RNG", "ДАЛЬН")} {FireComputerRenderer.Dist(MathF.Sqrt(dx * dx + dy * dy) / VehicleWorldScale.Range)}   Δh {dy / VehicleWorldScale.Range:+0;-0;0} m   {(int)age / 60}:{(int)age % 60:00}",
                Status = StatusText(call, vehicle.ID), State = StateIndex(call), Fired = call.Fired, Rounds = call.Rounds
            });
            if (call.State == FireMissionState.Cancelled) continue;
            m.Markers.Add(new ComputerMarker { Kind = call.Kind == FireMissionKind.Flare && call.State == FireMissionState.Requested ? ComputerMarkerKind.Flare : ComputerMarkerKind.Target,
                World = aim, MissionId = call.Id, Label = $"#{call.Id}", State = StateIndex(call), Selected = call.Id == selected, Uncertainty = call.Open ? call.Accuracy : 0 });
            if (call.HasImpact && (call.Open || now - call.Changed < 20))
                m.Markers.Add(new ComputerMarker { Kind = ComputerMarkerKind.Impact, World = call.LastImpact, Label = T("SPLASH", "РАЗРЫВ") });
        }
        if (mission != null)
        {
            m.HasAim = mission.Open; m.AimPoint = mission.Aim;
            if (m.HasAim)
            {
                m.DangerRadius = danger;
                foreach (ComputerMarker marker in m.Markers)
                    if (marker.Kind is ComputerMarkerKind.Own or ComputerMarkerKind.Vehicle or ComputerMarkerKind.Friendly or ComputerMarkerKind.Observer &&
                        Vector2.Distance(marker.World, mission.Aim) < danger) m.DangerClose = true;
            }
            if (mission.HasImpact)
            {
                float direction = mission.Aim.X < pivot.X ? -1f : 1f;
                float miss = mission.LastMiss(direction) / m.UnitsPerMetre;
                m.HasMiss = true; m.LastMissMetres = miss;
                string word = miss > .5f ? T("OVER", "ПЕРЕЛЁТ") : miss < -.5f ? T("SHORT", "НЕДОЛЁТ") : T("ON TARGET", "ПОПАДАНИЕ");
                m.MissText = Math.Abs(miss) > .5f ? $"{T("LAST ROUND", "ПОСЛЕДНИЙ")}  {word} {Math.Abs(miss):0} m" : $"{T("LAST ROUND", "ПОСЛЕДНИЙ")}  {word}";
            }
        }
        SolveIfNeeded(vehicle, g, mission, shell, haveShell, assumed, mode, pivot);
        m.HasMission = mission != null && mission.Open;
        m.GunnerSeat = VostokVehicleRiderComponent.Occupant(vehicle, 1) != null;
        m.Arc = solution.Arc ?? Array.Empty<Vector2>();
        m.HasSolution = m.HasMission && solution.Has;
        m.HasRanges = haveShell && solution.MaxRange > 0;
        float real = 1f / VehicleWorldScale.Range;
        m.MinRange = solution.MinRange * 100f; m.MaxRange = solution.MaxRange * 100f;
        m.MinRangeMetres = solution.MinRange * real; m.MaxRangeMetres = solution.MaxRange * real;
        m.Charges.Clear(); if (solution.Bands != null) m.Charges.AddRange(solution.Bands); m.RecommendedCharge = solution.Recommended; m.CurrentCharge = ChargeIndex(vehicle, weapon);
        m.Ammunition = solution.Round ?? ""; m.Charge = solution.Charge ?? "";
        int chargeIndex = ChargeIndex(vehicle, weapon);
        m.Trajectory = HighAngle(vehicle, weapon) ? T("HIGH ANGLE", "НАВЕСНАЯ") : T("LOW ANGLE", "НАСТИЛЬНАЯ");
        if (mission != null && mission.Open)
        {
            float dx = (mission.Aim.X - pivot.X) / 100f, dy = (mission.Aim.Y - pivot.Y) / 100f;
            m.RangeMetres = MathF.Sqrt(dx * dx + dy * dy) * real; m.DeltaHeightMetres = dy * real;
            m.Side = mission.Aim.X < pivot.X ? T("LEFT", "ВЛЕВО") : T("RIGHT", "ВПРАВО");
            m.ElevationDegrees = solution.Elevation * 180 / MathF.PI;
            m.FlightSeconds = solution.Flight; m.ApexMetres = solution.Apex * real; m.ImpactAngleDegrees = solution.ImpactAngle * 180 / MathF.PI; m.ImpactSpeed = solution.ImpactSpeed / VehicleWorldScale.Speed;
            m.ProbableRangeMetres = solution.Probable * real; m.CircularErrorMetres = solution.Cep * real;
            m.ScatterHalfWidth = solution.Cep * 100f;
            m.CorrectionWindMil = solution.WindMil; m.CorrectionAirMil = solution.AirMil; m.CorrectionPowderMil = solution.PowderMil;
            m.RoundsCalled = mission.Rounds; m.RoundsFired = mission.Fired;
            m.Laid = mission.State is FireMissionState.Laid or FireMissionState.Firing;
            m.SolutionStatus = !solution.Has ? T("NO SOLUTION", "НЕТ РЕШЕНИЯ") : m.Laid ? T("LAID — READY", "НАВЕДЕНО — ГОТОВО") : mission.Vehicle == vehicle.ID ? T("LAYING", "НАВОДКА") : T("SOLUTION", "РЕШЕНИЕ");
            m.SolutionColor = !solution.Has ? new Color(255, 98, 76) : m.Laid ? new Color(110, 222, 140) : new Color(255, 200, 96);
            m.SolutionDetail = !solution.Has ? T("Target outside the reach of this charge, or no line of fire.", "Цель вне досягаемости заряда или нет угла.") :
                mission.Vehicle == vehicle.ID ? T($"Call #{mission.Id}: {mission.Fired} of {mission.Rounds} rounds fired", $"Вызов #{mission.Id}: выпущено {mission.Fired} из {mission.Rounds}") :
                mission.Vehicle == 0 ? T($"Call #{mission.Id} is waiting for a battery", $"Вызов #{mission.Id} ждёт батарею") : T($"Call #{mission.Id} answered by another battery", $"Вызов #{mission.Id} занят другой батареей");
        }
        else
        {
            m.SolutionStatus = T("STANDBY", "ОЖИДАНИЕ"); m.SolutionColor = new Color(116, 156, 128);
            m.SolutionDetail = T("Select a call for fire.", "Выберите вызов."); m.RoundsCalled = 0; m.RoundsFired = 0; m.Laid = false; m.RangeMetres = 0; m.DeltaHeightMetres = 0;
            m.ElevationDegrees = 0; m.Side = "";
        }
        float reload = VehiclePresentationChannel.TryGet(vehicle.ID, out VehiclePresentationState state) ? state.CooldownProgress : Plugin.GetLocalWeaponCooldownProgress(vehicle.ID);
        m.ReloadFraction = reload; m.RoundsReady = weapon != null && mode != 0 ? weapon.ReadyFor(mode) : -1;
        m.DesignateHint = T("CLICK THE MAP TO CALL FIRE", "НАЖМИТЕ НА КАРТУ — ВЫЗОВ ОГНЯ"); m.Designating = designating;
        m.KeyHint = T("M close   TAB next call   ENTER accept   SPACE fire   DEL cancel   WHEEL zoom   RIGHT-DRAG pan", "M закрыть   TAB след. вызов   ENTER принять   ПРОБЕЛ огонь   DEL отмена   КОЛЕСО масштаб   ПКМ-перетаскивание");
        if (m.CursorOnMap)
        {
            Vector2 world = FireComputerRenderer.ScreenToWorld(m, layout.Map, m.Cursor.ToVector2());
            m.CursorWorld = world;
            float dxm = (world.X - pivot.X) / 100f, dym = (world.Y - pivot.Y) / 100f;
            m.CursorText = $"X {FireComputerRenderer.Dist(world.X / m.UnitsPerMetre)}   {T("ALT", "ВЫС")} {world.Y / m.UnitsPerMetre:0} m   {T("RNG", "ДАЛЬН")} {FireComputerRenderer.Dist(MathF.Sqrt(dxm * dxm + dym * dym) * real)}   {(dxm < 0 ? T("LEFT", "ВЛЕВО") : T("RIGHT", "ВПРАВО"))}   Δh {dym * real:+0;-0;0} m";
        }
        BuildButtons(vehicle, seat, mission, weapon, chargeIndex, gunner, mode, shell, haveShell);
        TrackEvents(vehicle);
    }

    private static string StatusText(FireMission call, ushort vehicle) => call.State switch
    {
        FireMissionState.Requested => T("CALL", "ВЫЗОВ"),
        FireMissionState.Accepted => call.Vehicle == vehicle ? T("LAYING", "НАВОДКА") : T("TAKEN", "ЗАНЯТ"),
        FireMissionState.Laid => T("LAID", "НАВЕДЕНО"),
        FireMissionState.Firing => T("FIRING", "ОГОНЬ"),
        FireMissionState.Complete => T("DONE", "ГОТОВО"),
        _ => T("CANCEL", "ОТМЕНА")
    };

    private static int StateIndex(FireMission call) => call.State switch
    {
        FireMissionState.Requested => 0, FireMissionState.Accepted => 1, FireMissionState.Laid or FireMissionState.Firing => 2, _ => 3
    };

    private static int ChargeIndex(Item vehicle, VostokVehicleWeaponComponent weapon) =>
        VehicleFireControlChannel.TryGet(vehicle.ID, out VehicleFireControlSnapshot snap) ? snap.Charge : weapon?.ChargeIndex ?? 0;

    private static bool HighAngle(Item vehicle, VostokVehicleWeaponComponent weapon) =>
        VehicleFireControlChannel.TryGet(vehicle.ID, out VehicleFireControlSnapshot snap) ? snap.HighAngle : weapon?.HighAngle == true;

    private static void BuildButtons(Item vehicle, int seat, FireMission mission, VostokVehicleWeaponComponent weapon, int chargeIndex, bool gunner, byte mode, VehicleProjectileSpec shell, bool haveShell)
    {
        ComputerModel m = Model;
        Array.Clear(m.ButtonEnabled); Array.Clear(m.ButtonActive);
        bool own = mission != null && mission.Open && mission.Vehicle == vehicle.ID;
        bool canAdjust = mission != null && mission.Open && (own || mission.Observer == Character.Controlled.ID);
        void Set(ComputerButtonId id, string label, bool enabled, bool active = false) { m.ButtonLabel[(int)id] = label; m.ButtonEnabled[(int)id] = enabled; m.ButtonActive[(int)id] = active; }
        Set(ComputerButtonId.Accept, T("ACCEPT", "ПРИНЯТЬ"), mission is { State: FireMissionState.Requested });
        Set(ComputerButtonId.Release, T("RELEASE", "СНЯТЬ"), own);
        Set(ComputerButtonId.Cancel, T("CANCEL", "ОТМЕНА"), canAdjust);
        Set(ComputerButtonId.RoundsMinus, "−", canAdjust && mission.Rounds > 1);
        Set(ComputerButtonId.RoundsPlus, "+", canAdjust && mission.Rounds < 12);
        Set(ComputerButtonId.AutoLay, T("AUTO LAY", "АВТОНАВОДКА"), own, own && mission.AutoLay);
        Set(ComputerButtonId.AutoFire, T("AUTO FIRE", "АВТООГОНЬ"), own && mission.AutoLay && VostokVehicleRiderComponent.Occupant(vehicle, 1) != null, own && mission.AutoFire);
        bool laid = own && mission.State is FireMissionState.Laid or FireMissionState.Firing;
        Set(ComputerButtonId.Fire, gunner ? T("FIRE", "ОГОНЬ") : T("FIRE (GUNNER)", "ОГОНЬ (НАВОДЧИК)"), gunner && laid && Model.ReloadFraction >= .999f && Model.RoundsReady > 0);
        string[] left = { "←20", "←5", "←1" }, right = { "1→", "5→", "20→" };
        ComputerButtonId[] leftIds = { ComputerButtonId.CorrectLeft20, ComputerButtonId.CorrectLeft5, ComputerButtonId.CorrectLeft1 };
        ComputerButtonId[] rightIds = { ComputerButtonId.CorrectRight1, ComputerButtonId.CorrectRight5, ComputerButtonId.CorrectRight20 };
        for (int i = 0; i < 3; i++) { Set(leftIds[i], left[i], canAdjust); Set(rightIds[i], right[i], canAdjust); }
        Set(ComputerButtonId.ApplySplash, T("APPLY SPLASH CORRECTION", "ПРИМЕНИТЬ ПОПРАВКУ ПО РАЗРЫВУ"), canAdjust && mission.HasImpact);
        Set(ComputerButtonId.CenterSelf, T("CENTER SELF", "К СЕБЕ"), true);
        Set(ComputerButtonId.CenterTarget, T("CENTER TARGET", "К ЦЕЛИ"), mission != null);
        Set(ComputerButtonId.ZoomIn, "+", true); Set(ComputerButtonId.ZoomOut, "−", true);
        Set(ComputerButtonId.CallFire, T("CALL FIRE", "ВЫЗВАТЬ ОГОНЬ"), true, designating);
        VehicleArtillerySpec artillery = VehicleGeometry.For(vehicle).Artillery;
        string charge = artillery == null ? "" : (VehicleClientSettings.Russian ? artillery.ChargeNamesRu : artillery.ChargeNames)[Math.Clamp(chargeIndex, 0, artillery.ChargeNames.Length - 1)];
        Set(ComputerButtonId.Charge, T("CHARGE ", "ЗАРЯД ") + charge, gunner);
        bool high = HighAngle(vehicle, weapon);
        Set(ComputerButtonId.Trajectory, high ? T("HIGH ANGLE", "НАВЕСНАЯ") : T("LOW ANGLE", "НАСТИЛЬНАЯ"), gunner, high);
        string round = VehicleProjectileCatalog.TryGetLabel(VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition def) ? def.Prefab(mode) : null, out VehicleAmmunitionLabel label)
            ? (VehicleClientSettings.Russian ? label.NameRu : label.Name) : "";
        Set(ComputerButtonId.Ammunition, T("ROUND  ", "СНАРЯД  ") + round, gunner && weapon != null);
        Set(ComputerButtonId.Met, T("MET SOUNDING", "МЕТЕОЗОНДИРОВАНИЕ"), true);
        Set(ComputerButtonId.Close, T("CLOSE  [M]", "ЗАКРЫТЬ  [M]"), true);
    }

    private static void SolveIfNeeded(Item vehicle, VehicleGeometry g, FireMission mission, VehicleProjectileSpec shell, bool haveShell, VehicleMeteoState assumed, byte mode, Vector2 pivot)
    {
        if (mission == null || !haveShell || g.Artillery == null || vehicle.body == null) { solution = default; solveKey = 0; return; }
        VostokVehicleWeaponComponent weapon = vehicle.GetComponent<VostokVehicleWeaponComponent>();
        int chargeIndex = ChargeIndex(vehicle, weapon);
        bool high = HighAngle(vehicle, weapon);
        ulong key = (ulong)mission.Id * 1000003UL ^ (ulong)BitConverter.SingleToInt32Bits(mission.Aim.X) * 31UL ^ (ulong)BitConverter.SingleToInt32Bits(mission.Aim.Y) * 131UL ^
            (ulong)(chargeIndex * 7 + (high ? 3 : 0) + mode * 11) ^ (ulong)BitConverter.SingleToInt32Bits(assumed.Wind.X) * 17UL ^ (ulong)BitConverter.SingleToInt32Bits(assumed.TemperatureC) * 19UL ^
            (ulong)(int)(pivot.X / 40) * 23UL ^ (ulong)(int)(pivot.Y / 40) * 29UL;
        double now = Timing.TotalTime;
        if (key == solveKey && now - solveStamp < 1.5) return;
        solveKey = key; solveStamp = now;
        solution = default;
        float chargeFactor = g.Artillery.ChargeVelocity[Math.Clamp(chargeIndex, 0, g.Artillery.ChargeVelocity.Length - 1)];
        VehicleProjectileSpec charged = shell.Charged(chargeFactor);
        VehicleProjectileSpec warm = charged.WithVelocityFactor(assumed.MuzzleVelocityFactor);
        Vector2 pivotSim = ConvertUnits.ToSimUnits(pivot), target = ConvertUnits.ToSimUnits(mission.Aim);
        float facing = target.X < pivotSim.X ? 1f : -1f, muzzle = ConvertUnits.ToSimUnits(g.Gun.MuzzleDistance * vehicle.Scale), chassis = vehicle.body.Rotation;
        VehicleTrajectory trajectory = high ? VehicleTrajectory.High : VehicleTrajectory.Low;
        bool Solve(in VehicleProjectileSpec spec, in VehicleAir air, out VehicleFireSolution result) =>
            VehicleBallisticComputer.Solve(in spec, pivotSim, muzzle, Vector2.Zero, target, Vector2.Zero, chassis, facing, in air, out result, g.Gun, trajectory);
        VehicleAir believed = assumed.Flight, calm = believed.Calm(), still = VehicleAir.Standard, breeze = still.WithWind(believed.Wind);
        VehicleProjectileCatalog.TryGetLabel(VehicleProjectileCatalog.TryGetVehicle(vehicle.Prefab.Identifier.ToString(), out VehicleBodyDefinition definition) ? definition.Prefab(mode) : null, out VehicleAmmunitionLabel label);
        solution.Round = VehicleClientSettings.Russian ? label.NameRu : label.Name;
        solution.Charge = (VehicleClientSettings.Russian ? g.Artillery.ChargeNamesRu : g.Artillery.ChargeNames)[Math.Clamp(chargeIndex, 0, g.Artillery.ChargeNames.Length - 1)];
        solution.DangerRadius = shell.ExplosionRadiusDisplay * 1.5f;
        float lowElevation = high ? MathF.PI / 4 : MathF.Max(.01f, -g.Gun.DepressionLimit), highElevation = high ? g.Gun.ElevationLimit : MathF.Min(MathF.PI / 4, g.Gun.ElevationLimit);
        float Reach(in VehicleProjectileSpec spec, float elevation)
        {
            Vector2 d = g.Gun.BarrelDirection(chassis, facing, elevation);
            VehicleTrajectoryReport r = VehicleFireMath.Trace(in spec, pivotSim + d * muzzle, d, Vector2.Zero, in believed, pivotSim.Y);
            return r.Landed ? MathF.Abs(r.Impact.X - pivotSim.X) : 0;
        }
        float a = Reach(in warm, lowElevation), b = Reach(in warm, highElevation);
        solution.MinRange = MathF.Min(a, b); solution.MaxRange = MathF.Max(MathF.Max(a, b), high ? Reach(in warm, MathF.PI / 4) : 0);
        float realScale = 1f / VehicleWorldScale.Range, flatLow = MathF.Max(.01f, -g.Gun.DepressionLimit), split = MathF.Min(MathF.PI / 4, g.Gun.ElevationLimit);
        float wanted = MathF.Abs(target.X - pivotSim.X);
        int chargeCount = g.Artillery.ChargeVelocity.Length;
        solution.Bands = new ChargeBand[chargeCount]; solution.Recommended = -1;
        for (int i = 0; i < chargeCount; i++)
        {
            VehicleProjectileSpec each = shell.Charged(g.Artillery.ChargeVelocity[i]).WithVelocityFactor(assumed.MuzzleVelocityFactor);
            float lowNear = Reach(in each, flatLow), apex45 = Reach(in each, split), highNear = Reach(in each, g.Gun.ElevationLimit);
            solution.Bands[i] = new ChargeBand { Name = (VehicleClientSettings.Russian ? g.Artillery.ChargeNamesRu : g.Artillery.ChargeNames)[i],
                LowMin = MathF.Min(lowNear, apex45) * realScale, LowMax = MathF.Max(lowNear, apex45) * realScale,
                HighMin = MathF.Min(highNear, apex45) * realScale, HighMax = MathF.Max(highNear, apex45) * realScale };
            float near = high ? MathF.Min(highNear, apex45) : MathF.Min(lowNear, apex45), far = high ? MathF.Max(highNear, apex45) : MathF.Max(lowNear, apex45);
            if (wanted >= near && wanted <= far) solution.Recommended = i;
        }
        if (!Solve(in warm, in believed, out VehicleFireSolution fire)) { solution.Has = false; return; }
        solution.Has = true; solution.Elevation = fire.Elevation; solution.Flight = fire.FlightSeconds;
        Vector2 direction = g.Gun.BarrelDirection(chassis, facing, fire.Elevation), muzzlePoint = pivotSim + direction * muzzle;
        var points = new Vector2[72];
        int count = VehicleFireMath.Arc(in warm, muzzlePoint, direction, Vector2.Zero, in believed, target.Y, points);
        solution.Arc = new Vector2[count];
        for (int i = 0; i < count; i++) solution.Arc[i] = ConvertUnits.ToDisplayUnits(points[i]);
        VehicleTrajectoryReport report = VehicleFireMath.Trace(in warm, muzzlePoint, direction, Vector2.Zero, in believed, target.Y);
        solution.Apex = report.ApexAboveMuzzleMetres; solution.ImpactAngle = report.ImpactAngleRadians; solution.ImpactSpeed = report.ImpactSpeed;
        VehicleDispersionReport spread = VehicleFireMath.Dispersion(in warm, muzzlePoint, direction, Vector2.Zero, in believed, target.Y, VehicleFireMath.ElevationScatterShare);
        solution.Probable = spread.ProbableRange; solution.Cep = spread.CircularErrorProbable;
        const float MilsPerRadian = 1018.59f;
        if (Solve(in charged, in still, out VehicleFireSolution baseline))
        {
            if (Solve(in charged, in breeze, out VehicleFireSolution wind)) solution.WindMil = (wind.Elevation - baseline.Elevation) * MilsPerRadian;
            if (Solve(in charged, in calm, out VehicleFireSolution air)) solution.AirMil = (air.Elevation - baseline.Elevation) * MilsPerRadian;
            VehicleProjectileSpec powder = charged.WithVelocityFactor(assumed.MuzzleVelocityFactor);
            if (Solve(in powder, in still, out VehicleFireSolution fast)) solution.PowderMil = (fast.Elevation - baseline.Elevation) * MilsPerRadian;
        }
    }

    private static void TrackEvents(Item vehicle)
    {
        foreach (FireMission call in VehicleFireSupport.Book.Missions)
        {
            if (knownStates.TryGetValue(call.Id, out FireMissionState before) && before != call.State && call.Vehicle == vehicle.ID)
            {
                string text = call.State switch
                {
                    FireMissionState.Accepted => T("accepted, laying", "принят, наводка"),
                    FireMissionState.Laid => T("laid, ready", "наведено, готово"),
                    FireMissionState.Firing => T("firing", "ведётся огонь"),
                    FireMissionState.Complete => T("complete", "выполнен"),
                    _ => ""
                };
                if (text.Length > 0) Log($"#{call.Id} {text}");
            }
            knownStates[call.Id] = call.State;
            if (call.HasImpact && !(knownImpacts.TryGetValue(call.Id, out bool seen) && seen) && call.Vehicle == vehicle.ID)
            {
                float miss = call.LastMiss(call.Aim.X < Model.Pivot.X ? -1f : 1f) / Model.UnitsPerMetre;
                Log(T($"#{call.Id} splash: {(miss > .5f ? "over" : miss < -.5f ? "short" : "on target")} {Math.Abs(miss):0} m", $"#{call.Id} разрыв: {(miss > .5f ? "перелёт" : miss < -.5f ? "недолёт" : "в цель")} {Math.Abs(miss):0} м"));
            }
            knownImpacts[call.Id] = call.HasImpact;
        }
    }

    internal static void Draw(SpriteBatch batch)
    {
        if (!open || resources == null) return;
        FireComputerRenderer.Draw(batch, resources, Font, Model, in layout);
    }
}
