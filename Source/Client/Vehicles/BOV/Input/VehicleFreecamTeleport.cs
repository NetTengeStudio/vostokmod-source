using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace Vostok.Vehicles;

internal static class VehicleFreecamTeleport
{
    private static readonly Color HoverColor = new(235, 235, 235, 170);
    private static readonly Color SelectedColor = new(255, 190, 70, 230);
    private static FreecamView view;
    private static Item selected, hovered;

    internal static void AddToGUIUpdateList()
    {
        if (!Active())
        {
            selected = hovered = null;
            return;
        }
        Vector2 cursor = GameMain.GameScreen.Cam.ScreenToWorld(PlayerInput.MousePosition);
        hovered = VehicleGmCommands.VehicleUnderCursor(cursor);
        if (selected is { Removed: true }) selected = null;
        if ((PlayerInput.KeyDown(Keys.LeftControl) || PlayerInput.KeyDown(Keys.RightControl)) &&
            PlayerInput.PrimaryMouseButtonClicked() && GUI.MouseOn == null)
        {
            if (selected != null && hovered != selected) { Teleport(selected, cursor); selected = null; }
            else selected = hovered == selected ? null : hovered;
        }
        else if (selected != null && PlayerInput.KeyHit(Keys.Escape)) selected = null;
        view ??= new FreecamView(new RectTransform(Vector2.One, GUI.Canvas));
        view.AddToGUIUpdateList(order: -90);
    }

    internal static void Dispose()
    {
        if (view != null) view.RectTransform.Parent = null;
        view = null; selected = hovered = null;
    }

    private static bool Active() =>
        Screen.Selected == GameMain.GameScreen && !GUI.DisableHUD && GameMain.GameSession != null &&
        Character.Controlled == null && GUI.KeyboardDispatcher.Subscriber == null &&
        (GameMain.Client == null || GameMain.Client.HasConsoleCommandPermission(VehicleGmCommands.TeleportCommand.ToIdentifier()));

    private static void Teleport(Item vehicle, Vector2 cursor)
    {
        if (GameMain.Client != null) GameMain.Client.SendConsoleCommand(VehicleGmCommands.TeleportCommand + " " + vehicle.ID);
        else Plugin.TeleportVehicle(vehicle, cursor);
    }

    private sealed class FreecamView : GUIComponent
    {
        internal FreecamView(RectTransform rect) : base(null, rect) { CanBeFocused = false; }

        protected override void Draw(SpriteBatch spriteBatch)
        {
            if (!Active() || GameMain.GameScreen.Cam is not { } cam) return;
            if (hovered != null && hovered != selected) Outline(spriteBatch, cam, hovered, HoverColor, 1.5f);
            if (selected == null)
            {
                if (hovered != null) Hint(spriteBatch, VehicleClientSettings.Russian ? "Ctrl+ЛКМ — выбрать танк" : "Ctrl+LMB — select vehicle");
                return;
            }
            Outline(spriteBatch, cam, selected, SelectedColor, 3f);
            GUI.DrawLine(spriteBatch, cam.WorldToScreen(selected.WorldPosition), PlayerInput.MousePosition, SelectedColor * .6f, width: 2f);
            Hint(spriteBatch, VehicleClientSettings.Russian ? "Ctrl+ЛКМ — перенести сюда · Ctrl+ЛКМ по танку или Esc — снять выбор" : "Ctrl+LMB — move here · Ctrl+LMB on vehicle or Esc — deselect");
        }

        private static void Outline(SpriteBatch spriteBatch, Camera cam, Item vehicle, Color color, float thickness)
        {
            Rectangle rect = vehicle.WorldRect;
            Vector2 topLeft = cam.WorldToScreen(new Vector2(rect.X, rect.Y));
            Vector2 bottomRight = cam.WorldToScreen(new Vector2(rect.Right, rect.Y - rect.Height));
            GUI.DrawRectangle(spriteBatch, topLeft, bottomRight - topLeft, color, isFilled: false, depth: 0f, thickness: (int)thickness);
        }

        private static void Hint(SpriteBatch spriteBatch, string text) =>
            VehicleHudLabel.Anchored(spriteBatch, PlayerInput.MousePosition, new Vector2(18, 18), text, Color.White, Color.Black * .6f);
    }
}
