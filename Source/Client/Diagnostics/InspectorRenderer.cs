#if CLIENT && SNOW_RD
using System;
using System.Globalization;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Contracts;
using Vostok.Rendering;
using Vostok.Weather;

namespace Vostok.Diagnostics;

// Direct post-HUD drawing into the current framebuffer; never switch, clear, resize,
// copy to or rebind a render target. In particular a bound DiscardContents target is
// not a scratch slot. Sample only completed, unbound textures on this graphics device.
internal sealed class InspectorRenderer : IDisposable
{
    private static readonly string[] digits = ["0","1","2","3","4","5","6","7","8","9"];
    private readonly GraphicsDevice device;
    private readonly SpriteBatch batch;
    private readonly InspectorSampler sampler = new();
    private readonly BlendState rgb = new() {
        ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.Zero,
        ColorWriteChannels = ColorWriteChannels.Red | ColorWriteChannels.Green | ColorWriteChannels.Blue
    };
    private static readonly Color Ink = new(7, 13, 20, 238);
    private string counts, picked;
    private double nextSummary;
    private float textScale, row;
    internal bool Submitted { get; private set; }

    internal InspectorRenderer(GraphicsDevice graphics)
    {
        device = graphics;
        try { batch = new SpriteBatch(graphics); }
        catch { rgb.Dispose(); throw; }
    }

    internal bool Uses(GraphicsDevice graphics) => ReferenceEquals(graphics, device) && !batch.IsDisposed && !device.IsDisposed;
    internal void ResetStatistics() { sampler.Clear(); counts = picked = null; nextSummary = 0; }

    internal void Draw(InspectorFrame frame, Camera camera, InspectPass left, InspectPass right)
    {
        Submitted = false;
        var vp = device.Viewport;
        int w = vp.Width, h = vp.Height;
        if (w < 32 || h < 32 || camera.Resolution.X < 1 || camera.Resolution.Y < 1) return;
        bool light = frame.Shows(InspectLayer.Light);
        double now = Timing.TotalTime;
        var mouse = PlayerInput.MousePosition - new Vector2(vp.X, vp.Y);
        textScale = Math.Clamp(Math.Min(w / 860f, h / 580f), .55f, 1f);
        row = MathF.Max(11f, MathF.Ceiling(GUIStyle.SmallFont.MeasureString("Ag").Y * textScale));
        int pad = Math.Max(4, (int)row / 3), top = pad + (int)(row + 2);
        // Keep the aspect of the camera viewport. Left/right are two halves of the
        // SAME normalized view, not two stretched or independently cropped images.
        int pw = Math.Max(4, (int)Math.Min(w * .52f, h * .35f * (w / (float)h)));
        int ph = Math.Max(3, (int)(pw * (h / (float)w)));
        var preview = new Rectangle(pad, top, pw, ph);
        bool inPreview = light && preview.Contains((int)mouse.X, (int)mouse.Y);
        float u = inPreview ? (mouse.X - preview.X) / pw : mouse.X / w;
        float v = inPreview ? (mouse.Y - preview.Y) / ph : mouse.Y / h;
        u = Math.Clamp(u, 0, 1); v = Math.Clamp(v, 0, 1);

        using var graphics = GraphicsPass.CaptureInPlace(device, 1);
        // Draw world vectors first; a plot cannot be confused with FP16 or scene pixels.
        bool near = false;
        InspectLine closest = default;
        float best = 14f * 14f;
        Submitted = true;
        batch.Begin(SpriteSortMode.Deferred, null, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
        try {
            for (int l = 0; l < InspectorFrame.LayerCount; ++l) {
                foreach (ref readonly var line in frame.Lines((InspectLayer)l)) {
                    var a = Project(camera, w, h, line.Ax, line.Ay);
                    var b = Project(camera, w, h, line.Bx, line.By);
                    if (!Clip(ref a, ref b, w, h)) continue;
                    Color c = Tint(line.Mark);
                    float dx = b.X - a.X, dy = b.Y - a.Y, d2 = dx*dx + dy*dy;
                    if (d2 < 1) GUI.DrawRectangle(batch, a - Vector2.One, new Vector2(3), c, true);
                    else GUI.DrawLine(batch, a, b, c, width: line.Mark == InspectMark.SnowGrid ? 1f : 2f);
                    if (d2 > 64 && line.Mark is InspectMark.SnowVelocity or InspectMark.NormalForce or InspectMark.Traction or InspectMark.CameraLead) {
                        var dir = new Vector2(dx, dy) / MathF.Sqrt(d2);
                        var wing = new Vector2(-dir.Y, dir.X) * 2.4f;
                        var tail = b - dir * 5;
                        GUI.DrawLine(batch, b, tail + wing, c);
                        GUI.DrawLine(batch, b, tail - wing, c);
                    }
                    float t = d2 > 0 ? Math.Clamp(Vector2.Dot(mouse - a, b - a) / d2, 0, 1) : 0;
                    float dist = Vector2.DistanceSquared(mouse, Vector2.Lerp(a, b, t));
                    if (!inPreview && dist < best) { best = dist; closest = line; near = true; }
                }
            }
        } finally { batch.End(); }

        Texture2D aTex = null, bTex = null;
        if (light) {
            aTex = Available(frame.Texture(left)); bTex = Available(frame.Texture(right));
            sampler.Update(frame.Number, now, left, aTex, right, bTex, u, v);
            // Opaque RGB is essential: the A channel of ResolvedLight is air
            // permeability, not display transparency; LocalPower.A is directed power.
            batch.Begin(SpriteSortMode.Deferred, rgb, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
            try {
                GUI.DrawRectangle(batch, preview, new Color(22, 24, 28), true);
                DrawHalf(aTex, preview, false); DrawHalf(bTex, preview, true);
            } finally { batch.End(); }
        }

        if (counts == null || now >= nextSummary) {
            nextSummary = now + .25;
            int missing = 0;
            for (int l = 0; l < InspectorFrame.LayerCount; ++l) missing += frame.Dropped((InspectLayer)l);
            counts = string.Create(CultureInfo.InvariantCulture,
                $"LINES   snow {frame.Lines(InspectLayer.Snow).Length}   truck {frame.Lines(InspectLayer.Truck).Length}   camera {frame.Lines(InspectLayer.Camera).Length}   dropped {missing}");
            picked = near ? string.Create(CultureInfo.InvariantCulture,
                $"{closest.Mark} #{closest.Key}: {closest.Value:G5} {Unit(closest.Mark)}") : "Point at a world line to inspect its value.";
        }

        batch.Begin(SpriteSortMode.Deferred, null, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
        try {
            Text("VOSTOK   /   INSPECT   /   F8     FRAME", pad, pad, Color.LightCyan);
            Number(frame.Number, pad + Measured("VOSTOK   /   INSPECT   /   F8     FRAME  "), pad);
            float y = top;
            if (light) {
                GUI.DrawRectangle(batch, preview, Color.White);
                int seam = preview.X + preview.Width / 2;
                GUI.DrawLine(batch, new Vector2(seam, preview.Top), new Vector2(seam, preview.Bottom), Color.LightCyan);
                var p = new Vector2(Math.Clamp(preview.X + u * pw, preview.Left, preview.Right - 1),
                                    Math.Clamp(preview.Y + v * ph, preview.Top, preview.Bottom - 1));
                GUI.DrawLine(batch, p - Vector2.UnitX * 4, p + Vector2.UnitX * 4, Color.Magenta);
                GUI.DrawLine(batch, p - Vector2.UnitY * 4, p + Vector2.UnitY * 4, Color.Magenta);
                y = preview.Bottom + 2;
                ProbeText(left, aTex, "LEFT", pad, ref y);
                ProbeText(right, bTex, "RIGHT", pad, ref y);
                Text("White: all codes >=250; clip: any 255. Sparse grid, not a histogram of the whole frame.", pad, y, Color.Silver); y += row;
            }
            if (frame.Shows(InspectLayer.Snow)) { Text("SNOW   grid: blue    velocity (m/s): cyan", pad, y, Color.LightCyan); y += row; }
            if (frame.Shows(InspectLayer.Truck)) { Text("TRUCK   COM: pink    strut: gold    wheel: white    normal: green    traction: orange", pad, y, Color.LightGoldenrodYellow); y += row; }
            if (frame.Shows(InspectLayer.Camera)) { Text("CAMERA   lead (m): violet    viewport: yellow", pad, y, Color.Plum); y += row; }
            if (frame.Shows(InspectLayer.Snow) || frame.Shows(InspectLayer.Truck) || frame.Shows(InspectLayer.Camera)) {
                Text(counts, pad, y, Color.White); y += row;
                Text(picked, pad, y, Color.LightGray);
            }
        } finally { batch.End(); }
    }

    private Texture2D Available(Texture2D t) {
        if (t is not { IsDisposed: false } || !ReferenceEquals(t.GraphicsDevice, device) || t is RenderTarget2D { IsContentLost: true } ||
            t.Format is not (SurfaceFormat.Color or SurfaceFormat.HalfVector4) || GraphicsPass.IsCurrentTarget(device, t)) return null;
        return t;
    }

    private void ProbeText(InspectPass pass, Texture2D t, string side, float x, ref float y)
    {
        Text(side, x, y, Color.LightCyan);
        string domain = pass switch {
            InspectPass.NativeLight => "Native light  /  legacy amplitude",
            InspectPass.ResolvedLight => "Resolved light  /  legacy amplitude",
            InspectPass.LocalPower => "Local power  /  linear P (preview clamps to SDR)",
            InspectPass.PostLosScene => "Post-LOS  /  SDR scene",
            _ => "Post-bloom  /  SDR scene"
        };
        float offset = x + Measured("RIGHT  ");
        Text(domain, offset, y, Color.White);
        string format = t == null ? "N/A" : t.Format == SurfaceFormat.Color ? "Color" : "HalfVector4";
        Text(format, offset + Measured(domain) + 10, y, Color.Silver); y += row;
        sampler.Read(pass, t, out string pix, out string area);
        Text(pix, x, y, Color.White); y += row;
        Text(area, x, y, Color.LightGray); y += row;
    }

    private void DrawHalf(Texture2D t, Rectangle p, bool second)
    {
        if (t == null) return;
        int dst = p.Width / 2, src = t.Width / 2;
        var dest = new Rectangle(p.X + (second ? dst : 0), p.Y, second ? p.Width - dst : dst, p.Height);
        var source = new Rectangle(second ? src : 0, 0, second ? t.Width - src : Math.Max(1, src), t.Height);
        batch.Draw(t, dest, source, Color.White);
    }
    private float Measured(string text) => GUIStyle.SmallFont.MeasureString(text).X * textScale;
    private void Text(string text, float x, float y, Color c)
    {
        if (y + row > device.Viewport.Height) return;
        GUI.DrawRectangle(batch, new Vector2(x, y), new Vector2(Measured(text) + 2, row + 1), Ink, true);
        GUIStyle.SmallFont.DrawString(batch, text, new Vector2(x + 1,y), c, 0f, Vector2.Zero, textScale, SpriteEffects.None, 0f, forceUpperCase: ForceUpperCase.No);
    }
    private void Number(long n, float x, float y)
    {
        Span<int> slots = stackalloc int[19]; int count = 0;
        do { slots[count++] = (int)(n % 10); n /= 10; } while (n > 0 && count < slots.Length);
        float step = Measured("0") + 1;
        for (int i = count - 1; i >= 0; --i) { Text(digits[slots[i]], x, y, Color.White); x += step; }
    }

    // Camera.WorldToScreen performs the engine's *single* Y flip, interpolated
    // transform, roll and zoom. Map into the current viewport, not a guessed 100% zoom.
    private static Vector2 Project(Camera cam, int w, int h, double x, double y) =>
        cam.WorldToScreen(new Vector2((float)(x * WeatherService.UnitsPerMetre), (float)(y * WeatherService.UnitsPerMetre))) *
        new Vector2(w / (float)cam.Resolution.X, h / (float)cam.Resolution.Y);

    // Liang-Barsky in double prevents huge distant endpoints from creating an
    // enormous sprite or arrow. Only finite clipped pixel coordinates reach the HUD.
    internal static bool Clip(ref Vector2 a, ref Vector2 b, int w, int h)
    {
        if (w < 1 || h < 1 || !float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(b.X) || !float.IsFinite(b.Y)) return false;
        double x = a.X, y = a.Y, dx = (double)b.X - x, dy = (double)b.Y - y, lo = 0, hi = 1;
        if (!Edge(-dx, x, ref lo, ref hi) || !Edge(dx, w - 1 - x, ref lo, ref hi) ||
            !Edge(-dy, y, ref lo, ref hi) || !Edge(dy, h - 1 - y, ref lo, ref hi)) return false;
        a = new Vector2((float)Math.Clamp(x + lo*dx, 0, w-1), (float)Math.Clamp(y + lo*dy, 0, h-1));
        b = new Vector2((float)Math.Clamp(x + hi*dx, 0, w-1), (float)Math.Clamp(y + hi*dy, 0, h-1));
        return true;
    }
    private static bool Edge(double p, double q, ref double lo, ref double hi)
    {
        if (p == 0) return q >= 0;
        double t = q / p;
        if (p < 0) { if (t > hi) return false; lo = Math.Max(lo,t); }
        else { if (t < lo) return false; hi = Math.Min(hi,t); }
        return true;
    }
    private static Color Tint(InspectMark m) => m switch {
        InspectMark.SnowGrid => Color.CornflowerBlue, InspectMark.SnowVelocity => Color.Cyan,
        InspectMark.Strut => Color.Gold, InspectMark.WheelRadius => Color.White,
        InspectMark.NormalForce => Color.LimeGreen, InspectMark.Traction => Color.Orange,
        InspectMark.CenterOfMass => Color.HotPink, InspectMark.CameraLead => Color.Violet, _ => Color.Yellow
    };
    private static string Unit(InspectMark m) => m switch {
        InspectMark.SnowVelocity => "m/s", InspectMark.NormalForce or InspectMark.Traction => "N",
        InspectMark.CenterOfMass => "kg", InspectMark.Strut or InspectMark.WheelRadius or InspectMark.CameraLead => "m", _ => ""
    };
    public void Dispose() { try { batch.Dispose(); } finally { rgb.Dispose(); } }
}
#endif
