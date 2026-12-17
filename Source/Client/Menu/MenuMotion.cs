using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;

namespace Vostok.Menu;

internal struct MenuMotion
{
    internal const int Actions = 4;
    internal const int Community = Actions;
    internal const int Count = Community + 1;
    private const double StaggerSeconds = 7d / 180;

    private struct Spring
    {
        internal double Value, Velocity;

        internal void Move(double dt, bool active, double omega, double zeta = 1)
        {
            double target = active ? 1 : 0;
            double offset = Value - target;
            if (offset == 0 && Velocity == 0) return;

            double decay = zeta * omega;
            double c = 1, s = dt;
            if (zeta < 1)
            {
                double w = omega * Math.Sqrt(1 - zeta * zeta);
                (s, c) = Math.SinCos(w * dt);
                s /= w;
            }

            double envelope = Math.Exp(-decay * dt);
            double distance = envelope * (offset * c + (Velocity + decay * offset) * s);
            Velocity = envelope * (Velocity * c - (decay * Velocity + omega * omega * offset) * s);
            Value = target + distance;

            const double tolerance = 2e-6;
            double displacement = omega * distance;
            if (displacement * displacement + Velocity * Velocity < tolerance * tolerance * omega * omega)
            {
                Value = target;
                Velocity = 0;
            }
        }
    }

    private struct Slide
    {
        private double lead, leadSpeed, point, speed;
        internal readonly double Position => point + 2.05 * speed;

        internal void Set(double goal)
        {
            lead = point = goal;
            leadSpeed = speed = 0;
        }

        internal void Move(double dt, bool show, bool reverse)
        {
            bool idle = lead == point && leadSpeed == 0 && speed == 0;
            double goal = show ? 1 : 0;
            if (idle && point == goal) return;
            if (reverse && !idle) goal = 1 - goal;
            double t = 21.5 * dt, decay = Math.Exp(-t);
            double a = lead - goal, b = a + leadSpeed;
            double c = point - goal, d = c + speed;
            double p = c + t * (d + t * (.5 * a + t * b / 6));
            double v = d + t * (a + .5 * t * b);
            point = goal + decay * p;
            speed = decay * (v - p);
            lead = goal + decay * (a + t * b);
            leadSpeed = decay * (leadSpeed - t * b);
            if (Math.Abs(point - goal) < 1e-5 && Math.Abs(speed) < 1e-5 &&
                Math.Abs(lead - goal) < 1e-5 && Math.Abs(leadSpeed) < 1e-5) Set(goal);
        }
    }

    private struct Track
    {
        internal double Delay;
        internal Spring Travel, Fade, Hover, Press;
        internal Slide Slide;
        internal readonly bool Hidden => Fade.Value == 0 && Travel.Value == 0;

        internal void Move(double dt, bool show, bool over, bool down, bool reverse)
        {
            double active = dt - Delay;
            Delay = Math.Max(0, -active);
            if (active > 0)
            {
                Slide.Move(active, show, reverse);
                Travel.Move(active, show, show ? 22 : 31, show ? .72 : 1);
                Fade.Move(active, show, show ? 25 : 36);
            }
            Hover.Move(dt, over, 42);
            Press.Move(dt, down, down ? 68 : 46);
        }
    }

    [InlineArray(Count)]
    private struct Tracks
    {
        private Track first;
    }

    private Tracks tracks;
    private bool shown, pressed, reduced;
    private int hovered;

    internal void Advance(double seconds, bool show, int hover, bool down, bool reduced, bool tick = false)
    {
        hovered = show ? hover : -1;
        pressed = down && show;
        this.reduced = reduced;
        if (reduced)
        {
            shown = show;
            tracks = default;
            if (show)
                for (int i = 0; i < Count; i++)
                {
                    tracks[i].Slide.Set(1);
                    tracks[i].Travel.Value = tracks[i].Fade.Value = 1;
                }
            return;
        }

        bool reverse = tick && show != shown;
        if (show != shown)
        {
            shown = show;
            for (int i = 0; i < Count; i++)
            {
                ref Track track = ref tracks[i];
                track.Delay = show && i < Actions && track.Hidden ? i * StaggerSeconds : 0;
            }
        }
        Integrate(seconds, reverse);
    }

    private void Integrate(double seconds, bool reverse = false)
    {
        if (reduced || !(seconds > 0) || !double.IsFinite(seconds)) return;
        double dt = Math.Min(seconds, 1);
        if (dt == (float)dt)
        {
            double period = 1 / Math.Round(1 / dt);
            if ((float)period == dt) dt = period;
        }
        for (int i = 0; i < Count; i++)
        {
            bool over = hovered == i && shown;
            tracks[i].Move(dt, shown, over, over && pressed, reverse);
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
        float travel = (float)track.Travel.Value;
        float fade = Math.Clamp((float)track.Fade.Value, 0, 1);
        if (reduced) return new MenuPose(travel, fade, 0, 0, index == hovered ? (pressed ? .5f : 1) : 0);
        float hover = Math.Clamp((float)track.Hover.Value, 0, 1);
        float press = Math.Clamp((float)track.Press.Value, 0, 1);
        float t = Math.Clamp(travel, 0, 1);
        float pulse = 4 * t * (1 - t);
        return new MenuPose(travel, fade, hover, press, .22f * pulse * pulse)
        {
            Shift = (float)(track.Slide.Position - track.Travel.Value)
        };
    }
}

internal readonly record struct MenuPose(float Travel, float Opacity, float Hover, float Press, float Sweep)
{
    internal float Shift { get; init; }
    internal bool Visible => Opacity >= 1f / 255;
    internal float Scale => .90f + .10f * Travel + .065f * Hover - .08f * Press;
    internal float Light => Hover + (1 - Hover) * Sweep;

    internal Rectangle Bounds(Rectangle frame, int index) => Visual(frame, index).MouseRect;

    internal MenuBox Visual(Rectangle frame, int index)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return default;
        float h = frame.Height;
        if (index == MenuMotion.Community)
        {
            Vector2 size = new(.033f * h, .024f * h);
            return new(new Vector2(frame.X + .0122f * frame.Width + .5f * size.X,
                frame.Bottom - .0287f * h - .5f * size.Y), size);
        }
        float travel = 1 - Travel - Shift;
        float width = MathF.Min(frame.Width * .9f, h * .78f);
        float x = frame.X + frame.Width * .5f - MathF.Min(frame.Width * .12f, h * .105f) * travel;
        float y = frame.Y + h * (.429f + .070f * index + .005f * travel);
        return new(new Vector2(x, y), new Vector2(width, h * .062f));
    }
}

internal readonly record struct MenuBox(Vector2 Center, Vector2 Size)
{
    internal float Width => Size.X;
    internal float Height => Size.Y;

    public static implicit operator MenuBox(Rectangle r) =>
        new(new Vector2(r.X + .5f * r.Width, r.Y + .5f * r.Height), new Vector2(r.Width, r.Height));

    internal Rectangle MouseRect
    {
        get
        {
            if (Width <= 0 || Height <= 0) return Rectangle.Empty;
            Vector2 min = Center - Size * .5f, max = Center + Size * .5f;
            int left = (int)MathF.Round(min.X), top = (int)MathF.Round(min.Y);
            return new Rectangle(left, top, Math.Max(1, (int)MathF.Round(max.X) - left),
                Math.Max(1, (int)MathF.Round(max.Y) - top));
        }
    }
}
