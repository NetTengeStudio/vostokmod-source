using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Vehicles;

internal static class VehicleGpuEffect
{
    internal static Effect Load(GraphicsDevice graphics, string directory, string name)
    {
        bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string file = Path.Combine(directory, "Shaders", name + (windows ? "_dx11.mgfxo" : "_opengl.mgfxo"));
        byte[] bytes = File.ReadAllBytes(file);

        if (bytes.Length < 14 || BitConverter.ToInt32(bytes, 0) != 0x5846474D ||
            bytes[4] != 8 || bytes[5] != (windows ? 1 : 0))
            throw new InvalidDataException($"BOV incompatible shader: {file}; expected MGFX 8/{(windows ? "DX11" : "OpenGL")}. Rebuild with Tools/build_vehicle_shaders.ps1.");
        return new Effect(graphics, bytes);
    }
}
