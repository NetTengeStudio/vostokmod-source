using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
// Calls production Make and TargetGeneration<T>; only the underlying handle/allocator is fake.
internal sealed class LogicalHandle : IDisposable {
    internal static int Count; internal static int Alloc; internal static int FailAt;
    bool closed;
    public LogicalHandle(){if(++Alloc==FailAt)throw new IOException("injected partial generation");Count++;}
    public void Dispose(){if(closed)throw new Exception("double-disposed an owned handle");closed=true;Count--;}
    internal static object Run(Assembly mod) {
        const string ns="Vostok.Rendering.LightingV2.";const BindingFlags f=BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        var plan=mod.GetType(ns+"LightingTargetPlan",true).GetMethod("Make",f);var spec=mod.GetType(ns+"LightTargetSpec",true);
        var qual=mod.GetType(ns+"LightQuality",true);var gt=mod.GetType(ns+"TargetGeneration`1",true).MakeGenericType(typeof(LogicalHandle));var ctor=gt.GetConstructors(f).Single();
        var alloc=Expression.Lambda(typeof(Func<,>).MakeGenericType(spec,typeof(LogicalHandle)),Expression.New(typeof(LogicalHandle)),Expression.Parameter(spec)).Compile();
        List<long> reserved=new();int faults=0;
        for(int i=0;i<101;i++){
            int w=93+i%8,h=125+i%5;var q=Enum.ToObject(qual,i%4);var s=(Array)plan.Invoke(null,new object[]{w,h,q,SurfaceFormat.HalfVector4});
            long bytes=0;foreach(var t in s) {
                int width=(int)spec.GetProperty("Width",f).GetValue(t),height=(int)spec.GetProperty("Height",f).GetValue(t);
                if(width<=0||width>w||height<=0||height>h)throw new Exception("stale/disproportionate target");
                bytes+=(long)spec.GetProperty("Bytes",f).GetValue(t);
            }
            reserved.Add(bytes);FailAt=i%6==0||i==100?1+i%s.Length:-1;Alloc=0;
            try{
                var gen=(IDisposable)ctor.Invoke(new object[]{s,alloc});
                if(FailAt>0||Count!=s.Length)throw new Exception("allocation fault ignored");
                gen.Dispose();gen.Dispose();
            }catch(TargetInvocationException ex)when(ex.GetBaseException() is IOException){faults++;}
            if(Count!=0)throw new Exception("incomplete retirement");
        }
        foreach(var size in new[]{(0,5),(10000,1),(8192,8192)}) {
            try{plan.Invoke(null,new object[]{size.Item1,size.Item2,Enum.ToObject(qual,3),SurfaceFormat.HalfVector4});throw new Exception("invalid dimensions/budget approved");}
            catch(TargetInvocationException ex)when(ex.InnerException is NotSupportedException){}
        }
        return new{generations=101,retired_partial_faults=faults,logical_leaked_handles=Count,plan_private_bytes_range=new[]{reserved.Min(),reserved.Max()},domain="production CPU allocator + injected fake handles; not real driver memory"};
    }
}
