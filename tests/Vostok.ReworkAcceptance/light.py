"""Meter actual translated production shaders. Analytic oracle is NOT the renderer.
DX/GL below mean preprocessor selections; neither this nor Mesa produces MGFX v8.
"""
import json
import math
import random
import re
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

import moderngl as gl
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'Vostok.WeatherPhysics'))
import check_effects as fx
from render_chain import checks as spatial_checks
from check_optics import draw, require

BLACK=(0,0,0,0)
WHITE=(1,1,1,1)
LUMA=(.2126,.7152,.0722)
DTYPES={'f1':'B','f2':'e','f4':'f'}


def tex(ctx,pixels,fmt,size):
    if isinstance(pixels,tuple):
        pixels=[pixels]*(size[0]*size[1])
    if len(pixels)!=size[0]*size[1]:
        raise ValueError('texture size mismatch')
    code=DTYPES[fmt]
    data=b''.join(struct.pack('<4'+code,*(round(255*c) for c in pix) if fmt=='f1' else pix) for pix in pixels)
    t=ctx.texture(size,4,data,dtype=fmt)
    t.repeat_x=t.repeat_y=False
    # Pixel-centre readings (no MSAA); no interpolation between unrelated test vectors.
    t.filter=(gl.NEAREST,gl.NEAREST)
    return t


def pixelShader(ctx,work,name,entry,branch):
    src,entries=fx.extract(name,work)
    require(('PS',entry) in entries,'unbound HLSL entry: '+entry)
    spv=fx.compile_entry(src,'PS',entry,branch)
    frag=subprocess.check_output(['spirv-cross',spv,'--version','430',
                                '--glsl-emit-ubo-as-plain-uniforms'],text=True)
    # The fixture supplies precisely the varying ABI consumed by this fragment.
    # It does NOT claim native sprite geometry or viewport/LOS coverage.
    decl=[];assign=[]
    for loc,ty,n in re.findall(r'layout\(location = (\d+)\) in (vec[234]|float) (\w+);',frag):
        short=n.split('_')[-1].lower()
        val={'uv':'uv','color':'vec4(.8,.9,1.,.6)','field':'vec4(0.,0.,uv)','uvsizerow':'vec4(uv*2.-1.,10.,.5)',
             'flux':'vec4(.8,.4,.2,1.)','axisexterior':'vec3(1.,0.,1.)','screen':'uv',
             'sun':'vec3(sin(.1)*cos(.2),sin(.2),cos(.1)*cos(.2))',
             'moon':'vec3(sin(-.3)*cos(.1),sin(.1),cos(-.3)*cos(.1))'}.get(short)
        require(val is not None,f'unexpected input {n} in {entry}')
        decl.append(f'layout(location={loc}) out {ty} v{loc};')
        assign.append(f'v{loc}={val};')
    vertex='\n'.join(['#version 430',*decl,'void main(){',
        'vec2 uv=vec2((gl_VertexID<<1)&2,gl_VertexID&2);',
        'gl_Position=vec4(uv*2.-1.,0.,1.);',*assign,'}'])
    return ctx.vertex_array(ctx.program(vertex_shader=vertex,fragment_shader=frag),[])


def render(shader,inputs,params,size,fmt='f4'):
    ts={k:tex(shader.ctx,p,typ,size) for k,(p,typ) in inputs.items()}
    try:
        return draw(shader,ts,params,fmt)
    finally:
        for t in ts.values():t.release()


def oracle(n,p,ev):
    q=[2**ev*max(0,x) for x in p]
    delta=[v/(math.sqrt(a*a+v)+a) if v else 0 for a,v in zip(n,q)]
    peak=max(delta);h=max(0,.485-max(n));k=h*(.28/.485)
    if not peak or not h:return list(n)
    t=max(0,peak-k)/(h-k)
    mapped=peak if peak<=k else k+(h-k)*(1-1/(1+t+t*t))
    return [a+d*mapped/peak for a,d in zip(n,delta)]


def luma(x):return sum(c*k for c,k in zip(x,LUMA))
def half(x):return struct.unpack('<e',struct.pack('<e',x))[0]
def codes(x):return [round(min(1,max(0,c))*255) for c in x[:3]]
def stats(pixels):
    h=[0]*32;white=anyhigh=clipped=0
    for px in pixels:
        rgb=codes(px);h[min(31,int(luma(rgb)*32/256))]+=1
        white+=min(rgb)>=250;anyhigh+=max(rgb)>=250;clipped+=max(rgb)==255
    return dict(n=len(pixels),yprime_histogram_32=h,white_all_rgb_ge250=white,any_channel_ge250=anyhigh,any_channel_equal255=clipped)


def lighting(ctx,work,branch):
    ps=pixelShader(ctx,work,'skylight','ResolvePS',branch)
    comp=pixelShader(ctx,work,'vostok_post','CompositePS',branch)
    def resolve(native,power,ev,size,target='f4'):
        return render(ps,{'Surface':(BLACK,'f1'),'Image':(BLACK,'f1'),'Local':(power,'f2'),'Native':(native,'f1')},
            dict(DisplayRange=(.28,.485),ExposureEV=ev,GroundAxis=(0,0),RoomAmbient=(0,0,0),
                 Sky=(0,0,0),Moon=(0,0,0),Sun=(0,0,0)),size,target)
    # Exponential spacing to exercise tiny increments, knee and FP16 ceiling;
    # explicitly include zero, negative and the representable neighbours of the knee.
    levels=sorted(set([0.,65504.]+[half(2**(-23+i/12)) for i in range(468)]+
                     [half(.28**2*(1+x/500)) for x in range(-5,6)]))
    max_error=0.;curve=[];tested=0;worst_mixed_dip=0.
    natives=[(0,0,0),(24,17,5),(100,80,40),(123,2,13),(124,15,12),(230,255,90)]
    for ev in [-4,0,4]:
        for rgb in natives:
            native=tuple(c/255 for c in rgb)
            powers=[(p,half(p/4),half(p/16),0) for p in levels]
            actual=resolve((*native,1),powers,ev,(len(powers),1))
            previous=0.
            for i,(p,out) in enumerate(zip(powers,actual)):
                expected=oracle(native,p[:3],ev);error=max(abs(a-b) for a,b in zip(out,expected))
                max_error=max(max_error,error);y=luma(out)
                # With a highly chromatic near-full native red, d's hue changes
                # with power; the locked RGB-peak shoulder is not a monotone
                # *luma* mapper. Measure this stress case, never suppress it.
                if rgb==(123,2,13):worst_mixed_dip=max(worst_mixed_dip,previous-y)
                else:require(y>=previous-3e-6,f'nonmonotone Y at {rgb}/{p}')
                previous=y
                require(error<2e-6,f'resolve equation mismatch {error}: EV={ev}, N={rgb}, P={p[0]}')
                require(all(out[c]+1e-6>=native[c] for c in range(3)),'optional power darkened vanilla')
                if i%16==0 or i in [0,len(levels)-1]:
                    curve.append([ev,*rgb,p[0],*out[:3],y])
                tested+=1
    exhausted=resolve((.2,.6,.1,1),[(20,1,8,7)],0,(1,1),'f1')[0]
    negative=resolve((.2,.3,.1,1),[(-4,-.01,-32,7)],0,(1,1),'f1')[0]
    require(codes(exhausted)==codes((.2,.6,.1)) and codes(negative)==codes((.2,.3,.1)),'zero contribution changed native RGB')

    # Seeded co-registered native Color, FP16 source and Color material. The
    # game itself is NOT running: below only the vanilla multiply is modeled.
    rng=random.Random(8227);size=(97,53);n=size[0]*size[1]
    native=[];albedo=[];power=[]
    for i in range(n):
        v=rng.randrange(0,124)/255
        nr=(v,.73*v,.4*v) if i%11 else (1,1,1)
        native.append((*nr,1))
        albedo.append((1,1,1) if i%7==0 else tuple(rng.uniform(.25,1) for _ in range(3)))
        q=half(2**rng.uniform(-13,15));power.append((q,half(.55*q),half(.18*q),half(.25*q)))
    def scene(map_out):
        return [tuple(round(min(1,2*alb[i]*m[i])*255)/255 for i in range(3))+(.8,)
                for m,alb in zip(map_out,albedo)]
    base=scene([tuple(i/255 for i in codes(c)) for c in native]);sweeps=[]
    for ev in [-4,0,4]:
        map_out=resolve(native,power,ev,size,'f1');world=scene(map_out)
        any_new_white=sum(min(codes(z))>=250 and min(codes(a))<250 for z,a in zip(world,base))
        require(any_new_white==0,'supplemental resolve created new blown-white world pixels')
        # Real post-LOS composite shader, zero spread (the no-bloom toggle);
        # full pre/down/up + DC, mixed impulse, bounded gain have separate tests.
        params={'BloomParams':(.68,.306,0,1)}
        if any(s.split('.')[-1]=='BloomRoundoff' for s in comp.program):params['BloomRoundoff']=1/255
        post=render(comp,{'SceneSampler':(world,'f1'),'BloomSampler':(BLACK,'f1')},params,size,'f1')
        require(all(codes(x)==codes(y) and abs(x[3]-y[3])<=1/255 for x,y in zip(post,world)),'zero-bloom identity')
        sweeps.append(dict(ev=ev,resolved_Color=stats(map_out),modelled_multiply_Color=stats(world),
                           composite_zero_bloom_Color=stats(post),additional_blown_white=any_new_white))
    return dict(OPENGL=branch,seed=8227,extent=list(size),levels=len(levels),vectors=tested,
                max_component_oracle_error=max_error,absolute_tolerance=2e-6,
                worst_single_step_Y_decrease_on_chromatic_stress_vector=worst_mixed_dip,
                sampled_curve_columns='EV,Nr_native_code,Ng_code,Nb_code,P_red_FP16,resolved_r,g,b,Yprime_map',
                sampled_curve=curve,baseline_native_only_scene=stats(base),exposure_sweeps=sweeps)

def medium(ctx,work,branch):
    ps=pixelShader(ctx,work,'weather','PS',branch)
    flake=pixelShader(ctx,work,'weather','FlakePS',branch)
    size=(9,7)
    def air(path,aperture,local,ext,material=0):
        inputs={'WindSampler':((.5,.5,.5,.5),'f4'),'GustSampler':((.5,0,0,0),'f4'),
            'TextureSampler':((aperture,0,0,1),'f4'),'SceneSampler':((.22,.28,.30,path),'f4'),
            'AirSampler':(local,'f2')}
        return render(ps,inputs,dict(CameraBasis=(2,0,0,-2),CameraSettings=(0,0,.125,.5),
            LightScreen=(1,1,2,1),FieldExtent=(1,1,1,1),ZoneWindow=(-5,-5,5,5),
            MaskBounds=(-4,-4,.125,.125),GustBounds=(-4,-4,.125,.125),
            FlakeProfile=(1,1,.01,.01),ParticleTint=(.8,.85,1,1),WeatherPhase=(0,0,0,0),
            WeatherCycle=(0,0),WindSettings=(13,2,.8,.01),SnowSettings=(.8,.6,.7,1),Crystals=(0,0,0,0),
            LayerOptics=(ext,1.5,4.5,.2),FogColor=(.8,.7,.6,1),MaterialPass=material),size)[31]
    no=air(1,1,BLACK,.09);beam=air(1,1,(4,1,.2,2),.09);clear=air(1,1,(4,1,.2,2),0)
    wall=air(0,1,(8,2,1,7),.09);shelter=air(1,0,(8,2,1,7),.09);absorb=air(1,1,(4,1,.2,2),.09,1)
    require(0<no[3]<1 and abs(no[3]-beam[3])<1e-6 and min(beam)>=0
            and max(beam[:3])<=beam[3]+1e-6,'beam changes opacity or invalid premultiplication')
    require(max(abs(x-y) for x,y in zip(no[:3],beam[:3]))>.001,'directed local power has no scatter response')
    require(max(map(abs,wall+clear+shelter))<=1e-7,'sealed/clear/sheltered receiver leaks a beam')
    require(max(abs(x) for x in absorb[:3])<1e-7 and abs(absorb[3]-beam[3])<1e-6,'material pass altered opacity')
    def grain(rgb,path,aperture):
        return render(flake,{'SceneSampler':((*rgb,path),'f4'),'FlakeSampler':((.84,.77,.71,.63),'f4'),
                          'TextureSampler':((aperture,0,0,0),'f4')},
                          dict(ZoneWindow=(-4,-4,4,4),MaskBounds=(-4,-4,.125,.125),
                               FieldExtent=(1,1,1,1),FlakeProfile=(1,1,.01,.01),LightScreen=(1,1,2,1),MaterialPass=0),size)[31]
    p=grain((.01,.07,0),1,1);bright=grain((.9,.8,.22),1,1)
    require(max(abs(x-y) for x,y in zip(p,bright))<1e-7 and 0<p[3]<.6 and p[0]>.6,'pre-light grain RGB is lit or premultiplied')
    require(grain((.9,.8,.22),0,1)[3]==0 and grain((.9,.8,.22),1,0)[3]==0,'sealed/sheltered grain not clipped')
    return dict(OPENGL=branch,linear_rgba=dict(no_beam=no,directed=beam,clear_air=clear,
                sealed=wall,sheltered=shelter,absorption_only=absorb,straight_flake=p),
                slabs_m=[1.5,4.5],extinction_per_m=.09)


def main():
    if len(sys.argv)!=3:raise SystemExit('light.py REPO_ROOT OUT.json')
    fx.ROOT=Path(sys.argv[1]).resolve();ctx=gl.create_standalone_context(backend='egl',require=430)
    with tempfile.TemporaryDirectory() as work:
        result={'lighting':[lighting(ctx,work,b) for b in (0,1)],'air':[medium(ctx,work,b) for b in (0,1)],
                'spatial_chain':[spatial_checks(ctx,work,b,pixelShader,tex,require) for b in (0,1)]}
    result.update(renderer=ctx.info['GL_RENDERER'],domain='production HLSL pixel entries -> SPIR-V -> GLSL 430, offscreen EGL. Test varies local inputs. Not MGFX or game.',
            histogram='32 uniform bins of normalized Color code luma (Rec.709 Y-prime), all/any >=250 distinct. RGB map amplitude != scene radiance.')
    Path(sys.argv[2]).write_text(json.dumps(result,allow_nan=False))
    for b in result['lighting']:
        print('PASS ResolvePS OPENGL=%d: %d oracle vectors, error %.8g, +0 blown-white scene pixels (%d exposures)' %
              (b['OPENGL'],b['vectors'],b['max_component_oracle_error'],len(b['exposure_sweeps'])))
    print('PASS actual bloom pre/down/up/composite, 2/3/4 FBO levels (RGBA8 and FP16), energy addition/blocker and metered sky both branches.')
    print('PASS PS/FlakePS both branches: finite scatter, lamp-independent T, no sealed beam or flake, straight pre-light albedo.')


if __name__=='__main__':main()
