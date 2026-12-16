"""Reduced two-lane constitutive experiment. Units: m, kg per metre of cross-section."""
import numpy as np,sys,json,hashlib
from pathlib import Path
import matplotlib
matplotlib.use('Agg')
import matplotlib.pyplot as plt
from sections import geometry

dx=.04
def bell(x):
    q=np.clip(abs(x),0,1)
    return 1-q**3*(10+q*(-15+6*q))
def solve(kind,hz,scale=1):
    n=512*scale
    x=(np.arange(n)-n//2)*dx
    h=.12 if kind=='shallow' else .50
    b=np.full(n,h); t=b.copy(); m=b*dx*125
    packed=np.zeros(n); liquid=packed.copy(); ice=packed.copy()
    crust=np.full(n,.65 if kind=='crust' else .08)
    initial=m.sum(); flow=np.zeros(n)
    pocket=0.; path=[]; touched=0
    def move(take,receive):
        nonlocal pocket,touched
        ratio=np.minimum(1,take/np.maximum(b,.0001))
        dm=m*ratio
        pocket+=dm.sum()
        m[:]-=dm; b[:]*=1-ratio; t[:]*=1-ratio
        if receive is not None:
            load=receive*(pocket/receive.sum())
            m[:]+=load; b[:]+=load/(dx*125); t[:]+=load/(dx*125)
            flow[:]+=np.cumsum(dm-load)
            pocket=0.
        touched+=np.count_nonzero(ratio)
    # Force events at contact times, exact integration between events.
    # No extra pressure during flight or while resting on an already formed bed.
    for j in range(6 if kind=='walk' else 1):
        cx=.56*(j-2.5) if kind=='walk' else 0
        if kind in ['walk','deep','shallow','crust','truck']:
            for axle in ([-2.2,.7,2.1] if kind=='truck' else [cx]):
                wheel=kind=='truck'
                s=np.maximum(.0,np.minimum(.54*b,.245 if not wheel else .32))
                # A reproducible gait with alternating stance width and load.
                # This is an input trajectory, independent of the sampling rate.
                width=.56 if wheel else .36
                if kind=='walk':
                    width+=.024*np.cos(j*2.15)
                    s*=.95+.045*np.sin(j*2.4)
                pressure=bell((x-axle)/width)
                target=np.minimum(t,b-s*pressure)
                strength=crust.copy()
                crust[(pressure>.42)&(crust>.4)]*=.24
                tau=.028+.015*strength
                z0=t.copy()
                for k in range(hz//2):
                    t[:]=target+(t-target)*np.exp(-1/(hz*tau))
                    path.append([.5*j+(k+1)/hz,np.interp(axle,x,t)])
                z=z0-t
                b[:]-=.14*z; packed[:]+=m*.55*z/h
                move(.038*z,bell((x-axle-.38)/.32))
        elif kind in ['rotor','blast','shovel','hatch']:
            r={'rotor':3.3,'blast':1.4,'shovel':.44,'hatch':.85}[kind]
            take=bell(x/r)*{'rotor':.31,'blast':.44,'shovel':.14,'hatch':.48}[kind]
            move(take,None if kind=='hatch' else bell((abs(x)-r)/(.72*r)))
        elif kind=='fire':
            q=bell(x/.65)*.18
            for dt in [1/hz]*hz:
                liquid[:]+=q*m*dt
            m[:]-=liquid; b[:]*=1-q;t[:]*=1-q
            ice[:]=liquid; liquid.fill(0)
            b[:]+=ice/(dx*917);t[:]=b
    # Active domain with two-sided halo. Pore volume at constant mass
    # absorbs limiting of the pressure channel. Bulk mass is never clipped.
    lo=n//2-180; hi=n//2+180
    domain=slice(lo,hi)
    def project():
        nonlocal touched
        for line in (b,t):
            z=line[domain]
            for _ in range(2048):
                dq=np.diff(z)
                f=.24*np.sign(dq)*np.maximum(abs(dq)-dx*1.12,0)
                if abs(f).max()<1.e-10:break
                z[:-1]+=f; z[1:]-=f; touched+=np.count_nonzero(f)
    for _ in range(4):
        for line in (b,t):
            z=line[domain]
            z[1:-1]=.25*(z[:-2]+2*z[1:-1]+z[2:])
    project()
    frozen=np.stack((b,t))
    project()
    assert np.array_equal(frozen,np.stack((b,t)))
    front=t+.56*(b-t); rho=m/(dx*(b+t)*.5)
    assert np.isfinite(rho).all() and (rho>0).all() and (t<=b+1.e-9).all()
    err=abs(initial-(m.sum()+liquid.sum()+ice.sum()+pocket))
    assert err<1.e-6
    rows=np.column_stack([np.zeros(n),x,x*0,b,t,front,x,x,x*0+1,m,x*0+1,crust])
    cliffs,curv,msg=geometry(rows)
    assert not cliffs.any() and curv.max()<=1,(kind,msg)
    if kind=='crust':assert crust.min()<.4
    if kind=='fire':assert ice.sum()>0 and liquid.sum()==0
    if kind=='hatch':assert pocket>0
    state=np.stack((b,t,front,m,packed,ice,crust,flow))
    return state,hashlib.sha256(state.tobytes()).hexdigest(),err,touched,x,rho,np.array(path)

def plot(out,old,a):
    rows=np.array(json.loads(Path(old).read_text())['rows'])
    k=(rows[:,6]>=0)&(rows[:,6]<=640)&(rows[:,7]>0)&(rows[:,7]<480)&(rows[:,3]>.01)
    r=rows[k]; x=r[:,1]-np.median(r[:,1])
    s,_,_,_,xx,rho,trace=a
    fig,ax=plt.subplots(4,1,figsize=(11,9),layout='constrained')
    for axis,domain,lines,title in [(ax[0],x,r[:,3:6].T,'A    Исходный захват в игре · у Ми-8'),(ax[1],xx,s[:3],'B    Расчётный разрез · шесть шагов в слое 50 см')]:
        for y,name,col in zip(lines,['Back','Tread','Front'],['#117465','#203455','#e36b29']):
            axis.plot(domain,y,label=name,color=col,lw=2)
        axis.set(xlim=(-1.95,1.95),ylim=(0,.79),ylabel='высота, м',title=title)
        axis.legend(ncol=3,loc='lower right')
    ax[2].plot(xx,rho,color='#0b7189');ax[2].set(xlim=(-1.95,1.95),ylabel='плотность, кг/м³')
    flow=ax[2].twinx();flow.plot(xx,s[7],color='#df6a35');flow.set(ylabel='перенос вправо, кг')
    for phase in np.split(trace,6):
        ax[3].plot(*phase.T,color='#152e57')
    ax[3].set(xlabel='суммарное время опорных фаз, с',ylabel='подошва, м')
    for axis in ax:axis.grid(alpha=.2)
    fig.savefig(out/'sections.png',dpi=155)
    plt.close(fig)
    fig,ax=plt.subplots(figsize=(11,4),layout='constrained')
    for k in ['rotor','truck','blast','hatch','fire']:
        z=solve(k,60); ax.plot(xx,np.degrees(np.arctan(np.gradient(z[0][1],dx))),label=k)
    ax.set(xlim=(-5,5),xlabel='x, м',ylabel='угол касательной, °');ax.legend(ncol=5)
    ax.grid(alpha=.2);fig.savefig(out/'angles.png',dpi=155)
if __name__=='__main__':
    if not __debug__:raise RuntimeError('Assertions required')
    out=Path(sys.argv[1]);out.mkdir(exist_ok=True,parents=True)
    for kind in ['walk','deep','shallow','crust','truck','rotor','shovel','blast','hatch','fire']:
        a=solve(kind,60); b=solve(kind,60,4)
        assert a[1]==solve(kind,60)[1]
        delta=max(abs(a[0][:3]-solve(kind,h)[0][:3]).max() for h in (120,30,20))
        assert delta<.002 and (b[3]<a[3]*1.1 or b[3]==a[3]==0)
        assert np.allclose(a[0], b[0][:,768:1280],rtol=0,atol=1.e-10)
        print(f'{kind}: dm={a[2]:.3g} dt={delta*1000:.5f} mm, active work 1x/4x={a[3]}/{b[3]} SHA={a[1]}')
    plot(out,sys.argv[2],solve('walk',60))
