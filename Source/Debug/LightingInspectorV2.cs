#if CLIENT && SNOW_RD
using System;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Rendering;

namespace Vostok.Rendering.LightingV2;

// Non-owning mailbox opened by the authenticated local-SP DrawMap prefix. Accepts ONE
// producer serial only. Producer.End and normal DrawMap return must both precede HudDraw.
// No copies, native hooks, network calls or render-target rebinding. Clear at EndDraw.
internal sealed class LightingInspectorV2 : ILightInspectorV2
{
    internal const int Count = (int)BufV2.Display + 1;
    private readonly Texture2D[] buffers = new Texture2D[Count];
    private GraphicsDevice device;
    private bool open, invalid;
    internal ulong Serial { get; private set; }
    internal LightFeatures Features { get; private set; }
    internal LightPath Path { get; private set; }
    internal bool Completed { get; private set; }
    internal void Begin(GraphicsDevice graphics) { Clear(); device = graphics; open = graphics is { IsDisposed:false }; }
    public bool Wants(ulong frame) => open && !invalid && frame != 0 && (Serial == 0 || frame == Serial);

    public void Buffer(ulong frame, BufV2 kind, Texture2D texture, LightPath path, LightFeatures features)
    {
        if (!open || invalid) return;
        if (!Wants(frame) || (uint)kind >= Count || path == LightPath.NativeLdr ||
            Serial != 0 && (Path != path || Features != features) ||
            !Usable(device, texture) || buffers[(int)kind] != null) { invalid = true; return; }
        Serial = frame; Path = path; Features = features;
        buffers[(int)kind] = texture;
    }

    // Timing is deliberately not inferred from CPU clocks, a synchronous GetData or a
    // producer-defined integer with no published pass-name mapping. The HUD says N/A.
    public void Timing(ulong frame, int pass, double cpuSubmitMs, double? gpuMs) { }

    internal static bool Usable(GraphicsDevice d, Texture2D t) =>
        d is { IsDisposed:false } && t is { IsDisposed:false, Width:>0, Height:>0 } &&
        ReferenceEquals(t.GraphicsDevice, d) && t is not RenderTarget2D { IsContentLost:true } && !GraphicsPass.IsCurrentTarget(d,t);

    internal void Seal()
    {
        open = false;
        if (invalid || Serial == 0 || device == null || device.IsDisposed) return;
        Texture2D d = buffers[(int)BufV2.Display];
        if (!Usable(device,d) || d.Format != SurfaceFormat.Color || d.Width != device.Viewport.Width || d.Height != device.Viewport.Height) return;
        for (int i=0; i<Count; ++i) {
            var k=(BufV2)i; var t=buffers[i];
            bool bloom = k is BufV2.Bright or BufV2.Down or BufV2.Up;
            if (t == null && bloom && !Features.HasFlag(LightFeatures.Bloom)) continue;
            if (!Usable(device,t)) return;
            bool half = k is BufV2.Down or BufV2.Up or BufV2.FogHalf;
            if (t.Width != (half ? (d.Width+1)/2 : d.Width) || t.Height != (half ? (d.Height+1)/2 : d.Height)) return;
            bool floating = k is BufV2.DirectLight or BufV2.OwnedHdr or BufV2.FogHalf or BufV2.FogFull or BufV2.Bright or BufV2.Down or BufV2.Up;
            if (floating ? t.Format != (Path == LightPath.LinearHalf ? SurfaceFormat.HalfVector4 : SurfaceFormat.HdrBlendable)
                         : t.Format != SurfaceFormat.Color) return;
        }
        Completed = true;
    }

    internal Texture2D Get(BufV2 kind) => Completed && Usable(device,buffers[(int)kind]) ? buffers[(int)kind] : null;
    internal void Clear() {
        open = invalid = Completed = false;
        device = null; Serial = 0; Features = LightFeatures.None; Path = LightPath.NativeLdr;
        Array.Clear(buffers);
    }
}
#endif
