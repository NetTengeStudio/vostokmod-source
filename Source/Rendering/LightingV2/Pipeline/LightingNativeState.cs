#if CLIENT
using System;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering.LightingV2;

// Narrow, cached accessors for the pinned fork's missing state/serialization queries. Do
// NOT broaden the plugin's assembly-wide runtime access or publicize these framework types.
// On an unfamiliar fork construction fails in cold preflight. No boxing/method lookup per draw.
internal static class LightingNativeState
{
    const BindingFlags Flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static readonly Type Device=typeof(GraphicsDevice);
    static MemberInfo Find(Type type,string name)=>(MemberInfo)type.GetField(name,Flags)??type.GetProperty(name,Flags)??throw new MissingMemberException(type.FullName,name);
    static Type ValueType(MemberInfo m)=>m is FieldInfo f?f.FieldType:((PropertyInfo)m).PropertyType;
    static Func<T,V> Read<T,V>(Type type,string name){
        var arg=Expression.Parameter(typeof(T));var m=Expression.MakeMemberAccess(Expression.Convert(arg,type),Find(type,name));
        return Expression.Lambda<Func<T,V>>(Expression.Convert(m,typeof(V)),arg).Compile();
    }
    static Action<T,V> Write<T,V>(Type type,string name){
        var arg=Expression.Parameter(typeof(T));var val=Expression.Parameter(typeof(V));var m=Expression.MakeMemberAccess(Expression.Convert(arg,type),Find(type,name));
        return Expression.Lambda<Action<T,V>>(Expression.Assign(m,Expression.Convert(val,m.Type)),arg,val).Compile();
    }
    static Func<object,int,V> ReadSlot<V>(Type type,string name){
        var a=Expression.Parameter(typeof(object));var i=Expression.Parameter(typeof(int));
        var m=type.GetMethod(name,Flags,null,new[]{typeof(int)},null)??throw new MissingMethodException(type.FullName,name);
        return Expression.Lambda<Func<object,int,V>>(Expression.Convert(Expression.Call(Expression.Convert(a,type),m,i),typeof(V)),a,i).Compile();
    }
    static Action<object,int,object> WriteSlot(Type type){
        var a=Expression.Parameter(typeof(object));var i=Expression.Parameter(typeof(int));var v=Expression.Parameter(typeof(object));
        var m=type.GetProperty("Item",Flags)?.GetSetMethod(true)??throw new MissingMemberException(type.FullName,"Item.set");
        var valType=m.GetParameters()[1].ParameterType;
        return Expression.Lambda<Action<object,int,object>>(Expression.Call(Expression.Convert(a,type),m,i,Expression.Convert(v,valType)),a,i,v).Compile();
    }
    internal static Func<V> ReadStatic<V>(Type type,string name)=>Expression.Lambda<Func<V>>(Expression.Convert(Expression.MakeMemberAccess(null,Find(type,name)),typeof(V))).Compile();

    internal static readonly Func<GraphicsDevice,object> Streams=Read<GraphicsDevice,object>(Device,"_vertexBuffers"),
        VertexCB=Read<GraphicsDevice,object>(Device,"_vertexConstantBuffers"),PixelCB=Read<GraphicsDevice,object>(Device,"_pixelConstantBuffers"),
        VS=Read<GraphicsDevice,object>(Device,"VertexShader"),PS=Read<GraphicsDevice,object>(Device,"PixelShader");
    internal static readonly Action<GraphicsDevice,object> SetVS=Write<GraphicsDevice,object>(Device,"VertexShader"),SetPS=Write<GraphicsDevice,object>(Device,"PixelShader");
    internal static readonly Func<object,int> StreamCount=Read<object,int>(ValueType(Find(Device,"_vertexBuffers")),"Count");
    internal static readonly Func<object,int,VertexBufferBinding> Stream=ReadSlot<VertexBufferBinding>(ValueType(Find(Device,"_vertexBuffers")),"Get");
    internal static readonly Func<object,int,object> CBuffer=ReadSlot<object>(ValueType(Find(Device,"_vertexConstantBuffers")),"get_Item");
    internal static readonly Action<object,int,object> SetCBuffer=WriteSlot(ValueType(Find(Device,"_vertexConstantBuffers")));
    internal static readonly Func<GraphicsDevice,int> PsSlots=Read<GraphicsDevice,int>(Device,"MaxTextureSlots"),VsSlots=Read<GraphicsDevice,int>(Device,"MaxVertexTextureSlots");
    internal static readonly Func<SpriteBatch,bool> BatchActive=Read<SpriteBatch,bool>(typeof(SpriteBatch),"_beginCalled");
    internal static readonly Func<SpriteBatch,SpriteSortMode> BatchMode=Read<SpriteBatch,SpriteSortMode>(typeof(SpriteBatch),"_sortMode");
    internal static readonly Func<EffectParameter,ulong> Key=Read<EffectParameter,ulong>(typeof(EffectParameter),"StateKey");
    internal static readonly Func<EffectParameter,object> Data=Read<EffectParameter,object>(typeof(EffectParameter),"Data");
    internal static readonly Func<ulong> NextKey=ReadStatic<ulong>(typeof(EffectParameter),"NextStateKey");
    internal static readonly Func<int> Profile=ReadStatic<int>(typeof(Effect).Assembly.GetType("Microsoft.Xna.Framework.Graphics.Shader",true),"Profile");
}
#endif
