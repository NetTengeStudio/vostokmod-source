using System;
using Barotrauma;
using Barotrauma.Items.Components;

namespace Vostok.Vehicles.Physics;

public sealed class VostokVehicleTowCableComponent : ItemComponent
{
    internal readonly float LengthMetres, BreakingForce, Stiffness, Damping;
    [Serialize(false, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public bool TowAttached { get; set; }
    private float savedLength;
    private Microsoft.Xna.Framework.Vector2 savedA, savedB;
    [Serialize(0f, IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public float TowLength { get => savedLength; set { if (float.IsFinite(value)) savedLength = Math.Clamp(value, 0, 40); } }
    [Serialize("0,0", IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public Microsoft.Xna.Framework.Vector2 TowAnchorA { get => savedA; set { if (Valid(value)) savedA = value; } }
    [Serialize("0,0", IsPropertySaveable.Yes, alwaysUseInstanceValues: true)]
    public Microsoft.Xna.Framework.Vector2 TowAnchorB { get => savedB; set { if (Valid(value)) savedB = value; } }
    private static bool Valid(Microsoft.Xna.Framework.Vector2 point) =>
        float.IsFinite(point.X) && float.IsFinite(point.Y) && MathF.Abs(point.X) <= 5000 && MathF.Abs(point.Y) <= 5000;
    internal void SaveConnection(in VehicleTowService.Tether tether)
    {
        ClearConnection();
        item.linkedTo.Add(tether.A); item.linkedTo.Add(tether.B);
        TowLength = tether.Length; TowAnchorA = tether.AnchorA; TowAnchorB = tether.AnchorB; TowAttached = true;
    }
    internal void ClearConnection()
    {
        item.linkedTo.RemoveAll(static entity => entity is Item vehicle && vehicle.HasTag(Plugin.VehicleTagId));
        TowAttached = false; TowLength = 0;
    }
    public VostokVehicleTowCableComponent(Item item, ContentXElement element) : base(item, element)
    {
        name = "VehicleTowCableComponent";
        LengthMetres = Read(element, "lengthMetres", 12, 2, 40);
        BreakingForce = Read(element, "breakingForceNewtons", 500000, 10000, 2000000);
        Stiffness = Read(element, "stiffnessNewtonsPerMetre", 160000, 1000, 1000000);
        Damping = Read(element, "dampingNewtonsPerMetrePerSecond", 40000, 100, 200000);
    }
    private static float Read(ContentXElement element, string name, float fallback, float low, float high)
    {
        float value = element.GetAttributeFloat(name, fallback);
        return float.IsFinite(value) ? Math.Clamp(value, low, high) : fallback;
    }
}
