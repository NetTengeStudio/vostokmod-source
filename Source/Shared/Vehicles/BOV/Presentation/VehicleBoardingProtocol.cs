using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal static class VehicleBoardingProtocol
{
    internal const int PayloadBits = 208;
    internal const int AnchoredPayloadBits = PayloadBits + 96;
    internal static bool Framed(int bits, byte packed) => bits == ((packed & 32) != 0 ? AnchoredPayloadBits : PayloadBits);
    internal static byte Pack(byte phase, bool onDeck, bool reverse, bool paused = false, bool anchored = false, bool mirrored = false) =>
        (byte)(phase | (onDeck ? 4 : 0) | (reverse ? 8 : 0) | (paused ? 16 : 0) | (anchored ? 32 : 0) | (mirrored ? 64 : 0));
    internal static bool Valid(byte seat, byte packed, float elapsed, Vector2 start, float height) =>
        (seat < Core.VehicleSeats.Max || seat == Core.VehicleSeats.Deck) && (packed & ~127) == 0 && ((packed & 64) == 0 || (packed & 32) != 0) &&
        ((packed & 16) == 0 || (packed & 3) == 0) &&
        ((packed & 8) == 0 || seat < Core.VehicleSeats.Max && (packed & 4) != 0) &&
        float.IsFinite(elapsed) && elapsed >= 0 &&
        float.IsFinite(start.X) && float.IsFinite(start.Y) && start.LengthSquared() <= 1600 * 1600 &&
        float.IsFinite(height) && height >= 80 && height <= 400;
}
