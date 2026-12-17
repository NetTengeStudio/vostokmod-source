from spatial import *
from scipy.ndimage import label
import json,re,base64,io
def beam_optics(g,work,out):
    size=(257,101);w,h=size;wh=HALF(size)
    # Radial/penumbra/portal all read the actual angular transport compiler's rows.
    affine=dict(Uv00=(-.5,2.1),UvDu=(8.95,0),UvDv=(0,-4.2),LampPosRange=(0,0,.4,8),AtlasRow=(2.5/8,1/512,.2,7),
                LampAxisCone=(1,0,-1,-1),LampPowerSide=(8.,2.,.8,0))
    albedo=g.tex((.95,.95,.95,.51),size=size);normal=g.tex((128/255,128/255,.42,3/255),size=size)
    openmask=g.tex((0,0,0,1),size=size);cab=g.tex((0,1,0,1),size=size)
    def light(kind,mask,more=None,dest=None):
        return g.draw(DL,'Light',size,dict(AlbedoTex=albedo,NormalTex=normal,RegionTex=mask,PolarTex=polar(g,work,kind)),
               {**affine,**(more or {})},out=dest,clear=(0,0,0,0) if dest is None else None,blend='add')
    def debug(kind,reg,**p):
        return g.read(g.draw(SH,'ShadowDebug',size,dict(RegionTex=reg,PolarTex=polar(g,work,kind)),{**affine,**p},fmt='f1'))
    a=g.read(light('open',openmask));y=h//2
    xs=-.5+(np.arange(w)+.5)*8.95/w
    def ix(m):return int(np.argmin(abs(xs-m)))
    profile=[float(a[y,ix(x),0]) for x in (.12,.5,1,2,4,6,7.8,7.98,8.3)]
    need(np.all(np.diff(profile)<=0) and profile[-1]==0 and 0<profile[-3]<1e-4,'direct range is not monotone/smooth at R')
    nearR=abs(profile[-3]-profile[-2])/(7.98-7.8);need(nearR<.001,'non-smooth practical radial derivative near R')
    endpoints=[]
    for kind,reg,ext,side in [('open',openmask,True,0),('open',cab,False,0),('sealed',cab,False,0),('pane',cab,True,0),('second',cab,False,0),('open',cab,True,1)]:
        vis=debug(kind,reg,DebugSide=side)
        where=ix(4.1);v=float(vis[y,where,0])
        value=float(g.read(light(kind,reg,{'LampPowerSide':(8.,2.,.8,side)}))[y,where,0]);need((value>0)==ext and (v>0)==ext,f'incorrect optical path {kind}/{side}: {v}, {value}')
        z=light(kind,reg,{'LampPowerSide':(8.,2.,.8,side)})
        z=g.draw(TM,'ComposeHdr',size,dict(InputTex=z,AirTex=g.tex((0,0,0,0),'f2')))
        b,k,guard=pyramid(g,z,reg,2);native=g.tex((.15,.15,.15,.39),size=size)
        display=codes(g.read(finish(g,native,z,reg,b=b,k=k,guard=guard,beta=.55)));v2=int(display[y,where,0]);n=int(codes(g.read(native))[y,where,0])
        need((v2>n)==ext,f'final/bloom incorrectly exposed sealed or hid open {kind}/{side}: {v2} vs {n}')
        endpoints.append(dict(crossing=kind,side=side,receiver='cabin' if reg is cab else 'outside',visibility=v,direct=value,native_code=n,final_code=v2,bloom_requested=True))
    for params in [dict(LampPowerSide=(0.,0.,0.,0.)),dict(LampPosRange=(0,0,0,0)),dict(AtlasRow=(.5/8,1/512,.1,3))]:
        need(not np.any(g.read(light('open',openmask,params))),'unselected/zero-power light leaked')
    nub=g.read(light('open',openmask,{'LampPosRange':(float(xs[ix(0)]),0,0,8),'AtlasRow':(2.5/8,1/512,0,5)}))
    need(np.isfinite(nub).all() and nub.max()<=1024,'near-zero radius/distance')
    tip=debug('tip',openmask); widths={}
    for x in (2.3,4.,6.0):
        v=tip[:,ix(x),0]; widths[str(x)]=int(np.count_nonzero((v>.02)&(v<.98)))
    need(widths['6.0']>widths['2.3'] and widths['2.3']>0,'penumbra does not grow with receiver distance')
    # Slow rotating diagonal optical cone, separate from the roof. Register the .5 crossing
    # to the continuous physical cone. Report trajectory error and worst frame-to-frame jump.
    # Divide by same emitter's measured omnidirectional result, not an exposure/screen change.
    theta0=.14;thetaIn=.035;thetaOut=.18; c0=math.cos(thetaIn); c1=math.cos(thetaOut);thetaHalf=math.acos((c0+c1)/2)
    x=ix(4.0); trace=[]; analytic=[]
    for k in range(19):
        theta=theta0+.00093*k; vec=(math.cos(theta),math.sin(theta),c0,c1)
        proj=g.read(light('open',openmask,{'LampAxisCone':vec}))[:,:,0]
        r=proj[:,x]/np.maximum(a[:,x,0],1e-12); ids=np.flatnonzero((r[:-1]<.5)&(r[1:]>=.5))
        need(ids.size==1,'stair-beam: missing diagonal half-power contour')
        j=ids[0];hit=j+.5+(.5-r[j])/(r[j+1]-r[j]); y0=xs[x]*math.tan(theta+thetaHalf);ref=h*(2.1-y0)/4.2
        trace.append(float(hit));analytic.append(ref)
        if k in (0,18):write_img(out,'diagonal-beam-'+str(k),np.clip(proj,0,1))
    e=np.abs(np.array(trace)-analytic);dr=np.diff(trace)-np.diff(analytic)
    need(e.max()<=1 and abs(dr).max()<.30 and trace[-1]<trace[0]-.9,'stair-beam: spatial/temporal contour not smooth')
    # Medium extinction independent of 0,1,5 beams, both normal and invalid/boundary optical cases.
    prm={**affine,'Uv00':(-2,1.3),'UvDu':(5,.12),'UvDv':(.06,-2.6),'WeatherWindow':(1/7,1/5,1,1),'GustWindow':(1/5,1/3,1,1)}
    wt=g.tex((1,.2,.3,1),size=(7,5));gt=g.tex((.5,),'f4',(5,3))
    medium=dict(RegionTex=openmask,WeatherTex=wt,GustTex=gt)
    air_samples=[]
    for sig,gphase,steps in [(0,.85,12),(.055,-.85,4),(.055,.85,12),(.055,.3,0)]:
        ps={**prm,'March':(steps,.43,0,6),'MediumOptics':(sig,.94,gphase,6)};hf=g.draw(VB,'Medium',wh,medium,ps);baseline=g.read(hf)
        for k in range(5):g.draw(VB,'Beam',wh,{**medium,'PolarTex':polar(g,work,'open')},ps,out=hf,blend='add')
        final=g.read(hf);need(np.isfinite(final).all() and final.min()>=0 and np.array_equal(final[:,:,3],baseline[:,:,3]),'emitter changed extinction/finite HG')
        positive=float((final[:,:,:3]-baseline[:,:,:3]).max());need((positive>0)==(sig>0 and steps>0),'σ=0 / zero march / live beam physical gating')
        air_samples.append(dict(extinction=sig,g=gphase,steps=steps,five_beams_extra_RGB_peak=positive,alpha_difference=0))
    return dict(range_m=[.12,.5,1,2,4,6,7.8,7.98,8.3],direct_red_at_range=profile,near_range_difference_quotient_per_m=nearR,portal_cases=endpoints,penumbra_width_px=widths,diagonal_slow_sweep=dict(actual_px=trace,reference_px=analytic,max_spatial_error_px=float(e.max()),max_error_in_interframe_motion_px=float(abs(dr).max()),camera_still=True,frames=len(trace)),medium=air_samples)
def photometry(g,work,out):
    size=(213,107);w,h=size; m=np.zeros((h,w,4),'f4');m[:,:,3]=1;m[:,:176,0]=1;regs=g.tex(m)
    albedo=g.tex((1,1,1,103/255),size=size);normData=np.empty((h,w,4),'f4');normData[:]=(128/255,128/255,.65,3/255);normData[:,176:,3]=0;norm=g.tex(normData);portal=polar(g,work,'open')
    v=dict(Uv00=(-3,2),UvDu=(6,.24),UvDv=(.17,-4))
    ps=dict(**v,AtlasRow=(2.5/8,1/512,.1,5),LampAxisCone=(1,0,-1,-1))
    dset=dict(AlbedoTex=albedo,NormalTex=norm,RegionTex=regs,PolarTex=portal)
    rows=[]
    for energy in (1.,10.):
        d=None
        for i in range(5):
            p={**ps,'LampPosRange':(-.7+i*.23,-.27+i*.09,.53,5),'LampPowerSide':(energy*5,energy*1.5,energy*.45,0)}
            d=g.draw(DL,'Light',size,dset,p,out=d,clear=(0,0,0,0) if d is None else None,blend='add')
        real=g.read(d);peak=float(real[:,:,0].max());hue=real[:,:,:3][real[:,:,0]>.4];ratio=np.median(hue[:,1:]/hue[:,:1],axis=0)
        need(peak>1. and np.max(np.abs(ratio-np.array([.30,.09])))<.004 and not real[:,:,3].any(),'nonlinear/additive alpha/color issue')
        field=dict(RegionTex=regs,WeatherTex=g.tex((.87,.12,.08,1),size=(9,7)),GustTex=g.tex((.5,),'f4',(5,3)))
        pp={**ps,'WeatherWindow':(1/9,1/7,1,1),'GustWindow':(1/5,1/3,1,1),'MediumOptics':(.04,.94,.33,6)}
        half=g.draw(VB,'Medium',HALF(size),field,pp)
        g.draw(VB,'Beam',HALF(size),{**field,'PolarTex':portal},{**pp,**p,'March':(8,.4,0,6)},out=half,blend='add')
        fog=g.draw(VB,'Reconstruct',size,dict(HalfTex=half,RegionTex=regs))
        q=g.draw(TM,'ComposeHdr',size,dict(InputTex=d,AirTex=fog));b,k,z=pyramid(g,q,regs,3,material=norm)
        need(g.read(b)[:,:,:3].max()>0 and g.read(k)[:,:,:3].max()>0,'HDR bright pyramid empty')
        for nativecode in (0,123,128,255):
            n=g.draw(TM,'Copy',size,dict(InputTex=albedo),fmt='f1');amp=nativecode/255
            g.draw(TM,'Copy',size,dict(InputTex=g.tex((amp,amp,amp,1))),out=n,blend='native-surrogate')
            off=g.read(n);show=g.read(finish(g,n,q,regs,guard=z,b=b,k=k));need(np.isfinite(show).all() and np.array_equal(codes(off[:,:,3]),codes(show[:,:,3])),'native alpha was altered by optics')
            expected=min(255,2*nativecode);need(np.all(codes(off[:,:,0])==expected),'native Color x2 surrogate wrong')
            if nativecode<128:need(codes(show[:,:,:3]).max()<255,'owned-on-uncapped-native generated white')
            r=dict(five_source_input_scale=energy,native_amplitude_code=nativecode,direct_FP16_peak=peak,direct_green_red=float(ratio[0]),direct_blue_red=float(ratio[1]),baseline=stats(off),after=stats(show),alpha_byte=103,bloom_hdr_peak=float(g.read(b)[:,:,:3].max()))
            if energy==10 and nativecode==0: write_img(out,'five-practicals-off',off);write_img(out,'five-practicals-on',show)
            rows.append(r)
    need(rows[-1]['direct_FP16_peak']/rows[0]['direct_FP16_peak']>9.9,'10x was silently clamped in HDR')
    # Fixed T=1 identity with actual encoded high-code native anchor and alpha of every texel.
    n=g.tex(ramp(w,h));q=g.tex((0,0,0,1),'f2',size)
    need(np.array_equal(codes(g.read(finish(g,n,q,regs))),codes(g.read(n))),'zero-contribution RGBA identity failed')
    white=g.tex((1,1,1,1),'f2',size);absent=g.tex((0,0,0,0),size=size)
    need(np.array_equal(codes(g.read(finish(g,n,white,absent))),codes(g.read(n))),'out-of-zone native bytes modified')
    # Chromatic hue after the shoulder: neutral anchor dropout is accounted for in *linear*,
    # not a false sRGB-code ratio. Compare actual GPU-encoded values to known input hue.
    lumas=[]; hue_errors=[]
    for e in (.05,.2,1,5,50,500):
        n=g.tex((.12,.12,.12,.4),size=size);q=g.tex((e,.3*e,.09*e,1),'f2',size)
        a=g.read(finish(g,n,q,regs,beta=0));pix=a[:,:,:3].reshape(-1,3).mean(axis=0)
        dec=lambda c:np.where(c<=.04045,c/12.92,((c+.055)/1.055)**2.4)
        rel=dec(pix)-dec(g.read(n)[0,0,:3]);hue_errors.append(float(abs(rel[1:]/rel[0]-[.3,.09]).max()))
        lumas.append(float(pix@Y));need(codes(a[:,:,:3]).max()<255,'filmic shoulder clipped')
    need(min(np.diff(lumas))>=-.0001 and max(hue_errors)<.017,'hue/monotonic scalar shoulder')
    return dict(full_chain=rows,material='white snow; 5 profiled independent synthetic practicals; true linear FP16; fog, nonempty bright pyramid, UNORM8 quantization; native x2 fixed-function surrogate not game effect',shoulder_monotonic_Y=lumas,linear_hue_max_errors=hue_errors)
