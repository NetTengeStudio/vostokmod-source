using System;
using Vostok.Vehicles.Cockpit;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal readonly struct MfdFrameState
{
    internal readonly MfdState Display;
    internal readonly CockpitDisplays Owner;
    internal readonly CockpitStation Station;
    internal readonly bool Russian, Focused, FixedGun;
    internal readonly int Hover;
    internal readonly float Power;
    internal readonly double Clock;
    internal readonly uint LitActions;

    internal MfdFrameState(in MfdState display, CockpitDisplays owner, CockpitStation station, bool russian, bool focused, int hover, float power, double clock, uint litActions, bool fixedGun = false)
    {
        Display = display; Owner = owner; Station = station; Russian = russian; Focused = focused; Hover = hover; Power = power; Clock = clock; LitActions = litActions;
        FixedGun = fixedGun;
    }
}

internal static class MfdFrame
{
    internal static CockpitRect Draw(in CockpitCanvas c, in CockpitRect display, in MfdFrameState s, out float content)
    {
        c.Fill(in display, CockpitInk.Bezel);
        c.Frame(in display, s.Focused ? CockpitInk.Selected : CockpitInk.PanelEdge, CockpitTokens.Stroke, s.Focused ? .6f : 1f);
        CockpitRect screen = MfdGeometry.Screen(in display);
        c.Fill(in screen, CockpitInk.Glass);
        c.Frame(in screen, CockpitInk.GlassEdge, CockpitTokens.Hairline);
        float swap = CockpitTokens.EaseOut(s.Display.Swap(s.Clock));
        content = Math.Clamp(s.Power, 0f, 1f) * (.25f + .75f * swap);
        for (int button = 0; button < MfdGeometry.Buttons; button++)
        {
            CockpitRect key = MfdGeometry.Button(in display, button);
            bool page = MfdGeometry.PageOf(button, out MfdPage target);
            MfdAction action = MfdActions.For(s.Display.Page, button, s.Station);
            bool lit = page ? target == s.Display.Page : action != MfdAction.None && Active(action, s);
            c.Key(in key, lit, button == s.Hover, s.Display.KeyGlow(button, s.Clock));
            if (s.Power <= .05f) continue;
            Word word = page ? (s.Owner.Available(target) ? MfdActions.PageLabel(target) : Word.Count) : action == MfdAction.SelectCannon && s.FixedGun ? Word.FixedGuns : MfdActions.Label(action);
            if (word == Word.Count) continue;
            string text = CockpitText.Get(word, s.Russian);
            Vector2 anchor = MfdGeometry.LabelAnchor(in display, button);
            CockpitInk ink = lit ? CockpitInk.Selected : CockpitInk.Ink;
            switch (MfdGeometry.Side(button))
            {
                case OsbSide.Top: c.Text(text, anchor, CockpitType.Caption, ink, TextAlign.Centre, s.Power); break;
                case OsbSide.Bottom: c.Text(text, anchor - new Vector2(0f, c.Measure(text, CockpitType.Caption).Y), CockpitType.Caption, ink, TextAlign.Centre, s.Power); break;
                case OsbSide.Right: c.Text(text, anchor, CockpitType.Caption, ink, TextAlign.Right, s.Power, true); break;
                default: c.Text(text, anchor, CockpitType.Caption, ink, TextAlign.Left, s.Power, true); break;
            }
        }
        float label = CockpitTokens.Size(CockpitType.Caption) * c.U * 1.6f;
        return new CockpitRect(screen.X + label * 2.4f, screen.Y + label * 1.5f, screen.Width - label * 4.8f, screen.Height - 3f * label);
    }

    private static bool Active(MfdAction action, in MfdFrameState s) => (s.LitActions >> (int)action & 1) != 0;

    internal static void Off(in CockpitCanvas c, in CockpitRect screen, bool russian, float power)
    {
        float residue = 1f - Math.Clamp(power, 0f, 1f);
        if (residue <= .01f) return;
        c.Fill(in screen, CockpitInk.Glass, residue);
        c.Line(new Vector2(screen.X + screen.Width * .1f, screen.Y + screen.Height * .12f), new Vector2(screen.X + screen.Width * .32f, screen.Y + screen.Height * .04f),
            CockpitInk.GlassEdge, CockpitTokens.Bold, .5f * residue);
    }

    internal static void Title(in CockpitCanvas c, in CockpitRect content, MfdPage page, bool russian, float alpha)
    {
        c.Text(CockpitText.Get(MfdActions.PageTitle(page), russian), new Vector2(content.Centre.X, content.Y), CockpitType.Label, CockpitInk.Advisory, TextAlign.Centre, alpha);
    }

    internal static void Absent(in CockpitCanvas c, in CockpitRect content, Word reason, bool russian, float alpha)
    {
        CockpitRect box = new(content.X + content.Width * .15f, content.Centre.Y - 16f * c.U, content.Width * .7f, 32f * c.U);
        c.Frame(in box, CockpitInk.Caution, CockpitTokens.Stroke, alpha);
        c.Fitted(CockpitText.Get(reason, russian), box, CockpitType.Value, CockpitInk.Caution, TextAlign.Centre, alpha);
    }
}
