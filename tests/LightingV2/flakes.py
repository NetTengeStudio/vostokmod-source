from emitters import *
from gpu import ROOT
FLAKE=('P','Texture@0:LC SceneLighting@2:LC FlakeAtlas@3:LC V2CabTexture@6:PC',
       'MatrixTransform:M DebrisPhase:4 WindSettings:4 MinimumPixels:4 FlakeProfile:4 ParticleTint:4 V2FlakeMode:1 ZoneWindow:4 MaskBounds:4 FieldExtent:4 LightScreen:4 MaterialPass:1')
def archive_source(num):
    s=(ROOT/'docs/change-visualization/modules/arch_and_lighting.js').read_text()
    m=re.search(r'const ARCHIVE=Object\.freeze\((\{.*?\})\);',s,re.S);need(m,'archived image registry missing')
    return json.loads(m[1])[str(num)]
def flakes(g,work,out):
    atlas=g.tex(np.fromfile(work/'flake-atlas.rgba','u1').reshape(128,256,4)/255)
    rows=[];trajectory=[]
    def render(bg,tag,archive=None):
        h,w=bg.shape[:2];size=w,h;src=g.tex(bg); clear=g.read(src)
        m=np.diag([2/(w*.025),2/(h*.025),1,1]).astype('f4')
        pars=dict(MatrixTransform=m,WindSettings=(0,0,0,.025),FlakeProfile=(1.18,.34,.5/16,.5/17),MinimumPixels=(1.85,1.15,1.4,2.1),
            ParticleTint=(.84,.89,.98,0),DebrisPhase=(0,0,1,1),V2FlakeMode=1,ZoneWindow=(-60,-60,60,60),
            MaskBounds=(-50,50,.01,-.01),FieldExtent=(1,1,1,1),MaterialPass=0,LightScreen=(1,1,1,0))
        safe=bg.copy();safe[:,:,3]=1 # verified physical ray: distinct immutable texture; never sample the output target
        region=g.tex((0,0,0,1),size=size);tset=dict(Texture=g.tex((1,0,0,1),size=(16,16)),SceneLighting=g.tex((.32,.42,.25,1),size=size),FlakeAtlas=atlas,V2CabTexture=region)
        def fl(geom,op,out=None,override=None,tex=None):
            return g.draw('weather','ApertureFlakes',size,tex or tset,{**pars,**(override or {})},fmt='f2' if out is None else 'f1',out=out,geometry=geom,
                          clear=(0,0,0,0) if out is None else None,blend='straight' if op else None,spec=FLAKE)
        for tick in range(3):
            vb=(work/f'flake-{tick}.p4t1c4').read_bytes();need(len(vb)==6*24,'no real VostokWeatherBatch recording')
            data=g.read(fl(vb,False));cov=data[:,:,3];visible=cov>.0005; centre=cov>=.085
            ncent=int(centre.sum());nobs=int(visible.sum());peak=float(cov.max());area=float(cov.sum())
            need(nobs>0 and ncent>0 and .085<=peak<=.105,'no-flakes: source .10 projected coverage absent/wrong')
            plate=g.draw(TM,'Copy',size,dict(InputTex=src),fmt='f1')
            show=g.read(fl(vb,True,plate));Yref=luma(codes(clear));Ytest=luma(codes(show));d=np.abs(Ytest-Yref)
            md=float(np.median(d[centre])); assert_density=float(np.mean(d[visible]>=1.999))
            need(int(np.count_nonzero(d[~visible]>1.0001))==0,'scene-wide flake darkening')
            control=float(abs((Ytest-Yref)[~visible].mean()));need(control<=1 and abs(show[0,0,3]-clear[0,0,3])<.001,'pre-effect reference ROI drift/alpha')
            if tag in ('card-64','card-128'):need(md>=1.999,'no-flakes: insufficient dark centre separation '+str(tag)+f' ({md})')
            clip0=stats(clear)['any_rgb_eq255'];clip1=stats(show)['any_rgb_eq255'];need(clip1<=clip0,'flake increased clipping')
            xx=float(np.sum(cov*np.arange(w)[None,:])/area);yy=float(np.sum(cov*np.arange(h)[:,None])/area)
            if tag=='card-245':trajectory.append(dict(stable_fixture_ID=42,tick=tick,centre_px=[xx,yy],coverage_peak=peak,area_px=area))
            row=dict(plate=tag,tick=tick,stable_ID=42,submitted_by_production_batch=1,rejected_by_raster=0,covered_quads=1,
                     fragment_area_px=nobs,integral_alpha_px=area,coverage_peak=peak,centre_pixels=ncent,median_abs_delta_Yprime_centre_codes=md,
                     covered_fraction_delta_ge2=assert_density,connected_components_delta_ge2=int(label((d>=1.999)&visible)[1]),
                     control_ROI_delta_mean_codes=control,before=stats(clear),after=stats(show),archived_fixture=archive)
            rows.append(row)
            if tick==1:
                if tag in ('card-245','card-64','archive-1','archive-5'):
                    write_img(out,'flakes-'+tag+'-off',clear);write_img(out,'flakes-'+tag+'-on',show)
                v1=g.draw(TM,'Copy',size,dict(InputTex=src),fmt='f1');old=g.read(fl(vb,True,v1,{'V2FlakeMode':0}))
                row['old_mode_same_vertices_delta_median_codes']=float(np.median(abs(luma(codes(old))-Yref)[centre]))
                # No certified source -> mode 1 retains the original grain. Mode 2 with
                # nonopaque/ineligible input must not invent a bright background.
                ideal=g.draw(TM,'Copy',size,dict(InputTex=src),fmt='f1')
                experiment=g.read(fl(vb,True,ideal,{'V2FlakeMode':2},{**tset,'SceneLighting':g.tex(safe)}))
                med2=float(np.median(np.abs(luma(codes(experiment))-Yref)[centre]))
                invalid=safe.copy();invalid[:,:,3]=0;dst=g.draw(TM,'Copy',size,dict(InputTex=src),fmt='f1')
                rejected=g.read(fl(vb,True,dst,{'V2FlakeMode':2},{**tset,'SceneLighting':g.tex(invalid)}))
                need(np.array_equal(codes(show),codes(old)) and np.array_equal(codes(rejected),codes(old)),'uncertified directional background altered V1 colour')
                if tag in ('card-64','card-128'):need(np.array_equal(codes(experiment),codes(old)),'unjustified grey/night darkening')
                if tag in ('card-245','card-249','card-250'):need(med2>=md+1.5,'white-card injected experimental response missing')
                if tag=='card-245':write_img(out,'flakes-card-245-m2-ideal',experiment)
                row['experiment_mode2_exact_injected_plate_median_delta_codes']=med2
                row['mode1_and_invalid_ray_preserved_old_RGBA']=True
                closed=g.tex((1,0,0,1),size=size); blocked=g.read(fl(vb,False,tex={**tset,'V2CabTexture':closed}))
                need(blocked[:,:,3].max()==0,'covered steel did not reject flake')
                row['sealed_control']=dict(submitted=1,fully_rejected=1,covered=0)
    for code in (64,128,245,249,250):
        bg=np.empty((43,67,4),'f4');bg[:]=[code/255]*3+[.79];render(bg,'card-'+str(code))
    for k in (1,5):
        orig=archive_source(k); im=np.asarray(Image.open(io.BytesIO(base64.b64decode(orig['data'].split(',')[1]))).convert('RGBA'))/255
        h,w=im.shape[:2];ph,pw=min(43,h-(h%2==0)),min(67,w-(w%2==0)); y0,x0=(h-ph)//2,(w-pw)//2;crop=im[y0:y0+ph,x0:x0+pw].astype('f4')
        render(crop,'archive-'+str(k),dict(frame=k,crop_xywh=[orig['x']+x0,orig['y']+y0,pw,ph],real_original_input=True,native_build_unknown=True))
    dx=np.diff([f['centre_px'][0] for f in trajectory]);need(max(abs(dx-1))<.08,'stable ID discontinuity')
    return dict(shipping_default_mode=1,experimental_ideal_card_mode=2,coverage_source='compiled production WeatherPainter.BuildFlakeAtlas; production VostokWeatherBatch.Upload and Draw recording device -> real submitted 24-byte vertices/triangle indices -> translated FlakeVS + FlakePS; 1 scripted particle, not a live particle count',cards=rows,temporal=trajectory,post_capture_real_game_pair=None)
