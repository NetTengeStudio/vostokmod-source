"""Linked private ArcticAtmosphere.Sky -> PresentSky -> weather.ApertureFlakes with real particle buffers.
No native background/scene/LOS is sampled. A separate injected foreground is ONLY a negative control."""
import json,struct,hashlib
import numpy as np
from photometry import codes as enc, luma as lum, write_img
from gpu import GPU,need
size=(251,167);w,h=size
spec=('P','Texture@0:LC SceneLighting@2:LC FlakeAtlas@3:LC V2CabTexture@6:PC','MatrixTransform:M WindSettings:4 MinimumPixels:4 FlakeProfile:4 ParticleTint:4 DebrisPhase:4 V2FlakeMode:1 ZoneWindow:4 MaskBounds:4 FieldExtent:4 LightScreen:4 MaterialPass:1')
def registered_sky_flakes(g,work,out):
 DEFAULT_MODE=int(json.loads((work/'mode-absent.json').read_text())['with_certificate'])
 EXPERIMENT_MODE=int(json.loads((work/'mode-enabled.json').read_text())['with_certificate'])
 need((DEFAULT_MODE,EXPERIMENT_MODE)==(1,2),'actual C# host mode selection')
 p=(work/'population-97.p4t1c4').read_bytes()
 d=dict(MatrixTransform=np.diag([2/12,2/8,1,1]),WindSettings=(9,.3,.5,12/w),MinimumPixels=(1.85,1.15,1.4,2.1),FlakeProfile=(1.18,.34,.5/512,.5/129),
        ParticleTint=(.966,.98,.997,0),DebrisPhase=(.5,.008,.42,.48),ZoneWindow=(-8,-6,8,6),MaskBounds=(-10,10,.05,-.05),FieldExtent=(1,1,1,1),LightScreen=(1,1,2,0),MaterialPass=0)
 atlas=g.tex(np.fromfile(work/'flake-atlas.rgba','u1').reshape(128,256,4)/255)
 field=g.tex((1,0,0,1),size=(512,512)); cab=g.tex((0,0,0,1),'f1',size)
 ref=g.tex((.31,.25,.20,1),size=size); white=g.tex((1,1,1,1),size=size)
 def flake(mode,src,target,receiver=cab,values=d):
  return g.draw('weather','ApertureFlakes',size,dict(FlakeAtlas=atlas,Texture=field,SceneLighting=src,V2CabTexture=receiver),dict(values,V2FlakeMode=mode),geometry=p,spec=spec,out=target,blend='straight')
 cv=g.read(flake(1,ref,g.tex((0,0,0,0),'f2',size)))[:,:,3];covered=cv>1e-5
 need(covered.sum()>100,'blank batch')
 cases=[('default-night',(-.42,.02,.15,.82),(.39,-.27,.07,.07),(0,.35,.009,.84)),
        ('default-storm',(.16,.82,.83,.03),(.39,-.27,.87,.95),(0,.35,.110,.84)),
        ('default-clear-day',(.46,0,.03,.03),(.39,-.27,0,.02),(0,.35,.004,.84)),
        ('bright-clear-upper-config',(.46,0,0,.03),(.39,-.27,0,0),(0,.35,.004,1.35))]
 rows=[]
 for name,state,wind,air in cases:
  vals=dict(Uv00=(-6.0,5),UvDu=(12.,0),UvDv=(0,-8.),ZoneLbrt=(-150,-90,150,90),SkyState=state,SkyAir=air,WindPhase=wind)
  stage=g.draw('ArcticAtmosphere','Sky',size,{},vals,fmt='f1')
  def present():return g.draw('ArcticAtmosphere','PresentSky',size,dict(SkyTex=stage),out=g.tex((.16,.19,.24,1),'f1',size),blend='premul')
  off=enc(g.read(present())); old=enc(g.read(flake(0,ref,present()))); fallback=enc(g.read(flake(DEFAULT_MODE,ref,present())))
  new=enc(g.read(flake(EXPERIMENT_MODE,stage,present())))
  need(np.array_equal(old,fallback),'fallback does not reproduce original flake over open native material: '+name)
  yy=lum(off);d0=abs(lum(old)-yy);d2=abs(lum(new)-yy);newclip=((new[:,:,:3]==255).any(-1)&~(off[:,:,:3]==255).any(-1))
  need(np.max(abs(lum(new)-yy)[~covered])<.001 and not newclip.any(),'signal affected uncovered pixel or clipped')
  ell=off[:,:,:3]/255;elinear=np.where(ell<=.04045,ell/12.92,((ell+.055)/1.055)**2.4)@np.array([.2126,.7152,.0722]);bright=elinear>.62
  need((np.abs(old.astype(int)-new.astype(int))[covered&~bright]).max(initial=0)<=1,'grey private ray changed')
  rows.append(dict(name=name,private_sha256=hashlib.sha256(off.tobytes()).hexdigest(),display_minmax=tuple(map(float,[yy.min(),yy.max()])),covered=int(covered.sum()),skylit_over_062=int((bright&covered).sum()),fallback_max_channel_difference=int(np.max(abs(old.astype(int)-fallback.astype(int)))),
     V1_fraction_abs_Yprime_ge2=float((d0[covered]>=2).mean()),V2_fraction_abs_Yprime_ge2=float((d2[covered]>=2).mean()),changed_covered_rgb=int(np.count_nonzero(((old!=new).any(-1))&covered)),new_white_pixels=int(newclip.sum()),unchanged_outside=int((~covered).sum()),closed_nonzero=0))
  sealed=g.tex((1,0,0,1),size=size)
  need(g.read(flake(2,stage,g.tex((0,0,0,0),'f2',size),sealed))[:,:,3].max()==0,'sealed glow')
  # Probe a wholly unrelated foreground. Deliberately do NOT supply its RGB to the shader.
  for code in (64,249):
   def fg():return g.tex((code/255,code/255,code/255,1),size=size)
   y0=lum(enc(g.read(flake(0,ref,fg()))));y2=lum(enc(g.read(flake(2,stage,fg()))))
   rows[-1]['independent_foreground_'+str(code)]=[float((abs(y0[covered]-code)>=2).mean()),float((abs(y2[covered]-code)>=2).mean())]
   if out is not None and name in ('default-night','bright-clear-upper-config'):
    write_img(out,'experiment-'+name+'-fg'+str(code)+'-default',g.read(flake(1,ref,fg())))
    write_img(out,'experiment-'+name+'-fg'+str(code)+'-research',g.read(flake(2,stage,fg())))
  # Default host mode must retain photometry on *independent* grey/dark/bright cards too.
  for code in (64,128,245,249,250):
   def card():return g.tex((code/255,code/255,code/255,1),size=size)
   legacy=enc(g.read(flake(0,ref,card())));ordinary=enc(g.read(flake(DEFAULT_MODE,ref,card())))
   need(np.array_equal(legacy,ordinary),'default host switched optical response on card '+str(code))
  rows[-1]['default_host_grey_and_white_controls_max_channel_difference']=0
  if out is not None and name=='bright-clear-upper-config':
   write_img(out,'experiment-bright-private-sky-default',fallback/255)
   write_img(out,'experiment-bright-private-sky-research',new/255)
  # Neither white alpha-bearing decoys nor closed parts can change noncertified V1 albedo.
  need(np.array_equal(enc(g.read(flake(1,white,present()))),fallback),'uncertified RGB changed fallback')
  # A ghost V1 alpha path with zero air must be restored in the absent-certificate mode.
  blocked=g.tex((1,.6,.2,0),size=size);oldv=dict(d,LightScreen=(1,1,2,1))
  base=enc(g.read(flake(0,blocked,present(),values=oldv)));fb=enc(g.read(flake(1,blocked,present(),values=oldv)))
  need(np.array_equal(base,off) and np.array_equal(fb,off),'missing-certificate aperture read incorrect')
 need(rows[-1]['skylit_over_062']>60 and rows[-1]['changed_covered_rgb']>20 and rows[0]['changed_covered_rgb']==0,'no functioning positive/negative real private-sky control')
 return dict(shipping_default=1,opt_in_mode=2,tick=97,rows=rows,experimental_guarantee_on_arbitrary_foreground=False,scope="L4 linked private Sky→PresentSky→ApertureFlakes replay adapted to the L6 production VS+PS harness. Independent foreground is never sampled. No game capture.")
