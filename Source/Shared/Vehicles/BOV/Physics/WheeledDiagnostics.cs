using System;
using System.Text;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
using FarseerPhysics;
using FarseerPhysics.Collision.Shapes;
#endif

namespace Vostok.Vehicles.Physics;

internal static class WheeledDiagnostics
{
    internal static bool Streaming, DrawEnabled;

    internal static string Describe(Item item, in VehicleTelemetry telemetry, float engineTorque, float clutchTorque)
    {
        var body = item.body.FarseerBody;
        VehicleModuleState modules = item.GetComponent<VostokVehicleComponent>().Modules;
#if CLIENT
        if (GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState received)) modules = received;
#endif
        return FormattableString.Invariant($"BOV_TRUCK id={item.ID} body={body.BodyType} mass={body.Mass:F1}kg com=({body.LocalCenter.X:F3},{body.LocalCenter.Y:F3})m inertia={BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter):F1}kgm2 v=({body.LinearVelocity.X:F3},{body.LinearVelocity.Y:F3})m/s pitch={body.Rotation:F3}rad rpm={telemetry.EngineRpm:F0} gear={telemetry.Gear} engine={engineTorque:F1}Nm clutch={telemetry.Clutch:F2}/{clutchTorque:F1}Nm rim={telemetry.BeltSpeed:F3}m/s slip={telemetry.DriveSlip:F3}m/s contacts={telemetry.ContactMask:X2} load={telemetry.TotalLoad:F0}N traction={telemetry.TotalTraction:F0}N compression={telemetry.PackedCompressions:X6} brake={telemetry.Brake:F2} fuel={telemetry.FuelPercent} condition={item.Condition:F1} engineHealth={modules.Health(VehicleModuleId.Engine):F2} transmissionHealth={modules.Health(VehicleModuleId.Transmission):F2} tyres=({modules.Health(VehicleModuleId.LeftTrack):F2},{modules.Health(VehicleModuleId.RightTrack):F2},{modules.Health(VehicleModuleId.RoadWheels):F2}) ") + VehicleMotionChannel.Diagnostics(item.ID) + DescribeAxles(item);
    }

    private static string DescribeAxles(Item item)
    {
        ReadOnlySpan<WheelContact> contacts = Plugin.TruckContacts(item.ID);
        if (contacts.IsEmpty || item.body.FarseerBody.BodyType != FarseerPhysics.BodyType.Dynamic) return " axles=unavailable";
        var text = new StringBuilder(180);
        for (int i = 0; i < contacts.Length; i++)
            text.Append(FormattableString.Invariant($" axle{i}=(compression:{contacts[i].Compression:F3}m normal:{contacts[i].Load:F0}N traction:{contacts[i].TractionForce:F0}N snow:{contacts[i].SnowForce:F0}N sink:{contacts[i].SnowSinkage:F4}m slip:{contacts[i].SlipRatio:F3} surface:{contacts[i].Surface})"));
        return text.ToString();
    }

#if CLIENT && SNOW_RD
    internal static void Draw(SpriteBatch batch, Item item)
    {
        if (!DrawEnabled || item.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled == null || item.body == null) return;
        var body = item.body.FarseerBody;
        Vector2 frame = item.Submarine?.SimPosition ?? Vector2.Zero;
        foreach (var fixture in body.FixtureList)
            if (fixture.Shape is PolygonShape polygon)
                for (int i = 0; i < polygon.Vertices.Count; i++)
                    GUI.DrawLine(batch, Screen(body.GetWorldPoint(polygon.Vertices[i]) + frame),
                        Screen(body.GetWorldPoint(polygon.Vertices[(i + 1) % polygon.Vertices.Count]) + frame),
                        fixture.IsSensor ? Color.Gray : Color.Cyan, width: 1);
        Vector2 center = Screen(body.WorldCenter + frame);
        GUI.DrawLine(batch, center - Vector2.UnitX * 7, center + Vector2.UnitX * 7, Color.Red, width: 2);
        GUI.DrawLine(batch, center - Vector2.UnitY * 7, center + Vector2.UnitY * 7, Color.Red, width: 2);
        VehicleTelemetry telemetry;
        if (!Plugin.TryGetVehicleTelemetry(item.ID, out telemetry)) return;
        if (GameMain.NetworkMember != null && VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState remote))
        { telemetry.ContactMask = remote.ContactMask; telemetry.PackedCompressions = remote.PackedCompressions; }
        VostokVehicleComponent tracked = item.GetComponent<VostokVehicleComponent>();
        ReadOnlySpan<WheelContact> actual = body.BodyType == BodyType.Dynamic ? Plugin.TruckContacts(item.ID) : default;
        float staticCompression = GameMain.World.Gravity.Length() / MathF.Pow(2 * MathF.PI * tracked.Spec.Suspension.FrequencyHz, 2);
        for (int i = 0; i < tracked.Spec.Geometry.RoadWheelCount; i++)
        {
            float compression = (byte)(telemetry.PackedCompressions >> (i * 8)) * tracked.Spec.Suspension.RestLength / 255;
            Vector2 wheel = tracked.Spec.Geometry.Wheel(i, false) * (item.Scale / 100);
            wheel.X *= item.body.Dir;
            Vector2 top = body.GetWorldPoint(wheel + Vector2.UnitY * (tracked.Spec.Suspension.RestLength - staticCompression));
            Vector2 hub = body.GetWorldPoint(wheel + Vector2.UnitY * (compression - staticCompression));
            Color color = (telemetry.ContactMask & (1 << i)) != 0 ? Color.Lime : Color.Orange;
            GUI.DrawLine(batch, Screen(top + frame), Screen(hub + frame), color, width: 3);
            Vector2 ground = hub + body.GetWorldVector(-Vector2.UnitY * tracked.Spec.Geometry.WheelRadius * item.Scale / 100);
            GUI.DrawLine(batch, Screen(hub + frame), Screen(ground + frame), color, width: 1);
            Vector2 at = Screen(ground + frame);
            GUI.DrawLine(batch, at - Vector2.UnitX * 3, at + Vector2.UnitX * 3, color, width: 2);
            if (i < actual.Length && actual[i].Load > 0)
            {
                ref readonly WheelContact contact = ref actual[i];
                GUI.DrawLine(batch, Screen(contact.Point + frame), Screen(contact.Point + frame + contact.Normal * .5f), Color.Yellow, width: 2);
                GUI.DrawLine(batch, Screen(contact.Point + frame), Screen(contact.Point + frame + contact.Tangent * (contact.TractionForce / MathF.Max(1, contact.Load))), Color.Magenta, width: 2);
            }
        }
    }

    private static Vector2 Screen(Vector2 sim)
    { Vector2 display = ConvertUnits.ToDisplayUnits(sim); return new Vector2(display.X, -display.Y); }
#endif
}
