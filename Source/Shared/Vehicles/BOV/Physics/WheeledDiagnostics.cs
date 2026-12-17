using System;
using System.Text;
using Barotrauma;
using Vostok.Vehicles.Core;
using Microsoft.Xna.Framework;
#if CLIENT && SNOW_RD
using Vostok.Contracts;
#endif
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
        return FormattableString.Invariant($"BOV_TRUCK id={item.ID} body={body.BodyType} mass={body.Mass:F1}kg com=({body.LocalCenter.X:F3},{body.LocalCenter.Y:F3})m inertia={BodyInertia.Centroidal(body.Inertia, body.Mass, body.LocalCenter):F1}kgm2 v=({body.LinearVelocity.X:F3},{body.LinearVelocity.Y:F3})m/s pitch={body.Rotation:F3}rad rpm={telemetry.EngineRpm:F0} gear={telemetry.Gear} engine={engineTorque:F1}Nm clutch={telemetry.Clutch:F2}/{clutchTorque:F1}Nm rim={telemetry.BeltSpeed:F3}m/s slip={telemetry.DriveSlip:F3}m/s contacts={telemetry.ContactMask:X2} load={telemetry.TotalLoad:F0}N traction={telemetry.TotalTraction:F0}N compression={telemetry.PackedCompressions:X6} brake={telemetry.Brake:F2} fuel={telemetry.FuelPercent} condition={item.Condition:F1} engineHealth={modules.Health(VehicleModuleId.Engine):F2} transmissionHealth={modules.Health(VehicleModuleId.Transmission):F2} tyres=({modules.Health(VehicleModuleId.LeftTrack):F2},{modules.Health(VehicleModuleId.RightTrack):F2},{modules.Health(VehicleModuleId.RoadWheels):F2}) ") + VehicleMotionChannel.Diagnostics(item.ID) + DescribeAxles(item, in telemetry);
    }

    private static string DescribeAxles(Item item, in VehicleTelemetry telemetry)
    {
        ReadOnlySpan<WheelContact> contacts = Plugin.TruckContacts(item.ID);
        var tracked = item.GetComponent<VostokVehicleComponent>();
        var text = new StringBuilder(416);
        ulong packed = telemetry.PackedCompressions;
        byte mask = telemetry.ContactMask;
        bool havePose = !contacts.IsEmpty && contacts[0].Axle.Valid;
#if CLIENT
        if (!havePose && GameMain.NetworkMember != null && VehiclePresentationChannel.TryGet(item.ID, out VehiclePresentationState remote))
        { packed = remote.PackedCompressions; mask = remote.ContactMask; }
#endif
        text.Append(havePose ? " axles=local/preStep" : " axles=wire/full-stroke");
        for (int i = 0; i < tracked.Spec.Geometry.RoadWheelCount; i++)
        {
            float wire = TruckAxleFrame.Stroke(packed, i, tracked.Spec.Suspension.RestLength, tracked.Spec.Suspension.ProbeTravel);
            bool loaded = (mask & 1 << i) != 0;
            text.Append(FormattableString.Invariant($" axle{i}=(loaded:{loaded} wire:{wire:F4}m"));
            if (havePose && i < contacts.Length && contacts[i].Axle.Valid)
            {
                ref readonly WheelContact c = ref contacts[i];
                Vector2 hub = c.Hub;
                text.Append(FormattableString.Invariant($" stroke:{c.Compression:F4}m free:{c.Axle.FreeCompression:F4}m hubSim:({hub.X:F4},{hub.Y:F4})m normal:{c.Load:F0}N traction:{c.TractionForce:F0}N snow:{c.SnowForce:F0}N sink:{c.SnowSinkage:F4}m slip:{c.SlipRatio:F3} surface:{c.Surface}"));
            }
            text.Append(')');
        }
        return text.ToString();
    }

#if CLIENT && SNOW_RD
    // Existing Item.Draw callback inside DrawMap. Read the observer once,
    // before collecting anything. A remote legacy byte cannot produce an
    // observed force vector and is deliberately not substituted here.
    private static void Inspect(IDebugVisualLayer observer, Item item)
    {
        if (observer == null || GameMain.NetworkMember != null) return;
        bool truck = observer.Wants(InspectLayer.Truck), camera = observer.Wants(InspectLayer.Camera);
        if ((!truck && !camera) || item?.Prefab.Identifier != "bovc4310") return;
        if (camera) TruckRoadCamera.Inspect(observer, item);
        if (!truck) return;
        ReadOnlySpan<WheelContact> solved = Plugin.TruckContacts(item.ID);
        if (solved.IsEmpty || !(solved[0].InspectionMass > 0) || !solved[0].Axle.Valid) return;
        long key = ((long)item.ID << 8);
        Vector2 frame = solved[0].InspectionFrame, center = solved[0].InspectionCenter + frame;
        float mass = solved[0].InspectionMass;
        Emit(InspectMark.CenterOfMass, key, center - new Vector2(.16f, 0), center + new Vector2(.16f, 0), mass);
        Emit(InspectMark.CenterOfMass, key, center - new Vector2(0, .16f), center + new Vector2(0, .16f), mass);
        for (int i = 0; i < solved.Length; ++i)
        {
            ref readonly WheelContact c = ref solved[i];
            if (!c.Axle.Valid) continue;
            long axle = key | (uint)i;
            Vector2 hub = c.Hub + frame;
            Vector2 normal = c.Load > 0 ? c.Normal : c.Axle.Up;
            Emit(InspectMark.Strut, axle, c.Axle.Anchor + frame, hub, c.Compression);
            Emit(InspectMark.WheelRadius, axle, hub, hub - normal * c.RadiusMetres, c.RadiusMetres);
            if (!(c.Load > 0)) continue;
            Vector2 point = c.Point + frame;
            // Plot scale: 40 kN per metre, clipped only for display. Value
            // always retains the actual signed force in N, never plot metres.
            Emit(InspectMark.NormalForce, axle, point, point + normal * MathF.Min(2.5f, c.Load / 40000f), c.Load);
            Emit(InspectMark.Traction, axle, point, point + c.Tangent * Math.Clamp(c.TractionForce / 40000f, -2.5f, 2.5f), c.TractionForce);
        }
        void Emit(InspectMark mark, long id, Vector2 a, Vector2 b, float value)
        {
            var line = new InspectLine(mark, id, a.X, a.Y, b.X, b.Y, value);
            observer.Line(in line);
        }
    }

    internal static void Draw(SpriteBatch batch, Item item)
    {
        Inspect(SceneInspection.Sink, item);
        if (!DrawEnabled || GameMain.NetworkMember != null || item.GetComponent<VostokVehicleComponent>()?.Spec.Wheeled == null || item.body == null) return;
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
        VostokVehicleComponent tracked = item.GetComponent<VostokVehicleComponent>();
        ReadOnlySpan<WheelContact> actual = Plugin.TruckContacts(item.ID);
        float sag = TruckAxleFrame.StaticSag(GameMain.World.Gravity.Length() * MathF.Abs(body.GravityScale),
            tracked.Spec.Suspension.FrequencyHz);
        float scale = ConvertUnits.ToSimUnits(item.Scale);
        for (int i = 0; i < tracked.Spec.Geometry.RoadWheelCount; i++)
        {
            bool local = i < actual.Length && actual[i].Axle.Valid;
            TruckAxleFrame axle = local ? actual[i].Axle : new TruckAxleFrame(body.Position, body.GetWorldVector(Vector2.UnitY),
                tracked.Spec.Geometry.Wheel(i, false) * scale, item.body.Dir * tracked.Steering.Projection,
                tracked.Spec.Suspension.RestLength, sag, 0f, 0f);
            float compression = local ? actual[i].Compression : TruckAxleFrame.Stroke(telemetry.PackedCompressions, i, axle.Rest, tracked.Spec.Suspension.ProbeTravel);
            Vector2 top = axle.Anchor, hub = axle.Hub(compression);
            Color color = (telemetry.ContactMask & (1 << i)) != 0 ? Color.Lime : Color.Orange;
            GUI.DrawLine(batch, Screen(top + frame), Screen(hub + frame), color, width: 3);
            bool loaded = local && actual[i].Load > 0;
            float ratio = loaded ? actual[i].RadiusRatio : 1f;
            Vector2 ground = hub - (loaded ? actual[i].Normal : axle.Up) * (tracked.Spec.Geometry.WheelRadius * scale * ratio);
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
