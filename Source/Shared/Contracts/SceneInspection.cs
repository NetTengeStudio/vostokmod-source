// Diagnostic client ABI only. Game targets without both symbols contain no sink,
// graphics reference or calls. This is neither a network nor a persistence format.
#if CLIENT && SNOW_RD
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Contracts;

internal enum InspectLayer : byte { Light, Snow, Truck, Camera }
internal enum InspectMark : byte { SnowGrid, SnowVelocity, Strut, WheelRadius, NormalForce, Traction, CenterOfMass, CameraLead, CameraBounds }
internal enum InspectPass : byte { NativeLight, ResolvedLight, LocalPower, PostLosScene, PostBloomScene }

// Both endpoints in ABSOLUTE game-world metres, +Y up, never screen pixels
// or unoffset Farseer sub-local positions. Value is meaningful for its mark:
// snow speed m/s, spring stroke/radius/lead m, force N, COM kg, or 0 for bounds.
internal readonly record struct InspectLine(InspectMark Mark, long Key, double Ax, double Ay,
    double Bx, double By, double Value);

internal interface IDebugVisualLayer
{
    bool Wants(InspectLayer layer);
    void Line(in InspectLine line);
    // Borrowed from a completed pass, on the render thread; never own, clear,
    // rebind as an output, or retain this texture into the next game frame.
    void Target(InspectPass pass, Texture2D texture);
}

internal static class SceneInspection
{
    // One observer, set only by the optional inspector's client lifecycle.
    // Producers read and guard once outside the loop on the game thread.
    internal static IDebugVisualLayer Sink { get; set; }
}
#endif
