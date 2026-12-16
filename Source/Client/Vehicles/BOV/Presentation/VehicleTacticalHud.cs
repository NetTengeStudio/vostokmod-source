using System;
using Barotrauma;
using Vostok.Vehicles.Input;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleTacticalHud
{
    private static Item previous;
    private static bool hatch, burning, wreck, ready, highAngle, beltEmpty, afloat;
    private static int smoke, mode, channel, radioMode, charge, troops;
    private static float reload, concussion;
    private static double next;
    private static string status;
    private static string LaunchBlockText(Combat.LaunchBlock block, bool ru) => block switch
    {
        Combat.LaunchBlock.None => ru ? "ГОТОВА" : "READY",
        Combat.LaunchBlock.Stowed => ru ? "ПОХОДНОЕ" : "STOWED",
        Combat.LaunchBlock.Deploying => ru ? "ОПУСКАЕТСЯ" : "LOWERING",
        Combat.LaunchBlock.Moving => ru ? "В ДВИЖЕНИИ" : "MOVING",
        Combat.LaunchBlock.Empty => ru ? "ПУСТО" : "EMPTY",
        Combat.LaunchBlock.Reloading => ru ? "ПЕРЕЗАРЯДКА" : "RELOADING",
        Combat.LaunchBlock.Cooldown => ru ? "ИНТЕРВАЛ" : "INTERVAL",
        Combat.LaunchBlock.Unpowered => ru ? "НЕТ ПИТАНИЯ" : "NO POWER",
        Combat.LaunchBlock.DriveFailed => ru ? "ПРИВОД НЕИСПРАВЕН" : "DRIVE FAILED",
        Combat.LaunchBlock.Elevation => ru ? "ВНЕ УГЛОВ" : "OUT OF LIMITS",
        Combat.LaunchBlock.Guiding => ru ? "ИДЁТ НАВЕДЕНИЕ" : "GUIDING",
        _ => ru ? "НЕТ НАВОДЧИКА" : "NO GUNNER"
    };

    private static string Status(Item item, VostokVehicleComponent tracked, VehicleTacticalState s, int seat, bool ru)
    {
        Core.VehicleGeometry geometry = tracked.Spec.Geometry;
        var text = new System.Text.StringBuilder(160);
        text.Append(s.RadioMode == 0 ? ru ? "ИНТЕРКОМ" : "INTERCOM" : (ru ? "РАЦИЯ " : "RADIO ") + s.RadioChannel);
        if (geometry.SmokeLaunchers) text.Append("   ").Append(ru ? "ДЫМ " : "SMOKE ").Append(s.SmokeRounds);
        if (geometry.CrewHatch) text.Append("   ").Append(ru ? "ЛЮК " : "HATCH ").Append(s.HatchOpen ? ru ? "ОТКРЫТ" : "OPEN" : ru ? "ЗАКРЫТ" : "CLOSED");
        if (geometry.Tactical.CommanderGun)
            text.Append("   ").Append(ru ? "ЗПУ " : "AA MG ").Append(s.MachineGunRounds).Append('/').Append(s.MachineGunReserve)
                .Append(' ').Append((int)(s.MachineGunHeat * 100)).Append('%');
        for (int station = 0; station < Core.VehicleAutomaticStations.Count; station++)
        {
            if (s.Automatic((Core.VehicleAutomaticStation)station) is not { } mount) continue;
            text.Append("   ").Append(ru ? mount.Spec.NameRu : mount.Spec.Name).Append(' ').Append(mount.Bullet.Code).Append(' ')
                .Append(mount.Ready[mount.Belt]).Append('/').Append(mount.Reserve[mount.Belt]);
            if (mount.Reload > 0) text.Append(ru ? " ПЕРЕЗАРЯДКА" : " RELOADING");
            else if (mount.Switch > 0) text.Append(ru ? " СМЕНА ЛЕНТЫ" : " FEED SWITCH");
            else text.Append(' ').Append((int)(mount.Heat * 100)).Append('%');
        }
        if (geometry.Launcher is { } launcher)
        {
            Combat.LauncherState state = s.Launcher;
            text.Append("   ").Append(ru ? launcher.NameRu : launcher.Name).Append(' ').Append(state.ReadyCount).Append('/').Append(launcher.Count)
                .Append(' ').Append(item.GetComponent<VostokVehicleWeaponComponent>()?.Count(1) ?? 0);
            Combat.LauncherInput input = VehicleMissileLauncher.Input(item, tracked, launcher, 0f);
            Combat.LaunchBlock block = Combat.MissileLauncher.Block(launcher, in state, in input, state.Elevation);
            if (state.Reload > 0f) text.Append(ru ? " ПЕРЕЗАРЯДКА " : " RELOADING ").Append((int)((1f - state.Reload) * 100)).Append('%');
            else if (block == Combat.LaunchBlock.Deploying && state.Commanded) text.Append(ru ? " ПОДЪЁМ" : " RAISING");
            else text.Append(' ').Append(LaunchBlockText(block, ru));
        }
        if (geometry.Tactical.ActiveProtection != Core.VehicleActiveProtectionKind.None)
            text.Append("   ").Append(ru ? "КАЗ " : "APS ").Append(s.ProtectionCharges);
        if (geometry.Artillery is { } artillery && VehicleFireControlChannel.TryGet(item.ID, out VehicleFireControlSnapshot fire))
            text.Append("   ").Append(ru ? "ЗАРЯД " : "CHARGE ").Append((ru ? artillery.ChargeNamesRu : artillery.ChargeNames)[Math.Min(fire.Charge, artillery.ChargeNames.Length - 1)])
                .Append("   ").Append(fire.HighAngle ? ru ? "НАВЕСНАЯ" : "HIGH ANGLE" : ru ? "НАСТИЛЬНАЯ" : "LOW ANGLE");
        return text.ToString();
    }

    internal static void Update()
    {
        Item item = null;
        int seat = 0;
        bool aboard = Character.Controlled is { IsDead: false, Removed: false } observer &&
            VostokVehicleRiderComponent.TryGetSeat(observer, out item, out seat) && !item.Removed;
        VehicleCrewBarks.Update(aboard ? item : null);
        if (!aboard)
        {
            previous = null; status = null; next = 0;
            RotorcraftCockpitView.ReleaseOwner();
            return;
        }
        var tracked = item.GetComponent<VostokVehicleComponent>();
        if (tracked.Rotor != null || tracked.Spec.Wheeled != null)
        {
            previous = null; status = null; next = 0;
            return;
        }
        RotorcraftCockpitView.ReleaseOwner();
        UpdateGround(item, tracked, seat);
    }

    internal static void Draw(SpriteBatch batch)
    {
        if (!VostokVehicleRiderComponent.TryGetSeat(Character.Controlled, out Item item, out int seat)) { previous = null; return; }
        var tracked = item.GetComponent<VostokVehicleComponent>();
        if (tracked.Rotor is { } rotor)
        {
            previous = null;
            RotorcraftCockpitView.Draw(batch, item, tracked, rotor, seat);
        }
        else if (tracked.Spec.Wheeled == null) DrawGround(batch, item, tracked, seat);
        float concussion = tracked.Tactical.Concussion[seat];
        if (concussion > .1f)
        {
            Color tint = new Color(44, 32, 20) * Math.Clamp(concussion * .08f, 0, .24f);
            GUI.DrawRectangle(batch, new Rectangle(0, 0, GameMain.GraphicsWidth, 20), tint, true);
            GUI.DrawRectangle(batch, new Rectangle(0, GameMain.GraphicsHeight - 20, GameMain.GraphicsWidth, 20), tint, true);
        }
    }

    private static void UpdateGround(Item item, VostokVehicleComponent tracked, int seat)
    {
        var s = tracked.Tactical;
        if (previous != item || Timing.TotalTime >= next)
        {
            next = Timing.TotalTime + .2;
            int ammunition = item.GetComponent<VostokVehicleWeaponComponent>()?.CurrentMode ?? 0;
            bool loaded = (item.GetComponent<VostokVehicleWeaponComponent>()?.ReloadRemaining ?? 0) <= 0;
            bool swimming = false;
            if (VehiclePresentationChannel.TryGet(item.ID, out var presentation))
            {
                ammunition = presentation.WeaponMode; loaded = presentation.CooldownProgress >= .99f;
                swimming = tracked.Spec.Geometry.Mobility.Amphibious && item.InWater && presentation.ContactMask == 0;
            }
            VehicleFireControlChannel.TryGet(item.ID, out VehicleFireControlSnapshot firing);
            bool empty = s.Automatic(Core.VehicleAutomaticStation.Main) is { } main && main.Ready[main.Belt] == 0 && main.Reserve[main.Belt] == 0;
            int aboard = 0;
            for (int i = 0; i < tracked.Spec.Geometry.SeatCount; i++)
                if (tracked.Spec.Geometry.Seats[i].Role == Core.VehicleSeatRole.Passenger && VostokVehicleRiderComponent.Occupant(item, i) != null) aboard++;
            if (previous == item)
            {
                if (hatch != s.HatchOpen) { VehicleCrewBarks.Enqueue(s.HatchOpen ? "hatch_open" : "hatch_closed", item, item.WorldPosition); }
                if (smoke > s.SmokeRounds) VehicleCrewBarks.Enqueue("smoke", item, item.WorldPosition);
                if (reload == 0 && s.MachineGunReload > 0) { VehicleCrewBarks.Enqueue("mg_reload", item, item.WorldPosition); }
                if (mode != ammunition) VehicleCrewBarks.Enqueue("ammo", item, item.WorldPosition);
                if (!ready && loaded) VehicleCrewBarks.Enqueue("ready", item, item.WorldPosition);
                if (!burning && tracked.Burning) VehicleCrewBarks.Enqueue("fire", item, item.WorldPosition);
                if (!wreck && item.Condition <= 0) VehicleCrewBarks.Enqueue("wreck", item, item.WorldPosition);
                if (s.Concussion[seat] > concussion + .3f) VehicleCrewBarks.Enqueue("concussion", item, item.WorldPosition);
                if (channel != s.RadioChannel || radioMode != s.RadioMode) { VehicleCrewBarks.Enqueue("radio", item, item.WorldPosition); VehicleAuxiliaryAudio.PlayRadio(item, .3f); }
                if (firing.Charge != charge) VehicleCrewBarks.Enqueue("charge", item, item.WorldPosition);
                if (firing.HighAngle != highAngle) VehicleCrewBarks.Enqueue(firing.HighAngle ? "high_angle" : "low_angle", item, item.WorldPosition);
                if (empty && !beltEmpty) VehicleCrewBarks.Enqueue("belt_empty", item, item.WorldPosition);
                if (aboard != troops) VehicleCrewBarks.Enqueue(aboard > troops ? "mount" : "dismount", item, item.WorldPosition);
                if (swimming && !afloat) VehicleCrewBarks.Enqueue("swim", item, item.WorldPosition);
            }
            charge = firing.Charge; highAngle = firing.HighAngle; beltEmpty = empty; troops = aboard; afloat = swimming;
            previous = item; hatch = s.HatchOpen; smoke = s.SmokeRounds; reload = s.MachineGunReload; mode = ammunition;
            ready = loaded; burning = tracked.Burning; wreck = item.Condition <= 0; concussion = s.Concussion[seat]; channel = s.RadioChannel; radioMode = s.RadioMode;
            status = null;
        }
    }

    private static void DrawGround(SpriteBatch batch, Item item, VostokVehicleComponent tracked, int seat)
    {
        if (previous != item) return;
        status ??= Status(item, tracked, tracked.Tactical, seat, VehicleClientSettings.Russian);
        float y = MathF.Max(56 * MathF.Max(.75f, GUI.Scale), HUDLayoutSettings.ButtonAreaTop.Bottom + HUDLayoutSettings.Padding);
        y += Text(batch, status, y, new Color(158, 222, 169));
        if (VehicleCrewBarks.Subtitle(item) is { } subtitle) Text(batch, subtitle, y + 8, Color.White);
    }
    private static float Text(SpriteBatch batch, string text, float top, Color color)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        Vector2 size = GUIStyle.SmallFont.MeasureString(text);
        float scale = MathF.Min(1f, GameMain.GraphicsWidth * .92f / MathF.Max(1f, size.X));
        Vector2 scaled = size * scale;
        Vector2 position = new(GameMain.GraphicsWidth * .5f - scaled.X * .5f, top);
        GUI.DrawRectangle(batch, new Rectangle((int)position.X - 8, (int)top - 2, (int)scaled.X + 16, (int)scaled.Y + 4), Color.Black * .35f, true);
        GUIStyle.SmallFont.DrawString(batch, text, position + Vector2.One, Color.Black, 0, Vector2.Zero, scale, SpriteEffects.None, 0, forceUpperCase: ForceUpperCase.No);
        GUIStyle.SmallFont.DrawString(batch, text, position, color, 0, Vector2.Zero, scale, SpriteEffects.None, 0, forceUpperCase: ForceUpperCase.No);
        return scaled.Y + 6;
    }
    internal static void Reset() { previous = null; next = 0; status = null; RotorcraftCockpitView.Reset(); VehicleCockpitInput.Reset(); }
}
