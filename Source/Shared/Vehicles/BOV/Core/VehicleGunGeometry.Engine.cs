using System;
using Barotrauma;
using Vostok.Vehicles.Physics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Core;

internal sealed partial class VehicleGunGeometry
{
    internal Vector2 WorldMountPivot(Item item, bool submarineLocal = false)
    {
        var tracked = item.GetComponent<VostokVehicleComponent>();
        Vector3 point=ModelPoint(Trunnion,tracked?.Tactical.TurretYaw??0,0);
        return WorldPoint(item,tracked,point,submarineLocal);
    }
    internal Vector2 BarrelDirection(Item item, float elevation)
    {
        Vector3 axis=WorldDirection(item,elevation);
        Vector2 projected=new(axis.X,axis.Y);
        float lengthSquared=projected.LengthSquared();
        return lengthSquared>1e-8f ? projected/MathF.Sqrt(lengthSquared) : Vector2.Zero;
    }
    internal Vector2 MuzzleWorld(Item item, float elevation, bool submarineLocal = false)
    {
        var tracked=item.GetComponent<VostokVehicleComponent>();
        return WorldPoint(item,tracked,ModelMuzzle(tracked?.Tactical.TurretYaw??0,elevation,MuzzleDistance,0),submarineLocal);
    }

    internal Vector3 WorldDirection(Item item,float elevation)
    {
        var tracked=item.GetComponent<VostokVehicleComponent>();
        Rotorcraft.Attitude attitude=tracked != null ? VehicleSensorFrames.Hull(item,tracked)
            : Rotorcraft.Attitude.Planar(item.body.Rotation,item.body.Dir<0 ? MathF.PI : 0);
        return attitude.ToWorld(BodyDirection(tracked?.Tactical.TurretYaw??0,elevation));
    }

    internal Vector2 WorldPoint(Item item,VostokVehicleComponent tracked,Vector3 modelPoint,bool submarineLocal=false)
    {
        Vector3 projected=VehiclePoseSockets.Transform(item,modelPoint,false);
        Vector2 world=VehiclePoseSockets.World(item,projected);
        return submarineLocal ? world-(item.Submarine?.Position??Vector2.Zero) : world;
    }

    internal Vector2 AutomaticMuzzle(Item item,VehicleAutomaticSpec spec,float elevation,ushort sequence=0)
    {
        var tracked=item.GetComponent<VostokVehicleComponent>();
        Vector3 point=spec.MuzzleOffsets.Length==0 ? Trunnion+new Vector3(-spec.MuzzleRun(this),-spec.MuzzleDrop,0)
            : Trunnion+spec.MuzzleOffsets[sequence%spec.MuzzleOffsets.Length];
        return WorldPoint(item,tracked,ModelPoint(point,tracked?.Tactical.TurretYaw??0,elevation));
    }
    internal float ElevationToTarget(Item item, Vector2 target)
    {
        Vector2 local = Vector2.Transform(target - WorldMountPivot(item), Matrix.CreateRotationZ(-item.body.Rotation));
        return ClampElevation(MathF.Atan2(local.Y, MathF.Abs(local.X)));
    }
}
