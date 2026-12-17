using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Menu;

var batch = new CpuBatch();
Console.WriteLine($"{typeof(ScalableFont).Assembly.GetName().Version}: {typeof(SpriteBatch).Assembly.GetName().Name}");
var first = batch.Measure(180);
var steady = batch.Measure(30240);
Console.WriteLine($"Motion + hit bounds + MonoGame CPU submit: first in/out/in {first} B; 30240 mixed frames {steady} B");
Require(first == 0 && steady == 0, "Frame allocation");

var sizes = new (int W, int H)[] { (1920,1080), (1920,1200), (2560,1080), (5120,1440), (1024,768),
    (1365,767), (819,593), (720,1280), (320,200), (1,1), (8192,1), (1,8192) };
var sources = new[] { new Rectangle(0,0,4096,4096), new Rectangle(0,0,1920,1080),
    new Rectangle(7,11,301,183), new Rectangle(359,891,129,513), new Rectangle(2,2,1,1) };
foreach (var src in sources)
    foreach (var size in sizes) batch.CheckCover(src, size.W, size.H);
var random = new Random(7021);
for (int n = 0; n < 2048; n++)
    batch.CheckCover(new Rectangle(15, 23, random.Next(1, 4072), random.Next(1, 4072)), random.Next(1, 8193), random.Next(1, 4321));
batch.CheckMinimized();
Console.WriteLine($"PASS {sizes.Length * sources.Length + 2048} covers: full viewport, centered, uniform, clamped texels, zero-area skip");

Require(!RuntimeHelpers.IsReferenceOrContainsReferences<MenuMotion>(), "Managed motion state");
var reference = Trace(30);
foreach (int hz in new[] { 60, 144 })
    Require(reference.AsSpan().SequenceEqual(Trace(hz)), "Rate-dependent poses");
MenuMotion state = default;
float peak = 0;
int[] firstSeen = new int[MenuMotion.Actions];
for (int tick = 1; tick <= 720; tick++)
{
    state.Advance(1d / 720, true, -1, false, false);
    for (int i = 0; i < firstSeen.Length; i++)
    {
        MenuPose p = state.Pose(i);
        if (p.Visible && firstSeen[i] == 0) firstSeen[i] = tick;
        peak = Math.Max(peak, p.Travel);
    }
}
for (int i = 1; i < firstSeen.Length; i++) Require(firstSeen[i] - firstSeen[i-1] == 28, "Stagger");
Require(peak > 1.02f && peak < 1.06f, "Overshoot");
CheckSettled(state, true);
state.Advance(.2, true, 2, false, false);
var hover = state.Pose(2);
Require(hover.Hover > .97f && hover.Scale > 1.05f, "Hover");
state.Advance(.1, true, 2, true, false);
Require(state.Pose(2).Press > .97f && state.Pose(2).Scale < hover.Scale, "Press");
state.Advance(1d / 60, false, -1, false, false);
for (int i = 0; i < MenuMotion.Actions; i++)
    Require(state.Pose(i).Opacity is > 0 and < 1 && state.Pose(i).Opacity == state.Pose(0).Opacity, "Synchronous fade");
var sample = state.Sample(1d / 144).Pose(2);
Require(sample.Opacity < state.Pose(2).Opacity && sample == state.Sample(1d / 144).Pose(2), "Draw-only sampling");
for (int n = 0; n < 60; n++) state.Advance(1d / 60, false, -1, false, false);
CheckSettled(state, false);
Console.WriteLine($"PASS equal 30/60/144 Hz poses, stagger {string.Join('/', firstSeen)} ticks at 720 Hz; peak {peak:F5}, hover/press, synchronous exit");

for (int n = 0; n < 20000; n++)
{
    if (n % 151 == 0) state = default;
    bool show = n % 7 != 0 && n % 3 != 0;
    var before = state;
    state.Advance(0, show, 2, true, false);
    for (int i = 0; i < MenuMotion.Count; i++) Require(before.Pose(i) == state.Pose(i), "Retarget discontinuity");
    double dt = (n % 119) switch { 0 => 10, 1 => double.NaN, 2 => -1, 3 => double.PositiveInfinity, _ => 1d / random.Next(20, 200) };
    state.Advance(dt, show, random.Next(-1, 5), (n & 3) == 0, false);
    var size = sizes[n % 9];
    var frame = new Rectangle(0, 0, size.W, size.H);
    int prior = 0;
    for (int i = 0; i < MenuMotion.Actions; i++)
    {
        var p = state.Pose(i);
        Require(p.Travel is >= -.05f and <= 1.07f && p.Opacity is >= 0 and <= 1 && p.Scale is > .7f and < 1.2f, "Unbounded pose");
        var rect = p.Bounds(frame, i);
        Require(rect.Top >= prior && rect.Contains(frame.Center.X, rect.Center.Y), "Overlapping or lost hit area");
        prior = rect.Bottom;
    }
}
for (int n = 0; n < 144; n++) state.Advance(1d / 144, true, -1, false, false);
CheckSettled(state, true);
state.Advance(0, false, -1, false, true);
CheckSettled(state, false);
state.Advance(0, true, -1, false, true);
CheckSettled(state, true);
Console.WriteLine("PASS 20000 reversals/resizes/pauses/reselections, settled targets, reduced motion");

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void CheckSettled(MenuMotion state, bool show)
{
    for (int i = 0; i < MenuMotion.Count; i++)
        Require(state.Pose(i) == new MenuPose(show ? 1 : 0, show ? 1 : 0, 0, 0, 0), "Unsettled track");
}

static MenuPose[] Trace(int hz)
{
    var poses = new MenuPose[18 * MenuMotion.Count];
    MenuMotion state = default;
    for (int span = 0; span < 18; span++)
    {
        for (int step = 0; step < hz / 6; step++)
            state.Advance(1f / hz, span is not (4 or 5 or 7 or 11), span is 2 or 3 ? 2 : -1, span == 3, false);
        for (int i = 0; i < MenuMotion.Count; i++) poses[span * MenuMotion.Count + i] = state.Pose(i);
    }
    return poses;
}

sealed class CpuBatch
{
    private readonly SpriteBatch batch = Raw<SpriteBatch>();
    private readonly Texture2D texture = Raw<Texture2D>();
    private readonly MenuCanvas canvas = new();
    private readonly object batcher, zero = 0;
    private readonly FieldInfo count, tl, br;
    private readonly Array items;
    private readonly MenuLabel[] labels = new MenuLabel[4];

    internal CpuBatch()
    {
        Field(texture, "width").SetValue(texture, 4096);
        Field(texture, "height").SetValue(texture, 4096);
        var field = Field(batch, "_batcher");
        batcher = Activator.CreateInstance(field.FieldType, new object[] { null });
        field.SetValue(batch, batcher);
        Field(batch, "_beginCalled").SetValue(batch, true);
        items = (Array)Field(batcher, "_batchItemList").GetValue(batcher);
        count = Field(batcher, "_batchItemCount");
        count.SetValue(batcher, zero);
        tl = Field(items.GetValue(0), "vertexTL");
        br = Field(items.GetValue(0), "vertexBR");
        var font = Raw<ScalableFont>();
        string[] names = { "Подключиться", "Настройки", "Моды", "Выйти" };
        var glyphs = new Dictionary<uint, ScalableFont.GlyphData>();
        foreach (var text in names)
            foreach (char c in text) glyphs[c] = new(0, new(1,18), 80, new(0,0,70,100));
        Field(font, "texCoords").SetValue(font, glyphs);
        Field(font, "baseHeight").SetValue(font, 120);
        Field(font, "textures").SetValue(font, new List<Texture2D> { texture });
        for (int i = 0; i < labels.Length; i++)
        {
            labels[i] = new MenuLabel(font, names[i]);
            Field(labels[i], "glow").SetValue(labels[i], texture);
            Field(labels[i], "glowSize").SetValue(labels[i], new Vector2(80 * names[i].Length + 160, 260));
            if (!labels[i].Ready) throw new InvalidOperationException("Glyph fixture");
        }
    }

    private static T Raw<T>() where T : class
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        GC.SuppressFinalize(obj);
        return obj;
    }

    private static FieldInfo Field(object o, string name) =>
        o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
        ?? throw new MissingFieldException(name);

    internal long Measure(int frames)
    {
        MenuMotion motion = default;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int n = 0; n < frames; n++)
        {
            count.SetValue(batcher, zero);
            motion.Advance(1f / 60, n % 180 is < 60 or >= 120, 2, n % 30 < 7, false);
            var view = motion.Sample((n % 12) / 720d);
            var frame = new Rectangle(0, 0, 1280 + n % 80, 720 + n % 31);
            canvas.Background(batch, texture, new Rectangle(7,11,301,183), frame.Width, frame.Height);
            var link = view.Pose(MenuMotion.Community);
            if (link.Visible)
            {
                canvas.Image(batch, texture, frame, link.Opacity);
                canvas.Image(batch, texture, link.Visual(frame, MenuMotion.Community), link.Opacity, link.Scale);
            }
            for (int i = 0; i < labels.Length; i++)
            {
                var pose = view.Pose(i);
                if (pose.Visible) labels[i].Draw(canvas, batch, texture, pose.Visual(frame, i), pose, i == 3, true);
            }
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        if ((int)count.GetValue(batcher) < 60) throw new InvalidOperationException("Missing glyphs from CPU batch");
        return bytes;
    }

    internal void CheckMinimized()
    {
        count.SetValue(batcher, zero);
        canvas.Background(batch, texture, new Rectangle(0,0,320,200), 0, 240);
        canvas.Background(batch, texture, new Rectangle(0,0,320,200), 320, 0);
        canvas.Background(batch, texture, Rectangle.Empty, 320, 240);
        if ((int)count.GetValue(batcher) != 0) throw new InvalidOperationException("Minimized viewport submission");
    }

    internal void CheckCover(Rectangle source, int w, int h)
    {
        count.SetValue(batcher, zero);
        canvas.Background(batch, texture, source, w, h);
        int quads = (int)count.GetValue(batcher);
        double scale = Math.Max((double)w / source.Width, (double)h / source.Height);
        float right = 0, top = 0, bottom = 0;
        for (int i = 0; i < quads; i++)
        {
            object command = items.GetValue(i);
            var a = (VertexPositionColorTexture)tl.GetValue(command);
            var b = (VertexPositionColorTexture)br.GetValue(command);
            if (right == w) { right = 0; top = bottom; }
            if (a.Position.X != right || a.Position.Y != top || b.Position.X <= right || b.Position.Y <= top ||
                (right > 0 && b.Position.Y != bottom)) throw new InvalidOperationException("Gap between background strips");
            right = b.Position.X;
            bottom = b.Position.Y;
            VerifyAxis(a.Position.X, b.Position.X, a.TextureCoordinate.X, b.TextureCoordinate.X, w, source.X, source.Width);
            VerifyAxis(a.Position.Y, b.Position.Y, a.TextureCoordinate.Y, b.TextureCoordinate.Y, h, source.Y, source.Height);
        }
        if (right != w || bottom != h) throw new InvalidOperationException("Viewport not covered");

        void VerifyAxis(float start, float end, float u, float v, int screen, int offset, int size)
        {
            for (double pixel = Math.Ceiling(start - .5) + .5; pixel < end; pixel += Math.Max(1, (int)(end - start) / 7))
            {
                double actual = 4096 * (u + (v - u) * (pixel - start) / (end - start));
                double expected = offset + Math.Clamp(size * .5 + (pixel - screen * .5) / scale, .5, size - .5);
                if (Math.Abs(actual - expected) > .001) throw new InvalidOperationException($"UV {actual} vs {expected}");
            }
        }
    }
}
