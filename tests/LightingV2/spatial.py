"""Archived #7 (roof) and #12 (haze) have independent controls and metrics. No native captures."""
import math,json
import numpy as np
from photometry import *
def affine(w,h,zoom,roll,shift):
    c,s=math.cos(roll),math.sin(roll)
    B=np.array([[w/(21*zoom)*c,w/(21*zoom)*s],[h/(21*zoom)*s,-h/(21*zoom)*c]])
    O=np.array([shift,.11])-np.array([.5,.5])@B;X=np.linalg.inv(B)@np.diag([2,-2]);m=np.eye(4);m[:2,:2]=X;m[3,:2]=-O@X+[-1,1]
    return O,B,m
def coord(s,O,B):
    w,h=s; yy,xx=np.indices((h,w)); u=(xx+.5)/w;v=(yy+.5)/h
    return O+np.stack([u,v],axis=2)@B
def geom_quad(ab):
    xs=np.array(ab,'f4');attrs=np.c_[xs,np.zeros(4),[[0,0],[1,0],[0,1],[1,1]]]
    return attrs[[0,1,2,2,1,3]].astype('f4')
def polar(g,work,kind):
    r=np.fromfile(work/('polar-'+kind+'.float4'),'<f4').reshape(1,512,4); # SDK Upload via actual ShadowPolar
    a=np.zeros((8,512,4),'f4')
    a[2]=r[0] # neighbouring/other rows intentionally invalid, no row bleed
    return g.tex(a,'f4')
def contour(mask,analytic):
    # Compare line intersection at 50% coverage with geometric pixel-edge coordinates.
    err=[]
    for x,y0 in enumerate(analytic):
        k=np.flatnonzero((mask[:-1,x]>=.5)&(mask[1:,x]<.5))
        if y0<2 or y0>=mask.shape[0]-2:continue
        need(k.size==1,'no unique roof crossing in an interior column')
        j=k[0];hit=j+.5+(mask[j,x]-.5)/(mask[j,x]-mask[j+1,x]);err.append(abs(hit-y0))
    need(len(err)>.65*mask.shape[1],'roof absent from most columns')
    return float(np.percentile(err,95))
def roof(g,work,out):
    real=json.loads((work/'geometry.json').read_text());offsets=np.array(real['offsets'])
    need(offsets.shape==(8,2),'missing actual subpixel positions')
    log=[];poly=geom_quad([(-20,25),(20,25),(-20,5.12),(20,-4.88)])
    at=polar(g,work,'roof');base={}
    for size,zoom,roll in (((173,113),1.27,.13),((129,191),.87,-.102)):
      w,h=size
      for phase in (0.,.31,.72):
        O,B,oracle=affine(w,h,zoom,roll,phase/21)
        view=next(r for r in real['views'] if (r['w'],r['h'],r['phase'])==(w,h,phase))
        m=np.array(view['matrix']);need(np.max(np.abs(m-oracle))<3e-6,'production geometry transform does not match independent rolled view')
        p=coord(size,O,B);params=dict(Uv00=tuple(O),UvDu=tuple(B[0]),UvDv=tuple(B[1]),ZoneLbrt=(-24,-24,24,24))
        lo=g.tex((0,0,0,0),'f1',size);hi=g.tex((0,0,0,0),'f1',size)
        for i,jitter in enumerate(offsets):
            jittered=m.copy();jittered[3,:2]+=[-2*jitter[0]/w,2*jitter[1]/h]
            g.draw(SH,'MaskGeometry',size,{},dict(WorldToClip=jittered,Payload=(1,0,0,1)),out=lo if i<4 else hi,fmt='f1',geometry=poly,channels=[j==i%4 for j in range(4)])
        mask=g.draw(SH,'Zone',size,dict(SampleLoTex=lo,SampleHiTex=hi),params,fmt='f1')
        cov=g.read(mask)[:,:,0];C=O[1]+.25*O[0]-.12;du=B[0,1]+.25*B[0,0];dv=B[1,1]+.25*B[1,0]
        analytic=h*(-C-du*(np.arange(w)+.5)/w)/dv
        p95=contour(cov,analytic)
        need(p95<=1 and int(((cov>0)&(cov<1)).sum())>w//2,f'roof material edge failed independent analytic reference: {p95}')
        far_above=p[:,:,1]+.25*p[:,:,0]-.12>.45
        need(np.all(cov[far_above]==1),'opaque roof lost solid coverage')
        direct_params={**params,'AtlasRow':(2.5/8,1/512,.04,5),'LampPosRange':(0,-1.8,.5,8),'LampPowerSide':(4,2,1,0)}
        sm=g.draw(SH,'ShadowDebug',size,dict(RegionTex=mask,PolarTex=at),direct_params,fmt='f1')
        albedo=g.tex((.73,.71,.67,.49),size=size);normal=g.tex((128/255,128/255,.45,0),size=size)
        normal=g.draw(SH,'NormalGeometry',size,dict(NormalTex=g.tex((128/255,128/255,1,1))),dict(WorldToClip=m,Payload=(1/255,.6,0,1)),geometry=poly,out=normal,fmt='f1')
        direct=g.draw(DL,'Light',size,dict(AlbedoTex=albedo,NormalTex=normal,RegionTex=mask,PolarTex=at),direct_params,clear=(0,0,0,0),blend='add')
        d=g.read(direct);dmax=float(d[:,:,:3][far_above].max());need(dmax==0 and np.max(d[:,:,:3])>0,'deep interior leak / no illumination outside fixture roof')
        for ns in (.5,.25):
            nw,nh=int(w*ns),int(h*ns);co=coord((nw,nh),O,B);nativemask=co[:,:,1]+.25*co[:,:,0]>.12
            raw=np.zeros((nh,nw,4),'f4');raw[:,:,:3]=np.where(nativemask[:,:,None],.21,.48);raw[:,:,3]=1
            coarse=g.tex(raw); native=g.draw(TM,'Copy',size,dict(InputTex=albedo),fmt='f1')
            g.draw(TM,'Copy',size,dict(InputTex=coarse),out=native,blend='native-surrogate')
            air=g.tex((0,0,0,0),'f2',size)
            q=g.draw(TM,'ComposeHdr',size,dict(InputTex=direct,AirTex=air))
            show=g.read(finish(g,native,q,mask));ref=g.read(native)
            native_coverage=(.48-g.read(g.draw(TM,'Copy',size,dict(InputTex=coarse),fmt='f2'))[:,:,0])/.27
            native_p95=contour(native_coverage,analytic)
            seen=p95; key=(size,phase);need(key not in base or base[key]==seen,'full mask depended on native map scale');base[key]=seen
            log.append(dict(view=size,native_scale=ns,cam_world2clip=m.tolist(),phase_px=phase,zoom=zoom,roll_rad=roll,material_contour_error_p95_px=seen,native_coarse_surrogate_contour_p95_px=native_p95,material_partial_pixels=int(((cov>0)&(cov<1)).sum()),deep_interior_external_power_max=dmax,display=stats(show),fixed_EV=0))
            if size==(173,113) and ns==.25 and phase==.31:
                for keya,arr in [('roof-native-coarse',g.read(coarse)),('roof-native-only',ref),('roof-material',cov),('roof-shadow',g.read(sm)),('roof-normal',g.read(normal)),('roof-polar',g.read(at)),('roof-direct',d),('roof-display',show),('roof-albedo',g.read(albedo)),('roof-air-zero-control',g.read(air))]:write_img(out,keya,arr)
    return dict(cases=log,registered_reference='analytic intersection against unblurred slanted physical polygon, local metres; 8 standard rotated subpixel positions',safe_background=None,native_LightMap='analytically staged coarse texture, no game',native_LOS=None,native_post_LOS=None,first_defective_pass_historical=None)
def haze(g,work,out):
    size=(512,41);wh=HALF(size);w,h=size;records=[]
    params=dict(Uv00=(0,1),UvDu=(1,0),UvDv=(0,-1),WeatherMap=(1,-1,0,1),GustMap=(1,-1,0,1),WindPhase=(0,0,0,0),MediumOptics=(.062,.94,.47,6),SkyRgb=(.15,.22,.35),
         WeatherWindow=(1/32,1/8,1,1),GustWindow=(1/17,1/9,1,1),HalfTexel=(1/wh[0],1/wh[1]))
    def render(r,field,gust,ps):
        mt=g.tex(r); f=g.tex(field);gt=g.tex(gust,'f4')
        half=g.draw(VB,'Medium',wh,dict(RegionTex=mt,WeatherTex=f,GustTex=gt),ps)
        full=g.draw(VB,'Reconstruct',size,dict(RegionTex=mt,HalfTex=half),ps)
        return half,full,mt
    orig=np.zeros((h,w,4),'f4');orig[:,:,3]=1
    for rampOn in (False,True):
      for gustOn in (False,True):
       for shift in (-.37,0,.49):
        field=np.zeros((8,32,4),'f4');field[:,:,0]=np.linspace(0,1,32) if rampOn else .60;field[:,:,3]=1
        gust=np.full((9,17,1),.5,'f4')
        if gustOn:gust[:,:,0]=np.linspace(.28,.74,17)
        ps={**params,'WeatherMap':(1,-1,shift/w,1)}
        half,full,mt=render(orig,field,gust,ps);a=g.read(full);curve=a[h//2,:,3].astype('f8');delta=np.diff(curve); mx=float(abs(delta).max())
        roi=curve[12:-12];need(np.isfinite(curve).all() and (abs(delta[12:-12]).max()<.02) and (not rampOn or np.ptp(roi)>.15),'haze smooth 512px ramp absent/quantized')
        # Field extension is not invented outside observed cells; tested separate from the
        # freely shifted sampling grid. Top/bottom and left/right crop remain fixed.
        need(mx<.02,'haze full-width edge unexpectedly discontinuous')
        q=g.draw(TM,'ComposeHdr',size,dict(InputTex=g.tex((0,0,0,0),'f2'),AirTex=full))
        n=g.tex((.3,.3,.3,.68),size=size);display=g.read(finish(g,n,q,mt));codesY=luma(codes(display)); interior=np.s_[:,12:-12]
        ripple=float(np.ptp(codesY[interior])); need(rampOn or gustOn or ripple<=1.00001,'constant-card ripple >1 display code')
        x=np.arange(len(delta));excess=delta-delta.mean()
        spectrum={str(k):float(abs(np.sum(excess*np.exp(-2j*np.pi*x/k)))/len(x)) for k in (4,8,16,20)}
        records.append(dict(aperture_ramp=rampOn,swept_gust=gustOn,phase_px=shift,max_adjacent_alpha_full_512=mx,continuously_observed_interior_max=float(abs(delta[12:-12]).max()),delta_p50_95_99=np.percentile(abs(delta),[50,95,99]).tolist(),phase_spectrum_at_period_px=spectrum,Yprime_code_range_observed=ripple))
        if rampOn and not gustOn and shift==0:
            write_img(out,'haze-ramp',a[:,:,3]);write_img(out,'haze-display',display);write_img(out,'haze-off',g.read(n))
    # Hard domain is independent of the continuous air grid. A half-resolution
    # foreground haze may not be reconstructed on the back of a wall. Real outdoor
    # air on the opposite side and a verified gap are positive controls.
    mask=orig.copy();mask[:,207:239,0]=1; mask[:,239:304,1]=1;mask[14:28,207:304,0:3]=0
    f=np.zeros((8,32,4),'f4');f[:,:,0]=.8;f[:,:,3]=1
    half,full,reg=render(mask,f,np.full((9,17,1),.5,'f4'),params);a=g.read(full);hole=float(a[18:23,255:275,3].min())
    closed=float(np.max(a[1:11,244:290]));need(closed==0 and hole>0 and a[1,400,3]>0,'haze leaked/stopped through genuine geometric open corridor')
    # Synthetic LOS toggle changes NONE of Medium/Reconstruct inputs. In-game
    # changed limits/final post-LOS cannot be claimed from this private pass.
    write_img(out,'haze-domain',a[:,:,3])
    return dict(input_description='512 output px; actual shipping half-res medium + side-constrained reconstruction; independent gust and field phase.',rows=records,sealed_interior_peak=closed,open_aperture_min_alpha=hole,actual_native_LOS_toggle=None)
