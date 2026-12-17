#if CLIENT && SNOW_RD
using System;
using Microsoft.Xna.Framework.Graphics;
using Vostok.Contracts;

namespace Vostok.Diagnostics;

// Non-wire render-thread mailbox. No fixed-update or producer owns the lifetime of a
// borrowed texture. No producer's lines can exhaust another layer's budget.
internal sealed class InspectorFrame : IDebugVisualLayer
{
    internal const int LayerCount = 4, LinesPerLayer = 256, All = (1 << LayerCount) - 1;
    private readonly InspectLine[] lines = new InspectLine[LayerCount * LinesPerLayer];
    private readonly int[] used = new int[LayerCount], dropped = new int[LayerCount];
    private readonly Texture2D[] targets = new Texture2D[(int)InspectPass.PostBloomScene + 1];
    private GraphicsDevice device;
    private int mask;
    private bool open;
    internal long Number { get; private set; }

    internal void Begin(GraphicsDevice graphics, int layers, long number)
    {
        Clear();
        device = graphics;
        mask = layers & All;
        Number = number;
        open = true;
    }

    internal void Seal() => open = false;
    internal void Clear()
    {
        open = false;
        mask = 0;
        device = null;
        Array.Clear(targets); // never Dispose(), rebind or retain a producer's target
        Array.Clear(used);
        Array.Clear(dropped);
    }

    internal static int Bit(InspectLayer layer) => (uint)layer < LayerCount ? 1 << (int)layer : 0;
    internal bool Shows(InspectLayer layer) => (mask & Bit(layer)) != 0;
    public bool Wants(InspectLayer layer) => open && Shows(layer);

    internal static int LayerOf(InspectMark mark) => mark switch {
        InspectMark.SnowGrid or InspectMark.SnowVelocity => (int)InspectLayer.Snow,
        InspectMark.Strut or InspectMark.WheelRadius or InspectMark.NormalForce or InspectMark.Traction or InspectMark.CenterOfMass => (int)InspectLayer.Truck,
        InspectMark.CameraLead or InspectMark.CameraBounds => (int)InspectLayer.Camera,
        _ => -1
    };

    public void Line(in InspectLine line)
    {
        int layer = LayerOf(line.Mark);
        if (layer < 0 || !Wants((InspectLayer)layer)) return;
        if (used[layer] >= LinesPerLayer || !double.IsFinite(line.Ax) || !double.IsFinite(line.Ay) ||
            !double.IsFinite(line.Bx) || !double.IsFinite(line.By) || !double.IsFinite(line.Value)) {
            if (dropped[layer] < int.MaxValue) ++dropped[layer];
            return;
        }
        lines[layer * LinesPerLayer + used[layer]++] = line;
    }

    public void Target(InspectPass pass, Texture2D texture)
    {
        if (!Wants(InspectLayer.Light) || (uint)pass >= targets.Length) return;
        targets[(int)pass] = device != null && texture is { IsDisposed: false } &&
            ReferenceEquals(device, texture.GraphicsDevice) ? texture : null;
    }

    internal Texture2D Texture(InspectPass pass) => targets[(int)pass];
    internal ReadOnlySpan<InspectLine> Lines(InspectLayer layer) =>
        lines.AsSpan((int)layer * LinesPerLayer, used[(int)layer]);
    internal int Dropped(InspectLayer layer) => dropped[(int)layer];
}
#endif
