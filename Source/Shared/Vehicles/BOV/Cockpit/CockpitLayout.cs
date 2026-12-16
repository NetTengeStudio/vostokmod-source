using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Cockpit;

internal readonly struct CockpitRect
{
    internal readonly float X, Y, Width, Height;

    internal CockpitRect(float x, float y, float width, float height) { X = x; Y = y; Width = MathF.Max(0f, width); Height = MathF.Max(0f, height); }

    internal float Right => X + Width;
    internal float Bottom => Y + Height;
    internal Vector2 Centre => new(X + Width * .5f, Y + Height * .5f);
    internal Vector2 Position => new(X, Y);
    internal bool Empty => Width <= 0f || Height <= 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Contains(Vector2 p) => p.X >= X && p.X < Right && p.Y >= Y && p.Y < Bottom;

    internal bool Intersects(in CockpitRect other) => !Empty && !other.Empty && X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;

    internal bool Inside(in CockpitRect outer) => X >= outer.X - .5f && Y >= outer.Y - .5f && Right <= outer.Right + .5f && Bottom <= outer.Bottom + .5f;

    internal CockpitRect Inset(float amount) => new(X + amount, Y + amount, Width - 2f * amount, Height - 2f * amount);

    internal CockpitRect Row(float top, float height) => new(X, Y + top, Width, height);

    internal CockpitRect Column(float left, float width) => new(X + left, Y, width, Height);

    internal Rectangle Pixels => new((int)MathF.Round(X), (int)MathF.Round(Y), (int)MathF.Round(Width), (int)MathF.Round(Height));
}

internal enum CockpitStation : byte { Pilot, Operator, Driver, Gunner, Commander, Passenger, Engineer, Count }

internal enum CockpitRegion : byte { Hud, LeftPanel, CentrePanel, RightPanel, LeftDisplay, RightDisplay, Annunciator, Strip, Count }

internal readonly struct CockpitViewport
{
    internal readonly int Width, Height;
    internal readonly float Unit;
    internal readonly CockpitRect Safe;

    internal CockpitViewport(int width, int height, float userScale, float dpiScale = 1f, float reservedBottom = 0f)
    {
        Width = Math.Max(1, width); Height = Math.Max(1, height);
        float scale = (float.IsFinite(userScale) && userScale > 0f ? userScale : 1f) * (float.IsFinite(dpiScale) && dpiScale > 0f ? dpiScale : 1f);
        float unit = Height / CockpitTokens.DesignHeight * scale;
        unit = MathF.Min(unit, Width / MinimumDesignWidth);
        Unit = Math.Clamp(unit, CockpitTokens.MinimumUnit * Height / CockpitTokens.DesignHeight, CockpitTokens.MaximumUnit);
        float mx = Width * CockpitTokens.SafeMargin, my = Height * CockpitTokens.SafeMargin;
        float bottom = Height - MathF.Max(my, float.IsFinite(reservedBottom) ? reservedBottom : 0f);
        Safe = new CockpitRect(mx, my, Width - 2f * mx, MathF.Max(Height * .5f, bottom - my));
    }

    internal const float MinimumDesignWidth = 1600f;
    internal float DesignWidth => Safe.Width / Unit;
    internal float DesignHeight => Safe.Height / Unit;
}

internal readonly struct CockpitLayout
{
    internal const int Regions = (int)CockpitRegion.Count;
    internal const float DisplaySize = 360f, Bezel = 34f, PanelHeight = 236f, HudWidth = 600f, HudHeight = 470f, AnnunciatorHeight = 58f, StripHeight = 40f;
    private readonly CockpitRect r0, r1, r2, r3, r4, r5, r6, r7;
    internal readonly CockpitViewport Viewport;
    internal readonly CockpitStation Station;

    internal CockpitLayout(in CockpitViewport viewport, CockpitStation station)
    {
        Viewport = viewport; Station = station;
        r0 = r1 = r2 = r3 = r4 = r5 = r6 = r7 = default;
        CockpitRect safe = viewport.Safe;
        float u = viewport.Unit;
        float gap = CockpitTokens.Gutter * u;
        switch (station)
        {
            case CockpitStation.Pilot:
            {
                float panelH = PanelHeight * u, panelY = safe.Bottom - panelH;
                float display = DisplaySize * .66f * u + 2f * Bezel * .66f * u;
                float display0 = MathF.Min(display, panelH);
                float side = MathF.Min(470f * u, (safe.Width - display0 - 4f * gap) * .5f);
                float centreW = MathF.Min(safe.Width - 2f * side - 2f * gap - display0 - gap, 520f * u);
                float total = side * 2f + centreW + display0 + 3f * gap;
                float x0 = safe.X + (safe.Width - total) * .5f;
                r1 = new CockpitRect(x0, panelY, side, panelH);
                r2 = new CockpitRect(x0 + side + gap, panelY, centreW, panelH);
                r3 = new CockpitRect(r2.Right + gap, panelY, side, panelH);
                r5 = new CockpitRect(r3.Right + gap, safe.Bottom - display0, display0, display0);
                float hudH = MathF.Min(HudHeight * u, panelY - safe.Y - AnnunciatorHeight * u - 2f * gap);
                float hudW = MathF.Min(HudWidth * u, hudH * 1.28f);
                r0 = new CockpitRect(safe.Centre.X - hudW * .5f, panelY - gap - hudH, hudW, hudH);
                r6 = new CockpitRect(safe.Centre.X - 300f * u, safe.Y, 600f * u, AnnunciatorHeight * u);
                break;
            }
            case CockpitStation.Operator:
            case CockpitStation.Engineer:
            {
                float size = MathF.Min((DisplaySize + 2f * Bezel) * u, MathF.Min(safe.Height * .5f, (safe.Width - 3f * gap) * .3f));
                r4 = new CockpitRect(safe.X, safe.Bottom - size, size, size);
                r5 = new CockpitRect(safe.Right - size, safe.Bottom - size, size, size);
                r6 = new CockpitRect(safe.Centre.X - 300f * u, safe.Y, 600f * u, AnnunciatorHeight * u);
                float stripW = MathF.Min(640f * u, r5.X - r4.Right - 2f * gap);
                if (station != CockpitStation.Engineer) r7 = new CockpitRect(safe.Centre.X - stripW * .5f, safe.Bottom - StripHeight * u, stripW, StripHeight * u);
                break;
            }
            case CockpitStation.Passenger:
            {
                float stripW = MathF.Min(640f * u, safe.Width);
                r7 = new CockpitRect(safe.Centre.X - stripW * .5f, safe.Bottom - StripHeight * u, stripW, StripHeight * u);
                break;
            }
            default:
            {
                float panelH = (PanelHeight - 30f) * u;
                float size = MathF.Min((DisplaySize * .8f + 2f * Bezel * .8f) * u, MathF.Min(safe.Height * .42f, safe.Width * .26f));
                float centreW = MathF.Min(640f * u, safe.Width - 2f * size - 4f * gap);
                r2 = new CockpitRect(safe.Centre.X - centreW * .5f, safe.Bottom - panelH, centreW, panelH);
                r4 = new CockpitRect(safe.X, safe.Bottom - size, size, size);
                r5 = new CockpitRect(safe.Right - size, safe.Bottom - size, size, size);
                r6 = new CockpitRect(safe.Centre.X - 300f * u, safe.Y, 600f * u, AnnunciatorHeight * u);
                break;
            }
        }
    }

    internal CockpitRect this[CockpitRegion region] => region switch
    {
        CockpitRegion.Hud => r0, CockpitRegion.LeftPanel => r1, CockpitRegion.CentrePanel => r2, CockpitRegion.RightPanel => r3,
        CockpitRegion.LeftDisplay => r4, CockpitRegion.RightDisplay => r5, CockpitRegion.Annunciator => r6, _ => r7
    };

    internal float Unit => Viewport.Unit;
}
