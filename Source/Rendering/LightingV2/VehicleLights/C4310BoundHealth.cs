#if CLIENT
using System;
using System.Reflection;
using Barotrauma;
using Vostok.Vehicles;
using Vostok.Vehicles.Physics;

namespace Vostok.Rendering.LightingV2;

// VehicleModuleChannel.TryGet is NOT an observational getter: it can attach a deferred packet to an
// entity and call Decals.ObserveHealth. Only on the exact known CLIENT layout read an already-bound
// sample. No patch, invoke, dynamic dispatch to game code, packet construction or cache writes.
// Array lengths are rechecked (the channel may resize them). Unknown layout => unknown electrical health.
// This fixed adapter is separate from stage discovery: LightingParts is compiled and linked normally.
internal sealed class C4310BoundHealth
{
    private static FieldInfo Field<T>(string name)
    {
        FieldInfo f=typeof(VehicleModuleChannel).GetField(name,BindingFlags.DeclaredOnly|BindingFlags.Static|BindingFlags.NonPublic);
        return f!=null && f.FieldType==typeof(T) ? f : null;
    }
    private readonly FieldInfo ids=Field<ushort[]>("ItemIds"), bound=Field<Item[]>("SeenItems"),
        applied=Field<bool[]>("HasRevision"), snapshots=Field<VehicleModuleState[]>("States");
    internal bool TryRead(Item item,out float health)
    {
        health=0;
        if(item==null || ids==null || bound==null || applied==null || snapshots==null)return false;
        if(ids.GetValue(null) is not ushort[] ownerIds || bound.GetValue(null) is not Item[] owners ||
            applied.GetValue(null) is not bool[] ok || snapshots.GetValue(null) is not VehicleModuleState[] states) return false;
        int n=ownerIds.Length; if(owners.Length!=n || ok.Length!=n || states.Length!=n)return false;
        for(int i=0;i<n;i++) if(ownerIds[i]==item.ID && ok[i] && ReferenceEquals(owners[i],item) && states[i]!=null) {
            health=states[i].Health(VehicleModuleId.Electrical); return float.IsFinite(health) && health is >=0 and <=1;
        }
        return false;
    }
}
#endif
