using System;
using Barotrauma;
using Vostok.Vehicles.Cockpit;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal readonly struct CockpitPress
{
    internal readonly MfdAction Action;
    internal readonly int Display, Button;
    internal CockpitPress(MfdAction action, int display, int button) { Action = action; Display = display; Button = button; }
}

internal static class VehicleCockpitInput
{
    private static ushort owner;
    private static int seat = -1;
    internal static bool Cursor { get; private set; }
    internal static CockpitLight Light { get; private set; }

    internal static void Follow(Item vehicle, int occupied)
    {
        ushort id = vehicle?.ID ?? 0;
        if (id != owner || occupied != seat) { owner = id; seat = occupied; Cursor = false; }
        if (id == 0 || VehicleUiInput.KeyboardBlocked) return;
        if (VehicleClientSettings.CockpitCursor.IsHit()) Cursor = !Cursor;
    }

    internal static void CycleLight() => Light = (CockpitLight)(((int)Light + 1) % (int)CockpitLight.Count);

    internal static CockpitPress Displays(CockpitDisplays displays, ReadOnlySpan<CockpitRect> rects, CockpitStation station, double clock, out int hoverDisplay, out int hoverButton)
    {
        hoverDisplay = hoverButton = -1;
        if (VehicleUiInput.KeyboardBlocked) return default;
        if (VehicleClientSettings.MfdPage.IsHit()) displays.Cycle(Math.Clamp(displays.Focus, 0, rects.Length - 1), clock);
        if (!Cursor || GUI.MouseOn != null) return default;
        Vector2 mouse = PlayerInput.MousePosition;
        for (int d = 0; d < rects.Length; d++)
        {
            if (!rects[d].Contains(mouse)) continue;
            int button = MfdGeometry.Hit(in rects[d], mouse);
            hoverDisplay = d; hoverButton = button;
            float wheel = PlayerInput.ScrollWheelSpeed;
            if (wheel != 0f) { displays.Focus = d; displays.Cycle(d, clock); }
            if (button < 0 || !PlayerInput.PrimaryMouseButtonClicked()) return default;
            MfdPage page = displays.Displays[d].Page;
            displays.Press(d, button, clock);
            return new CockpitPress(MfdActions.For(page, button, station), d, button);
        }
        return default;
    }

    internal static void Reset() { owner = 0; seat = -1; Cursor = false; }
}
