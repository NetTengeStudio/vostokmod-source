"""Measurements are made on real FBOs from shipping shader entries, not a copied renderer."""
from pathlib import Path
import hashlib, math
import numpy as np
from PIL import Image
from gpu import need, COMMON, gl

TM='TonemapBloom'; AT='ArcticAtmosphere'; VB='VolumetricBeams'; SH='ShadowMask2D'; DL='DeferredLight2D'
Y=np.array([.2126,.7152,.0722]); HALF=lambda s:tuple((i+1)//2 for i in s)
def codes(a): return np.rint(np.clip(a,0,1)*255).astype('u1')
def luma(a):return a[:,:,:3]@Y
def stats(a):
    a=codes(a[:,:,:3]);return dict(denominator=int(a.shape[0]*a.shape[1]),all_rgb_ge250=int((a>=250).all(2).sum()),any_rgb_ge250=int((a>=250).any(2).sum()),any_rgb_eq255=int((a==255).any(2).sum()),Yprime_codes_p10_p50_p90=np.percentile(luma(a),[10,50,90]).tolist())
def write_img(out,name,a):
    if out is None:return
    img=codes(a); img=img if img.ndim==2 else img[:,:,:3]
    Image.fromarray(img).save(Path(out)/(name+'.png'))
def ramp(w,h):
    y,x=np.indices((h,w)); a=np.stack([(17*x+37*y+11)%256,(13*x+5*y+73)%256,(x*x+29*y+41)%256,(7*x+43*y+19)%256],axis=2).astype('f4')/255
    a[h//3,w*3//5]=[.875,.125,.675,.25];return a
def copy_identity(g):
    rows=[]
    for w,h in ((113,67),(74,129),(15,19),(1,3)):
        a=ramp(w,h);t=g.tex(a)
        o=g.draw(TM,'Copy',(w,h),{'InputTex':t},fmt='f1',clear=(.12,.34,.56,.78))
        b=codes(g.read(o));d=np.abs(codes(a).astype('i2')-b.astype('i2'));need(d.max()==0,f'copy-raster pixels: {w}x{h}, {np.count_nonzero(d)} wrong channels incl borders')
        need(b[0,0].tolist()!=b[-1,-1].tolist(),'copy-raster blank/asymmetric sentinel lost')
        rows.append(dict(size=[w,h],identical_RGBA=int(w*h),sha256=hashlib.sha256(b.tobytes()).hexdigest()))
    return rows
def finish(g,n,q,mask,*,beta=.35,guard=None,b=None,k=None,ev=0):
    d=dict(InputTex=q,NativeTex=n,MaskTex=mask,OtherTex=k or g.tex((0,0,0,0),'f2'),BrightTex=b or g.tex((0,0,0,0),'f2'),
           GuardTex=guard[0] if guard else g.tex((1,0,0,0)))
    return g.draw(TM,'Finish',n.size,d,dict(EvBloom=(ev,beta),GuardScale=guard[1] if guard else (1,1)),fmt='f1')
def pyramid(g,q,mask,levels=2,material=None):
    if levels<1:raise ValueError('use explicit disabled case outside this bloom-chain test')
    wh=q.size; s=HALF(wh);tile=2
    z=g.draw(TM,'DomainSeed',s,dict(MaskTex=mask,MaterialTex=material or g.tex((128/255,128/255,.45,0),size=wh)),dict(SrcSize=wh,DstSize=s),fmt='f1')
    for i in range(1,levels):
        t=HALF(z.size);z=g.draw(TM,'DomainDown',t,dict(GuardTex=z),dict(SrcSize=z.size,DstSize=t),fmt='f1');tile*=2
    for step in ((1/z.width,0),(0,1/z.height)):
        z=g.draw(TM,'DomainErode',z.size,dict(GuardTex=z),dict(StepUv=step),fmt='f1')
    scale=(q.width/(tile*z.width),q.height/(tile*z.height))
    b=g.draw(TM,'Bright',wh,dict(InputTex=q,GuardTex=z),dict(GuardScale=scale,ThresholdKnee=(.5,.18)))
    mip=[]; v=b
    for i in range(levels):
        v=g.draw(TM,'Down',HALF(v.size),dict(InputTex=v),dict(Texel=(1/v.width,1/v.height)));mip.append(v)
    # Fine->coarse weights are convex; at the coarsest level Up[0] here is reconstructed full
    # size for numerical inspection; production Finish samples Up[0] at HALF by LC.
    v=mip[-1]
    for i in range(levels-2,-1,-1):
        coarseCount=levels-i-1
        v=g.draw(TM,'Up',mip[i].size,dict(InputTex=v,OtherTex=mip[i]),dict(Texel=(1/v.width,1/v.height),LevelWeight=coarseCount/(coarseCount+1)))
    return b,v,(z,scale)
def bloom(g,out):
    records=[]
    for size in ((127,95),(94,132)):
        w,h=size;m=g.tex((0,0,0,1),size=size)
        raw=np.zeros((h,w,4),'f4');raw[:]=(.30,.23,.17, .71);n=g.tex(raw)
        for levels in (2,3,4):
            q=g.tex((4,2,1,1),'f2',size)
            b,k,z=pyramid(g,q,m,levels)
            base=g.read(finish(g,n,q,m,beta=0)); full=g.read(finish(g,n,q,m,b=b,k=k,guard=z,beta=.5))
            dc=np.max(np.abs(codes(base).astype('i2')-codes(full).astype('i2')))
            need(dc<=1 and np.max(g.read(b)[:,:,:3])>1,'empty excess or DC changed')
            # Odd noncentral finite-area patch, plus a single-pixel impulse. Check area-weighted
            # integrated energy (not raw unweighted mip sums) before the nonlinear shoulder.
            trials=[]
            for half in (0,3):
                raw=np.zeros((h,w,4),'f4');raw[:,:,3]=1
                y,x=h//3,w*3//5
                raw[y-half:y+half+1,x-half:x+half+1,:3]=(26.,11.,4.)
                q=g.tex(raw,'f2');b,k,z=pyramid(g,q,m,levels); initial=g.read(b)[:,:,0]
                recon=g.read(g.draw(TM,'Copy',size,dict(InputTex=k),fmt='f2'))[:,:,0]
                e0=float(initial.sum()); e1=float(recon.sum());err=abs(e1-e0)/e0
                need(e0>0 and e1>0 and err<=.16,f'odd area-weighted bloom drift: {e0} -> {e1}, err {err}')
                actual=codes(g.read(finish(g,n,q,m,b=b,k=k,guard=z,beta=.45)))
                ref=codes(g.read(finish(g,n,q,m,beta=0)));halo=(initial==0)&(actual[:,:,0]>ref[:,:,0]);nHalo=int(halo.sum())
                need(nHalo>0 and np.array_equal(actual[:,:,3],ref[:,:,3]),'empty actual display bloom or alpha changed')
                trials.append(dict(impulse_width=2*half+1,source_sum=e0,redistributed_sum=e1,relative_error=err,halo_pixels=nHalo))
            records.append(dict(extent=list(size),levels=levels,full_dc_error_codes=int(dc),impulses=trials))
    # Adjacent full height sheet: the computed guarded footprint must not move power
    # from the left to the right, with beta>0 and some real, unconstrained bloom elsewhere.
    w,h=259,83;size=(w,h);m0=np.zeros((h,w,4),'f4');m0[:,:,3]=1;m0[:,w//2,0]=1;m=g.tex(m0)
    raw=np.zeros_like(m0);raw[:,:,3]=1;raw[h//3:h//3+5,w//2-4:w//2,:3]=(12,3,1);raw[h//2:h//2+7,27:34,:3]=(12,3,1)
    q=g.tex(raw,'f2');n=g.tex((.18,.18,.18,.39),size=size)
    b,k,z=pyramid(g,q,m,2);on=codes(g.read(finish(g,n,q,m,b=b,k=k,guard=z,beta=.65)));off=codes(g.read(finish(g,n,q,m,beta=0)))
    leak=int(np.max(np.abs(on[:,w//2+1:].astype('i2')-off[:,w//2+1:].astype('i2'))))
    need(leak==0 and np.any(on[:,:90,:3]!=off[:,:90,:3]),'guard let bloom cross a sealed wall or disabled all bloom')
    write_img(out,'bloom-off',off/255);write_img(out,'bloom-on',on/255)
    return dict(pyramids=records,sealed_across_wall_max_delta_code=leak,cutoff_linear=.5,knee=.18)
def sky(g,out):
    size=(257,145); w,h=size; # horizon bottom, upper sky at top, independent A/B EV.
    v=dict(Uv00=(-60,300),UvDu=(125,3),UvDv=(1.5,-322),ZoneLbrt=(-1000,-1000,1000,1000),SkyAir=(0,.7,.045,1))
    records=[]
    for name,state,wind in [('day',(.52,.05,.22,.02),(.11,.3,.1,.18)),('twilight',(-.045,.92,.3,.07),(.11,.3,.1,.18)),('night',(-.45,.02,.1,.53),(.11,.3,.1,.18)),('whiteout',(.28,.2,.96,0),(.11,.3,.9,.98))]:
        native=g.tex((.32,.34,.39,1),size=size)
        t=g.draw(AT,'Sky',size,{},dict(**v,SkyState=state,WindPhase=wind),fmt='f1')
        base=g.read(native)
        presented=g.draw(AT,'PresentSky',size,dict(SkyTex=t),out=native,fmt='f1',blend='premul')
        a=g.read(presented);lum=luma(a)*255
        upper=float(lum[4:h//7,20:-20].mean());horizon=float(lum[-h//6:-5,20:-20].mean())
        need(abs(horizon-upper)>3 and 0<np.ptp(lum) and np.mean(lum)<244,f'sky-only flat/overbright {name}: top/horizon {upper:.2f}/{horizon:.2f}')
        need(np.array_equal(codes(a),codes(g.read(t))),'encoded sky not presented once')
        write_img(out,'sky-'+name,a);write_img(out,'sky-control',base)
        records.append(dict(regime=name,upper_Yprime_codes=upper,horizon_Yprime_codes=horizon,stats=stats(a),wind=wind,sky=state,flakes=0))
    return dict(view=size,affine=v,exposure_EV=0,frozen_seed=17,native_control='synthetic neutral safe background (not historical sky)',measurements=records)
def lifecycle(g):
    # Exercise real EGL/OpenGL FBO handles, attachment creation, rendering, readback,
    # repeated release, partial generation cleanup. These are NOT the MonoGame allocator.
    q=[]
    for i in range(101):
        w,h=31+i%13,27+(i*3)%14;s=(w,h);levels=(0,2,3,4)[i%4];handles=[]
        try:
            t=g.tex(ramp(w,h),'f1');handles.append(t)
            v=g.draw(TM,'Copy',s,dict(InputTex=t),fmt='f1');handles.append(v)
            need(np.array_equal(codes(g.read(v)),codes(g.read(t))),f'stale surface after resize {s}')
            m=g.tex((0,0,0,1),size=s);handles.append(m)
            # Allocated formats use real per-generation sizes and no implicit mipmaps/MSAA.
            for j in range(levels):
                s=HALF(s);o=g.g.texture(s,4,dtype='f2');fb=g.g.framebuffer([o]);handles.extend((o,fb))
                fb.use();fb.clear(.4+i/10,.03,.17,.42); a=g.read(o)
                need(a.shape==(s[1],s[0],4) and abs(float(a[0,0,0])-(.4+i/10))<.011,'wrong generation/storage')
            if i==37: raise ArithmeticError('injected partial generation')
        except ArithmeticError:
            if i!=37:raise
            q.append(i)
        finally:
            g.park.use()
            ids=[h.glo for h in handles]; gltypes=[isinstance(t,gl.Framebuffer) for t in handles]
            for obj in reversed(handles):obj.release();obj.release()
            import ctypes
            lib=ctypes.CDLL('libGL.so.1')
            need(all(not(lib.glIsFramebuffer(ident) if fb else lib.glIsTexture(ident)) for ident,fb in zip(ids,gltypes)),'leaked GL object after generation retirement')
    return dict(real_EGL_generations=101,partial_generation_faults=q,released_names_checked_with='glIsTexture / glIsFramebuffer immediately after every generation',actual_MonoGame_device_reset=None)
def composition_binding(g):
    w,h=79,117;size=(w,h);a=ramp(w,h);d=np.roll(a,(13,7),axis=(0,1))*[5,3,7,0];air=np.roll(a,(5,29),axis=(0,1))*[.08,.12,.19,.56]
    ds=g.tex(d,'f2');af=g.tex(air,'f2');direct=g.read(ds);fog=g.read(af)
    o=g.read(g.draw(TM,'ComposeHdr',size,dict(InputTex=ds,AirTex=af)))
    oracle=direct.copy();oracle[:,:,3]=1-fog[:,:,3];oracle[:,:,:3]=direct[:,:,:3]*oracle[:,:,3:]+fog[:,:,:3]
    err=float(np.max(abs(o-oracle)));need(err<.004,'compose-binding unique input sentinels stale/swapped')
    return dict(extent=size,independent_direct_fog_RGBA16F_max_error=err,receipt='explicit slots s0 / s3; different asymmetric row and column sentinels')
