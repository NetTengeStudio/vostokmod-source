using System.Diagnostics;
using Microsoft.Xna.Framework;
using Vostok.Menu;

static void Require(bool ok, string error)
{
    if (!ok) throw new InvalidOperationException(error);
}

static double Difference(MenuPose a, MenuPose b) =>
    Math.Max(Math.Max(Math.Abs(a.Travel - b.Travel), Math.Abs(a.Opacity - b.Opacity)),
        Math.Max(Math.Max(Math.Abs(a.Hover - b.Hover), Math.Abs(a.Press - b.Press)), Math.Abs(a.Light - b.Light)));

static void CheckSampling()
{
    MenuMotion motion = default;
    motion.Advance(.06, true, -1, false, false);
    MenuPose initial = motion.Pose(0);
    var screen = new Rectangle(0, 0, 1920, 1080);
    float previous = initial.Visual(screen, 0).Center.X;
    int repeats = 0;
    for (int i = 1; i <= 144; i++)
    {
        MenuPose current = motion.Sample(i / 8640d).Pose(0);
        float x = current.Visual(screen, 0).Center.X;
        if (x <= previous) repeats++;
        previous = x;
    }
    Require(repeats == 0 && motion.Pose(0) == initial, "repeated positions or mutating render sample");
    motion.Advance(1f / 60, true, -1, false, false);
    Require(motion.Pose(0).Visual(screen, 0).Center.X == previous, "render/update boundary");
    Console.WriteLine($"sampling: {repeats}/144 repeated positions");
}

static void CheckClock()
{
    var script = new (double Seconds, bool Show, int Hover, bool Down)[]
    {
        (.1511, true, -1, false), (.0197, true, 1, true), (.0051, false, -1, false),
        (.0298, true, 1, true), (.0719, true, 3, false), (.133, false, -1, false),
        (.286, true, 2, false), (.0131, true, 2, true), (.007, true, 2, false),
        (.471, true, -1, false), (.671, false, -1, false), (1.14, true, -1, false)
    };
    double worst = 0;
    int pairs = 0;
    var random = new Random(9803);
    foreach (double hz in new[] { 24, 30, 50, 59.94, 60, 75, 90, 120, 144, 165, 240, 360, 500, 1000, 0 })
    {
        MenuMotion reference = default, split = default;
        foreach (var (seconds, show, hover, down) in script)
        {
            double elapsed = 0;
            while (elapsed < seconds)
            {
                double dt = Math.Min(seconds - elapsed, hz > 0 ? 1 / hz : .0003 + .074 * random.NextDouble());
                split.Advance(dt, show, hover, down, false);
                elapsed += dt;
                var direct = reference;
                direct.Advance(elapsed, show, hover, down, false);
                for (int i = 0; i < MenuMotion.Count; i++)
                {
                    worst = Math.Max(worst, Difference(split.Pose(i), direct.Pose(i)));
                    pairs++;
                }
            }
            reference.Advance(seconds, show, hover, down, false);
        }
    }
    Require(worst < 1e-6, "trajectory depends on subdivision of elapsed time");
    Console.WriteLine($"clock: {pairs} poses, max error {worst:g5}");
}

static void CheckReversal()
{
    const double h = .000125;
    double worst = 0;
    foreach (double time in new[] { .008, .041, .093, .164, .212, .35 })
    {
        MenuMotion motion = default;
        motion.Advance(time - 2 * h, true, 0, true, false);
        MenuPose a = motion.Pose(0), b = motion.Sample(h).Pose(0);
        motion.Advance(2 * h, true, 0, true, false);
        MenuPose at = motion.Pose(0);
        motion.Advance(0, false, -1, false, false);
        Require(motion.Pose(0) == at, "reversal changed position");
        MenuPose c = motion.Sample(h).Pose(0), d = motion.Sample(2 * h).Pose(0);
        void Check(double x0, double x1, double x2, double x3, double x4)
        {
            double left = (3 * x2 - 4 * x1 + x0) / (2 * h);
            double right = (-3 * x2 + 4 * x3 - x4) / (2 * h);
            worst = Math.Max(worst, Math.Abs(left - right));
        }
        Check(a.Travel, b.Travel, at.Travel, c.Travel, d.Travel);
        Check(a.Opacity, b.Opacity, at.Opacity, c.Opacity, d.Opacity);
        Check(a.Hover, b.Hover, at.Hover, c.Hover, d.Hover);
        Check(a.Press, b.Press, at.Press, c.Press, d.Press);
    }
    Require(worst < .02, "reversal changed velocity");
    Console.WriteLine($"reversal: max velocity delta {worst:g5}/s");
}

static void CheckInputAndStalls()
{
    MenuMotion motion = default;
    motion.Advance(1, true, -1, false, false);
    motion.Advance(1d / 60, true, 2, true, false);
    MenuPose pressed = motion.Pose(2);
    Require(pressed.Hover > .1f && pressed.Press > .25f && pressed.Scale < 1, "missing first-tick press feedback");
    foreach (double dt in new[] { -1d, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
    {
        motion.Advance(dt, true, 2, true, false);
        Require(pressed == motion.Pose(2) && motion.Sample(dt).Pose(2) == pressed, "invalid delta moved a track");
    }
    motion.Advance(double.MaxValue, false, -1, false, false);
    for (int i = 0; i < MenuMotion.Count; i++) Require(motion.Pose(i) == default, "unsettled after long stall");
    motion.Advance(.057, true, 0, true, false);
    motion.Advance(0, true, 0, false, true);
    MenuPose over = motion.Pose(0);
    motion.Advance(0, true, 0, true, true);
    MenuPose down = motion.Pose(0);
    Require(over.Scale == 1 && down.Scale == 1 && down.Press == 0 && over.Light != down.Light &&
        motion.Sample(.014).Pose(0) == down, "reduced motion must respond without moving");
    motion.Advance(0, true, -1, false, false);
    for (int i = 0; i < MenuMotion.Count; i++)
        Require(motion.Sample(.015).Pose(i) == new MenuPose(1, 1, 0, 0, 0), "stale impulse after reduced mode");
    Console.WriteLine($"input: first tick press {pressed.Press:f4}, stalls and reduced motion ok");
}

static void CheckGeometry()
{
    MenuMotion motion = default;
    motion.Advance(0, true, -1, false, false);
    float worst = 0;
    int boxes = 0;
    foreach (var (width, height) in new[] { (320, 200), (720, 1280), (1365, 767), (1920, 1080), (3840, 2160), (5120, 1440) })
    {
        var frame = new Rectangle(23, -11, width, height);
        Require(((MenuBox)frame).MouseRect == frame, "lost frame edge");
        for (int ms = 0; ms <= 400; ms++)
        {
            MenuMotion displayed = motion.Sample(ms / 1000d);
            int previous = frame.Top;
            for (int i = 0; i < MenuMotion.Count; i++)
            {
                MenuPose pose = displayed.Pose(i);
                MenuBox box = pose.Visual(frame, i);
                Rectangle hit = pose.Bounds(frame, i);
                Require(hit == box.MouseRect && hit.Contains(box.Center) && previous <= hit.Top, "misaligned hit test");
                previous = hit.Bottom;
                boxes++;
                Vector2 min = box.Center - box.Size * .5f, max = box.Center + box.Size * .5f;
                worst = Math.Max(worst, Math.Max(Math.Abs(min.X - hit.Left), Math.Abs(min.Y - hit.Top)));
                worst = Math.Max(worst, Math.Max(Math.Abs(max.X - hit.Right), Math.Abs(max.Y - hit.Bottom)));
            }
        }
    }
    Require(worst <= .5f && motion.Pose(0).Bounds(Rectangle.Empty, 0) == Rectangle.Empty, "hit rounding");
    Console.WriteLine($"geometry: {boxes} boxes, max edge error {worst:f4} px");
}

static (long Bytes, double Ns) Measure(int frames)
{
    var frame = new Rectangle(0, 0, 1920, 1080);
    MenuMotion motion = default;
    double sum = 0;
    long start = Stopwatch.GetTimestamp();
    long allocated = GC.GetAllocatedBytesForCurrentThread();
    for (int n = 0; n < frames; n++)
    {
        motion.Advance(1f / 60, n % 90 < 60, n / 7 % MenuMotion.Count, n % 11 < 3, false);
        var display = motion.Sample(n % 17 / 1020d);
        for (int i = 0; i < MenuMotion.Count; i++)
        {
            var pose = display.Pose(i);
            var box = pose.Visual(frame, i);
            sum += (box.MouseRect.Left + box.Center.X) * pose.Opacity * pose.Scale * pose.Light;
        }
    }
    long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
    long ticks = Stopwatch.GetTimestamp() - start;
    Require(sum > 0 && double.IsFinite(sum), "invalid trajectory");
    return (bytes, ticks * 1e9 / Stopwatch.Frequency / frames);
}

var first = Measure(180);
var steady = Measure(60000);
Require(first.Bytes == 0 && steady.Bytes == 0, "frame allocation");
Console.WriteLine($"motion: first {first.Bytes} b, steady {steady.Bytes} b, {steady.Ns:f0} ns/frame");
CheckSampling();
CheckClock();
CheckReversal();
CheckInputAndStalls();
CheckGeometry();
