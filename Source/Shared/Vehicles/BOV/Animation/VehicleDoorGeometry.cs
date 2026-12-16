using System;
using System.IO;
using System.Xml.Linq;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Animation;

internal sealed class VehicleDoorGeometry
{
    internal readonly struct Route
    {
        internal readonly Vector2 LowerStep, UpperStep, UpperGrip, LowerGrip;
        internal readonly Vector2 LowerNormal, UpperNormal;
        internal readonly float DoorMinX, DoorMaxX, Ceiling;
        internal Route(XElement e)
        {
            LowerStep = Point(e.Element("LowerStep")); UpperStep = Point(e.Element("UpperStep"));
            LowerNormal = Normal(e.Element("LowerStep")); UpperNormal = Normal(e.Element("UpperStep"));
            UpperGrip = Point(e.Element("UpperGrip")); LowerGrip = Point(e.Element("LowerGrip"));
            DoorMinX = Number(e, "minX"); DoorMaxX = Number(e, "maxX"); Ceiling = Number(e, "ceiling");
            if (!(LowerStep.Y < UpperStep.Y && UpperStep.Y < LowerGrip.Y && LowerGrip.Y < UpperGrip.Y))
                throw new InvalidDataException("Door support surfaces are not ordered");
        }
        private static Vector2 Normal(XElement e)
        {
            Vector2 value = new(Number(e, "normalX"), Number(e, "normalY"));
            if (value.Y <= 0 || value.LengthSquared() < .5f) throw new InvalidDataException("Invalid step normal");
            return Vector2.Normalize(value);
        }
    }

    internal readonly Route Positive, Negative;
    internal readonly VehicleDoorAuthoring Authoring;
    private readonly float floorSlope, floorIntercept;
    private readonly float cockpitSlope, cockpitIntercept, cockpitEnd;
    private readonly float floorStart, floorEnd;
    internal VehicleDoorGeometry(XElement e)
    {
        Authoring = new VehicleDoorAuthoring(e.Element("Motion"));
        floorSlope = Number(e.Element("Floor"), "slope"); floorIntercept = Number(e.Element("Floor"), "intercept");
        cockpitSlope = Number(e.Element("CockpitFloor"), "slope"); cockpitIntercept = Number(e.Element("CockpitFloor"), "intercept");
        cockpitEnd = Number(e.Element("CockpitFloor"), "maxX");
        floorStart = Number(e.Element("CockpitFloor"), "minX"); floorEnd = Number(e.Element("Floor"), "maxX");
        XElement positive = null, negative = null;
        foreach (XElement route in e.Elements("Route"))
        {
            int side = (int)route.Attribute("side");
            if (side == 1 && positive == null) positive = route;
            else if (side == -1 && negative == null) negative = route;
            else throw new InvalidDataException("Duplicate or invalid door route");
        }
        if (positive == null || negative == null) throw new InvalidDataException("Both door sides require support geometry");
        Positive = new Route(positive); Negative = new Route(negative);
    }
    internal float Floor(float x) => x <= cockpitEnd ? cockpitSlope * x + cockpitIntercept : floorSlope * x + floorIntercept;
    internal Vector2 FloorNormal(float x) => Vector2.Normalize(new Vector2(-(x <= cockpitEnd ? cockpitSlope : floorSlope), 1));
    internal bool TrySeatedFeet(HumanoidSkeleton skeleton, in Matrix localToWorld, ref HumanoidPose pose)
    {
        pose.ExtendedHipFlexion = true;
        Vector2 origin = new(localToWorld.M41, localToWorld.M42);
        Matrix relative = localToWorld;
        relative.M41 = relative.M42 = 0;
        Matrix inverse = Matrix.Invert(relative);
        Matrix normals = Matrix.Transpose(inverse);
        HumanoidEffector leftFoot = pose.LeftFoot, rightFoot = pose.RightFoot;
        leftFoot.Target -= origin; rightFoot.Target -= origin;
        SeatedFoot(ref leftFoot, in relative, in inverse, in normals);
        SeatedFoot(ref rightFoot, in relative, in inverse, in normals);
        Vector2 waist = pose.Torso - origin + HumanoidPoseSolver.Rotate(skeleton.AnchorOnParent(HumanoidBone.Waist), pose.TorsoAngle) - HumanoidPoseSolver.Rotate(skeleton.AnchorOnChild(HumanoidBone.Waist), pose.WaistAngle);
        bool left = HumanoidSupportPlane.Project(skeleton, HumanoidBone.LeftThigh, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot,
            waist + HumanoidPoseSolver.Rotate(skeleton.AnchorOnParent(HumanoidBone.LeftThigh), pose.WaistAngle), pose.WaistAngle, ref leftFoot);
        bool right = HumanoidSupportPlane.Project(skeleton, HumanoidBone.RightThigh, HumanoidBone.RightLeg, HumanoidBone.RightFoot,
            waist + HumanoidPoseSolver.Rotate(skeleton.AnchorOnParent(HumanoidBone.RightThigh), pose.WaistAngle), pose.WaistAngle, ref rightFoot);
        left &= OnFloor(in leftFoot, in inverse); right &= OnFloor(in rightFoot, in inverse);
        if (left) { leftFoot.Target += origin; pose.LeftFoot = leftFoot; }
        if (right) { rightFoot.Target += origin; pose.RightFoot = rightFoot; }
        return left && right;
    }
    private bool OnFloor(in HumanoidEffector foot, in Matrix inverse)
    {
        Vector2 point = Vector2.Transform(foot.Target, inverse);
        return point.X >= floorStart && point.X <= floorEnd && MathF.Abs(point.Y - Floor(point.X)) <= .02f;
    }
    private void SeatedFoot(ref HumanoidEffector foot, in Matrix transform, in Matrix inverse, in Matrix normals)
    {
        Vector2 local = Vector2.Transform(foot.Target, inverse);
        if (!float.IsFinite(local.X) || !float.IsFinite(local.Y) || local.X < floorStart || local.X > floorEnd) return;
        local.Y = Floor(local.X);
        foot.Target = Vector2.Transform(local, transform);
        foot.SurfaceNormal = Vector2.Normalize(Vector2.TransformNormal(FloorNormal(local.X), normals));
        foot.Angle = MathF.Atan2(-foot.SurfaceNormal.X, foot.SurfaceNormal.Y);
    }
    private static float Number(XElement e, string key)
    {
        if (e?.Attribute(key) is not { } a || !float.TryParse(a.Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float value) || !float.IsFinite(value))
            throw new InvalidDataException("Invalid door geometry: " + key);
        return value;
    }
    private static Vector2 Point(XElement e) => new(Number(e, "x"), Number(e, "y"));
}
