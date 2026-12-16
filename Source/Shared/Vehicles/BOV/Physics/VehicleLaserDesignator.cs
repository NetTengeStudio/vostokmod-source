using Barotrauma;
using Vostok.Vehicles.Combat;
using Vostok.Vehicles.Core;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleLaserDesignator
{
    private readonly Item owner;
    private readonly VehicleLaserQuery query;
    internal bool Emitting { get; private set; }

    internal VehicleLaserDesignator(Item owner)
    {this.owner=owner;query=new VehicleLaserQuery(owner,hitCharacters:true);}

    internal uint Publish(VostokVehicleComponent tracked, SignatureField field)
    {
        SightSpec equipment=tracked.Sensors.Spec.Sight;
        Emitting=false;
        if(equipment==null || !(equipment.DesignatorRange>0) || !VehicleMissileSight.Beam(owner,tracked,out GuidanceBeam beam)) return 0;
        Emitting=true;
        float scale=VehicleWorldScale.Range;
        if(!query.Measure(beam.Origin,beam.Direction,equipment.DesignatorRange*scale,out Vector2 point,out Fixture surface)) return 0;
        Submarine sub=VehicleLaserQuery.WorldFrame(surface);
        Vector2 velocity=surface.Body.GetLinearVelocityFromWorldPoint(point-(sub?.SimPosition??Vector2.Zero))+(sub?.Velocity??Vector2.Zero);
        if(!LaserDesignation.Illuminate(owner.ID,Plugin.VehicleGeneration(owner.ID),equipment.LaserCode,in beam,
            equipment.DesignatorRange*scale,point,velocity,VehicleCombatWorld.Smoke,VehicleCombatWorld.Weather,
            VehicleMissileSight.MinimumLinkTransmission,scale,out TargetSignature spot)) return 0;
        field.Add(in spot);
        return spot.Handle;
    }
}
