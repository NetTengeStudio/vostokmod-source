using Barotrauma;
using Vostok.Vehicles.Core;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal static class VehicleFrames
{
    private const float MarginMetres = 4f;
    private static readonly FrameCulling Culling = new();
    private static double builtAt = double.NaN;
    private static int builtFor = -1;

    internal static void Refresh()
    {
        int subs = Submarine.Loaded.Count;
        if (builtAt == Timing.TotalTime && builtFor == subs) return;
        builtAt = Timing.TotalTime; builtFor = subs;
        Culling.Clear();
        for (int i = 0; i < subs; i++)
        {
            Submarine sub = Submarine.Loaded[i];
            Rectangle borders = sub.Borders;
            if (borders.Width <= 0 || borders.Height <= 0)
            {
                Culling.Add(new Vector2(float.MinValue), new Vector2(float.MaxValue), 0f);
                continue;
            }
            Vector2 position = sub.WorldPosition;
            Vector2 minimum = new(position.X + borders.X, position.Y + borders.Y - borders.Height);
            Vector2 maximum = new(position.X + borders.X + borders.Width, position.Y + borders.Y + borders.Height);
            Culling.Add(ConvertUnits.ToSimUnits(minimum), ConvertUnits.ToSimUnits(maximum), MarginMetres);
        }
    }

    internal static bool Reaches(int index, Vector2 worldFrom, Vector2 worldTo)
    {
        Refresh();
        return Culling.Reaches(index, worldFrom, worldTo);
    }

    internal static bool Overlaps(int index, Vector2 worldMinimum, Vector2 worldMaximum)
    {
        Refresh();
        return Culling.Overlaps(index, worldMinimum, worldMaximum);
    }
}
