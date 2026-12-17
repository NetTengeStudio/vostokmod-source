#if CLIENT
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Xna.Framework.Graphics;

namespace Vostok.Rendering.LightingV2;

// Introspect the *loaded fork's v8 shader records* once, not HLSL filenames or guessed
// OS profiles. No reflective Invoke/GetValue on the draw path. Fail closed on ABI drift.
internal sealed class LightingEffectSchema
{
    internal readonly record struct Slot(EffectParameter Parameter,int Index,string Policy);
    internal sealed class Pass
    {
        internal EffectTechnique Technique;
        internal Slot[] Slots;
        internal EffectParameter[] Values;
        internal SamplerState[] Observed;
        internal bool Geometry;
        internal void Apply(Effect fx, GraphicsDevice g, BlendState blend, ulong firstKey)
        {
            for(int i=0;i<Slots.Length;i++){
                var p=Slots[i].Parameter;
                if(LightingNativeState.Key(p)<firstKey || LightingNativeState.Data(p) is not Texture2D {IsDisposed:false,LevelCount:1} t ||
                   t is RenderTarget2D {IsContentLost:true} || !ReferenceEquals(t.GraphicsDevice,g) || GraphicsPass.IsCurrentTarget(g,t))
                    throw new InvalidOperationException("V2 absent, stale, mipped or aliased "+p.Name);
            }
            for(int i=0;i<Values.Length;i++){
                var p=Values[i];
                if(LightingNativeState.Key(p)<firstKey || LightingNativeState.Data(p) is not float[] a || a.Length<p.ColumnCount*p.RowCount) throw Bad(p.Name);
                for(int j=0;j<a.Length;j++) if(!float.IsFinite(a[j])) throw Bad(p.Name);
            }
            fx.CurrentTechnique=Technique;
            g.BlendState=blend; g.RasterizerState=RasterizerState.CullNone; g.DepthStencilState=DepthStencilState.None;
            Technique.Passes[0].Apply();
            // The effect can overwrite requested sampler states; check effective, post-Apply slots.
            for(int i=0;i<Slots.Length;i++){
                ref readonly var s=ref Slots[i];
                var actual=g.SamplerStates[s.Index];
                if(!ReferenceEquals(g.Textures[s.Index],LightingNativeState.Data(s.Parameter)) || !Filter(actual,s.Policy)) throw Bad(s.Parameter.Name);
                Observed[i]=actual;
            }
            if(!ReferenceEquals(g.BlendState,blend)) throw Bad("pass overrides blend");
        }
    }

    static readonly BindingFlags Flags=BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    // PlatformProfile belongs to the actual compiled MonoGame backend, not the OS.
    internal static int BackendId()=>LightingNativeState.Profile();
    readonly Dictionary<string,Pass> passes=new(StringComparer.Ordinal);
    internal Pass this[string tech]=>passes[tech];
    internal IEnumerable<Pass> All=>passes.Values; // cold preflight only
    internal LightingEffectSchema(Effect effect,FxV2 id)
    {
        foreach(var p in LightingShaderAbi.Passes) if(p.Fx==id) Add(LightingExtraBindings.Extend(p));
        foreach(var p in LightingExtraBindings.PrivatePasses) if(p.Fx==id) Add(p);
        if(effect.Techniques.Count!=passes.Count) throw Bad("undeclared techniques "+id);
        void Add(PassAbi abi)=>passes.Add(abi.Technique,Read(effect,abi));
    }

    static InvalidDataException Bad(string x)=>new("MGFX v8 ABI mismatch: "+x);
    static object Field(object o,string name)=>o.GetType().GetField(name,Flags)?.GetValue(o);
    static object Property(object o,string name)=>o.GetType().GetProperty(name,Flags)?.GetValue(o);
    static Array Items(object o,string p)=>(Array)(Property(o,p)??throw Bad(p));
    static string[] Words(string v)=>v.Split(' ',StringSplitOptions.RemoveEmptyEntries);
    static bool Filter(SamplerState s,string policy)=>s!=null && s.AddressU==(policy=="PW"?TextureAddressMode.Wrap:TextureAddressMode.Clamp) &&
        s.AddressV==TextureAddressMode.Clamp && (policy=="LC" ? s.Filter is TextureFilter.Linear or TextureFilter.LinearMipPoint :
                                                       s.Filter is TextureFilter.Point or TextureFilter.PointMipLinear);
    static object Sh(EffectPass p,bool vert)=>Field(p,vert?"_vertexShader":"_pixelShader")??throw Bad("missing compiled shader");
    static bool Shape(EffectParameter p,char c)
    {
        if(p==null || p.ParameterType!=EffectParameterType.Single || p.Elements.Count!=0 || p.StructureMembers.Count!=0) return false;
        if(c=='M') return p.ParameterClass==EffectParameterClass.Matrix && p.RowCount==4 && p.ColumnCount==4;
        return p.RowCount==1 && p.ColumnCount==c-'0' && p.ParameterClass==(c=='1'?EffectParameterClass.Scalar:EffectParameterClass.Vector);
    }
    static bool Bound(Effect fx,object ps,EffectParameter expected,int slot,string policy)
    {
        foreach(var s in Items(ps,"Samplers")){
            if((int)Field(s,"textureSlot")!=slot || (int)Field(s,"samplerSlot")!=slot) continue;
            if(Convert.ToInt32(Field(s,"type"))!=0 || !ReferenceEquals(fx.Parameters[(int)Field(s,"parameter")],expected) ||
               !Filter(Field(s,"state") as SamplerState,policy)) return false;
            return true;
        }
        return false;
    }
    static HashSet<string> UsedConstants(Effect fx,object shader)
    {
        var result=new HashSet<string>(StringComparer.Ordinal);
        var buffers=Items(fx,"ConstantBuffers");
        foreach(int ci in Items(shader,"CBuffers")){
            object cb=buffers.GetValue(ci);
            foreach(int pi in (int[])(Field(cb,"_parameters")??throw Bad("constant buffer offsets"))) result.Add(fx.Parameters[pi].Name);
        }
        if(BackendId()==1){
            // DX constant buffers can contain *declared but unused* fields. Use RDEF's
            // D3D_SVF_USED flags, not the presence of a global EffectParameter.
            var reflected=Dx.Used((byte[])(Field(shader,"_shaderBytecode")??throw Bad("DXBC")));
            if(!result.IsSupersetOf(reflected)) throw Bad("unbound constant buffer");
            result.IntersectWith(reflected);
        }
        return result;
    }
    static void CheckLayout(object vs)
    {
        if(BackendId()==1) { Dx.Input((byte[])(Field(vs,"_shaderBytecode")??throw Bad("DXBC"))); return; }
        var a=Items(vs,"Attributes"); bool pos=false,uv=false;
        foreach(var v in a){
            if((int)Field(v,"index")!=0) throw Bad("vertex semantic index");
            switch((VertexElementUsage)Field(v,"usage")){
                case VertexElementUsage.Position: pos=true;break;
                case VertexElementUsage.TextureCoordinate: uv=true;break;
                default:throw Bad("unexpected vertex semantic");
            }
        }
        if(a.Length!=2 || !pos||!uv) throw Bad("P3/T2");
    }
    static Pass Read(Effect fx,PassAbi abi)
    {
        var t=fx.Techniques[abi.Technique]??throw Bad(abi.Technique);
        if(t.Passes.Count!=1 || abi.Layout is not ("F" or "G")) throw Bad(abi.Technique);
        var p=t.Passes[0]; var vs=Sh(p,true);var ps=Sh(p,false);
        if(Field(p,"_blendState")!=null || Field(p,"_depthStencilState")!=null || Field(p,"_rasterizerState")!=null ||
           Items(vs,"Samplers").Length!=0) throw Bad("undeclared state/VS fetch "+abi.Technique);
        CheckLayout(vs);
        if(BackendId()==1) Dx.Output((byte[])(Field(ps,"_shaderBytecode")??throw Bad("DXBC output")));
        else {
            // v8's GL fork stores the MojoShader-generated GLSL. Single colour output
            // only, no fragment depth or dynamic/multiple draw-buffer destinations.
            string src=Field(ps,"_glslCode") as string??throw Bad("GL pixel shader data");
            bool named=src.Contains("gl_FragColor",StringComparison.Ordinal);
            if(src.Contains("gl_FragDepth",StringComparison.Ordinal))throw Bad("GL depth output");
            foreach(Match mr in Regex.Matches(src,@"gl_FragData\s*\[([^\]]*)\]")){
                if(mr.Groups[1].Value.Trim()!="0")throw Bad("GL MRT output");named=true;
            }
            if(!named)throw Bad("unidentified GL output");
        }
        var specs=Words(abi.Textures);var slots=new Slot[specs.Length];
        if(Items(ps,"Samplers").Length!=slots.Length) throw Bad("sampler count "+abi.Technique);
        int bits=0;
        for(int i=0;i<slots.Length;i++){
            var s=specs[i].Split('@',':'); int slot=int.Parse(s[1],System.Globalization.CultureInfo.InvariantCulture);
            var param=fx.Parameters[s[0]];
            if((uint)slot>=16 || (bits&(1<<slot))!=0 || param==null || param.ParameterClass!=EffectParameterClass.Object ||
               param.ParameterType is not (EffectParameterType.Texture or EffectParameterType.Texture2D) || !Bound(fx,ps,param,slot,s[2])) throw Bad(specs[i]);
            bits|=1<<slot;slots[i]=new(param,slot,s[2]);
        }
        var used=UsedConstants(fx,vs); used.UnionWith(UsedConstants(fx,ps));
        specs=Words(abi.Values);var values=new EffectParameter[specs.Length];
        for(int i=0;i<specs.Length;i++){
            var s=specs[i].Split(':');var param=fx.Parameters[s[0]];
            if(!Shape(param,s[1][0]) || !used.Remove(s[0])) throw Bad(abi.Technique+"."+s[0]);
            values[i]=param;
        }
        if(used.Count!=0) throw Bad("undeclared live uniforms "+abi.Technique+": "+string.Join(",",used));
        return new(){Technique=t,Slots=slots,Values=values,Observed=new SamplerState[slots.Length],Geometry=abi.Layout=="G"};
    }
    internal static bool FlakeExtension(Effect weather)
    {
        try {
            var t=weather?.Techniques["ApertureFlakes"]; if(t?.Passes.Count!=1)return false;
            var ps=Sh(t.Passes[0],false);var p=weather.Parameters["V2CabTexture"];
            var sky=weather.Parameters["SceneLighting"];
            static bool TextureValue(EffectParameter v)=>v?.ParameterClass==EffectParameterClass.Object && v.ParameterType is EffectParameterType.Texture or EffectParameterType.Texture2D;
            return TextureValue(p) && TextureValue(sky) && Bound(weather,ps,sky,2,"LC") && Bound(weather,ps,p,6,"PC") &&
                Shape(weather.Parameters["V2FlakeMode"],'1') && UsedConstants(weather,ps).Contains("V2FlakeMode");
        } catch(Exception e) when(e is not(OutOfMemoryException or StackOverflowException or AccessViolationException)){return false;}
    }

    // Checked little-endian SM4 DXBC (ISGN/RDEF), no d3dcompiler dependency or OS guess.
    static class Dx
    {
        static int U(ReadOnlySpan<byte> b,int i)=>BinaryPrimitives.ReadInt32LittleEndian(b.Slice(i,4));
        static ReadOnlySpan<byte> Chunk(byte[] b,string four,bool optional=false)
        {
            if(b.Length<32 || U(b,0)!=0x43425844 || U(b,24)!=b.Length)throw Bad("DXBC header");
            int n=U(b,28);if(n<1||n>(b.Length-32)/4)throw Bad("DXBC table");
            int tag=U(Encoding.ASCII.GetBytes(four),0);
            for(int i=0;i<n;i++){int at=U(b,32+4*i); if(U(b,at)==tag)return b.AsSpan(at+8,U(b,at+4));}
            if(optional)return default;
            throw Bad(four);
        }
        static string Name(ReadOnlySpan<byte>b,int i){var s=b[i..];int n=s.IndexOf((byte)0);if(n<1)throw Bad("DXBC name");return Encoding.ASCII.GetString(s[..n]);}
        internal static void Input(byte[] b){
            var s=Chunk(b,"ISGN");int n=U(s,0);if(n!=2)throw Bad("ISGN.count");
            bool p=false,t=false;
            for(int j=0;j<n;j++){int i=8+j*24;string name=Name(s,U(s,i));
                if(U(s,i+4)!=0 || U(s,i+12)!=3)throw Bad("ISGN semantic/type");
                p|=name.Equals("POSITION",StringComparison.OrdinalIgnoreCase) && s[i+20]==7;
                t|=name.Equals("TEXCOORD",StringComparison.OrdinalIgnoreCase) && s[i+20]==3;
            }
            if(!p||!t)throw Bad("ISGN P3/T2");
        }
        internal static void Output(byte[] b){
            var s=Chunk(b,"OSGN");
            string name=Name(s,U(s,8));
            if(U(s,0)!=1 || U(s,12)!=0 || U(s,20)!=3 || U(s,24)!=0 || s[28]!=15 ||
               (!name.Equals("SV_Target",StringComparison.OrdinalIgnoreCase)&&!name.Equals("COLOR",StringComparison.OrdinalIgnoreCase)))throw Bad("single RGBA SV_Target0");
        }
        internal static HashSet<string> Used(byte[] b){
            var s=Chunk(b,"RDEF");var set=new HashSet<string>(StringComparer.Ordinal);
            int n=U(s,0), offset=U(s,4),major=(U(s,16)>>8)&255;
            if(n<0||n>16 || major!=4)throw Bad("SM4 RDEF");
            for(int j=0;j<n;j++){
                int at=checked(offset+j*24), vars=U(s,at+4),start=U(s,at+8); if(vars<0||vars>4096)throw Bad("RDEF capacity");
                for(int k=0;k<vars;k++){int v=checked(start+k*24); if((U(s,v+12)&2)!=0)set.Add(Name(s,U(s,v)));}
            }return set;
        }
    }
}
#endif
