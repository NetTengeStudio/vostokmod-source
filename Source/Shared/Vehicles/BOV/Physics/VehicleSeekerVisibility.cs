using System;
using Barotrauma;
using Vostok.Vehicles.Combat;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles.Physics;

internal sealed class VehicleSeekerVisibility : ISeekerVisibility
{
    private const int Capacity=4;
    private struct Observation
    {
        internal uint Handle;
        internal ulong Generation;
        internal float Time;
        internal bool Visible,Known;
    }
    private readonly VehicleLaserQuery query;
    private readonly Observation[] observations=new Observation[Capacity];
    private int next;
    private float time;

    internal VehicleSeekerVisibility(Item projectile)=>query=new VehicleLaserQuery(projectile,hitCharacters:true);
    internal void Step(float dt)=>time+=dt;

    public bool Visible(uint handle,ulong generation,Vector2 from,Vector2 point)
    {
        int slot=-1;
        for(int i=0;i<Capacity;i++)
            if(observations[i].Known && observations[i].Handle==handle && observations[i].Generation==generation)
            {slot=i;break;}
        if(slot<0) {slot=next;next=(next+1)%Capacity;observations[slot]=new Observation{Handle=handle,Generation=generation};}
        ref Observation observation=ref observations[slot];
        if(observation.Known && time-observation.Time<VehicleMissileSight.VisibilitySeconds) return observation.Visible;
        observation.Time=time;observation.Known=true;
        Vector2 line=point-from;float length=line.Length();
        observation.Visible=length>.0001f && (!query.Measure(from,line/length,length,out Vector2 hit,out _) || Vector2.DistanceSquared(hit,point)<.0001f);
        return observation.Visible;
    }
}
