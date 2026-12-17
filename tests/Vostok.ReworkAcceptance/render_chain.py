"""Spatial production-pass tests: real FBO resolution changes and blend factors.
Geometry, programs' inputs and texture contents are synthetic; no game target/LOS.
"""
import math
import struct
import moderngl as gl


def checks(device,workspace,branch,shader,texture,require):
    def image(pixels,fmt,size):
        t=texture(device,pixels,fmt,size);t.filter=(gl.LINEAR,gl.LINEAR);return t
    def execute(program,inputs,values,size,fmt,target=None,blend=None):
        target=target or device.texture(size,4,dtype=fmt)
        target.repeat_x=target.repeat_y=False;target.filter=(gl.LINEAR,gl.LINEAR)
        rt=device.framebuffer([target]);rt.use();device.viewport=(0,0,*size)
        if blend:
            device.enable(gl.BLEND);device.blend_func=blend
        else:device.disable(gl.BLEND)
        names={k.split('.')[-1]:k for k in program.program}
        for i,(k,t) in enumerate(inputs.items()):
            t.use(location=i);program.program[names[k]].value=i
        for k,v in values.items():program.program[names[k]].value=v
        program.render(vertices=3);rt.release();return target

    pre,down,up,comp=[shader(device,workspace,'vostok_post',p+'PS',branch) for p in ('Prefilter','Downsample','Upsample','Composite')]
    size=(88,56);coeff=(.68,.306,1.15,1);records=[]
    cards=[(227,196,171,83),(44,23,199,119),(250,252,236,237)]
    for fmt in ('f1','f2'):
        for count in (2,3,4):
            mismatch=flat=alpha=0;halos={}
            for card in [*cards,2,8]:
                patch=isinstance(card,int)
                pixels=[(((240,185,120,99) if max(abs(x-44),abs(y-28))<=card else (0,0,0,0)) if patch else card)
                        for y in range(size[1]) for x in range(size[0])]
                src=image([tuple(c/255 for c in pix) for pix in pixels],'f1',size); mips=[];q=src
                for level in range(count):
                    wh=tuple(max(4,i//2) for i in q.size)
                    pars={'TexelSize':(1/q.width,1/q.height)}
                    if level==0:pars['BloomParams']=coeff
                    q=execute(pre if level==0 else down,{'SceneSampler':q},pars,wh,fmt);mips.append(q)
                for j in range(count-1,0,-1):
                    q=mips[j];t=mips[j-1];k=count-j
                    execute(up,{'SceneSampler':q},{'TexelSize':(1/q.width,1/q.height),'BloomParams':coeff,'ScaleWeight':k/(k+1)},
                            t.size,fmt,target=t,blend=(gl.ONE,gl.ONE_MINUS_SRC_ALPHA))
                bound=(.5+2*(count-1))*(1/255 if fmt=='f1' else 1/1024)
                result=execute(comp,{'SceneSampler':src,'BloomSampler':mips[0]}, {'BloomParams':coeff,'BloomRoundoff':bound},size,'f1')
                actual=list(struct.iter_unpack('4B',result.read()))
                if not patch:
                    flat+=len(actual);mismatch+=sum(a!=b for a,b in zip(actual,pixels))
                else:halos[2*card+1]=sum(old[0]==0 and new[0]>0 for old,new in zip(pixels,actual))
                alpha+=sum(old[3]!=new[3] for old,new in zip(pixels,actual))
                for t in (src,result,*mips):t.release()
            require(flat>1000 and mismatch==0 and halos[17]>0 and alpha==0,
                    f'bad spatial bloom: {fmt}/{count}, DC mismatches {mismatch} halos {halos} alpha {alpha}')
            records.append(dict(mip_format=fmt,mip_count=count,flat_pixels=flat,dc_mismatches=mismatch,roundoff=bound,
                                positive_halo_pixels_by_patch_width=halos,alpha_changes=alpha))

    src=shader(device,workspace,'skylight','LampPS',branch);size=(129,65);out=[]
    material=image((0,0,1,0),'f2',size)
    for blocker in (25.,2.):
        depths=image((blocker,0,0,0),'f4',(1024,1))
        t=execute(src,{'Surface':material,'Horizon':depths},{'Extinction':.07},size,'f2')
        p=list(struct.iter_unpack('<4e',t.read()));centre=32*129+64;near,far=p[centre+6],p[centre+26]
        residual=None
        if blocker==2:require(near[0]>0 and max(far)==0,'source/beam went through 2 m blocker')
        else:
            require(far[0]>0 and far[3]>0,'clear beam absent')
            execute(src,{'Surface':material,'Horizon':depths},{'Extinction':.07},size,'f2',t,(gl.ONE,gl.ONE))
            measured=list(struct.iter_unpack('<4e',t.read()))
            residual=max(abs(a-2*b) for q,r in zip(measured,p) for a,b in zip(q,r))
            require(residual<=.0011,'two emitters did not add in FP16 power')
        out.append(dict(horizon_depth_m=blocker,near_m=.93,far_m=4.03,near_RGBA_power=near,
                        far_RGBA_power=far,additivity_error=residual))
        t.release();depths.release()
    material.release()

    sky=shader(device,workspace,'sky','PS',branch)
    lut=image([(.15,.095,.044,.44) if x<16 else (.8,.65,.49,.43) for y in range(16) for x in range(32)],'f2',(32,16))
    b=dict(View=(.52,.38,.2,.1),SunMoon=(.1,.2,-.3,.1),Haze=(.13,.14,.12,.08),Mie=(.004,1.2,.76,20),
           Motion=(1.,.04,-.2,.5),Conditions=(.15,.05,.01,.1),Crystals=(.08,.15,150.,0),Emission=(1.,1.015,1.035,1),
           Ambient=(.03,.04,.05,1),Sunlight=(2.,1.8,1.6,1),AtmosphereSize=(32.,16.))
    sky_rows=[]
    for meter in (0.,1.,3.,100.,900.):
        t=execute(sky,{'TextureSampler':lut},{**b,'Observer':(.05,meter,.5,0)},(85,61),'f4')
        px=list(struct.iter_unpack('4f',t.read()));peak=max(max(p[:3]) for p in px)
        require(all(p[3]==1 and all(math.isfinite(x) and 0<=x<=1 for x in p) for p in px)
                and peak<=.98+1/255+2e-6,'sky meter not bounded/opaque')
        sky_rows.append(dict(meter=meter,peak_amplitude_including_dither=peak,n=len(px)));t.release()
    lut.release()
    return dict(OPENGL=branch,spatial_bloom=records,emitter_at_fixed_points=out,backdrop_sky=sky_rows)
