using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Menu;

internal struct MenuMotion
{
    internal const int Actions = 4;
    internal const int Community = Actions;
    internal const int Count = Community + 1;
    private const int Rate = 720;
    private const int Stagger = 28;
    private const float Step = 1f / Rate;

    private struct Spring
    {
        internal float Value, Velocity;

        internal void Integrate(float target, float omega, float damping)
        {
            if (Value == target && Velocity == 0) return;
            Velocity += (omega * (target - Value) - 2 * damping * Velocity) * (omega * Step);
            Value += Velocity * Step;
            if (MathF.Abs(Value - target) < .00004f && MathF.Abs(Velocity) < .001f)
            {
                Value = target;
                Velocity = 0;
            }
        }
    }

    private struct Track
    {
        internal int Delay;
        internal Spring Travel, Fade, Hover, Press;

        internal void Tick(bool show, bool over, bool down)
        {
            if (Delay > 0) Delay--;
            else
            {
                Travel.Integrate(show ? 1 : 0, show ? 19 : 31, show ? .69f : 1);
                Fade.Integrate(show ? 1 : 0, show ? 23 : 36, 1);
            }
            Hover.Integrate(over ? 1 : 0, 38, .92f);
            Press.Integrate(down ? 1 : 0, down ? 68 : 46, down ? 1 : .76f);
        }

        internal void Snap(bool show, bool over, bool down)
        {
            this = default;
            Fade.Value = Travel.Value = show ? 1 : 0;
            Hover.Value = over ? 1 : 0;
            Press.Value = down ? 1 : 0;
        }
    }

    [InlineArray(Count)]
    private struct Tracks
    {
        private Track first;
    }

    private Tracks tracks;
    private double fraction;
    private bool shown, pressed;
    private int hovered;

    internal void Advance(double seconds, bool show, int hover, bool down, bool reduced)
    {
        hovered = show ? hover : -1;
        pressed = down && show;
        if (reduced)
        {
            shown = show;
            fraction = 0;
            for (int i = 0; i < Count; i++) tracks[i].Snap(show, i == hovered, i == hovered && pressed);
            return;
        }

        if (show != shown)
        {
            shown = show;
            for (int i = 0; i < Count; i++)
            {
                ref Track track = ref tracks[i];
                track.Delay = show && i < Actions && track.Fade.Value == 0 ? i * Stagger : 0;
            }
        }
        Integrate(seconds);
    }

    private void Integrate(double seconds)
    {
        if (!(seconds > 0) || !double.IsFinite(seconds)) return;
        fraction += Math.Min(seconds, .25) * Rate;
        int steps = (int)fraction;
        fraction -= steps;
        for (int i = 0; i < Count; i++)
        {
            ref Track track = ref tracks[i];
            bool over = hovered == i && shown;
            for (int tick = 0; tick < steps; tick++) track.Tick(shown, over, over && pressed);
        }
    }

    internal readonly MenuMotion Sample(double remainder)
    {
        MenuMotion sample = this;
        sample.Integrate(remainder);
        return sample;
    }

    internal readonly MenuPose Pose(int index)
    {
        ref readonly Track track = ref tracks[index];
        float hover = Math.Clamp(track.Hover.Value, 0, 1);
        float press = track.Press.Value;
        float sweep = Math.Clamp(track.Travel.Velocity * .025f, 0, .22f);
        return new MenuPose(track.Travel.Value, Math.Clamp(track.Fade.Value, 0, 1), hover, press, sweep);
    }
}

internal readonly record struct MenuPose(float Travel, float Opacity, float Hover, float Press, float Sweep)
{
    internal bool Visible => Opacity >= 1f / 255;
    internal float Scale => .90f + .10f * Travel + .065f * Hover - .08f * Press;
    internal float Light => Math.Clamp(Hover + Sweep, 0, 1);

    internal Rectangle Bounds(Rectangle frame, int index)
    {
        float h = frame.Height;
        if (index == MenuMotion.Community)
        {
            int w = Math.Max(1, (int)MathF.Round(.033f * h));
            int height = Math.Max(1, (int)MathF.Round(.024f * h));
            return new Rectangle(frame.X + (int)(.0122f * frame.Width), frame.Bottom - height - (int)(.0287f * h), w, height);
        }
        float travel = 1 - Travel;
        float width = MathF.Min(frame.Width * .9f, h * .78f);
        float x = frame.X + frame.Width * .5f - MathF.Min(frame.Width * .12f, h * .105f) * travel;
        float y = frame.Y + h * (.398f + .070f * index + .005f * travel);
        return new Rectangle((int)MathF.Round(x - width * .5f), (int)MathF.Round(y),
            Math.Max(1, (int)MathF.Round(width)), Math.Max(1, (int)MathF.Round(h * .062f)));
    }
}
