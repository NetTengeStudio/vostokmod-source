using System;
using System.IO;
using System.Xml.Linq;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal sealed class GearRig
{
    internal const int WheelPart = (int)VehicleMeshPartKind.GearWheel, CarrierPart = (int)VehicleMeshPartKind.GearCarrier, ShockOuterPart = (int)VehicleMeshPartKind.GearShockOuter, ShockInnerPart = (int)VehicleMeshPartKind.GearShockInner, DoorPart = (int)VehicleMeshPartKind.GearDoor, FixedPart = (int)VehicleMeshPartKind.GearFixed, ActuatorOuterPart = (int)VehicleMeshPartKind.GearActuatorOuter, ActuatorInnerPart = (int)VehicleMeshPartKind.GearActuatorInner;
    internal readonly Vector3 Wheel, StowedWheel, Hinge, ArmPivot, ShockRoot, ShockJoint, DoorHinge, DoorAxis, ActuatorRoot, ActuatorJoint;
    internal readonly float RetractAngle, DoorAngle, RadiusSquared, ArmXSign, RestAngle;
    internal readonly bool Prismatic;
    internal readonly Vector3 StrokeAxis;
    private readonly bool actuator;

    internal GearRig(XElement leg)
    {
        XElement e = VehicleModelData.Child(leg, "Rig");
        Prismatic = (string)e.Attribute("motion") switch
        {
            null or "swingarm" => false,
            "prismatic" => true,
            _ => throw new InvalidDataException("Unknown landing gear suspension motion")
        };
        Wheel = new(-VehicleModelData.Number(leg,"x"),VehicleModelData.Number(leg,"y"),VehicleModelData.Number(leg,"z"));
        Hinge = new(-VehicleModelData.Number(leg,"hingeX"),VehicleModelData.Number(leg,"hingeY"),VehicleModelData.Number(leg,"hingeZ"));
        RetractAngle=VehicleModelData.Number(leg,"retractDegrees",-180f,180f)*MathF.PI/180f;
        ShockRoot=Point(e,"shockRoot"); ShockJoint=Point(e,"shockJoint");
        StrokeAxis = Prismatic ? Point(e,"strokeAxis") : Vector3.UnitY;
        if (!float.IsFinite(StrokeAxis.LengthSquared()) || MathF.Abs(StrokeAxis.LengthSquared() - 1) > .002f || StrokeAxis.Y <= .1f)
            throw new InvalidDataException("Landing gear stroke axis must be a unit vector toward compression");
        ArmPivot = Prismatic ? ShockJoint : Point(e,"armPivot");
        StowedWheel = Prismatic && RetractAngle == 0 ? Wheel : Point(e,"stowedWheel");
        actuator = e.Attribute("actuatorRootX") != null;
        if(RetractAngle!=0 && !actuator) throw new InvalidDataException("Retractable gear needs a measured deployment actuator");
        if (actuator)
        {
            ActuatorRoot=Point(e,"actuatorRoot");ActuatorJoint=Point(e,"actuatorJoint");
            if (Vector3.DistanceSquared(ActuatorRoot,ActuatorJoint)<.0001f)
                throw new InvalidDataException("Degenerate landing gear actuator");
        }
        if (e.Attribute("doorDegrees") != null)
        {
            DoorAngle=VehicleModelData.Number(e,"doorDegrees",-180f,180f)*MathF.PI/180f;
            DoorHinge=Point(e,"doorHinge");DoorAxis=Point(e,"doorAxis");
            float axisLength = DoorAxis.LengthSquared();
            if (!(axisLength > 1e-6f)) throw new InvalidDataException("Degenerate landing gear door axis");
            DoorAxis /= MathF.Sqrt(axisLength);
        }
        else DoorAxis=Vector3.UnitY;
        Vector3 stowed = Vector3.Transform(Wheel, MeshArticulation.About(Hinge, Matrix.CreateRotationZ(RetractAngle)));
        if (Vector3.DistanceSquared(stowed, StowedWheel) > .003f * .003f) throw new InvalidDataException("Landing gear retraction differs from its measured stowage");
        Vector3 arm=Wheel-ArmPivot;RadiusSquared=arm.X*arm.X+arm.Y*arm.Y;ArmXSign=MathF.Sign(arm.X);RestAngle=MathF.Atan2(arm.Y,arm.X);
        if ((!Prismatic && (!(RadiusSquared>.0025f) || ArmXSign==0f)) || !float.IsFinite(DoorAxis.X) || Vector3.DistanceSquared(ShockRoot,ShockJoint)<.0001f)
            throw new InvalidDataException("Degenerate landing gear linkage");
    }

    private static Vector3 Point(XElement e,string prefix)=>new(VehicleModelData.Number(e,prefix+"X",-20f,20f),VehicleModelData.Number(e,prefix+"Y",-10f,10f),VehicleModelData.Number(e,prefix+"Z",-10f,10f));

    internal float SuspensionAngle(float displacement)
    {
        if (Prismatic) return 0;
        float y=Wheel.Y-ArmPivot.Y+displacement;
        float x=ArmXSign*MathF.Sqrt(MathF.Max(.000001f,RadiusSquared-y*y));
        return MathHelper.WrapAngle(MathF.Atan2(y,x)-RestAngle);
    }

    internal Vector3 WheelAt(float displacement)
    {
        if (Prismatic) return Wheel + StrokeAxis * displacement;
        float y=Wheel.Y-ArmPivot.Y+displacement;
        float x=ArmXSign*MathF.Sqrt(MathF.Max(.000001f,RadiusSquared-y*y));
        return new Vector3(ArmPivot.X+x,ArmPivot.Y+y,Wheel.Z);
    }

    internal bool Fits(float from,float to)
    {
        if (Prismatic)
            return float.IsFinite(from) && float.IsFinite(to) && Vector3.Dot(ShockRoot-ShockJoint,StrokeAxis)-MathF.Max(from,to)>.005f;
        float y0=Wheel.Y-ArmPivot.Y+from,y1=Wheel.Y-ArmPivot.Y+to;
        return MathF.Max(y0*y0,y1*y1)<RadiusSquared*.99f;
    }

    internal Matrix Pose(int kind,float extension,float displacement,float spin=0f,float castor=0f)
    {
        Matrix retract=MeshArticulation.About(Hinge,Matrix.CreateRotationZ(RetractAngle*(1f-Math.Clamp(extension,0f,1f))));
        Matrix carrier=Prismatic ? Matrix.CreateTranslation(StrokeAxis*displacement) : MeshArticulation.About(ArmPivot,Matrix.CreateRotationZ(SuspensionAngle(displacement)));
        if(kind==WheelPart) return MeshArticulation.About(Wheel,Matrix.CreateRotationZ(spin)*Matrix.CreateRotationY(-castor))*carrier*retract;
        if(kind==CarrierPart) return carrier*retract;
        if(kind==DoorPart) return MeshArticulation.About(DoorHinge,Matrix.CreateFromAxisAngle(DoorAxis,DoorAngle*(1f-Math.Clamp(extension,0f,1f))));
        if(kind==FixedPart) return Matrix.Identity;
        if(kind is ShockOuterPart or ShockInnerPart)
        {
            Vector3 joint=Vector3.Transform(ShockJoint,carrier);
            Vector3 before=ShockJoint-ShockRoot,after=joint-ShockRoot;
            Matrix turn=MeshArticulation.About(ShockRoot,FromTo(before,after));
            if(kind==ShockInnerPart) turn*=Matrix.CreateTranslation(joint-Vector3.Transform(ShockJoint,turn));
            return turn*retract;
        }
        if(kind is ActuatorOuterPart or ActuatorInnerPart)
        {
            if (!actuator) return Matrix.Identity;
            Vector3 joint=Vector3.Transform(ActuatorJoint,retract);
            Matrix turn=MeshArticulation.About(ActuatorRoot,FromTo(ActuatorJoint-ActuatorRoot,joint-ActuatorRoot));
            if(kind==ActuatorInnerPart) turn*=Matrix.CreateTranslation(joint-Vector3.Transform(ActuatorJoint,turn));
            return turn;
        }
        return retract;
    }

    internal Vector3 StrokeTangent(float displacement)
    {
        if (Prismatic) return StrokeAxis;
        Vector3 arm=WheelAt(displacement)-ArmPivot;
        return new Vector3(-arm.Y/arm.X,1,0);
    }

    private static Matrix FromTo(Vector3 from,Vector3 to)
    {
        from=Vector3.Normalize(from);to=Vector3.Normalize(to);float dot=Math.Clamp(Vector3.Dot(from,to),-1f,1f);
        if(dot>1f-1e-6f)return Matrix.Identity;
        Vector3 axis=Vector3.Cross(from,to);
        if(axis.LengthSquared()<1e-8f)axis=Vector3.Cross(from,MathF.Abs(from.Y)<.9f?Vector3.UnitY:Vector3.UnitX);
        return Matrix.CreateFromAxisAngle(Vector3.Normalize(axis),MathF.Acos(dot));
    }
}
