"""Audit synchronous GPU and field readbacks from the isolated client."""
import sys,json,math
from pathlib import Path
import numpy as np
from PIL import Image,ImageDraw

names=['GlobalSlopeAndSeamGate','RealBootImmersionAndPass1Gate','NoStyrofoam25DContrastGate','SilhouetteCurvatureGate']
def geometry(a):
    assert a.ndim==2 and a.shape[1]==12 and np.isfinite(a).all() and len(a)>3
    c,x,g,b,t,f,u,v,on,m,mask,ice=a.T
    valid=(np.diff(c)==0)&(on[:-1]>0)&(on[1:]>0)
    dx=np.diff(x)
    assert valid.any() and (dx[valid]>0).all()
    # Vertical thickness, so a change of roof grade isn't a snow cliff.
    delta=np.diff(a[:,3:6],axis=0)
    dh=abs(delta).max(1)
    slope=dh/np.maximum(dx,1.e-6)
    cliff=valid & (((dh>.04)&(slope>math.tan(math.radians(58))))|(dx>.061))
    # 3- and 5-point extrema, and abrupt inflections on the visible profiles.
    curv=np.zeros(len(a))
    for k in (3,5):
        h=a[:,k]
        for r in (1,2):
            l=h[r:-r]-h[:-2*r]
            q=h[r:-r]-h[2*r:]
            same=(c[:-2*r]==c[2*r:])&(on[:-2*r]*on[2*r:]*on[r:-r]>0)
            jump=np.abs(l+q)
            curv[r:-r]=np.maximum(curv[r:-r],same*np.maximum(
                jump/(.050*r),np.where(l*q>0,np.minimum(abs(l),abs(q))/(.018*r),0)))
    i=int(np.flatnonzero(cliff)[np.argmax(slope[cliff])]) if cliff.any() else int(np.flatnonzero(valid)[np.argmax(slope[valid])])
    j=np.argmax(curv)
    return cliff,curv,[f'pairs={valid.sum()} seams={valid[31::32].sum()} cliffs={cliff.sum()} worst={np.degrees(np.arctan((slope*valid).max())):.2f}deg x={x[i]:.3f} b={i//32}',
        f'corners={(curv>1).sum()} maxRatio={curv[j]:.3f} x={x[j]:.3f} b={j//32}']

def check(stem,deep=True):
    def file(s):return Path(str(stem)+s)
    data=json.loads(file('_section.json').read_text())
    a=np.array(data['rows']); p=data['ppm']
    raw=Image.open(file('_raw.png')).convert('RGB')
    fg=np.asarray(Image.open(file('_pass1.png')))[:,:,1]>127
    assert raw.size==(640,360) and p>0 and fg.shape==(360,640)
    lum=np.asarray(raw)@np.array([.2126,.7152,.0722])
    cliff,curv,msg=geometry(a)
    out=raw.copy(); pen=ImageDraw.Draw(out)
    boxes=data['boxes']; contacts=[]
    obstruct=np.zeros(640,dtype=bool)
    for x,y,w,h,wx,wy in boxes:
        assert w>0 and h>0
        pen.rectangle((x-w/2,y-h,x+w/2,y),outline='#228cff',width=2)
        obstruct[max(0,int(x-w)):int(x+w)+1]=True
        cand=a[(abs(a[:,1]-wx)<.065)&(a[:,2]<=wy+.04)&(a[:,8]>0)]
        if not len(cand):continue
        row=cand[np.argmin(abs(cand[:,1]-wx)+wy-cand[:,2])]
        near=a[a[:,0]==row[0]]
        depth=np.interp(wx,near[:,1],near[:,3])
        sink=depth+np.interp(wx,near[:,1],near[:,2])-wy
        # Elliptical lower half of the foot fixture. Require both the diagnostic
        # Pass 1 and a light snow return in the actual final colour buffer.
        yy,xx=np.ogrid[:360,:640]
        roi=(((xx-x)/(.5*w))**2+((yy-y+h/2)/(.5*h))**2<=1)&(yy>=y-h/2)
        if roi.sum()<20 or roi.sum()<.85*math.pi*w*h/8:continue
        ratio=(fg & (lum>75))[roi].mean()
        contacts.append((depth,sink,ratio))
    if stem.name=='truck_macro':
        tyres=json.loads(file('_vehicle.json').read_text())
        assert tyres['pass1'] and len(tyres['readings'])==3
        assert all(w['opaque'] and .06<=w['cover']<=.10 for w in tyres['readings'])
    if file('_vehicle.json').exists():
        for tire in json.loads(file('_vehicle.json').read_text())['readings']:
            x=tire['x']-data['left']; y=tire['y']-data['top']; r=.596*p
            pen.rectangle((x-r,y-2*r,x+r,y),outline='#228cff',width=2)
    bands=[]; grains=[]
    c,x,g,b,t,f,u,v,on,m,mask,ice=a.T
    visible=(u>=-50)&(u<690)&(v>0)&(v-b*p<360)&(b>.003)
    for i in np.flatnonzero(visible):
        if i%32==0:
            for y in range(int(v[i]-b[i]*p)-24,int(v[i])+10,8):
                pen.line((u[i],y,u[i],y+4),'#ff3344',2)
        if i+1==len(a) or c[i+1]!=c[i]:continue
        for line,col in [(b,'#31fe74'),(t,'#ffec35'),(f,'#ff9021')]:
            pen.line((u[i],v[i]-line[i]*p,u[i+1],v[i+1]-line[i+1]*p),col,1)
        if cliff[i] or curv[i]>1:
            y=v[i]-b[i]*p
            pen.ellipse((u[i]-3,y-3,u[i]+3,y+3),outline='red',width=2)
        # Signed net flux reconstructed from cumulative mass relative to a
        # known uniform initial state. Only draw with an actual reference.
        if 'flux' in data and abs(data['flux'][i])>.001 and i%3==0:
            y=v[i]-8; s=np.sign(data['flux'][i]); z=u[i]+s*min(28,6+abs(data['flux'][i])*8)
            pen.line((u[i],y,z,y),'cyan',2);pen.line((z-4*s,y-3,z,y,z-4*s,y+3),'cyan',2)
        for k in range(max(0,math.ceil(u[i])),min(640,math.ceil(u[i+1]))):
            if obstruct[k]:continue
            r=(k-u[i])/(u[i+1]-u[i])
            top,lip,base=[int(round((1-r)*q[i]+r*q[i+1])) for q in (v-b*p,v-f*p,v)]
            if top<0 or lip<0 or lip+6>=min(360,base):continue
            if fg[lip+4,k]:
                grains.append(lum[lip+3:min(360,base,lip+14),k].std())
                if lip-top>=7 and not fg[lip-3,k]:
                    bands.append([lum[top+1:top+3,k].mean(),lum[lip-3:lip-1,k].mean(),lum[lip+2:lip+5,k].mean()])
    out.save(file('_xray.png'))
    bright,dark,front=np.median(bands,0) if bands else (0,0,0)
    contrast=min(bright-dark,front-dark)/max(1,min(bright,front))
    sigma=np.median(grains) if grains else 0
    boots=any(d>=.35 and s>=.12 and ratio>=.30 for d,s,ratio in contacts)
    ok=[not cliff.any(),boots,len(bands)>=8 and contrast>=.12 and sigma>=1.5,curv.max()<=1]
    metrics=[msg[0],"depth/sink/cover="+' '.join(f'{d:.3f}/{s:.3f}/{r:.1%}' for d,s,r in contacts),
        f'columns={len(bands)} L={bright:.1f}/{dark:.1f}/{front:.1f} delta={contrast:.1%} texture={sigma:.2f}',msg[1]]
    print(stem.name)
    for i in np.flatnonzero(cliff):
        dh=max(abs(a[i+1,3:6]-a[i,3:6]))
        angle=math.degrees(math.atan2(dh,x[i+1]-x[i]))
        print(f'  cliff x={x[i]:.5f} block={i//32}->{(i+1)//32} angle={angle:.3f} dx={x[i+1]-x[i]:.5f} dh={dh:.5f}')
    for i in np.flatnonzero(curv>1):
        print(f'  corner x={x[i]:.5f} block={i//32} ratio={curv[i]:.4f}')
    for i in range(4):
        if deep or i in [0,3]:print('SNOW.'+names[i], 'PASS' if ok[i] else 'FAIL',metrics[i])
    return all(ok) if deep else ok[0] and ok[3]

if __name__=='__main__':
    if not sys.flags.optimize==0:raise RuntimeError('Assertions required')
    results=[check(Path(s),not ('shallow' in Path(s).name or Path(s).name.startswith(('truck_', 'late_join_')))) for s in sys.argv[1:]]
    sys.exit(0 if results and all(results) else 1)
