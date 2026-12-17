"""Portable software-GL harness. The actual FX's vertex AND fragment entry are compiled.
Never use a fullscreen fixture shader; native-only operations are explicitly labelled surrogates.
"""
from pathlib import Path
import ctypes, hashlib, json, os, re, shutil, struct, subprocess
import numpy as np
import moderngl as gl

ROOT=Path(__file__).resolve().parents[2]
COMMON=dict(
    Uv00=(-5,3),UvDu=(10,.45),UvDv=(.32,-6),ZoneLbrt=(-8,-8,8,8),
    LampPosRange=(-.7,.3,.45,8),LampAxisCone=(1,0,-1,-1),LampPowerSide=(8.,2.,.45,0),
    AtlasRow=(.3125,1/512,.10,3),DebugSide=0,
    WorldToClip=np.eye(4,dtype='f4'),Payload=(1,0,0,1),FaceN=(0,0,1),Tangent=(1,0,0),
    MediumOptics=(.062,.94,.47,6),WindPhase=(.3,-.25,.25,.3),SkyRgb=(.15,.22,.35),
    March=(6,.43,.01,6),SkyState=(.34,.4,.3,.2),SkyAir=(0,.35,.062,1),
    WeatherMap=(.081,-.13,.5,.5),GustMap=(.081,-.13,.5,.5),WeatherWindow=(1/64,1/32,1,1),
    GustWindow=(1/17,1/13,1,1),ThresholdKnee=(.5,.18),EvBloom=(0,.35), DitherSeed=17,
    LevelWeight=.5, GuardScale=(1,1),
)
PRIVATE={
    ('ShadowMask2D','Zone'):('SampleLoTex@0:PC SampleHiTex@1:PC',''),
    ('ShadowMask2D','ShadowDebug'):('','DebugSide:1'),
    ('VolumetricBeams','Medium'):('','WeatherWindow:4 GustWindow:4'),
    ('VolumetricBeams','Beam'):('','WeatherWindow:4 GustWindow:4'),
    ('ArcticAtmosphere','Sky'):('','SkyAir:4'),
    ('TonemapBloom','Bright'):('GuardTex@6:PC','GuardScale:2'),
    ('TonemapBloom','Finish'):('GuardTex@6:PC','GuardScale:2 OutputSize:2'),
    ('TonemapBloom','DomainSeed'):('MaskTex@5:PC MaterialTex@7:PC','SrcSize:2 DstSize:2'),
    ('TonemapBloom','DomainDown'):('GuardTex@6:PC','SrcSize:2 DstSize:2'),
    ('TonemapBloom','DomainErode'):('GuardTex@6:PC','StepUv:2'),
}
NATIVE=False
def need(test,msg):
    if not test: raise AssertionError(msg)

def digest(b):return hashlib.sha256(b).hexdigest()

def run(cmd):
    r=subprocess.run(list(map(str,cmd)),capture_output=True,text=True)
    if r.returncode or 'WARNING:' in r.stderr+r.stdout:raise RuntimeError(' '.join(map(str,cmd))+'\n'+r.stdout+r.stderr)
    return r.stdout

def abi(root):
    s=(root/'Source/Rendering/LightingV2/Contracts/LightingShaderAbi.cs').read_text()
    table={(fx,n):(layout,t,v) for fx,n,layout,t,v in re.findall(r'new\(FxV2\.(\w+),"([^"]+)","([FG])","([^"]*)","([^"]*)"\)',s)}
    need(len(table)==16,'frozen ABI parse / version mismatch')
    for k,(t,v) in PRIVATE.items():
        ly,t0,v0=table.get(k,('F','',''))
        table[k]=(ly,(t0+' '+t).strip(),(v0+' '+v).strip())
    return table

def fields(s):
    return {n.upper():v.strip('<>').upper() for n,v in re.findall(r'(\w+)\s*=\s*(<?[\w]+>?)\s*;',s,re.I)}

EFFECT=re.compile(r'\btechnique\s+(\w+)\s*\{\s*pass\s+(?:\w+\s*)?\{([^{}]*)\}\s*\}',re.I)
SAMPLER=re.compile(r'\bsampler(?:2D)?\s+(\w+)\s*:\s*register\s*\(\s*s(\d+)\s*\)\s*=\s*sampler_state\s*\{([^}]+)\}\s*;',re.I)
def split_params(signature):
    return [(v,t) for t,v in re.findall(r'\b(float[1-4]?(?:x[1-4])?|\w+)\s+(\w+)(?:\s*:\s*\w+)?\s*(?:,|$)',signature)]
def mutate(source,entry,kind):
    # Changes executable HLSL only, in scratch, before either stage is translated.
    m=re.search(r'(\w+)\s+'+re.escape(entry)+r'\s*\(([^()]*)\)\s*(?::\s*(\w+))?\s*\{',source)
    need(m,'mutation cannot locate '+entry)
    rtype,args,sem=m.groups(); orig='baseline_'+entry
    params=split_params(args)
    source=source[:m.start()]+source[m.start():m.end()].replace(entry,orig,1)+source[m.end():]
    call=orig+'('+','.join(v for v,t in params)+')'
    if kind in ('all-white','all-black'):expr='return '+call+'*0.000001 + '+('0.999999;' if kind=='all-white' else '0.0;')
    elif kind=='flat-sky':expr='float4 r='+call+'; r.rgb=0.5*r.a+0.000001*r.rgb; return r;'
    elif kind=='no-flakes':expr='float4 r='+call+'; r.a*=0.000001; return r;'
    elif kind=='stair-roof':expr='float4 r='+call+'; r.r=step(.5,r.r); return r;'
    elif kind=='stair-beam':
        arg,t=params[0];body=re.search(r'\bstruct\s+'+t+r'\s*\{([^}]*)\}',source,re.S)
        field=re.search(r'\b(\w+)\s*:\s*TEXCOORD0\b',body[1],re.I)[1]
        uv=arg+'.'+field;expr='if (LampAxisCone.w>-.99) '+uv+'=(floor('+uv+'*12)+.5)/12; return '+call+';'
    else:
        body=re.search(r'\bstruct\s+'+rtype+r'\s*\{([^}]*)\}',source,re.S)
        need(body,'mutation needs structured production VS')
        field=re.search(r'\b(\w+)\s*:\s*SV_Position\b',body[1],re.I)
        need(field,'position semantic absent')
        expr=rtype+' r='+call+'; '
        if kind=='offscreen': expr+='r.'+field[1]+'.xy+=4.0*r.'+field[1]+'.ww; '
        elif kind=='wrong-transform': expr+='r.'+field[1]+'.x= -r.'+field[1]+'.x; '
        else: raise KeyError(kind)
        expr+='return r;'
    return source+'\n'+rtype+' '+entry+'('+args+')'+(' : '+sem if sem else '')+' { '+expr+' }\n'

class Stage:
    def __init__(self,src,fx,entry,profile,stage,branch,work):
        stem=fx+'_'+entry+'_'+str(branch)+'_'+digest(src.encode())[:10]
        inp=work/(stem+'.hlsl');spv=work/(stem+'.spv')
        inp.write_text(src)
        run(['glslangValidator','-D','-V','--hlsl-dx9-compatible','--auto-map-locations','--auto-map-bindings',
            '-S',stage,'-e',entry,inp,'-o',spv])
        run(['spirv-val',spv])
        self.meta=json.loads(run(['spirv-cross',spv,'--reflect']))
        self.glsl=run(['spirv-cross',spv,'--version','430','--glsl-emit-ubo-as-plain-uniforms'])
        self.sha=digest(spv.read_bytes()); self.entry=entry; self.profile=profile

class Program:
    def __init__(self,fx,name,spec,g,stages,samplers):
        self.fx=fx; self.name=name
        vs,ps=stages;self.stages=stages
        layout,texture_spec,values=spec; self.layout=layout
        self.sampler={};self.values={};self.logical={}
        # A POSITION return in XNA SM3 is the raster position. glslang targets modern
        # SPIR-V; we spell that OUTPUT semantic SV_Position before compiling the actual
        # same body. No substitute VS, extra -Y, StartVertexID trick or half-texel fix.
        need('gl_Position =' in vs.glsl or 'gl_Position=' in vs.glsl,'VS did not write clip position: '+fx+'/'+name)
        # Reconcile glslang's independently auto-numbered linked varyings by their
        # actual FX struct field. Never connect an arbitrary positional varying.
        vary={}
        for loc,ty,n in re.findall(r'layout\(location = (\d+)\) out (\w+) (\w+);',vs.glsl):
            vary[n.rsplit('_',1)[-1].lower()]=(loc,ty)
        def varyin(m):
            loc,ty,n=m.groups(); field=n.rsplit('_',1)[-1].lower()
            need(field in vary and vary[field][1]==ty,f'{fx}/{name}: unlinked {n}/{ty}')
            return f'layout(location = {vary[field][0]}) in {ty} {n};'
        fragment=re.sub(r'layout\(location = (\d+)\) in (\w+) (\w+);',varyin,ps.glsl)
        self.p=g.program(vertex_shader=vs.glsl,fragment_shader=fragment)
        actual={t['name']:t.get('binding') for t in ps.meta.get('textures',[])}
        need(not vs.meta.get('textures'),f'{fx}/{name}: VS sampled texture')
        tokens=re.findall(r'(\w+)@(\d+):([A-Z]+)',texture_spec)
        for tn,slot,mode in tokens:
            q=[k for k in actual if k in samplers and samplers[k][1].get('TEXTURE')==tn.upper()]
            need(len(q)==1,f'{fx}/{name}: dead/misbound sampler {tn}; active={actual}')
            sn=q[0]; slot=int(slot); decl=samplers[sn][1]
            need(slot==actual[sn]==samplers[sn][0],f'{fx}/{name}: hardware slot mismatch for {tn}')
            filt='LINEAR' if mode in ('LC','LW') else 'POINT'
            for opt,expect in [('MINFILTER',filt),('MAGFILTER',filt),('MIPFILTER','NONE'),
                ('ADDRESSU','WRAP' if mode in ('PW','LW') else 'CLAMP'),('ADDRESSV','WRAP' if mode=='LW' else 'CLAMP')]:
                need(decl.get(opt)==expect,f'{fx}/{name} {tn}.{opt} expected {expect}, got {decl.get(opt)}')
            need(slot not in [x[1] for x in self.sampler.values()],'aliased sampler slots')
            self.sampler[tn]=(sn,slot,mode)
            self.p[sn].value=slot
        need(set(actual)=={x[0] for x in self.sampler.values()},f'{fx}/{name}: undeclared live sampler(s) {actual}')
        for stage in stages:
            s=stage.glsl
            blocks=re.findall(r'uniform\s+\w+\s+(\w+)\s*;',s)
            for block in blocks:
                for n in re.findall(r'\b'+re.escape(block)+r'\.(\w+)',s):
                    path=block+'.'+n
                    if path not in self.values.setdefault(n,[]): self.values[n].append(path)
        ranks=dict(re.findall(r'(\w+):([1-4M])',values))
        need(set(ranks)==set(self.values),f'{fx}/{name}: compiled active uniforms {set(self.values)} != ABI {set(ranks)}')
        for n in self.values:
            for alias in self.values[n]:
                if alias not in self.p: # Some VS values only feed interpolants unused by a PS.
                    continue
                need(self.p[alias].dimension==(16 if ranks[n]=='M' else int(ranks[n])),f'{fx}/{name}: rank {n}')
        self.draws=0; self.raster_count=0; self.extents=set()
    def set(self,params):
        for n,aliases in self.values.items():
            need(n in params,f'{self.fx}/{self.name}: no test value for {n}')
            for a in aliases:
                if a not in self.p: continue
                u=self.p[a];v=params[n]
                if u.matrix: u.write(np.ascontiguousarray(v,'f4').tobytes())
                else:u.value=v

class GPU:
    def __init__(self,root,work,branch=0,mutation=None,fixtures=None):
        self.quad=(Path(fixtures)/"quad.p3t2").read_bytes() if fixtures is not None else None
        self.root=Path(root);self.work=Path(work);self.branch=branch;self.mutation=mutation
        self.g=gl.create_standalone_context(backend='egl',require=450);self.g.gc_mode='auto'
        # GL row 0 is our first stored row (top). Invert on RASTER, not shader,
        # upload or readback. This keeps FBO -> sampled texture orientation identical.
        lib=ctypes.CDLL('libGL.so.1')
        clip=lib.glClipControl;clip.argtypes=[ctypes.c_uint,ctypes.c_uint];clip(0x8CA2,0x935F)
        need(self.g.error=='GL_NO_ERROR','glClipControl(UPPER_LEFT, ZERO_TO_ONE)')
        self.g.disable(gl.CULL_FACE|gl.DEPTH_TEST)
        self.park=self.g.simple_framebuffer((1,1)); self.park.use()
        self.spec=abi(root);self.effects={};self.programs={};self.stages={};self.sources={}
    def effect(self,fx):
        if fx in self.effects:return self.effects[fx]
        fp=self.root/'Shaders'/('weather.fx' if fx=='weather' else 'LightingV2/'+fx+'.fx')
        src=run(['cpp','-P','-undef','-DOPENGL='+str(self.branch),fp])
        matches=EFFECT.findall(src); need(len(matches)==len(re.findall(r'\btechnique\s+',src)),f'{fx}: multi-pass/unknown effect syntax')
        table={}
        for n,b in matches:
            v=re.search(r'VertexShader\s*=\s*compile\s+(vs_\w+)\s+(\w+)\(\)',b,re.I)
            p=re.search(r'PixelShader\s*=\s*compile\s+(ps_\w+)\s+(\w+)\(\)',b,re.I)
            need(v and p and n not in table,f'{fx}/{n}: missing or duplicate entry')
            expected='3_0' if self.branch else '4_0'
            need(v[1].lower()=='vs_'+expected and p[1].lower()=='ps_'+expected,f'{fx}/{n}: wrong profile')
            table[n]=(v.groups(),p.groups())
        if fx!='weather':need(set(table)=={k[1] for k in self.spec if k[0]==fx},f'{fx}: coverage: shipping={set(table)}')
        bindings={s:(int(slot),fields(body)) for s,slot,body in SAMPLER.findall(src)}
        src=EFFECT.sub('',src)
        src=re.sub(r'\btexture(?:2D)?\s+(?:\w+\s*,\s*)*\w+\s*;', '',src,flags=re.I)
        src=SAMPLER.sub(lambda m:f'sampler2D {m[1]} : register(s{m[2]});',src)
        need(not re.search(r'\bsampler_state\b',src,re.I),fx+' unparsed effect binding')
        for (pr,ve),_ in table.values():
            # Only the VS RETURN type's POSITION receives this SPIR-V system semantic.
            m=re.search(r'\b(\w+)\s+'+ve+r'\s*\(',src); need(m,'cannot locate '+ve)
            ret=m[1]; pattern=r'(\bstruct\s+'+ret+r'\s*\{)([^}]*)(\})'
            src=re.sub(pattern,lambda z:z[1]+re.sub(r':\s*POSITION0?\s*;',': SV_Position;',z[2],flags=re.I)+z[3],src)
        self.sources[fx]=digest(fp.read_bytes());self.effects[fx]=(src,table,bindings);return self.effects[fx]
    def prog(self,fx,name,spec=None):
        k=fx,name
        if k in self.programs:return self.programs[k]
        source,table,bindings=self.effect(fx);st=[]
        for (profile,entry),sg in zip(table[name],('vert','frag')):
            src=source
            # Copy fixture mutated in scratch before compilation, not a bypassing test flag.
            if fx=='TonemapBloom' and name=='Copy' and self.mutation:
                if self.mutation in ('offscreen','wrong-transform') and sg=='vert' or self.mutation in ('all-black','all-white') and sg=='frag':
                    src=mutate(src,entry,self.mutation)
                if self.mutation=='swap-slot' and sg=='frag':
                    sampler=next(sn for sn,(num,opts) in bindings.items() if opts['TEXTURE']=='INPUTTEX')
                    src=re.sub(r'(sampler2D\s+'+sampler+r'\s*:\s*register\(s)0',r'\g<1>7',src,count=1)
            if sg=='frag' and (fx,name,self.mutation) in (('ArcticAtmosphere','Sky','flat-sky'),('weather','ApertureFlakes','no-flakes'),('ShadowMask2D','Zone','stair-roof'),('DeferredLight2D','Light','stair-beam')):
                src=mutate(src,entry,self.mutation)
            key=fx,entry,sg,digest(src.encode())
            if key not in self.stages:self.stages[key]=Stage(src,fx,entry,profile,sg,self.branch,self.work)
            st.append(self.stages[key])
        self.programs[k]=Program(fx,name,spec or self.spec[k],self.g,st,bindings)
        return self.programs[k]
    def tex(self,data,fmt='f1',size=None):
        a=np.array(data,dtype='f4')
        if a.ndim<=1:
            w,h=size or (1,1);a=np.broadcast_to(a.reshape(1,1,-1),(h,w,a.size))
        h,w,c=a.shape
        a=np.rint(np.clip(a,0,1)*255).astype('u1') if fmt=='f1' else a.astype(fmt)
        t=self.g.texture((w,h),c,np.ascontiguousarray(a).tobytes(),dtype=fmt)
        t.repeat_x=t.repeat_y=False
        return t
    def read(self,t):
        a=np.frombuffer(t.read(),{'f1':'u1','f2':'f2','f4':'f4'}[t.dtype]).reshape(t.height,t.width,t.components)
        return a.astype('f4')/(255 if t.dtype=='f1' else 1)
    def draw(self,fx,name,size,tex=None,values=None,*,fmt='f2',out=None,blend=None,geometry=None,layout=None,spec=None,clear=None,channels=None):
        q=self.prog(fx,name,spec);p=q.p;g=self.g;w,h=size
        need(out is None or out.size==size,'wrong target size')
        out=out or g.texture(size,4,dtype=fmt)
        t=dict(tex or {})
        if self.mutation=="swap-inputs" and name=="ComposeHdr":t["InputTex"],t["AirTex"]=t["AirTex"],t["InputTex"]
        need(set(t)==set(q.sampler),f'{fx}/{name}: wrong input set {set(t)} vs {set(q.sampler)}')
        need(out not in list(t.values()),'read/write alias')
        fb=g.framebuffer([out]);fb.use();g.viewport=(0,0,w,h);fb.color_mask=(True,True,True,True)
        if clear is not None:fb.clear(*clear)
        if blend=='add':
            g.enable(gl.BLEND);g.blend_func=gl.ONE,gl.ONE,gl.ZERO,gl.ONE
            fb.color_mask=(True,True,True,False)
        elif blend=='straight':
            g.enable(gl.BLEND);g.blend_func=gl.SRC_ALPHA,gl.ONE_MINUS_SRC_ALPHA,gl.ONE,gl.ONE_MINUS_SRC_ALPHA
        elif blend=='premul':
            g.enable(gl.BLEND);g.blend_func=gl.ONE,gl.ONE_MINUS_SRC_ALPHA,gl.ONE,gl.ONE_MINUS_SRC_ALPHA
        elif blend=='native-surrogate':
            g.enable(gl.BLEND);g.blend_func=gl.DST_COLOR,gl.SRC_COLOR,gl.ZERO,gl.ONE # keep measured native alpha separate
        else: g.disable(gl.BLEND)
        if channels is not None: fb.color_mask=tuple(channels); fb.use()
        for tn,(sn,slot,mode) in q.sampler.items():
            ti=t[tn];flt=gl.LINEAR if mode in ('LC','LW') else gl.NEAREST;ti.filter=(flt,flt)
            ti.repeat_x=mode in ('PW','LW');ti.repeat_y=mode=='LW';ti.use(slot)
        vals={**COMMON,'HalfTexel':(1/((w+1)//2),1/((h+1)//2)),'Texel':(1/w,1/h),'OutputSize':size,'SrcSize':size,'DstSize':size,'StepUv':(1/w,1/h),**(values or {})}
        q.set(vals)
        verts=geometry;primitive=gl.TRIANGLES
        if verts is None:
            need(q.layout=='F',f'no real geometry for {name}')
            need(self.quad is not None and len(self.quad)==4*20,'actual compiled quad unavailable')
            verts=self.quad;primitive=gl.TRIANGLE_STRIP
        attrs=sorted(((p[k].location,k) for k in p if isinstance(p[k],gl.Attribute)))
        inputmeta={x['location']:x for x in q.stages[0].meta.get('inputs',[])}
        if layout is None:
            # Even an optimized-out G.Uv must keep position stride=20,offset=0.
            fieldspec=[('3f',12),('2f',8)] if q.layout in ('F','G') else [('4f',16),('1f',4),('4f1',4)]
            fmtparts=[]; names=[]
            for i,(f,nbytes) in enumerate(fieldspec):
                a=next((k for loc,k in attrs if loc==i),None)
                if a:fmtparts.append(f);names.append(a)
                else:fmtparts.append(str(nbytes)+'x')
            need(len(names)==len(attrs) and names,'unrecognized production vertex declaration')
            layout=' '.join(fmtparts),names
        vb=g.buffer(verts if isinstance(verts,bytes) else np.ascontiguousarray(verts,'f4').tobytes())
        va=g.vertex_array(p,[(vb,layout[0],*layout[1])])
        try:
            with g.query(samples=True) as occ: va.render(mode=primitive)
            q.draws+=1;q.raster_count+=occ.samples;q.extents.add((w,h))
            err=g.error
            if err!='GL_NO_ERROR':raise RuntimeError('GL error during '+name+' '+err)
        finally:
            fb.color_mask=(True,True,True,True);self.park.use();va.release();vb.release();fb.release()
        return out
    def close(self):
        for q in self.programs.values():q.p.release()
        self.park.release(); self.g.release()
