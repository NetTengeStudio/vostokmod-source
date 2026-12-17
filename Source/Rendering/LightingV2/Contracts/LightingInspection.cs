#if CLIENT && SNOW_RD
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering.LightingV2;

// Non-owning SP diagnostic lease. Timestamps distinguish CPU submission from actual GPU queries.
// EndDraw (after the authenticated HUD), loss, abort or changed serial invalidates all borrowed inputs.
internal interface ILightInspectorV2
{
    bool Wants(ulong frame);
    void Buffer(ulong frame, BufV2 kind, Texture2D texture, LightPath path, LightFeatures features);
    void Timing(ulong frame, int pass, double cpuSubmitMs, double? gpuMs);
}
internal static class LightingInspectionV2
{
    internal static ILightInspectorV2 Sink;
}
#endif
