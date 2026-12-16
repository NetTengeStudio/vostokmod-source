using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal sealed class GameSmallFont : IVehicleDisplayFont
{
    internal static readonly GameSmallFont Instance = new();
    public Vector2 Measure(string text, float scale) => (GUIStyle.SmallFont.Value?.MeasureString(text) ?? new Vector2(text.Length * 7, 14)) * scale;
    public void Draw(SpriteBatch batch, string text, Vector2 position, Color color, float scale) =>
        GUIStyle.SmallFont.DrawString(batch, text, position, color, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f, forceUpperCase: ForceUpperCase.No);
}

internal sealed class GameCrewSilhouette : ICrewSilhouette
{
    internal ushort VehicleId;
    internal VehicleGeometry Geometry;

    public void Draw(SpriteBatch sb, Vector2 topLeft, Vector2 size, in VehicleHudSnapshot state, VehicleHudAnimation animation, Color color, out Vector2 center, out float scale)
    {
        TrackedVisualAssets.FitHudBounds(topLeft, size, state.Direction, out center, out scale, Geometry);
        if (!VehicleMeshRenderer.DrawHud(sb, VehicleId, center, scale, color))
            TrackedVisualAssets.DrawHudSilhouette(sb, center, scale, state.Direction, animation.Elevation,
                new Color(20, 65, 33) * (color.A / 255f), animation, state.TurretDetached, Geometry);
    }

    public Vector2 Project(Vector2 center, Vector2 local, float scale, in VehicleHudSnapshot state, VehicleModuleId module) =>
        VehicleMeshRenderer.ProjectHud(VehicleId, center, local, scale, state.Direction, module);
}

internal sealed class VehicleCrewMonitorView : GUIComponent
{
    internal const int BaseWidth = VehicleCrewPanelRenderer.BaseWidth, BaseHeight = VehicleCrewPanelRenderer.BaseHeight;
    private readonly VehicleCrewPanelRenderer renderer = new();
    private readonly GameCrewSilhouette silhouette = new();
    private readonly VehicleHudAnimation animation = new();
    private VehicleHudSnapshot state;
    private VehicleHudLabels labels;
    private Texture2D atlas;
    private int screenW, screenH, inventoryTop;
    private float guiScale;
    private bool seatedLayout;
    private ushort vehicleId;
    private bool shown;
    internal bool HasVisiblePresentation => vehicleId != 0 && (shown || animation.Opacity > .01f);
    internal void SetShown(bool value) => shown = value;
    internal void ReleaseOwner() { vehicleId = 0; shown = false; animation.ReleaseOwner(); }

    internal VehicleCrewMonitorView(RectTransform rect) : base(null, rect)
    { CanBeFocused = false; RectTransform.AbsoluteOffset = new Point(0, -8); }

    internal void Prepare(ushort id, in VehicleHudSnapshot snapshot, in VehicleHudLabels strings, Texture2D texture, VehicleGeometry geometry)
    {
        vehicleId = id; state = snapshot; labels = strings; atlas = texture;
        silhouette.VehicleId = id; silhouette.Geometry = geometry;
        UpdateLayout();
    }

    private static int ClearOfInventory(int height, int inventoryTop) =>
        inventoryTop > height / 3 && inventoryTop < height ? height - inventoryTop + HUDLayoutSettings.Padding : 0;

    private void UpdateLayout()
    {
        int w = GameMain.GraphicsWidth, h = GameMain.GraphicsHeight;
        float scale = Math.Clamp(GUI.Scale, 0.7f, 1.65f) * VehicleClientSettings.HudScale;
        bool seated = VehicleCrewScreen.OwnsWorld;
        int inventory = HUDLayoutSettings.InventoryTopY;
        if (w == screenW && h == screenH && inventory == inventoryTop && MathF.Abs(scale - guiScale) < 0.001f && seated == seatedLayout) { return; }
        inventoryTop = inventory; seatedLayout = seated;
        screenW = w; screenH = h; guiScale = scale;
        float fit = Math.Clamp(MathF.Min(scale, MathF.Min((w - 180f) / BaseWidth, h / 800f)), .45f, 1.45f);
        RectTransform.NonScaledSize = new Point((int)(BaseWidth * fit), (int)(BaseHeight * fit));
        RectTransform.AbsoluteOffset = new Point(0, -Math.Max(Math.Max(6, (int)(10f * fit)), ClearOfInventory(h, seated ? 0 : inventory)));
    }

    protected override void Draw(SpriteBatch sb)
    {
        if (Screen.Selected != GameMain.GameScreen || GUI.DisableHUD ||
            Character.Controlled is not { IsDead: false } observer) return;
        if (VostokVehicleRiderComponent.IsSeated(observer) && !VehicleCrewScreen.OwnsWorld) return;
        Rectangle dock = RectTransform.Rect;
        if (dock.Width < 1 || dock.Height < 1 || silhouette.Geometry == null) { return; }
        animation.Advance(vehicleId, in state, Timing.TotalTime, shown);
        var context = new CrewPanelContext(sb, GameSmallFont.Instance, silhouette, atlas, VehicleClientSettings.Russian, Timing.TotalTime,
            VehicleClientSettings.FireComputer.ToString(), VehicleClientSettings.Ignition.ToString(), VehicleHudModuleLabels.All, VehicleHudModuleLabels.AllCodes);
        renderer.Draw(in context, dock, in state, in labels, animation);
    }
}
