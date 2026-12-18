using System;
using Barotrauma;
using Vostok.Vehicles.Core;
using Vostok.Vehicles.Animation;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
namespace Vostok.Vehicles;
internal static partial class VehicleMeshRenderer
{
    private static bool TurretPart(Part part, VehicleGeometry geometry) => MeshArticulation.TurnsWithTurret(part.Kind,
        part.Kind == 6 && (uint)part.Wheel < (uint)geometry.SeatCount && geometry.Seats[part.Wheel].Turret,
        geometry.Launcher?.Turret == true, geometry.Sensors.SightMount == Combat.SensorMount.Turret, geometry.Sensors.RadarMount == Combat.SensorMount.Turret);

    private static Matrix PartPose(Part part, Item item, VostokVehicleComponent tracked, VostokVehicleTurretWreckComponent wreck,
        VostokVehicleVisualComponent presentation, VehicleGeometry layout, bool turret, ulong hanging, in Matrix orientation)
    {
        float units = layout.NominalScale / 100;
        var shape = new MeshArticulation.PartShape(part.Kind, part.Wheel, part.Pivot, part.Min, part.Max);
        Matrix articulation = Matrix.Identity;
        switch (part.Kind)
        {
            case SteeringRimKind when tracked?.Interaction.Cabin != null:
            {
                float steer = presentation == null ? tracked.Steering.SteerAngle :
                    presentation.MeshMotion.TruckSteerAngle(true, tracked.Steering.SteerAngle);
                float angle = C4310SteeringWheel.Rotation(steer / VehicleSteeringState.MaxSteerAngle);
                articulation = MeshArticulation.About(part.Pivot, Matrix.CreateFromAxisAngle(C4310SteeringWheel.Axis, angle));
                break;
            }
            case 6 when (uint)part.Wheel < (uint)layout.SeatCount:
            {
                VehicleSeatSpec seat = layout.Seats[part.Wheel];
                if (tracked?.Interaction?.Hatches is { } doors && (uint)part.Wheel < C4310Leaf.Count)
                {
                    if (item.Condition > 0) articulation = MeshArticulation.Hatch(shape, doors.Opening(part.Wheel), seat.Hinge);
                    break;
                }
                float opening = part.Wheel == 2 && tracked?.Spec.Geometry.Tactical.CommanderGun != false ? tracked?.Tactical.HatchFraction ?? 1 : 0;
                // Side-view boarding uses the camera-facing door, including
                // passengers assigned a seat on the other side of the cab.
                bool sideEntry = tracked?.Spec.Wheeled != null && seat.Hinge == HatchHinge.Leaf;
                bool facing = part.Pivot.Z * orientation.M33 >= 0;
                for (int other = 0; other < layout.SeatCount; other++)
                {
                    var entry = layout.Seats[other];
                    bool shared = sideEntry
                        ? facing && entry.Hinge == seat.Hinge && entry.Hatch.X == seat.Hatch.X && entry.Hatch.Y == seat.Hatch.Y
                        : entry.Hatch == seat.Hatch;
                    if (shared) opening = MathF.Max(opening, VehicleBoardingService.HatchOpening(item, other));
                }
                articulation = MeshArticulation.Hatch(shape, opening, seat.Hinge, seat.SlideTravel);
                break;
            }
            case 7 when tracked != null:
            {
                VehicleTacticalState gun = tracked.Tactical;
                articulation = MeshArticulation.MachineGun(part.Wheel == 5, layout.Tactical.MachineGunTrunnion * units, layout.Tactical.MachineGunAxis * units,
                    gun.MachineGunPitch + gun.MachineGunClimb, gun.MachineGunYaw, gun.Recoil.Fraction(RecoilStation.Commander) * VehicleRecoil.PintleStrokeMetres);
                break;
            }
            case 2 or 4:
            {
                float elevation = wreck?.GunElevation ?? presentation?.MeshMotion.GunElevation ?? 0;
                articulation = MeshArticulation.Gun(shape, elevation, VehicleRecoil.Tube(item) * units);
                break;
            }
            case 10 or 11 or 12 when (hanging >> part.Wheel & 1) != 0:
                articulation = MeshArticulation.Hanging(shape);
                break;
            case MeshArticulation.GearLeg or GearRig.WheelPart or GearRig.CarrierPart or GearRig.ShockOuterPart or GearRig.ShockInnerPart or GearRig.DoorPart or GearRig.FixedPart or GearRig.ActuatorOuterPart or GearRig.ActuatorInnerPart
                when tracked?.Rotor is { } legs && (uint)part.Wheel < (uint)legs.Spec.Gear.Length:
                articulation = GearPose(part, legs);
                break;
            case MeshArticulation.LauncherBody or MeshArticulation.LauncherRound when layout.Launcher is { } launcher:
            {
                float swing = launcher.Mount == Combat.LauncherMount.Bore
                    ? wreck?.GunElevation ?? presentation?.MeshMotion.GunElevation ?? 0
                    : (tracked?.Tactical.Launcher.Elevation ?? launcher.StowedElevation) - launcher.StowedElevation;
                articulation = MeshArticulation.Launcher(part.Pivot, swing);
                break;
            }
            case MeshArticulation.Sight:
                articulation = MeshArticulation.SightBall(part.Pivot, part.Wheel == 1, tracked?.Sensors.Sight.Yaw ?? 0f, tracked?.Sensors.Sight.Elevation ?? 0f);
                break;
            case (int)VehicleMeshPartKind.Radar:
                articulation = MeshArticulation.Radar(part.Pivot, tracked?.Sensors.Radar.Antenna ?? 0f);
                break;
            case 3 when presentation != null:
            {
                ref readonly TrackVisualMotion motion = ref presentation.MeshMotion;
                float lift = -motion.WheelOffset(part.Wheel, true) * units;
                float steerYaw = 0f;
                if (tracked?.Spec.Wheeled != null && part.Wheel == 0)
                {
                    float centerline = motion.TruckSteerAngle(true, tracked.Steering.SteerAngle);
                    float wheelbase = MathF.Max(2.2f, layout.LengthMetres * 0.512f);
                    float halfTrack = MathF.Max(0.4f, MathF.Abs(part.Pivot.Z));
                    steerYaw = MeshArticulation.AckermannWheelAngle(centerline, wheelbase, halfTrack, part.Pivot.Z > 0f);
                }
                articulation = MeshArticulation.RoadWheel(shape, motion.WheelAngleAt(part.Wheel, part.Pivot.Z > 0), lift, steerYaw);
                if (tracked?.Spec.Wheeled != null && part.Wheel >= 0 && part.Wheel < layout.RoadWheelCount)
                {
                    float radius = TruckTyreScale(item, tracked, part.Wheel);
                    articulation = Matrix.CreateTranslation(-part.Pivot) * Matrix.CreateScale(radius, radius, 1) *
                        Matrix.CreateTranslation(part.Pivot) * articulation;
                }
                break;
            }
        }
        if (turret) articulation *= MeshArticulation.Turret(layout.Gun.Mount * units, tracked?.Tactical.TurretYaw ?? 0);
        return articulation * orientation;
    }

    private static float TruckTyreScale(Item item, VostokVehicleComponent tracked, int axle)
    {
        if (tracked?.Spec.Wheeled == null) return 1f;
        VehicleModuleState modules = GameMain.NetworkMember != null && VehicleModuleChannel.TryGet(item.ID, out VehicleModuleState remote)
            ? remote : tracked.Modules;
        VehicleModuleId module = axle == 0 ? VehicleModuleId.LeftTrack : axle == 1 ? VehicleModuleId.RightTrack : VehicleModuleId.RoadWheels;
        return WheeledDynamics.TyreRadius(tracked.Spec.Wheeled, modules.Health(module));
    }

    internal static float TruckHeading(Item item, bool draw)
    {
        var tracked = item?.GetComponent<VostokVehicleComponent>();
        float fallback = tracked?.Steering.Heading ?? 0f;
        if (tracked?.Spec.Wheeled != null && item.GetComponent<VostokVehicleVisualComponent>() is { } visual)
            return visual.MeshMotion.TruckHeading(draw, fallback);
        return fallback;
    }

    // Unified 3D->2D truck socket projector matching VehicleMeshRenderer's exact draw heading,
    // pitch rotation and 200 model-units/m scale. Returns world 2D point and view-space depth (+Z towards camera).
    internal static bool TryProjectTruck3D(Item item, Vector3 localModelUnits, bool draw, out Vector2 world, out float viewZ)
    {
        world = default;
        viewZ = 0f;
        if (item?.body is not { Enabled: true }) return false;
        if (draw) item.body.UpdateDrawPosition();
        float heading = TruckHeading(item, draw);
        Vector3 rotated = Vector3.Transform(localModelUnits, Matrix.CreateRotationY(heading));
        Vector2 origin = draw ? item.body.DrawPosition : item.WorldPosition;
        (float sin, float cos) = MathF.SinCos(draw ? item.body.DrawRotation : item.body.Rotation);
        world = PicturePoint(origin, item.Scale, cos, sin, new Vector2(rotated.X, rotated.Y));
        viewZ = rotated.Z * item.Scale;
        return true;
    }

    internal static bool TryProjectTruckDir3D(Item item, Vector3 localDir, bool draw, out Vector2 worldDir, out float dirZ)
    {
        worldDir = default;
        dirZ = 0f;
        if (item?.body is not { Enabled: true }) return false;
        float heading = TruckHeading(item, draw);
        Vector3 rotated = Vector3.Transform(localDir, Matrix.CreateRotationY(heading));
        (float sin, float cos) = MathF.SinCos(draw ? item.body.DrawRotation : item.body.Rotation);
        worldDir = new Vector2(rotated.X * cos - rotated.Y * sin, rotated.X * sin + rotated.Y * cos);
        dirZ = rotated.Z;
        return true;
    }

    // Ray-AABB test in C-4310 local model units (200 units = 1 m) from a lamp socket toward the camera.
    // Prevents far-side headlights/taillights from shining through the cab, kung body, or middle wheels on 3/4 turns.
    internal static bool IsC4310PointOccluded(Item item, Vector3 localModelUnits, bool draw)
    {
        if (item?.body == null) return false;
        float heading = TruckHeading(item, draw);
        // Camera looks from +Z toward -Z in rotated mesh space. Transform +UnitZ back to local mesh space via -heading.
        (float s, float c) = MathF.SinCos(heading);
        // RotateY(h) maps (x,z) -> (x*c + z*s, -x*s + z*c); inverse maps (0,0,1) -> (-s, 0, c).
        Vector3 toCam = new(-s, 0f, c);
        // Slight bias along view ray so lamps mounted flush on the skin don't self-occlude.
        Vector3 start = localModelUnits + toCam * 18f;
        // Exact model.bovmesh hull AABBs (in model units = metres * 200), slightly inset so flush lamps remain crisp.
        return RayHitsBox(start, toCam, new Vector3(-770f, 36f, -214f), new Vector3(-364f, 472f, 214f)) || // Cab & hood
               RayHitsBox(start, toCam, new Vector3(-246f, 144f, -238f), new Vector3(744f, 536f, 238f)) || // Kung utility body
               RayHitsBox(start, toCam, new Vector3(-690f, 18f, -182f), new Vector3(676f, 138f, 182f));    // Chassis frame
    }

    private static bool RayHitsBox(Vector3 origin, Vector3 dir, Vector3 min, Vector3 max)
    {
        float tMin = 0f, tMax = 2000f;
        if (MathF.Abs(dir.X) < 1e-6f) { if (origin.X < min.X || origin.X > max.X) return false; }
        else
        {
            float inv = 1f / dir.X;
            float t1 = (min.X - origin.X) * inv, t2 = (max.X - origin.X) * inv;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = MathF.Max(tMin, t1); tMax = MathF.Min(tMax, t2);
            if (tMin > tMax) return false;
        }
        if (origin.Y < min.Y || origin.Y > max.Y) return false;
        if (MathF.Abs(dir.Z) < 1e-6f) { if (origin.Z < min.Z || origin.Z > max.Z) return false; }
        else
        {
            float inv = 1f / dir.Z;
            float t1 = (min.Z - origin.Z) * inv, t2 = (max.Z - origin.Z) * inv;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = MathF.Max(tMin, t1); tMax = MathF.Min(tMax, t2);
            if (tMin > tMax) return false;
        }
        return tMax > 0f;
    }

    internal static void TruckHubPair(Item item, in TrackVisualMotion motion, in VehicleSpec spec, int axle, bool draw,
        out Vector2 nearHub, out Vector2 farHub, out float radius)
    {
        var tracked = item.GetComponent<VostokVehicleComponent>();
        var geometry = spec.Geometry;
        float heading = motion.TruckHeading(draw, tracked?.Steering.Heading ?? 0);
        Matrix orientation = Matrix.CreateRotationY(heading);
        float units = geometry.NominalScale * .01f;
        float ratio = TruckTyreScale(item, tracked, axle);
        Vector3 near3 = default, far3 = default;
        bool hasNear = false, hasFar = false;
        radius = 0;
        bool lod = VehicleClientSettings.MeshQuality < 2;
        if (Models.TryGetValue((geometry, lod, false), out Model model) || lod && Models.TryGetValue((geometry, false, false), out model))
        {
            foreach (Part part in model.Parts)
            {
                if (part.Kind != WheelKind || part.Wheel != axle || part.Alpha < .9995f) continue;
                Vector3 p = Vector3.Transform(part.Pivot, orientation);
                float r = part.WheelRadius * ratio;
                if (r > radius) radius = r;
                if (!hasNear || p.Z > near3.Z) { near3 = p; hasNear = true; }
                if (!hasFar || p.Z < far3.Z) { far3 = p; hasFar = true; }
            }
        }
        if (!hasNear || radius <= 0f)
        {
            Vector2 pt = geometry.Wheel(axle, false) * units;
            float z = geometry.TrackGaugeMetres * .5f;
            Vector3 pPos = Vector3.Transform(new Vector3(pt, z), orientation);
            Vector3 pNeg = Vector3.Transform(new Vector3(pt, -z), orientation);
            near3 = pPos.Z >= pNeg.Z ? pPos : pNeg;
            far3 = pPos.Z >= pNeg.Z ? pNeg : pPos;
            radius = geometry.WheelRadius * units * ratio;
        }
        radius *= item.Scale / geometry.NominalScale;
        float lift = motion.WheelOffset(axle, draw);
        Vector2 origin = draw ? item.body.DrawPosition : item.WorldPosition;
        (float sin, float cos) = MathF.SinCos(draw ? item.body.DrawRotation : item.body.Rotation);
        nearHub = PicturePoint(origin, item.Scale, cos, sin, new Vector2(near3.X / units, near3.Y / units - lift));
        farHub = PicturePoint(origin, item.Scale, cos, sin, new Vector2(far3.X / units, far3.Y / units - lift));
    }

    internal static Vector2 TruckHub(Item item, in TrackVisualMotion motion, in VehicleSpec spec, int axle, bool draw, out float radius)
    {
        var tracked = item.GetComponent<VostokVehicleComponent>();
        var geometry = spec.Geometry;
        float heading = motion.TruckHeading(draw, tracked?.Steering.Heading ?? 0);
        Matrix orientation = Matrix.CreateRotationY(heading);
        float units = geometry.NominalScale * .01f;
        float ratio = TruckTyreScale(item, tracked, axle);
        Vector3 hub = default;
        radius = 0;
        bool lod = VehicleClientSettings.MeshQuality < 2;
        if (Models.TryGetValue((geometry, lod, false), out Model model) || lod && Models.TryGetValue((geometry, false, false), out model))
        {
            foreach (Part part in model.Parts)
            {
                if (part.Kind != WheelKind || part.Wheel != axle || part.Alpha < .9995f) continue;
                Vector3 p = Vector3.Transform(part.Pivot, orientation);
                float r = part.WheelRadius * ratio;
                bool nearer = p.Z > hub.Z || p.Z == hub.Z && (part.Pivot.Z >= 0) == (orientation.M33 >= 0);
                if (r > radius + .01f || r >= radius - .01f && nearer) { hub = p; radius = r; }
            }
        }
        if (radius <= 0f)
        {
            bool positiveZ = orientation.M33 >= 0;
            Vector2 point = geometry.Wheel(axle, positiveZ) * units;
            float z = geometry.TrackGaugeMetres * (positiveZ ? .5f : -.5f);
            hub = Vector3.Transform(new Vector3(point, z), orientation);
            radius = geometry.WheelRadius * units * ratio;
        }
        radius *= item.Scale / geometry.NominalScale;
        Vector2 offset = new(hub.X / units, hub.Y / units - motion.WheelOffset(axle, draw));
        Vector2 origin = draw ? item.body.DrawPosition : item.WorldPosition;
        (float sin, float cos) = MathF.SinCos(draw ? item.body.DrawRotation : item.body.Rotation);
        return PicturePoint(origin, item.Scale, cos, sin, offset);
    }

    private static Matrix GearPose(Part part, Rotorcraft.RotorcraftRuntime legs)
    {
        ref readonly var leg = ref legs.Spec.Gear[part.Wheel];
        ref readonly var state = ref legs.State.Gear.Legs[part.Wheel];
        return leg.Rig.Pose(part.Kind, state.Position, state.Stroke - leg.Strut.StaticStroke, state.WheelAngle, state.Castor);
    }

    internal static Matrix Orientation(Item item, VostokVehicleComponent tracked, VostokVehicleTurretWreckComponent wreck)
    {
        if (tracked?.Rotor is { } rotor) return Orientation(rotor, item.body.DrawRotation);
        float heading = tracked?.Steering.Heading ?? wreck?.ModelYaw ?? 0;
        if (tracked?.Spec.Wheeled != null && item.GetComponent<VostokVehicleVisualComponent>() is { } visual)
            heading = visual.MeshMotion.TruckHeading(true, heading);
        return Matrix.CreateRotationY(heading);
    }

    private static Matrix Orientation(Rotorcraft.RotorcraftRuntime rotor, float rotation)
    {
        Rotorcraft.Attitude attitude = rotor.PresentationAttitude((float)Timing.Alpha);
        return MeshArticulation.Picture(attitude.Forward, attitude.Up, attitude.Left, rotation);
    }

    private static Matrix RotorPose(Part part, Item item, VostokVehicleComponent tracked, float phase) => RotorPose(part, tracked.Rotor, Orientation(item, tracked, null), phase);

    private static Matrix RotorPose(Part part, Rotorcraft.RotorcraftRuntime rotor, Matrix orientation, float phase)
    {
        Matrix spin;
        if (part.Wheel == 1 && rotor.Spec.TailRotor is { } tail)
            spin = Matrix.CreateTranslation(-part.Pivot) * Matrix.CreateFromAxisAngle(new Vector3(-tail.Axis.X, tail.Axis.Y, tail.Axis.Z), -phase) * Matrix.CreateTranslation(part.Pivot);
        else
        {
            RotorDiscFrame current = part.Kind == MeshArticulation.RotorHub
                ? new RotorDiscFrame(rotor.Spec.Rotor.ShaftTilt, rotor.Spec.Rotor.ShaftLateral) : rotor.Spec.DiscAt(part.Wheel, in rotor.State);
            spin = MeshArticulation.RotorInFrame(part.Pivot, phase, rotor.Spec.MeshDiscAt(part.Wheel), in current);
        }
        return spin * orientation;
    }

    private const int DiscSegments = 64;

    private static void AddRotorDiscs(GraphicsDevice graphics, Model model, VehicleGeometry geometry)
    {
        var pivots = new System.Collections.Generic.Dictionary<int, Vector3>();
        foreach (Part part in model.Parts)
            if (part.Kind == MeshArticulation.RotorBlade) pivots[part.Wheel] = part.Pivot;
        foreach (var (rotor, pivot) in pivots)
        {
            float radius = geometry.Rotorcraft.RotorAt(rotor).Radius, inner = radius * .12f, innerNorm = inner / radius;
            RotorDiscFrame frame = geometry.Rotorcraft.MeshDiscAt(rotor);
            float coneSlope = rotor == 0 ? .034f : 0f;
            var vertices = new MeshVertex[DiscSegments * 6];
            Color shade = new(34, 34, 32, 255);
            Vector3 upNormal = new(-frame.Up.X, frame.Up.Y, frame.Up.Z);
            for (int i = 0; i < DiscSegments; i++)
            {
                float a0 = i * MathF.Tau / DiscSegments, a1 = (i + 1) * MathF.Tau / DiscSegments;
                Vector3 Ring(float r, float a)
                {
                    Vector3 offset = frame.Blade(a, r) + frame.Up * (coneSlope * MathF.Max(0f, r - inner));
                    return pivot + new Vector3(-offset.X, offset.Y, offset.Z);
                }
                Vector3 p0 = Ring(inner, a0), p1 = Ring(radius, a0), p2 = Ring(radius, a1), p3 = Ring(inner, a1);
                Vector2 u0 = new(innerNorm, a0), u1 = new(1f, a0), u2 = new(1f, a1), u3 = new(innerNorm, a1);
                int at = i * 6;
                vertices[at++] = new MeshVertex { Position = p0, Normal = upNormal, UV = u0, Occlusion = shade };
                vertices[at++] = new MeshVertex { Position = p1, Normal = upNormal, UV = u1, Occlusion = shade };
                vertices[at++] = new MeshVertex { Position = p2, Normal = upNormal, UV = u2, Occlusion = shade };
                vertices[at++] = new MeshVertex { Position = p0, Normal = upNormal, UV = u0, Occlusion = shade };
                vertices[at++] = new MeshVertex { Position = p2, Normal = upNormal, UV = u2, Occlusion = shade };
                vertices[at++] = new MeshVertex { Position = p3, Normal = upNormal, UV = u3, Occlusion = shade };
            }
            if (!model.Textures.TryGetValue("@solid", out Texture2D solid))
            { solid = new Texture2D(graphics, 1, 1); solid.SetData(new[] { Color.White }); model.Textures.Add("@solid", solid); }
            Part disc = new() { Kind = MeshArticulation.RotorDisc, Wheel = rotor, Pivot = pivot, Alpha = .99f, Texture = solid, VertexAlbedo = true,
                Count = vertices.Length, VertexCount = vertices.Length, IndexCount = vertices.Length };
            model.Parts.Add(disc);
            Index(graphics, model, disc, vertices);
        }
    }
}
