using Barotrauma;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

using Vostok.Vehicles.Service;

namespace Vostok.Vehicles;

internal sealed partial class VehicleHudView
{
    private ushort maintenanceVehicle;
    private byte selectedModule = 255;
    private VehicleRepairSnapshot repair;
    private bool hasRepair;
    private static readonly string[] StatusRu = ["ВЫБЕРИТЕ УЗЕЛ И НАЖМИТЕ РЕМОНТ", "РЕМОНТ ВЫПОЛНЯЕТСЯ", "ИСПРАВНО", "НУЖЕН КЛЮЧ В РУКЕ", "НЕТ ПОДХОДЯЩИХ ЗАПЧАСТЕЙ", "ОСТАНОВИТЕ ТАНК", "СНАЧАЛА ВЫЙДИТЕ", "ПОДОЙДИТЕ БЛИЖЕ", "РЕМОНТ НЕДОСТУПЕН", "УЗЕЛ УЖЕ РЕМОНТИРУЮТ", "УЗЕЛ НЕ РЕМОНТИРУЕТСЯ", "СНАЧАЛА ПОТУШИТЕ ПОЖАР", "ЗАГЛУШИТЕ ДВИГАТЕЛЬ"];
    private static readonly string[] StatusEn = ["SELECT A MODULE, THEN REPAIR", "REPAIR IN PROGRESS", "SERVICEABLE", "EQUIP A WRENCH", "MATCHING PARTS REQUIRED", "STOP THE VEHICLE", "EXIT FIRST", "MOVE CLOSER", "UNABLE TO REPAIR", "MODULE ALREADY BEING REPAIRED", "MODULE CANNOT BE REPAIRED", "EXTINGUISH THE FIRE FIRST", "STOP THE ENGINE"];

    private void PrepareMaintenance()
    {
        if (Character.Controlled is not { } worker || VostokVehicleRiderComponent.IsSeated(worker) ||
            VehicleBoardingService.IsBoarding(worker) || worker.SelectedItem is not { Removed: false } vehicle || vehicle.ID != vehicleId) return;
        CanBeFocused = true;
        if (maintenanceVehicle != vehicleId)
        { maintenanceVehicle = vehicleId; selectedModule = 255; VehicleMaintenanceChannel.Request(vehicle, 255, 0); }
        hasRepair = VehicleMaintenanceChannel.TryRead(vehicle, out repair);
        if (hasRepair) selectedModule = repair.Module;
        if (VehicleUiInput.KeyboardBlocked || Inventory.IsMouseOnInventory ||
            GUI.MouseOn != null && GUI.MouseOn != this || !PlayerInput.PrimaryMouseButtonClicked()) return;
        Rectangle dock = RectTransform.Rect;
        float u = dock.Width / (float)BaseWidth;
        Rectangle box = new(dock.X + (int)(630 * u), dock.Y + (int)(28 * u), (int)(422 * u), (int)(200 * u));
        Point mouse = PlayerInput.MousePosition.ToPoint();
        for (int col = 0; col < ModuleColumns.Length; col++)
            for (int row = 0; row < ModuleColumns[col].Length; row++)
                if (ModuleButton(box, u, col, row).Contains(mouse))
                { selectedModule = (byte)ModuleColumns[col][row]; VehicleMaintenanceChannel.Request(vehicle, selectedModule, 0); return; }
        if (ActionButton(box, u, 0).Contains(mouse))
        { selectedModule = 255; VehicleMaintenanceChannel.Request(vehicle, 255, 0); }
        else if (ActionButton(box, u, 1).Contains(mouse))
            VehicleMaintenanceChannel.Request(vehicle, selectedModule, hasRepair && repair.Status == VehicleRepairStatus.Working ? (byte)2 : (byte)1);
        else if (ActionButton(box, u, 2).Contains(mouse))
        { selectedModule = (byte)VehicleModuleId.Count; VehicleMaintenanceChannel.Request(vehicle, selectedModule, 0); }
    }
    private static Rectangle ModuleButton(Rectangle box, float u, int col, int row) =>
        new((int)(box.X + (10 + col * 102) * u), (int)(box.Y + (41 + row * 22) * u), (int)(98 * u), (int)(20 * u));
    private static Rectangle ActionButton(Rectangle box, float u, int action) =>
        new((int)(box.X + (10 + action * 132) * u), (int)(box.Y + 176 * u), (int)(124 * u), (int)(20 * u));
    private void DrawMaintenance(SpriteBatch sb, Rectangle box, float u, bool ru)
    {
        for (int col = 0; col < ModuleColumns.Length; col++)
            for (int row = 0; row < ModuleColumns[col].Length; row++)
                if ((byte)ModuleColumns[col][row] == selectedModule)
                    GUI.DrawRectangle(sb, ModuleButton(box, u, col, row), AccentCyan * animation.Opacity, false, thickness: 1);
        for (int action = 0; action < 3; action++)
        {
            Rectangle button = ActionButton(box, u, action);
            bool running = hasRepair && repair.Status == VehicleRepairStatus.Working;
            string text = action == 0 ? (ru ? "АВТОВЫБОР" : "AUTO SELECT") : action == 2 ? (ru ? "КОРПУС" : "HULL") :
                running ? (ru ? "ОСТАНОВИТЬ" : "STOP") : (ru ? "РЕМОНТ" : "REPAIR");
            GUI.DrawRectangle(sb, button, HeaderBg * animation.Opacity, true);
            GUI.DrawRectangle(sb, button, (action == 1 && running ? Amber : AccentCyan) * animation.Opacity, false);
            DrawCenteredText(sb, button.Center.ToVector2(), text, Text * animation.Opacity, .68f * u);
        }
        int index = hasRepair ? (int)repair.Status : VehicleRepairService.HasWrench(Character.Controlled) ? 0 : 3;
        Vector2 caption = new(RectTransform.Rect.X + 12 * u, RectTransform.Rect.Y + 240 * u);
        DrawText(sb, caption, (ru ? StatusRu : StatusEn)[index], (index == 1 ? Good : index > 2 ? Warn : Muted) * animation.Opacity, .65f * u);
    }
}

internal sealed class VehicleBoardingProgressView : GUIComponent
{
    private static readonly string[] SupplyKindRu = ["ЛЕНТЫ ПУЛЕМЁТА", "ДЫМОВЫЕ ГРАНАТЫ", "ЗАПРАВКА", "ТУШЕНИЕ", "БОПС", "ОФС", "КС", "БЛОКИ ДЗ"];
    private static readonly string[] SupplyKindEn = ["MACHINE GUN BELTS", "SMOKE GRENADES", "REFUELLING", "FIRE SUPPRESSION", "APFSDS", "HE-FRAG", "HEAT", "ERA BLOCKS"];

    internal float Progress;
    internal bool Failed;
    internal byte Seat;
    internal VehicleAccessFailure Reason;
    internal VehicleSupplySnapshot? Supply;
    private static readonly string[] FailureRu = ["ПОСАДКА НЕДОСТУПНА", "ПЕРСОНАЖ НЕ МОЖЕТ ЗАЛЕЗТЬ", "СНАЧАЛА ОСТАНОВИТЕ ТАНК", "МЕСТО ЗАНЯТО", "ЛЮК ПОВРЕЖДЁН — НУЖЕН РЕМОНТ", "ПОДОЙДИТЕ К БОРТУ ИЛИ ЛЮКУ", "ПУТЬ К ТАНКУ ПЕРЕКРЫТ", "НЕДОСТАТОЧНО МЕСТА ДЛЯ ПОДЪЁМА"];
    private static readonly string[] FailureEn = ["BOARDING UNAVAILABLE", "UNABLE TO CLIMB", "STOP THE VEHICLE FIRST", "SEAT OCCUPIED", "REPAIR THE DAMAGED HATCH", "MOVE TO THE HULL OR HATCH", "PATH TO VEHICLE BLOCKED", "CLIMBING PATH OBSTRUCTED"];
    internal VehicleBoardingProgressView(RectTransform rect) : base(null, rect) { CanBeFocused = false; }
    protected override void Draw(SpriteBatch sb)
    {
        Rectangle box = RectTransform.Rect;
        GUI.DrawRectangle(sb, box, new Color(5, 12, 9, 225), true);
        GUI.DrawRectangle(sb, box, new Color(48, 125, 73), false);
        bool ru = VehicleClientSettings.Russian;
        if (Supply is { } supply)
        {
            string[] captions = ru ? SupplyRu : SupplyEn;
            string label = (ru ? SupplyKindRu : SupplyKindEn)[(int)supply.Kind] + ": " + captions[(int)supply.Status];
            GUI.DrawString(sb, new Vector2(box.X + 12, box.Y + 8), label, new Color(104, 218, 133), font: GUIStyle.SmallFont);
            GUI.DrawRectangle(sb, new Rectangle(box.X + 12, box.Bottom - 14, (int)((box.Width - 24) * supply.Progress), 4), new Color(80, 205, 112), true);
            return;
        }
        string action = Seat == Core.VehicleSeats.Deck
            ? (ru ? "ПОДЪЁМ НА БОРТ • " : "CLIMBING ONTO HULL • ")
            : (ru ? "ПОДЪЁМ К ЛЮКУ • " : "CLIMBING TO HATCH • ");
        string text = Failed ? (ru ? FailureRu : FailureEn)[(int)Reason] :
            action + VehicleClientSettings.Exit + (ru ? " — ОТМЕНА" : " — CANCEL");
        GUI.DrawString(sb, new Vector2(box.X + 12, box.Y + 8), text, Failed ? new Color(235, 169, 55) : new Color(104, 218, 133), font: GUIStyle.SmallFont);
        if (!Failed) GUI.DrawRectangle(sb, new Rectangle(box.X + 12, box.Bottom - 14, (int)((box.Width - 24) * Progress), 4), new Color(80, 205, 112), true);
    }
    private static readonly string[] SupplyRu = ["ПОПОЛНЕНИЕ — ДЕРЖИТЕ КОМПЛЕКТ В РУКАХ", "ПОПОЛНЕНО", "ЗАПАС ПОЛОН", "ОСТАНОВИТЕ МАШИНУ", "ПОДОЙДИТЕ БЛИЖЕ", "ОТМЕНЕНО", "СНАБЖЕНИЕ НЕДОСТУПНО", "УЗЕЛ ЗАНЯТ"];
    private static readonly string[] SupplyEn = ["RESUPPLYING — KEEP THE PACK IN HAND", "RESUPPLIED", "STORAGE FULL", "STOP THE VEHICLE", "MOVE CLOSER", "CANCELLED", "SUPPLY UNAVAILABLE", "STATION BUSY"];
}
