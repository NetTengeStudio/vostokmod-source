#if CLIENT
using System;
using Microsoft.Xna.Framework;
using Vostok.Weather;

namespace Vostok.Rendering.LightingV2;

// An explicit optical-only worksite marker. No actor, native light, particle, movement, collision or gameplay effect.
// A caller that already owns a native/foreign lamp must NOT submit it here. No bridge to unclassified V1 flashes.
internal readonly record struct C4310WorkPulse(uint Id,double WorldX,double WorldY,double Start,double Lifetime,
    float Range,float Radius,float Height,Vector3 LinearPower);
internal sealed class C4310WorkSignals
{
    internal const int Capacity=16;
    private struct Row { internal WeatherGrid Scene; internal C4310WorkPulse P; internal bool Conflicting; internal double Until; }
    private readonly Row[] rows=new Row[Capacity];
    private WeatherGrid active;
    private bool closed;
    internal int Dropped { get; private set; }
    // Same physical seconds as LightView, not wall-clock. If full, retain the lowest stable IDs, independent of publication order.
    internal bool TryPublish(WeatherGrid scene,double now,in C4310WorkPulse p)
    {
        if(closed || scene==null || (active!=null && !ReferenceEquals(active,scene)) || p.Id==0 || !double.IsFinite(now) || !double.IsFinite(p.WorldX) || !double.IsFinite(p.WorldY) ||
            !double.IsFinite(p.Start) || p.Start>now || !double.IsFinite(p.Lifetime) || p.Lifetime is <.02 or >2 || now-p.Start>=p.Lifetime ||
            !float.IsFinite(p.Range+p.Radius+p.Height) || p.Range is <.2f or >6f || p.Radius is <.04f or >.45f || p.Height is <.04f or >2 ||
            !C4310DrawPose.Finite(p.LinearPower) || p.LinearPower.X<0 || p.LinearPower.Y<0 || p.LinearPower.Z<0 ||
            p.LinearPower.X>16 || p.LinearPower.Y>16 || p.LinearPower.Z>16 || p.LinearPower.LengthSquared()<=0) return false;
        active=scene; int slot=-1,worst=-1;
        for(int i=0;i<rows.Length;i++) {
            ref var r=ref rows[i];
            if(r.Scene==null || now>=r.Until) { if(slot<0)slot=i; continue; }
            if(r.P.Id==p.Id) {
                if(!r.Conflicting && r.P==p)return true; // repeat is idempotent, never extends the pulse
                r.Conflicting=true;r.Until=Math.Max(r.Until,p.Start+p.Lifetime);Dropped++;return false;
            }
            if(worst<0 || r.P.Id>rows[worst].P.Id)worst=i;
        }
        if(slot<0) {Dropped++;if(worst<0 || rows[worst].P.Id<p.Id)return false;slot=worst;}
        rows[slot]=new() { Scene=scene, P=p, Until=p.Start+p.Lifetime }; return true;
    }
    internal bool TryRead(int slot,in LightView view,out LightEmitter e)
    {
        e=default; ref var r=ref rows[slot]; if(!ReferenceEquals(r.Scene,view.Grid) || r.Scene==null) return false;
        var p=r.P;double age=view.Seconds-p.Start; if(age<0)return false;
        if(view.Seconds>=r.Until) {r=default;return false;}
        if(r.Conflicting || age>=p.Lifetime)return false;
        Vector2 pos=new((float)(p.WorldX-view.OriginX),(float)(p.WorldY-view.OriginY));if(!C4310DrawPose.Finite(pos))return false;
        float t=1-(float)(age/p.Lifetime);
        e=new(long.MinValue+p.Id,PracticalKind.SignalLight,OpticSide.Exterior,pos,Vector2.UnitX,p.Height,p.Range,p.Radius,-1,-1,
            C4310Photometry.BoundPower(p.LinearPower,p.Radius)*(t*t));return true;
    }
    internal void Reset(){Array.Clear(rows);active=null;Dropped=0;}
    internal void Close(){Reset();closed=true;}
}
#endif
