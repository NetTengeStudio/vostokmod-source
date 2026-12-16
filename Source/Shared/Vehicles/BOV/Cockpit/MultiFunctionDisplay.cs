using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Cockpit;

internal enum MfdPage : byte { Flight, Weapons, Optics, Radar, Defense, Systems, Map, Crew, Count }

internal enum OsbSide : byte { Top, Right, Bottom, Left }

internal static class MfdGeometry
{
    internal const int PerSide = 5, Buttons = 4 * PerSide;
    internal static readonly MfdPage[] PageKeys = [MfdPage.Systems, MfdPage.Map, MfdPage.Crew];

    internal static int PageButton(MfdPage page) => page switch
    {
        MfdPage.Flight => 10, MfdPage.Weapons => 11, MfdPage.Optics => 12, MfdPage.Radar => 13, MfdPage.Defense => 14,
        MfdPage.Systems => 0, MfdPage.Map => 1, MfdPage.Crew => 2, _ => -1
    };

    internal static bool PageOf(int button, out MfdPage page)
    {
        for (int i = 0; i < (int)MfdPage.Count; i++)
            if (PageButton((MfdPage)i) == button) { page = (MfdPage)i; return true; }
        page = MfdPage.Flight;
        return false;
    }

    internal static float BezelWidth(in CockpitRect display) => display.Width * CockpitLayout.Bezel / (CockpitLayout.DisplaySize + 2f * CockpitLayout.Bezel);

    internal static CockpitRect Screen(in CockpitRect display) => display.Inset(BezelWidth(in display));

    internal static OsbSide Side(int button) => (OsbSide)(button / PerSide);

    internal static CockpitRect Button(in CockpitRect display, int button)
    {
        float bezel = BezelWidth(in display);
        CockpitRect screen = Screen(in display);
        int slot = button % PerSide;
        float along = (slot + .5f) / PerSide;
        float length = MathF.Min(screen.Width, screen.Height) / PerSide * .72f, depth = bezel * .62f;
        float inset = (bezel - depth) * .5f;
        return Side(button) switch
        {
            OsbSide.Top => new CockpitRect(screen.X + screen.Width * along - length * .5f, display.Y + inset, length, depth),
            OsbSide.Bottom => new CockpitRect(screen.X + screen.Width * along - length * .5f, display.Bottom - inset - depth, length, depth),
            OsbSide.Right => new CockpitRect(display.Right - inset - depth, screen.Y + screen.Height * along - length * .5f, depth, length),
            _ => new CockpitRect(display.X + inset, screen.Y + screen.Height * along - length * .5f, depth, length)
        };
    }

    internal static int Hit(in CockpitRect display, Vector2 point)
    {
        if (!display.Contains(point) || Screen(in display).Contains(point)) return -1;
        for (int i = 0; i < Buttons; i++)
            if (Button(in display, i).Contains(point)) return i;
        return -1;
    }

    internal static Vector2 LabelAnchor(in CockpitRect display, int button)
    {
        CockpitRect screen = Screen(in display), key = Button(in display, button);
        float pad = BezelWidth(in display) * .25f;
        return Side(button) switch
        {
            OsbSide.Top => new Vector2(key.Centre.X, screen.Y + pad),
            OsbSide.Bottom => new Vector2(key.Centre.X, screen.Bottom - pad),
            OsbSide.Right => new Vector2(screen.Right - pad, key.Centre.Y),
            _ => new Vector2(screen.X + pad, key.Centre.Y)
        };
    }
}

internal struct MfdState
{
    internal MfdPage Page, Previous;
    internal double Changed, Pressed;
    internal sbyte PressedButton, HoverButton;

    internal static MfdState Showing(MfdPage page) => new() { Page = page, Previous = page, Changed = double.NegativeInfinity, Pressed = double.NegativeInfinity, PressedButton = -1, HoverButton = -1 };

    internal void Show(MfdPage page, double clock)
    {
        if (page == Page || page >= MfdPage.Count) return;
        Previous = Page; Page = page; Changed = clock;
    }

    internal void Press(int button, double clock) { PressedButton = (sbyte)button; Pressed = clock; }

    internal readonly float Swap(double clock) => (float)Math.Clamp((clock - Changed) / CockpitTokens.PageSwapSeconds, 0d, 1d);

    internal readonly float KeyGlow(int button, double clock) =>
        button == PressedButton ? 1f - (float)Math.Clamp((clock - Pressed) / CockpitTokens.KeyPressSeconds, 0d, 1d) : 0f;
}

internal sealed class CockpitDisplays
{
    internal const int Maximum = 2;
    internal readonly MfdState[] Displays = new MfdState[Maximum];
    internal int Focus;
    internal ulong PageMask = (1ul << (int)MfdPage.Count) - 1;

    internal CockpitDisplays(MfdPage left, MfdPage right)
    {
        Displays[0] = MfdState.Showing(left);
        Displays[1] = MfdState.Showing(right);
    }

    internal bool Available(MfdPage page) => (PageMask >> (int)page & 1) != 0;

    internal static ulong FittedPages(bool countermeasures, CockpitStation station = CockpitStation.Operator)
    {
        if (station == CockpitStation.Engineer)
            return (1ul << (int)MfdPage.Flight) | (1ul << (int)MfdPage.Systems) | (1ul << (int)MfdPage.Crew) | (1ul << (int)MfdPage.Map);
        ulong pages = (1ul << (int)MfdPage.Count) - 1 & ~(1ul << (int)MfdPage.Radar);
        return countermeasures ? pages : pages & ~(1ul << (int)MfdPage.Defense);
    }

    internal void Fit(ulong pages, double clock)
    {
        PageMask = pages;
        for (int display = 0; display < Maximum; display++)
            if (!Available(Displays[display].Page)) Cycle(display, clock);
    }

    internal void Cycle(int display, double clock)
    {
        ref MfdState d = ref Displays[display];
        for (int step = 1; step <= (int)MfdPage.Count; step++)
        {
            var next = (MfdPage)(((int)d.Page + step) % (int)MfdPage.Count);
            if (!Available(next)) continue;
            d.Show(next, clock);
            return;
        }
    }

    internal bool Press(int display, int button, double clock)
    {
        if ((uint)display >= Maximum || (uint)button >= MfdGeometry.Buttons) return false;
        ref MfdState d = ref Displays[display];
        d.Press(button, clock);
        Focus = display;
        if (MfdGeometry.PageOf(button, out MfdPage page) && Available(page)) { d.Show(page, clock); return true; }
        return false;
    }
}

internal sealed class CockpitDisplayStore
{
    private readonly Dictionary<uint, CockpitDisplays> byCockpit = new();

    internal static uint Key(ushort vehicle, CockpitStation station) => (uint)vehicle << 8 | (byte)station;

    internal CockpitDisplays For(ushort vehicle, CockpitStation station, MfdPage left, MfdPage right)
    {
        uint key = Key(vehicle, station);
        if (!byCockpit.TryGetValue(key, out CockpitDisplays displays))
        {
            displays = new CockpitDisplays(left, right);
            byCockpit.Add(key, displays);
        }
        return displays;
    }

    internal void Forget(ushort vehicle)
    {
        for (int station = 0; station < (int)CockpitStation.Count; station++) byCockpit.Remove(Key(vehicle, (CockpitStation)station));
    }

    internal int Count => byCockpit.Count;

    internal void Clear() => byCockpit.Clear();
}
