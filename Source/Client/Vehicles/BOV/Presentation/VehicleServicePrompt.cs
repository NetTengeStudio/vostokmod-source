using Barotrauma;
using Vostok.Vehicles.Physics;
using Vostok.Vehicles.Service;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleServicePrompt
{
    private static readonly string[] SupplyRu = ["Пополнить ленты пулемёта", "Загрузить дымовые гранаты", "Заправить", "Потушить", "Загрузить БОПС", "Загрузить ОФС", "Загрузить КС", "Установить блоки ДЗ"];
    private static readonly string[] SupplyEn = ["Load machine gun belts", "Load smoke grenades", "Refuel", "Extinguish", "Load APFSDS", "Load HE-FRAG", "Load HEAT", "Fit ERA blocks"];
    private static PromptView view;
    private static string text;

    internal static void AddToGUIUpdateList()
    {
        text = Resolve();
        if (text == null) return;
        view ??= new PromptView(new RectTransform(Vector2.One, GUI.Canvas));
        view.AddToGUIUpdateList(order: -80);
    }

    internal static void Dispose()
    {
        if (view != null) view.RectTransform.Parent = null;
        view = null; text = null;
    }

    private static string Resolve()
    {
        if (Screen.Selected != GameMain.GameScreen || GUI.DisableHUD || Character.Controlled is not { IsDead: false } worker ||
            VostokVehicleRiderComponent.IsSeated(worker) || VehicleBoardingService.IsBoarding(worker) ||
            worker.FocusedItem is not { Removed: false } vehicle || !vehicle.HasTag(Plugin.VehicleTagId)) return null;
        bool ru = VehicleClientSettings.Russian;
        if (C4310HatchInput.Hint(worker, vehicle, ru) is { } hint) return hint;
        string key = GameSettings.CurrentConfig.KeyMap.KeyBindText(InputType.Select).Value;
        if (VehicleTowService.InHand(worker) != null)
            return "[" + key + "] " + (ru ? "Зацепить трос (затем второй танк)" : "Hook cable (then the second vehicle)");
        if (VehicleSupplyService.InHand(worker)?.GetComponent<VostokVehicleSupplyComponent>() is { } supply)
            return "[" + key + "] " + (ru ? SupplyRu : SupplyEn)[(int)supply.Kind] +
                (VehicleSupplyRules.AtHatch(supply.Kind, vehicle) ? ru ? " — у люка командира" : " — at commander hatch" : string.Empty);
        if (VehicleRepairService.HasWrench(worker))
            return "[" + key + "] " + (ru ? "Открыть панель ремонта" : "Open repair panel");
        if (worker.SelectedItem != vehicle && C4310Passage.IsTruck(vehicle) && VehicleCargoAccess.CanOpen(worker, vehicle))
            return "[" + key + "] " + (ru ? "Открыть грузовой отсек" : "Open cargo bay");
        if (worker.SelectedItem == null && C4310Passage.IsTruck(vehicle))
            return "[" + key + "] " + (ru ? "Сесть в К-4310" : "Board K-4310");
        return null;
    }

    private sealed class PromptView : GUIComponent
    {
        internal PromptView(RectTransform rect) : base(null, rect) { CanBeFocused = false; }

        protected override void Draw(SpriteBatch spriteBatch)
        {
            if (text == null) return;
            VehicleHudLabel.Anchored(spriteBatch, PlayerInput.MousePosition, new Vector2(20, 24), text,
                new Color(214, 236, 214), Color.Black * .65f, 5);
        }
    }
}
