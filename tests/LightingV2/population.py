"""Actual WeatherParticles.Collect -> actual VostokWeatherBatch indexed bytes -> actual FlakeVS+PS.
Archive crops are backgrounds, NOT reconstructed game frames, historical particles or capture provenance."""
from pathlib import Path
import struct
from collections import deque
import numpy as np
from PIL import Image
from photometry import codes as enc, luma as lum, gl, AT
from gpu import ROOT,digest as snapshot
from gpu import GPU,need
size=(251,167);w,h=size
def components(mask):
 mask=mask.copy();n=0
 for yy,xx in zip(*np.nonzero(mask)):
  if not mask[yy,xx]:continue
  n+=1;todo=deque([(yy,xx)]);mask[yy,xx]=False
  while todo:
   y,x=todo.popleft()
   for dy,dx in ((1,0),(-1,0),(0,1),(0,-1),(1,1),(1,-1),(-1,1),(-1,-1)):
    Y=y+dy;X=x+dx
    if 0<=Y<h and 0<=X<w and mask[Y,X]:mask[Y,X]=False;todo.append((Y,X))
 return n
def population(g,work,out):
 spec=('P','Texture@0:LC SceneLighting@2:LC FlakeAtlas@3:LC V2CabTexture@6:PC','MatrixTransform:M WindSettings:4 MinimumPixels:4 FlakeProfile:4 ParticleTint:4 DebrisPhase:4 V2FlakeMode:1 ZoneWindow:4 MaskBounds:4 FieldExtent:4 LightScreen:4 MaterialPass:1')
 atlas=g.tex(np.fromfile(work/'flake-atlas.rgba','u1').reshape(128,256,4)/255)
 yy,xx=np.indices((h,w));px=12/w;x=-6+(xx+.5)*12/w;y=5-(yy+.5)*8/h
 r=np.zeros((h,w,4),'f4');r[:,:,3]=1;r[:,:,1]=((x>=-2.024)&(x<=2.035)&(y>=-1.03)&(y<=1.175));cab=g.tex(r,'f1')
 field=g.tex((1,0,0,1),size=(512,512));scene=g.tex((.3,.32,.34,1))
 d=dict(MatrixTransform=np.diag([2/12,2/8,1,1]),WindSettings=(9,.3,.5,px),MinimumPixels=(1.85,1.15,1.4,2.1),FlakeProfile=(1.18,.34,.5/512,.5/129),
        ParticleTint=(.966,.98,.997,0),DebrisPhase=(.5,.008,.42,.48),V2FlakeMode=1,ZoneWindow=(-8,-6,8,6),MaskBounds=(-10,10,.05,-.05),FieldExtent=(1,1,1,1),LightScreen=(1,1,2,0),MaterialPass=0)
 ins=dict(Texture=field,SceneLighting=scene,FlakeAtlas=atlas,V2CabTexture=cab)
 cards={}
 # No historical RGBA values leave the local deliverable; crop source/fixed synthetic registration is cited.
 for k,xy in ((1,(1460,190)),(5,(1120,160))):
  f=ROOT/'tests/LightingV2/fixtures'/f'archive-{k}.png'; ir=np.array(Image.open(f).convert('RGB'))
  need(ir.shape==(h,w,3),'archived fixture was resized')
  cards['archive-'+str(k)]=dict(data=np.dstack([ir,np.full_like(ir[:,:,0],255)]),input_sha256=snapshot(f.read_bytes()),crop=(*xy,xy[0]+w,xy[1]+h))
 # Fixed mild night input. Render the CURRENT shipping sky, no stale PNG or historical capture substitution.
 skyvals=dict(Uv00=(-17.9,17.1),UvDu=(36,1.3),UvDv=(.73,-21.65),ZoneLbrt=(-150,-90,150,90),SkyState=(-.42,.02,.15,.82),SkyAir=(0,.35,.009,.84),WindPhase=(.39,-.27,.07,.07))
 sky=g.draw(AT,'Sky',(345,208),{},skyvals,fmt='f1'); final=g.draw(AT,'PresentSky',(345,208),dict(SkyTex=sky),fmt='f1'); crop=enc(g.read(final))[20:20+h,45:45+w,:]
 cards['night-control']=dict(data=crop,input_sha256=snapshot(crop.tobytes()),crop=(45,20,45+w,20+h))
 rows=[];prev={};prevRendered=set()
 for tick in (96,97,98):
  npart,nraw,nrej,ncommon=struct.unpack('<4i',(work/f'population-{tick}.bin').read_bytes()[:16])
  geo=(work/f'population-{tick}.p4t1c4').read_bytes(); ids=np.fromfile(work/f'population-{tick}.ids','<i8')
  need(len(geo)==npart*6*24 and len(ids)==len(set(ids))==npart,'geometry IDs')
  def draw(out,mode=1,safe=None):
   bound=ins if safe is None else dict(ins,SceneLighting=safe)
   return g.draw('weather','ApertureFlakes',size,bound,dict(d,V2FlakeMode=mode),geometry=geo,spec=spec,out=out,blend='straight')
  coverage=g.read(draw(g.tex((0,0,0,0),fmt='f2',size=size)))[:,:,3];mask=coverage>1e-5
  need(mask.sum()>100,'blank population')
  # One reusable FBO & actual production VAO; classify each ID by measured ALPHA, not passing depth samples.
  q=g.prog('weather','ApertureFlakes',spec);p=q.p;gg=g.g
  vb=gg.buffer(geo); attrs=sorted(((p[k].location,k) for k in p if isinstance(p[k],gl.Attribute)))
  vao=gg.vertex_array(p,[(vb,'4f 1f 4f1',*[a[1] for a in attrs])]); ti=gg.texture(size,4,dtype='f2');fb=gg.framebuffer([ti]);fb.use();gg.viewport=(0,0,w,h);gg.disable(gl.BLEND)
  footprints={};q.set(d)
  for tn,(sn,slot,mode) in q.sampler.items():ins[tn].use(slot)
  for i,ident in enumerate(ids):
   rx,ry=struct.unpack_from('<ff',geo,i*144); cx=(rx/12+.5)*w; cy=(.5-ry/8)*h
   x0=max(0,int(cx)-12);y0=max(0,int(cy)-12);x1=min(w,int(cx)+13);y1=min(h,int(cy)+13)
   # Production FlakeVS clamps to a small pixel footprint. Validate the queried crop against full readbacks at interleaved IDs.
   fb.clear(0,0,0,0);vao.render(first=i*6,vertices=6,mode=gl.TRIANGLES)
   data=fb.read(viewport=(x0,y0,max(1,x1-x0),max(1,y1-y0)),components=4,dtype='f2')
   samples=int((np.frombuffer(data,'f2').reshape(-1,4)[:,3]>1e-5).sum())
   if i%43==0:need(samples==int((g.read(ti)[:,:,3]>1e-5).sum()),'ID crop lost projected fragments')
   footprints[int(ident)]=samples
  g.park.use();fb.release();ti.release();vao.release();vb.release()
  visible={id for id,n in footprints.items() if n};intersection=visible&prevRendered
  record=dict(tick=tick,raw_atmospheric=nraw,rejected_id_before_submission=nrej,actual_submitted=npart,actual_submitted_sha256=snapshot(geo),after_projection_ids_visible=len(visible),
      after_projection_ids_no_positive_coverage=npart-len(visible),coverage_integral_pixel=float(coverage.sum()),union_geometric_pixels=int(mask.sum()),
      overlapping_projected_id_areas_sum_pixels=sum(footprints.values()),surviving_ids_in_batch_since_previous=ncommon,surviving_visible_ids_since_previous=len(intersection),
      per_persistent_id_abs_area_change_px_p50_p95=np.percentile([abs(footprints[id]-prev[id]) for id in intersection],[50,95]).tolist() if intersection else None,cards={})
  for name,src in cards.items():
   old=g.read(draw(g.tex(src['data']/255),0));new=g.read(draw(g.tex(src['data']/255),1))
   off=src['data']; yo=lum(off);diff0=abs(lum(enc(old))-yo);diff=lum(enc(new))-yo; changed=abs(diff)>=2
   need((abs(diff[~mask])<.01).all() and int(np.count_nonzero(changed))>10,'global gain or no signal')
   record['cards'][name]=dict(source_sha256=src['input_sha256'],roi=list(src['crop']),underlying_Yprime_p10_p50_p90=np.percentile(yo,[10,50,90]).tolist(),
     new_abs_Yprime_over_covered_p50_p90=np.percentile(abs(diff[mask]),[50,90]).tolist(),new_fraction_abs_delta_ge2=float(changed[mask].mean()),
     legacy_fraction_abs_delta_ge2=float(np.mean(diff0[mask]>=2)),new_connected_components_ge2=components(changed),
     new_white_code_pixels=int(np.count_nonzero((enc(new)[:,:,:3]==255).any(-1)&~(off[:,:,:3]==255).any(-1))),
     control_ROI_outside_particle_mean_abs_delta=float(abs(diff[~mask]).mean()),new_delta_positive_ge2=int((diff>=2).sum()),new_delta_negative_le_minus2=int((diff<=-2).sum()))
   need(record['cards'][name]['new_white_code_pixels']==0,'population introduced new code-255 clipping')
   if out is not None and tick==97:
    for label,arr in [('off',off),('v1',enc(old)),('v2',enc(new))]:
     Image.fromarray(arr[:,:,:3]).save(out/f'p97-{name}-{label}.png')
  rows.append(record);prev=footprints;prevRendered=visible
 return dict(cases=rows,shipping_default_mode=1,incident_source="default retains legacy alpha path + geometry veto, no sampled scene or archive RGB",seed=7735,viewport=[w,h],fixed_EV=0,dither_seed=17,domain="Actual WeatherParticles.Collect, ViewField and VostokWeatherBatch indexed submissions; INPUT backgrounds are historical unfiltered crops, not historical replays. Synthetic night control uses current sky. Pre-native material stage, not a game final.")
