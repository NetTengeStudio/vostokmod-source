using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal sealed class RenderTargetSnapshot
{
    private readonly RenderTargetBinding[][] byCount = new RenderTargetBinding[9][];
    private RenderTargetBinding[] captured;

    internal void Capture(GraphicsDevice graphics)
    {
        int count = graphics.RenderTargetCount;
        captured = byCount[count] ??= new RenderTargetBinding[count];
        if (count > 0) graphics.GetRenderTargets(captured);
    }

    internal void Restore(GraphicsDevice graphics)
    {
        if (captured == null || captured.Length == 0) graphics.SetRenderTarget(null);
        else graphics.SetRenderTargets(captured);
    }
}
